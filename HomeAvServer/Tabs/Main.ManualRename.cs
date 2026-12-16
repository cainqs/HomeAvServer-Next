using HomeAvServer.Controls;
using HomeAvServer.Model;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using System.Diagnostics;
using System.Text;

namespace HomeAvServer;

public partial class Main
{
    private void ManualRenameListView_SelectedIndexChanged(object sender, EventArgs e)
    {
        try
        {
            ListView.SelectedIndexCollection indexes = ManualRenameListView.SelectedIndices;
            if (indexes.Count > 0)
            {
                _ = ResetInfos();
                int index = indexes[0];
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ManualRenameListView_SelectedIndexChanged] {ex.Message}");
        }
    }

    private async Task ManualRenameLoad(string folder)
    {
        var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0, allDirectory: false, onlyVideo: true);

        ManualRenameLocationComboBox.DataSource = Enum.GetNames(typeof(RenameLocation));
        ManualRenameLocationComboBox.SelectedIndex = ManualRenameLocationComboBox.FindString(RenameLocation.Renamed.ToString());

        for (int i = 0; i <= 10; i++)
        {
            ManualRenameEpisodeComboBox.Items.Add(i);
        }

        ManualRenameEpisodeComboBox.SelectedIndex = 0;

        ManualRenameListView.BeginUpdate();

        ManualRenameListView.Items.Clear();

        foreach (var fi in files)
        {
            ListViewItem lvi = new();

            lvi.SubItems.Insert(0, new ListViewItem.ListViewSubItem()
            {
                Text = Utility.GetAutoSizeString(fi.Length, 1)
            });

            lvi.SubItems.Insert(1, new ListViewItem.ListViewSubItem()
            {
                Text = fi.Name.Replace(fi.Extension, "")
            });

            lvi.Tag = fi;

            ManualRenameListView.Items.Add(lvi);
        }

        ManualRenameListView.EndUpdate();
    }

    private void ManualRenameMatchBtn_Click(object sender, EventArgs e)
    {
        if (!string.IsNullOrEmpty(ManualRenameSearchTextBox.Text))
        {
            _ = Match(ManualRenameSearchTextBox.Text);
        }
    }

    private void ManualRenameSearchBtn_Click(object sender, EventArgs e)
    {
        if (!string.IsNullOrEmpty(ManualRenameSearchTextBox.Text))
        {
            _ = SearchJavLibrary();
        }
    }

    private async void ManualRenameFixCodeBtn_Click(object sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择要补番号的文件夹",
            UseDescriptionForTitle = true
        };

        if (!string.IsNullOrEmpty(RenameDirText.Text) && Directory.Exists(RenameDirText.Text))
        {
            dialog.SelectedPath = RenameDirText.Text;
        }

        if (dialog.ShowDialog() != DialogResult.OK || string.IsNullOrEmpty(dialog.SelectedPath))
            return;

        ManualRenameFixCodeBtn.Enabled = false;
        ManualRenameFixCodeBtn.Text = "运行中...";

        try
        {
            var progress = new Progress<(int total, int current, string message)>(x =>
            {
                Invoke(() => Text = $"手动重命名 - FixCode [{x.current}/{x.total}] {x.message}");
            });

            var result = await Backend.FixMissingCodePrefixes(dialog.SelectedPath, progress);

            var summary = $"完成!\n修复: {result.fixedCount}\n跳过(已有番号): {result.skippedCount}\n失败: {result.failedCount}";
            if (result.failedCount > 0)
            {
                summary += "\n\n失败详情:\n" + string.Join("\n", result.details.Where(d => d.Contains("无法确定番号") || d.Contains("重命名失败") || d.Contains("已存在")).Take(10));
            }
            MessageBox.Show(summary, "补番号结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"出错: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            ManualRenameFixCodeBtn.Enabled = true;
            ManualRenameFixCodeBtn.Text = "补番号";
        }
    }

    private void ManualRenameLocationComboBox_SelectedIndexChanged(object sender, EventArgs e)
    {
        AppendPostfix();
    }

    private void ManualRenameEpisodeComboBox_SelectedIndexChanged(object sender, EventArgs e)
    {
        AppendPostfix();
    }

    private void ManualRenameIsChineseCheckBox_CheckedChanged(object sender, EventArgs e)
    {
        AppendPostfix();
    }

    private void ManualRenameFinalBtn_Click(object sender, EventArgs e)
    {
        ConfirmMethod();
    }

    private void AvItemClicked(object sender, EventArgs e)
    {
        AvItemClick(sender);
    }

    private async Task ResetInfos()
    {
        ManualRenamePicPanel.Controls.Clear();

        Text = "手动重命名 - " + ManualRenameListView.SelectedItems[0].SubItems[1].Text;
        ManualRenameLocationComboBox.SelectedIndex = ManualRenameLocationComboBox.FindString(RenameLocation.Renamed.ToString());
        ManualRenameEpisodeComboBox.SelectedIndex = 0;
        ManualRenameFinalTextBox.Text = ManualRenameListView.SelectedItems[0].SubItems[1].Text;

        var fileInfo = (FileInfo)ManualRenameListView.SelectedItems[0].Tag;
        var (matchedCode, hasSubtitle) = await Backend.GetPossibleNameWithInfo(fileInfo.FullName);
        ManualRenameIsChineseCheckBox.Checked = hasSubtitle;

        await Match(matchedCode);
    }

    private async Task Match(string avId)
    {
        var videos = await Backend.QueryVideosAsync(avId: avId);

        ManualRenameSearchTextBox.Text = !string.IsNullOrEmpty(avId) ? avId : ManualRenameListView.SelectedItems[0].SubItems[1].Text;

        if (videos == null || !videos.Any())
        {
            // 数据库无结果，尝试 JavLibrary 搜索（内部已含 JavBus fallback）
            videos = await Backend.SearchJav(avId);
        }

        if (videos != null && videos.Any())
        {
            ShowAv(videos);
        }
        else
        {
            MessageBox.Show("没有匹配到记录", "提示", MessageBoxButtons.OK);
        }
    }

    private void ShowAv(List<VideoResult> avs)
    {
        ManualRenamePicPanel.Controls.Clear();

        var outerWidth = ManualRenamePicPanel.Width - 10;
        var singleWidth = outerWidth / 3;
        var singleHeight = (int)(singleWidth / 1.5);

        int x = 2, y = 2;
        const int cols = 3;

        for (int i = 0; i < avs.Count; i++)
        {
            var av = avs[i];

            AvItem item = new(av.Title, av.PicUrl ?? av.CoverImage, av.Code, av.Id)
            {
                Width = singleWidth,
                Height = singleHeight,
                Location = new Point(x, y)
            };

            item.AvItemClicked += new AvItem.AvItemClickHandle(AvItemClicked);

            ManualRenamePicPanel.Controls.Add(item);

            x += singleWidth + 5;

            if ((i + 1) % cols == 0)
            {
                x = 2;
                y += singleHeight + 2;
            }
        }

        if (ManualRenamePicPanel.Controls.Count > 0)
        {
            AvItemClick(ManualRenamePicPanel.Controls[0].Controls[0].Controls[0]);
        }
    }

    private void AvItemClick(object sender)
    {
        ResetPanelManualRenameMainMainPanel();

        PictureBox pb = (PictureBox)sender;
        AvItem av = (AvItem)pb.Parent.Parent;

        av.Panel.BackColor = Color.Blue;

        SetName(av.AvName, av.AvId);
    }

    private void ResetPanelManualRenameMainMainPanel()
    {
        var controls = ManualRenamePicPanel.Controls;

        foreach (var c in controls)
        {
            AvItem av = (AvItem)c;

            av.Panel.BackColor = Color.Empty;
        }
    }

    private void SetName(string avName, string id)
    {
        StringBuilder sb = new();

        sb.Append(id);
        sb.Append("-" + avName);

        ManualRenameFinalTextBox.Text = sb.ToString();
    }

    private async Task SearchJavLibrary()
    {
        var ret = await Backend.SearchJav(ManualRenameSearchTextBox.Text);

        if (ret != null && ret.Any())
        {
            MessageBox.Show($"搜索到 {ret.Count} 条记录, {string.Join(",", ret.Select(x => x.Code))}", "提示", MessageBoxButtons.OK);
        }
        else
        {
            MessageBox.Show("没有搜索到记录", "提示", MessageBoxButtons.OK);
        }
    }

    private void AppendPostfix()
    {
        AvItem item = null;

        foreach (var control in ManualRenamePicPanel.Controls)
        {
            AvItem temp = (AvItem)control;
            if (temp.Panel.BackColor == Color.Blue)
            {
                item = temp;
            }
        }

        if (item != null)
        {
            AvItemClick(item.Controls[0].Controls[0]);

            StringBuilder sb = new StringBuilder();

            if (ManualRenameEpisodeComboBox.Text != "0")
            {
                sb.Append("-" + ManualRenameEpisodeComboBox.Text);
            }

            if (ManualRenameIsChineseCheckBox.Checked)
            {
                sb.Append("-C");
            }

            ManualRenameFinalTextBox.Text += sb.ToString();
        }
    }

    private void ConfirmMethod()
    {
        ManualRenameModel model = new();

        foreach (var control in ManualRenamePicPanel.Controls)
        {
            AvItem temp = (AvItem)control;
            if (temp.Panel.BackColor == Color.Blue)
            {
                model.episode = int.Parse(ManualRenameEpisodeComboBox.Text);
                model.language = ManualRenameIsChineseCheckBox.Checked ? RenameLanguage.Chinese : RenameLanguage.Japanese;
                model.location = (RenameLocation)Enum.Parse(typeof(RenameLocation), ManualRenameLocationComboBox.Text);
                model.rootFolder = RenameDirText.Text;
                model.moveFile = ((FileInfo)ManualRenameListView.SelectedItems[0].Tag).FullName;
                model.avDbId = temp.AvDBId;

                if (ManualRename(model))
                {
                    MoveListViewItem();
                }

                break;
            }
        }
    }

    private bool ManualRename(ManualRenameModel model)
    {
        // 逻辑统一到 Managers.FileManager.ExecuteManualRename（目录解析 + 落盘 + 重名加序号）。
        var (ok, _) = FileManager.ExecuteManualRename(model.moveFile, ManualRenameFinalTextBox.Text, model.location.ToString());
        return ok;
    }

    private void MoveListViewItem()
    {
        var index = ManualRenameListView.SelectedItems[0].Index;
        ManualRenameListView.Items.Remove(ManualRenameListView.SelectedItems[0]);

        if (index < ManualRenameListView.Items.Count)
        {
            ManualRenameListView.Items[index].Selected = true;
        }
        else
        {
            if (ManualRenameListView.Items.Count > 0)
            {
                ManualRenameListView.Items[0].Selected = true;
            }
        }
    }
}
