using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using Newtonsoft.Json;
using Playground;

// 手动验证：统一远程电源/在线状态中心（dotnet run --project Playground -- power）
// 不需要真实 Windows 主机/网络：只验证配置回退、离线状态缓存与并发去重、等待上线辅助、参数校验。
if (args.Length >= 1 && args[0] == "power")
{
    int fails = 0;
    void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? $" — {detail}" : "")}");
        if (!ok) fails++;
    }

    // 1) 旧 WOL 配置回退（Power 段留空/0 时回退到旧配置）
    PowerSetting.MacAddress = "";
    PowerSetting.Broadcast = "";
    PowerSetting.WolPort = 0;
    JavLibraryCrawler.CrawlerSetting.WolBroadcast = "192.168.50.255";
    ManagementSetting.WakeOnLanPort = 30000;
    var resolved = PowerControlService.ResolveWolConfig();
    Check("ResolveWolConfig 回退旧广播地址/端口",
        resolved.Broadcast == "192.168.50.255" && resolved.Port == 30000,
        $"broadcast={resolved.Broadcast}, port={resolved.Port}");

    PowerSetting.Broadcast = "192.168.88.255";
    PowerSetting.WolPort = 9123;
    var resolved2 = PowerControlService.ResolveWolConfig();
    Check("ResolveWolConfig 优先 Power 段",
        resolved2.Broadcast == "192.168.88.255" && resolved2.Port == 9123,
        $"broadcast={resolved2.Broadcast}, port={resolved2.Port}");

    // 2) 参数校验（不实际发 UDP 包）
    bool invalidMacThrown = false;
    try { await PowerControlService.SendMagicPacketAsync("not-a-mac", "192.168.88.255", 9); }
    catch (ArgumentException) { invalidMacThrown = true; }
    Check("SendMagicPacketAsync 拒绝无效 MAC", invalidMacThrown);

    bool invalidBroadcastThrown = false;
    try { await PowerControlService.SendMagicPacketAsync("00:11:22:33:44:55", "not-an-ip", 9); }
    catch (ArgumentException) { invalidBroadcastThrown = true; }
    Check("SendMagicPacketAsync 拒绝无效广播地址", invalidBroadcastThrown);

    // 3) 未启用在线检测时不拦截（GetOfflineHostStatusAsync 返回 null）
    PowerSetting.Enabled = false;
    PowerSetting.CheckHost = "127.0.0.1";
    PowerSetting.CheckPort = 1;
    PowerControlService.InvalidateStatusCache();
    var noGate = await PowerControlService.GetOfflineHostStatusAsync();
    Check("未启用远程电源时不拦截依赖功能", noGate == null && !PowerControlService.IsMonitoringEnabled);

    // 4) 启用后离线判定 + 结构化状态 + 短 TTL 缓存
    PowerSetting.Enabled = true;
    PowerSetting.Name = "Windows 主机";
    PowerSetting.MacAddress = "00:11:22:33:44:55";
    PowerSetting.CheckHost = "127.0.0.1";
    PowerSetting.CheckPort = 1;
    PowerControlService.InvalidateStatusCache();

    var offline = await PowerControlService.GetOfflineHostStatusAsync();
    Check("启用且端口不可达时判定离线",
        offline != null && !offline.Online && offline.State == "offline" && offline.Monitoring,
        offline == null ? "null" : PowerControlService.DescribeOffline(offline));
    Check("离线原因包含检测地址:端口",
        offline != null && PowerControlService.DescribeOffline(offline).Contains("127.0.0.1:1"),
        offline == null ? "" : PowerControlService.DescribeOffline(offline));

    PowerControlService.InvalidateStatusCache();
    var first = await PowerControlService.GetStatusAsync();
    var second = await PowerControlService.GetStatusAsync();
    Check("状态包含结构化字段",
        first.Enabled && first.CheckHost == "127.0.0.1" && first.CheckPort == 1 && first.LastChecked > 0
        && first.WakeConfigured && first.State == "offline",
        $"state={first.State}, lastChecked={first.LastChecked}, wakeConfigured={first.WakeConfigured}");
    Check("短 TTL 缓存命中（第二次不再探测）",
        first.Cached == false && second.Cached == true && second.LastChecked == first.LastChecked,
        $"first.Cached={first.Cached}, second.Cached={second.Cached}");

    // 5) 并发去重：强制刷新后并发请求共享同一次探测
    PowerControlService.InvalidateStatusCache();
    var batch = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PowerControlService.GetStatusAsync(force: true)));
    var allSame = batch.All(s => s.LastChecked == batch[0].LastChecked && s.Online == batch[0].Online);
    Check("并发请求去重（同一 lastChecked）", allSame,
        $"lastChecked={string.Join(",", batch.Select(s => s.LastChecked).Distinct())}");

    // 6) 「开机后等待上线」辅助（离线时超时返回 false）
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var waited = await PowerControlService.WaitUntilOnlineAsync(TimeSpan.FromMilliseconds(350), TimeSpan.FromMilliseconds(80));
    sw.Stop();
    Check("WaitUntilOnlineAsync 离线时按超时返回 false", !waited && sw.ElapsedMilliseconds >= 300, $"{sw.ElapsedMilliseconds}ms");

    // 7) 配置应用后缓存失效（RuntimeConfigStore.Apply → PowerSetting）
    var snap = new RuntimeConfigSnapshot
    {
        Power = new RuntimeConfigSnapshot.PowerSection
        {
            Enabled = true,
            Name = "测试主机",
            CheckHost = "127.0.0.1",
            CheckPort = 1,
            AutoWakeOnSync = true
        }
    };
    RuntimeConfigStore.Apply(snap);
    var afterApply = await PowerControlService.GetStatusAsync();
    Check("RuntimeConfigStore.Apply 应用 Power 段并清缓存",
        afterApply.Name == "测试主机" && afterApply.AutoWakeOnSync && afterApply.Cached == false,
        $"name={afterApply.Name}, autoWake={afterApply.AutoWakeOnSync}, cached={afterApply.Cached}");

    Console.WriteLine(fails == 0 ? "POWER CHECK: ALL PASS" : $"POWER CHECK: {fails} FAILED");
    Environment.ExitCode = fails == 0 ? 0 : 1;
    return;
}

// 一次性工具：取 115Chrome 登录 Cookie（dotnet run --project Playground -- d115）
if (args.Length >= 1 && args[0] == "d115")
{
    await D115Extract.RunAsync(args);
    return;
}
if (args.Length >= 1 && args[0] == "d115cap")
{
    await D115Capture.RunAsync(args);
    return;
}
if (args.Length >= 1 && args[0] == "d115drive")
{
    await D115Drive.RunAsync(args);
    return;
}
if (args.Length >= 1 && args[0] == "d115s")
{
    var svc = new HomeAvServer.AvPlayer.D115Service(9300);
    if (args.Length >= 2 && args[1] == "list")
    {
        var cid = args.Length > 2 ? args[2] : "0";
        Console.WriteLine(await svc.ListFilesAsync(cid, 10));
        return;
    }
    if (args.Length >= 2 && args[1] == "search")
    {
        var kw = args.Length > 2 ? args[2] : "test";
        Console.WriteLine(await svc.SearchFilesAsync(kw));
        return;
    }
    // 「添加离线任务」已从 115 只读功能中移除（D115Service.AddOfflineTasksAsync 不再存在）
    Console.WriteLine("d115s list|search");
    return;
}

// 一次性工具：验证清理文件夹语义（dotnet run --project Playground -- testremove <folder>）
if (args.Length >= 1 && args[0] == "testremove")
{
    var folder = args.Length > 1 ? args[1] : "";
    if (string.IsNullOrEmpty(folder)) { Console.WriteLine("usage: testremove <folder>"); return; }

    var progress = new Progress<(int total, int current, string info)>();
    progress.ProgressChanged += (_, e) => Console.WriteLine($"[{e.current}/{e.total}] {e.info}");
    var ok = await Managers.FileManager.RemoveFolders(folder, 0.5m, progress);
    Console.WriteLine("RESULT OK=" + ok);
    return;
}

Console.WriteLine("=== 从API获取所有视频数据 ===");
var allVideos = await FileManager.GetAllDatabaseVideosAsync();
Console.WriteLine($"API中共 {allVideos.Count} 个视频\n");

var juliaVideos = allVideos
    .Where(v => v.Actors?.Any(a => a.Contains("Julia", StringComparison.OrdinalIgnoreCase)) == true)
    .OrderBy(v => v.Code)
    .ToList();

var localCodes = new HashSet<string>(); // 不比对本地，只列API数据

Console.WriteLine($"API中演员包含Julia的视频: {juliaVideos.Count} 部\n");
foreach (var v in juliaVideos)
{
    Console.WriteLine($"{v.Code}\t{v.Title}");
}
