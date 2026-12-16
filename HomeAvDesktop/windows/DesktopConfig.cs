using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAvDesktop;

public sealed class LauncherCfg
{
    public string Mode { get; set; } = "server";
    public string ServerUrl { get; set; } = "";
    public int PortalPort { get; set; } = 3000;
}

public sealed class DesktopCfg
{
    public string CloseBehavior { get; set; } = "tray"; // tray | exit
    public bool StartMinimized { get; set; }
    public bool AutoStartServer { get; set; } = true;
    public bool StopServiceOnExit { get; set; } = true;
}

public sealed class FullDesktopConfig
{
    public string DataDir { get; set; } = "";
    public LauncherCfg Launcher { get; set; } = new();
    public DesktopCfg Desktop { get; set; } = new();
}

public sealed class DesktopConfigStore
{
    public string DataDir { get; }
    public string LauncherPath { get; }
    public string DesktopPath { get; }
    public string LogsDir { get; }

    public DesktopConfigStore()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            DataDir = Path.GetFullPath(env.Trim());
        else
            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
        LauncherPath = Path.Combine(DataDir, "launcher.json");
        DesktopPath = Path.Combine(DataDir, "desktop.json");
        LogsDir = Path.Combine(DataDir, "logs");
        try { Directory.CreateDirectory(DataDir); Directory.CreateDirectory(LogsDir); } catch { }
    }

    private static JsonObject ReadObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return new JsonObject();
            var node = JsonNode.Parse(File.ReadAllText(path));
            return node as JsonObject ?? new JsonObject();
        }
        catch { return new JsonObject(); }
    }

    private static void WriteObject(string path, JsonObject obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(path, text + Environment.NewLine);
    }

    private static string GetString(JsonObject o, string key, string def)
    {
        if (o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return def;
    }

    private static int GetInt(JsonObject o, string key, int def)
    {
        if (o.TryGetPropertyValue(key, out var n) && n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return def;
    }

    private static bool GetBool(JsonObject o, string key, bool def)
    {
        if (o.TryGetPropertyValue(key, out var n) && n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var b2)) return b2;
        }
        return def;
    }

    private static bool Has(JsonObject o, string key, out JsonNode node)
    {
        if (o.TryGetPropertyValue(key, out node)) return true;
        if (o.TryGetPropertyValue(char.ToLowerInvariant(key[0]) + key[1..], out node)) { }
        return node != null;
    }

    public FullDesktopConfig Read()
    {
        var rawL = ReadObject(LauncherPath);
        var rawD = ReadObject(DesktopPath);
        var mode = GetString(rawL, "mode", GetString(rawL, "Mode", "server")).Trim().ToLowerInvariant() == "client" ? "client" : "server";
        var close = GetString(rawD, "closeBehavior", "tray").Trim().ToLowerInvariant() == "exit" ? "exit" : "tray";
        return new FullDesktopConfig
        {
            DataDir = DataDir,
            Launcher = new LauncherCfg
            {
                Mode = mode,
                ServerUrl = GetString(rawL, "serverUrl", GetString(rawL, "ServerUrl", "")),
                PortalPort = GetInt(rawL, "portalPort", GetInt(rawL, "PortalPort", 3000))
            },
            Desktop = new DesktopCfg
            {
                CloseBehavior = close,
                StartMinimized = GetBool(rawD, "startMinimized", false),
                AutoStartServer = GetBool(rawD, "autoStartServer", true),
                StopServiceOnExit = GetBool(rawD, "stopServiceOnExit", true)
            }
        };
    }

    public void Save(Dictionary<string, JsonNode> launcherUpdates, Dictionary<string, JsonNode> desktopUpdates)
    {
        if (launcherUpdates.Count > 0)
        {
            var raw = ReadObject(LauncherPath);
            foreach (var kv in launcherUpdates) raw[kv.Key] = kv.Value;
            WriteObject(LauncherPath, raw);
        }
        if (desktopUpdates.Count > 0)
        {
            var raw = ReadObject(DesktopPath);
            foreach (var kv in desktopUpdates) raw[kv.Key] = kv.Value;
            WriteObject(DesktopPath, raw);
        }
    }

    public static string NormalizePortalUrl(FullDesktopConfig cfg)
    {
        if (cfg.Launcher.Mode == "client")
        {
            var u = (cfg.Launcher.ServerUrl ?? "").Trim();
            if (u.Length == 0) return "";
            if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                u = "http://" + u;
            return u;
        }
        return $"http://127.0.0.1:{Math.Max(1, cfg.Launcher.PortalPort)}/";
    }
}
