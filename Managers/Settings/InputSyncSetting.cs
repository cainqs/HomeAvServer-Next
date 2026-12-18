namespace Managers.Settings;

/// <summary>显示器输入源切换时同步切换 Logitech 鼠标/键盘通道的配置（默认关闭）。</summary>
public sealed class InputSyncMapping
{
    /// <summary>0 = 不切换；1/2/3 = 设备1/设备2/设备3（HID++ 0-based host index = value - 1）。</summary>
    public int MouseChannel { get; set; } = 0;
    public int KeyboardChannel { get; set; } = 0;
}

public static class InputSyncSetting
{
    public static bool Enabled = false;
    public static string MouseModel = "mx_master_3";
    public static string KeyboardModel = "mx_keys";
    public static Dictionary<string, InputSyncMapping> Mappings = new(StringComparer.OrdinalIgnoreCase);
}
