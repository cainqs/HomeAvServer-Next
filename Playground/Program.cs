using Managers;
using Managers.Models;
using Managers.Settings;
using Newtonsoft.Json;
using Playground;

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
    if (args.Length >= 2 && args[1] == "offline")
    {
        // 批量：offline url1|url2|...  单条：offline url
        var urls = args.Length > 2 ? args[2].Split('|').Where(x => x.Length > 0).ToArray()
            : new[] { "magnet:?xt=urn:btih:9999888877776666555544443333222211110000" };
        Console.WriteLine("RESULT: " + await svc.AddOfflineTasksAsync(urls));
        return;
    }
    Console.WriteLine("d115s list|search|offline");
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
