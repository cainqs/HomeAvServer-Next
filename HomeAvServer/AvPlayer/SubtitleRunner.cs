using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Managers.Helper;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 「字幕生成」作业：对一部 AV 视频，走本地链路产出带中文字幕的 -C.mkv。
/// 默认引擎 WhisperJAV（CrispASR parakeet GGUF @ Apple GPU，自带场景/VAD/抗幻觉后处理）转写 ja →
/// srt 转 seg.txt → local_translate.py(Ollama qwen 无审查，术语表+风格库，覆盖校验+补译) 译中 →
/// ffmpeg 封装 -C.mkv，内容不出本机。engine=mw 可回退 MacWhisper 分块转写。
/// 由 ManagementApi 经 OperationRunner 后台运行，进度经 GET /api/operation/{opId} 轮询。
/// </summary>
public static class SubtitleRunner
{
    // —— 本机运行工具/库（可用环境变量覆盖；默认按用户主目录布局）——
    private static readonly string HomeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string FFmpeg = Environment.GetEnvironmentVariable("HOMEAV_FFMPEG") ?? "/opt/homebrew/bin/ffmpeg";
    private static readonly string FFprobe = Environment.GetEnvironmentVariable("HOMEAV_FFPROBE") ?? "/opt/homebrew/bin/ffprobe";
    private static readonly string Mw = Environment.GetEnvironmentVariable("HOMEAV_MW") ?? "/opt/homebrew/bin/mw";
    private static readonly string Python3 = Environment.GetEnvironmentVariable("HOMEAV_PYTHON3") ?? "/usr/bin/python3";
    private static string ResolveScriptsDir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("HOMEAV_SUBTITLE_SCRIPTS");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "scripts", "avsub"));
        candidates.Add(Path.Combine(HomeDir, "Code", "HomeAvServer-Next", "scripts", "avsub"));
        candidates.Add(Path.Combine(HomeDir, "Code", "HomeAvServer", "scripts", "avsub"));
        candidates.Add(Path.Combine(HomeDir, "HomeAvServer", "scripts", "avsub"));
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(Path.Combine(c, "local_translate.py"))) return c;
        }
        return candidates[0] ?? Path.Combine(HomeDir, "HomeAvServer", "scripts", "avsub");
    }
    private static readonly string ScriptsDir = ResolveScriptsDir();
    private static readonly string TranslatePy = Path.Combine(ScriptsDir, "local_translate.py");
    private static readonly string StyleRef = Path.Combine(ScriptsDir, "style-ref-example.json");
    private static readonly string TermsRef = Path.Combine(ScriptsDir, "terms.json");
    private const string WhisperModel = "whisperkit:openai_whisper-large-v3-v20240930";
    private static string ResolveWhisperJav()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_WHISPERJAV");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        // WhisperJAV venv 收拢在项目 runtime/whisperjav（部署只替换 publish/.../engine，不会影响它）
        var project = Path.Combine(HomeDir, "Code", "HomeAvServer-Next", "runtime", "whisperjav", "bin", "whisperjav");
        if (File.Exists(project)) return project;
        return Path.Combine(HomeDir, "venvs", "whisperjav", "bin", "whisperjav");
    }
    private static readonly string WhisperJav = ResolveWhisperJav();
    private const string WhisperJavPipeline = "parakeet-crispasr"; // GGUF CrispASR，Apple GPU (Metal)
    private const int Steps = 5;
    private const double TranscribeChunkSec = 600; // 每 10 分钟一块（防 Whisper 长片覆盖退化）

    private static string ResolveSubtitleLogDir()
    {
        var data = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
        if (string.IsNullOrWhiteSpace(data))
        {
            if (OperatingSystem.IsWindows())
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
            else if (OperatingSystem.IsMacOS())
                data = Path.Combine(HomeDir, "Library", "Application Support", "HomeAvServer");
            else
                data = Path.Combine(HomeDir, ".local", "share", "HomeAvServer");
        }
        var dir = Path.Combine(data, "subtitle-logs");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    public static string? WorkDir;

    /// <summary>Whisper 在 AV 音轨上常凭空编造的幻听句（整条/开头匹配这些前缀时丢弃）。</summary>
    private static readonly string[] WhisperHallucinationPrefixes =
    {
        "おやすみな", "お休みな", "ご視聴ありがとう", "チャンネル登録",
    };

    private sealed class SrtCue
    {
        public double Start;
        public double End;
        public string Text = "";
    }

    private static readonly Regex SrtTimeRe = new(
        @"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{3})",
        RegexOptions.Compiled);

    private static double ParseTime(Match m, int offset)
    {
        return int.Parse(m.Groups[offset].Value) * 3600
             + int.Parse(m.Groups[offset + 1].Value) * 60
             + int.Parse(m.Groups[offset + 2].Value)
             + int.Parse(m.Groups[offset + 3].Value) / 1000.0;
    }

    private static string FormatTime(double sec)
    {
        if (sec < 0) sec = 0;
        var ms = (int)Math.Round(sec * 1000);
        var h = ms / 3600000; ms %= 3600000;
        var m = ms / 60000; ms %= 60000;
        var s = ms / 1000;
        return $"{h:00}:{m:00}:{s:00},{ms % 1000:000}";
    }

    private static List<SrtCue> ParseSrt(string path)
    {
        var cues = new List<SrtCue>();
        if (!File.Exists(path)) return cues;
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
        {
            var m = SrtTimeRe.Match(lines[i]);
            if (!m.Success) continue;
            var texts = new List<string>();
            for (var j = i + 1; j < lines.Length && !string.IsNullOrWhiteSpace(lines[j]); j++)
                texts.Add(lines[j].Trim());
            if (texts.Count > 0)
            {
                cues.Add(new SrtCue
                {
                    Start = ParseTime(m, 1),
                    End = ParseTime(m, 5),
                    Text = string.Join(" ", texts),
                });
            }
        }
        return cues;
    }

    private static void WriteSrt(string path, List<SrtCue> cues)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var c in cues)
        {
            n++;
            sb.Append(n).Append('\n')
              .Append(FormatTime(c.Start)).Append(" --> ").Append(FormatTime(c.End)).Append('\n')
              .Append(c.Text).Append("\n\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static bool IsHallucination(string text)
    {
        var t = text.Trim().TrimEnd('。', '．', '.', '!', '！', ' ');
        foreach (var p in WhisperHallucinationPrefixes)
            if (t.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    private static async Task<double> GetDurationAsync(string path, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FFprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return 0;
        var outText = await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        double.TryParse(outText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d);
        return d;
    }

    /// <summary>分块转写：每 10min 一块分别 mw transcribe，按块偏移平移时间戳合并 → 写 ja.srt。返回合并后的段数。</summary>
    private static async Task<int> TranscribeChunkedAsync(string audioWav, string jaSrt, OperationStatus op, string label, CancellationToken ct)
    {
        var dur = await GetDurationAsync(audioWav, ct);
        var nChunks = Math.Max(1, (int)Math.Ceiling(dur / TranscribeChunkSec));
        var merged = new List<SrtCue>();
        var dropped = 0;
        for (var ci = 0; ci < nChunks; ci++)
        {
            var start = ci * TranscribeChunkSec;
            var len = Math.Min(TranscribeChunkSec, Math.Max(0.1, dur - start));
            var chunkWav = Path.Combine(Path.GetDirectoryName(jaSrt)!, $"chunk_{ci}.wav");
            var chunkSrt = Path.Combine(Path.GetDirectoryName(jaSrt)!, $"chunk_{ci}.srt");
            await RunAsync(FFmpeg, new[]
            {
                "-y", "-ss", start.ToString(CultureInfo.InvariantCulture), "-t", len.ToString(CultureInfo.InvariantCulture),
                "-i", audioWav, "-ar", "16000", "-ac", "1", chunkWav
            }, ct);
            await RunAsync(Mw, new[]
            {
                "transcribe", "--model", WhisperModel, "--language", "ja", "--format", "srt", "-o", chunkSrt, chunkWav
            }, ct, timeoutMs: 0);
            var cues = ParseSrt(chunkSrt);
            foreach (var c in cues)
            {
                if (IsHallucination(c.Text)) { dropped++; continue; }
                c.Start += start;
                c.End += start;
                merged.Add(c);
            }
            File.Delete(chunkWav);
            op.CurrentInfo = $"{label} · ② 转写 {ci + 1}/{nChunks} 块…";
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ② 转写块 {ci + 1}/{nChunks}（本块 {cues.Count} 段）");
        }
        merged.Sort((a, b) => a.Start.CompareTo(b.Start));
        WriteSrt(jaSrt, merged);
        if (dropped > 0)
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ② 过滤 Whisper 幻听/套话 {dropped} 条");
        return merged.Count;
    }

    /// <summary>
    /// 音频预检：在启动 WhisperJAV 前用 ffmpeg 试解码前 5 秒音频，避免损坏/无音轨文件在场景检测阶段以晦涩错误失败。
    /// 遇到瞬时挂载/读取异常时自动重试 3 次。
    /// </summary>
    private static async Task PreflightAudioAsync(string videoPath, string outDir, OperationStatus op, CancellationToken ct)
    {
        var probeWav = Path.Combine(outDir, "preflight.wav");
        var lastReason = "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { if (File.Exists(probeWav)) File.Delete(probeWav); } catch { }
            try
            {
                var err = await RunAsync(FFmpeg, new[]
                {
                    "-v", "error", "-y", "-i", videoPath,
                    "-vn", "-ac", "1", "-ar", "16000", "-t", "5", probeWav
                }, ct, timeoutMs: 30000);
                var len = File.Exists(probeWav) ? new FileInfo(probeWav).Length : 0;
                if (len >= 8000) // 至少约 0.25 秒有效 PCM 数据
                {
                    op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   音频预检通过（解码 {len / 1024} KB）");
                    try { File.Delete(probeWav); } catch { }
                    return;
                }
                lastReason = $"解码输出为空或过短（{len} 字节）";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastReason = ex.Message;
            }
            if (attempt < 2)
            {
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ⚠️ 音频预检失败，2 秒后重试（{attempt + 1}/3）：{Tail(lastReason)}");
                await Task.Delay(2000, ct);
            }
        }
        throw new InvalidOperationException(
            $"音频预检失败：无法从视频解码出有效音频（文件可能损坏、不完整或没有音轨）：{Tail(lastReason, 500)}");
    }

    /// <summary>
    /// WhisperJAV 转写：直接对视频跑 whisperjav（GGUF CrispASR，Apple GPU），输出 ja srt 并复制为 jaSrt。
    /// WhisperJAV 自带场景分段 + VAD + 抗幻觉后处理，对 JAV 音轨比裸 Whisper 强。返回段数。
    /// </summary>
    private static async Task<int> TranscribeWhisperJavAsync(string videoPath, string outDir, string jaSrt, OperationStatus op, string label, CancellationToken ct, int attempt = 0)
    {
        Step(op, label, 1, "① WhisperJAV 转写日语音轨 (CrispASR, Apple GPU)…");
        // 每个任务独立 WhisperJAV 临时目录：避免与残留/并发任务共用默认 /tmp/whisperjav
        // （否则会报 "another WhisperJAV run is using the working folder" 并互相删文件导致残缺输出）
        var wjTemp = Path.Combine(outDir, "whisperjav-temp");
        try { Directory.CreateDirectory(wjTemp); } catch { }
        var args = new List<string>
        {
            videoPath, "--ensemble", "--pass1-pipeline", WhisperJavPipeline,
            "--output-dir", outDir, "--output-format", "srt", "--log-level", "INFO",
            "--temp-dir", wjTemp
        };
        // 国内网络可用环境变量指定镜像端点（如 https://hf-mirror.com）
        var hfEndpoint = Environment.GetEnvironmentVariable("WHISPERJAV_HF_ENDPOINT");
        if (!string.IsNullOrWhiteSpace(hfEndpoint))
        {
            args.Add("--hf-endpoint");
            args.Add(hfEndpoint);
        }

        var wjLog = Path.Combine(ResolveSubtitleLogDir(), $"whisperjav-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var e = await RunAsync(WhisperJav, args.ToArray(), ct, timeoutMs: 0, failureLogFile: wjLog);

        var files = Directory.GetFiles(outDir, "*.srt");
        var produced = files.FirstOrDefault(f => f.EndsWith(".merged.whisperjav.srt", StringComparison.OrdinalIgnoreCase))
                       ?? files.FirstOrDefault(f => f.EndsWith(".pass1.srt", StringComparison.OrdinalIgnoreCase))
                       ?? files.FirstOrDefault(f => f.EndsWith(".whisperjav.srt", StringComparison.OrdinalIgnoreCase))
                       ?? files.FirstOrDefault(f => f.EndsWith(".ja.srt", StringComparison.OrdinalIgnoreCase));
        if (produced == null || new FileInfo(produced).Length == 0)
            throw new InvalidOperationException("WhisperJAV 未产出 srt：" + Tail(e));

        var cues = ParseSrt(produced);
        var kept = new List<SrtCue>();
        var dropped = 0;
        foreach (var c in cues)
        {
            if (IsHallucination(c.Text)) { dropped++; continue; }
            kept.Add(c);
        }
        // 覆盖率校验：避免 WhisperJAV 只转写开头几分钟却静默成功（例如 VDD-132 仅 91 段 / 覆盖到 8 分钟）
        var dur = await GetDurationAsync(videoPath, ct);
        var lastEnd = kept.Count > 0 ? kept.Max(c => c.End) : 0;
        if (dur > 120 && lastEnd < dur * 0.4)
        {
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ⚠️ WhisperJAV 转写覆盖不完整：仅 {kept.Count} 段 / 覆盖到 {TimeSpan.FromSeconds(lastEnd):hh\\:mm\\:ss}（总时长 {TimeSpan.FromSeconds(dur):hh\\:mm\\:ss}）");
            if (attempt < 1)
            {
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ① 自动重试 WhisperJAV 转写一次…");
                try { foreach (var f in Directory.GetFiles(outDir, "*.srt")) File.Delete(f); } catch { }
                return await TranscribeWhisperJavAsync(videoPath, outDir, jaSrt, op, label, ct, attempt + 1);
            }
            throw new InvalidOperationException($"WhisperJAV 转写覆盖不完整：仅到 {TimeSpan.FromSeconds(lastEnd):hh\\:mm\\:ss} / 总时长 {TimeSpan.FromSeconds(dur):hh\\:mm\\:ss}，已放弃生成不完整字幕");
        }
        WriteSrt(jaSrt, kept);
        op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ① WhisperJAV 产出 {kept.Count} 段" + (dropped > 0 ? $"（过滤幻听 {dropped} 条）" : ""));
        return kept.Count;
    }

    /// <summary>当前步骤；CurrentInfo 带文件名（UI 进度条显示正在处理的文件）。</summary>
    private static void Step(OperationStatus op, string label, int step, string info)
    {
        op.Current = step;
        op.CurrentInfo = $"{label} · {info}";
        op.Logs.Add($"[{DateTime.Now:HH:mm:ss}] {info}");
    }

    private static string Tail(string s, int max = 300)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var lines = s.Replace("\r", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return "";
        var last = lines[^1];
        return last.Length <= max ? last : last[^max..];
    }

    /// <summary>字幕生成成功后：把源视频同目录同名封面复制为 -C 视频的同名封面（幂等；失败不影响任务）。</summary>
    private static void TryCopySubtitleCover(string src, string outFile, OperationStatus op)
    {
        try
        {
            if (!File.Exists(outFile) || new FileInfo(outFile).Length == 0) return;
            var dir = Path.GetDirectoryName(outFile) ?? ".";
            var outStem = Path.GetFileNameWithoutExtension(outFile);
            // 已有任意封面则跳过
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png" })
            {
                var existing = Path.Combine(dir, outStem + ext);
                if (File.Exists(existing) && new FileInfo(existing).Length > 0) return;
            }
            var srcCover = Utility.ResolveLocalCoverPath(src);
            if (string.IsNullOrWhiteSpace(srcCover) || !File.Exists(srcCover)) return;
            var extOut = Path.GetExtension(srcCover);
            var dest = Path.ChangeExtension(outFile, extOut);
            if (File.Exists(dest)) return;
            File.Copy(srcCover, dest);
            op?.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   已复制同名封面：{Path.GetFileName(srcCover)} → {Path.GetFileName(dest)}");
        }
        catch (Exception ex)
        {
            op?.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ⚠️ 复制 -C 同名封面失败（不影响字幕任务）：{ex.Message}");
        }
    }

    public static async Task RunAsync(OperationStatus op, string videoPath, CancellationToken ct, string engine = null)
    {
        op.Current = 0;
        var src = Path.GetFullPath(videoPath);
        if (!File.Exists(src)) throw new FileNotFoundException($"视频不存在: {src}");
        var srcName = Path.GetFileNameWithoutExtension(src);
        var label = Path.GetFileName(src);
        op.Files = new { name = label, path = src };
        var outDir = Path.GetDirectoryName(src) ?? ".";
        var outFile = Path.Combine(outDir, srcName + "-C.mkv");
        if (File.Exists(outFile))
        {
            op.CurrentInfo = $"{label} · 已存在 {Path.GetFileName(outFile)}，跳过（如需重新生成请先手动删除）";
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}] {op.CurrentInfo}");
            return;
        }

        // 转写引擎：whisperjav（默认，若已安装）| mw（MacWhisper 分块，兜底）
        var wantMw = string.Equals(engine, "mw", StringComparison.OrdinalIgnoreCase) || string.Equals(engine, "macwhisper", StringComparison.OrdinalIgnoreCase);
        var useWj = !wantMw && File.Exists(WhisperJav);
        op.Total = useWj ? 3 : Steps;

        var wd = Path.Combine(Path.GetTempPath(), "avsub-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(wd);
        WorkDir = wd;
        var sw = Stopwatch.StartNew();
        var keepWorkDir = false;
        try
        {
            var jaSrt = Path.Combine(wd, "ja.srt");
            int nTranscribed;
            Step(op, label, 1, "① 音频预检（解码前 5 秒音轨）…");
            await PreflightAudioAsync(src, wd, op, ct);
            if (useWj)
            {
                // ① WhisperJAV 转写（GGUF CrispASR @ Apple GPU）
                nTranscribed = await TranscribeWhisperJavAsync(src, wd, jaSrt, op, label, ct);
                if (nTranscribed == 0 || !File.Exists(jaSrt))
                    throw new InvalidOperationException("WhisperJAV 未产出可用字幕");
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ① 完成 ({sw.Elapsed.TotalSeconds:F1}s)，共 {nTranscribed} 段");
                Step(op, label, 1, $"① 转写完成（{nTranscribed} 段）");
                sw.Restart();
            }
            else
            {
                // 1) 提音轨
                Step(op, label, 1, "① 提取音轨 (ffmpeg 16k/单声道 wav)…");
                var e1 = await RunAsync(FFmpeg, new[] { "-y", "-i", src, "-ar", "16000", "-ac", "1", "-vn", Path.Combine(wd, "audio.wav") }, ct);
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ① 完成 ({sw.Elapsed.TotalSeconds:F1}s) {Tail(e1)}");
                sw.Restart();

                // 2) 转写 ja（分块 10min/块，防 Whisper 长片覆盖退化 + 过滤幻听）
                Step(op, label, 2, "② MacWhisper 转写日语音轨 (large-v3, 分块)…");
                var audioWav = Path.Combine(wd, "audio.wav");
                nTranscribed = await TranscribeChunkedAsync(audioWav, jaSrt, op, label, ct);
                if (!File.Exists(jaSrt) || new FileInfo(jaSrt).Length == 0 || nTranscribed == 0)
                    throw new InvalidOperationException("转写未产出 srt（检查 mw 模型是否已下载）");
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ② 完成 ({sw.Elapsed.TotalSeconds:F1}s)，共 {nTranscribed} 段");
                Step(op, label, 2, $"② 转写完成（{nTranscribed} 段）");
                sw.Restart();
            }

            // 分段 srt → seg.txt（日志行数）
            var seg = Path.Combine(wd, "seg.txt");
            var nSeg = SrtToSeg(jaSrt, seg);
            if (useWj)
            {
                Step(op, label, 2, $"② 本地模型翻译 (qwen2.5-14b 无审查)（{nSeg} 段）…");
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ② 分段 {nSeg} 段");
            }
            else
            {
                Step(op, label, 3, $"③ 字幕分段完成（{nSeg} 段）→ 本地模型翻译 (qwen2.5-14b 无审查)…");
                op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   ③ 分段 {nSeg} 段");
            }

            // 翻译 zh.srt
            var zhSrt = Path.Combine(wd, "zh.srt");
            var transArgs = new List<string> {
                TranslatePy, "--style-ref", StyleRef, "--terms", TermsRef,
                seg, zhSrt
            };
            var transLog = Path.Combine(ResolveSubtitleLogDir(), $"translate-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            var e4 = await RunAsync(Python3, transArgs.ToArray(), ct, timeoutMs: 0, failureLogFile: transLog);
            if (!File.Exists(zhSrt) || new FileInfo(zhSrt).Length == 0)
                throw new InvalidOperationException("翻译未产出 zh.srt");
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   {(useWj ? "②" : "④")} 翻译完成 ({sw.Elapsed.TotalSeconds:F1}s) {Tail(e4)}");
            sw.Restart();

            // 封装 -C.mkv（subrip，音视频 copy 直拷）
            var muxStep = useWj ? 3 : 4;
            Step(op, label, muxStep, useWj ? "③ 封装输出 -C.mkv…" : "④ 封装输出 -C.mkv…");
            var e5 = await RunAsync(FFmpeg, new[] { "-y", "-i", src, "-i", zhSrt,
                "-map", "0:v", "-map", "0:a", "-map", "1:s",
                "-c", "copy", "-c:s", "subrip", "-f", "matroska", outFile }, ct);
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}]   {(useWj ? "③" : "④")} 封装完成 ({sw.Elapsed.TotalSeconds:F1}s) {Tail(e5)}");
            TryCopySubtitleCover(src, outFile, op);

            // 完成
            op.Current = op.Total;
            op.CurrentInfo = $"{label} · ✅ 完成：{Path.GetFileName(outFile)}";
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}] ✅ 完成：{Path.GetFileName(outFile)}");
            op.Result = new { output = outFile, engine = useWj ? "whisperjav" : "mw" };
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { /* 清理半成品输出 */ }
            try { Directory.Delete(wd, true); } catch { /* ignore */ }
            throw;
        }
        catch (Exception)
        {
            // 封装失败（如磁盘写满）会在目标目录留下半截 -C.mkv；不删掉的话
            // 重新加入队列时会命中“已存在 -C.mkv，跳过”而被误判为完成。
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { /* 清理半成品输出 */ }
            keepWorkDir = true;
            op.Logs.Add($"[{DateTime.Now:HH:mm:ss}] ⚠️ 任务失败，临时目录已保留用于排查：{wd}");
            throw;
        }
        finally
        {
            if (!keepWorkDir)
            {
                try { Directory.Delete(wd, true); } catch { /* 清理失败不致命 */ }
            }
            WorkDir = null;
        }
    }

    /// <summary>解析 srt → seg.txt（每行 "时间\t文本"，文本多条拼一行；纯索引空段跳过）。返回段数。</summary>
    private static int SrtToSeg(string srtPath, string segPath)
    {
        var timeRe = new Regex(@"^\d{1,2}:\d{2}:\d{2},\d{3}\s*-->\s*\d{1,2}:\d{2}:\d{2},\d{3}");
        var lines = File.ReadAllLines(srtPath);
        var segs = new List<string[]>();
        for (var i = 0; i < lines.Length; i++)
        {
            var l = lines[i].Trim();
            if (!timeRe.IsMatch(l)) continue;
            var texts = new List<string>();
            for (var j = i + 1; j < lines.Length && !string.IsNullOrWhiteSpace(lines[j]); j++)
                texts.Add(lines[j].Trim());
            if (texts.Count > 0) segs.Add(new[] { l, string.Join(" ", texts) });
        }
        // 分段路径：统一与记忆一致的时间格式（本地翻译按段号对齐，不按时间）
        var sb = new StringBuilder();
        foreach (var s in segs) sb.Append(s[0]).Append('\t').Append(s[1]).Append('\n');
        File.WriteAllText(segPath, sb.ToString(), new UTF8Encoding(true));
        return segs.Count;
    }

    /// <summary>跑一个外部进程，读取 stderr/stdout；timeoutMs==0 表示无超时（长任务）。返回 stderr 文本。</summary>
    private static async Task<string> RunAsync(string exe, string[] args, CancellationToken ct, int timeoutMs = 0, string failureLogFile = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {exe}");
        var errTask = p.StandardError.ReadToEndAsync(ct);
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        using var ctr = ct.Register(() => { try { p.Kill(true); } catch { } });
        if (timeoutMs > 0 && !p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
        else await p.WaitForExitAsync(ct);
        await Task.WhenAll(errTask, outTask);
        var err = (await errTask).Trim();
        var outp = (await outTask).Trim();
        if (p.ExitCode != 0)
        {
            string logPath = null;
            if (!string.IsNullOrWhiteSpace(failureLogFile))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(failureLogFile));
                    File.WriteAllText(failureLogFile,
                        $"command: {Path.GetFileName(exe)} {string.Join(" ", args)} (exit {p.ExitCode})\n=== stderr ===\n{err}\n=== stdout ===\n{outp}\n");
                    logPath = failureLogFile;
                }
                catch { /* 日志保存失败不影响主错误 */ }
            }
            var detail = $"stderr尾: {(err.Length > 1200 ? err[^1200..] : err)} | stdout尾: {(outp.Length > 1200 ? outp[^1200..] : outp)}";
            if (!string.IsNullOrEmpty(logPath)) detail += $"；完整日志：{logPath}";
            throw new InvalidOperationException($"{Path.GetFileName(exe)} 退出码 {p.ExitCode}: {detail}");
        }
        return err;
    }
}