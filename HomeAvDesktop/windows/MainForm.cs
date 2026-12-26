using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAvDesktop;

public sealed class MainForm : Form, IMessageFilter
{
    private const int SpotlightHotKeyId = 0x484156;
    private const int WmHotKey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkOemTilde = 0xC0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly DesktopConfigStore _store = new();
    private readonly ServiceManager _service;
    private WebView2 _webView;
    private NotifyIcon _tray;
    private ContextMenuStrip _trayMenu;
    private string _bridgeScript = "";
    private string _lastServiceError = "";
    private bool _exiting;
    private bool _trayHintShown;
    private bool _initialized;
    private CoreWebView2Environment _webViewEnv;
    private Form _detailForm;
    private WebView2 _detailWebView;
    private Form _spotlightForm;
    private WebView2 _spotlightWebView;
    private bool _spotlightHotKeyRegistered;
    private readonly ConcurrentDictionary<long, CoreWebView2> _replyTargets = new();

    public MainForm(EventWaitHandle showWindowEvent = null)
    {
        _service = new ServiceManager(_store);
        Text = "HomeAV Next";
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var targetW = Math.Min(wa.Width, Math.Max(1280, (int)(wa.Width * 0.90)));
        var targetH = Math.Min(wa.Height, Math.Max(820, (int)(wa.Height * 0.90)));
        Width = targetW;
        Height = targetH;
        MinimumSize = new Size(Math.Min(1100, wa.Width), Math.Min(700, wa.Height));
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        Icon = LoadAppIcon();
        BackColor = Color.FromArgb(20, 22, 26);

        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(20, 22, 26) };
        Controls.Add(_webView);

        SetupTray();
        Application.AddMessageFilter(this);
        if (showWindowEvent != null) StartSingleInstanceListener(showWindowEvent);
        Shown += OnShownAsync;
        FormClosing += OnFormClosing;
        FormClosed += (_, _) =>
        {
            Application.RemoveMessageFilter(this);
            try { _tray.Visible = false; } catch { }
        };
    }

    public bool PreFilterMessage(ref Message m)
    {
        if ((m.Msg == 0x0100 || m.Msg == 0x0104) && m.WParam.ToInt32() == 0x1B &&
            _spotlightForm != null && !_spotlightForm.IsDisposed && _spotlightForm.Visible &&
            Form.ActiveForm == _spotlightForm)
        {
            HideSpotlightWindow();
            return true;
        }
        return false;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _spotlightHotKeyRegistered = RegisterHotKey(Handle, SpotlightHotKeyId, ModControl | ModNoRepeat, VkOemTilde);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_spotlightHotKeyRegistered)
        {
            UnregisterHotKey(Handle, SpotlightHotKeyId);
            _spotlightHotKeyRegistered = false;
        }
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotKey && m.WParam.ToInt32() == SpotlightHotKeyId)
        {
            Ui(OpenSpotlightFromHotKey);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    private void OpenSpotlightFromHotKey()
    {
        if (_spotlightForm != null && !_spotlightForm.IsDisposed && _spotlightForm.Visible)
        {
            HideSpotlightWindow();
            return;
        }
        var form = EnsureSpotlightWindow();
        ResizeSpotlightWindow(68);
        PositionSpotlightWindow(form);
        form.Show();
        form.TopMost = true;
        form.Activate();
        _ = OpenSpotlightInPanelAsync();
    }

    private Form EnsureSpotlightWindow()
    {
        if (_spotlightForm != null && !_spotlightForm.IsDisposed) return _spotlightForm;
        var form = new Form
        {
            Text = "HomeAV Spotlight",
            Width = 840,
            Height = 68,
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            TopMost = true,
            BackColor = Color.FromArgb(20, 22, 26),
            KeyPreview = true
        };
        var wv = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(20, 22, 26) };
        form.Controls.Add(wv);
        _spotlightForm = form;
        _spotlightWebView = wv;
        form.Shown += async (_, _) =>
        {
            try
            {
                await wv.EnsureCoreWebView2Async(_webViewEnv);
                var core = wv.CoreWebView2;
                if (core == null) return;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.AreDevToolsEnabled = true;
                core.Settings.IsSwipeNavigationEnabled = false;
                if (!string.IsNullOrEmpty(_bridgeScript))
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(_bridgeScript);
                core.WebMessageReceived += OnWebMessageReceived;
                core.NavigationStarting += (_, ev) =>
                {
                    if (Uri.TryCreate(ev.Uri, UriKind.Absolute, out var uri))
                    {
                        var scheme = uri.Scheme.ToLowerInvariant();
                        if (scheme != "http" && scheme != "https" && scheme != "about" && scheme != "data" && scheme != "blob")
                        {
                            if (new[] { "iina", "potplayer", "vlc", "magnet", "file" }.Contains(scheme))
                            {
                                ev.Cancel = true;
                                OpenProtocol(ev.Uri);
                            }
                        }
                    }
                };
                var cfg = _store.Read();
                var portal = DesktopConfigStore.NormalizePortalUrl(cfg).Trim().TrimEnd('/');
                if (!string.IsNullOrEmpty(portal)) core.Navigate(portal + "/spotlight");
            }
            catch { HideSpotlightWindow(); }
        };
        form.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_spotlightForm, form))
            {
                _spotlightForm = null;
                _spotlightWebView = null;
            }
        };
        return form;
    }

    private void PositionSpotlightWindow(Form form)
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var area = screen.WorkingArea;
        var topInset = Math.Min(120, Math.Max(64, (int)(area.Height * 0.11)));
        form.Location = new Point(area.Left + (area.Width - form.Width) / 2, area.Top + topInset);
    }

    private void ResizeSpotlightWindow(double requestedHeight)
    {
        if (_spotlightForm == null || _spotlightForm.IsDisposed) return;
        var area = Screen.FromControl(_spotlightForm).WorkingArea;
        var maxHeight = Math.Min(760, Math.Max(68, area.Bottom - _spotlightForm.Top));
        var height = (int)Math.Ceiling(Math.Clamp(requestedHeight, 68, maxHeight));
        _spotlightForm.SetBounds(_spotlightForm.Left, _spotlightForm.Top, _spotlightForm.Width, height);
    }

    private void HideSpotlightWindow()
    {
        if (_spotlightForm == null || _spotlightForm.IsDisposed) return;
        _spotlightForm.Hide();
    }

    private async Task<bool> OpenSpotlightInPanelAsync()
    {
        if (_spotlightWebView?.CoreWebView2 == null) return false;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                var result = await _spotlightWebView.CoreWebView2.ExecuteScriptAsync(
                    "window.__homeavOpenSpotlight ? (window.__homeavOpenSpotlight(), true) : false");
                if (string.Equals(result, "true", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            await Task.Delay(150);
        }
        return false;
    }

    private void StartSingleInstanceListener(EventWaitHandle showWindowEvent)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (showWindowEvent.WaitOne())
                {
                    if (_exiting || IsDisposed) break;
                    Ui(ShowMainWindow);
                }
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "HomeAvDesktop.SingleInstance"
        };
        thread.Start();
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var ic = Icon.ExtractAssociatedIcon(exe);
                if (ic != null) return ic;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    private void SetupTray()
    {
        _trayMenu = new ContextMenuStrip();
        AddTrayItem("显示主窗口", (_, _) => Ui(ShowMainWindow));
        AddTrayItem("浏览（AvPlayer）", (_, _) => Ui(() => OpenPortalPath("/avplayer")));
        AddTrayItem("抓取任务", (_, _) => Ui(() => OpenPortalPath("/crawler/tasks")));
        AddTrayItem("打开网页版", (_, _) => OpenPortalInBrowser());
        AddTrayItem("启动 / 重连服务", (_, _) => TrayReconnect());
        AddTrayItem("重新加载页面", (_, _) => Ui(() => { if (_webView.CoreWebView2 != null) _webView.Reload(); }));
        AddTrayItem("打开日志目录", (_, _) => OpenLogsFolder());
        _trayMenu.Items.Add(CreateMonitorMenuItem());
        _trayMenu.Items.Add(new ToolStripSeparator());
        AddTrayItem("退出", (_, _) => _ = QuitAppAsync());

        _tray = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "HomeAV Next",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _tray.DoubleClick += (_, _) => Ui(ShowMainWindow);
    }

    private void AddTrayItem(string text, EventHandler handler)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += handler;
        _trayMenu.Items.Add(item);
    }

    private ToolStripMenuItem CreateMonitorMenuItem()
    {
        var monitorItem = new ToolStripMenuItem("切换显示器");
        var sources = new (string Label, string Key)[]
        {
            ("HDMI1", "hdmi1"),
            ("HDMI2", "hdmi2"),
            ("DP", "dp"),
            ("Type-C", "typec"),
        };
        foreach (var (label, key) in sources)
        {
            var item = new ToolStripMenuItem(label);
            item.Click += async (_, _) => await SwitchMonitorAsync(key, label);
            monitorItem.DropDownItems.Add(item);
        }
        return monitorItem;
    }

    private async Task SwitchMonitorAsync(string source, string label)
    {
        var cfg = _store.Read();
        var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
        if (string.IsNullOrWhiteSpace(portal) ||
            !Uri.TryCreate(portal.TrimEnd('/') + "/api/monitor/input", UriKind.Absolute, out var uri))
        {
            ShowTrayNotification("切换显示器失败", "未配置服务器地址", ToolTipIcon.Warning);
            return;
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var json = JsonSerializer.Serialize(new { source });
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(uri, content);
            var body = await resp.Content.ReadAsStringAsync();
            string error = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var errEl)) error = errEl.GetString();
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False && string.IsNullOrEmpty(error))
                    error = "切换失败";
            }
            catch { }
            if (!resp.IsSuccessStatusCode)
            {
                ShowTrayNotification("切换显示器失败", string.IsNullOrEmpty(error) ? $"HTTP {(int)resp.StatusCode}" : error, ToolTipIcon.Error);
                return;
            }
            if (!string.IsNullOrEmpty(error))
            {
                ShowTrayNotification("切换显示器失败", error, ToolTipIcon.Error);
                return;
            }
            ShowTrayNotification("切换显示器", $"已切换到 {label}", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowTrayNotification("切换显示器失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void ShowTrayNotification(string title, string message, ToolTipIcon icon)
    {
        try { _tray.ShowBalloonTip(3000, title, message, icon); } catch { }
    }

    private void Ui(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(action); } catch { } }
        else action();
    }

    private async void OnShownAsync(object sender, EventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await InitWebViewAsync();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(
                "未检测到 Microsoft Edge WebView2 Runtime。\n请安装 WebView2 Runtime（Windows 10/11 通常自带）：\nhttps://developer.microsoft.com/microsoft-edge/webview2/",
                "HomeAV Next", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _exiting = true;
            Close();
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show("WebView2 初始化失败：" + ex.Message, "HomeAV Next", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _exiting = true;
            Close();
            return;
        }

        var cfg = _store.Read();
        if (!cfg.Desktop.StartMinimized) ShowMainWindow();
        if (_webView.CoreWebView2 == null) return;

        NavigateToHtml(LoadingHtml("正在启动并连接 HomeAvServer…"));

        await Task.Run(() =>
        {
            var readCfg = _store.Read();
            var portal = DesktopConfigStore.NormalizePortalUrl(readCfg);
            var err = "";
            if (readCfg.Launcher.Mode == "server" && readCfg.Desktop.AutoStartServer)
            {
                err = _service.Start() ?? "";
            }
            if (readCfg.Launcher.Mode == "client" && readCfg.Desktop.AutoStartServer)
            {
                // client 模式：启动本机文件服务（不启动数据库/Redis/门户），远端门户仍从服务器加载
                err = _service.Start() ?? "";
                if (err.Length == 0)
                {
                    var local = _service.EnsureLocalService(TimeSpan.FromSeconds(25));
                    if (!local.Ok) err = local.Error ?? "本机文件服务未就绪";
                }
            }
            if (readCfg.Launcher.Mode == "server" && !string.IsNullOrEmpty(portal))
            {
                if (!ServiceManager.WaitForPortal(portal, TimeSpan.FromSeconds(err.Length == 0 ? 60 : 5)))
                {
                    if (err.Length == 0) err = $"等待本机门户 {portal} 就绪超时（请查看日志）";
                }
            }
            _lastServiceError = err;
        });

        if (_store.Read().Desktop.StartMinimized) HideToTray();
        LoadTargetUrl();
    }

    private async Task InitWebViewAsync()
    {
        var userDataDir = Path.Combine(_store.DataDir, "webview2");
        Directory.CreateDirectory(userDataDir);
        var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
        _webViewEnv = env;
        await _webView.EnsureCoreWebView2Async(env);
        _bridgeScript = LoadEmbeddedBridgeScript();

        var core = _webView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        if (!string.IsNullOrEmpty(_bridgeScript))
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(_bridgeScript);
        }
        core.WebMessageReceived += OnWebMessageReceived;
        core.NewWindowRequested += (_, ev) =>
        {
            ev.Handled = true;
            HandleNewWindow(ev.Uri);
        };
        core.NavigationStarting += (_, ev) =>
        {
            if (Uri.TryCreate(ev.Uri, UriKind.Absolute, out var uri))
            {
                var scheme = uri.Scheme.ToLowerInvariant();
                if (scheme != "http" && scheme != "https" && scheme != "about" && scheme != "data" && scheme != "blob")
                {
                    if (new[] { "iina", "potplayer", "vlc", "magnet", "file" }.Contains(scheme))
                    {
                        ev.Cancel = true;
                        OpenProtocol(ev.Uri);
                    }
                }
            }
        };
        core.DownloadStarting += (_, ev) =>
        {
            try
            {
                var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                Directory.CreateDirectory(downloads);
                var name = Path.GetFileName(ev.ResultFilePath);
                if (string.IsNullOrWhiteSpace(name)) name = "download";
                ev.ResultFilePath = UniquePath(Path.Combine(downloads, name));
            }
            catch { }
        };
    }

    private static string LoadEmbeddedBridgeScript()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("HomeAvDesktop.native-bridge.js");
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void NavigateToHtml(string html)
    {
        if (_webView.CoreWebView2 != null) _webView.CoreWebView2.NavigateToString(html);
    }

    private static string LoadingHtml(string message)
    {
        const string html = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        html,body{height:100%;margin:0;background:#14161a;color:#e5e7eb;font-family:"Segoe UI",sans-serif;}
        .box{height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:14px;}
        .spinner{width:28px;height:28px;border:3px solid #2d3340;border-top-color:#60a5fa;border-radius:50%;animation:spin 1s linear infinite;}
        @keyframes spin{to{transform:rotate(360deg);}}
        .hint{font-size:12px;color:#9ca3af;max-width:560px;text-align:center;line-height:1.7;}
        button{padding:8px 16px;border-radius:8px;border:1px solid #4b5563;background:#1f2937;color:#e5e7eb;cursor:pointer;}
        </style></head><body><div class="box"><div class="spinner"></div><div>__MSG__</div>
        <div class="hint">本机服务由 HomeAvServerLauncher 启动（PostgreSQL / Redis / 引擎）。首次启动可能需要数秒；如长时间无响应请查看日志目录，或在下方重试。</div>
        <button onclick="window.homeAvNative && window.homeAvNative.reconnect()">重试连接</button>
        </div></body></html>
        """;
        return html.Replace("__MSG__", WebUtility.HtmlEncode(message));
    }

    private static string ErrorHtml(string title, string detail)
    {
        const string html = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        html,body{height:100%;margin:0;background:#14161a;color:#e5e7eb;font-family:"Segoe UI",sans-serif;}
        .box{height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;padding:24px;box-sizing:border-box;text-align:center;}
        .title{font-size:18px;font-weight:600;color:#f87171;} .detail{font-size:13px;color:#9ca3af;max-width:680px;line-height:1.7;word-break:break-all;}
        button{padding:8px 16px;border-radius:8px;border:1px solid #4b5563;background:#1f2937;color:#e5e7eb;cursor:pointer;}
        </style></head><body><div class="box"><div class="title">__TITLE__</div><div class="detail">__DETAIL__</div>
        <button onclick="window.homeAvNative && window.homeAvNative.reconnect()">重试</button>
        </div></body></html>
        """;
        return html.Replace("__TITLE__", WebUtility.HtmlEncode(title)).Replace("__DETAIL__", WebUtility.HtmlEncode(detail));
    }

    private void LoadTargetUrl()
    {
        var cfg = _store.Read();
        var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
        if (string.IsNullOrEmpty(portal))
        {
            NavigateToHtml(ErrorHtml("未配置服务器地址", "当前为「连接外部服务器」模式，但 launcher.json 中没有 serverUrl。请在桌面设置中填写服务器地址（如 http://<server-ip>:3000）。"));
            return;
        }
        if (!Uri.TryCreate(portal, UriKind.Absolute, out var uri))
        {
            NavigateToHtml(ErrorHtml("服务器地址无效", portal));
            return;
        }
        _webView.CoreWebView2?.Navigate(uri.AbsoluteUri);
    }

    private void ShowMainWindow()
    {
        ShowInTaskbar = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void HideToTray()
    {
        // 顺序很重要：必须先改 ShowInTaskbar 再 Hide()。
        // 反序（Hide 后再设 ShowInTaskbar=false）会触发 WinForms 重建窗口句柄，
        // 隐藏后仍残留一个空白窗口。
        ShowInTaskbar = false;
        if (_detailForm != null && !_detailForm.IsDisposed)
        {
            try { _detailForm.Hide(); } catch { }
        }
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            try { _tray.ShowBalloonTip(2000, "HomeAV Next", "已最小化到托盘，双击托盘图标可恢复窗口。", ToolTipIcon.Info); } catch { }
        }
    }

    private void OpenPortalPath(string path)
    {
        var cfg = _store.Read();
        var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
        if (string.IsNullOrEmpty(portal) || !Uri.TryCreate(portal, UriKind.Absolute, out var baseUri)) return;
        if (!Uri.TryCreate(baseUri, path, out var target)) return;
        ShowMainWindow();
        _webView.CoreWebView2?.Navigate(target.AbsoluteUri);
    }

    private void OpenPortalInBrowser()
    {
        var cfg = _store.Read();
        var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
        if (!string.IsNullOrEmpty(portal)) OpenExternal(portal);
    }

    private void OpenExternal(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch { }
    }

    private bool IsInternalPortalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;
        Uri baseUri = _webView?.Source;
        if (baseUri == null || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            var cfg = _store.Read();
            var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
            if (!Uri.TryCreate(portal, UriKind.Absolute, out baseUri)) return false;
        }
        return uri.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) && uri.Port == baseUri.Port;
    }

    private static bool IsTaskDetailWindowUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var p = uri.AbsolutePath;
        if (p.Equals("/crawler/tasks-window", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/crawler/tasks-window/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith("/crawler/tasks/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = p.Substring("/crawler/tasks/".Length);
            return rest.Length > 0 && rest.All(char.IsDigit);
        }
        return false;
    }

    private void HandleNewWindow(string url)
    {
        if (IsInternalPortalUrl(url)) OpenInternalWindow(url, IsTaskDetailWindowUrl(url));
        else OpenProtocol(url);
    }

    private void OpenInternalWindow(string url, bool isDetail = false)
    {
        if (_webViewEnv == null) return;
        if (isDetail && _detailForm != null && !_detailForm.IsDisposed)
        {
            try
            {
                if (_detailWebView?.CoreWebView2 != null) _detailWebView.CoreWebView2.Navigate(url);
                else if (_detailWebView != null) _detailWebView.Source = new Uri(url);
            }
            catch { }
            if (_detailForm.WindowState == FormWindowState.Minimized) _detailForm.WindowState = FormWindowState.Normal;
            _detailForm.Show();
            _detailForm.Activate();
            return;
        }
        var dwa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var form = new Form
        {
            Text = "HomeAV Next - 任务详情",
            Width = Math.Min(dwa.Width, Math.Max(1280, (int)(dwa.Width * 0.88))),
            Height = Math.Min(dwa.Height, Math.Max(820, (int)(dwa.Height * 0.88))),
            MinimumSize = new Size(Math.Min(1000, dwa.Width), Math.Min(660, dwa.Height)),
            StartPosition = FormStartPosition.CenterParent,
            Icon = LoadAppIcon(),
            BackColor = Color.FromArgb(20, 22, 26),
        };
        var wv = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(20, 22, 26) };
        form.Controls.Add(wv);
        form.Shown += async (_, _) =>
        {
            try
            {
                await wv.EnsureCoreWebView2Async(_webViewEnv);
                var c = wv.CoreWebView2;
                if (c == null) return;
                c.Settings.IsStatusBarEnabled = false;
                c.Settings.AreDefaultContextMenusEnabled = true;
                c.Settings.AreDevToolsEnabled = true;
                c.Settings.IsSwipeNavigationEnabled = false;
                if (!string.IsNullOrEmpty(_bridgeScript))
                    await c.AddScriptToExecuteOnDocumentCreatedAsync(_bridgeScript);
                c.NewWindowRequested += (_, ev) =>
                {
                    ev.Handled = true;
                    HandleNewWindow(ev.Uri);
                };
                c.NavigationStarting += (_, ev) =>
                {
                    if (Uri.TryCreate(ev.Uri, UriKind.Absolute, out var uri))
                    {
                        var scheme = uri.Scheme.ToLowerInvariant();
                        if (scheme != "http" && scheme != "https" && scheme != "about" && scheme != "data" && scheme != "blob")
                        {
                            if (new[] { "iina", "potplayer", "vlc", "magnet", "file" }.Contains(scheme))
                            {
                                ev.Cancel = true;
                                OpenProtocol(ev.Uri);
                            }
                        }
                    }
                };
                c.Navigate(url);
            }
            catch { }
        };
        if (isDetail)
        {
            _detailForm = form;
            _detailWebView = wv;
            form.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_detailForm, form))
                {
                    _detailForm = null;
                    _detailWebView = null;
                }
            };
        }
        form.Show(this);
    }

    private static string FindPotPlayerExe()
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(@"potplayer\shell\open\command");
            var cmd = key?.GetValue("") as string;
            if (!string.IsNullOrWhiteSpace(cmd))
            {
                var m = System.Text.RegularExpressions.Regex.Match(cmd, @"^""([^""]+)""|^([^\s]+)");
                if (m.Success)
                {
                    var exe = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (File.Exists(exe)) return exe;
                }
            }
        }
        catch { }
        foreach (var candidate in new[]
        {
            @"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe",
            @"C:\Program Files (x86)\DAUM\PotPlayer\PotPlayerMini.exe",
            @"C:\Program Files\PotPlayer\PotPlayerMini64.exe",
        })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool PlayLocalPaths(List<string> paths)
    {
        try
        {
            var existing = (paths ?? new List<string>()).Where(File.Exists).ToList();
            if (existing.Count == 0) return false;
            var exe = FindPotPlayerExe();
            if (!string.IsNullOrEmpty(exe))
            {
                var args = string.Join(" ", existing.Select(x => "\"" + x + "\""));
                Process.Start(new ProcessStartInfo { FileName = exe, Arguments = args, UseShellExecute = true });
                return true;
            }
            foreach (var p in existing)
            {
                Process.Start(new ProcessStartInfo { FileName = p, UseShellExecute = true });
            }
            return true;
        }
        catch { return false; }
    }

    private static bool PlayLocalPath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var exe = FindPotPlayerExe();
                if (!string.IsNullOrEmpty(exe))
                {
                    Process.Start(new ProcessStartInfo { FileName = exe, Arguments = "\"" + path + "\"", UseShellExecute = true });
                    return true;
                }
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                return true;
            }
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    private void OpenProtocol(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            var scheme = uri.Scheme.ToLowerInvariant();
            if (scheme != "http" && scheme != "https" && !new[] { "iina", "potplayer", "vlc", "magnet", "file" }.Contains(scheme)) return;
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch { }
    }

    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(_store.LogsDir);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + _store.LogsDir + "\"", UseShellExecute = true });
        }
        catch { }
    }

    private void TrayReconnect()
    {
        var cfg = _store.Read();
        if (!cfg.Desktop.StartMinimized) Ui(ShowMainWindow);
        Task.Run(() =>
        {
            var readCfg = _store.Read();
            var portal = DesktopConfigStore.NormalizePortalUrl(readCfg);
            if (readCfg.Launcher.Mode == "client")
            {
                if (readCfg.Desktop.AutoStartServer)
                {
                    var rt = _service.ReadClientRuntime();
                    var localOk = rt != null && ServiceManager.LocalServiceHealth(rt.Value.Url, rt.Value.Token, 800);
                    if (!localOk)
                    {
                        _lastServiceError = _service.Start() ?? "";
                        if (_lastServiceError.Length == 0)
                        {
                            var local = _service.EnsureLocalService(TimeSpan.FromSeconds(25));
                            if (!local.Ok) _lastServiceError = local.Error ?? "本机文件服务未就绪";
                        }
                    }
                }
            }
            else if (readCfg.Launcher.Mode == "server" && readCfg.Desktop.AutoStartServer)
            {
                if (!ServiceManager.HttpReachable(portal, 1200)) _lastServiceError = _service.Start() ?? "";
                ServiceManager.WaitForPortal(portal, TimeSpan.FromSeconds(60));
            }
            Ui(LoadTargetUrl);
        });
    }

    private void OnFormClosing(object sender, FormClosingEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true;
        var cfg = _store.Read().Desktop;
        if (cfg.CloseBehavior == "exit")
        {
            BeginInvoke(new Action(async () => await QuitAppAsync()));
        }
        else
        {
            HideToTray();
        }
    }

    private async Task QuitAppAsync()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            var cfg = _store.Read();
            if (cfg.Desktop.StopServiceOnExit && _service.IsRunning)
            {
                await _service.StopAsync();
            }
        }
        catch { }
        Ui(() =>
        {
            try { _tray.Visible = false; } catch { }
            Close();
            Application.Exit();
        });
    }

    // ───────────────────────── Native bridge ─────────────────────────

    private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string raw;
        try { raw = e.WebMessageAsJson; } catch { return; }
        JsonObject root;
        try { root = JsonNode.Parse(raw) as JsonObject; } catch { return; }
        if (root == null) return;
        var id = root["id"] is JsonValue idv && idv.TryGetValue<long>(out var li) ? li : 0;
        var method = root["method"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : "";
        var p = root["params"] as JsonObject ?? new JsonObject();
        if (id != 0 && sender is CoreWebView2 source) _replyTargets[id] = source;
        HandleBridge(id, method, p);
    }

    private void Reply(long id, bool ok, JsonNode result = null, string error = null)
    {
        var payload = new JsonObject { ["id"] = id, ["ok"] = ok };
        if (ok) payload["result"] = result ?? JsonValue.Create((string)null);
        else payload["error"] = error ?? "unknown error";
        var json = payload.ToJsonString();
        CoreWebView2 target = null;
        if (id != 0) _replyTargets.TryRemove(id, out target);
        target ??= _webView?.CoreWebView2;
        Ui(() =>
        {
            try { target?.PostWebMessageAsJson(json); } catch { }
        });
    }

    private static bool ParamBool(JsonObject p, string key, bool def)
    {
        if (p.TryGetPropertyValue(key, out var n) && n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var b2)) return b2;
            if (v.TryGetValue<int>(out var i)) return i != 0;
        }
        return def;
    }

    private static int ParamInt(JsonObject p, string key, int def)
    {
        if (p.TryGetPropertyValue(key, out var n) && n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var pi)) return pi;
        }
        return def;
    }

    private static string ParamString(JsonObject p, string key)
    {
        if (p.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private JsonObject MakePayload(FullDesktopConfig cfg, bool reachable, string extraError = null)
    {
        var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
        var resolved = _service.ResolveLauncher();
        // client 模式：桌面壳拉起的「本机服务」即本机文件服务，状态按其健康检查判定
        if (cfg.Launcher.Mode == "client")
        {
            var rt = _service.ReadClientRuntime();
            reachable = rt != null && ServiceManager.LocalServiceHealth(rt.Value.Url, rt.Value.Token, 800);
        }
        var d = new JsonObject
        {
            ["platform"] = "windows",
            ["dataDir"] = _store.DataDir,
            ["mode"] = cfg.Launcher.Mode,
            ["serverUrl"] = cfg.Launcher.ServerUrl ?? "",
            ["portalPort"] = cfg.Launcher.PortalPort,
            ["closeBehavior"] = cfg.Desktop.CloseBehavior,
            ["startMinimized"] = cfg.Desktop.StartMinimized,
            ["autoStartServer"] = cfg.Desktop.AutoStartServer,
            ["stopServiceOnExit"] = cfg.Desktop.StopServiceOnExit,
            ["portalUrl"] = portal,
            ["launcherPath"] = resolved?.Display ?? "",
            ["serviceRunning"] = _service.IsRunning,
            ["ownedService"] = _service.IsRunning,
            ["serviceReachable"] = reachable,
            ["lastError"] = extraError ?? _lastServiceError
        };
        var pid = _service.Pid;
        if (pid.HasValue) d["pid"] = pid.Value; else d["pid"] = null;
        return d;
    }

    private void HandleBridge(long id, string method, JsonObject p)
    {
        switch (method)
        {
            case "getConfig":
            case "getStatus":
                Task.Run(() =>
                {
                    var cfg = _store.Read();
                    var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
                    var reachable = !string.IsNullOrEmpty(portal) && ServiceManager.HttpReachable(portal, 1000);
                    Reply(id, true, MakePayload(cfg, reachable));
                });
                break;

            case "saveConfig":
            {
                var cfg = _store.Read();
                var lu = new Dictionary<string, JsonNode>();
                var du = new Dictionary<string, JsonNode>();
                var mode = ParamString(p, "mode");
                if (mode != null) lu["mode"] = mode.Trim().ToLowerInvariant() == "client" ? "client" : "server";
                var serverUrl = ParamString(p, "serverUrl");
                if (serverUrl != null) lu["serverUrl"] = serverUrl.Trim();
                if (p.ContainsKey("portalPort"))
                {
                    var v = ParamInt(p, "portalPort", cfg.Launcher.PortalPort);
                    if (v <= 0 || v > 65535) { Reply(id, false, error: "门户端口无效"); return; }
                    lu["portalPort"] = v;
                }
                var cb = ParamString(p, "closeBehavior");
                if (cb != null) du["closeBehavior"] = cb.Trim().ToLowerInvariant() == "exit" ? "exit" : "tray";
                if (p.ContainsKey("startMinimized")) du["startMinimized"] = ParamBool(p, "startMinimized", cfg.Desktop.StartMinimized);
                if (p.ContainsKey("autoStartServer")) du["autoStartServer"] = ParamBool(p, "autoStartServer", cfg.Desktop.AutoStartServer);
                if (p.ContainsKey("stopServiceOnExit")) du["stopServiceOnExit"] = ParamBool(p, "stopServiceOnExit", cfg.Desktop.StopServiceOnExit);
                try
                {
                    _store.Save(lu, du);
                    var updated = _store.Read();
                    Task.Run(() =>
                    {
                        var portal = DesktopConfigStore.NormalizePortalUrl(updated);
                        var reachable = !string.IsNullOrEmpty(portal) && ServiceManager.HttpReachable(portal, 1000);
                        Reply(id, true, MakePayload(updated, reachable));
                    });
                }
                catch (Exception ex) { Reply(id, false, error: "保存配置失败：" + ex.Message); }
                break;
            }

            case "startService":
                Task.Run(() =>
                {
                    var cfg = _store.Read();
                    var localMode = cfg.Launcher.Mode == "client";
                    var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
                    var err = _service.Start();
                    if (err != null)
                    {
                        _lastServiceError = err;
                        Reply(id, true, MakePayload(cfg, false, err));
                        return;
                    }
                    bool ok;
                    if (localMode)
                    {
                        var local = _service.EnsureLocalService(TimeSpan.FromSeconds(30));
                        ok = local.Ok;
                        err = ok ? "" : (local.Error ?? "本机文件服务未就绪");
                    }
                    else
                    {
                        ok = ServiceManager.WaitForPortal(portal, TimeSpan.FromSeconds(60));
                        err = ok ? "" : $"等待门户 {portal} 就绪超时";
                    }
                    _lastServiceError = err;
                    var payload = MakePayload(_store.Read(), ok, err);
                    if (!localMode) Ui(LoadTargetUrl);
                    Reply(id, true, payload);
                });
                break;

            case "stopService":
                Task.Run(async () =>
                {
                    if (!_service.IsRunning)
                    {
                        var cfg = _store.Read();
                        Reply(id, true, MakePayload(cfg, false));
                        return;
                    }
                    await _service.StopAsync();
                    var cfg2 = _store.Read();
                    Reply(id, true, MakePayload(cfg2, false));
                });
                break;

            case "restartService":
                Task.Run(async () =>
                {
                    var cfg = _store.Read();
                    var localMode = cfg.Launcher.Mode == "client";
                    await _service.StopAsync();
                    var portal = DesktopConfigStore.NormalizePortalUrl(_store.Read());
                    var err = _service.Start();
                    if (err != null)
                    {
                        _lastServiceError = err;
                        Reply(id, true, MakePayload(_store.Read(), false, err));
                        return;
                    }
                    bool ok;
                    if (localMode)
                    {
                        var local = _service.EnsureLocalService(TimeSpan.FromSeconds(30));
                        ok = local.Ok;
                        err = ok ? "" : (local.Error ?? "本机文件服务未就绪");
                    }
                    else
                    {
                        ok = ServiceManager.WaitForPortal(portal, TimeSpan.FromSeconds(60));
                        err = ok ? "" : $"等待门户 {portal} 就绪超时";
                    }
                    _lastServiceError = err;
                    var payload = MakePayload(_store.Read(), ok, err);
                    if (!localMode) Ui(LoadTargetUrl);
                    Reply(id, true, payload);
                });
                break;

            case "reconnect":
                Task.Run(() =>
                {
                    var cfg = _store.Read();
                    var portal = DesktopConfigStore.NormalizePortalUrl(cfg);
                    var err = "";
                    if (cfg.Launcher.Mode == "client")
                    {
                        var rt = _service.ReadClientRuntime();
                        var localOk = rt != null && ServiceManager.LocalServiceHealth(rt.Value.Url, rt.Value.Token, 800);
                        if (cfg.Desktop.AutoStartServer && !localOk)
                        {
                            err = _service.Start() ?? "";
                            if (err.Length == 0)
                            {
                                var local = _service.EnsureLocalService(TimeSpan.FromSeconds(25));
                                if (!local.Ok) err = local.Error ?? "本机文件服务未就绪";
                            }
                        }
                        _lastServiceError = err;
                        var payloadLocal = MakePayload(_store.Read(), false, err);
                        Ui(LoadTargetUrl);
                        Reply(id, true, payloadLocal);
                        return;
                    }
                    if (cfg.Launcher.Mode == "server" && !string.IsNullOrEmpty(portal))
                    {
                        if (cfg.Desktop.AutoStartServer && !ServiceManager.HttpReachable(portal, 1200))
                        {
                            err = _service.Start() ?? "";
                        }
                        if (err.Length == 0 || _service.IsRunning)
                        {
                            if (!ServiceManager.WaitForPortal(portal, TimeSpan.FromSeconds(60)) && err.Length == 0)
                                err = $"等待门户 {portal} 就绪超时";
                        }
                    }
                    _lastServiceError = err;
                    var reachable = !string.IsNullOrEmpty(portal) && ServiceManager.HttpReachable(portal, 1500);
                    var payload = MakePayload(_store.Read(), reachable, err);
                    Ui(() =>
                    {
                        LoadTargetUrl();
                    });
                    Reply(id, true, payload);
                });
                break;

            case "getLocalService":
                Task.Run(() =>
                {
                    var cfg = _store.Read();
                    if (cfg.Launcher.Mode != "client")
                    {
                        Reply(id, true, new JsonObject { ["ok"] = false, ["mode"] = "server", ["error"] = "仅 client 模式启用本机文件服务" });
                        return;
                    }
                    var local = _service.EnsureLocalService(TimeSpan.FromSeconds(25));
                    if (local.Ok)
                    {
                        Reply(id, true, new JsonObject
                        {
                            ["ok"] = true,
                            ["mode"] = "client",
                            ["url"] = local.Url,
                            ["token"] = local.Token,
                            ["port"] = local.Port
                        });
                    }
                    else
                    {
                        Reply(id, true, new JsonObject { ["ok"] = false, ["mode"] = "client", ["error"] = local.Error ?? "本机文件服务未就绪" });
                    }
                });
                break;

            case "pickFolder":
            {
                var title = ParamString(p, "title") ?? "选择文件夹";
                var initial = ParamString(p, "initialPath") ?? "";
                Ui(() =>
                {
                    using var dlg = new FolderBrowserDialog
                    {
                        Description = string.IsNullOrWhiteSpace(title) ? "选择文件夹" : title,
                        UseDescriptionForTitle = true,
                        ShowNewFolderButton = false,
                        SelectedPath = !string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial) ? initial : "",
                    };
                    var ok = dlg.ShowDialog(this) == DialogResult.OK;
                    Reply(id, true, new JsonObject
                    {
                        ["ok"] = ok,
                        ["path"] = ok ? dlg.SelectedPath : "",
                        ["cancelled"] = !ok
                    });
                });
                break;
            }

            case "quit":
                Reply(id, true, JsonValue.Create(true));
                BeginInvoke(new Action(async () => await QuitAppAsync()));
                break;

            case "openExternal":
            {
                var url = ParamString(p, "url");
                if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    Reply(id, false, error: "仅支持 http/https 链接");
                    break;
                }
                OpenExternal(url);
                Reply(id, true, JsonValue.Create(true));
                break;
            }

            case "openLogs":
                OpenLogsFolder();
                Reply(id, true, JsonValue.Create(_store.LogsDir));
                break;

            case "reload":
                Ui(() => { try { _webView.Reload(); } catch { } });
                Reply(id, true, JsonValue.Create(true));
                break;

            case "showWindow":
                Ui(ShowMainWindow);
                Reply(id, true, JsonValue.Create(true));
                break;

            case "playLocalPath":
            {
                var localPath = ParamString(p, "path");
                if (string.IsNullOrEmpty(localPath))
                {
                    Reply(id, false, error: "path is required");
                    break;
                }
                var ok = PlayLocalPath(localPath);
                Reply(id, true, JsonValue.Create(ok));
                break;
            }

            case "playLocalPaths":
            {
                var paths = new List<string>();
                if (p.TryGetPropertyValue("paths", out var arrNode) && arrNode is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var sp = item?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(sp)) paths.Add(sp);
                    }
                }
                var playedAll = PlayLocalPaths(paths);
                Reply(id, true, JsonValue.Create(playedAll));
                break;
            }

            case "minimizeWindow":
                Ui(() =>
                {
                    try
                    {
                        var f = Form.ActiveForm ?? this;
                        f.WindowState = FormWindowState.Minimized;
                    }
                    catch { }
                });
                Reply(id, true, JsonValue.Create(true));
                break;

            case "hideSpotlight":
                Ui(HideSpotlightWindow);
                break;

            case "resizeSpotlight":
            {
                var spotlightHeight = ParamInt(p, "height", 68);
                Ui(() => ResizeSpotlightWindow(spotlightHeight));
                break;
            }

            case "prepareExtension":
                Task.Run(() => PrepareExtension(id));
                break;

            case "openChromeExtensions":
                Task.Run(() => OpenChromeExtensions(id));
                break;

            case "deleteFiles":
                Task.Run(() =>
                {
                    var paths = ParamStringArray(p, "paths");
                    if (paths.Count == 0) { Reply(id, false, error: "paths is required"); return; }
                    int deleted = 0;
                    var failed = new List<string>();
                    foreach (var path in paths)
                    {
                        try
                        {
                            if (!IsSafeLocalPath(path)) { failed.Add($"{path}: 不在本机固定盘内"); continue; }
                            if (File.Exists(path)) { File.Delete(path); deleted++; }
                        }
                        catch (Exception ex) { failed.Add($"{path}: {ex.Message}"); }
                    }
                    var failedNode = new JsonArray();
                    foreach (var f in failed) failedNode.Add(f);
                    Reply(id, true, new JsonObject { ["ok"] = true, ["deleted"] = deleted, ["failed"] = failedNode });
                });
                break;

            case "openLocalPlaylist":
                Task.Run(() =>
                {
                    var paths = ParamStringArray(p, "paths");
                    if (paths.Count == 0) { Reply(id, false, error: "paths is required"); return; }
                    try
                    {
                        var safe = paths.Where(IsSafeLocalPath).ToList();
                        if (safe.Count == 0) { Reply(id, false, error: "无有效本机路径（需在本机固定盘内）"); return; }
                        var m3u = "#EXTM3U UTF8\n" + string.Join("\n", safe) + "\n";
                        var file = Path.Combine(Path.GetTempPath(), $"homeav-playlist-{Guid.NewGuid():N}.m3u");
                        File.WriteAllText(file, m3u, new UTF8Encoding(false));
                        var ok = LaunchPotPlayer(file);
                        Reply(id, true, new JsonObject { ["ok"] = ok });
                    }
                    catch (Exception ex) { Reply(id, false, error: ex.Message); }
                });
                break;

            default:
                Reply(id, false, error: "未知的原生方法：" + method);
                break;
        }
    }

    private void PrepareExtension(long id)
    {
        try
        {
            var cfg = _store.Read();
            var origin = DesktopConfigStore.NormalizePortalUrl(cfg);
            if (string.IsNullOrWhiteSpace(origin))
            {
                Reply(id, false, error: "未配置服务器地址");
                return;
            }
            var zipUrl = origin.TrimEnd('/') + "/api/d115/extension/zip";
            var target = Path.Combine(_store.DataDir, "115-extension", "115-session-uploader");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(target);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            using var resp = http.GetAsync(zipUrl).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                Reply(id, false, error: $"下载扩展失败（HTTP {(int)resp.StatusCode}）");
                return;
            }
            using var ms = new MemoryStream();
            resp.Content.CopyToAsync(ms).GetAwaiter().GetResult();
            ms.Position = 0;
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var full = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                var rel = full;
                var sep = full.IndexOf(Path.DirectorySeparatorChar);
                if (sep >= 0 && sep + 1 < full.Length) rel = full.Substring(sep + 1);
                var dest = Path.Combine(target, rel);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(dest, true);
            }
            Reply(id, true, new JsonObject { ["ok"] = true, ["path"] = target });
        }
        catch (Exception ex)
        {
            Reply(id, false, error: "准备扩展失败：" + ex.Message);
        }
    }

    private void OpenChromeExtensions(long id)
    {
        try
        {
            var browser = ResolveChromiumBrowser();
            if (browser == null)
            {
                Reply(id, false, error: "未找到 Chrome / Edge / Chromium，请先安装浏览器");
                return;
            }
            var isEdge = Path.GetFileNameWithoutExtension(browser).Equals("msedge", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo { FileName = browser, UseShellExecute = false };
            psi.ArgumentList.Add(isEdge ? "edge://extensions/" : "chrome://extensions/");
            Process.Start(psi);
            Reply(id, true, new JsonObject { ["ok"] = true, ["browser"] = browser });
        }
        catch (Exception ex)
        {
            Reply(id, false, error: "打开扩展页失败：" + ex.Message);
        }
    }

    private static string ResolveChromiumBrowser()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pfx, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pfx, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Chromium", "Application", "chrome.exe"),
        };
        foreach (var p in candidates)
            if (File.Exists(p)) return p;
        return null;
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static List<string> ParamStringArray(JsonObject p, string key)
    {
        var result = new List<string>();
        if (p.TryGetPropertyValue(key, out var node) && node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    result.Add(s);
            }
        }
        return result;
    }

    /// <summary>本机文件操作白名单：只允许本机固定盘（G: 等）下的路径，且排除 Windows/ProgramFiles 系统目录。
    /// 桥注入到「远程 server 提供的页面」里，必须挡住被篡改的远端页面乱删本机文件。</summary>
    private static bool IsSafeLocalPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root)) return false;
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in DriveInfo.GetDrives())
                if (d.DriveType == DriveType.Fixed) allowed.Add(d.Name);
            if (!allowed.Contains(root)) return false;
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(win) && full.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return false;
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(pf) && full.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch { return false; }
    }

    private static string ResolvePotPlayer()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(pf, "Daum", "PotPlayer", "PotPlayerMini64.exe"),
            Path.Combine(pf, "DAUM", "PotPlayer", "PotPlayerMini64.exe"),
            Path.Combine(pfx, "Daum", "PotPlayer", "PotPlayerMini.exe"),
            Path.Combine(pfx, "DAUM", "PotPlayer", "PotPlayerMini.exe"),
            Path.Combine(local, "Daum", "PotPlayer", "PotPlayerMini64.exe"),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    private static bool LaunchPotPlayer(string m3uPath)
    {
        var exe = ResolvePotPlayer();
        if (exe != null)
        {
            try
            {
                var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
                psi.ArgumentList.Add(m3uPath);
                Process.Start(psi);
                return true;
            }
            catch { /* 落到兜底 */ }
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = m3uPath, UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }
}
