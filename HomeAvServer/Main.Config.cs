using Managers.Settings;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace HomeAvServer;

public partial class Main
{
    private TabPage ConfigTab;
    private int _cfgRow;
    private bool _configLoaded;

    private TextBox CfgDbHost, CfgDbPort, CfgDbUser, CfgDbPass, CfgDbName;
    private TextBox CfgRedisHost, CfgRedisPass;
    private TextBox CfgBarkUrl, CfgBarkKeyDevice1, CfgBarkKeyDevice2, CfgBarkTitle, CfgBarkBody;
    private ComboBox CfgBarkDefault;
    private CheckBox CfgBarkSendDevice1, CfgBarkSendDevice2;
    private Dictionary<string, string> _cfgBarkExtraKeys = new();
    private CheckBox CfgJfEnabled;
    private TextBox CfgJfHost, CfgJfPort, CfgJfUser, CfgJfPass, CfgJfLib, CfgJfDirs;
    private CheckBox CfgCrawlEnabled;
    private TextBox CfgCrawlHours;
    private Label CfgStatus;

    private TextBox CfgMagnetConcurrency, CfgMagnetDelay;
    private TextBox CfgBuiltinBrowserPath, CfgBuiltinBrowserTimeout, CfgBuiltinBrowserConcurrency, CfgBuiltinBrowserProfileDir;
    private CheckBox CfgBuiltinBrowserHeadless;
    private TextBox CfgEvBase, CfgEvDrives, CfgEvFolders;
    private TextBox CfgProxyUrl, CfgProxyToken, CfgProxyGroup;
    private TextBox CfgAuthToken;
    private Label CfgPorts;
    private TextBox CfgIgnore;
    // 远程电源（Windows 主机）：统一写入 runtime-config.json 的 Power 段（PowerControlService 消费）
    private CheckBox CfgPowerEnabled, CfgPowerAutoWakeOnSync;
    private TextBox CfgPowerName, CfgPowerMac, CfgPowerBroadcast, CfgPowerWolPort;
    private TextBox CfgPowerCheckHost, CfgPowerCheckPort, CfgPowerSshTarget, CfgPowerSshPort;
    private TextBox CfgPowerShutdownCmd, CfgPowerRebootCmd, CfgPowerSshKeyPath;
    // 旧 WOL 段仅兼容保留：加载后原样回写，不在界面编辑（由远程电源段取代）
    private RuntimeConfigSnapshot.WolSection _loadedLegacyWol;

    private static readonly JsonSerializerOptions CfgJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>配置接口基址：server(local) 模式打本机 3200；remote 模式打远端 Management。</summary>
    private static string ConfigBase
    {
        get
        {
            var url = ApiSetting.IsLocal
                ? $"http://localhost:{ManagementSetting.Port}"
                : ApiSetting.RemoteUrl;
            return (url ?? "").TrimEnd('/');
        }
    }

    private void InitializeConfigTab()
    {
        ConfigTab = new TabPage { Text = "配置", AutoScroll = true, Padding = new Padding(6) };

        var tlp = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Padding = new Padding(8),
        };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        _cfgRow = 0;

        AddHeader(tlp, "数据库（PostgreSQL）");
        CfgDbHost = AddRow(tlp, "Host", "");
        CfgDbPort = AddRow(tlp, "Port", "9097");
        CfgDbUser = AddRow(tlp, "用户名", "");
        CfgDbPass = AddRow(tlp, "密码", "");
        CfgDbName = AddRow(tlp, "数据库名", "javlibrary");

        AddHeader(tlp, "Redis");
        CfgRedisHost = AddRow(tlp, "Host（含端口）", "");
        CfgRedisPass = AddRow(tlp, "密码", "");

        AddHeader(tlp, "Bark 推送（多 key）");
        CfgBarkUrl = AddRow(tlp, "服务器地址", "");
        CfgBarkKeyDevice1 = AddRow(tlp, "device1（设备A的 Device Key）", "");
        CfgBarkKeyDevice2 = AddRow(tlp, "device2（设备B的 Device Key）", "");
        tlp.Controls.Add(new Label { Text = "默认发送目标", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) }, 0, _cfgRow);
        CfgBarkDefault = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        CfgBarkDefault.Items.AddRange(new object[] { "device1", "device2" });
        tlp.Controls.Add(CfgBarkDefault, 1, _cfgRow);
        _cfgRow++;

        AddHeader(tlp, "Jellyfin（3400）");
        CfgJfEnabled = AddCheck(tlp, "启用 Jellyfin", false);
        CfgJfHost = AddRow(tlp, "Host", "0.0.0.0");
        CfgJfPort = AddRow(tlp, "Port", "3400");
        CfgJfUser = AddRow(tlp, "用户名", "");
        CfgJfPass = AddRow(tlp, "密码", "");
        CfgJfLib = AddRow(tlp, "库名称", "AV");
        CfgJfDirs = AddRow(tlp, "对外目录白名单（每行一个，留空=keep/fin）", "");
        CfgJfDirs.Multiline = true;
        CfgJfDirs.Height = 64;
        CfgJfDirs.ScrollBars = ScrollBars.Vertical;

        AddHeader(tlp, "定时任务");
        CfgCrawlEnabled = AddCheck(tlp, "启用每日定时爬取", true);
        CfgCrawlHours = AddRow(tlp, "爬取小时点（北京时间，逗号分隔）", "6,18");
        // 本地 / 115 文件索引改为固定策略：启动时扫描一次 + 每 2 小时一次（见 AvFileSyncService）

        AddHeader(tlp, "抓取方式（内置自建抓取）");
        CfgBuiltinBrowserPath = AddRow(tlp, "内置浏览器路径（留空自动探测 Chrome/Edge）", "");
        CfgBuiltinBrowserHeadless = AddCheck(tlp, "内置浏览器无头模式", true);
        CfgBuiltinBrowserTimeout = AddRow(tlp, "内置浏览器超时（秒）", "90");
        CfgBuiltinBrowserConcurrency = AddRow(tlp, "内置浏览器并发", "2");
        CfgBuiltinBrowserProfileDir = AddRow(tlp, "内置浏览器 Profile 目录（留空默认）", "");
        CfgMagnetConcurrency = AddRow(tlp, "磁力并发", "2");
        CfgMagnetDelay = AddRow(tlp, "磁力间隔 ms", "2000");

        AddHeader(tlp, "Everything 本地搜索");
        CfgEvBase = AddRow(tlp, "Base URL", "");
        CfgEvDrives = AddRow(tlp, "目标盘符（逗号分隔）", "");
        CfgEvFolders = AddRow(tlp, "目标文件夹（逗号分隔）", "");

        AddHeader(tlp, "代理（OpenClash）");
        CfgProxyUrl = AddRow(tlp, "Base URL", "");
        CfgProxyToken = AddRow(tlp, "Token", "");
        CfgProxyGroup = AddRow(tlp, "分组名", "");

        AddHeader(tlp, "鉴权令牌");
        CfgAuthToken = AddRow(tlp, "X-Auth-Token（留空=无鉴权）", "");

        AddHeader(tlp, "端口（只读，改动需重启对应服务）");
        CfgPorts = new Label { Text = "", AutoSize = true };
        tlp.Controls.Add(CfgPorts, 0, _cfgRow);
        tlp.SetColumnSpan(CfgPorts, 2);
        _cfgRow++;

        AddHeader(tlp, "忽略文件名前缀（每行一个）");
        CfgIgnore = AddRow(tlp, "前缀", "");
        CfgIgnore.Multiline = true;
        CfgIgnore.Height = 60;
        CfgIgnore.ScrollBars = ScrollBars.Vertical;

        AddHeader(tlp, "远程电源（Windows 主机）");
        CfgPowerEnabled = AddCheck(tlp, "启用远程电源（在线检测/WOL/SSH）", false);
        CfgPowerName = AddRow(tlp, "显示名称", "Windows 主机");
        CfgPowerMac = AddRow(tlp, "MAC 地址", "");
        CfgPowerBroadcast = AddRow(tlp, "WOL 广播地址（留空沿用旧 WOL 配置）", "");
        CfgPowerWolPort = AddRow(tlp, "WOL 端口（0=沿用旧 WOL 端口）", "0");
        CfgPowerCheckHost = AddRow(tlp, "在线检测地址（TCP）", "");
        CfgPowerCheckPort = AddRow(tlp, "在线检测端口（默认 445）", "445");
        CfgPowerSshTarget = AddRow(tlp, "关机 SSH 目标（别名或 user@host）", "");
        CfgPowerSshPort = AddRow(tlp, "SSH 端口", "22");
        CfgPowerShutdownCmd = AddRow(tlp, "关机命令", "shutdown /s /f /t 5");
        CfgPowerRebootCmd = AddRow(tlp, "重启命令", "shutdown /r /t 5");
        CfgPowerSshKeyPath = AddRow(tlp, "SSH 私钥路径（留空=默认）", "");
        CfgPowerAutoWakeOnSync = AddCheck(tlp, "定时 AV 索引同步发现离线时自动 WOL（默认关闭）", false);

        // 按钮行
        var btnPanel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var reloadBtn = new Button { Text = "重新加载" };
        reloadBtn.Click += async (s, e) => { _configLoaded = false; await LoadConfigAsync(); };
        var saveBtn = new Button { Text = "保存并生效" };
        saveBtn.Click += async (s, e) => await SaveConfigAsync();
        var barkBtn = new Button { Text = "发送 Bark" };
        barkBtn.Click += async (s, e) => await SendBarkAsync();
        CfgStatus = new Label { Text = "未加载", AutoSize = true, Margin = new Padding(12, 8, 3, 3) };
        btnPanel.Controls.Add(reloadBtn);
        btnPanel.Controls.Add(saveBtn);
        btnPanel.Controls.Add(barkBtn);
        btnPanel.Controls.Add(CfgStatus);

        var wrapper = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var body = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
        body.Controls.Add(tlp, 0, 0);
        var barkTargetPanel = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(8, 8, 3, 3) };
        barkTargetPanel.Controls.Add(new Label { Text = "测试发送给：", AutoSize = true, Margin = new Padding(3, 5, 8, 3) });
        CfgBarkSendDevice1 = new CheckBox { Text = "device1（设备A）", Checked = true, AutoSize = true, Margin = new Padding(3, 3, 12, 3) };
        CfgBarkSendDevice2 = new CheckBox { Text = "device2（设备B）", Checked = false, AutoSize = true, Margin = new Padding(3, 3, 12, 3) };
        barkTargetPanel.Controls.Add(CfgBarkSendDevice1);
        barkTargetPanel.Controls.Add(CfgBarkSendDevice2);
        body.Controls.Add(barkTargetPanel, 0, 1);
        body.Controls.Add(new Label { Text = "Bark 发送标题", AutoSize = true, Margin = new Padding(8, 10, 3, 3) }, 0, 2);
        CfgBarkTitle = new TextBox { Width = 320, Margin = new Padding(8, 3, 3, 3) };
        body.Controls.Add(CfgBarkTitle, 0, 3);
        body.Controls.Add(new Label { Text = "Bark 发送内容", AutoSize = true, Margin = new Padding(8, 6, 3, 3) }, 0, 4);
        CfgBarkBody = new TextBox { Width = 560, Multiline = true, Height = 60, ScrollBars = ScrollBars.Vertical, Margin = new Padding(8, 3, 3, 3) };
        body.Controls.Add(CfgBarkBody, 0, 5);
        wrapper.Controls.Add(body);

        var host = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(wrapper);  // Fill
        host.Controls.Add(btnPanel); // Top
        ConfigTab.Controls.Add(host);

        TabControl.Controls.Add(ConfigTab);
        ConfigTab.Enter += async (s, e) =>
        {
            if (!_configLoaded) await LoadConfigAsync();
        };
    }

    private void AddHeader(TableLayoutPanel tlp, string text)
    {
        var l = new Label
        {
            Text = text,
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(3, 12, 3, 4),
        };
        tlp.Controls.Add(l, 0, _cfgRow);
        tlp.SetColumnSpan(l, 2);
        _cfgRow++;
    }

    private TextBox AddRow(TableLayoutPanel tlp, string label, string value)
    {
        tlp.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) }, 0, _cfgRow);
        var tb = new TextBox { Text = value ?? "", Width = 380, Margin = new Padding(3, 3, 3, 3) };
        tlp.Controls.Add(tb, 1, _cfgRow);
        _cfgRow++;
        return tb;
    }

    private CheckBox AddCheck(TableLayoutPanel tlp, string label, bool value)
    {
        tlp.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, _cfgRow);
        var cb = new CheckBox { Checked = value, AutoSize = true };
        tlp.Controls.Add(cb, 1, _cfgRow);
        _cfgRow++;
        return cb;
    }

    private async Task LoadConfigAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var snap = await http.GetFromJsonAsync<RuntimeConfigSnapshot>($"{ConfigBase}/api/config", CfgJson);
            if (snap == null) { CfgStatus.Text = "接口无返回"; return; }

            CfgDbHost.Text = snap.Database.Host;
            CfgDbPort.Text = snap.Database.Port.ToString();
            CfgDbUser.Text = snap.Database.Username;
            CfgDbPass.Text = snap.Database.Password;
            CfgDbName.Text = snap.Database.Database;

            CfgRedisHost.Text = snap.Redis.Host;
            CfgRedisPass.Text = snap.Redis.Password;

            CfgBarkUrl.Text = snap.Bark.Url;
            var barkKeys = snap.Bark.Keys ?? new Dictionary<string, string>();
            CfgBarkKeyDevice1.Text = barkKeys.TryGetValue("device1", out var kDevice1) ? kDevice1 : (snap.Bark.Key ?? "");
            CfgBarkKeyDevice2.Text = barkKeys.TryGetValue("device2", out var kDevice2) ? kDevice2 : "";
            _cfgBarkExtraKeys = new Dictionary<string, string>(barkKeys.Where(kv => kv.Key != "device1" && kv.Key != "device2"));
            CfgBarkDefault.SelectedItem = string.IsNullOrWhiteSpace(snap.Bark.DefaultKey) ? "device1" : snap.Bark.DefaultKey;
            if (CfgBarkDefault.SelectedIndex < 0) CfgBarkDefault.SelectedIndex = 0;
            CfgBarkSendDevice1.Checked = (CfgBarkDefault.SelectedItem as string ?? "device1") == "device1";
            CfgBarkSendDevice2.Checked = (CfgBarkDefault.SelectedItem as string) == "device2";
            if (string.IsNullOrEmpty(CfgBarkTitle.Text)) CfgBarkTitle.Text = "HomeAvServer";
            if (string.IsNullOrEmpty(CfgBarkBody.Text)) CfgBarkBody.Text = "测试消息";

            CfgJfEnabled.Checked = snap.Jellyfin.Enabled;
            CfgJfHost.Text = snap.Jellyfin.Host;
            CfgJfPort.Text = snap.Jellyfin.Port.ToString();
            CfgJfUser.Text = snap.Jellyfin.Username;
            CfgJfPass.Text = snap.Jellyfin.Password;
            CfgJfLib.Text = snap.Jellyfin.LibraryName;
            CfgJfDirs.Text = string.Join(Environment.NewLine, snap.Jellyfin.Directories ?? new List<string>());

            CfgCrawlEnabled.Checked = snap.Schedule.CrawlEnabled;
            CfgCrawlHours.Text = string.Join(",", snap.Schedule.CrawlHours ?? new List<int>());

            CfgBuiltinBrowserPath.Text = snap.Crawler?.BuiltinBrowserPath ?? "";
            CfgBuiltinBrowserHeadless.Checked = snap.Crawler?.BuiltinBrowserHeadless ?? true;
            CfgBuiltinBrowserTimeout.Text = (snap.Crawler?.BuiltinBrowserTimeoutSeconds ?? 90).ToString();
            CfgBuiltinBrowserConcurrency.Text = (snap.Crawler?.BuiltinBrowserConcurrency ?? 2).ToString();
            CfgBuiltinBrowserProfileDir.Text = snap.Crawler?.BuiltinBrowserProfileDir ?? "";
            CfgMagnetConcurrency.Text = (snap.Crawler != null ? snap.Crawler.MagnetSearchConcurrency : 2).ToString();
            CfgMagnetDelay.Text = (snap.Crawler != null ? snap.Crawler.MagnetSearchDelayMs : 2000).ToString();

            CfgEvBase.Text = snap.Everything != null ? snap.Everything.BaseUrl : "";
            CfgEvDrives.Text = string.Join(",", (snap.Everything != null ? snap.Everything.TargetDrives : null) ?? new List<string>());
            CfgEvFolders.Text = string.Join(",", (snap.Everything != null ? snap.Everything.TargetFolders : null) ?? new List<string>());

            CfgProxyUrl.Text = snap.Proxy != null ? snap.Proxy.Url : "";
            CfgProxyToken.Text = snap.Proxy != null ? snap.Proxy.Token : "";
            CfgProxyGroup.Text = snap.Proxy != null ? snap.Proxy.GroupName : "";

            CfgAuthToken.Text = snap.Auth != null ? snap.Auth.Token : "";

            var pt = snap.Ports;
            CfgPorts.Text = pt != null
                ? $"AvPlayer {pt.AvPlayer} / Management {pt.Management} / Portal {pt.Portal} / Jellyfin {pt.Jellyfin} / D115 {pt.D115}"
                : "-";

            CfgIgnore.Text = string.Join(Environment.NewLine, (snap.Ignore != null ? snap.Ignore.Prefixes : null) ?? new List<string>());
            _loadedLegacyWol = snap.Wol;
            var power = snap.Power ?? new RuntimeConfigSnapshot.PowerSection();
            CfgPowerEnabled.Checked = power.Enabled;
            CfgPowerName.Text = string.IsNullOrWhiteSpace(power.Name) ? "Windows 主机" : power.Name;
            CfgPowerMac.Text = power.MacAddress ?? "";
            CfgPowerBroadcast.Text = power.Broadcast ?? "";
            CfgPowerWolPort.Text = power.WolPort.ToString();
            CfgPowerCheckHost.Text = power.CheckHost ?? "";
            CfgPowerCheckPort.Text = power.CheckPort > 0 ? power.CheckPort.ToString() : "445";
            CfgPowerSshTarget.Text = power.ShutdownSshTarget ?? "";
            CfgPowerSshPort.Text = power.ShutdownSshPort > 0 ? power.ShutdownSshPort.ToString() : "22";
            CfgPowerShutdownCmd.Text = string.IsNullOrWhiteSpace(power.ShutdownCommand) ? "shutdown /s /f /t 5" : power.ShutdownCommand;
            CfgPowerRebootCmd.Text = string.IsNullOrWhiteSpace(power.RebootCommand) ? "shutdown /r /t 5" : power.RebootCommand;
            CfgPowerSshKeyPath.Text = power.SshKeyPath ?? "";
            CfgPowerAutoWakeOnSync.Checked = power.AutoWakeOnSync;

            _configLoaded = true;
            CfgStatus.Text = $"已加载（{ConfigBase}）";
        }
        catch (Exception ex)
        {
            CfgStatus.Text = "加载失败: " + ex.Message;
        }
    }

    private async Task SaveConfigAsync()
    {
        try
        {
            var snap = new RuntimeConfigSnapshot
            {
                Database = new RuntimeConfigSnapshot.DbSection
                {
                    Host = CfgDbHost.Text.Trim(),
                    Port = ParseInt(CfgDbPort.Text, 9097),
                    Username = CfgDbUser.Text.Trim(),
                    Password = CfgDbPass.Text,
                    Database = string.IsNullOrWhiteSpace(CfgDbName.Text) ? "javlibrary" : CfgDbName.Text.Trim(),
                },
                Redis = new RuntimeConfigSnapshot.RedisSection
                {
                    Host = CfgRedisHost.Text.Trim(),
                    Password = CfgRedisPass.Text,
                },
                Bark = BuildBarkSection(),
                Jellyfin = new RuntimeConfigSnapshot.JellyfinSection
                {
                    Enabled = CfgJfEnabled.Checked,
                    Host = CfgJfHost.Text.Trim(),
                    Port = ParseInt(CfgJfPort.Text, 3400),
                    Username = CfgJfUser.Text.Trim(),
                    Password = CfgJfPass.Text,
                    LibraryName = CfgJfLib.Text.Trim(),
                    Directories = CfgJfDirs.Lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList(),
                },
                Schedule = new RuntimeConfigSnapshot.ScheduleSection
                {
                    CrawlEnabled = CfgCrawlEnabled.Checked,
                    CrawlHours = ParseHours(CfgCrawlHours.Text),
                },
                Crawler = new RuntimeConfigSnapshot.CrawlerSection
                {
                    FetchMode = "Builtin",
                    MagnetSearchConcurrency = ParseInt(CfgMagnetConcurrency.Text, 2),
                    MagnetSearchDelayMs = ParseInt(CfgMagnetDelay.Text, 2000),
                    BuiltinBrowserPath = CfgBuiltinBrowserPath.Text.Trim(),
                    BuiltinBrowserHeadless = CfgBuiltinBrowserHeadless.Checked,
                    BuiltinBrowserTimeoutSeconds = ParseInt(CfgBuiltinBrowserTimeout.Text, 90),
                    BuiltinBrowserConcurrency = ParseInt(CfgBuiltinBrowserConcurrency.Text, 2),
                    BuiltinBrowserProfileDir = CfgBuiltinBrowserProfileDir.Text.Trim(),
                },
                Everything = new RuntimeConfigSnapshot.EverythingSection
                {
                    BaseUrl = CfgEvBase.Text.Trim(),
                    TargetDrives = ParseCsv(CfgEvDrives.Text),
                    TargetFolders = ParseCsv(CfgEvFolders.Text),
                },
                Proxy = new RuntimeConfigSnapshot.ProxySection
                {
                    Url = CfgProxyUrl.Text.Trim(),
                    Token = CfgProxyToken.Text.Trim(),
                    GroupName = CfgProxyGroup.Text.Trim(),
                },
                Auth = new RuntimeConfigSnapshot.AuthSection { Token = CfgAuthToken.Text },
                Ports = null, // 端口只读，不回写（服务端保留现值）
                Ignore = new RuntimeConfigSnapshot.IgnoreSection
                {
                    Prefixes = CfgIgnore.Lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList(),
                },
                // 旧 WOL 段原样回写（兼容保留）；新配置统一写入 Power 段
                Wol = _loadedLegacyWol,
                Power = new RuntimeConfigSnapshot.PowerSection
                {
                    Enabled = CfgPowerEnabled.Checked,
                    Name = string.IsNullOrWhiteSpace(CfgPowerName.Text) ? "Windows 主机" : CfgPowerName.Text.Trim(),
                    MacAddress = CfgPowerMac.Text.Trim(),
                    Broadcast = CfgPowerBroadcast.Text.Trim(),
                    WolPort = ParseInt(CfgPowerWolPort.Text, 0),
                    CheckHost = CfgPowerCheckHost.Text.Trim(),
                    CheckPort = ParseInt(CfgPowerCheckPort.Text, 445),
                    ShutdownSshTarget = CfgPowerSshTarget.Text.Trim(),
                    ShutdownSshPort = ParseInt(CfgPowerSshPort.Text, 22),
                    ShutdownCommand = CfgPowerShutdownCmd.Text.Trim(),
                    RebootCommand = CfgPowerRebootCmd.Text.Trim(),
                    SshKeyPath = CfgPowerSshKeyPath.Text.Trim(),
                    AutoWakeOnSync = CfgPowerAutoWakeOnSync.Checked,
                },
            };

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var resp = await http.PutAsJsonAsync($"{ConfigBase}/api/config", snap);
            CfgStatus.Text = resp.IsSuccessStatusCode
                ? "已保存并热生效"
                : $"保存失败 HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}";
        }
        catch (Exception ex)
        {
            CfgStatus.Text = "保存失败: " + ex.Message;
        }
    }

    private RuntimeConfigSnapshot.BarkSection BuildBarkSection()
    {
        var keys = new Dictionary<string, string>(_cfgBarkExtraKeys ?? new Dictionary<string, string>());
        var device1 = CfgBarkKeyDevice1.Text.Trim();
        var device2 = CfgBarkKeyDevice2.Text.Trim();
        if (device1.Length > 0) keys["device1"] = device1;
        if (device2.Length > 0) keys["device2"] = device2;
        var def = (CfgBarkDefault.SelectedItem as string) ?? "device1";
        if (keys.Count > 0 && !keys.ContainsKey(def)) def = keys.Keys.First();
        return new RuntimeConfigSnapshot.BarkSection
        {
            Url = CfgBarkUrl.Text.Trim(),
            DefaultKey = def,
            Keys = keys,
            Key = keys.TryGetValue(def, out var kv) ? kv : device1,
        };
    }

    private async Task SendBarkAsync()
    {
        try
        {
            var targets = new List<string>();
            if (CfgBarkSendDevice1.Checked) targets.Add("device1");
            if (CfgBarkSendDevice2.Checked) targets.Add("device2");
            if (targets.Count == 0) targets.Add((CfgBarkDefault.SelectedItem as string) ?? "device1");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var resp = await http.PostAsJsonAsync($"{ConfigBase}/api/bark/send",
                new { title = CfgBarkTitle.Text, body = CfgBarkBody.Text, targets });
            if (resp.IsSuccessStatusCode)
            {
                CfgStatus.Text = $"Bark 已发送（{string.Join(", ", targets)}）";
            }
            else
            {
                CfgStatus.Text = $"发送失败 HTTP {(int)resp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            CfgStatus.Text = "发送失败: " + ex.Message;
        }
    }

    private static int ParseInt(string text, int fallback)
        => int.TryParse((text ?? "").Trim(), out var v) ? v : fallback;

    private static List<int> ParseHours(string text)
    {
        var list = (text ?? "")
            .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), out var v) ? v : -1)
            .Where(v => v >= 0 && v < 24)
            .Distinct().OrderBy(v => v).ToList();
        return list.Count > 0 ? list : new List<int> { 0, 7, 19 };
    }

    private static List<string> ParseCsv(string text)
        => (text ?? "")
            .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
}
