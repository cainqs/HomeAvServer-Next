using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;

namespace HomeAvServer;

/// <summary>
/// 「115下载」Tab：与门户 3000 的「115下载」页同款能力的桌面版——会话状态、添加离线任务、待下载列表、
/// 网盘浏览/搜索、下载直链。115 登录态由 Mac 引擎（带 --remote-debugging-port 的 115 浏览器）按需获取，
/// 本 Tab 所有操作统经 Management HTTP API（remote 打 Mac:3200，local 打本机 3200），与 Web 门户行为一致：
/// 离线任务签名由引擎机 CDP 生成，下载直链在打开链接的那台机器（本机默认浏览器）落地。
/// 另保留「手动编辑会话」小窗，可粘贴 Cookie/UA 写共享 Redis 兜底。
/// </summary>
public partial class Main
{
    private TabPage D115SessionTab;

    // 会话状态
    private Label D115SessLbl;
    private Label D115SessInfoLbl;
    private Button D115SessionRefreshBtn;
    private Button D115SessionEditBtn;

    // 添加下载
    private TextBox D115UrlsTxt;
    private Button D115AddBtn;
    private Label D115AddStatusLbl;

    // 待下载 / 离线任务
    private ListView D115TasksLv;
    private Button D115TasksRefreshBtn;
    private Button D115TaskDownloadBtn;
    private Button D115TaskCopyBtn;
    private Label D115TasksStatusLbl;

    // 网盘浏览 / 搜索
    private Button D115BackBtn;
    private Button D115RootBtn;
    private Label D115PathLbl;
    private TextBox D115SearchTxt;
    private Button D115SearchBtn;
    private Button D115SearchClearBtn;
    private ListView D115FilesLv;
    private Button D115FileDownloadBtn;
    private Button D115FileCopyBtn;
    private Button D115FileOpenBtn;
    private Label D115FilesStatusLbl;

    private readonly List<(string cid, string name)> _d115Path = new() { ("0", "根目录") };
    private readonly List<D115Row> _d115SearchHits = new();
    private bool _d115SearchMode;
    private bool _d115Loaded;

    private void InitializeD115SessionTab()
    {
        D115SessionTab = new TabPage { Text = "115下载" };

        // ── 会话状态 ──
        D115SessLbl = new Label { Text = "加载中…", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font.FontFamily, 9f) };
        D115SessInfoLbl = new Label { Text = "提示：会话来自引擎机浏览器（CDP）或共享 Redis；实时可用探测引擎机是否可取到登录态。", AutoSize = false, Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText };
        D115SessionRefreshBtn = new Button { Text = "刷新会话", AutoSize = true, MinimumSize = new Size(88, 28), Margin = new Padding(4, 0, 4, 0) };
        D115SessionEditBtn = new Button { Text = "手动编辑…", AutoSize = true, MinimumSize = new Size(88, 28), Margin = new Padding(0) };

        var gSession = new GroupBox { Text = "会话状态（登录由 Mac 引擎维持，Windows 仅消费）", Dock = DockStyle.Fill };
        var tlpS = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), ColumnCount = 3, RowCount = 2 };
        tlpS.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlpS.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tlpS.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tlpS.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlpS.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tlpS.Controls.Add(D115SessLbl, 0, 0);
        tlpS.Controls.Add(D115SessionRefreshBtn, 1, 0);
        tlpS.Controls.Add(D115SessionEditBtn, 2, 0);
        tlpS.Controls.Add(D115SessInfoLbl, 0, 1);
        tlpS.SetColumnSpan(D115SessInfoLbl, 3);
        gSession.Controls.Add(tlpS);

        // ── 添加下载 ──
        var addHint = new Label { Text = "每行一个链接，一次可提交多个；由引擎机 115 浏览器（CDP）代填签名。", AutoSize = false, Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText };
        D115UrlsTxt = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            AcceptsReturn = true,
            Font = new Font("Consolas", 9f),
            Margin = new Padding(0, 4, 0, 4)
        };
        D115AddBtn = new Button { Text = "添加到 115 离线下载", AutoSize = true, MinimumSize = new Size(160, 28), Margin = new Padding(0, 0, 8, 0) };
        D115AddStatusLbl = new Label { Text = "", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

        var gAdd = new GroupBox { Text = "添加下载（磁力/HTTP → 115 离线任务）", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 4, 0) };
        var tlpA = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), ColumnCount = 1, RowCount = 3 };
        tlpA.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlpA.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlpA.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tlpA.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var addBottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 4, 0, 0) };
        addBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        addBottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        addBottom.Controls.Add(D115AddBtn, 0, 0);
        addBottom.Controls.Add(D115AddStatusLbl, 1, 0);
        tlpA.Controls.Add(addHint, 0, 0);
        tlpA.Controls.Add(D115UrlsTxt, 0, 1);
        tlpA.Controls.Add(addBottom, 0, 2);
        gAdd.Controls.Add(tlpA);

        // ── 待下载 / 离线任务 ──
        var tasksHint = new Label { Text = "单击行选中，用下方按钮「下载/复制直链」。", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = SystemColors.GrayText };
        D115TasksRefreshBtn = new Button { Text = "刷新任务", AutoSize = true, MinimumSize = new Size(88, 28), Anchor = AnchorStyles.Right | AnchorStyles.Top };
        D115TasksLv = BuildD115List("待下载/离线任务", new[] { new ColumnHeader { Text = "名称", Width = 300 }, new ColumnHeader { Text = "大小", Width = 90 }, new ColumnHeader { Text = "状态 / 进度", Width = 140 }, new ColumnHeader { Text = "时间", Width = 150 } });
        D115TasksLv.Dock = DockStyle.Fill;
        D115TasksLv.Margin = new Padding(0, 4, 0, 4);
        D115TaskDownloadBtn = new Button { Text = "下载", AutoSize = true, MinimumSize = new Size(80, 28), Margin = new Padding(0, 0, 6, 0) };
        D115TaskCopyBtn = new Button { Text = "复制直链", AutoSize = true, MinimumSize = new Size(88, 28), Margin = new Padding(0, 0, 8, 0) };
        D115TasksStatusLbl = new Label { Text = "未加载", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

        var gTasks = new GroupBox { Text = "待下载 / 离线任务", Dock = DockStyle.Fill, Margin = new Padding(4, 0, 0, 0) };
        var tlpT = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), ColumnCount = 1, RowCount = 3 };
        tlpT.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlpT.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlpT.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tlpT.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var tasksHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        tasksHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tasksHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tasksHeader.Controls.Add(tasksHint, 0, 0);
        tasksHeader.Controls.Add(D115TasksRefreshBtn, 1, 0);
        var tasksBottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 4, 0, 0) };
        tasksBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tasksBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tasksBottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tasksBottom.Controls.Add(D115TaskDownloadBtn, 0, 0);
        tasksBottom.Controls.Add(D115TaskCopyBtn, 1, 0);
        tasksBottom.Controls.Add(D115TasksStatusLbl, 2, 0);
        tlpT.Controls.Add(tasksHeader, 0, 0);
        tlpT.Controls.Add(D115TasksLv, 0, 1);
        tlpT.Controls.Add(tasksBottom, 0, 2);
        gTasks.Controls.Add(tlpT);

        // ── 网盘浏览 / 搜索 ──
        D115BackBtn = new Button { Text = "← 上级", AutoSize = true, MinimumSize = new Size(78, 28), Margin = new Padding(0, 0, 6, 0) };
        D115RootBtn = new Button { Text = "根目录", AutoSize = true, MinimumSize = new Size(78, 28), Margin = new Padding(0, 0, 8, 0) };
        D115PathLbl = new Label { Text = "路径：根目录", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        D115SearchTxt = new TextBox { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9f), Margin = new Padding(0, 0, 6, 0) };
        D115SearchBtn = new Button { Text = "搜索", AutoSize = true, MinimumSize = new Size(74, 28), Margin = new Padding(0, 0, 6, 0) };
        D115SearchClearBtn = new Button { Text = "清除搜索", AutoSize = true, MinimumSize = new Size(88, 28) };
        D115FilesLv = BuildD115List("网盘文件", new[] { new ColumnHeader { Text = "名称", Width = 420 }, new ColumnHeader { Text = "大小", Width = 110 }, new ColumnHeader { Text = "类型", Width = 70 } });
        D115FilesLv.Dock = DockStyle.Fill;
        D115FilesLv.Margin = new Padding(0, 4, 0, 4);
        D115FileDownloadBtn = new Button { Text = "下载", AutoSize = true, MinimumSize = new Size(80, 28), Margin = new Padding(0, 0, 6, 0) };
        D115FileCopyBtn = new Button { Text = "复制直链", AutoSize = true, MinimumSize = new Size(88, 28), Margin = new Padding(0, 0, 6, 0) };
        D115FileOpenBtn = new Button { Text = "进入目录", AutoSize = true, MinimumSize = new Size(92, 28), Margin = new Padding(0, 0, 8, 0) };
        D115FilesStatusLbl = new Label { Text = "", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

        var gFiles = new GroupBox { Text = "网盘浏览 / 搜索（下载直链在浏览器拉取 → 落本机）", Dock = DockStyle.Fill };
        var tlpF = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), ColumnCount = 1, RowCount = 4 };
        tlpF.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlpF.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlpF.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlpF.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tlpF.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var pathBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        pathBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        pathBar.Controls.Add(D115BackBtn, 0, 0);
        pathBar.Controls.Add(D115RootBtn, 1, 0);
        pathBar.Controls.Add(D115PathLbl, 2, 0);
        var searchBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 4, 0, 0) };
        searchBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        searchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchBar.Controls.Add(D115SearchTxt, 0, 0);
        searchBar.Controls.Add(D115SearchBtn, 1, 0);
        searchBar.Controls.Add(D115SearchClearBtn, 2, 0);
        var filesBottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 4, 0, 0) };
        filesBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filesBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filesBottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filesBottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        filesBottom.Controls.Add(D115FileDownloadBtn, 0, 0);
        filesBottom.Controls.Add(D115FileCopyBtn, 1, 0);
        filesBottom.Controls.Add(D115FileOpenBtn, 2, 0);
        filesBottom.Controls.Add(D115FilesStatusLbl, 3, 0);
        tlpF.Controls.Add(pathBar, 0, 0);
        tlpF.Controls.Add(searchBar, 0, 1);
        tlpF.Controls.Add(D115FilesLv, 0, 2);
        tlpF.Controls.Add(filesBottom, 0, 3);
        gFiles.Controls.Add(tlpF);

        // ── 事件绑定 ──
        D115SessionRefreshBtn.Click += async (s, e) => await RefreshD115Async(false);
        D115SessionEditBtn.Click += async (s, e) => await OpenD115SessionEditAsync();
        D115AddBtn.Click += async (s, e) => await AddD115OfflineAsync();
        D115TasksRefreshBtn.Click += async (s, e) => await LoadD115TasksAsync();
        D115TasksLv.DoubleClick += (s, e) => _ = DownloadSelectedD115Async(D115TasksLv);
        D115TaskDownloadBtn.Click += async (s, e) => await DownloadSelectedD115Async(D115TasksLv);
        D115TaskCopyBtn.Click += async (s, e) => await CopySelectedD115Async(D115TasksLv);
        D115BackBtn.Click += (s, e) => D115GoBack();
        D115RootBtn.Click += (s, e) => D115GoRoot();
        D115SearchBtn.Click += async (s, e) => await SearchD115Async();
        D115SearchClearBtn.Click += (s, e) => D115ClearSearch();
        D115SearchTxt.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                _ = SearchD115Async();
            }
        };
        D115FilesLv.DoubleClick += (s, e) => OpenOrDownloadSelectedD115(D115FilesLv);
        D115FileDownloadBtn.Click += async (s, e) => await DownloadSelectedD115Async(D115FilesLv);
        D115FileCopyBtn.Click += async (s, e) => await CopySelectedD115Async(D115FilesLv);
        D115FileOpenBtn.Click += (s, e) => OpenSelectedD115Dir();

        // ── 自适应主布局：左列(会话 : 添加下载 : 待下载 = 2 : 3 : 5) | 右列(网盘浏览占满) = 1 : 1，随主界面缩放 ──
        var tlpLeft = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0, 0, 4, 0) };
        tlpLeft.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlpLeft.RowStyles.Add(new RowStyle(SizeType.Percent, 20f));
        tlpLeft.RowStyles.Add(new RowStyle(SizeType.Percent, 30f));
        tlpLeft.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        gSession.Margin = new Padding(0, 0, 0, 4);
        gAdd.Margin = new Padding(0, 0, 0, 4);
        gTasks.Margin = new Padding(0);
        gFiles.Margin = new Padding(0);
        tlpLeft.Controls.Add(gSession, 0, 0);
        tlpLeft.Controls.Add(gAdd, 0, 1);
        tlpLeft.Controls.Add(gTasks, 0, 2);

        var tlpRoot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(4) };
        tlpRoot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        tlpRoot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        tlpRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tlpRoot.Controls.Add(tlpLeft, 0, 0);
        tlpRoot.Controls.Add(gFiles, 1, 0);

        D115SessionTab.Controls.Add(tlpRoot);
        TabControl.Controls.Add(D115SessionTab);

        // 首次显示时自动加载：会话 + 实时可用 + 根目录 + 离线任务（对齐门户页初始行为）
        Shown += async (s, e) =>
        {
            if (_d115Loaded) return;
            _d115Loaded = true;
            await RefreshD115Async(true);
            _ = LoadD115FilesAsync("0");
            _ = LoadD115TasksAsync();
        };
    }

    // ── ListView 构建 ──

    private static ListView BuildD115List(string name, ColumnHeader[] columns)
    {
        var lv = new ListView
        {
            Name = name,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            ShowItemToolTips = true,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Microsoft YaHei UI", 9f)
        };
        lv.Columns.AddRange(columns);
        return lv;
    }

    /// <summary>ListView item 携带的数据行。</summary>
    private sealed class D115Row
    {
        public string Name = "";
        public string SubA = "";
        public string SubB = "";
        public string PickCode = "";
        public string Cid = "";
        public bool IsDir;
        public string ToolTip = "";
    }

    private static D115Row TagOf(ListViewItem? it) => it?.Tag as D115Row;

    private static void PopulateD115List(ListView lv, IEnumerable<D115Row> rows)
    {
        lv.BeginUpdate();
        try
        {
            lv.Items.Clear();
            foreach (var r in rows)
            {
                var it = new ListViewItem(new[] { r.Name, r.SubA, r.SubB }) { Tag = r };
                if (r.ToolTip.Length > 0) it.ToolTipText = r.ToolTip;
                lv.Items.Add(it);
            }
        }
        finally
        {
            lv.EndUpdate();
        }
    }

    // ── 会话状态 ──

    private async Task RefreshD115Async(bool quiet)
    {
        try
        {
            var s = await Backend.GetD115SessionAsync();
            var cookieOk = !string.IsNullOrEmpty(s?.Cookie);
            var tsTxt = s?.UpdatedAt is long ts && ts > 0
                ? $"（上次写入 {DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime():yyyy-MM-dd HH:mm:ss}）"
                : "";

            var status = await Backend.GetD115StatusAsync();
            var liveTxt = status.Ok ? "是" : "否";
            D115SessInfoLbl.Text = status.Ok
                ? "提示：会话来自引擎机浏览器（CDP）或共享 Redis；实时可用探测引擎机是否可取到登录态。"
                : (!string.IsNullOrEmpty(status.Msg) ? $"实时可用探测失败：{status.Msg}" : "实时可用：否");

            D115SessLbl.Text = $"Redis 缓存会话：{(cookieOk ? "有" : "空")} {tsTxt}　　实时可用：{liveTxt}";
        }
        catch (Exception ex)
        {
            if (!quiet) D115SessInfoLbl.Text = $"读取会话失败：{ex.Message}";
            D115SessLbl.Text = "Redis 缓存会话：获取失败";
        }
    }

    /// <summary>打开手动编辑会话小窗（查看 / 粘贴 Cookie+UA / 保存到共享 Redis / 清空）。</summary>
    private async Task OpenD115SessionEditAsync()
    {
        try
        {
            var s = await Backend.GetD115SessionAsync();
            using var dlg = new D115SessionEditDialog(s?.Cookie ?? "", s?.UserAgent ?? "");
            dlg.ShowDialog(this);
        }
        finally
        {
            // 无论保存/清空/关闭，回来后刷新一次会话卡
            await RefreshD115Async(true);
        }
    }

    /// <summary>手动编辑会话的小模态窗（写共享 Redis 兜底）。</summary>
    private sealed class D115SessionEditDialog : Form
    {
        private readonly TextBox _cookieTxt;
        private readonly TextBox _uaTxt;
        private readonly Label _statusLbl;

        public D115SessionEditDialog(string cookie, string ua)
        {
            Text = "115 会话（共享 Redis d115:cookie / d115:useragent）";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(700, 480);
            Font = new Font("Microsoft YaHei UI", 9f);

            var title = new Label { Text = "Cookie（name=value; ...，可从 115 浏览器/Network 面板复制粘贴）", Location = new Point(12, 12), AutoSize = true };
            _cookieTxt = new TextBox
            {
                Location = new Point(12, 34),
                Size = new Size(676, 200),
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                Text = cookie
            };
            var uaLbl = new Label { Text = "User-Agent", Location = new Point(12, 244), AutoSize = true };
            _uaTxt = new TextBox
            {
                Location = new Point(12, 266),
                Size = new Size(676, 60),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9f),
                Text = ua
            };
            var saveBtn = new Button { Text = "保存到 Redis", Location = new Point(12, 338), Size = new Size(110, 30) };
            var clearBtn = new Button { Text = "清空", Location = new Point(128, 338), Size = new Size(70, 30) };
            var closeBtn = new Button { Text = "关闭", Location = new Point(204, 338), Size = new Size(70, 30) };
            _statusLbl = new Label { Text = "保存写在引擎机与 Windows 共用的 Redis；引擎机 CDP 不可用时作兜底。", Location = new Point(12, 374), AutoSize = true, ForeColor = SystemColors.GrayText };

            saveBtn.Click += async (s, e) =>
            {
                try
                {
                    var ok = await Backend.SaveD115SessionAsync(_cookieTxt.Text?.Trim() ?? "", _uaTxt.Text?.Trim() ?? "");
                    _statusLbl.Text = ok ? "已保存到 Redis" : "保存失败";
                }
                catch (Exception ex) { _statusLbl.Text = $"保存失败：{ex.Message}"; }
            };
            clearBtn.Click += async (s, e) =>
            {
                try
                {
                    await Backend.SaveD115SessionAsync("", "");
                    _cookieTxt.Text = "";
                    _uaTxt.Text = "";
                    _statusLbl.Text = "已清空";
                }
                catch (Exception ex) { _statusLbl.Text = $"清空失败：{ex.Message}"; }
            };
            closeBtn.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { title, _cookieTxt, uaLbl, _uaTxt, saveBtn, clearBtn, closeBtn, _statusLbl });
        }
    }

    // ── 添加下载 ──

    private async Task AddD115OfflineAsync()
    {
        var lines = D115UrlsTxt.Text?.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList() ?? new List<string>();
        if (lines.Count == 0)
        {
            D115AddStatusLbl.Text = "请先输入磁力/HTTP 链接（每行一个）";
            return;
        }
        D115AddStatusLbl.Text = "提交中…（引擎机 CDP 代填签名）";
        try
        {
            var dto = await Backend.AddD115OfflineAsync(lines);
            if (dto.Ok)
            {
                D115AddStatusLbl.Text = $"已提交 {(dto.Count > 0 ? dto.Count : lines.Count)} 个离线任务：{dto.Msg ?? "ok"}";
                D115UrlsTxt.Clear();
                _ = LoadD115TasksAsync();
            }
            else
            {
                D115AddStatusLbl.Text = $"提交失败：{dto.Msg}";
            }
        }
        catch (Exception ex)
        {
            D115AddStatusLbl.Text = $"提交异常：{ex.Message}";
        }
    }

    // ── 离线任务 ──

    private async Task LoadD115TasksAsync()
    {
        D115TasksStatusLbl.Text = "加载中…";
        try
        {
            var dto = await Backend.GetD115OfflineTasksAsync("0", 100);
            var tasks = dto.Tasks ?? new List<Backend.D115OfflineTaskDto>();
            var rows = tasks.Select(t =>
            {
                var prog = t.Progress > 0 ? $"{t.Progress}%" : "—";
                if (t.Status != null || t.Ecs != null) prog += $"  s={t.Status ?? 0} e={t.Ecs ?? 0}";
                return new D115Row
                {
                    Name = t.Name,
                    SubA = string.IsNullOrEmpty(t.SizeText) ? "—" : t.SizeText,
                    SubB = prog,
                    PickCode = t.PickCode ?? "",
                    IsDir = t.Type == "dir",
                    ToolTip = t.TimeText
                };
            }).ToList();
            PopulateD115List(D115TasksLv, rows);
            D115TasksStatusLbl.Text = tasks.Count == 0 ? "暂无任务" : $"{tasks.Count} 个任务";
            if (tasks.Count == 0 && !string.IsNullOrEmpty(dto.Msg))
                D115TasksStatusLbl.Text += $"　{dto.Msg}";
        }
        catch (Exception ex)
        {
            D115TasksStatusLbl.Text = $"加载失败：{ex.Message}";
        }
    }

    // ── 网盘浏览 / 搜索 ──

    private async Task LoadD115FilesAsync(string cid)
    {
        D115FilesStatusLbl.Text = _d115SearchMode ? "" : "加载中…";
        try
        {
            var dto = await Backend.GetD115FilesAsync(cid, 100);
            if (dto.Ok == false)
            {
                D115FilesStatusLbl.Text = dto.Msg.Length > 0 ? dto.Msg : "失败：无会话（请检查引擎机 115 登录态）";
                return;
            }
            var rows = (dto.Data ?? new List<Backend.D115FileRowDto>()).Select(r =>
            {
                var isDir = r.M == 1;
                return new D115Row
                {
                    Name = r.N ?? "",
                    IsDir = isDir,
                    SubA = isDir ? "" : D115FormatBytes(r.S ?? 0),
                    SubB = isDir ? "目录" : "文件",
                    PickCode = r.PickCode ?? "",
                    Cid = !string.IsNullOrEmpty(r.C) ? r.C : (r.Cid ?? ""),
                    ToolTip = r.N ?? ""
                };
            }).ToList();
            PopulateD115List(D115FilesLv, rows);
            D115FilesStatusLbl.Text = rows.Count == 0 ? "该目录没有更多条目。" : "";
            UpdateD115PathLbl();
        }
        catch (Exception ex)
        {
            D115FilesStatusLbl.Text = $"加载失败：{ex.Message}";
        }
    }

    private async Task SearchD115Async()
    {
        var kw = D115SearchTxt.Text?.Trim() ?? "";
        if (kw.Length == 0)
        {
            D115FilesStatusLbl.Text = "请输入关键字（如番号、标题）";
            return;
        }
        D115FilesStatusLbl.Text = "搜索中…";
        try
        {
            var dto = await Backend.SearchD115FilesAsync(kw, 500);
            if (dto.Ok != true)
            {
                D115FilesStatusLbl.Text = dto.Msg.Length > 0 ? dto.Msg : "搜索失败";
                return;
            }
            _d115SearchMode = true;
            _d115SearchHits.Clear();
            foreach (var h in dto.Results ?? new List<Backend.D115SearchHitDto>())
            {
                _d115SearchHits.Add(new D115Row
                {
                    Name = h.Name,
                    IsDir = h.Type == "dir",
                    SubA = string.IsNullOrEmpty(h.SizeText) ? "" : h.SizeText,
                    SubB = h.Type == "dir" ? "目录" : "文件",
                    PickCode = h.PickCode ?? "",
                    ToolTip = h.Path
                });
            }
            PopulateD115List(D115FilesLv, _d115SearchHits);
            D115PathLbl.Text = $"搜索结果：{(dto.Results?.Count ?? 0)} 条（{kw}）";
            D115FilesStatusLbl.Text = _d115SearchHits.Count == 0 ? "无命中" : "";
        }
        catch (Exception ex)
        {
            D115FilesStatusLbl.Text = $"搜索失败：{ex.Message}";
        }
    }

    private void D115ClearSearch()
    {
        if (!_d115SearchMode) return;
        _d115SearchMode = false;
        _d115SearchHits.Clear();
        D115SearchTxt.Clear();
        var current = _d115Path[_d115Path.Count - 1].cid;
        _ = LoadD115FilesAsync(current);
    }

    private void D115GoBack()
    {
        if (_d115SearchMode) { D115ClearSearch(); return; }
        if (_d115Path.Count <= 1) return;
        _d115Path.RemoveAt(_d115Path.Count - 1);
        _ = LoadD115FilesAsync(_d115Path[_d115Path.Count - 1].cid);
    }

    private void D115GoRoot()
    {
        _d115SearchMode = false;
        _d115Path.Clear();
        _d115Path.Add(("0", "根目录"));
        _ = LoadD115FilesAsync("0");
    }

    private void UpdateD115PathLbl()
    {
        D115PathLbl.Text = "路径：" + string.Join(" / ", _d115Path.Select(p => string.IsNullOrEmpty(p.name) ? "…" : p.name));
    }

    private void OpenSelectedD115Dir()
    {
        if (_d115SearchMode) return;
        var r = TagOf(SelectedOf(D115FilesLv));
        if (r == null || !r.IsDir || string.IsNullOrEmpty(r.Cid)) return;
        _d115Path.Add((r.Cid, r.Name));
        _ = LoadD115FilesAsync(r.Cid);
    }

    private void OpenOrDownloadSelectedD115(ListView lv)
    {
        var r = TagOf(SelectedOf(lv));
        if (r == null) return;
        if (r.IsDir && string.IsNullOrEmpty(r.PickCode)) { OpenOrEnterDir(r); return; }
        _ = DownloadD115Async(r, "直接下载");
    }

    private void OpenOrEnterDir(D115Row r)
    {
        if (r.IsDir && !string.IsNullOrEmpty(r.Cid) && !_d115SearchMode)
        {
            _d115Path.Add((r.Cid, r.Name));
            _ = LoadD115FilesAsync(r.Cid);
        }
    }

    // ── 下载 / 复制直链 ──

    private static ListViewItem? SelectedOf(ListView lv)
        => lv.SelectedItems.Count > 0 ? lv.SelectedItems[0] : null;

    private async Task DownloadSelectedD115Async(ListView lv)
    {
        var r = TagOf(SelectedOf(lv));
        if (r != null) await DownloadD115Async(r, r.Name);
    }

    private async Task CopySelectedD115Async(ListView lv)
    {
        var r = TagOf(SelectedOf(lv));
        if (r != null) await CopyD115Async(r, r.Name);
    }

    private async Task DownloadD115Async(D115Row r, string source)
    {
        if (r == null || string.IsNullOrEmpty(r.PickCode))
        {
            D115FilesStatusLbl.Text = "该条目无可下载直链（可能是目录或未就绪文件）";
            return;
        }
        try
        {
            var dto = await Backend.GetD115DownloadUrlAsync(r.PickCode);
            if (dto.Ok && !string.IsNullOrEmpty(dto.Url))
            {
                // 直链交给默认浏览器拉取 → 文件落在「打开」这台 Windows 机器
                Process.Start(new ProcessStartInfo(dto.Url) { UseShellExecute = true });
                D115FilesStatusLbl.Text = $"已开始下载：{(!string.IsNullOrEmpty(dto.FileName) ? dto.FileName : source)}";
            }
            else
            {
                D115FilesStatusLbl.Text = $"取直链失败（{source}）：{dto.Msg}{(dto.Errno is long e && e != 0 ? $" (errno={e})" : "")}";
            }
        }
        catch (Exception ex)
        {
            D115FilesStatusLbl.Text = $"下载异常：{ex.Message}";
        }
    }

    private async Task CopyD115Async(D115Row r, string source)
    {
        if (r == null || string.IsNullOrEmpty(r.PickCode)) return;
        try
        {
            var dto = await Backend.GetD115DownloadUrlAsync(r.PickCode);
            if (dto.Ok && !string.IsNullOrEmpty(dto.Url))
            {
                Clipboard.SetText(dto.Url);
                D115FilesStatusLbl.Text = $"已复制直链：{source}";
            }
            else
            {
                D115FilesStatusLbl.Text = $"取直链失败（{source}）：{dto.Msg}";
            }
        }
        catch (Exception ex)
        {
            D115FilesStatusLbl.Text = $"复制失败：{ex.Message}";
        }
    }

    private static string D115FormatBytes(long bytes)
    {
        if (bytes <= 0) return "";
        var gb = 1024L * 1024 * 1024;
        var mb = 1024 * 1024;
        var kb = 1024;
        return bytes >= gb ? $"{(double)bytes / gb:0.##} GB"
             : bytes >= mb ? $"{(double)bytes / mb:0.#} MB"
             : bytes >= kb ? $"{bytes / kb} KB"
             : $"{bytes} B";
    }
}