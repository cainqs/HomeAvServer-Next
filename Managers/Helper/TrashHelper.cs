namespace Managers.Helper;

/// <summary>
/// 统一应用回收站：在文件同目录下创建隐藏目录 .trash/ 并移动文件进去（同盘/SMB 快速、不跨盘），
/// 避免永久删除；重名时追加时间戳。
/// </summary>
public static class TrashHelper
{
    public const string TrashFolderName = ".trash";

    public static string GetTrashDir(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(dir)) dir = ".";
        return Path.Combine(dir, TrashFolderName);
    }

    /// <summary>把文件移入同目录 .trash/，返回新路径；文件不存在返回 null。</summary>
    public static string MoveToTrash(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        var trashDir = GetTrashDir(filePath);
        Directory.CreateDirectory(trashDir);
        var name = Path.GetFileName(filePath);
        var dest = Path.Combine(trashDir, name);
        if (File.Exists(dest))
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            dest = Path.Combine(trashDir, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}");
        }
        File.Move(filePath, dest);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var attr = File.GetAttributes(trashDir);
                if (!attr.HasFlag(FileAttributes.Hidden))
                    File.SetAttributes(trashDir, attr | FileAttributes.Hidden);
            }
        }
        catch { /* ignore */ }
        return dest;
    }
}
