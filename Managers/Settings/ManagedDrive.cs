namespace Managers.Settings;

/// <summary>
/// 一个被管理的「驱动器」：盘符 + 挂载路径 + 盘内要搜索的文件夹名（子目录名，非完整路径）。
/// 例如 { Letter="G", MountPath="/path/to/mnt/G", Folders=["fin","keep"] }。
/// </summary>
public class ManagedDrive
{
    public string Letter { get; set; } = "";
    public string MountPath { get; set; } = "";
    public List<string> Folders { get; set; } = new();
}
