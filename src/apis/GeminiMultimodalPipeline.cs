using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /// <summary>
    /// Serial 6-second rolling-window Gemini Audio pipeline:
    /// - Eliminates 3-way concurrent context race & duplicate translations.
    /// - Always provides 6s of continuous anti-aliased audio (ffmpeg SoXR + vocal boost)
    ///   so Gemini hears full Japanese SOV sentence structure.
    /// - Separates COMPLETE committed sentences (`confirmed`) from in-progress `draft`,
    ///   so only complete bilingual lines enter the stacked lyric feed & history.
    /// - Automatically yields to ScreenOcrPipeline when on-screen lyrics are active in OcrAudioAuto mode.
    /// </summary>
    public sealed class GeminiMultimodalPipeline : IDisposable
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(12)
        };

        private static readonly string[] FfmpegCandidates =
        [
            "ffmpeg",
            @"D:\ffmpeg\bin\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe"
        ];

        private readonly object audioLock = new();
        private byte[] rollingRing = Array.Empty<byte>();
        private int ringWritePos = 0;
        private int ringFilled = 0;
        private long newBytesSinceLastCall = 0;

        private readonly LinkedList<string> recentCommittedNorms = new();
        private const int MaxRecentNorms = 16;

        private WasapiLoopbackCapture? capture;
        private WaveFormat? captureFormat;
        private CancellationTokenSource? cts;
        private Task? workerTask;
        private string? resolvedFfmpeg;
        private bool isRunning = false;
        private volatile bool captureNeedsRestart = false;

        public bool IsRunning => isRunning;

        public void Start()
        {
            if (isRunning)
                return;

            resolvedFfmpeg = FindFfmpeg();
            cts = new CancellationTokenSource();
            isRunning = true;

            if (!TryInitCapture(reportError: true))
            {
                isRunning = false;
                return;
            }

            workerTask = Task.Run(() => SerialRollingLoopAsync(cts.Token));
        }

        private bool TryInitCapture(bool reportError)
        {
            try
            {
                if (capture != null)
                {
                    try
                    {
                        capture.DataAvailable -= OnAudioDataAvailable;
                        capture.RecordingStopped -= OnRecordingStopped;
                        capture.StopRecording();
                        capture.Dispose();
                    }
                    catch { }
                    capture = null;
                }

                capture = new WasapiLoopbackCapture();
                captureFormat = capture.WaveFormat;
                int bytesPerSec = Math.Max(1, captureFormat.AverageBytesPerSecond);
                // 6.5-second rolling ring buffer aligned to BlockAlign
                int ringSize = bytesPerSec * 6 + (bytesPerSec / 2);
                ringSize -= ringSize % Math.Max(1, captureFormat.BlockAlign);

                lock (audioLock)
                {
                    rollingRing = new byte[ringSize];
                    ringWritePos = 0;
                    ringFilled = 0;
                    newBytesSinceLastCall = 0;
                }

                captureNeedsRestart = false;
                capture.DataAvailable += OnAudioDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                capture.StartRecording();
                return true;
            }
            catch (Exception ex)
            {
                if (reportError)
                    UpdateError($"[ERROR] WASAPI 音频捕获失败: {ex.Message}");
                return false;
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (isRunning && !(cts?.IsCancellationRequested ?? true))
            {
                captureNeedsRestart = true;
            }
        }

        public void Stop()
        {
            if (!isRunning)
                return;
            isRunning = false;
            captureNeedsRestart = false;
            try { cts?.Cancel(); } catch { }
            try
            {
                if (capture != null)
                {
                    capture.DataAvailable -= OnAudioDataAvailable;
                    capture.RecordingStopped -= OnRecordingStopped;
                    capture.StopRecording();
                    capture.Dispose();
                    capture = null;
                }
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
            cts?.Dispose();
        }

        private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (!isRunning || Translator.LogOnlyFlag || e.BytesRecorded <= 0)
                return;

            lock (audioLock)
            {
                if (rollingRing.Length == 0) return;

                int srcOff = 0;
                int rem = e.BytesRecorded;
                while (rem > 0)
                {
                    int chunk = Math.Min(rem, rollingRing.Length - ringWritePos);
                    Buffer.BlockCopy(e.Buffer, srcOff, rollingRing, ringWritePos, chunk);
                    ringWritePos = (ringWritePos + chunk) % rollingRing.Length;
                    srcOff += chunk;
                    rem -= chunk;
                }

                ringFilled = Math.Min(rollingRing.Length, ringFilled + e.BytesRecorded);
                newBytesSinceLastCall += e.BytesRecorded;
            }
        }

        private byte[] SnapshotRollingWindow(out long freshBytes)
        {
            lock (audioLock)
            {
                freshBytes = newBytesSinceLastCall;
                newBytesSinceLastCall = 0;

                if (ringFilled == 0 || rollingRing.Length == 0)
                    return Array.Empty<byte>();

                byte[] result = new byte[ringFilled];
                if (ringFilled < rollingRing.Length)
                {
                    Buffer.BlockCopy(rollingRing, 0, result, 0, ringFilled);
                }
                else
                {
                    int firstPart = rollingRing.Length - ringWritePos;
                    Buffer.BlockCopy(rollingRing, ringWritePos, result, 0, firstPart);
                    Buffer.BlockCopy(rollingRing, 0, result, firstPart, ringWritePos);
                }
                return result;
            }
        }

        private async Task SerialRollingLoopAsync(CancellationToken token)
        {
            var fmt = captureFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            int bytesPerSec = Math.Max(1, fmt.AverageBytesPerSecond);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(150, token);
                    if (Translator.LogOnlyFlag)
                        continue;

                    // Auto-recover WASAPI loopback capture if device switched or stream invalidated
                    if (captureNeedsRestart || capture == null || capture.CaptureState != CaptureState.Capturing)
                    {
                        if (TryInitCapture(reportError: false))
                        {
                            fmt = captureFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                            bytesPerSec = Math.Max(1, fmt.AverageBytesPerSecond);
                        }
                        else
                        {
                            await Task.Delay(800, token);
                            continue;
                        }
                    }

                    var setting = Translator.Setting;
                    if (setting == null || !setting.UsesGeminiAudio)
                        continue;

                    // In OcrAudioAuto mode, yield immediately whenever on-screen lyrics are active!
                    if (setting.InputSource == "OcrAudioAuto" && Translator.ScreenOcrPipeline.HasRecentScreenText)
                        continue;

                    double strideSec = Math.Clamp(setting.GeminiChunkSeconds, 1.2, 4.5);
                    long neededNew = (long)(bytesPerSec * strideSec);

                    long availableNew;
                    lock (audioLock) { availableNew = newBytesSinceLastCall; }
                    if (availableNew < neededNew)
                        continue;

                    byte[] windowPcm = SnapshotRollingWindow(out _);
                    if (windowPcm.Length < bytesPerSec)
                        continue;

                    // Check RMS on the latest 2.5 seconds so we don't translate silence
                    int tailLen = Math.Min(windowPcm.Length, bytesPerSec * 2 + bytesPerSec / 2);
                    double rms = ComputeFloat32Rms(windowPcm, windowPcm.Length - tailLen, tailLen, fmt);
                    if (rms < 0.0028)
                        continue;

                    string apiKey = GetGeminiApiKey();
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        UpdateError("[ERROR] 请先在“接口配置 -> OpenAI”中填写你的 Gemini API Key");
                        await Task.Delay(1000, token);
                        continue;
                    }

                    byte[] wavBytes = ConvertToClean16kWav(windowPcm, fmt, setting.GeminiVocalBoost);
                    if (wavBytes.Length < 100)
                        continue;

                    string model = string.IsNullOrWhiteSpace(setting.GeminiDirectModel)
                        ? "gemini-3.6-flash"
                        : setting.GeminiDirectModel.Trim();

                    var sw = Stopwatch.StartNew();
                    var (confirmed, draftOrig, draftTrans) = await CallGeminiRollingAsync(
                        apiKey, model, setting.TargetLanguage, wavBytes, token);
                    sw.Stop();

                    if (token.IsCancellationRequested || Translator.LogOnlyFlag)
                        continue;

                    // Double-check OCR didn't take over while request was in flight
                    if (setting.InputSource == "OcrAudioAuto" && Translator.ScreenOcrPipeline.HasRecentScreenText)
                        continue;

                    var caption = Translator.Caption;
                    if (caption == null)
                        continue;

                    string latencyBadge = setting.MainWindow.LatencyShow ? $"[{sw.ElapsedMilliseconds} ms]" : string.Empty;

                    // 1. Commit only NEW, COMPLETE sentences to history & multi-line overlay feed
                    foreach (var (orig, trans) in confirmed)
                    {
                        if (string.IsNullOrWhiteSpace(trans) || IsDuplicateCommitted(orig, trans))
                            continue;

                        MarkCommitted(orig, trans);
                        string safeOrig = string.IsNullOrWhiteSpace(orig) ? "(Audio)" : orig;
                        string loggedTrans = string.IsNullOrEmpty(latencyBadge) ? trans : $"{latencyBadge} {trans}";

                        caption.OriginalCaption = safeOrig;
                        caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(safeOrig, TextUtil.VERYLONG_THRESHOLD);
                        caption.OverlayOriginalCaption = safeOrig;
                        caption.TranslatedCaption = loggedTrans;
                        caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(loggedTrans, TextUtil.VERYLONG_THRESHOLD);
                        caption.OverlayNoticePrefix = latencyBadge;
                        caption.OverlayCurrentTranslation = trans;

                        await Translator.Log(safeOrig, loggedTrans, isOverwrite: false, token);
                        await Translator.AddContexts(token);
                    }

                    // 2. Update in-place subtle draft preview (never written to history!)
                    if (!string.IsNullOrWhiteSpace(draftTrans) && !IsDuplicateCommitted(draftOrig, draftTrans))
                    {
                        caption.OverlayDraftOriginal = draftOrig;
                        caption.OverlayDraftTranslation = draftTrans;
                        caption.OverlayNoticePrefix = latencyBadge;
                    }
                    else if (confirmed.Count > 0)
                    {
                        caption.OverlayDraftOriginal = string.Empty;
                        caption.OverlayDraftTranslation = string.Empty;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // HttpClient timeout throws TaskCanceledException (subclass of OperationCanceledException).
                    // NEVER break the worker loop on a transient network timeout — keep translating!
                    if (Translator.Caption != null)
                        Translator.Caption.OverlayNoticePrefix = "[超时重试]";
                    try { await Task.Delay(300, token); } catch (OperationCanceledException) { break; }
                }
                catch (Exception ex)
                {
                    UpdateError($"[ERROR] Gemini Audio: {ex.Message}");
                    try { await Task.Delay(500, token); } catch (OperationCanceledException) { break; }
                }
            }
        }

        private bool IsDuplicateCommitted(string orig, string trans)
        {
            string normOrig = Normalize(orig);
            string normTrans = Normalize(trans);
            foreach (var prev in recentCommittedNorms)
            {
                if (!string.IsNullOrEmpty(normOrig) && (prev == normOrig ||
                    (normOrig.Length >= 4 && prev.Contains(normOrig, StringComparison.Ordinal)) ||
                    (prev.Length >= 4 && normOrig.Contains(prev, StringComparison.Ordinal)) ||
                    TextUtil.Similarity(prev, normOrig) >= 0.76))
                    return true;
                if (!string.IsNullOrEmpty(normTrans) && (prev == normTrans ||
                    (normTrans.Length >= 4 && prev.Contains(normTrans, StringComparison.Ordinal)) ||
                    (prev.Length >= 4 && normTrans.Contains(prev, StringComparison.Ordinal)) ||
                    TextUtil.Similarity(prev, normTrans) >= 0.76))
                    return true;
            }
            return false;
        }

        private void MarkCommitted(string orig, string trans)
        {
            string no = Normalize(orig);
            string nt = Normalize(trans);
            if (!string.IsNullOrEmpty(no)) recentCommittedNorms.AddLast(no);
            if (!string.IsNullOrEmpty(nt)) recentCommittedNorms.AddLast(nt);
            while (recentCommittedNorms.Count > MaxRecentNorms)
                recentCommittedNorms.RemoveFirst();
        }

        private static string Normalize(string s) =>
            string.IsNullOrWhiteSpace(s) ? "" : Regex.Replace(s, @"[\s。、，,\.！!？\?・♪♫「」『』""']+", "");

        private async Task<(List<(string orig, string trans)> confirmed, string draftOrig, string draftTrans)>
            CallGeminiRollingAsync(string apiKey, string model, string targetLang, byte[] wavBytes, CancellationToken token)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

            var ctxLines = new List<string>();
            if (Translator.Caption != null)
            {
                foreach (var entry in Translator.Caption.GetPreviousContexts(3))
                {
                    if (string.IsNullOrWhiteSpace(entry.TranslatedText) ||
                        entry.TranslatedText.Contains("[ERROR]") ||
                        entry.TranslatedText.Contains("[WARNING]"))
                        continue;
                    string cleanZh = RegexPatterns.NoticePrefix().Replace(entry.TranslatedText, "").Trim();
                    ctxLines.Add($"- {entry.SourceText} => {cleanZh}");
                }
            }
            string ctxBlock = ctxLines.Count > 0 ? string.Join("\n", ctxLines) : "(无)";

            string sysPrompt =
                $"你是顶级日语直播与演唱会同声传译员。目标语言：{targetLang}。\n" +
                "我会持续发给你一段【最近 6 秒的连续滚动音频】以及【已经输出锁定在屏幕上的历史完整句子】。\n" +
                "请严格遵守以下规则，彻底避免重复和碎片断句：\n" +
                "1. 先对照「已锁定历史句子」，跳过音频前半段里已经输出过的内容，绝对不要把历史句子的尾巴重复翻译！\n" +
                "2. 对于音频中新出现且【语义完整闭合】的句子（听完了完整主谓宾/完整乐句），放进 confirmed 数组，每项包含完整的日语原文 orig 和流畅自然的简体中文 trans（绝不混入日文假名）。\n" +
                "3. 如果音频最末尾还有一句【正在唱/说到一半还没说完的半句】，不要硬猜结尾，也不要放进 confirmed，只放进 draft_orig / draft_trans（若没听清或无半句则留空）。\n" +
                "4. 若本段全是静音/纯伴奏或全是已输出过的旧内容，confirmed 返回空数组，draft 返回空字符串。\n" +
                "严格只输出 JSON：{\"confirmed\":[{\"orig\":\"...\",\"trans\":\"...\"}],\"draft_orig\":\"\",\"draft_trans\":\"\"}";

            string thinkingLevel = model.Contains("3.8", StringComparison.OrdinalIgnoreCase) ? "low" : "minimal";
            object genConfig = model.Contains("2.5-flash-lite", StringComparison.OrdinalIgnoreCase)
                ? new { temperature = 0.1, maxOutputTokens = 320, responseMimeType = "application/json" }
                : new
                {
                    temperature = 0.1,
                    maxOutputTokens = 320,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingLevel }
                };

            var payload = new
            {
                systemInstruction = new { parts = new[] { new { text = sysPrompt } } },
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new object[]
                        {
                            new { text = $"已经锁定在屏幕上的历史句子（请勿重复）：\n{ctxBlock}\n\n请根据下面 6 秒滚动音频输出 JSON：" },
                            new { inlineData = new { mimeType = "audio/wav", data = Convert.ToBase64String(wavBytes) } }
                        }
                    }
                },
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
                return (new(), "", "");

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

            var confirmed = new List<(string, string)>();
            string draftOrig = "", draftTrans = "";
            try
            {
                using var parsed = JsonDocument.Parse(raw);
                var root = parsed.RootElement;
                if (root.TryGetProperty("confirmed", out var confEl) && confEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in confEl.EnumerateArray())
                    {
                        string o = item.TryGetProperty("orig", out var oe) ? (oe.GetString() ?? "").Trim() : "";
                        string tr = item.TryGetProperty("trans", out var te) ? (te.GetString() ?? "").Trim() : "";
                        if (!string.IsNullOrWhiteSpace(tr))
                            confirmed.Add((o, tr));
                    }
                }
                if (root.TryGetProperty("draft_orig", out var doEl))
                    draftOrig = (doEl.GetString() ?? "").Trim();
                if (root.TryGetProperty("draft_trans", out var dtEl))
                    draftTrans = (dtEl.GetString() ?? "").Trim();
            }
            catch { }

            return (confirmed, draftOrig, draftTrans);
        }

        private byte[] ConvertToClean16kWav(byte[] rawPcm, WaveFormat fmt, bool vocalBoost)
        {
            if (!string.IsNullOrEmpty(resolvedFfmpeg) && fmt.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                try { return ConvertWithFfmpeg(resolvedFfmpeg, rawPcm, fmt.SampleRate, fmt.Channels, vocalBoost); }
                catch { }
            }
            return ConvertWithAntiAliasedFallback(rawPcm, fmt);
        }

        private static byte[] ConvertWithFfmpeg(string ffmpegPath, byte[] floatPcm, int sampleRate, int channels, bool vocalBoost)
        {
            string filter = vocalBoost
                ? "aresample=16000:resampler=soxr,highpass=f=110,lowpass=f=7600"
                : "aresample=16000:resampler=soxr";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-hide_banner -loglevel error -f f32le -ar {sampleRate} -ac {channels} -i pipe:0 -ac 1 -af \"{filter}\" -acodec pcm_s16le -f wav pipe:1",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi) ?? throw new Exception("ffmpeg failed");
            using var outMs = new MemoryStream();
            var readTask = proc.StandardOutput.BaseStream.CopyToAsync(outMs);
            var errTask = proc.StandardError.ReadToEndAsync();

            proc.StandardInput.BaseStream.Write(floatPcm, 0, floatPcm.Length);
            proc.StandardInput.BaseStream.Flush();
            proc.StandardInput.Close();

            readTask.Wait(4000);
            errTask.Wait(1000);
            proc.WaitForExit(4000);

            if (proc.ExitCode != 0 || outMs.Length < 44)
                throw new Exception("ffmpeg error");
            return outMs.ToArray();
        }

        private static byte[] ConvertWithAntiAliasedFallback(byte[] rawPcm, WaveFormat fmt)
        {
            int channels = Math.Max(1, fmt.Channels);
            int sampleRate = Math.Max(8000, fmt.SampleRate);

            int frameCount = rawPcm.Length / (4 * channels);
            float[] mono = new float[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                float sum = 0f;
                int offset = i * 4 * channels;
                for (int c = 0; c < channels; c++)
                    sum += BitConverter.ToSingle(rawPcm, offset + c * 4);
                mono[i] = sum / channels;
            }

            double ratio = sampleRate / 16000.0;
            int outLen = Math.Max(1, (int)(mono.Length / ratio));
            int tapHalf = Math.Max(1, (int)Math.Round(ratio));
            short[] pcm16 = new short[outLen];

            for (int i = 0; i < outLen; i++)
            {
                int center = (int)(i * ratio);
                int start = Math.Max(0, center - tapHalf);
                int end = Math.Min(mono.Length - 1, center + tapHalf);
                float acc = 0f;
                for (int k = start; k <= end; k++) acc += mono[k];
                pcm16[i] = (short)Math.Clamp((int)(acc / (end - start + 1) * 32767f), short.MinValue, short.MaxValue);
            }

            using var ms = new MemoryStream(44 + pcm16.Length * 2);
            using var writer = new WaveFileWriter(ms, new WaveFormat(16000, 16, 1));
            byte[] bytes = new byte[pcm16.Length * 2];
            Buffer.BlockCopy(pcm16, 0, bytes, 0, bytes.Length);
            writer.Write(bytes, 0, bytes.Length);
            writer.Flush();
            return ms.ToArray();
        }

        private static double ComputeFloat32Rms(byte[] pcm, int offset, int length, WaveFormat fmt)
        {
            if (fmt.Encoding != WaveFormatEncoding.IeeeFloat || length < 4) return 0.05;
            int totalSamples = length / 4;
            int step = Math.Max(1, totalSamples / 1000);
            double sumSq = 0;
            int count = 0;
            for (int i = 0; i < totalSamples; i += step)
            {
                float v = BitConverter.ToSingle(pcm, offset + i * 4);
                sumSq += v * v;
                count++;
            }
            return count > 0 ? Math.Sqrt(sumSq / count) : 0;
        }

        private static string GetGeminiApiKey()
        {
            if (Translator.Setting?["OpenAI"] is OpenAIConfig oa && !string.IsNullOrWhiteSpace(oa.ApiKey))
                return oa.ApiKey.Trim();
            return Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim() ?? string.Empty;
        }

        private static string? FindFfmpeg()
        {
            foreach (var cand in FfmpegCandidates)
            {
                try
                {
                    if (cand != "ffmpeg" && !File.Exists(cand)) continue;
                    var psi = new ProcessStartInfo
                    {
                        FileName = cand, Arguments = "-version",
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    using var p = Process.Start(psi);
                    if (p != null && p.WaitForExit(2000) && p.ExitCode == 0) return cand;
                }
                catch { }
            }
            return null;
        }

        private static void UpdateError(string msg)
        {
            var c = Translator.Caption;
            if (c == null) return;
            c.DisplayTranslatedCaption = msg;
            c.OverlayCurrentTranslation = msg;
            c.OverlayNoticePrefix = string.Empty;
        }
    }
}
