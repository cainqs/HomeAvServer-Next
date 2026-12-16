using HomeAvServer.Config;
using HomeAvServer.Controls;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using System.Diagnostics;
using Task = System.Threading.Tasks.Task;

namespace HomeAvServer;

public partial class Main : Form
{
    private List<PlayCard> _selectedPlayCards = new();
    private PlayCard _lastClickedPlayCard;
    private NotifyIcon _notifyIcon;
    private ContextMenuStrip _trayMenu;

    public Main()
    {
        InitializeComponent();
        FormClosing += Main_FormClosing;
        SetupTrayIcon();
        UiTheme.Apply(this);
        InitializeD115SessionTab();
        InitializeConfigTab();
        设置ToolStripMenuItem.Click += (s, e) =>
        {
            using var form = new DrivesConfigForm();
            form.ShowDialog(this);
        };
    }

    private void SetupTrayIcon()
    {
        _trayMenu = new ContextMenuStrip();
        var exitMenuItem = new ToolStripMenuItem("退出");
        exitMenuItem.Click += (s, e) => ExitApplication();
        _trayMenu.Items.Add(exitMenuItem);
        UiTheme.ThemeMenu(_trayMenu);

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "HomeAvServer",
            ContextMenuStrip = _trayMenu,
            Visible = false
        };
        _notifyIcon.DoubleClick += (s, e) => RestoreFromTray();
    }

    private void Main_FormClosing(object sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            // Minimize to tray instead of closing
            e.Cancel = true;
            MinimizeToTray();
        }
        else
        {
            ExitApplication();
        }
    }

    private void MinimizeToTray()
    {
        _notifyIcon.Visible = true;
        // Hide() 后窗口本身就不再出现在任务栏，无需再切换 ShowInTaskbar。
        // 在句柄已创建时修改 ShowInTaskbar 会触发 RecreateHandle()，导致整个窗体
        // 及全部子控件（12 个标签页、TreeView/ListView、卡片等）的句柄被销毁重建，
        // 这正是「托盘恢复后界面卡顿」的根因。
        this.Hide();
    }

    private void RestoreFromTray()
    {
        this.Show();
        this.WindowState = FormWindowState.Normal;
        this.Activate();
        _notifyIcon.Visible = false;
    }

    private void ExitApplication()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        Environment.Exit(0);
    }

    private void Main_Load(object sender, EventArgs e)
    {

    }

    private static void StartPotPlayer(string arguments)
    {
        try
        {
            Process.Start(FolderSetting.PotPlayerLocation, arguments);
        }
        catch (Exception ex) when (ex is FileNotFoundException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show($"Failed to start PotPlayer: {ex.Message}\nPath: {FolderSetting.PotPlayerLocation}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void Main_KeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (TabControl.SelectedTab.Name == "ManualRenameTab")
            {
                if (ManualRenameListView.SelectedItems.Count > 0)
                {
                    var file = ((FileInfo)ManualRenameListView.SelectedItems[0].Tag);

                    if (e.KeyCode == Keys.Delete)
                    {
                        var ret = MessageBox.Show($"Are you sure to delete {file.FullName}, size of {Utility.GetAutoSizeString(file.Length, 1)} ?", "Warning", MessageBoxButtons.YesNo);

                        if (ret == DialogResult.Yes)
                        {
                            var deleted = await Backend.DeleteFile(file.FullName);

                            if (deleted)
                            {
                                MoveListViewItem();
                            }
                            else
                            {
                                MessageBox.Show($"删除失败（文件不存在或正被占用）：\n{file.FullName}", "删除失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                // 失败不移动列表项：文件仍在磁盘上，保留在列表中方便重试
                            }
                        }
                    }

                    if (e.KeyCode == Keys.Space)
                    {
                        StartPotPlayer(@"" + file.FullName);
                    }
                }
            }

            if (TabControl.SelectedTab.Name == "RemoveDuplicateTab")
            {
                if (e.KeyCode == Keys.Space && DuplicateTreeView.SelectedNode?.Tag is MyFileInfoWin file)
                {
                    StartPotPlayer(@"" + file.FullName);
                }
            }

            if (TabControl.SelectedTab.Name == "GlobalDuplcationTab")
            {
                if (e.KeyCode == Keys.Space && GlobalDuplicationTreeView.SelectedNode?.Tag is MyFileInfoWin file)
                {
                    StartPotPlayer(@"" + file.FullName);
                }
            }

            if (TabControl.SelectedTab.Name == "PlayRecentTab")
            {
                if (e.KeyCode == Keys.Space)
                {
                    e.Handled = true;

                    if (PlayRecentListView.SelectedItems.Count > 0)
                    {
                        PlayRecentListView.BeginUpdate();

                        if (PlayRecentListView.SelectedItems.Count > 1)
                        {
                            List<string> files = new();

                            foreach (ListViewItem lvi in PlayRecentListView.SelectedItems)
                            {
                                var file = (FileInfo)lvi.Tag;
                                files.Add(file.FullName);

                                var playTimes = await Backend.SetPlayHistory(Path.GetFileName(file.FullName));
                                lvi.SubItems[2].Text = playTimes.ToString();
                                lvi.BackColor = Color.LightGreen;
                            }

                            var playList = FileManager.GeneratePotPlayerPlayList(files, FolderSetting.PotPlayerPlayListLocation);

                            StartPotPlayer(playList);
                        }
                        else
                        {
                            var file = (FileInfo)PlayRecentListView.SelectedItems[0].Tag;
                            StartPotPlayer(@"" + file.FullName);

                            var playTimes = await Backend.SetPlayHistory(Path.GetFileName(file.FullName));
                            PlayRecentListView.SelectedItems[0].SubItems[2].Text = playTimes.ToString();
                            PlayRecentListView.SelectedItems[0].BackColor = Color.LightGreen;
                        }

                        PlayRecentListView.EndUpdate();
                    }
                }
            }

            if (TabControl.SelectedTab.Name == "PlayTab")
            {
                if (e.KeyCode == Keys.Space)
                {
                    e.Handled = true;

                    if (_selectedPlayCards.Count > 1)
                    {
                        List<string> files = _selectedPlayCards.Select(c => c.FilePath).ToList();
                        foreach (var card in _selectedPlayCards)
                        {
                            var playTimes = await Backend.SetPlayHistory(Path.GetFileName(card.FilePath));
                            card.PlayTimes = playTimes;
                        }
                        var playList = FileManager.GeneratePotPlayerPlayList(files, FolderSetting.PotPlayerPlayListLocation);
                        StartPotPlayer(playList);
                    }
                    else if (_selectedPlayCards.Count == 1)
                    {
                        var file = _selectedPlayCards[0].FilePath;
                        StartPotPlayer(@"" + file);
                        var playTimes = await Backend.SetPlayHistory(Path.GetFileName(file));
                        _selectedPlayCards[0].PlayTimes = playTimes;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void TabControl_SelectedIndexChanged(object sender, EventArgs e)
    {
        try
        {
            if (TabControl.SelectedTab.Name == "ManualRenameTab")
            {
                var path = Helper.Helper.GetInputPath(RenameDirText);

                if (path.valid)
                {
                    await ManualRenameLoad(path.path);
                }
            }

            if (TabControl.SelectedTab.Name == "PlayTab")
            {
                if (!_playTabInitialized)
                {
                    await PlayTabLoad();
                }
                // 已初始化则保留当前页码/滚动位置，不重新洗牌渲染（刷新走 PlayRefreshBtn）
            }

            if (TabControl.SelectedTab.Name == "OpenClashTab")
            {
                if (!_openClashTabInitialized)
                {
                    _openClashTabInitialized = true;
                    await OpenClashTabLoad();
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
