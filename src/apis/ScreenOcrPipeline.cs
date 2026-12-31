using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /// <summary>
    /// High-speed Producer-Consumer on-screen Japanese lyric/subtitle pipeline:
    /// - Producer runs locally every ~80ms (never blocked by API calls!) so even fast/short lyrics (<0.3s) are captured.
    /// - Merges horizontally split WinRT OCR fragments on the same Y row (fixes split commas like "まぁ、" + rest).
    /// - Filters out Simplified Chinese translation lines when boxing bilingual players (e.g. NetEase Cloud Music).
    /// - Uses screen-presence edge tracking (OFF -> ON screen) instead of a permanent ban list:
    ///     * A single lyric staying on screen is NEVER duplicated.
    ///     * A real repeated chorus lyric that scrolls off and reappears later IS properly shown again!
    /// - Consumer translates queued lines via fast text Gemini API (~500ms) and deduplicates same-batch outputs.
    /// </summary>
    public sealed class ScreenOcrPipeline : IDisposable
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private static readonly Regex CjkSpaceRegex = new(
            @"(?<=[\u3000-\u30FF\u3400-\u9FFF\uFF00-\uFFEF])\s+(?=[\u3000-\u30FF\u3400-\u9FFF\uFF00-\uFFEF])",
            RegexOptions.Compiled);

        private static readonly Regex KanaRegex = new(
            @"[\u3040-\u309F\u30A0-\u30FF\u31F0-\u31FF]",
            RegexOptions.Compiled);

        private static readonly Regex CjkOrKanaRegex = new(
            @"[\u3040-\u30FF\u4E00-\u9FFF]",
            RegexOptions.Compiled);

        private static readonly Regex TimestampOnlyRegex = new(
            @"^[\s▶►●•\d:：/\-\.\(\)\[\]]+$",
            RegexOptions.Compiled);

        // Common Simplified-Chinese-only characters that do not appear in Japanese lyrics
        private static readonly Regex SimplifiedChineseOnlyRegex = new(
            @"[这那们吗么着没还让给把被从对与个为发经现实过样怎啥啊呢吧哦嘛离挣扎解释运扭蛋欢畅诉说听请谢对不起]",
            RegexOptions.Compiled);

        private readonly object stateLock = new();
        // Tracks lines currently visible on screen -> last seen UTC timestamp (edge-trigger OFF->ON!)
        private readonly Dictionary<string, DateTime> activeScreenLines = new();
        // Very short-term guard (~2.2s) against single-frame scroll jitter / partial OCR echo
        private readonly Dictionary<string, DateTime> recentEmittedLines = new();

        private Channel<List<string>>? pendingChannel;
        private CancellationTokenSource? cts;
        private Task? producerTask;
        private Task? consumerTask;
        private OcrEngine? ocrEngine;
        private bool isRunning = false;
        private DateTime lastOcrTextTimeUtc = DateTime.MinValue;

        public bool IsRunning => isRunning;
        public bool HasRecentScreenText => (DateTime.UtcNow - lastOcrTextTimeUtc).TotalSeconds < 5.0;

        public void Start()
        {
            if (isRunning)
                return;

            ocrEngine = CreateJapaneseOcrEngine();
            if (ocrEngine == null)
            {
                UpdateError("[ERROR] 未找到 Windows 日语 OCR 引擎，请在系统设置中安装日语语言包。");
                return;
            }

            cts = new CancellationTokenSource();
            pendingChannel = Channel.CreateBounded<List<string>>(new BoundedChannelOptions(24)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });

            isRunning = true;
            producerTask = Task.Run(() => CaptureOcrProducerLoopAsync(cts.Token));
            consumerTask = Task.Run(() => TranslateConsumerLoopAsync(cts.Token));
        }

        public void Stop()
        {
            if (!isRunning)
                return;
            isRunning = false;
            try { cts?.Cancel(); } catch { }
            try { pendingChannel?.Writer.TryComplete(); } catch { }
        }

        public void ClearCache()
        {
            lock (stateLock)
            {
                activeScreenLines.Clear();
                recentEmittedLines.Clear();
                lastOcrTextTimeUtc = DateTime.MinValue;
            }
        }

        public void Dispose()
        {
            Stop();
            cts?.Dispose();
        }

        private static OcrEngine? CreateJapaneseOcrEngine()
        {
            try
            {
                var ja = new Language("ja");
                var eng = OcrEngine.TryCreateFromLanguage(ja);
                if (eng != null) return eng;
                return OcrEngine.TryCreateFromUserProfileLanguages();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Ultra-fast local producer (~80ms cycle, zero network wait!) so fast/short lyrics are never skipped.
        /// </summary>
        private async Task CaptureOcrProducerLoopAsync(CancellationToken token)
        {
            byte[]? lastThumb = null;
            int staticTicks = 0;
            string? lastRegionStr = null;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(80, token);
                    if (Translator.LogOnlyFlag)
                        continue;

                    var setting = Translator.Setting;
                    if (setting == null || !setting.UsesScreenOcr)
                        continue;

                    string regionStr = setting.CaptureRegion;
                    if (!string.Equals(regionStr, lastRegionStr, StringComparison.Ordinal))
                    {
                        lastRegionStr = regionStr;
                        lastThumb = null;
                        staticTicks = 0;
                    }

                    if (string.IsNullOrWhiteSpace(regionStr))
                    {
                        lastOcrTextTimeUtc = DateTime.MinValue;
                        if (setting.InputSource == "ScreenOcrOnly")
                            UpdateHint(LocalizationManager.Get("Hint_SelectRegionFirst", "请先在设置页点击「框选歌词区」框住日文歌词区域"));
                        await Task.Delay(350, token);
                        continue;
                    }

                    using var bmp = CaptureRegionBitmap(regionStr);
                    if (bmp == null)
                        continue;

                    byte[] thumb = ComputeGrayscaleThumb(bmp, 48, 16);
                    double diff = lastThumb == null ? 1.0 : ComputeMeanAbsDiff(lastThumb, thumb);
                    lastThumb = thumb;
                    DateTime now = DateTime.UtcNow;

                    // If mid-scroll animation is happening (large pixel jump), wait 1 tiny tick (80ms)
                    // so we OCR the crisp settled full lyric instead of a clipped half-scrolled fragment!
                    if (diff > 0.025)
                    {
                        staticTicks = 0;
                        continue;
                    }

                    // Skip redundant OCR when pixels are completely static after settling,
                    // CRITICAL: keep activeScreenLines & lastOcrTextTimeUtc refreshed while static
                    // so static lyrics NEVER expire/re-trigger and Audio never collides!
                    if (diff < 0.004)
                    {
                        staticTicks++;
                        if (staticTicks > 2)
                        {
                            RefreshStaticTimestamps(now);
                            continue;
                        }
                    }
                    else
                    {
                        staticTicks = 0;
                    }

                    var lines = await RecognizeJapaneseLinesAsync(bmp);
                    now = DateTime.UtcNow;

                    if (lines.Count > 0)
                        lastOcrTextTimeUtc = now;

                    // Edge-trigger detection: ONLY emit lines that just entered the screen (OFF -> ON)!
                    // Lines that genuinely scroll off screen expire after 0.65s so real chorus repeats DO fire again!
                    var newlyEntered = DetectNewlyEnteredLines(lines, now);
                    if (newlyEntered.Count > 0 && pendingChannel != null)
                    {
                        pendingChannel.Writer.TryWrite(newlyEntered);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Transient cancellation from WinRT OCR or delay — do NOT terminate producer loop
                    try { await Task.Delay(150, token); } catch (OperationCanceledException) { break; }
                }
                catch (Exception)
                {
                    try { await Task.Delay(250, token); } catch (OperationCanceledException) { break; }
                }
            }
        }

        /// <summary>
        /// Dedicated async translation consumer: coalesces burst lines and calls Gemini fast text API.
        /// </summary>
        private async Task TranslateConsumerLoopAsync(CancellationToken token)
        {
            if (pendingChannel == null) return;
            var reader = pendingChannel.Reader;

            string lastCommittedOrigNorm = string.Empty;
            string lastCommittedTransNorm = string.Empty;
            DateTime lastCommittedAtUtc = DateTime.MinValue;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!await reader.WaitToReadAsync(token))
                        break;

                    var batch = new List<string>();
                    var batchNorms = new HashSet<string>();

                    while (reader.TryRead(out var chunk))
                    {
                        foreach (var l in chunk)
                        {
                            string norm = NormalizeForDedup(l);
                            if (string.IsNullOrEmpty(norm)) continue;
                            if (!batchNorms.Any(existing => IsNearDuplicate(existing, norm)))
                            {
                                batch.Add(l);
                                batchNorms.Add(norm);
                            }
                        }
                        if (batch.Count >= 4) break;
                    }

                    if (batch.Count == 0 || Translator.LogOnlyFlag)
                        continue;

                    var setting = Translator.Setting;
                    if (setting == null || !setting.UsesScreenOcr)
                        continue;

                    string apiKey = GetGeminiApiKey();
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        UpdateError("[ERROR] 请先在“接口配置 -> OpenAI”中填写 Gemini API Key");
                        await Task.Delay(800, token);
                        continue;
                    }

                    string textModel = GetFastTextModel(setting);
                    string targetLang = setting.TargetLanguage;

                    var sw = Stopwatch.StartNew();
                    var translatedPairs = await TranslateLinesBatchAsync(apiKey, textModel, targetLang, batch, token);
                    sw.Stop();

                    if (token.IsCancellationRequested || Translator.LogOnlyFlag || translatedPairs.Count == 0)
                        continue;

                    // Deduplicate within the returned batch AND guard against immediate <2.5s back-to-back duplicate echo
                    // (while allowing legitimate repeated chorus lyrics that arrive seconds later!)
                    var cleanPairs = new List<(string orig, string trans)>();
                    var seenInThisBatchOrig = new List<string>();
                    var seenInThisBatchTrans = new List<string>();
                    DateTime now = DateTime.UtcNow;

                    foreach (var (orig, trans) in translatedPairs)
                    {
                        if (string.IsNullOrWhiteSpace(trans)) continue;
                        string nOrig = NormalizeForDedup(orig);
                        string nTrans = NormalizeForDedup(trans);

                        // 1. Block duplicate items inside the SAME batch
                        if ((!string.IsNullOrEmpty(nOrig) && seenInThisBatchOrig.Any(x => IsNearDuplicate(x, nOrig))) ||
                            (!string.IsNullOrEmpty(nTrans) && seenInThisBatchTrans.Any(x => IsNearDuplicate(x, nTrans))))
                        {
                            continue;
                        }

                        // 2. Block immediate <1.1s back-to-back OCR flicker echo of the exact same line
                        bool isImmediateEcho = (now - lastCommittedAtUtc).TotalSeconds < 1.1 &&
                            ((!string.IsNullOrEmpty(nOrig) && !string.IsNullOrEmpty(lastCommittedOrigNorm) && IsNearDuplicate(lastCommittedOrigNorm, nOrig)) ||
                             (!string.IsNullOrEmpty(nTrans) && !string.IsNullOrEmpty(lastCommittedTransNorm) && IsNearDuplicate(lastCommittedTransNorm, nTrans)));

                        if (isImmediateEcho)
                            continue;

                        cleanPairs.Add((orig, trans));
                        if (!string.IsNullOrEmpty(nOrig)) seenInThisBatchOrig.Add(nOrig);
                        if (!string.IsNullOrEmpty(nTrans)) seenInThisBatchTrans.Add(nTrans);
                        lastCommittedOrigNorm = nOrig;
                        lastCommittedTransNorm = nTrans;
                        lastCommittedAtUtc = now;
                    }

                    if (cleanPairs.Count > 0)
                    {
                        await CommitPairsAsync(cleanPairs, sw.ElapsedMilliseconds, token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // HttpClient 10s timeout throws TaskCanceledException (subclass of OperationCanceledException).
                    // NEVER kill the OCR translation consumer loop on a transient API timeout!
                    if (Translator.Caption != null)
                        Translator.Caption.OverlayNoticePrefix = "[超时重试]";
                    try { await Task.Delay(250, token); } catch (OperationCanceledException) { break; }
                }
                catch (Exception ex)
                {
                    UpdateError($"[ERROR] OCR: {ex.Message}");
                    try { await Task.Delay(400, token); } catch (OperationCanceledException) { break; }
                }
            }
        }

        private void RefreshStaticTimestamps(DateTime now)
        {
            lock (stateLock)
            {
                if (activeScreenLines.Count > 0)
                {
                    lastOcrTextTimeUtc = now;
                    foreach (var k in activeScreenLines.Keys.ToList())
                        activeScreenLines[k] = now;
                }
            }
        }

        private List<string> DetectNewlyEnteredLines(List<string> currentLines, DateTime now)
        {
            var newlyEntered = new List<string>();
            var currentNorms = currentLines.Select(l => (raw: l, norm: NormalizeForDedup(l)))
                .Where(x => !string.IsNullOrEmpty(x.norm))
                .ToList();

            lock (stateLock)
            {
                // Expire lines that have been OFF screen for > 0.65s (so a repeated chorus later WILL re-trigger!)
                var expiredActive = activeScreenLines
                    .Where(kv => (now - kv.Value).TotalSeconds > 0.65)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in expiredActive)
                    activeScreenLines.Remove(k);

                // Expire short-term anti-flicker cache (> 0.9s) so fast real chorus repeats still appear
                var expiredRecent = recentEmittedLines
                    .Where(kv => (now - kv.Value).TotalSeconds > 0.9)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in expiredRecent)
                    recentEmittedLines.Remove(k);

                foreach (var (raw, norm) in currentNorms)
                {
                    // Check if already currently on screen (or 1-char OCR variant of an on-screen line)
                    string? matchedActive = activeScreenLines.Keys.FirstOrDefault(k => IsNearDuplicate(k, norm));
                    if (matchedActive != null)
                    {
                        activeScreenLines[matchedActive] = now;
                        continue;
                    }

                    // Mark as now active on screen
                    activeScreenLines[norm] = now;

                    // Short-term flicker guard (prevents re-emitting if a line flickers out for 1 frame while scrolling)
                    if (recentEmittedLines.Keys.Any(k => IsNearDuplicate(k, norm)))
                        continue;

                    recentEmittedLines[norm] = now;
                    newlyEntered.Add(raw);
                }
            }

            return newlyEntered;
        }

        private async Task<List<string>> RecognizeJapaneseLinesAsync(Bitmap bmp)
        {
            var result = new List<string>();
            if (ocrEngine == null) return result;

            Bitmap src = bmp;
            Bitmap? scaled = null;
            if (bmp.Height < 140 && bmp.Width < 1400)
            {
                scaled = new Bitmap(bmp.Width * 2, bmp.Height * 2, PixelFormat.Format32bppPArgb);
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, 0, 0, scaled.Width, scaled.Height);
                src = scaled;
            }

            try
            {
                using var softBmp = ConvertToSoftwareBitmap(src);
                var ocrRes = await ocrEngine.RecognizeAsync(softBmp);

                // Extract line bounding boxes and MERGE fragments on the same horizontal row!
                // (Fixes WinRT splitting "まぁ、この世の中..." into "まぁ、" and "この世の中...")
                var rawRows = new List<(double top, double height, double left, string text)>();
                foreach (var line in ocrRes.Lines)
                {
                    if (line.Words == null || line.Words.Count == 0) continue;
                    double minTop = line.Words.Min(w => w.BoundingRect.Top);
                    double maxBottom = line.Words.Max(w => w.BoundingRect.Bottom);
                    double minLeft = line.Words.Min(w => w.BoundingRect.Left);
                    double h = Math.Max(8.0, maxBottom - minTop);
                    string cleaned = CleanOcrLine(line.Text);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                        rawRows.Add((minTop, h, minLeft, cleaned));
                }

                // Group by vertical center proximity
                var mergedLines = new List<(double avgCenterY, List<(double left, string text)> parts)>();
                foreach (var row in rawRows.OrderBy(r => r.top))
                {
                    double centerY = row.top + row.height * 0.5;
                    int matchIdx = -1;
                    for (int i = 0; i < mergedLines.Count; i++)
                    {
                        if (Math.Abs(mergedLines[i].avgCenterY - centerY) <= row.height * 0.55)
                        {
                            matchIdx = i;
                            break;
                        }
                    }

                    if (matchIdx >= 0)
                    {
                        mergedLines[matchIdx].parts.Add((row.left, row.text));
                    }
                    else
                    {
                        mergedLines.Add((centerY, new List<(double, string)> { (row.left, row.text) }));
                    }
                }

                var candidates = new List<string>();
                foreach (var group in mergedLines)
                {
                    string joined = CleanOcrLine(string.Join(" ", group.parts.OrderBy(p => p.left).Select(p => p.text)));
                    if (!string.IsNullOrWhiteSpace(joined))
                        candidates.Add(joined);
                }

                // Smart Japanese vs Chinese-translation-line filtering!
                // (Crucial when user boxes a bilingual player like NetEase Cloud Music showing JP + ZH underneath.)
                bool anyHasKana = candidates.Any(c => KanaRegex.IsMatch(c));
                foreach (var line in candidates)
                {
                    if (IsValidJapaneseLyricLine(line, anyHasKana))
                        result.Add(line);
                }
            }
            finally
            {
                scaled?.Dispose();
            }

            return result;
        }

        public static string CleanOcrLine(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            s = CjkSpaceRegex.Replace(s, "");
            s = Regex.Replace(s, @"\s{2,}", " ");
            return s.Trim();
        }

        private static bool IsValidJapaneseLyricLine(string line, bool frameHasKanaLines)
        {
            if (string.IsNullOrWhiteSpace(line))
                return false;
            if (TimestampOnlyRegex.IsMatch(line))
                return false;
            if (!CjkOrKanaRegex.IsMatch(line))
                return false;

            bool hasKana = KanaRegex.IsMatch(line);

            // If a line contains Kana (Hiragana/Katakana), it's Japanese (keep even 1-char interjections like "あっ" / "ね")
            if (hasKana)
            {
                // Reject lines that are predominantly Simplified Chinese with 1 accidental OCR-glitch kana
                int scCount = SimplifiedChineseOnlyRegex.Matches(line).Count;
                int kanaCount = KanaRegex.Matches(line).Count;
                if (scCount >= 2 && kanaCount <= 1)
                    return false;
                return true;
            }

            // Pure Kanji/Hanzi line (zero Kana):
            // Reject immediately if it contains any Simplified-Chinese-only characters!
            if (SimplifiedChineseOnlyRegex.IsMatch(line))
                return false;

            // If other lines in this frame have Kana (e.g. bilingual player JP + ZH),
            // a long zero-Kana line (>= 5 chars) is almost certainly the Chinese translation line underneath!
            if (frameHasKanaLines && line.Length >= 5)
                return false;

            // Keep short authentic pure-Kanji Japanese lyrics like "大丈夫", "永遠", "運命", "愛"
            return line.Length >= 1;
        }

        private static bool IsNearDuplicate(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a == b) return true;
            int minLen = Math.Min(a.Length, b.Length);
            int maxLen = Math.Max(a.Length, b.Length);
            // Only treat substring as duplicate when lengths are close (<= 1.35x);
            // NEVER let a short half-scrolled prefix ("どこまでも左") block the full line ("どこまでも左右出来るわけだし")!
            if (minLen >= 4 && (double)maxLen / minLen <= 1.35 &&
                (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)))
                return true;
            return TextUtil.Similarity(a, b) >= 0.78;
        }

        private static string NormalizeForDedup(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            return Regex.Replace(s, @"[\s。、，,\.！!？\?・♪♫「」『』""'…~～]+", "");
        }

        private static async Task<List<(string orig, string trans)>> TranslateLinesBatchAsync(
            string apiKey,
            string model,
            string targetLang,
            List<string> lines,
            CancellationToken token)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

            var ctxLines = new List<string>();
            if (Translator.Setting?.ContextAware == true && Translator.Caption != null)
            {
                foreach (var entry in Translator.Caption.AwareContexts)
                {
                    if (string.IsNullOrWhiteSpace(entry.TranslatedText) ||
                        entry.TranslatedText.Contains("[ERROR]") ||
                        entry.TranslatedText.Contains("[WARNING]"))
                        continue;
                    string cleanZh = RegexPatterns.NoticePrefix().Replace(entry.TranslatedText, "").Trim();
                    ctxLines.Add($"{entry.SourceText} => {cleanZh}");
                }
            }
            string ctxBlock = ctxLines.Count > 0 ? string.Join("\n", ctxLines) : "(none)";

            string sysPrompt =
                $"你是顶级日语歌词与电视字幕同传译员。目标语言：{targetLang}。\n" +
                "我会给你从日本电视/红白歌会或播放器画面 OCR 提取出的 1~4 行新出现的完整日文歌词。\n" +
                "请严格遵守：\n" +
                "1. 每一条输入日文只对应输出【一条】JSON 项，绝对不要把同一句拆成两条，也绝对不要把同一句重复输出两遍！\n" +
                "2. 如果某条输入明显是中文译文、播放器界面字样或乱码而非日文歌词，直接忽略跳过。\n" +
                "3. 若 OCR 有极个别错字，结合上下文修正 orig 中的日文，并把整句自然、信达雅地翻译成目标语言。\n" +
                "严格只输出 JSON 数组：[{\"orig\":\"完整日文\",\"trans\":\"对应中文\"}]";

            string numbered = string.Join("\n", lines.Select((l, i) => $"{i + 1}. {l}"));
            string userText = $"最近上下文：\n{ctxBlock}\n\n待翻译的新日文歌词：\n{numbered}";

            object genConfig = model.Contains("2.5-flash-lite", StringComparison.OrdinalIgnoreCase)
                ? new { temperature = 0.1, maxOutputTokens = 320, responseMimeType = "application/json" }
                : new
                {
                    temperature = 0.1,
                    maxOutputTokens = 320,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingLevel = model.Contains("3.8", StringComparison.OrdinalIgnoreCase) ? "low" : "minimal" }
                };

            var payload = new
            {
                systemInstruction = new { parts = new[] { new { text = sysPrompt } } },
                contents = new[] { new { role = "user", parts = new[] { new { text = userText } } } },
                generationConfig = genConfig
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-goog-api-key", apiKey);

            using var resp = await httpClient.SendAsync(req, token);
            string body = await resp.Content.ReadAsStringAsync(token);
            if (!resp.IsSuccessStatusCode)
            {
                string snippet = body.Length > 140 ? body.Substring(0, 140) : body;
                throw new Exception($"HTTP {(int)resp.StatusCode} - {snippet}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0)
                return new();

            var sb = new StringBuilder();
            foreach (var p in cands[0].GetProperty("content").GetProperty("parts").EnumerateArray())
            {
                if (p.TryGetProperty("text", out var t))
                    sb.Append(t.GetString());
            }

            string raw = sb.ToString().Trim();
            if (raw.StartsWith("```"))
            {
                raw = raw.Trim('`');
                if (raw.StartsWith("json", StringComparison.OrdinalIgnoreCase))
                    raw = raw.Substring(4).Trim();
            }

            var output = new List<(string, string)>();
            try
            {
                using var arrDoc = JsonDocument.Parse(raw);
                if (arrDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arrDoc.RootElement.EnumerateArray())
                    {
                        string o = item.TryGetProperty("orig", out var oe) ? (oe.GetString() ?? "").Trim() : "";
                        string tr = item.TryGetProperty("trans", out var te) ? (te.GetString() ?? "").Trim() : "";
                        if (!string.IsNullOrWhiteSpace(tr))
                            output.Add((o, tr));
                    }
                }
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    output.Add((string.Join(" / ", lines), raw));
            }
            return output;
        }

        private static async Task CommitPairsAsync(
            List<(string orig, string trans)> pairs,
            long elapsedMs,
            CancellationToken token)
        {
            var caption = Translator.Caption;
            if (caption == null) return;

            string latencyBadge = Translator.Setting?.MainWindow.LatencyShow == true
                ? $"[{elapsedMs} ms]"
                : string.Empty;

            foreach (var (orig, trans) in pairs)
            {
                if (string.IsNullOrWhiteSpace(trans))
                    continue;

                string safeOrig = string.IsNullOrWhiteSpace(orig) ? "(Screen)" : orig;
                string loggedTrans = string.IsNullOrEmpty(latencyBadge) ? trans : $"{latencyBadge} {trans}";

                caption.OriginalCaption = safeOrig;
                caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(safeOrig, TextUtil.VERYLONG_THRESHOLD);
                caption.OverlayOriginalCaption = safeOrig;

                caption.TranslatedCaption = loggedTrans;
                caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(loggedTrans, TextUtil.VERYLONG_THRESHOLD);
                caption.OverlayNoticePrefix = latencyBadge;
                caption.OverlayCurrentTranslation = trans;
                caption.OverlayDraftOriginal = string.Empty;
                caption.OverlayDraftTranslation = string.Empty;

                await Translator.Log(safeOrig, loggedTrans, isOverwrite: false, token);
                await Translator.AddContexts(token);
            }
        }

        private static string GetFastTextModel(Setting setting)
        {
            if (setting["OpenAI"] is OpenAIConfig oa &&
                !string.IsNullOrWhiteSpace(oa.ModelName) &&
                oa.ModelName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            {
                return oa.ModelName.Trim();
            }
            return "gemini-3.5-flash-lite";
        }

        private static string GetGeminiApiKey()
        {
            if (Translator.Setting?["OpenAI"] is OpenAIConfig oa && !string.IsNullOrWhiteSpace(oa.ApiKey))
                return oa.ApiKey.Trim();
            return Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim() ?? string.Empty;
        }

        private static Bitmap? CaptureRegionBitmap(string regionStr)
        {
            try
            {
                var p = regionStr.Split(',');
                if (p.Length != 4) return null;
                int x = int.Parse(p[0].Trim());
                int y = int.Parse(p[1].Trim());
                int w = int.Parse(p[2].Trim());
                int h = int.Parse(p[3].Trim());
                if (w < 20 || h < 20) return null;

                var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private static SoftwareBitmap ConvertToSoftwareBitmap(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int byteLen = Math.Abs(data.Stride) * bmp.Height;
                byte[] buffer = new byte[byteLen];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buffer, 0, byteLen);
                return SoftwareBitmap.CreateCopyFromBuffer(
                    buffer.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    bmp.Width,
                    bmp.Height,
                    BitmapAlphaMode.Premultiplied);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static byte[] ComputeGrayscaleThumb(Bitmap bmp, int tw, int th)
        {
            byte[] res = new byte[tw * th];
            using var small = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Low;
                g.DrawImage(bmp, 0, 0, tw, th);
            }
            var data = small.LockBits(new Rectangle(0, 0, tw, th), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] raw = new byte[Math.Abs(data.Stride) * th];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, raw, 0, raw.Length);
                int idx = 0;
                for (int y = 0; y < th; y++)
                {
                    int row = y * Math.Abs(data.Stride);
                    for (int x = 0; x < tw; x++)
                    {
                        int p = row + x * 3;
                        res[idx++] = (byte)((raw[p] + raw[p + 1] * 2 + raw[p + 2]) >> 2);
                    }
                }
            }
            finally
            {
                small.UnlockBits(data);
            }
            return res;
        }

        private static double ComputeMeanAbsDiff(byte[] a, byte[] b)
        {
            if (a.Length != b.Length || a.Length == 0) return 1.0;
            long sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += Math.Abs(a[i] - b[i]);
            return sum / (a.Length * 255.0);
        }

        private static void UpdateError(string msg)
        {
            var c = Translator.Caption;
            if (c == null) return;
            c.DisplayTranslatedCaption = msg;
            c.OverlayCurrentTranslation = msg;
            c.OverlayNoticePrefix = string.Empty;
        }

        private static void UpdateHint(string msg)
        {
            var c = Translator.Caption;
            if (c == null) return;
            if (string.IsNullOrEmpty(c.DisplayTranslatedCaption))
            {
                c.DisplayTranslatedCaption = msg;
                c.OverlayCurrentTranslation = msg;
            }
        }
    }
}
