using HomeAvServer.AvPlayer;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace HomeAvServerHeadless.ClientFiles;

/// <summary>
/// 客户端本机文件服务 API：所有文件读写/扫描/删除/重命名/播放清单都在客户端本机执行。
/// 与服务器 ManagementApi 的文件端点保持同一请求/响应契约，前端在桌面客户端 client 模式下
/// 将这些 /api/* 请求路由到本服务；非文件信息（DB 元数据、播放次数等）通过 <see cref="ClientServerClient"/>
/// 从服务器获取；本机文件变更后异步通知服务器刷新其自身索引。
/// </summary>
public static class ClientFileApi
{
    private static ClientFilesRuntimeOptions _opts = new();
    private static ClientServerClient _server = new("");
    private static LocalIndexService _index = new();

    private static readonly ConcurrentDictionary<string, OperationStatus> _operations = new();
    private static readonly ConcurrentDictionary<string, PlaylistEntry> _playlists = new();
    private static readonly FileExtensionContentTypeProvider _contentTypeProvider = new();

    private static int _coverSyncRunning;
    private static CancellationTokenSource? _coverSyncCts;
    private static int _subtitleRunning;
    private static CancellationTokenSource? _subtitleCts;

    private static readonly object _playTabCacheLock = new();
    private static List<PlayTabFileItem>? _playTabItems;
    private static List<string> _playTabActors = new();
    private static List<string> _playTabDirectors = new();
    private static List<string> _playTabPublishers = new();

    private static readonly object _settingsLock = new();
    private static DateTime _settingsAt = DateTime.MinValue;
    private static decimal _removeFolderSizeGB = 0.5m;
    private static decimal _playRecentSizeGB = 0.5m;
    private static bool _serverFileControlEnabled;
    private static bool _serverFileControlKnown;

    private static int _rescanNotifyRunning;

    private sealed class PlaylistEntry
    {
        public string Content { get; init; } = "";
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    }

    public static void MapEndpoints(WebApplication app, ClientFilesRuntimeOptions opts, ClientServerClient server, LocalIndexService index)
    {
        _opts = opts;
        _server = server;
        _index = index;

        // ── 健康检查（桌面壳 / 启动器用；仍需本机 token）──
        app.MapGet("/api/local/health", (HttpContext ctx) => Results.Json(new
        {
            ok = true,
            mode = "client-files",
            serverUrl = _server.BaseUrl,
            dataDir = _opts.DataDir,
            configDir = _opts.ConfigDir,
            configFile = ClientFilesConfigStore.ConfigFile,
            indexMode = ClientFilesConfigStore.Current.IndexMode
        }));

        // ── 客户端本机索引配置 ──
        app.MapGet("/api/client-files/config", (HttpContext ctx) =>
        {
            var c = ClientFilesConfigStore.Current;
            return Results.Json(new
            {
                indexMode = c.IndexMode,
                everythingBaseUrl = c.EverythingBaseUrl,
                fileControlEnabled = c.FileControlEnabled,
                configFile = ClientFilesConfigStore.ConfigFile,
                configDir = _opts.ConfigDir,
                dataDir = _opts.DataDir,
                serverUrl = _server.BaseUrl,
                scanFolders = DriveConfigStore.GetScanFolders()
            });
        });

        app.MapPut("/api/client-files/config", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ClientFilesConfigUpdate>();
            if (body == null) return ErrorResults.BadRequest("body is required");
            var saved = ClientFilesConfigStore.Save(new ClientFilesConfig
            {
                IndexMode = body.IndexMode ?? ClientFilesConfigStore.Current.IndexMode,
                EverythingBaseUrl = body.EverythingBaseUrl ?? ClientFilesConfigStore.Current.EverythingBaseUrl,
                FileControlEnabled = body.FileControlEnabled ?? ClientFilesConfigStore.Current.FileControlEnabled
            });
            InvalidateLocalCaches();
            return Results.Json(new
            {
                ok = true,
                indexMode = saved.IndexMode,
                everythingBaseUrl = saved.EverythingBaseUrl,
                fileControlEnabled = saved.FileControlEnabled,
                configFile = ClientFilesConfigStore.ConfigFile,
                message = "本机文件设置已保存"
            });
        });

        // ── 本机驱动器/文件夹配置（独立于服务器，不共享、不向服务器同步）──
        app.MapGet("/api/drives-config", () => Results.Json(new
        {
            drives = DriveConfigStore.Drives.Select(d => new
            {
                letter = d.Letter,
                mountPath = d.MountPath,
                folders = d.Folders,
                mountPathExists = Directory.Exists(d.MountPath)
            }).ToList(),
            conventionalFolders = DriveConfigStore.ConventionalFolders(),
            configFile = DriveConfigStore.ConfigFilePath,
            mountRoot = (string?)null,
            local = true
        }));

        app.MapPut("/api/drives-config", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<LocalDriveConfigUpdate>();
            if (body?.Drives == null) return ErrorResults.BadRequest("drives is required");
            var invalid = new List<string>();
            foreach (var d in body.Drives)
            {
                if (d == null || string.IsNullOrWhiteSpace(d.MountPath)) invalid.Add("挂载路径为空");
            }
            if (invalid.Count > 0)
                return Results.Json(new { error = $"校验未通过：{string.Join("；", invalid.Distinct().Take(10))}" }, statusCode: 400);

            var drives = body.Drives
                .Where(d => d != null && !string.IsNullOrWhiteSpace(d.MountPath))
                .Select(d => new ManagedDrive
                {
                    Letter = (d!.Letter ?? "").Trim(),
                    MountPath = d.MountPath!.Trim(),
                    Folders = new List<string>()
                })
                .ToList();

            DriveConfigStore.Save(drives);
            InvalidateLocalCaches();
            return Results.Json(new { message = "已保存到本机驱动器配置（仅客户端生效，不同步服务器）", count = drives.Count, local = true });
        });

        app.MapPut("/api/drives-config/folders", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<LocalFoldersConfigUpdate>();
            if (body?.Folders == null) return ErrorResults.BadRequest("folders is required");
            var bad = body.Folders.Where(f => !string.IsNullOrWhiteSpace(f) && (f.Contains('/') || f.Contains('\\'))).ToList();
            if (bad.Count > 0) return ErrorResults.BadRequest($"文件夹名不能包含路径分隔符：{string.Join("、", bad)}");
            var saved = DriveConfigStore.SaveConventionalFolders(body.Folders);
            InvalidateLocalCaches();
            return Results.Json(new { ok = true, conventionalFolders = saved, message = "已保存到本机配置", local = true });
        });

        app.MapGet("/api/drives", () =>
        {
            var drives = new List<object>();
            foreach (var drive in ManagementSetting.ManagedDrives)
            {
                var removeFolder = Path.Combine(drive, FolderSetting.RemoveFolder);
                drives.Add(new { path = drive, removeFolder, removeFolderExists = Directory.Exists(removeFolder) });
            }
            return Results.Json(drives);
        });

        // ── 本机目录浏览 ──
        app.MapGet("/api/browse", HandleBrowse);

        // ── 本地同名封面（视频同目录同名 .jpg/.jpeg/.png）──
        app.MapGet("/api/local-cover", (string? file) =>
        {
            var coverPath = Utility.ResolveLocalCoverPath(file ?? "");
            if (coverPath == null) return Results.NotFound();
            var contentType = coverPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            return Results.File(coverPath, contentType);
        });

        // ── 设置（阈值来自服务器配置；服务器不可达时回退默认 0.5GB）──
        app.MapGet("/api/settings", async (HttpContext ctx) =>
        {
            var token = TokenOf(ctx);
            await RefreshSettingsAsync(token, force: true);
            decimal remove, recent;
            lock (_settingsLock)
            {
                remove = _removeFolderSizeGB;
                recent = _playRecentSizeGB;
            }
            var clientEnabled = ClientFilesConfigStore.Current.FileControlEnabled;
            var serverEnabled = EffectiveServerFileControlEnabled();
            return Results.Json(new
            {
                removeFolderSizeGB = remove,
                playRecentSizeGB = recent,
                port = _opts.Port,
                managedDrives = ManagementSetting.ManagedDrives,
                local = true,
                // 客户端文件控制只由本机客户端开关决定；服务器开关只影响服务器 Web 端。
                fileControlEnabled = clientEnabled,
                clientFileControlEnabled = clientEnabled,
                serverFileControlEnabled = serverEnabled
            });
        });

        // ── Logitech HID++ 鼠标/键盘切换（客户端本机执行；设备连接在客户端时使用）──
        app.MapGet("/api/hidpp/status", () =>
        {
            var mouse = LogitechHidSwitcher.Query(LogitechHidSwitcher.ModelMxMaster3);
            var keyboard = LogitechHidSwitcher.Query(LogitechHidSwitcher.ModelMxKeys);
            return Results.Json(new { mouse, keyboard });
        });

        app.MapPost("/api/hidpp/switch", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<HidppSwitchBody>();
            if (body == null) return ErrorResults.BadRequest("body is required");
            object mouse = null, keyboard = null;
            bool? mouseOk = null, keyboardOk = null;
            if (body.MouseChannel > 0)
            {
                var m = LogitechHidSwitcher.SwitchTo(string.IsNullOrWhiteSpace(body.MouseModel) ? LogitechHidSwitcher.ModelMxMaster3 : body.MouseModel, body.MouseChannel);
                mouseOk = m.Ok;
                mouse = new { ok = m.Ok, model = string.IsNullOrWhiteSpace(body.MouseModel) ? LogitechHidSwitcher.ModelMxMaster3 : body.MouseModel, channel = body.MouseChannel, error = m.Error ?? "", currentHost = m.CurrentHost };
            }
            if (body.KeyboardChannel > 0)
            {
                var k = LogitechHidSwitcher.SwitchTo(string.IsNullOrWhiteSpace(body.KeyboardModel) ? LogitechHidSwitcher.ModelMxKeys : body.KeyboardModel, body.KeyboardChannel);
                keyboardOk = k.Ok;
                keyboard = new { ok = k.Ok, model = string.IsNullOrWhiteSpace(body.KeyboardModel) ? LogitechHidSwitcher.ModelMxKeys : body.KeyboardModel, channel = body.KeyboardChannel, error = k.Error ?? "", currentHost = k.CurrentHost };
            }
            var okAll = (mouseOk ?? true) && (keyboardOk ?? true);
            return Results.Json(new { ok = okAll, enabled = true, mouse, keyboard });
        });

        // ── PlayTab 卡片库 ──
        app.MapPost("/api/playtab/load", (Delegate)HandlePlayTabLoad);

        app.MapPost("/api/playtab/delete", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<FileBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.File))
                return ErrorResults.BadRequest("file is required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            try
            {
                if (File.Exists(body.File))
                {
                    File.Delete(body.File);
                    RemoveLocalCacheItems(new[] { body.File });
                    NotifyServerRescan(TokenOf(ctx));
                    return Results.Json(new { success = true });
                }
                return Results.Json(new { success = false, error = "文件不存在" });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        // ── 播放列表（本机生成 .m3u；Windows 条目走本机 HTTP 流）──
        app.MapPost("/api/playtab/playlist", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PlaylistBody>();
            var files = (body?.Files ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct()
                .ToList();
            if (files.Count == 0) return ErrorResults.BadRequest("files are required");
            try
            {
                var forWindows = string.Equals(body?.Os, "win", StringComparison.OrdinalIgnoreCase);
                // 本机文件服务：客户端与文件在同一台 Windows 机器上，直接生成本地 .m3u（本地路径），
                // PotPlayer 打开本地文件并直接播放本地路径，不再经过本机 HTTP 流中继。
                var sb = new System.Text.StringBuilder();
                sb.Append("#EXTM3U\r\n");
                foreach (var f in files)
                {
                    var idx = Math.Max(f.LastIndexOf('/'), f.LastIndexOf('\\'));
                    var title = idx < 0 ? f : f.Substring(idx + 1);
                    sb.Append("#EXTINF:-1,").Append(title).Append("\r\n");
                    sb.Append(f).Append("\r\n");
                }
                var filePath = Path.Combine(Path.GetTempPath(), $"homeav-playlist-{Guid.NewGuid():N}.m3u");
                // Windows 下带中文路径的 m3u 需要 UTF-8 BOM，PotPlayer 才能正确识别路径编码
                await File.WriteAllTextAsync(filePath, sb.ToString(), new System.Text.UTF8Encoding(true));
                return Results.Json(new { playlistPath = filePath, mountRoot = (string?)null });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapGet("/api/playtab/playlist/{id}.m3u", (string id) =>
        {
            if (_playlists.TryGetValue(id, out var entry))
                return Results.Text(entry.Content, "audio/x-mpegurl; charset=utf-8");
            return Results.NotFound();
        });

        app.MapGet("/api/playtab/stream", (HttpContext ctx, string? file) =>
        {
            if (string.IsNullOrWhiteSpace(file)) return ErrorResults.BadRequest("file is required");
            string path;
            try { path = Path.GetFullPath(file); }
            catch { return ErrorResults.BadRequest("invalid path"); }
            if (!File.Exists(path)) return Results.NotFound();
            var contentType = _contentTypeProvider.TryGetContentType(path, out var ct) ? ct : "application/octet-stream";
            return Results.File(path, contentType, enableRangeProcessing: true);
        });
        // ── PlayRecent 最近播放 ──
        app.MapPost("/api/playrecent/list", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            try
            {
                var token = TokenOf(ctx);
                var (_, recentSize) = await GetThresholdsAsync(token);
                var files = await Utility.GetFiles(folder: body.Path, sizeLimitGB: recentSize, allDirectory: true, onlyVideo: true);
                var ordered = files.OrderByDescending(x => x.LastWriteTime).ToList();
                var names = ordered.Select(f => Path.GetFileName(f.FullName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var counts = await _server.GetPlayHistoryCountsAsync(names, token);
                var list = ordered.Select(f =>
                {
                    var name = Path.GetFileName(f.FullName);
                    counts.TryGetValue(name, out var pc);
                    return (object)new
                    {
                        fullName = f.FullName,
                        name = f.Name,
                        folder = f.Directory?.Name ?? "",
                        size = f.Length,
                        sizeFormatted = Utility.GetAutoSizeString(f.Length, 1),
                        lastWrite = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        playCount = pc
                    };
                }).ToList();
                return Results.Json(new { path = body.Path, total = list.Count, files = list, mountRoot = (string?)null });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/playrecent/move", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PlayRecentMoveBody>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0 || string.IsNullOrWhiteSpace(body?.Dest))
                return ErrorResults.BadRequest("files and dest are required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            int moved = 0;
            var failed = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var result = Utility.MoveFileIfExistsAddNumber(f, body.Dest);
                    if (result.Contains("Exception", StringComparison.OrdinalIgnoreCase) || result.Contains("System.", StringComparison.OrdinalIgnoreCase))
                        failed.Add($"{f}: {result}");
                    else moved++;
                }
                catch (Exception ex) { failed.Add($"{f}: {ex.Message}"); }
            }
            if (moved > 0)
            {
                InvalidateLocalCaches();
                NotifyServerRescan(TokenOf(ctx));
            }
            return Results.Json(new { moved, failed });
        });

        app.MapPost("/api/playrecent/delete", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PlayRecentDeleteBody>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0) return ErrorResults.BadRequest("No files");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            int deleted = 0;
            var deletedPaths = new List<string>();
            var failed = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Exists) { fi.Delete(); deleted++; deletedPaths.Add(f); }
                }
                catch (Exception ex) { failed.Add($"{f}: {ex.Message}"); }
            }
            if (deleted > 0)
            {
                RemoveLocalCacheItems(deletedPaths);
                NotifyServerRescan(TokenOf(ctx));
            }
            return Results.Json(new { deleted, failed });
        });

        // ── 番号播放：客户端本机索引 / Everything ──
        app.MapPost("/api/codeplay/find", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<CodesBody>();
            var codes = (body?.Codes ?? new List<string>())
                .Select(c => (c ?? "").Trim().ToUpperInvariant())
                .Where(c => c.Length > 0)
                .Distinct()
                .ToList();
            if (codes.Count == 0) return ErrorResults.BadRequest("codes are required");
            try
            {
                var (matches, notFound) = await _index.FindAsync(codes);
                var projected = matches.Select(m => (object)new { code = m.Code, file = m.File }).ToList();
                return Results.Json(new { matches = projected, notFound, mountPrefix = (string?)null });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        // ── 桌面壳 Spotlight 模糊搜索：只查客户端本机索引，最多 8 条 ──
        app.MapPost("/api/spotlight/search", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<SpotlightSearchBody>();
            var query = (body?.Query ?? "").Trim();
            if (query.Length == 0) return Results.Json(new { query, matches = Array.Empty<object>() });
            try
            {
                var ranked = await _index.SearchFuzzyAsync(query, body?.Limit ?? 8);
                return Results.Json(new
                {
                    query,
                    matches = ranked.Select(m => new
                    {
                        code = m.Code,
                        fileName = m.FileName,
                        file = m.File,
                        fileSize = m.FileSize,
                        score = m.Score,
                        cover = ""
                    }).ToList()
                });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        // ── 清理文件夹 ──
        app.MapPost("/api/remove-folder/scan", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            var opId = NewOpId();
            _operations[opId] = new OperationStatus { Type = "scan", Status = "running" };
            try
            {
                var (removeSize, _) = await GetThresholdsAsync(TokenOf(ctx));
                var files = await Utility.GetFiles(folder: body.Path, sizeLimitGB: removeSize, allDirectory: true, onlyVideo: true);
                var filesProjected = files.Select(f => (object)new
                {
                    name = f.Name,
                    path = f.FullName,
                    size = f.Length,
                    sizeFormatted = Utility.GetAutoSizeString(f.Length, 1),
                    dir = f.DirectoryName
                }).ToList();
                _operations[opId] = new OperationStatus { Type = "scan", Status = "done", Total = files.Count, Files = filesProjected };
                return Results.Json(new { opId, total = files.Count, files = filesProjected, sizeGB = removeSize });
            }
            catch (Exception ex)
            {
                _operations[opId] = new OperationStatus { Type = "scan", Status = "error", Error = ex.Message };
                return ErrorResults.Internal(ex);
            }
        });

        app.MapPost("/api/remove-folder/execute", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            var token = TokenOf(ctx);
            var (removeSize, _) = await GetThresholdsAsync(token);
            var (_, response) = StartBackground("move", "", async op =>
            {
                var progress = new Progress<(int total, int current, string info)>(report =>
                {
                    op.Total = report.total;
                    op.Current = report.current;
                    op.CurrentInfo = report.info;
                    op.Logs.Add(report.info);
                });
                await FileManager.RemoveFolders(body.Path, removeSize, progress);
                op.Logs.Add("✅ 清理完成");
                InvalidateLocalCaches();
                NotifyServerRescan(token);
            });
            return response;
        });

        // ── 批量重命名（本机扫描/移动；逐文件解析目标名由服务器 DB/搜索提供）──
        app.MapPost("/api/rename/execute", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            var token = TokenOf(ctx);
            var (_, response) = StartBackground("rename", "", async op =>
            {
                if (!Directory.Exists(body.Path))
                    throw new DirectoryNotFoundException($"客户端找不到该路径: {body.Path}");
                var progress = new Progress<(int total, int current, string info)>(report =>
                {
                    op.Total = report.total;
                    op.Current = report.current;
                    op.CurrentInfo = report.info;
                    op.Logs.Add(report.info);
                });
                await FileManager.BatchRenameCoreAsync(
                    body.Path,
                    async file => await _server.ResolveRenameTargetAsync(file, token),
                    progress);
                op.Logs.Add("✅ 重命名完成");
                InvalidateLocalCaches();
                NotifyServerRescan(token);
            });
            return response;
        });

        // ── 去重 ──
        app.MapPost("/api/duplicate/scan", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            try
            {
                var dict = await FileManager.GetDuplicatedFilesForMerge(body.Path);
                var filtered = dict.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);
                var groups = new List<object>();
                int totalFiles = 0;
                foreach (var g in filtered)
                {
                    FileManager.PreCheckDuplicateGroup(g.Value, g.Key);
                    totalFiles += g.Value.Count;
                    groups.Add(new { code = g.Key, files = g.Value.Select(ProjectDupFile).ToList() });
                }
                return Results.Json(new { path = body.Path, totalGroups = groups.Count, totalFiles, groups });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/duplicate/global-scan", async (HttpContext ctx) =>
        {
            _ = await ctx.Request.ReadFromJsonAsync<GlobalDuplicateBody>();
            var folders = DriveConfigStore.GetScanFolders();
            var (_, response) = StartBackground("global-dup-scan", $"开始扫描：{string.Join(", ", folders)}", async op =>
            {
                var progress = new Progress<(int total, int current, string message)>(report =>
                {
                    op.Total = report.total;
                    op.Current = report.current;
                    op.CurrentInfo = report.message ?? $"扫描中 {report.current}/{report.total}";
                });
                var dict = await FileManager.GetGlobalDuplicatedFilesForMerge(folders, progress);
                var filtered = dict.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);
                var groups = new List<object>();
                int totalFiles = 0;
                foreach (var g in filtered)
                {
                    FileManager.PreCheckDuplicateGroup(g.Value, g.Key);
                    totalFiles += g.Value.Count;
                    groups.Add(new { code = g.Key, files = g.Value.Select(ProjectDupFile).ToList() });
                }
                op.Result = new { folders, totalGroups = groups.Count, totalFiles, groups };
                op.Logs.Add($"✅ 完成：{groups.Count} 组 / {totalFiles} 个文件");
            });
            return response;
        });

        app.MapPost("/api/duplicate/clean", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<DuplicateCleanBody>();
            if (body == null || body.Groups == null || body.Groups.Count == 0)
                return ErrorResults.BadRequest("No data");
            var files = body.Groups.SelectMany(g => g.Files ?? new List<DuplicateFileBody>())
                .Select(f => new MyFileInfoWin
                {
                    FullName = f.FullName ?? "",
                    NewFullName = f.NewFullName ?? "",
                    IsDelete = f.IsDelete,
                    ChangeName = f.ChangeName
                })
                .ToList();
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            var token = TokenOf(ctx);
            var (_, response) = StartBackground("duplicate-clean", "", op =>
            {
                var toDelete = files.Count(f => !f.ChangeName && f.IsDelete && !string.IsNullOrWhiteSpace(f.FullName));
                var toRename = files.Count(f => f.ChangeName && !string.IsNullOrWhiteSpace(f.NewFullName) && !string.IsNullOrWhiteSpace(f.FullName));
                op.Total = toDelete + toRename;
                op.Logs.Add($"待删除 {toDelete} 个文件，待重命名 {toRename} 个文件");
                var error = FileManager.DuplicateClear(files, log =>
                {
                    op.Current++;
                    op.CurrentInfo = log;
                    op.Logs.Add(log);
                });
                if (!string.IsNullOrEmpty(error)) op.Logs.Add(error);
                op.Logs.Add("✅ 清理完成");
                InvalidateLocalCaches();
                NotifyServerRescan(token);
                return Task.CompletedTask;
            });
            return response;
        });

        // ── 去无字幕清理（本机）：同目录 -C 字幕版 + 普通版配对，移入 .trash ──
        app.MapPost("/api/duplicate/subtitle-scan", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<SubtitleCleanupScanBody>();
            var folders = new List<string>();
            if (!string.IsNullOrWhiteSpace(body?.Path)) folders.Add(body!.Path!.Trim());
            else if (body?.AllDrives == true) folders.AddRange(DriveConfigStore.GetScanFolders());
            if (folders.Count == 0) return ErrorResults.BadRequest("path 或 allDrives 必填");
            var allGroups = new List<Managers.SubtitleCleanupService.CleanupGroup>();
            foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(folder)) continue;
                allGroups.AddRange(Managers.SubtitleCleanupService.Scan(folder));
            }
            int totalFiles = 0;
            var groups = new List<object>();
            foreach (var g in allGroups)
            {
                totalFiles += g.NormalFiles.Count;
                groups.Add(new
                {
                    code = g.Code,
                    dir = g.Dir,
                    baseStem = g.BaseStem,
                    subtitleFile = g.SubtitleFile,
                    normalFiles = g.NormalFiles,
                    baseCoverExists = g.BaseCoverExists,
                    subtitleCoverExists = g.SubtitleCoverExists
                });
            }
            return Results.Json(new { ok = true, folders, totalGroups = allGroups.Count, totalFiles, groups });
        });

        app.MapPost("/api/duplicate/subtitle-clean", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<SubtitleCleanupCleanBody>();
            var groups = body?.Groups ?? new List<Managers.SubtitleCleanupService.CleanupGroup>();
            if (groups.Count == 0) return ErrorResults.BadRequest("No groups");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            var token = TokenOf(ctx);
            var (_, response) = StartBackground("subtitle-clean", $"开始清理去无字幕文件（{groups.Count} 组）…", op =>
            {
                op.Total = groups.Count;
                var res = Managers.SubtitleCleanupService.Clean(groups, line =>
                {
                    op.Logs.Add(line);
                    op.CurrentInfo = line;
                });
                op.Current = groups.Count;
                op.Result = new
                {
                    deletedFiles = res.DeletedFiles,
                    copiedCovers = res.CopiedCovers,
                    trashedCovers = res.TrashedCovers,
                    skipped = res.Skipped,
                    failed = res.Failed
                };
                op.Logs.Add($"✅ 去无字幕清理完成：清理普通版 {res.DeletedFiles} 个，复制封面 {res.CopiedCovers} 个，回收多余封面 {res.TrashedCovers} 个，跳过 {res.Skipped}，失败 {res.Failed}");
                InvalidateLocalCaches();
                NotifyServerRescan(token);
                return Task.CompletedTask;
            });
            return response;
        });

        app.MapPost("/api/duplicate/generate", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<DuplicateGenerateBody>();
            var groups = (body?.Groups ?? new List<DuplicateGenerateGroupBody>())
                .Where(g => !string.IsNullOrWhiteSpace(g.Code) && g.Files != null && g.Files.Count > 0)
                .ToList();
            if (groups.Count == 0) return ErrorResults.BadRequest("No groups");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            try
            {
                var data = groups.ToDictionary(
                    g => g.Code,
                    g => g.Files.Where(f => !string.IsNullOrWhiteSpace(f)).ToList());
                var mergeDir = FolderSetting.MergeFile;
                if (!string.IsNullOrWhiteSpace(mergeDir)) Directory.CreateDirectory(mergeDir);
                var ret = FileManager.RealGenerateAutoCombineFile(data, mergeDir);
                InvalidateLocalCaches();
                NotifyServerRescan(TokenOf(ctx));
                return Results.Json(new { success = string.IsNullOrEmpty(ret), error = ret });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });
        // ── 缩略图（本机 ffmpeg 生成，本机服务托管 /thumbs）──
        app.MapPost("/api/thumbnail", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ThumbnailBody>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0) return ErrorResults.BadRequest("No files");
            try
            {
                var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host.Value}";
                var localToken = Uri.EscapeDataString(_opts.LocalToken);
                var items = new List<object>();
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file);
                    var thumbs = await Utility.GetThumbnails(
                        file, FolderSetting.FfmpegLocation, FolderSetting.ThumbnailLocation, name, 5, false);
                    items.Add(new
                    {
                        file,
                        name,
                        thumbs = thumbs.Select(t =>
                            $"{baseUrl}/thumbs/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(Path.GetFileName(t))}?localToken={localToken}").ToList()
                    });
                }
                return Results.Json(new { items });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapGet("/thumbs/{**rest}", (string? rest) =>
        {
            if (string.IsNullOrWhiteSpace(rest)) return Results.NotFound();
            try
            {
                var root = Path.GetFullPath(FolderSetting.ThumbnailLocation);
                var full = Path.GetFullPath(Path.Combine(root, rest.Replace('/', Path.DirectorySeparatorChar)));
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison) && !full.Equals(root, comparison))
                    return Results.NotFound();
                if (!File.Exists(full)) return Results.NotFound();
                var contentType = _contentTypeProvider.TryGetContentType(full, out var ct) ? ct : "application/octet-stream";
                return Results.File(full, contentType);
            }
            catch { return Results.NotFound(); }
        });

        // ── 选择保留 ──
        app.MapPost("/api/choosekeep/load", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            try
            {
                var files = await Utility.GetFiles(folder: body.Path, sizeLimitGB: 0m, onlyVideo: true, allDirectory: true);
                var list = files
                    .Select(MyFileInfoWin.FromFileInfo)
                    .OrderBy(f => f.Name)
                    .Select(f => (object)new
                    {
                        fullName = f.FullName,
                        name = f.Name,
                        avId = f.AvId,
                        size = f.Length,
                        sizeFormatted = Utility.GetAutoSizeString(f.Length, 1)
                    }).ToList();
                return Results.Json(new { path = body.Path, total = list.Count, files = list });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/choosekeep/page", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ChooseKeepPageBody>();
            if (body == null || body.Files == null || body.Files.Count == 0)
                return ErrorResults.BadRequest("No files");
            try
            {
                var queries = body.Files.Select(f => new ChooseKeepMetaQuery
                {
                    AvId = f.AvId ?? "",
                    Name = f.Name ?? Path.GetFileName(f.FullName ?? "")
                }).ToList();
                var metas = await _server.ResolveChooseKeepAsync(queries, TokenOf(ctx));
                var cards = new List<object>();
                for (int i = 0; i < body.Files.Count; i++)
                {
                    var f = body.Files[i];
                    if (string.IsNullOrWhiteSpace(f.FullName)) continue;
                    var originalName = string.IsNullOrWhiteSpace(f.Name) ? Path.GetFileName(f.FullName) : f.Name!;
                    var title = originalName;
                    var code = "";
                    var cover = "";
                    if (i < metas.Count)
                    {
                        var m = metas[i];
                        if (!string.IsNullOrWhiteSpace(m.Title)) title = m.Title;
                        code = m.Code ?? "";
                        cover = m.Cover ?? "";
                    }
                    if (!string.IsNullOrWhiteSpace(f.AvId) && string.IsNullOrEmpty(code)) code = f.AvId!;
                    long length = 0;
                    try
                    {
                        var info = new FileInfo(f.FullName);
                        if (info.Exists) length = info.Length;
                    }
                    catch { }
                    cards.Add(new
                    {
                        fullName = f.FullName,
                        name = originalName,
                        title,
                        code,
                        cover,
                        sizeFormatted = Utility.GetAutoSizeString(length, 1)
                    });
                }
                return Results.Json(new { cards });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/choosekeep/delete", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<FilesBody>();
            if (body == null || body.Files == null || body.Files.Count == 0)
                return ErrorResults.BadRequest("No files");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            long deletedSize = 0;
            int deletedCount = 0;
            var failed = new List<string>();
            foreach (var path in body.Files.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists)
                    {
                        deletedSize += fi.Length;
                        fi.Delete();
                        deletedCount++;
                    }
                }
                catch (Exception ex) { failed.Add($"{path}: {ex.Message}"); }
            }
            if (deletedCount > 0)
            {
                var deletedPaths = body.Files.Where(p => !string.IsNullOrWhiteSpace(p) && !failed.Any(x => x.StartsWith(p + ":"))).ToList();
                RemoveLocalCacheItems(deletedPaths);
                NotifyServerRescan(TokenOf(ctx));
            }
            return Results.Json(new
            {
                deletedCount,
                deletedSize,
                deletedSizeFormatted = Utility.GetAutoSizeString(deletedSize, 1),
                failed
            });
        });

        // ── 手动重命名 ──
        app.MapPost("/api/manual-rename/list", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            try
            {
                var files = await Utility.GetFiles(folder: body.Path, sizeLimitGB: 0m, allDirectory: false, onlyVideo: true);
                var list = files
                    .OrderBy(f => f.Name)
                    .Select(f => (object)new
                    {
                        fullName = f.FullName,
                        name = f.Name,
                        nameWithoutExt = Path.GetFileNameWithoutExtension(f.Name),
                        extension = f.Extension,
                        sizeFormatted = Utility.GetAutoSizeString(f.Length, 1)
                    }).ToList();
                return Results.Json(new { path = body.Path, files = list });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/manual-rename/execute", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ManualRenameBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.MoveFile) || string.IsNullOrWhiteSpace(body.FinalName))
                return ErrorResults.BadRequest("moveFile and finalName are required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            try
            {
                var (ok, message) = FileManager.ExecuteManualRename(body.MoveFile, body.FinalName, body.Location);
                if (ok)
                {
                    InvalidateLocalCaches();
                    NotifyServerRescan(TokenOf(ctx));
                }
                return Results.Json(ok ? new { success = true, target = message } : new { success = false, error = message });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/manual-rename/fixcode", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PathBody>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
                return ErrorResults.BadRequest("Path is required");
            var fcBlocked = await GuardFileControlAsync(ctx);
            if (fcBlocked != null) return fcBlocked;
            var token = TokenOf(ctx);
            var (_, response) = StartBackground("fixcode", "", async op =>
            {
                var progress = new Progress<(int total, int current, string message)>(report =>
                {
                    op.Total = report.total;
                    op.Current = report.current;
                    op.CurrentInfo = report.message;
                    op.Logs.Add(report.message);
                });
                var result = await FileManager.FixMissingCodePrefixes(body.Path, progress);
                op.Result = new
                {
                    fixedCount = result.fixedCount,
                    skippedCount = result.skippedCount,
                    failedCount = result.failedCount,
                    details = result.details
                };
                op.Logs.Add("✅ 补番号完成");
                InvalidateLocalCaches();
                NotifyServerRescan(token);
            });
            return response;
        });

        // ── 字幕生成（本机链路；本机列出目录/启动/停止）──
        app.MapGet("/api/subtitle/videos", (HttpContext ctx, string? dir) =>
        {
            var d = dir ?? ctx.Request.Query["dir"].ToString();
            if (string.IsNullOrWhiteSpace(d) || !Directory.Exists(d))
                return ErrorResults.BadRequest($"目录不存在: {d}");
            var files = Directory.GetFiles(d)
                .Where(f => Utility.VideoExtensionSet.Contains(Path.GetExtension(f).TrimStart('.').ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => new { name = Path.GetFileName(f), path = f, size = new FileInfo(f).Length })
                .ToList();
            return Results.Json(new { dir = Path.GetFullPath(d), files });
        });

        app.MapPost("/api/subtitle/generate", (HttpContext ctx, SubtitleBody? req) =>
        {
            var videoPath = (req?.Path ?? req?.VideoPath ?? "").Trim();
            if (videoPath.Length == 0)
                return ErrorResults.BadRequest("缺少视频路径（body: {\"path\":\"...\"}）");
            if (!File.Exists(videoPath))
                return ErrorResults.BadRequest($"视频不存在: {videoPath}");
            if (Interlocked.CompareExchange(ref _subtitleRunning, 1, 0) != 0)
                return Results.Json(new { ok = false, error = "已有字幕生成任务在运行中", msg = "已有字幕生成任务在运行中" }, statusCode: 409);
            var cts = new CancellationTokenSource();
            _subtitleCts = cts;
            var token = TokenOf(ctx);
            var engine = string.IsNullOrWhiteSpace(req?.Engine) ? "whisperjav" : req!.Engine!;
            var fileName = Path.GetFileName(videoPath);
            var (opId, _) = StartBackground("subtitle", $"开始为 {fileName} 生成本地中文字幕…", async op =>
            {
                op.Files = new { name = fileName, path = videoPath };
                try
                {
                    await SubtitleRunner.RunAsync(op, videoPath, cts.Token, engine);
                    var outFile = Path.Combine(Path.GetDirectoryName(videoPath) ?? "", Path.GetFileNameWithoutExtension(videoPath) + "-C.mkv");
                    AddLocalPlayTabItem(videoPath, outFile);
                    NotifyServerRescan(token);
                }
                finally
                {
                    Interlocked.Exchange(ref _subtitleRunning, 0);
                    _subtitleCts = null;
                    cts.Dispose();
                }
            });
            return Results.Json(new { ok = true, opId, video = fileName });
        });

        app.MapPost("/api/subtitle/stop", () =>
        {
            _subtitleCts?.Cancel();
            return Results.Json(new { ok = true });
        });

        // ── 操作轮询（本机 opId 以 lf 开头，前端据此路由到本机服务）──
        app.MapGet("/api/operation/{opId}", (string opId) =>
        {
            if (_operations.TryGetValue(opId, out var status))
                return Results.Json(status);
            return Results.Json(new { error = "Operation not found" }, statusCode: 404);
        });

        app.MapGet("/api/operations", () =>
        {
            var list = _operations
                .OrderByDescending(kv => kv.Value.CreatedAt)
                .Take(20)
                .Select(kv => new
                {
                    opId = kv.Key,
                    kv.Value.CreatedAt,
                    kv.Value.Type,
                    kv.Value.Status,
                    kv.Value.Total,
                    kv.Value.Current,
                    kv.Value.CurrentInfo,
                    kv.Value.Error,
                    kv.Value.Files,
                    kv.Value.Result,
                    kv.Value.Logs,
                });
            return Results.Json(list);
        });

        // ── 补封面（本机扫描/下载落盘；封面 URL 映射与站点搜索由服务器提供）──
        app.MapPost("/api/cover-sync/start", (HttpContext ctx) =>
        {
            if (Interlocked.CompareExchange(ref _coverSyncRunning, 1, 0) != 0)
                return Results.Json(new { ok = false, msg = "已有补封面任务在运行中" }, statusCode: 409);
            var cts = new CancellationTokenSource();
            _coverSyncCts = cts;
            var token = TokenOf(ctx);
            CoverSyncRunner.CoverMapProvider = async (codes, ct) => await _server.GetCoversAsync(token);
            CoverSyncRunner.SiteCoverResolver = async (code, ct) => await _server.GetSiteCoverAsync(code, token);
            var (opId, _) = StartBackground("cover-sync", "开始扫描本机 keep/fin 中缺封面的 AV…", async op =>
            {
                try
                {
                    await CoverSyncRunner.RunAsync(op, cts.Token);
                    InvalidateLocalCaches();
                    NotifyServerRescan(token);
                }
                finally
                {
                    Interlocked.Exchange(ref _coverSyncRunning, 0);
                    _coverSyncCts = null;
                    cts.Dispose();
                }
            });
            return Results.Json(new { ok = true, opId });
        });

        app.MapPost("/api/cover-sync/stop", () =>
        {
            _coverSyncCts?.Cancel();
            return Results.Json(new { ok = true });
        });

        // ── 客户端本机配置备份 / 恢复（config/*.json + launcher.json/desktop.json）──
        app.MapGet("/api/config-backup/export", () =>
        {
            try
            {
                var configDir = _opts.ConfigDir;
                var dataDir = _opts.DataDir;
                var files = new List<(string archivePath, string fullPath)>();
                if (Directory.Exists(configDir))
                {
                    foreach (var f in Directory.EnumerateFiles(configDir, "*.json", SearchOption.TopDirectoryOnly)
                                 .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        files.Add(("config/" + Path.GetFileName(f), f));
                    }
                }
                foreach (var name in new[] { "launcher.json", "desktop.json" })
                {
                    var p = Path.Combine(dataDir, name);
                    if (File.Exists(p)) files.Add((name, p));
                }
                if (files.Count == 0)
                    return Results.Json(new { ok = false, error = "没有可备份的配置文件" }, statusCode: 404);

                using var ms = new MemoryStream();
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    var manifest = new
                    {
                        type = "homeav-config-backup",
                        version = 2,
                        scope = "client",
                        createdAt = DateTimeOffset.UtcNow.ToString("o"),
                        files = files.Select(x =>
                        {
                            var fi = new FileInfo(x.fullPath);
                            return new { path = x.archivePath, size = fi.Length, modifiedAt = fi.LastWriteTimeUtc.ToString("o") };
                        }).ToList()
                    };
                    var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                    using (var es = manifestEntry.Open())
                    using (var sw = new StreamWriter(es, new System.Text.UTF8Encoding(false)))
                    {
                        sw.Write(JsonSerializer.Serialize(manifest));
                    }
                    foreach (var (archivePath, fullPath) in files)
                    {
                        var entry = zip.CreateEntry(archivePath, CompressionLevel.Optimal);
                        using var es = entry.Open();
                        using var fs = File.OpenRead(fullPath);
                        fs.CopyTo(es);
                    }
                }
                var bytes = ms.ToArray();
                return Results.File(bytes, "application/zip", $"homeav-client-config-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/config-backup/restore", async (HttpContext ctx) =>
        {
            try
            {
                if (!ctx.Request.HasFormContentType)
                    return ErrorResults.BadRequest("multipart/form-data file 必填");
                var form = await ctx.Request.ReadFormAsync();
                var upload = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (upload == null || upload.Length == 0)
                    return ErrorResults.BadRequest("请选择配置备份 zip 文件");
                if (upload.Length > 10 * 1024 * 1024)
                    return ErrorResults.BadRequest("配置文件备份不能超过 10MB");

                var configDir = _opts.ConfigDir;
                var dataDir = _opts.DataDir;
                var allowed = new List<(string archivePath, string destPath, byte[] bytes)>();
                using (var zip = new ZipArchive(upload.OpenReadStream(), ZipArchiveMode.Read, leaveOpen: false))
                {
                    var backupScope = "";
                    var manifestEntry = zip.GetEntry("manifest.json");
                    if (manifestEntry == null)
                        return ErrorResults.BadRequest("配置备份缺少 manifest.json，无法确认 server/client 范围");
                    using (var manifestStream = manifestEntry.Open())
                    using (var manifestMs = new MemoryStream())
                    {
                        await manifestStream.CopyToAsync(manifestMs);
                        if (manifestMs.Length > 1024 * 1024)
                            return ErrorResults.BadRequest("配置备份 manifest 过大");
                        try
                        {
                            using var manifestDoc = JsonDocument.Parse(manifestMs.ToArray());
                            if (manifestDoc.RootElement.TryGetProperty("scope", out var scopeEl))
                                backupScope = (scopeEl.GetString() ?? "").Trim().ToLowerInvariant();
                        }
                        catch
                        {
                            return ErrorResults.BadRequest("配置备份 manifest.json 不是合法 JSON");
                        }
                    }
                    if (backupScope != "client")
                        return ErrorResults.BadRequest(
                            string.IsNullOrEmpty(backupScope)
                                ? "该备份没有客户端（client）范围标识，可能是旧版服务端备份，不能恢复到客户端本机"
                                : $"这是 {backupScope} 端配置备份，不能恢复到客户端（client）");

                    foreach (var entry in zip.Entries)
                    {
                        if (string.IsNullOrWhiteSpace(entry.Name)) continue;
                        var archivePath = entry.FullName.Replace('\\', '/').TrimStart('/');
                        if (archivePath == "manifest.json") continue;
                        string destPath;
                        if (archivePath.StartsWith("config/", StringComparison.OrdinalIgnoreCase))
                        {
                            var name = archivePath.Substring("config/".Length);
                            if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                                return ErrorResults.BadRequest($"备份包包含不允许的文件：{archivePath}");
                            if (name.Contains("..")) return ErrorResults.BadRequest($"备份包路径非法：{archivePath}");
                            destPath = Path.Combine(configDir, name);
                        }
                        else if (string.Equals(archivePath, "launcher.json", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(archivePath, "desktop.json", StringComparison.OrdinalIgnoreCase))
                        {
                            destPath = Path.Combine(dataDir, Path.GetFileName(archivePath));
                        }
                        else
                        {
                            return ErrorResults.BadRequest($"备份包包含不支持的文件：{archivePath}");
                        }
                        using var entryStream = entry.Open();
                        using var ms = new MemoryStream();
                        await entryStream.CopyToAsync(ms);
                        if (ms.Length > 2 * 1024 * 1024)
                            return ErrorResults.BadRequest($"配置文件过大：{archivePath}");
                        var bytes = ms.ToArray();
                        try
                        {
                            using var _ = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
                        }
                        catch
                        {
                            return ErrorResults.BadRequest($"配置文件不是合法 JSON：{archivePath}");
                        }
                        allowed.Add((archivePath, destPath, bytes));
                    }
                }
                if (allowed.Count == 0)
                    return ErrorResults.BadRequest("备份包中没有可恢复的配置文件");

                Directory.CreateDirectory(configDir);
                Directory.CreateDirectory(dataDir);
                foreach (var (archivePath, destPath, bytes) in allowed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    var tmp = destPath + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
                    await File.WriteAllBytesAsync(tmp, bytes);
                    File.Move(tmp, destPath, overwrite: true);
                }

                try { DriveConfigStore.LoadClient(); } catch { }
                try { ClientFilesConfigStore.Initialize(configDir); } catch { }
                try { ApiConfigStore.Load(configDir); } catch { }
                InvalidateLocalCaches();

                return Results.Json(new
                {
                    ok = true,
                    scope = "client",
                    restored = allowed.Select(x => x.archivePath).ToList(),
                    restartRequired = true,
                    msg = $"已恢复客户端本机配置 {allowed.Count} 个文件；服务地址/启动模式等改动需重启客户端生效"
                });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });
    }

    // ───────────────────────── 内部辅助 ─────────────────────────

    private static string NewOpId() => "lf" + Guid.NewGuid().ToString("N")[..8];

    private static (string OpId, IResult Response) StartBackground(string type, string startMessage, Func<OperationStatus, Task> work)
    {
        var opId = NewOpId();
        var op = new OperationStatus { Type = type, Status = "running" };
        if (!string.IsNullOrEmpty(startMessage)) op.Logs.Add(startMessage);
        _operations[opId] = op;
        _ = Task.Run(async () =>
        {
            try
            {
                await work(op);
                op.Status = "done";
            }
            catch (Exception ex)
            {
                op.Status = "error";
                op.Error = ex.Message;
                op.Logs.Add("❌ 错误: " + ex.Message);
            }
        });
        return (opId, Results.Json(new { opId, status = "running" }));
    }

    private static void PrunePlaylists()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-15);
        foreach (var kv in _playlists)
        {
            if (kv.Value.CreatedUtc < cutoff) _playlists.TryRemove(kv.Key, out _);
        }
    }

    private static string? TokenOf(HttpContext ctx)
    {
        var t = ctx.Request.Headers["X-Auth-Token"].ToString();
        return string.IsNullOrWhiteSpace(t) ? null : t;
    }

    private static void RemoveLocalCacheItems(IEnumerable<string> paths)
    {
        var list = (paths ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return;
        var set = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        lock (_playTabCacheLock)
        {
            if (_playTabItems != null) _playTabItems.RemoveAll(i => set.Contains(i.FilePath));
        }
        foreach (var p in list) _index.RemoveFile(p);
    }

    private static void AddLocalPlayTabItem(string sourcePath, string outPath)
    {
        _index.AddOrUpdateFile(outPath);
        lock (_playTabCacheLock)
        {
            if (_playTabItems == null) return; // 尚无缓存，等下次加载扫描
            if (_playTabItems.Any(i => string.Equals(i.FilePath, outPath, StringComparison.OrdinalIgnoreCase))) return;
            var src = _playTabItems.FirstOrDefault(i => string.Equals(i.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            var name = Path.GetFileNameWithoutExtension(outPath) ?? "";
            var code = System.Text.RegularExpressions.Regex.Match(name, @"[A-Za-z]{2,10}\d{0,5}-\d{2,6}[A-Za-z]?", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Value.ToUpperInvariant();
            _playTabItems.Add(new Managers.Models.PlayTabFileItem
            {
                FilePath = outPath,
                Code = string.IsNullOrEmpty(code) ? (src?.Code ?? "") : code,
                Title = src?.Title ?? name,
                Actors = src?.Actors,
                Director = src?.Director,
                Publisher = src?.Publisher,
                CoverImage = src?.CoverImage,
                Genres = src?.Genres
            });
        }
    }

    private static void InvalidateLocalCaches()
    {
        lock (_playTabCacheLock)
        {
            _playTabItems = null;
            _playTabActors = new List<string>();
            _playTabDirectors = new List<string>();
            _playTabPublishers = new List<string>();
        }
        _index.Invalidate();
        lock (_settingsLock) { _settingsAt = DateTime.MinValue; }
    }

    private static void NotifyServerRescan(string? token)
    {
        if (!_server.HasServer) return;
        if (Interlocked.Exchange(ref _rescanNotifyRunning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500);
                await _server.NotifyRescanAsync(token);
            }
            finally
            {
                Interlocked.Exchange(ref _rescanNotifyRunning, 0);
            }
        });
    }

    private static async Task<(decimal RemoveFolderSizeGB, decimal PlayRecentSizeGB)> GetThresholdsAsync(string? token)
    {
        await RefreshSettingsAsync(token, force: false);
        lock (_settingsLock)
        {
            return (_removeFolderSizeGB, _playRecentSizeGB);
        }
    }

    private static async Task RefreshSettingsAsync(string? token, bool force)
    {
        lock (_settingsLock)
        {
            if (!force && (DateTime.UtcNow - _settingsAt).TotalSeconds < 15)
                return;
        }
        if (!_server.HasServer) return;
        var result = await _server.GetSettingsAsync(token);
        lock (_settingsLock)
        {
            if (result.Ok)
            {
                _removeFolderSizeGB = result.RemoveFolderSizeGB;
                _playRecentSizeGB = result.PlayRecentSizeGB;
                _serverFileControlEnabled = result.FileControlEnabled;
                _serverFileControlKnown = true;
            }
            _settingsAt = DateTime.UtcNow;
        }
    }

    private static bool EffectiveServerFileControlEnabled()
    {
        if (!_server.HasServer) return true;
        return _serverFileControlKnown && _serverFileControlEnabled;
    }

    /// <summary>
    /// 客户端文件控制开关守卫：仅由本机客户端开关决定（默认开启，独立于服务器开关），
    /// 拒绝本机修改文件类操作（清理/重命名/保留/去重/删除/移动等）。
    /// 服务器端文件控制开关只影响服务器 Web 端，不影响桌面客户端。
    /// </summary>
    private static Task<IResult?> GuardFileControlAsync(HttpContext ctx)
    {
        if (!ClientFilesConfigStore.Current.FileControlEnabled)
            return Task.FromResult<IResult?>(ErrorResults.Forbidden("本机客户端已关闭文件控制功能：请在配置中心开启后再使用清理、重命名、保留、去重等修改文件操作"));
        return Task.FromResult<IResult?>(null);
    }

    private static bool SafeHasChildren(string dir)
    {
        try
        {
            foreach (var _ in Directory.EnumerateDirectories(dir)) return true;
        }
        catch { }
        return false;
    }

    private static IResult HandleBrowse(HttpContext ctx)
    {
        var path = ctx.Request.Query["path"].ToString();
        var items = new List<object>();
        string? current = null;
        string? parent = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (OperatingSystem.IsWindows())
                {
                    foreach (var drive in Environment.GetLogicalDrives().OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        items.Add(new { name = drive, path = drive, hasChildren = Directory.Exists(drive) });
                    }
                }
                else
                {
                    items.Add(new { name = "/", path = "/", hasChildren = true });
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
                        items.Add(new { name = "主目录", path = home, hasChildren = true });
                    if (Directory.Exists("/Volumes"))
                    {
                        foreach (var dir in Directory.GetDirectories("/Volumes").OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                        {
                            items.Add(new { name = Path.GetFileName(dir), path = dir, hasChildren = SafeHasChildren(dir) });
                        }
                    }
                }
            }
            else
            {
                current = Path.GetFullPath(path);
                if (!Directory.Exists(current))
                    return Results.Json(new { error = "目录不存在" }, statusCode: 404);
                var root = Path.GetPathRoot(current);
                parent = !string.Equals(current, root, StringComparison.OrdinalIgnoreCase)
                    ? Directory.GetParent(current)?.FullName
                    : null;
                foreach (var dir in Directory.GetDirectories(current).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    items.Add(new { name = Path.GetFileName(dir), path = dir, hasChildren = SafeHasChildren(dir) });
                }
            }
        }
        catch (Exception ex) { return ErrorResults.Internal(ex); }
        return Results.Json(new { current, parent, items });
    }

    private static async Task<IResult> HandlePlayTabLoad(HttpContext ctx)
    {
        var body = await ctx.Request.ReadFromJsonAsync<PlayTabLoadBody>();
        var forceRefresh = body?.ForceRefresh ?? false;
        var cacheOnly = body?.CacheOnly ?? false;
        var token = TokenOf(ctx);
        var offline = GetOfflineDrives();

        if (!forceRefresh)
        {
            lock (_playTabCacheLock)
            {
                if (_playTabItems != null)
                {
                    var cached = _playTabItems;
                    var actors = _playTabActors;
                    var directors = _playTabDirectors;
                    var publishers = _playTabPublishers;
                    return Results.Json(new
                    {
                        files = cached.Select(ProjectPlayTabItem).ToList(),
                        actors,
                        directors,
                        publishers,
                        fromCache = true,
                        mountRoot = (string?)null,
                        drivesOffline = offline
                    });
                }
            }
            if (cacheOnly)
            {
                return Results.Json(new
                {
                    files = new List<object>(),
                    actors = new List<string>(),
                    directors = new List<string>(),
                    publishers = new List<string>(),
                    fromCache = true,
                    cacheMiss = true,
                    mountRoot = (string?)null,
                    drivesOffline = offline
                });
            }
        }

        var (_, response) = StartBackground("playtab-load",
            $"开始扫描本机卡片库（forceRefresh={forceRefresh}）",
            async op =>
            {
                var folders = DriveConfigStore.GetScanFolders();
                op.Total = folders.Count;
                op.Current = 0;
                var allFiles = new List<MyFileInfoWin>();
                foreach (var folder in folders)
                {
                    op.CurrentInfo = $"扫描 {folder}";
                    if (Directory.Exists(folder))
                    {
                        try
                        {
                            var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, allDirectory: false, onlyVideo: true);
                            foreach (var f in files) allFiles.Add(MyFileInfoWin.FromFileInfo(f));
                        }
                        catch (Exception ex)
                        {
                            op.Logs.Add($"跳过 {folder}: {ex.Message}");
                        }
                    }
                    op.Current++;
                }
                op.CurrentInfo = $"本机扫描完成：{allFiles.Count} 个文件，正在匹配服务器元数据…";
                op.Logs.Add($"本机文件 {allFiles.Count} 个");

                var codes = allFiles.Select(f => f.AvId)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim().ToUpperInvariant())
                    .Distinct()
                    .ToList();
                var meta = await _server.GetPlayTabMetadataAsync(codes, token);
                var videos = meta.Videos.Select(v => new VideoResult
                {
                    Code = v.Code,
                    Title = v.Title,
                    Actors = v.Actors ?? new List<string>(),
                    Director = v.Director,
                    Publisher = v.Publisher,
                    CoverImage = v.Cover,
                    PicUrl = v.Cover
                }).ToList();
                var genresByCode = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                if (meta.Genres != null)
                {
                    foreach (var kv in meta.Genres) genresByCode[kv.Key.ToUpperInvariant()] = kv.Value;
                }

                var items = allFiles.Count == 0
                    ? new List<PlayTabFileItem>()
                    : FileManager.MatchPlayTabFileItems(allFiles, videos, genresByCode);

                lock (_playTabCacheLock)
                {
                    _playTabItems = items;
                    _playTabActors = meta.Actors ?? new List<string>();
                    _playTabDirectors = meta.Directors ?? new List<string>();
                    _playTabPublishers = meta.Publishers ?? new List<string>();
                }

                op.Result = new
                {
                    files = items.Select(ProjectPlayTabItem).ToList(),
                    actors = meta.Actors ?? new List<string>(),
                    directors = meta.Directors ?? new List<string>(),
                    publishers = meta.Publishers ?? new List<string>(),
                    fromCache = false,
                    mountRoot = (string?)null,
                    drivesOffline = GetOfflineDrives()
                };
                op.Logs.Add($"✅ 完成：{items.Count} 个文件");
            });
        return response;
    }

    private static List<string> GetOfflineDrives()
    {
        var offline = new List<string>();
        foreach (var d in DriveConfigStore.Drives)
        {
            try
            {
                if (!Directory.Exists(d.MountPath)) offline.Add(d.Letter);
            }
            catch { offline.Add(d.Letter); }
        }
        return offline;
    }

    private static object ProjectPlayTabItem(PlayTabFileItem i) => new
    {
        filePath = i.FilePath,
        code = i.Code,
        title = i.Title,
        actors = i.Actors,
        director = i.Director,
        publisher = i.Publisher,
        cover = i.CoverImage,
        genres = i.Genres ?? new List<string>()
    };

    private static object ProjectDupFile(MyFileInfoWin f) => new
    {
        fullName = f.FullName,
        name = f.Name,
        extension = f.Extension,
        folder = f.Folder,
        size = f.Length,
        sizeFormatted = f.LengthStr,
        isChinese = f.IsChinese,
        isDelete = f.IsDelete,
        changeName = f.ChangeName,
        newFullName = f.NewFullName
    };

    // ── 请求/响应 DTO ──

    private sealed class ClientFilesConfigUpdate
    {
        public string? IndexMode { get; set; }
        public string? EverythingBaseUrl { get; set; }
        public bool? FileControlEnabled { get; set; }
    }

    private sealed class LocalDriveConfigUpdate
    {
        public List<LocalDriveItem?>? Drives { get; set; }
    }

    private sealed class LocalDriveItem
    {
        public string? Letter { get; set; }
        public string? MountPath { get; set; }
    }

    private sealed class LocalFoldersConfigUpdate
    {
        public List<string>? Folders { get; set; }
    }

    private sealed class PathBody
    {
        public string? Path { get; set; }
    }

    private sealed class FileBody
    {
        public string? File { get; set; }
    }

    private sealed class FilesBody
    {
        public List<string>? Files { get; set; }
    }

    private sealed class CodesBody
    {
        public List<string>? Codes { get; set; }
    }

    private sealed class SpotlightSearchBody
    {
        public string? Query { get; set; }
        public int? Limit { get; set; }
    }

    private sealed class PlaylistBody
    {
        public List<string>? Files { get; set; }
        public string? Os { get; set; }
    }

    private sealed class PlayTabLoadBody
    {
        public bool ForceRefresh { get; set; }
        public bool CacheOnly { get; set; }
    }

    private sealed class PlayRecentMoveBody
    {
        public List<string>? Files { get; set; }
        public string? Dest { get; set; }
    }

    private sealed class PlayRecentDeleteBody
    {
        public List<string>? Files { get; set; }
    }

    private sealed class GlobalDuplicateBody
    {
        public List<string>? Folders { get; set; }
    }

    private sealed class DuplicateCleanBody
    {
        public List<DuplicateGroupBody>? Groups { get; set; }
    }

    private sealed class DuplicateGroupBody
    {
        public string? Code { get; set; }
        public List<DuplicateFileBody>? Files { get; set; }
    }

    private sealed class DuplicateFileBody
    {
        public string? FullName { get; set; }
        public bool IsDelete { get; set; }
        public bool ChangeName { get; set; }
        public string? NewFullName { get; set; }
    }

    private sealed class DuplicateGenerateBody
    {
        public List<DuplicateGenerateGroupBody>? Groups { get; set; }
    }

    private sealed class DuplicateGenerateGroupBody
    {
        public string? Code { get; set; }
        public List<string>? Files { get; set; }
    }

    private sealed class ThumbnailBody
    {
        public List<string>? Files { get; set; }
    }

    private sealed class ChooseKeepPageBody
    {
        public List<ChooseKeepPageItem>? Files { get; set; }
    }

    private sealed class ChooseKeepPageItem
    {
        public string? FullName { get; set; }
        public string? Name { get; set; }
        public string? AvId { get; set; }
    }

    private sealed class ManualRenameBody
    {
        public string? MoveFile { get; set; }
        public string? FinalName { get; set; }
        public string? Location { get; set; }
    }

    private sealed class SubtitleBody
    {
        public string? Path { get; set; }
        public string? VideoPath { get; set; }
        public string? Engine { get; set; }
    }

    private sealed class SubtitleCleanupScanBody
    {
        public string? Path { get; set; }
        public bool AllDrives { get; set; }
    }

    private sealed class SubtitleCleanupCleanBody
    {
        public List<Managers.SubtitleCleanupService.CleanupGroup>? Groups { get; set; }
    }

    private sealed class HidppSwitchBody
    {
        public string? MouseModel { get; set; }
        public string? KeyboardModel { get; set; }
        public int MouseChannel { get; set; }
        public int KeyboardChannel { get; set; }
    }
}
