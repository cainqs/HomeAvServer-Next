using Managers;
using Managers.Helper;
using Managers.Settings;
using System.Diagnostics;

namespace HomeAvServer;

public partial class Main
{
    private void PlayRecentOkBtn_Click(object sender, EventArgs e)
    {
        _ = ShowPlayFolderListView();
    }

    private async void PlayRecentMoveBtn_Click(object sender, EventArgs e)
    {
        try
        {
            if (PlayRecentListView.SelectedItems.Count > 0)
            {
                var choose = FolderBroswer.ShowDialog();

                if ((choose == DialogResult.Yes || choose == DialogResult.OK) && FolderBroswer.SelectedPath != null)
                {
                    List<FileInfo> list = new();

                    foreach (ListViewItem lvi in PlayRecentListView.SelectedItems)
                    {
                        list.Add(((FileInfo)lvi.Tag));
                    }

                    var ret = MessageBox.Show($"Are you sure to move {PlayRecentListView.SelectedItems.Count} files—total size of {Utility.GetAutoSizeString(list.Sum(x => x.Length), 1)} ?", "Warning", MessageBoxButtons.YesNo);

                    if (ret == DialogResult.Yes)
                    {
                        foreach (var file in list)
                        {
                            await Task.Run(() => { Utility.MoveFileIfExistsAddNumber(file.FullName, FolderBroswer.SelectedPath); });
                        }
                    }

                    _ = ShowPlayFolderListView();
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PlayRecentDirText_Click(object sender, EventArgs e)
    {
        Helper.Helper.OperFolderBroswer((TextBox)PlayRecentDirText, FolderBroswer);
    }

    private void PlayRecentListView_MouseClick(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right && e.Clicks == 1 && PlayRecentListView.SelectedItems.Count > 0)
        {
            List<FileInfo> list = new();

            foreach (ListViewItem lvi in PlayRecentListView.SelectedItems)
            {
                list.Add(((FileInfo)lvi.Tag));
            }

            var ret = MessageBox.Show($"Are you sure to delete {list.Count} files—total size of {Utility.GetAutoSizeString(list.Sum(x => x.Length), 1)} ?", "Warning", MessageBoxButtons.YesNo);

            if (ret == DialogResult.Yes)
            {
                list.ForEach(x => x.Delete());

                _ = ShowPlayFolderListView();
            }
        }
    }

    private async void PlayRecentListView_KeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (e.KeyCode == Keys.Back && PlayRecentListView.SelectedItems.Count > 0)
            {
                e.Handled = true;

                PlayRecentListView.BeginUpdate();

                var files = PlayRecentListView.SelectedItems.Cast<ListViewItem>()
                    .Select(lvi => Path.GetFileName(((FileInfo)lvi.Tag).FullName))
                    .ToList();
                await Backend.ResetPlayHistory(files);

                foreach (ListViewItem lvi in PlayRecentListView.SelectedItems)
                {
                    lvi.SubItems[2].Text = "0";
                    lvi.BackColor = default;
                }

                PlayRecentListView.EndUpdate();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void PlayRecentListView_MouseDoubleClick(object sender, MouseEventArgs e)
    {
        try
        {
            if (PlayRecentListView.SelectedItems.Count > 0)
            {
                var file = (FileInfo)PlayRecentListView.SelectedItems[0].Tag;
                StartPotPlayer(file.FullName);
                var playTimes = await Backend.SetPlayHistory(Path.GetFileName(file.FullName));
                PlayRecentListView.SelectedItems[0].SubItems[2].Text = playTimes.ToString();
                PlayRecentListView.SelectedItems[0].BackColor = Color.LightGreen;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ShowPlayFolderListView()
    {
        var path = Helper.Helper.GetInputPath(PlayRecentDirText);

        if (path.valid)
        {
            PlayRecentListView.Items.Clear();

            var files = await Utility.GetFiles(folder: PlayRecentDirText.Text, sizeLimitGB: ManagementSetting.PlayRecentSizeGB, allDirectory: true, onlyVideo: true);

            PlayRecentListView.BeginUpdate();

            foreach (var file in files.OrderByDescending(x => x.LastWriteTime))
            {
                ListViewItem lvi = new(file.Directory.Name)
                {
                    Tag = file
                };

                lvi.SubItems.Add(new ListViewItem.ListViewSubItem()
                {
                    Text = file.Name
                });

                lvi.SubItems.Add(new ListViewItem.ListViewSubItem()
                {
                    Text = ""
                });

                lvi.SubItems.Add(new ListViewItem.ListViewSubItem()
                {
                    Text = Utility.GetAutoSizeString(file.Length, 1)
                });

                lvi.SubItems.Add(new ListViewItem.ListViewSubItem()
                {
                    Text = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                });

                PlayRecentListView.Items.Add(lvi);
            }

            PlayRecentListView.EndUpdate();

            _ = LoadPlayRecentPlayTimes();
        }
    }

    private async Task LoadPlayRecentPlayTimes()
    {
        var items = PlayRecentListView.Items.Cast<ListViewItem>().ToList();
        var results = new Dictionary<ListViewItem, int>();

        var semaphore = new SemaphoreSlim(4);

        var tasks = items.Select(async lvi =>
        {
            await semaphore.WaitAsync();
            try
            {
                var file = (FileInfo)lvi.Tag;
                var playTimes = await Backend.GetPlayHistory(Path.GetFileName(file.FullName));
                if (playTimes > 0)
                {
                    lock (results)
                    {
                        results[lvi] = playTimes;
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine($"[LoadPlayRecentPlayTimes] {ex.Message}"); }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        PlayRecentListView.BeginUpdate();
        foreach (var kvp in results)
        {
            kvp.Key.SubItems[2].Text = kvp.Value.ToString();
            kvp.Key.BackColor = Color.LightGreen;
        }
        PlayRecentListView.EndUpdate();
    }
}
