using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using System.Diagnostics;

namespace HomeAvServer;

public partial class Main
{
    private async void CodePlayFavBtn_Click(object sender, EventArgs e)
    {
        var input = CodePlayInputText.Text.Trim();
        var codes = input
            .Split(new[] { '\r', '\n', ' ', '\t', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToList();
        if (codes.Count == 0)
        {
            MessageBox.Show("请输入番号", "提示", MessageBoxButtons.OK);
            return;
        }

        CodePlayFavBtn.Enabled = false;
        try
        {
            var added = await AddFavoriteCodesAsync(codes);
            CodePlayStatusLabel.Text = $"已把 {added.Count} 个番号加入喜爱：{string.Join(", ", added)}";
        }
        catch (Exception ex)
        {
            CodePlayStatusLabel.Text = "添加喜爱失败: " + ex.Message;
        }
        finally
        {
            CodePlayFavBtn.Enabled = true;
        }
    }

    private async void CodePlayBtn_Click(object sender, EventArgs e)
    {
        try
        {
            var input = CodePlayInputText.Text.Trim();

            if (string.IsNullOrEmpty(input))
            {
                MessageBox.Show("请输入番号", "提示", MessageBoxButtons.OK);
                return;
            }

            var codes = input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct()
                .ToList();

            if (codes.Count == 0)
            {
                MessageBox.Show("请输入番号", "提示", MessageBoxButtons.OK);
                return;
            }

            CodePlayBtn.Enabled = false;
            CodePlayStatusLabel.Text = $"正在搜索 {codes.Count} 个番号...";

            var foundFiles = new List<string>();
            var notFound = new List<string>();

            // 本地扫描根统一走 drives-config（与播放 tab / 全局去重同一份）。
            // 注意：headless 的 /api/codeplay/find 走 EverythingService（网络盘 Everything 搜索），是另一功能，此处不强统一。
            var allVideoFiles = new List<FileInfo>();

            foreach (var folder in DriveConfigStore.GetScanFolders())
            {
                if (Directory.Exists(folder))
                {
                    try
                    {
                        var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, allDirectory: false, onlyVideo: true);
                        allVideoFiles.AddRange(files);
                    }
                    catch (Exception ex) { Debug.WriteLine($"[CodePlay.GetFiles] {ex.Message}"); }
                }
            }

            foreach (var code in codes)
            {
                var matches = allVideoFiles.Where(f =>
                {
                    var nameArray = Path.GetFileNameWithoutExtension(f.Name).Split('-');
                    if (nameArray.Length >= 2)
                    {
                        var avId = nameArray[0] + "-" + nameArray[1];
                        return avId.Equals(code, StringComparison.OrdinalIgnoreCase);
                    }
                    return false;
                }).OrderByDescending(f => f.Length).ToList();

                if (matches.Count > 0)
                {
                    foundFiles.Add(matches[0].FullName);
                }
                else
                {
                    notFound.Add(code);
                }
            }

            if (foundFiles.Count == 0)
            {
                CodePlayStatusLabel.Text = $"未找到任何匹配文件，共 {notFound.Count} 个番号未匹配";
                CodePlayBtn.Enabled = true;
                MessageBox.Show($"所有 {codes.Count} 个番号均未在本地找到匹配文件", "提示", MessageBoxButtons.OK);
                return;
            }

            if (foundFiles.Count == 1)
            {
                StartPotPlayer(@"" + foundFiles[0]);
            }
            else
            {
                var playList = FileManager.GeneratePotPlayerPlayList(foundFiles, FolderSetting.PotPlayerPlayListLocation);
                StartPotPlayer(playList);
            }

            var statusMsg = $"已播放 {foundFiles.Count} 个文件";
            if (notFound.Count > 0)
            {
                statusMsg += $"，{notFound.Count} 个未找到: {string.Join(", ", notFound)}";
            }
            CodePlayStatusLabel.Text = statusMsg;
            CodePlayBtn.Enabled = true;
        }
        catch (Exception ex)
        {
            CodePlayBtn.Enabled = true;
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
