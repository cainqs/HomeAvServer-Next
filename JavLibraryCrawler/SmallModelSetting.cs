namespace JavLibraryCrawler;

/// <summary>服务端本地小模型配置（OpenAI 兼容 / Ollama endpoint，用于重命名文件名解析兜底）。</summary>
public static class SmallModelSetting
{
    public static bool Enabled = false;
    public static string Url = "http://127.0.0.1:11434/api/chat";
    public static string Model = "avsub:qwen2.5-14b";
    public static int TimeoutSeconds = 40;
}
