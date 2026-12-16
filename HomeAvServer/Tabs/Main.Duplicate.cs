using HomeAvServer.Controls;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using System.Linq;

namespace HomeAvServer;

public partial class Main
{
    private DuplicateTreePresenter _duplicatePresenter;
    private DuplicateTreePresenter DuplicatePresenter
        => _duplicatePresenter ??= new DuplicateTreePresenter(DuplicateTreeView, DuplicateTreeViewNodeMenu);

    private void DuplicateDirText_Click(object sender, EventArgs e)
    {
        Helper.Helper.OperFolderBroswer((Control)sender, FolderBroswer);
    }

    private async void DuplicateShowBtn_Click(object sender, EventArgs e)
    {
        try
        {
            await ShowDuplicateData();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void DuplicateCleanBtn_Click(object sender, EventArgs e)
    {
        try
        {
        var data = DuplicatePresenter.CollectData();
        var (renameCount, deleteCount, deleteSize) = DuplicateTreePresenter.CountSelections(data);

        var res = MessageBox.Show($"Are you sure to rename {renameCount} files�adn delete {deleteCount} files�total size of {Utility.GetAutoSizeString(deleteSize, 1)} ?", "Warning", MessageBoxButtons.YesNo);

        if (res == DialogResult.Yes)
        {
            var ret = await Backend.DuplicateClear(data);

            if (string.IsNullOrEmpty(ret))
            {
                res = MessageBox.Show("Success", "Notice", MessageBoxButtons.OK);
            }
            else
            {
                res = MessageBox.Show($"Failed {ret}", "Notice", MessageBoxButtons.OK);
            }

            if (res == DialogResult.OK)
            {
                DuplicateThumbnailCb.Checked = false;
                await ShowDuplicateData();
            }
        }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void DuplicateGenerateBtn_Click(object sender, EventArgs e)
    {
        try
        {
        var data = DuplicatePresenter.CollectCombineFiles();

        var genError = await Backend.RealGenerateAutoCombineFile(data, FolderSetting.MergeFile);
        if (!string.IsNullOrEmpty(genError))
        {
            MessageBox.Show("生成失败", "错误");
        }
        else
        {
            MessageBox.Show("生成成功", "提示");
        }

        DuplicateThumbnailCb.Checked = false;
        await ShowDuplicateData();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DuplicateTreeView_AfterLabelEdit(object sender, NodeLabelEditEventArgs e)
    {
        DuplicatePresenter.AfterLabelEdit(e);
    }

    private void DuplicateTreeView_NodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        DuplicatePresenter.NodeMouseClick(e);
    }

    private void DuplicateTreeView_NodeMouseDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        DuplicatePresenter.NodeMouseDoubleClick(e);
    }

    private void DuplicateTreeView_AfterCheck(object sender, TreeViewEventArgs e)
    {
        DuplicatePresenter.AfterCheck(e);
    }

    private void ThumbnailMenuItem_Click(object sender, EventArgs e)
    {
        var selectedNode = DuplicateTreeView.SelectedNode;

        if (selectedNode != null && selectedNode.Parent == null)
        {
            List<List<string>> pics = new();

            foreach (TreeNode tn in selectedNode.Nodes)
            {
                pics.Add(((MyFileInfoWin)tn.Tag).Thumnails);
            }

            Thumbnail thumbnail = new(pics);
            thumbnail.ShowDialog();
        }
    }

    private async Task ShowDuplicateData()
    {
        var path = Helper.Helper.GetInputPath(DuplicateDirText);

        if (path.valid)
        {
            try
            {
                Progress<(int total, int current)> progress = new();
                progress.ProgressChanged += DulicateFolderLog;

                DuplicateTreeView.Nodes.Clear();
                var includeThumnail = DuplicateThumbnailCb.Checked;

                var duplicate = await GetCombinePrepareData(path.path, includeThumnail, 5, progress);

                DuplicatePresenter.ShowTree(duplicate);
            }
            catch (Exception ee)
            {
                MessageBox.Show(ee.ToString(), "Exception", MessageBoxButtons.OK);
            }
        }
    }

    private void DulicateFolderLog(object sender, (int total, int current) e)
    {
        DuplicatePb.Maximum = e.total;
        DuplicatePb.Value = e.current;
    }

    public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetCombinePrepareData(string folder, bool includeThumnail, int thumnailCount, IProgress<(int, int)> progress)
    {
        Dictionary<string, List<MyFileInfoWin>> ret = new();

        var res = await Backend.GetDuplicatedFilesForMerge(folder);

        ret = res.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);

        int current = 0;

        progress.Report((ret.Count, current));

        if (includeThumnail)
        {
            var semaphore = new SemaphoreSlim(4);

            foreach (var r in ret)
            {
                var tasks = r.Value.Select(async f =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        f.Thumnails.AddRange(await Utility.GetThumbnails(f.FullName, FolderSetting.FfmpegLocation, FolderSetting.ThumbnailLocation, f.Name, thumnailCount, false));
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                });

                await Task.WhenAll(tasks);

                progress.Report((ret.Count, ++current));
            }
        }
        else
        {
            progress.Report((ret.Count, ret.Count));
        }

        return ret;
    }

}
