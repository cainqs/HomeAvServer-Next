using System.Text.RegularExpressions;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 字幕任务失败原因 → 通俗中文报告。
/// 队列历史展示结论性的人话（Error）；完整技术信息另存 ErrorDetail + subtitle-logs，便于排查。
/// </summary>
public static class SubtitleErrorReport
{
    /// <summary>把异常/原始技术错误文本归纳成一句人话。filePath 用于指出哪块盘写满/缺文件。</summary>
    public static string Describe(string raw, string filePath = "")
    {
        raw ??= "";
        var drive = DriveLabel(filePath);

        // 1) 磁盘空间不足：ffmpeg 以 -ENOSPC(-28) 退出，进程退出码 = (-28) & 0xFF = 228
        if (raw.Contains("退出码 228") || raw.Contains("ENOSPC") || raw.Contains("No space left", StringComparison.OrdinalIgnoreCase))
            return $"磁盘空间不足：字幕视频写不进{(drive.Length > 0 ? " " + drive : "目标磁盘")}（该盘已写满）。请先清理空间，再重新加入队列。";

        // 2) 音轨损坏 / 无法解码音频
        if (raw.Contains("音频预检失败"))
            return "这个视频的声音读不出来（没有音轨或音轨已损坏），无法生成字幕。建议检查源文件。";
        if (raw.Contains("Rematrix is needed") || raw.Contains("channel element") || raw.Contains("Error submitting packet to decoder")
            || raw.Contains("Invalid data found when processing input") || raw.Contains("Number of bands") || raw.Contains("Error while decoding"))
            return "视频音轨已损坏，语音识别读不出声音，无法生成字幕。";

        // 3) 识别 / 翻译 / 组件 / 路径类
        if (raw.Contains("覆盖不完整"))
            return "语音识别只处理了视频开头的一部分，结果不完整，本次已放弃。可重新加入队列再试一次。";
        if (raw.Contains("WhisperJAV 未产出") || raw.Contains("whisperjav 退出码") || raw.Contains("ensemble pass failed"))
            return "语音识别没有产出字幕内容（可能是音频异常或识别程序出错）。可重新加入队列再试一次。";
        if (raw.Contains("翻译未产出") || raw.Contains("local_translate"))
            return "本地翻译失败，没有生成中文字幕。可重新加入队列再试一次。";
        if (raw.Contains("another WhisperJAV run is using"))
            return "有另一个字幕任务正在占用语音识别程序，稍后重新加入队列即可。";
        if (raw.Contains("无法启动"))
            return "缺少必要的处理组件（如 ffmpeg、WhisperJAV 或翻译脚本），无法开始处理。";
        if (raw.Contains("No such file or directory") || raw.Contains("找不到") || raw.Contains("does not exist"))
            return "找不到这个视频文件（共享盘可能没挂载，或文件被移动/删除了）。";
        if (raw.Contains("超时") || raw.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "处理超时，已中断。可重新加入队列再试一次。";

        // 4) 兜底：取首行（去掉堆栈/进度刷屏），避免整段技术输出
        var first = (raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "").Trim();
        if (first.Length > 120) first = first[..120] + "…";
        return first.Length > 0 ? $"字幕生成失败：{first}" : "字幕生成失败（详细原因见任务日志）。";
    }

    /// <summary>从 /Users/x/mnt/I/... 或 Z:\... 之类的路径提取目标盘标识，如“I 盘”。</summary>
    private static string DriveLabel(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var m = Regex.Match(path.Replace('\\', '/'), @"/mnt/([A-Za-z])(/|$)");
        if (m.Success) return m.Groups[1].Value.ToUpperInvariant() + " 盘";
        var m2 = Regex.Match(path, @"^([A-Za-z]):");
        if (m2.Success) return m2.Groups[1].Value.ToUpperInvariant() + " 盘";
        return "";
    }
}
