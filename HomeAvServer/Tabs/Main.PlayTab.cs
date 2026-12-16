using HomeAvServer.Controls;
using Managers;
using Managers.Models;
using Managers.Settings;
using System.Diagnostics;

namespace HomeAvServer;

public partial class Main
{
    private List<MyFileInfoWin> _allPlayTabFiles;
    private List<PlayTabFileItem> _allPlayTabFileItems;
    private List<PlayTabFileItem> _currentDisplayItems;
    private int _playCurrentPage = 1;
    private int _playTotalPages = 1;
    private const int PlayPageSize = 20;
    private bool _playTabInitialized;
    private System.Windows.Forms.Timer _playResizeTimer;
    private int _lastPlayPanelWidth = -1;
    private readonly Dictionary<string, int> _playTimesCache = new(StringComparer.OrdinalIgnoreCase);
    private CheckBox _playRandomCheck;
    private CheckBox _playFavoriteOnlyCheck;
    private ComboBox _playGenreCombo;
    private bool _playRandom;

    private async void PlayRefreshBtn_Click(object sender, EventArgs e)
    {
        try
        {
            EnsurePlayExtras();
            _playCurrentPage = 1;
            PlayActorCombo.Text = "";
            PlayDirectorCombo.Text = "";
            PlayPublisherCombo.Text = "";
            PlayCodeSearchTextBox.Text = "";
            if (_playGenreCombo != null) _playGenreCombo.Text = "";
            // 「刷新」= 强制重扫并重写 Redis（24h）；随机勾选状态保留。
            await PlayTabLoad(force: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task PlayTabLoad(bool force = false)
    {
        EnsurePlayExtras();
        PlayRefreshBtn.Enabled = false;

        PlayProgressBar.Value = 0;
        PlayProgressBar.Maximum = 100;
        PlayProgressBar.Visible = true;
        PlayProgressLabel.Visible = true;
        PlayProgressLabel.Text = "Loading...";

        if (!force)
        {
            var cachedItems = await FileManager.GetPlayTabFileItemsFromCache();
            if (cachedItems != null && cachedItems.Count > 0)
            {
                _allPlayTabFileItems = cachedItems;
                PlayProgressLabel.Text = $"Loaded {_allPlayTabFileItems.Count} items from cache";

                var cachedMetadata = await Backend.GetDatabaseMetadata();
                PopulatePlayFilters(cachedMetadata);
                PopulateGenreFilter();

                _playTabInitialized = true;
                _playCurrentPage = 1;
                PlayActorCombo.Text = "";
                PlayDirectorCombo.Text = "";
                PlayPublisherCombo.Text = "";
                PlayCodeSearchTextBox.Text = "";
                if (_playGenreCombo != null) _playGenreCombo.Text = "";
                await LoadFavoritesAsync(force: true);
                ApplyPlayFilterAndRender();
                PlayRefreshBtn.Enabled = true;
                return;
            }
        }

        string scanMsg = "";

        var scanProgress = new Progress<(int current, int total, string message)>(p =>
        {
            scanMsg = p.message;
            int pct = p.total > 0 ? (int)(p.current * 50.0 / p.total) : 0;
            if (pct > 50) pct = 50;
            PlayProgressBar.Value = pct;
            PlayProgressLabel.Text = string.IsNullOrEmpty(scanMsg) ? "Loading..." : scanMsg;
        });

        var scanTask = FileManager.GetPlayTabFiles(forceRefresh: force, progress: scanProgress);
        var apiTask = Backend.GetAllDatabaseVideosAsync();

        await Task.WhenAll(scanTask, apiTask);

        PlayProgressBar.Value = 50;
        PlayProgressLabel.Text = "Fetching video metadata complete";

        var allFiles = scanTask.Result;
        var allVideos = apiTask.Result;

        if (allFiles.Count == 0)
        {
            PlayProgressLabel.Text = "No video files found";
            PlayRefreshBtn.Enabled = true;
            return;
        }

        _allPlayTabFiles = allFiles;

        PlayProgressLabel.Text = $"Matching {allFiles.Count} files with {allVideos.Count} videos...";

        // 类型(genres)：本地 DB 可用时，只查文件中出现的番号。
        var genresByCode = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var db = JavLibraryCrawler.JavLibraryServices.Database;
            if (db != null)
            {
                var codes = allFiles.Select(f => f.AvId)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim().ToUpperInvariant())
                    .Distinct()
                    .ToList();
                if (codes.Count > 0)
                {
                    var genreVideos = await db.GetVideosByCodes(codes);
                    foreach (var g in genreVideos
                        .Where(v => v.Genres != null && v.Genres.Count > 0)
                        .GroupBy(v => (v.Code ?? "").ToUpperInvariant()))
                    {
                        genresByCode[g.Key] = g.First().Genres;
                    }
                }
            }
        }
        catch { /* genres 失败不影响主流程 */ }

        _allPlayTabFileItems = FileManager.MatchPlayTabFileItems(allFiles, allVideos, genresByCode);

        var hasCovers = _allPlayTabFileItems.Any(i => !string.IsNullOrEmpty(i.CoverImage));
        // 元数据接口返回空（DB 不可用 / 接口瞬时失败）且无任何封面时，不缓存坏结果。
        if (_allPlayTabFileItems.Count > 0 && (allVideos.Count > 0 || hasCovers))
        {
            await FileManager.SavePlayTabFileItemsToCache(_allPlayTabFileItems, 60 * 60 * 24); // 24h
        }

        PlayProgressBar.Value = 100;
        PlayProgressLabel.Text = $"Loaded {_allPlayTabFileItems.Count} items ({_allPlayTabFileItems.Count(i => !string.IsNullOrEmpty(i.CoverImage))} with covers)";
        if (allVideos.Count == 0)
        {
            PlayProgressLabel.Text += " — 元数据接口未返回数据，封面可能缺失";
        }

        var metadata = await Backend.GetDatabaseMetadata();
        PopulatePlayFilters(metadata);
        PopulateGenreFilter();
        PlayProgressLabel.Text = $"Ready — {metadata.Directors?.Count ?? 0} directors, {metadata.Actors?.Count ?? 0} actors";

        _playTabInitialized = true;

        _playCurrentPage = 1;
        PlayActorCombo.Text = "";
        PlayDirectorCombo.Text = "";
        PlayPublisherCombo.Text = "";
        PlayCodeSearchTextBox.Text = "";
        if (_playGenreCombo != null) _playGenreCombo.Text = "";
        await LoadFavoritesAsync(force: true);
        ApplyPlayFilterAndRender();
        PlayRefreshBtn.Enabled = true;
    }

    private void PopulatePlayFilters(DatabaseMetadata metadata)
    {
        PlayActorCombo.Items.Clear();
        PlayDirectorCombo.Items.Clear();
        PlayPublisherCombo.Items.Clear();

        if (metadata.Actors != null)
        {
            foreach (var a in metadata.Actors) PlayActorCombo.Items.Add(a);
        }
        if (metadata.Directors != null)
        {
            foreach (var d in metadata.Directors) PlayDirectorCombo.Items.Add(d);
        }
        if (metadata.Publishers != null)
        {
            foreach (var p in metadata.Publishers) PlayPublisherCombo.Items.Add(p);
        }
    }

    private void EnsurePlayExtras()
    {
        if (_playRandomCheck != null) return;

        _playGenreCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
            Location = new Point(582, 56),
            Size = new Size(110, 28),
            Name = "PlayGenreCombo",
        };
        _playRandomCheck = new CheckBox
        {
            Text = "随机",
            Location = new Point(700, 60),
            AutoSize = true,
            Name = "PlayRandomCheck",
        };
        _playRandomCheck.CheckedChanged += (s, e) =>
        {
            _playRandom = _playRandomCheck.Checked;
            ApplyPlayFilterAndRender();
        };
        _playFavoriteOnlyCheck = new CheckBox
        {
            Text = "只看喜爱",
            Location = new Point(762, 60),
            AutoSize = true,
            Name = "PlayFavoriteOnlyCheck",
        };
        _playFavoriteOnlyCheck.CheckedChanged += (s, e) => ApplyPlayFilterAndRender();
        PlaySearchBtn.Text = "应用";

        PlayUpperPanel.Controls.Add(_playGenreCombo);
        PlayUpperPanel.Controls.Add(_playRandomCheck);
        PlayUpperPanel.Controls.Add(_playFavoriteOnlyCheck);
    }

    private void PopulateGenreFilter()
    {
        if (_playGenreCombo == null || _allPlayTabFileItems == null) return;
        var cur = _playGenreCombo.Text;
        _playGenreCombo.Items.Clear();
        var genres = _allPlayTabFileItems
            .Where(i => i.Genres != null)
            .SelectMany(i => i.Genres)
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g)
            .ToList();
        foreach (var g in genres) _playGenreCombo.Items.Add(g);
        _playGenreCombo.Text = cur;
    }

    /// <summary>按顶部筛选框过滤（不排序）。</summary>
    private List<PlayTabFileItem> FilterPlayItems()
    {
        if (_allPlayTabFileItems == null) return new List<PlayTabFileItem>();
        string actor = PlayActorCombo.Text.Trim();
        string director = PlayDirectorCombo.Text.Trim();
        string publisher = PlayPublisherCombo.Text.Trim();
        string codePrefix = PlayCodeSearchTextBox.Text.Trim();
        string genre = _playGenreCombo?.Text.Trim() ?? "";
        bool favoriteOnly = _playFavoriteOnlyCheck?.Checked == true;

        return _allPlayTabFileItems.Where(item =>
        {
            if (favoriteOnly && !IsFavoriteCode(item.Code))
                return false;
            if (!string.IsNullOrWhiteSpace(codePrefix) &&
                (string.IsNullOrEmpty(item.Code) || !item.Code.Contains(codePrefix, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (!string.IsNullOrWhiteSpace(actor) &&
                (item.Actors == null || !item.Actors.Any(a => a.Contains(actor, StringComparison.OrdinalIgnoreCase))))
                return false;
            if (!string.IsNullOrWhiteSpace(director) &&
                (string.IsNullOrEmpty(item.Director) || !item.Director.Contains(director, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (!string.IsNullOrWhiteSpace(publisher) &&
                (string.IsNullOrEmpty(item.Publisher) || !item.Publisher.Contains(publisher, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (!string.IsNullOrWhiteSpace(genre) &&
                (item.Genres == null || !item.Genres.Any(g => g.Contains(genre, StringComparison.OrdinalIgnoreCase))))
                return false;
            return true;
        }).ToList();
    }

    /// <summary>应用当前筛选 + 随机状态并渲染第一页。随机 = 对整份筛选结果一次性洗牌（翻页稳定）。</summary>
    private void ApplyPlayFilterAndRender()
    {
        if (_allPlayTabFileItems == null) return;
        var matched = FilterPlayItems();
        if (_playRandom) matched = Shuffle(matched);

        _currentDisplayItems = matched;
        _playTotalPages = (int)Math.Ceiling((double)matched.Count / PlayPageSize);
        if (_playTotalPages == 0) _playTotalPages = 1;
        _playCurrentPage = 1;

        var pageItems = matched.Take(PlayPageSize).ToList();
        PlayPageLabel.Text = $"{_playCurrentPage}/{_playTotalPages}";
        PlayProgressLabel.Text = $"共 {matched.Count} 部" + (_playRandom ? "（随机）" : "");
        RenderPlayCards(pageItems);
    }

    private void PlayCard_FilterRequested(string kind, string value)
    {
        switch (kind)
        {
            case "genre": if (_playGenreCombo != null) _playGenreCombo.Text = value; break;
            case "actor": PlayActorCombo.Text = value; break;
            case "director": PlayDirectorCombo.Text = value; break;
            case "publisher": PlayPublisherCombo.Text = value; break;
            case "prefix": PlayCodeSearchTextBox.Text = value; break;
        }
        // 与 mac 一致：只回填筛选框，用户点「应用」再过滤。
    }

    private static string PrefixOf(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var i = code.IndexOf('-');
        return i > 0 ? code.Substring(0, i) : code;
    }

    private async Task ShowRandomPlayTabFiles()
    {
        if (_allPlayTabFileItems == null || _allPlayTabFileItems.Count == 0)
        {
            if (_allPlayTabFiles != null && _allPlayTabFiles.Count > 0)
            {
                _allPlayTabFileItems = await Backend.GetPlayTabFileItems(_allPlayTabFiles, forceRefresh: false);
            }
            else
            {
                return;
            }
        }

        _currentDisplayItems = Shuffle(_allPlayTabFileItems);
        _playCurrentPage = 1;
        _playTotalPages = (int)Math.Ceiling((double)_currentDisplayItems.Count / PlayPageSize);
        if (_playTotalPages == 0) _playTotalPages = 1;
        var pageItems = _currentDisplayItems.Take(PlayPageSize).ToList();
        PlayPageLabel.Text = $"{_playCurrentPage}/{_playTotalPages}";
        RenderPlayCards(pageItems);
    }

    private static List<T> Shuffle<T>(IList<T> source)
    {
        var list = source.ToList();
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    private void RenderPlayCards(List<PlayTabFileItem> items)
    {
        _selectedPlayCards.Clear();
        _lastClickedPlayCard = null;

        foreach (Control c in PlayMainPanel.Controls)
        {
            if (c is PlayCard oldCard) oldCard.Dispose();
        }
        PlayMainPanel.Controls.Clear();

        PlayMainPanel.SuspendLayout();

        foreach (var item in items)
        {
            var card = new PlayCard(item.FilePath, !string.IsNullOrEmpty(item.Code) ? item.Code : Path.GetFileNameWithoutExtension(item.FilePath));
            card.Code = item.Code;
            card.FilterActors = item.Actors ?? new List<string>();
            card.FilterGenres = item.Genres ?? new List<string>();
            card.FilterDirector = item.Director;
            card.FilterPublisher = item.Publisher;
            card.FilterPrefix = PrefixOf(item.Code);
            card.PlayCardClicked += PlayCard_Click;
            card.PlayCardDoubleClicked += PlayCard_DoubleClick;
            card.DeleteLocalFileRequested += PlayCard_DeleteLocalFile;
            card.RefreshCoverRequested += PlayCard_RefreshCover;
            card.FilterRequested += PlayCard_FilterRequested;
            card.FavoriteToggleRequested += PlayCard_FavoriteToggle;
            card.SetFavoriteState(IsFavoriteCode(item.Code));

            // 优先本地同名封面，缺失再走远程 URL
            var localJpg = Path.ChangeExtension(item.FilePath, ".jpg");
            var localJpeg = Path.ChangeExtension(item.FilePath, ".jpeg");
            if (File.Exists(localJpg))
            {
                card.LoadCoverFromFile(localJpg);
            }
            else if (File.Exists(localJpeg))
            {
                card.LoadCoverFromFile(localJpeg);
            }
            else if (!string.IsNullOrEmpty(item.CoverImage))
            {
                card.LoadCoverFromUrl(item.CoverImage);
            }

            PlayMainPanel.Controls.Add(card);
        }

        PlayMainPanel.ResumeLayout(true);

        ResizePlayCards(force: true);

        _ = LoadPlayTabPlayTimes();
    }

    private async void PlayCard_FavoriteToggle(object sender, EventArgs e)
    {
        var card = sender as PlayCard;
        if (card == null || string.IsNullOrEmpty(card.Code)) return;
        var fav = await ToggleFavoriteCodeAsync(card.Code);
        card.SetFavoriteState(fav);
        if (_playFavoriteOnlyCheck?.Checked == true)
        {
            // 只看喜爱模式下取消喜爱 → 立即从当前视图移除；延迟到事件返回后再重渲染
            BeginInvoke(new Action(ApplyPlayFilterAndRender));
        }
    }

    private async void PlaySearchBtn_Click(object sender, EventArgs e)
    {
        EnsurePlayExtras();
        await LoadFavoritesAsync(force: true);
        ApplyPlayFilterAndRender();
    }

    private async void PlaySearchBtn_Click_Legacy(object sender, EventArgs e)
    {
        try
        {
            if (_allPlayTabFileItems == null || _allPlayTabFileItems.Count == 0) return;

            string actor = PlayActorCombo.Text.Trim();
        string director = PlayDirectorCombo.Text.Trim();
        string publisher = PlayPublisherCombo.Text.Trim();
        string codePrefix = PlayCodeSearchTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(actor) && string.IsNullOrWhiteSpace(director) && string.IsNullOrWhiteSpace(publisher) && string.IsNullOrWhiteSpace(codePrefix))
        {
            _playCurrentPage = 1;
            await ShowRandomPlayTabFiles();
            return;
        }

        var matched = _allPlayTabFileItems.Where(item =>
        {
            if (!string.IsNullOrWhiteSpace(codePrefix) &&
                (string.IsNullOrEmpty(item.Code) || !item.Code.Contains(codePrefix, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (!string.IsNullOrWhiteSpace(actor) &&
                (item.Actors == null || !item.Actors.Any(a => a.Contains(actor, StringComparison.OrdinalIgnoreCase))))
                return false;

            if (!string.IsNullOrWhiteSpace(director) &&
                (string.IsNullOrEmpty(item.Director) || !item.Director.Contains(director, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (!string.IsNullOrWhiteSpace(publisher) &&
                (string.IsNullOrEmpty(item.Publisher) || !item.Publisher.Contains(publisher, StringComparison.OrdinalIgnoreCase)))
                return false;

            return true;
        }).ToList();

        _currentDisplayItems = matched;
        _playTotalPages = (int)Math.Ceiling((double)matched.Count / PlayPageSize);
        if (_playTotalPages == 0) _playTotalPages = 1;
        _playCurrentPage = 1;

        var pageItems = matched.Skip((_playCurrentPage - 1) * PlayPageSize).Take(PlayPageSize).ToList();
        PlayPageLabel.Text = $"{_playCurrentPage}/{_playTotalPages}";
        PlayProgressLabel.Text = $"Found {matched.Count} results";

        RenderPlayCards(pageItems);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PlayPreBtn_Click(object sender, EventArgs e)
    {
        if (_currentDisplayItems == null || _currentDisplayItems.Count == 0) return;
        if (_playCurrentPage > 1)
        {
            _playCurrentPage--;
            var pageItems = _currentDisplayItems.Skip((_playCurrentPage - 1) * PlayPageSize).Take(PlayPageSize).ToList();
            PlayPageLabel.Text = $"{_playCurrentPage}/{_playTotalPages}";
            RenderPlayCards(pageItems);
        }
    }

    private void PlayNextBtn_Click(object sender, EventArgs e)
    {
        if (_currentDisplayItems == null || _currentDisplayItems.Count == 0) return;
        if (_playCurrentPage < _playTotalPages)
        {
            _playCurrentPage++;
            var pageItems = _currentDisplayItems.Skip((_playCurrentPage - 1) * PlayPageSize).Take(PlayPageSize).ToList();
            PlayPageLabel.Text = $"{_playCurrentPage}/{_playTotalPages}";
            RenderPlayCards(pageItems);
        }
    }

    private async Task LoadPlayTabPlayTimes()
    {
        var cards = PlayMainPanel.Controls.OfType<PlayCard>().ToList();
        var semaphore = new SemaphoreSlim(8);

        var tasks = cards.Select(async card =>
        {
            var fileName = Path.GetFileName(card.FilePath);
            if (string.IsNullOrEmpty(fileName)) return;

            if (_playTimesCache.TryGetValue(fileName, out var cached))
            {
                if (cached > 0 && !card.IsDisposed)
                {
                    card.PlayTimes = cached;
                }
                return;
            }

            await semaphore.WaitAsync();
            try
            {
                var playTimes = await Backend.GetPlayHistory(fileName);
                _playTimesCache[fileName] = playTimes;
                if (playTimes > 0 && !card.IsDisposed)
                {
                    card.PlayTimes = playTimes;
                }
            }
            catch (Exception ex) { Debug.WriteLine($"[LoadPlayTabPlayTimes] {ex.Message}"); }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    private void PlayCard_Click(object sender, EventArgs e)
    {
        var card = (PlayCard)sender;
        var mouseArgs = e as MouseEventArgs;
        bool shiftHeld = ModifierKeys.HasFlag(Keys.Shift);
        bool ctrlHeld = ModifierKeys.HasFlag(Keys.Control);

        if (ctrlHeld)
        {
            card.IsSelected = !card.IsSelected;
            if (card.IsSelected)
                _selectedPlayCards.Add(card);
            else
                _selectedPlayCards.Remove(card);
        }
        else if (shiftHeld && _lastClickedPlayCard != null)
        {
            var cards = PlayMainPanel.Controls.OfType<PlayCard>().ToList();
            int lastIdx = cards.IndexOf(_lastClickedPlayCard);
            int curIdx = cards.IndexOf(card);
            if (lastIdx >= 0 && curIdx >= 0)
            {
                int start = Math.Min(lastIdx, curIdx);
                int end = Math.Max(lastIdx, curIdx);
                for (int i = start; i <= end; i++)
                {
                    if (!cards[i].IsSelected)
                    {
                        cards[i].IsSelected = true;
                        _selectedPlayCards.Add(cards[i]);
                    }
                }
            }
        }
        else
        {
            foreach (var prev in _selectedPlayCards)
                prev.IsSelected = false;
            _selectedPlayCards.Clear();
            card.IsSelected = true;
            _selectedPlayCards.Add(card);
        }

        _lastClickedPlayCard = card;
    }

    private async void PlayCard_DoubleClick(object sender, EventArgs e)
    {
        try
        {
            var card = (PlayCard)sender;
            StartPotPlayer(@"" + card.FilePath);
            var playTimes = await Backend.SetPlayHistory(Path.GetFileName(card.FilePath));
            card.PlayTimes = playTimes;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void PlayCard_DeleteLocalFile(object sender, EventArgs e)
    {
        var card = (PlayCard)sender;
        var fileName = Path.GetFileName(card.FilePath);
        var result = MessageBox.Show($"确定要删除本地文件吗？\n\n{fileName}", "删除确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (result != DialogResult.Yes) return;

        try
        {
            if (File.Exists(card.FilePath))
            {
                var deleted = await Backend.DeleteFile(card.FilePath);
                if (!deleted)
                {
                    // 删除失败：不要移除卡片/列表项——文件仍在磁盘上，移除会让用户误以为删掉了。
                    MessageBox.Show($"删除失败（文件可能被占用或权限不足）：\n{card.FilePath}", "删除失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                PlayMainPanel.Controls.Remove(card);
                card.Dispose();
                if (_allPlayTabFileItems != null)
                {
                    _allPlayTabFileItems.RemoveAll(i => i.FilePath == card.FilePath);
                }
                if (_currentDisplayItems != null)
                {
                    _currentDisplayItems.RemoveAll(i => i.FilePath == card.FilePath);
                }
                MessageBox.Show($"已删除: {fileName}", "删除成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show($"文件不存在: {fileName}", "删除失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void PlayCard_RefreshCover(object sender, EventArgs e)
    {
        var card = (PlayCard)sender;

        if (string.IsNullOrEmpty(card.Code))
        {
            MessageBox.Show("无法识别番号，无法刷新封面", "刷新封面", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            var video = new VideoResult { Code = card.Code };
            var newCover = await Backend.RefreshCoverFromJavBusAsync(video);

            if (newCover != null)
            {
                card.LoadCoverFromUrl(newCover);
                if (_allPlayTabFileItems != null)
                {
                    var item = _allPlayTabFileItems.FirstOrDefault(i => i.FilePath == card.FilePath);
                    if (item != null) item.CoverImage = newCover;
                }
                if (_currentDisplayItems != null)
                {
                    var item = _currentDisplayItems.FirstOrDefault(i => i.FilePath == card.FilePath);
                    if (item != null) item.CoverImage = newCover;
                }
                MessageBox.Show($"{card.Code} 封面已从 JavBus 更新", "刷新成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show($"未在 JavBus 上找到 {card.Code} 的封面", "刷新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"刷新封面失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PlayMainPanel_Resize(object sender, EventArgs e)
    {
        // 拖动缩放窗口时 resize 事件高频触发，防抖后只重排一次
        if (_playResizeTimer == null)
        {
            _playResizeTimer = new System.Windows.Forms.Timer { Interval = 120 };
            _playResizeTimer.Tick += (s, ev) =>
            {
                _playResizeTimer.Stop();
                ResizePlayCards();
            };
        }

        _playResizeTimer.Stop();
        _playResizeTimer.Start();
    }

    private void ResizePlayCards()
    {
        ResizePlayCards(force: false);
    }

    private void ResizePlayCards(bool force)
    {
        if (PlayMainPanel.Controls.Count == 0) return;

        int padding = PlayMainPanel.Padding.Horizontal;
        int availableWidth = PlayMainPanel.ClientRectangle.Width - padding - SystemInformation.VerticalScrollBarWidth;

        // 宽度没变时跳过，避免无谓重排
        if (!force && availableWidth == _lastPlayPanelWidth) return;
        _lastPlayPanelWidth = availableWidth;

        int margin = 12;
        const int cols = 5;

        int totalMargin = (cols + 1) * margin;
        int cardWidth = (availableWidth - totalMargin) / cols;
        int cardHeight = (int)(cardWidth * 9f / 16f);

        PlayMainPanel.SuspendLayout();
        foreach (var card in PlayMainPanel.Controls.OfType<PlayCard>())
        {
            card.SetCardSize(cardWidth, cardHeight);
        }
        PlayMainPanel.ResumeLayout(true);
    }
}
