using HomeAvServer.Controls;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using System.Linq;

namespace HomeAvServer;

public partial class Main
{
    private List<MyFileInfoWin> _chooseKeepFiles;
    private string _chooseKeepPath;

    // 本次「搜索/刷新」入队的文件总数：总页数的稳定基准。展示/删除只缩短剩余队列，
    // 不改变页数——否则翻页后 _chooseKeepFiles.Count 收缩、总页数被实时重算成更小值，
    // 出现「421 文件 3 页 → 翻页后变 2 页、两页加起来凑不齐总数」的错乱。
    private int _chooseKeepQueuedCount;

    // 「选择保留」会话内已展示缓存：按驱动器分桶。一次「搜索」清空当前驱动器缓存；
    // 「刷新」只列出本驱动器「本次会话还没展示过」的文件——只要出现过（无论是否删除）都不再重复显示，
    // 直到再点一次「搜索」。
    private static readonly Dictionary<string, HashSet<string>> ChooseKeepShownCache = new(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> ChooseKeepShownFor(string folder)
    {
        var key = Path.GetPathRoot(folder) ?? folder;
        if (!ChooseKeepShownCache.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ChooseKeepShownCache[key] = set;
        }
        return set;
    }

    private DuplicateTreePresenter _globalDuplicatePresenter;
    private DuplicateTreePresenter GlobalDuplicatePresenter
        => _globalDuplicatePresenter ??= new DuplicateTreePresenter(GlobalDuplicationTreeView, DuplicateTreeViewNodeMenu);

    private async void GlobalDuplicationSearchBtn_Click(object sender, EventArgs e)
    {
        try
        {
            await GlobalDuplicationSearch();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void GlobalDuplicationCleanBtn_Click(object sender, EventArgs e)
    {
        try
        {
        var data = GlobalDuplicatePresenter.CollectData();
        var (renameCount, deleteCount, deleteSize) = DuplicateTreePresenter.CountSelections(data);

        var res = MessageBox.Show($"Are you sure to rename {renameCount} files…adn delete {deleteCount} files…total size of {Utility.GetAutoSizeString(deleteSize, 1)} ?", "Warning", MessageBoxButtons.YesNo);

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
                await GlobalDuplicationSearch();
            }
        }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task GlobalDuplicationSearch()
    {
        var folder = new List<string>();

        if (GlobalDuplicationKeepCb.Checked)
        {
            folder.Add(FolderSetting.Keep);
        }

        if (GlobalDuplicationRenameCb.Checked)
        {
            folder.Add(FolderSetting.RenamedFolder);
        }

        if (GlobalDuplicationFinCb.Checked)
        {
            folder.Add(FolderSetting.Fin);
        }

        GlobalDuplicationTreeView.Nodes.Clear();

        var files = await Backend.GetGlobalDuplicatedFilesForMerge(folder);
        files = files.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);

        GlobalDuplicatePresenter.ShowTree(files);
    }

    private void GlobalDuplicateTreeView_AfterLabelEdit(object sender, NodeLabelEditEventArgs e)
    {
        GlobalDuplicatePresenter.AfterLabelEdit(e);
    }

    private void GlobalDuplicateTreeView_NodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        GlobalDuplicatePresenter.NodeMouseClick(e);
    }

    private void GlobalDuplicateTreeView_NodeMouseDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        GlobalDuplicatePresenter.NodeMouseDoubleClick(e);
    }

    private void GlobalDuplicateTreeView_AfterCheck(object sender, TreeViewEventArgs e)
    {
        GlobalDuplicatePresenter.AfterCheck(e);
    }

    private void ChooseKeepFolderTxt_Click(object sender, EventArgs e)
    {
        Helper.Helper.OperFolderBroswer((Control)sender, FolderBroswer);
    }

    private async void ChooseKeepBtn_Click(object sender, EventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(ChooseKeepFolderTxt.Text))
            {
                // 搜索：清空本驱动器缓存，重新展示全部文件
                await GetFilesToKeep(ChooseKeepFolderTxt.Text, resetSearch: true);

                await ShowFileToKeep();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ChooseKeepRefreshBtn_Click(object sender, EventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(ChooseKeepFolderTxt.Text))
            {
                // 刷新：保留本驱动器缓存，只显示本次会话还未展示过的文件
                await GetFilesToKeep(ChooseKeepFolderTxt.Text, resetSearch: false);

                await ShowFileToKeep();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ChooseKeepPreBtn_Click(object sender, EventArgs e)
    {
        try
        {
            // 展示即消费：已展示批次已从 _chooseKeepFiles 移除（含删除后重渲染），不可能「回看上一页」。
            // Pre 语义 = 回到剩余队列头部，从头开始展示仍未出现的文件（等价于刷新第一页）。
            await ShowFileToKeep(1);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ChooseKeepNextBtn_Click(object sender, EventArgs e)
    {
        try
        {
            var currentPage = int.Parse(ChooseKeepCurrentPage.Text);
            var totalPage = int.Parse(ChooseKeepTotalPage.Text);

            if (currentPage + 1 <= totalPage)
            {
                // 消费使 _chooseKeepFiles 每次渲染后收缩；页码导航基于「剩余队列」重新计算，
                // ShowFileToKeep 内部会做越界回退，保证翻到末尾不再渲染空白页。
                await ShowFileToKeep(currentPage + 1);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ChooseKeepDeleteBtn_Click(object sender, EventArgs e)
    {
        var toDelete = new List<AvItem>();

        foreach (AvItem avItem in ChooseKeepMainPanel.Controls)
        {
            var isSelected = avItem.Panel.BackColor == Color.Blue;
            // 勾选保留选中：删除未选中的；不勾选：删除选中的
            var shouldDelete = ChooseKeepKeepSelectedCb.Checked ? !isSelected : isSelected;
            if (shouldDelete)
            {
                toDelete.Add(avItem);
            }
        }

        if (toDelete.Count == 0)
        {
            return;
        }

        var totalSize = toDelete.Sum(x =>
        {
            try
            {
                return new FileInfo(x.AvFilePath).Length;
            }
            catch
            {
                return x.AvLength;
            }
        });

        var ret = MessageBox.Show($"删除{toDelete.Count}个文件，总大小{Utility.GetAutoSizeString(totalSize, 1)}?", "Warning", MessageBoxButtons.YesNo);

        if (ret == DialogResult.Yes)
        {
            var deleted = new List<AvItem>();
            var failed = new List<string>();

            foreach (var delete in toDelete)
            {
                try
                {
                    if (await Backend.DeleteFile(delete.AvFilePath))
                    {
                        deleted.Add(delete);
                    }
                    else
                    {
                        failed.Add(delete.AvFilePath);
                    }
                }
                catch (Exception ex)
                {
                    failed.Add($"{delete.AvFilePath} ({ex.Message})");
                }
            }

            // 只移除真正删除成功的项；删除失败的文件仍在磁盘上，保留在面板并提示，
            // 避免「没删掉却不再显示」的状态（展示即消费意味着本次会话它已算看过）。
            foreach (var delete in deleted)
            {
                ChooseKeepMainPanel.Controls.Remove(delete);
                delete.Dispose();
            }

            if (failed.Count > 0)
            {
                var brief = string.Join("\n", failed.Take(5)) + (failed.Count > 5 ? $"\n…共 {failed.Count} 个" : "");
                MessageBox.Show($"删除失败 {failed.Count} 个文件，已保留在原处：\n{brief}", "Notice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // 删除后重渲染当前页：总页数基准稳定（_chooseKeepQueuedCount），页号越界由
            // ShowFileToKeep 内部收敛到有效页；剩余队列队头即「下一批未展示文件」。
            try
            {
                var currentPage = int.Parse(ChooseKeepCurrentPage.Text);
                await ShowFileToKeep(currentPage);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ChooseKeepDeleteBtn] 删除后重渲染失败: {ex}");
            }
        }
    }

    private async Task GetFilesToKeep(string folder, bool resetSearch = true)
    {
        ChooseKeepCurrentPage.Text = "1";
        ChooseKeepTotalPage.Text = "1";

        // 本驱动器已展示缓存：搜索(resetSearch)清空，刷新保留。
        // 注意：这里只把「还没展示过」的选进工作列表，不写入缓存——缓存由 ShowFileToKeep
        // 在真正展示后写入，保证「出现过就不再显示」的粒度是展示而不是扫描。
        var shown = ChooseKeepShownFor(folder);
        if (resetSearch)
        {
            shown.Clear();
        }

        var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, onlyVideo: true, allDirectory: true);

        _chooseKeepPath = folder;
        _chooseKeepFiles = new List<MyFileInfoWin>();

        foreach (var file in files)
        {
            if (shown.Contains(file.FullName))
            {
                continue;
            }

            _chooseKeepFiles.Add(new MyFileInfoWin
            {
                CreateDate = file.CreationTime,
                Extension = file.Extension,
                Folder = file.DirectoryName,
                FullName = file.FullName,
                Length = file.Length,
                LengthStr = Utility.GetAutoSizeString(file.Length, 1),
                Name = file.Name
            });
        }

        // 总页数基准：本次入队的未展示文件总数。之后消费（展示/删除）会缩短 _chooseKeepFiles，
        // 但基准保持本次值，保证「搜索 N 个文件 = 恒定 ceil(N/200) 页」且全部文件都能翻到。
        _chooseKeepQueuedCount = _chooseKeepFiles.Count;

        await FileManager.SaveChooseKeepFilesCache(_chooseKeepFiles);
    }

    private async Task ShowFileToKeep(int page = 1, int size = 200)
    {
        if (_chooseKeepFiles == null || _chooseKeepFiles.Count == 0)
        {
            ChooseKeepMainPanel.Controls.Clear();
            ChooseKeepPageCount.Text = "0";
            ChooseKeepKeepSelectedCb.Left = ChooseKeepPageCount.Right + 10;
            ChooseKeepCurrentPage.Text = "1";
            ChooseKeepTotalPage.Text = "1";
            return;
        }

        var addOne = _chooseKeepQueuedCount % size > 0;

        // 总页数基于本次入队总数（_chooseKeepQueuedCount）保持稳定，不随剩余队列收缩而缩小：
        // 否则 421 个文件搜索时显示 3 页，翻一页后剩余 221 个被重算成 2 页，页码永远对不上总数。
        var pageCount = _chooseKeepQueuedCount == 0 ? 1 : (_chooseKeepQueuedCount / size) + (addOne ? 1 : 0);
        if (page < 1) page = 1;
        if (page > pageCount) page = pageCount;

        ChooseKeepCurrentPage.Text = page.ToString();
        ChooseKeepTotalPage.Text = pageCount.ToString();

        // 展示即消费 + 剩余队列：未展示文件的队头恒为「下一页」。不能再按 (page-1)*size 取偏移——
        // 剩余队列已被队头消费收缩，偏移会跳过队头未展示的整批文件（原列表 201~400 那 200 个），
        // 造成文件永久滞留、页数与总数对不上。这里始终从队头取一批。
        var files = _chooseKeepFiles.Take(size).ToList();

        // 并行加载每个文件的元数据/封面，避免串行 N+1 网络请求
        var avList = new VideoResult[files.Count];
        var semaphore = new SemaphoreSlim(8);

        var tasks = files.Select(async (file, idx) =>
        {
            await semaphore.WaitAsync();
            try
            {
                avList[idx] = await LoadKeepVideo(file);
            }
            catch (Exception ex)
            {
                // 单个文件元数据加载失败不影响整页：以「番号+文件名」兜底渲染，其余文件照常显示
                System.Diagnostics.Debug.WriteLine($"[ShowFileToKeep] LoadKeepVideo 失败 {file.FullName}: {ex.Message}");
                avList[idx] = new VideoResult
                {
                    Code = file.AvId ?? "",
                    Title = file.Name,
                    LocalPic = file.FullName,
                    AvLength = file.Length > int.MaxValue ? 0 : (int)file.Length
                };
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        // 展示后即「已出现过」：写入本驱动器缓存并从待展示列表移除 → 之后任何重渲染/删除后刷新
        // 都不会再把这批文件顶上来，直到重新点一次「搜索」清空缓存。
        var shown = ChooseKeepShownFor(_chooseKeepPath);
        foreach (var f in files)
        {
            shown.Add(f.FullName);
            _chooseKeepFiles.Remove(f);
        }

        ChooseKeepShow(avList.ToList());
    }

    private static async Task<VideoResult> LoadKeepVideo(MyFileInfoWin file)
    {
        VideoResult video = null;

        if (!string.IsNullOrEmpty(file.AvId))
        {
            var videoList = await Backend.QueryVideosAsync(avId: file.AvId);

            if (videoList != null && videoList.Any())
            {
                video = videoList.FirstOrDefault();
            }
        }

        if (video == null)
        {
            video = new VideoResult
            {
                Code = file.AvId ?? "",
                Title = file.Name,
            };
        }

        video.AvLength = file.Length > int.MaxValue ? 0 : (int)file.Length;
        video.LocalPic = file.FullName;

        // 数据库无图片时，尝试 JavLibrary → JavBus 搜索封面。
        // 注意：remote 模式下 Backend.SearchJav 打到远端 /api/manual-rename/search（实时爬虫），可能极慢甚至挂起；
        // 必须加超时（Task.WhenAny），超时就放弃封面直接渲染，绝不能让整页 Task.WhenAll 等它（远端 HttpClient 超时长达 10 分钟）。
        if (string.IsNullOrEmpty(video.PicUrl) && string.IsNullOrEmpty(video.CoverImage) && !string.IsNullOrEmpty(file.AvId))
        {
            try
            {
                var searchTask = Backend.SearchJav(file.AvId);
                if (await Task.WhenAny(searchTask, Task.Delay(2000)) != searchTask)
                {
                    return video; // 爬虫 2s 未返回 → 放弃封面搜索，避免拖死整页渲染
                }

                var searchResults = await searchTask;
                if (searchResults != null && searchResults.Any())
                {
                    var result = searchResults.FirstOrDefault();
                    if (!string.IsNullOrEmpty(result.PicUrl))
                        video.PicUrl = result.PicUrl;
                    if (!string.IsNullOrEmpty(result.CoverImage))
                        video.CoverImage = result.CoverImage;
                    if (!string.IsNullOrEmpty(result.Title) && video.Title == file.Name)
                        video.Title = result.Title;
                    if (result.Id > 0)
                        video.Id = result.Id;
                    if (!string.IsNullOrEmpty(result.Code))
                        video.Code = result.Code;
                }
            }
            catch (Exception ex)
            {
                // 封面搜索失败不致命：文件照常以「番号+文件名」渲染
                System.Diagnostics.Debug.WriteLine($"[LoadKeepVideo] SearchJav 失败 {file.FullName}: {ex.Message}");
            }
        }

        return video;
    }

    private void ChooseKeepShow(List<VideoResult> avs)
    {
        ChooseKeepMainPanel.Controls.Clear();

        ChooseKeepPageCount.Text = avs.Count.ToString();
        ChooseKeepKeepSelectedCb.Left = ChooseKeepPageCount.Right + 10;

        var outerWidth = ChooseKeepMainPanel.Width - 10;
        var singleWidth = outerWidth / 4;
        var singleHeight = (int)(singleWidth / 1.5);

        int x = 2, y = 2;
        const int cols = 4;

        for (int i = 0; i < avs.Count; i++)
        {
            var av = avs[i];

            AvItem item = new(av.Title, av.PicUrl ?? av.CoverImage, av.Code, av.Id, av.AvLength ?? 0, av.LocalPic)
            {
                Width = singleWidth,
                Height = singleHeight,
                Location = new Point(x, y)
            };

            item.AvItemClicked += new AvItem.AvItemClickHandle(ChooseKeepAvItemClicked);

            ChooseKeepMainPanel.Controls.Add(item);

            x += singleWidth + 5;

            if ((i + 1) % cols == 0)
            {
                x = 2;
                y += singleHeight + 2;
            }
        }
    }

    private void ChooseKeepAvItemClicked(object sender, EventArgs e)
    {
        ChooseKeepAvItemClick(sender);
    }

    private void ChooseKeepAvItemClick(object sender)
    {
        ResetPanelManualRenameMainMainPanel();

        PictureBox pb = (PictureBox)sender;
        AvItem av = (AvItem)pb.Parent.Parent;

        if (av.Panel.BackColor != Color.Blue)
        {
            av.Panel.BackColor = Color.Blue;
        }
        else
        {
            av.Panel.BackColor = Color.Transparent;
        }
    }
}
