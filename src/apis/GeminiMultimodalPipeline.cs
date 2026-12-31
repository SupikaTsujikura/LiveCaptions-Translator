using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    public sealed class GeminiMultimodalPipeline : IDisposable
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(18)
        };

        private static readonly string[] FfmpegCandidates =
        [
            "ffmpeg",
            @"D:\ffmpeg\bin\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe"
        ];

        private readonly object audioLock = new();
        private readonly Queue<byte[]> rawAudioQueue = new();
        private long queuedBytes = 0;

        private readonly SemaphoreSlim inflightSemaphore = new(3, 3);
        private readonly object stateLock = new();
        private long seqCounter = 0;
        private long lastDisplayedSeq = 0;
        private string lastTranslatedText = string.Empty;
        private string lastOriginalText = string.Empty;

        private WasapiLoopbackCapture? capture;
        private WaveFormat? captureFormat;
        private CancellationTokenSource? cts;
        private Task? schedulerTask;
        private string? resolvedFfmpeg;
        private bool isRunning = false;

        public bool IsRunning => isRunning;

        public void Start()
        {
            if (isRunning)
                return;

            resolvedFfmpeg = FindFfmpeg();
            cts = new CancellationTokenSource();
            isRunning = true;

            try
            {
                capture = new WasapiLoopbackCapture();
                captureFormat = capture.WaveFormat;
                capture.DataAvailable += OnAudioDataAvailable;
                capture.RecordingStopped += (_, _) => { };
                capture.StartRecording();
            }
            catch (Exception ex)
            {
                isRunning = false;
                Translator.Caption!.DisplayTranslatedCaption = $"[ERROR] WASAPI 音频捕获启动失败: {ex.Message}";
                return;
            }

            schedulerTask = Task.Run(() => SchedulerLoopAsync(cts.Token));
        }

        public void Stop()
        {
            if (!isRunning)
                return;
            isRunning = false;

            try { cts?.Cancel(); } catch { }
            try
            {
                if (capture != null)
                {
                    capture.DataAvailable -= OnAudioDataAvailable;
                    capture.StopRecording();
                    capture.Dispose();
                    capture = null;
                }
            }
            catch { }

            lock (audioLock)
            {
                rawAudioQueue.Clear();
                queuedBytes = 0;
            }
        }

        public void Dispose()
        {
            Stop();
            cts?.Dispose();
            inflightSemaphore.Dispose();
        }

        private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (!isRunning || Translator.LogOnlyFlag || e.BytesRecorded <= 0)
                return;

            byte[] copy = new byte[e.BytesRecorded];
            Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);

            lock (audioLock)
            {
                rawAudioQueue.Enqueue(copy);
                queuedBytes += copy.Length;
                // Safety cap (~25s) to prevent unbounded memory growth if paused/stalled
                long maxCap = (captureFormat?.AverageBytesPerSecond ?? 384000) * 25L;
                while (queuedBytes > maxCap && rawAudioQueue.Count > 1)
                {
                    queuedBytes -= rawAudioQueue.Dequeue().Length;
                }
            }
        }

        private async Task SchedulerLoopAsync(CancellationToken token)
        {
            byte[] overlapBytes = Array.Empty<byte>();
            var fmt = captureFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            int bytesPerSec = Math.Max(1, fmt.AverageBytesPerSecond);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(180, token);
                    if (Translator.LogOnlyFlag)
                        continue;

                    var setting = Translator.Setting;
                    if (setting == null || !setting.IsGeminiDirectMode)
                        continue;

                    double chunkSec = Math.Clamp(setting.GeminiChunkSeconds, 2.0, 6.0);
                    double overlapSec = Math.Min(1.2, chunkSec * 0.35);
                    int needBytes = (int)(bytesPerSec * chunkSec);

                    byte[]? freshPcm = null;
                    lock (audioLock)
                    {
                        if (queuedBytes >= needBytes)
                        {
                            using var ms = new MemoryStream(needBytes + 4096);
                            while (rawAudioQueue.Count > 0 && ms.Length < needBytes)
                            {
                                var blk = rawAudioQueue.Dequeue();
                                queuedBytes -= blk.Length;
                                ms.Write(blk, 0, blk.Length);
                            }
                            freshPcm = ms.ToArray();
                        }
                    }

                    if (freshPcm == null || freshPcm.Length == 0)
                        continue;

                    byte[] combined = new byte[overlapBytes.Length + freshPcm.Length];
                    if (overlapBytes.Length > 0)
                        Buffer.BlockCopy(overlapBytes, 0, combined, 0, overlapBytes.Length);
                    Buffer.BlockCopy(freshPcm, 0, combined, overlapBytes.Length, freshPcm.Length);

                    int keepOverlap = Math.Min(freshPcm.Length, (int)(bytesPerSec * overlapSec));
                    keepOverlap -= keepOverlap % Math.Max(1, fmt.BlockAlign);
                    overlapBytes = new byte[keepOverlap];
                    if (keepOverlap > 0)
                        Buffer.BlockCopy(freshPcm, freshPcm.Length - keepOverlap, overlapBytes, 0, keepOverlap);

                    // Capture screen region immediately at end of chunk so lyrics align tightly with audio
                    byte[]? jpegBytes = null;
                    if (setting.InputSource == "GeminiAudioVision" && !string.IsNullOrWhiteSpace(setting.CaptureRegion))
                    {
                        jpegBytes = CaptureRegionJpeg(setting.CaptureRegion);
                    }

                    // Silence check (float32 RMS) — only skip true silence if no vision frame is attached
                    double rms = ComputeFloat32Rms(combined, fmt);
                    if (rms < 0.0028 && jpegBytes == null)
                        continue;

                    long seq = Interlocked.Increment(ref seqCounter);
                    bool vocalBoost = setting.GeminiVocalBoost;
                    string model = string.IsNullOrWhiteSpace(setting.GeminiDirectModel)
                        ? "gemini-3.6-flash"
                        : setting.GeminiDirectModel.Trim();
                    string targetLang = setting.TargetLanguage;

                    // Dispatch concurrently so API latency NEVER blocks audio slicing or drops audio!
                    _ = Task.Run(() => ProcessChunkAsync(seq, combined, fmt, jpegBytes, vocalBoost, model, targetLang, token), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    await Task.Delay(300, token);
                }
            }
        }

        private async Task ProcessChunkAsync(
            long seq,
            byte[] rawPcm,
            WaveFormat fmt,
            byte[]? jpegBytes,
            bool vocalBoost,
            string model,
            string targetLang,
            CancellationToken token)
        {
            await inflightSemaphore.WaitAsync(token);
            try
            {
                string apiKey = GetGeminiApiKey();
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    UpdateCaptionError("[ERROR] 请先在“接口配置 -> OpenAI”中填写你的 Gemini API Key");
                    return;
                }

                byte[] wavBytes = ConvertToClean16kWav(rawPcm, fmt, vocalBoost);
                if (wavBytes.Length < 100)
                    return;

                var sw = Stopwatch.StartNew();
                var (origText, transText) = await CallGeminiMultimodalAsync(apiKey, model, targetLang, wavBytes, jpegBytes, token);
                sw.Stop();

                if (token.IsCancellationRequested || Translator.LogOnlyFlag)
                    return;

                if (string.IsNullOrWhiteSpace(transText) && string.IsNullOrWhiteSpace(origText))
                    return;

                bool shouldLog = false;
                string finalOrig = origText;
                string finalTrans = transText;

                lock (stateLock)
                {
                    // Drop out-of-order late results
                    if (seq < lastDisplayedSeq)
                        return;
                    lastDisplayedSeq = seq;

                    // Deduplicate identical consecutive translations (e.g. static screen lyrics)
                    if (!string.IsNullOrWhiteSpace(finalTrans) &&
                        string.Equals(finalTrans, lastTranslatedText, StringComparison.Ordinal))
                    {
                        return;
                    }

                    lastOriginalText = finalOrig;
                    lastTranslatedText = finalTrans;
                    shouldLog = true;
                }

                if (!shouldLog)
                    return;

                string latencyPrefix = Translator.Setting?.MainWindow.LatencyShow == true
                    ? $"[{sw.ElapsedMilliseconds,4} ms] "
                    : string.Empty;
                string decoratedTrans = latencyPrefix + finalTrans;

                var caption = Translator.Caption;
                if (caption != null)
                {
                    if (!string.IsNullOrWhiteSpace(finalOrig))
                    {
                        caption.OriginalCaption = finalOrig;
                        caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(finalOrig, TextUtil.VERYLONG_THRESHOLD);
                        caption.OverlayOriginalCaption = finalOrig;
                    }

                    caption.TranslatedCaption = decoratedTrans;
                    caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(decoratedTrans, TextUtil.VERYLONG_THRESHOLD);
                    caption.OverlayNoticePrefix = latencyPrefix.Trim();
                    caption.OverlayCurrentTranslation = finalTrans;
                }

                string sourceForLog = string.IsNullOrWhiteSpace(finalOrig) ? "(Audio/Screen)" : finalOrig;
                bool isOverwrite = await Translator.IsOverwrite(sourceForLog, token);
                if (!isOverwrite)
                    await Translator.AddContexts(token);
                await Translator.Log(sourceForLog, decoratedTrans, isOverwrite, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                UpdateCaptionError($"[ERROR] Gemini Direct: {ex.Message}");
            }
            finally
            {
                inflightSemaphore.Release();
            }
        }

        private static void UpdateCaptionError(string errorText)
        {
            var caption = Translator.Caption;
            if (caption == null) return;
            caption.TranslatedCaption = errorText;
            caption.DisplayTranslatedCaption = errorText;
            caption.OverlayNoticePrefix = string.Empty;
            caption.OverlayCurrentTranslation = errorText;
        }

        private async Task<(string orig, string trans)> CallGeminiMultimodalAsync(
            string apiKey,
            string model,
            string targetLang,
            byte[] wavBytes,
            byte[]? jpegBytes,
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
                    ctxLines.Add($"- 原文: {entry.SourceText} | 译文: {cleanZh}");
                }
            }
            string ctxBlock = ctxLines.Count > 0 ? string.Join("\n", ctxLines) : "（无）";

            bool hasVision = jpegBytes != null && jpegBytes.Length > 0;
            string systemInstruction = hasVision
                ? $"你是顶级实时电视直播与演唱会（如 NHK 红白歌合战）音画同传译员。目标语言：{targetLang}。\n" +
                  "每次我会提供：1) 刚刚 3~5 秒的直播音频；2) 同一时刻画面歌词/字幕区域的截图；3) 最近 1~2 句上下文。\n" +
                  "请严格遵守：\n" +
                  "1. 如果画面截图里出现清晰的官方歌词或日文字幕（テロップ），【必须以画面上的文字为准】作为最高可信度依据，结合音频判断正在唱/新出现的那一句，避免听错同音词。\n" +
                  "2. 如果画面里没有文字（如主持人串场、嘉宾聊天、即兴互动），则直接从音频中精准辨听人声。\n" +
                  "3. 只输出【新出现】的句子，不要重复上一句已经完整翻译过的内容；但如果当前句子还在推进或有新半句，请正常输出。\n" +
                  "4. 将原文自然、信达雅地翻译为目标语言。只有在确认纯静音/纯间奏无人声且画面也无新歌词时，才返回空字符串。\n" +
                  "严格只输出 JSON：{\"orig\":\"...\",\"trans\":\"...\"}"
                : $"你是顶级实时日语歌曲与直播同声传译员（擅长强伴奏现场演唱与综艺对话）。目标语言：{targetLang}。\n" +
                  "每次我会提供一段 3~5 秒的直播音频以及最近 1~2 句上下文。\n" +
                  "请严格遵守：\n" +
                  "1. 仔细从背景伴奏中提取主唱人声或主持人说话，结合歌曲语境和上下文修正同音词。\n" +
                  "2. 只输出本段中【新出现】的日语原文和自然流畅的中文译文，避免机械重复上一句已翻完的内容。\n" +
                  "3. 只要听到了人声/歌声就请翻译出来；只有纯静音或纯无词伴奏时才返回空字符串。\n" +
                  "严格只输出 JSON：{\"orig\":\"...\",\"trans\":\"...\"}";

            var parts = new List<object>
            {
                new { text = $"最近已显示的上下文：\n{ctxBlock}\n\n请根据本次音频{(hasVision ? "与画面歌词截图" : "")}输出 JSON：" },
                new
                {
                    inlineData = new
                    {
                        mimeType = "audio/wav",
                        data = Convert.ToBase64String(wavBytes)
                    }
                }
            };

            if (hasVision)
            {
                parts.Add(new
                {
                    inlineData = new
                    {
                        mimeType = "image/jpeg",
                        data = Convert.ToBase64String(jpegBytes!)
                    }
                });
            }

            // Pick fastest supported thinking level per model
            string thinkingLevel = model.Contains("3.8", StringComparison.OrdinalIgnoreCase) ? "low" : "minimal";
            object generationConfig = model.Contains("2.5-flash-lite", StringComparison.OrdinalIgnoreCase)
                ? new
                {
                    temperature = 0.1,
                    maxOutputTokens = 240,
                    responseMimeType = "application/json"
                }
                : new
                {
                    temperature = 0.1,
                    maxOutputTokens = 240,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingLevel }
                };

            var payload = new
            {
                systemInstruction = new { parts = new[] { new { text = systemInstruction } } },
                contents = new[] { new { role = "user", parts } },
                generationConfig
            };

            string jsonPayload = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-goog-api-key", apiKey);

            using var resp = await httpClient.SendAsync(req, token);
            string body = await resp.Content.ReadAsStringAsync(token);
            if (!resp.IsSuccessStatusCode)
            {
                string snippet = body.Length > 150 ? body.Substring(0, 150) : body;
                throw new Exception($"HTTP {(int)resp.StatusCode} - {snippet}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0)
                return (string.Empty, string.Empty);

            var respParts = cands[0].GetProperty("content").GetProperty("parts");
            var sb = new StringBuilder();
            foreach (var p in respParts.EnumerateArray())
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

            try
            {
                using var parsed = JsonDocument.Parse(raw);
                string orig = parsed.RootElement.TryGetProperty("orig", out var oEl) ? (oEl.GetString() ?? "").Trim() : "";
                string trans = parsed.RootElement.TryGetProperty("trans", out var trEl) ? (trEl.GetString() ?? "").Trim() : "";
                return (orig, trans);
            }
            catch
            {
                return (string.Empty, raw);
            }
        }

        private byte[] ConvertToClean16kWav(byte[] rawPcm, WaveFormat fmt, bool vocalBoost)
        {
            if (!string.IsNullOrEmpty(resolvedFfmpeg) && fmt.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                try
                {
                    return ConvertWithFfmpeg(resolvedFfmpeg, rawPcm, fmt.SampleRate, fmt.Channels, vocalBoost);
                }
                catch { }
            }
            return ConvertWithAntiAliasedFallback(rawPcm, fmt);
        }

        private static byte[] ConvertWithFfmpeg(string ffmpegPath, byte[] floatPcm, int sampleRate, int channels, bool vocalBoost)
        {
            // Center-channel mono mix (0.5*L+0.5*R boosts center vocals vs wide stereo instruments)
            // + SoXR anti-aliasing resampler to 16kHz + optional vocal band-pass filter (110Hz-7600Hz)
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

            using var proc = Process.Start(psi) ?? throw new Exception("ffmpeg failed to start");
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
                throw new Exception("ffmpeg non-zero exit");

            return outMs.ToArray();
        }

        private static byte[] ConvertWithAntiAliasedFallback(byte[] rawPcm, WaveFormat fmt)
        {
            int channels = Math.Max(1, fmt.Channels);
            int sampleRate = Math.Max(8000, fmt.SampleRate);

            float[] mono;
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                int frameCount = rawPcm.Length / (4 * channels);
                mono = new float[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    float sum = 0f;
                    int offset = i * 4 * channels;
                    for (int c = 0; c < channels; c++)
                        sum += BitConverter.ToSingle(rawPcm, offset + c * 4);
                    mono[i] = sum / channels;
                }
            }
            else
            {
                int frameCount = rawPcm.Length / (2 * channels);
                mono = new float[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    float sum = 0f;
                    int offset = i * 2 * channels;
                    for (int c = 0; c < channels; c++)
                        sum += BitConverter.ToInt16(rawPcm, offset + c * 2) / 32768f;
                    mono[i] = sum / channels;
                }
            }

            // Simple moving-average low-pass anti-aliasing filter before decimation to 16kHz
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
                for (int k = start; k <= end; k++)
                    acc += mono[k];
                float avg = acc / (end - start + 1);
                pcm16[i] = (short)Math.Clamp((int)(avg * 32767f), short.MinValue, short.MaxValue);
            }

            using var ms = new MemoryStream(44 + pcm16.Length * 2);
            using var writer = new WaveFileWriter(ms, new WaveFormat(16000, 16, 1));
            byte[] bytes = new byte[pcm16.Length * 2];
            Buffer.BlockCopy(pcm16, 0, bytes, 0, bytes.Length);
            writer.Write(bytes, 0, bytes.Length);
            writer.Flush();
            return ms.ToArray();
        }

        private static double ComputeFloat32Rms(byte[] pcm, WaveFormat fmt)
        {
            if (fmt.Encoding != WaveFormatEncoding.IeeeFloat || pcm.Length < 4)
                return 0.05;
            int totalSamples = pcm.Length / 4;
            int step = Math.Max(1, totalSamples / 1500);
            double sumSq = 0;
            int count = 0;
            for (int i = 0; i < totalSamples; i += step)
            {
                float v = BitConverter.ToSingle(pcm, i * 4);
                sumSq += v * v;
                count++;
            }
            return count > 0 ? Math.Sqrt(sumSq / count) : 0;
        }

        private static byte[]? CaptureRegionJpeg(string regionStr)
        {
            try
            {
                var parts = regionStr.Split(',');
                if (parts.Length != 4) return null;
                int x = int.Parse(parts[0].Trim());
                int y = int.Parse(parts[1].Trim());
                int w = int.Parse(parts[2].Trim());
                int h = int.Parse(parts[3].Trim());
                if (w < 20 || h < 20) return null;

                using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }

                // Scale down if wider than 960px to keep token usage & upload fast while preserving sharp text
                Bitmap finalBmp = bmp;
                Bitmap? resized = null;
                if (w > 960)
                {
                    int nw = 960;
                    int nh = Math.Max(20, (int)Math.Round(h * (960.0 / w)));
                    resized = new Bitmap(nw, nh, PixelFormat.Format24bppRgb);
                    using var rg = Graphics.FromImage(resized);
                    rg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    rg.DrawImage(bmp, 0, 0, nw, nh);
                    finalBmp = resized;
                }

                try
                {
                    using var ms = new MemoryStream();
                    var jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
                    finalBmp.Save(ms, jpegCodec, ep);
                    return ms.ToArray();
                }
                finally
                {
                    resized?.Dispose();
                }
            }
            catch
            {
                return null;
            }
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
                    if (cand != "ffmpeg" && !File.Exists(cand))
                        continue;
                    var psi = new ProcessStartInfo
                    {
                        FileName = cand,
                        Arguments = "-version",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var p = Process.Start(psi);
                    if (p != null && p.WaitForExit(2000) && p.ExitCode == 0)
                        return cand;
                }
                catch { }
            }
            return null;
        }
    }
}
