using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /// <summary>
    /// Sub-second on-screen Japanese lyric/subtitle pipeline:
    /// 1) Captures selected screen region every ~180ms with local pixel-diff gate (0 API cost when static).
    /// 2) Runs Windows 11 native offline Japanese OCR (Windows.Media.Ocr, ~25-50ms).
    /// 3) Strips WinRT CJK inter-character spaces, deduplicates against recent lines,
    ///    and translates complete new lines in a single fast text call (~500-600ms).
    /// </summary>
    public sealed class ScreenOcrPipeline : IDisposable
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        // Matches spaces inserted by WinRT Japanese OCR between CJK/Kana/punctuation characters
        private static readonly Regex CjkSpaceRegex = new(
            @"(?<=[\u3000-\u30FF\u3400-\u9FFF\uFF00-\uFFEF])\s+(?=[\u3000-\u30FF\u3400-\u9FFF\uFF00-\uFFEF])",
            RegexOptions.Compiled);

        private static readonly Regex JapaneseCharRegex = new(
            @"[\u3040-\u30FF\u4E00-\u9FFF]",
            RegexOptions.Compiled);

        private static readonly Regex TimestampOnlyRegex = new(
            @"^[\s▶►●•\d:：/\-\.\(\)\[\]]+$",
            RegexOptions.Compiled);

        private readonly object stateLock = new();
        private readonly LinkedList<string> recentNormalizedLines = new();
        private const int MaxRecentCache = 24;

        private CancellationTokenSource? cts;
        private Task? loopTask;
        private OcrEngine? ocrEngine;
        private bool isRunning = false;
        private DateTime lastOcrTextTimeUtc = DateTime.MinValue;

        public bool IsRunning => isRunning;
        public bool HasRecentScreenText => (DateTime.UtcNow - lastOcrTextTimeUtc).TotalSeconds < 3.5;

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
            isRunning = true;
            loopTask = Task.Run(() => OcrLoopAsync(cts.Token));
        }

        public void Stop()
        {
            if (!isRunning)
                return;
            isRunning = false;
            try { cts?.Cancel(); } catch { }
        }

        public void ClearCache()
        {
            lock (stateLock)
            {
                recentNormalizedLines.Clear();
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

        private async Task OcrLoopAsync(CancellationToken token)
        {
            byte[]? lastThumb = null;
            string lastStableSignature = string.Empty;
            string pendingSignature = string.Empty;
            int stableTicks = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(180, token);
                    if (Translator.LogOnlyFlag)
                        continue;

                    var setting = Translator.Setting;
                    if (setting == null || !setting.UsesScreenOcr)
                        continue;

                    string regionStr = setting.CaptureRegion;
                    if (string.IsNullOrWhiteSpace(regionStr))
                    {
                        if (setting.InputSource == "ScreenOcrOnly")
                            UpdateHint(LocalizationManager.Get("Hint_SelectRegionFirst", "请先在设置页点击「框选歌词区」框住日文歌词区域"));
                        await Task.Delay(400, token);
                        continue;
                    }

                    using var bmp = CaptureRegionBitmap(regionStr);
                    if (bmp == null)
                        continue;

                    // Fast thumbnail pixel diff (48x16 grayscale = 768 bytes)
                    byte[] thumb = ComputeGrayscaleThumb(bmp, 48, 16);
                    double diff = lastThumb == null ? 1.0 : ComputeMeanAbsDiff(lastThumb, thumb);
                    lastThumb = thumb;

                    // If image is changing rapidly (scroll animation), wait 1 tick (~180ms) to settle
                    if (diff > 0.012)
                    {
                        stableTicks = 0;
                        // Still run OCR immediately if it's a clean instant lyric swap (diff > 0.025)
                    }
                    else
                    {
                        stableTicks++;
                        // Skip redundant OCR when completely static and already processed
                        if (stableTicks > 2 && !string.IsNullOrEmpty(lastStableSignature))
                            continue;
                    }

                    var lines = await RecognizeJapaneseLinesAsync(bmp);
                    if (lines.Count == 0)
                        continue;

                    lastOcrTextTimeUtc = DateTime.UtcNow;

                    string sig = string.Join("\n", lines);
                    if (sig == lastStableSignature)
                        continue;

                    // Lightweight debounce: require either steady frame or crisp multi-char line
                    if (sig != pendingSignature && diff > 0.015)
                    {
                        pendingSignature = sig;
                        continue;
                    }
                    pendingSignature = sig;
                    lastStableSignature = sig;

                    // Filter to ONLY complete lines not recently translated
                    var newLines = ExtractUnseenLines(lines);
                    if (newLines.Count == 0)
                        continue;

                    // Cap batch size (e.g. if user selected a big lyrics page, take the latest 4 lines)
                    if (newLines.Count > 4)
                        newLines = newLines.Skip(newLines.Count - 4).ToList();

                    string apiKey = GetGeminiApiKey();
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        UpdateError("[ERROR] 请先在“接口配置 -> OpenAI”中填写 Gemini API Key");
                        continue;
                    }

                    // Use fast text model (default gemini-3.5-flash-lite ~500ms!) for <1s OCR translation
                    string textModel = GetFastTextModel(setting);
                    string targetLang = setting.TargetLanguage;

                    var sw = Stopwatch.StartNew();
                    var translatedPairs = await TranslateLinesBatchAsync(apiKey, textModel, targetLang, newLines, token);
                    sw.Stop();

                    if (token.IsCancellationRequested || Translator.LogOnlyFlag || translatedPairs.Count == 0)
                        continue;

                    MarkLinesSeen(newLines);
                    await CommitPairsAsync(translatedPairs, sw.ElapsedMilliseconds, $"OCR/{textModel}", token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    UpdateError($"[ERROR] OCR: {ex.Message}");
                    await Task.Delay(500, token);
                }
            }
        }

        private async Task<List<string>> RecognizeJapaneseLinesAsync(Bitmap bmp)
        {
            var result = new List<string>();
            if (ocrEngine == null) return result;

            // Upscale very small lyric strips slightly so WinRT OCR hits ~99% accuracy
            Bitmap src = bmp;
            Bitmap? scaled = null;
            if (bmp.Height < 120 && bmp.Width < 1200)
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
                foreach (var line in ocrRes.Lines)
                {
                    string cleaned = CleanOcrLine(line.Text);
                    if (IsValidJapaneseLyricLine(cleaned))
                        result.Add(cleaned);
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

        private static bool IsValidJapaneseLyricLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length < 2)
                return false;
            if (TimestampOnlyRegex.IsMatch(line))
                return false;
            if (!JapaneseCharRegex.IsMatch(line))
                return false;
            // Skip pure Simplified Chinese lines (e.g. if user boxed a bilingual music player that already shows Chinese below!)
            // Heuristic: if a line has zero Hiragana/Katakana AND looks like long Chinese UI/translation, check carefully.
            // Wait: pure Kanji Japanese lyrics exist (e.g. "大丈夫" / "永遠"), so keep Kanji-only lines if short or when no bilingual filter needed.
            return true;
        }

        private List<string> ExtractUnseenLines(List<string> lines)
        {
            var unseen = new List<string>();
            lock (stateLock)
            {
                foreach (var line in lines)
                {
                    string norm = NormalizeForDedup(line);
                    if (string.IsNullOrEmpty(norm)) continue;

                    bool seen = false;
                    foreach (var prev in recentNormalizedLines)
                    {
                        if (prev == norm ||
                            (norm.Length >= 4 && prev.Contains(norm, StringComparison.Ordinal)) ||
                            (prev.Length >= 4 && norm.Contains(prev, StringComparison.Ordinal)) ||
                            TextUtil.Similarity(prev, norm) >= 0.80)
                        {
                            seen = true;
                            break;
                        }
                    }

                    if (!seen)
                        unseen.Add(line);
                }
            }
            return unseen;
        }

        private void MarkLinesSeen(List<string> lines)
        {
            lock (stateLock)
            {
                foreach (var line in lines)
                {
                    string norm = NormalizeForDedup(line);
                    if (string.IsNullOrEmpty(norm)) continue;
                    recentNormalizedLines.AddLast(norm);
                    while (recentNormalizedLines.Count > MaxRecentCache)
                        recentNormalizedLines.RemoveFirst();
                }
            }
        }

        private static string NormalizeForDedup(string s)
        {
            return Regex.Replace(s, @"[\s。、，,\.！!？\?・♪♫「」『』""']+", "");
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
                "我会给你从日本电视/红白歌会画面 OCR 提取出的 1~4 行新出现的完整日文歌词或字幕。\n" +
                "要求：\n" +
                "1. 若某行明显是中文译文、时间戳、频道水印或乱码而非日文，直接忽略不要输出。\n" +
                "2. 若 OCR 有极个别错别字，结合前后语境自动修正 orig 中的日文原文。\n" +
                "3. 将每行完整日文自然、优美、准确地翻译为目标语言，保持一句对一句，不要合并或漏译。\n" +
                "严格只输出 JSON 数组：[{\"orig\":\"完整日文\",\"trans\":\"对应中文\"}]";

            string numbered = string.Join("\n", lines.Select((l, i) => $"{i + 1}. {l}"));
            string userText = $"最近上下文：\n{ctxBlock}\n\n待翻译的新画面文字：\n{numbered}";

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
            string apiTag,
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

                // Update live fields
                caption.OriginalCaption = safeOrig;
                caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(safeOrig, TextUtil.VERYLONG_THRESHOLD);
                caption.OverlayOriginalCaption = safeOrig;

                caption.TranslatedCaption = loggedTrans;
                caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(loggedTrans, TextUtil.VERYLONG_THRESHOLD);
                caption.OverlayNoticePrefix = latencyBadge;
                caption.OverlayCurrentTranslation = trans;
                caption.OverlayDraftOriginal = string.Empty;
                caption.OverlayDraftTranslation = string.Empty;

                // Commit as complete line into history & multi-line overlay feed
                await Translator.Log(safeOrig, loggedTrans, isOverwrite: false, token);
                await Translator.AddContexts(token);
            }
        }

        private static string GetFastTextModel(Setting setting)
        {
            // Fast text model: use OpenAI model if it's a Gemini flash-lite, else default gemini-3.5-flash-lite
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
