using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Npgsql;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace HomeAvServer.AvPlayer;

public class ManagementApi
{
    // Track running operations for status reporting
    private static readonly ConcurrentDictionary<string, OperationStatus> _operations = new();

    // 「补封面」作业互斥：同一时刻只允许一个在跑；CTS 供 /api/cover-sync/stop 取消
    private static int _coverSyncRunning;
    private static CancellationTokenSource? _coverSyncCts;

    // 全库备份互斥：同一时刻只允许一个备份在跑
    private static readonly SemaphoreSlim _dbBackupLock = new(1, 1);

    // 全库恢复互斥：同一时刻只允许一个导入在跑
    private static int _dbRestoreRunning;

    // PlayTab 播放列表：内存暂存生成的 .m3u 内容，供 Windows 端 PotPlayer 经 HTTP 拉取
    // （Mac 上的临时文件在 Windows 机器不可达）。条目 15 分钟 TTL，GET 消费 + POST 时顺带清理。
    private static readonly ConcurrentDictionary<string, PlaylistEntry> _playlists = new();

    // Windows 播放清单条目的流式回源（/api/playtab/stream）用：按扩展名给 Content-Type
    private static readonly FileExtensionContentTypeProvider _contentTypeProvider = new();

    private sealed class PlaylistEntry
    {
        public string Content { get; init; } = "";
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    }

    /// <summary>清理过期（>15 分钟）的播放列表内容，避免无限累积。</summary>
    private static void PrunePlaylists()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-15);
        foreach (var kv in _playlists)
        {
            if (kv.Value.CreatedUtc < cutoff)
            {
                _playlists.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>
    /// 破坏性端点的路径白名单守卫：路径不在任一受管盘（drives-config 挂载点）下时返回 403 IResult，
    /// 在/无法界定（盘配置为空）时返回 null（放行）。防止 LAN 调用者把服务器任意路径 POST 来删除/覆盖。
    /// 调用方式：<c>var block = GuardPath(p); if (block != null) return block;</c>
    /// </summary>
    private static IResult? GuardPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null; // 空路径交由各端点自行校验；这里只挡「明确越界」的路径
        }

        return DriveConfigStore.IsPathUnderManagedDrives(path)
            ? null
            : ErrorResults.Forbidden("路径不在受管盘内，已拒绝该操作");
    }

    /// <summary>文件控制功能开关守卫：服务器未开启文件控制时拒绝修改文件类操作。</summary>
    private static IResult? GuardFileControl()
    {
        return ManagementSetting.FileControlEnabled
            ? null
            : ErrorResults.Forbidden("文件控制功能未启用：请在配置中心开启后再使用清理、重命名、保留、去重等修改文件操作");
    }

    /// <summary>解析展示源别名 → LG input-alt 编码。返回 -1 表示未知别名。</summary>
    private static int MonitorInputCode(string source)
    {
        switch (source)
        {
            case "hdmi1":
            case "win":
            case "windows":
                return 144;          // 已实测：HDMI1 (Windows)
            case "typec":
            case "usb-c":
            case "usb_c":
            case "mac":
            case "m":
                return 209;          // 已实测 2026-12-14：USB-C 码值 0xD1（非 210/0xD2）
            case "hdmi2":
                return 145;          // 候选码（接口暂无设备，未实测）
            case "dp":
                return 208;          // 候选码（接口暂无设备，未实测）
            default:
                return -1;
        }
    }

    /// <summary>定位 m1ddc 可执行文件；找不到（含非 macOS 场景）返回 null。</summary>
    private static string MonitorInputToolPath()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        var configured = Environment.GetEnvironmentVariable("M1DDC_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        foreach (var candidate in new[] { "/opt/homebrew/bin/m1ddc", "/usr/local/bin/m1ddc" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null; // 未安装 m1ddc
    }

    public void MapEndpoints(WebApplication app)
    {
        // 桌面客户端（client 模式）的服务器侧支撑端点：元数据查询 + 索引刷新通知。
        ClientBridgeApi.MapEndpoints(app);

        // ── 公开端点：SPA 探测本部署是否需要访问令牌（只回布尔，不回令牌本体）──
        app.MapGet("/api/auth/status", () => Results.Json(new
        {
            authEnabled = !string.IsNullOrEmpty(AvPlayerSetting.AuthToken)
        }));

        // ── 显示器输入源切换（按 config/monitor-config.json 配置执行）──
        // 默认配置为 LG 32UN880（m1ddc input-alt）；用户可在配置中心编辑配置文件适配自己的显示器。
        app.MapGet("/api/monitor/input", () =>
        {
            var cfg = MonitorConfigStore.Load();
            var profile = MonitorConfigStore.GetActiveProfile(cfg);
            var toolAvailable = MonitorInputToolPath() != null;
            var hasCommand = profile.Sources.Any(s => s.Enabled && string.Equals(s.Action?.Type, "command", StringComparison.OrdinalIgnoreCase));
            var available = OperatingSystem.IsMacOS() && (toolAvailable || hasCommand);
            return Results.Json(new
            {
                available,
                configFile = MonitorConfigStore.FilePath,
                profile = new { id = profile.Id, name = profile.Name, description = profile.Description },
                sources = profile.Sources.Select(s => new
                {
                    key = s.Key,
                    label = s.Label,
                    desc = s.Desc,
                    enabled = s.Enabled && (string.Equals(s.Action?.Type, "m1ddc", StringComparison.OrdinalIgnoreCase) ? toolAvailable : true),
                    actionType = s.Action?.Type ?? "m1ddc"
                }).ToList()
            });
        })
        .WithName("MonitorInputInfo")
        .WithSummary("查询显示器配置与输入源列表")
        .WithDescription("读取 config/monitor-config.json 当前启用的显示器型号配置，返回是否可切换、型号信息与配置的输入源列表。");

        app.MapPost("/api/monitor/input", async (MonitorInputRequest? req) =>
        {
            var source = (req?.Source ?? "").Trim().ToLowerInvariant();
            var cfg = MonitorConfigStore.Load();
            var profile = MonitorConfigStore.GetActiveProfile(cfg);
            var src = profile.Sources.FirstOrDefault(s => string.Equals(s.Key, source, StringComparison.OrdinalIgnoreCase));
            if (src == null)
            {
                return ErrorResults.BadRequest($"当前显示器配置（{profile.Name}）中没有输入源 '{source}'");
            }
            if (!src.Enabled)
            {
                return ErrorResults.BadRequest($"输入源 '{src.Label}' 已在显示器配置中禁用");
            }
            var simulate = req?.Simulate == true;
            var action = src.Action ?? new MonitorAction();
            var actionType = (action.Type ?? "m1ddc").Trim().ToLowerInvariant();
            var exe = "";
            var args = new List<string>();
            int? code = null;
            if (!simulate)
            {
                if (actionType == "m1ddc")
                {
                    var tool = MonitorInputToolPath();
                    if (tool == null)
                    {
                        return Results.Json(new { ok = false, error = "本机非 macOS 或未安装 m1ddc（brew install m1ddc），无法执行该显示器配置" },
                            statusCode: StatusCodes.Status501NotImplemented);
                    }
                    exe = tool;
                    if (action.Args != null && action.Args.Count > 0)
                    {
                        args.AddRange(action.Args);
                    }
                    else
                    {
                        var channel = string.IsNullOrWhiteSpace(action.Channel) ? "input-alt" : action.Channel.Trim();
                        var value = (action.Value ?? "").Trim();
                        if (value.Length == 0)
                            return ErrorResults.BadRequest($"显示器配置中输入源 '{src.Key}' 缺少 action.value");
                        args.Add("set");
                        args.Add(channel);
                        args.Add(value);
                        if (int.TryParse(value, out var c)) code = c;
                    }
                }
                else if (actionType == "command")
                {
                    if (string.IsNullOrWhiteSpace(action.Command))
                        return ErrorResults.BadRequest($"显示器配置中输入源 '{src.Key}' 缺少 action.command");
                    exe = action.Command.Trim();
                    if (action.Args != null) args.AddRange(action.Args);
                }
                else
                {
                    return ErrorResults.BadRequest($"显示器配置中输入源 '{src.Key}' 的 action.type 不受支持：{actionType}");
                }
            }

            try
            {
                if (!simulate)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                    };
                    foreach (var a in args) psi.ArgumentList.Add(a);

                    using (var p = Process.Start(psi))
                    {
                        if (p == null)
                        {
                            return Results.Json(new { ok = false, error = $"无法启动 {Path.GetFileName(exe)}" }, statusCode: StatusCodes.Status500InternalServerError);
                        }

                        var stdout = p.StandardOutput.ReadToEndAsync();
                        var stderr = p.StandardError.ReadToEndAsync();
                        if (!p.WaitForExit(8000))
                        {
                            p.Kill(entireProcessTree: true);
                            return Results.Json(new { ok = false, error = "显示器切换命令执行超时" }, statusCode: StatusCodes.Status500InternalServerError);
                        }

                        var err = (await stderr).Trim();
                        var outp = (await stdout).Trim();
                        if (p.ExitCode != 0)
                        {
                            return Results.Json(new { ok = false, error = string.IsNullOrEmpty(err) ? outp : err }, statusCode: StatusCodes.Status500InternalServerError);
                        }
                    }
                }

                var sync = ExecuteInputSync(src.Key);
                object syncPlan = null;
                if (InputSyncSetting.Enabled && InputSyncSetting.Mappings.TryGetValue(src.Key, out var map)
                    && map != null && (map.MouseChannel > 0 || map.KeyboardChannel > 0))
                {
                    syncPlan = new
                    {
                        mouseModel = InputSyncSetting.MouseModel,
                        keyboardModel = InputSyncSetting.KeyboardModel,
                        mouseChannel = map.MouseChannel,
                        keyboardChannel = map.KeyboardChannel
                    };
                }
                return Results.Json(new { ok = true, input = src.Key, label = src.Label, code, simulated = simulate, sync, syncPlan });
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        })
        .WithName("SetMonitorInput")
        .WithSummary("切换显示器输入源（按配置文件）")
        .WithDescription("POST JSON body {\"source\":\"<配置的输入源 key>\"}；按 config/monitor-config.json 当前型号配置的 action 执行。");

        app.MapGet("/api/monitor/config", () =>
        {
            var cfg = MonitorConfigStore.Load();
            return Results.Json(new { configFile = MonitorConfigStore.FilePath, config = cfg });
        })
        .WithName("GetMonitorConfig")
        .WithSummary("读取显示器配置文件");

        app.MapPost("/api/monitor/config", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<MonitorConfigFile>();
                if (body == null) return ErrorResults.BadRequest("config required");
                var (ok, error, saved) = MonitorConfigStore.Save(body);
                if (!ok) return ErrorResults.BadRequest(error);
                return Results.Json(new { ok = true, configFile = MonitorConfigStore.FilePath, config = saved });
            }
            catch (Exception ex)
            {
                return ErrorResults.BadRequest($"配置解析失败：{ex.Message}");
            }
        })
        .WithName("SaveMonitorConfig")
        .WithSummary("保存显示器配置文件");

        app.MapPost("/api/monitor/config/reset", () =>
        {
            MonitorConfigStore.ResetToDefault();
            var cfg = MonitorConfigStore.Load();
            return Results.Json(new { ok = true, configFile = MonitorConfigStore.FilePath, config = cfg });
        })
        .WithName("ResetMonitorConfig")
        .WithSummary("恢复默认显示器配置（LG 32UN880）");

        app.MapGet("/api/monitor/sync-config", () =>
        {
            return Results.Json(new
            {
                enabled = InputSyncSetting.Enabled,
                mouseModel = InputSyncSetting.MouseModel,
                keyboardModel = InputSyncSetting.KeyboardModel,
                mappings = InputSyncSetting.Mappings.ToDictionary(kv => kv.Key, kv => new { mouseChannel = kv.Value.MouseChannel, keyboardChannel = kv.Value.KeyboardChannel }),
                supported = new
                {
                    mouse = new[] { new { id = LogitechHidSwitcher.ModelMxMaster3, name = "Logitech MX Master 3" } },
                    keyboard = new[] { new { id = LogitechHidSwitcher.ModelMxKeys, name = "Logitech MX Keys" } }
                },
                deviceStatus = new
                {
                    mouse = LogitechHidSwitcher.Query(InputSyncSetting.MouseModel),
                    keyboard = LogitechHidSwitcher.Query(InputSyncSetting.KeyboardModel)
                }
            });
        })
        .WithName("GetMonitorSyncConfig")
        .WithSummary("读取鼠标/键盘同步切换配置及设备 HID++ 状态");

        app.MapPut("/api/monitor/sync-config", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<InputSyncUpdateRequest>();
                if (body == null) return ErrorResults.BadRequest("config required");
                var mouseModel = string.IsNullOrWhiteSpace(body.MouseModel) ? LogitechHidSwitcher.ModelMxMaster3 : body.MouseModel.Trim().ToLowerInvariant();
                var keyboardModel = string.IsNullOrWhiteSpace(body.KeyboardModel) ? LogitechHidSwitcher.ModelMxKeys : body.KeyboardModel.Trim().ToLowerInvariant();
                if (!LogitechHidSwitcher.IsSupportedModel(mouseModel))
                    return ErrorResults.BadRequest($"不支持的鼠标型号：{mouseModel}（目前仅支持 {LogitechHidSwitcher.ModelMxMaster3}）");
                if (!LogitechHidSwitcher.IsSupportedModel(keyboardModel))
                    return ErrorResults.BadRequest($"不支持的键盘型号：{keyboardModel}（目前仅支持 {LogitechHidSwitcher.ModelMxKeys}）");
                var mappings = new Dictionary<string, Managers.Settings.InputSyncMapping>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in body.Mappings ?? new())
                {
                    var key = (kv.Key ?? "").Trim();
                    if (key.Length == 0 || kv.Value == null) continue;
                    var mc = Math.Clamp(kv.Value.MouseChannel, 0, 3);
                    var kc = Math.Clamp(kv.Value.KeyboardChannel, 0, 3);
                    if (mc == 0 && kc == 0) continue;
                    mappings[key] = new Managers.Settings.InputSyncMapping { MouseChannel = mc, KeyboardChannel = kc };
                }
                var snap = RuntimeConfigStore.Current();
                snap.InputSync = new RuntimeConfigSnapshot.InputSyncSection
                {
                    Enabled = body.Enabled,
                    MouseModel = mouseModel,
                    KeyboardModel = keyboardModel,
                    Mappings = mappings.ToDictionary(kv => kv.Key, kv => new RuntimeConfigSnapshot.InputSyncMappingSection
                    {
                        MouseChannel = kv.Value.MouseChannel,
                        KeyboardChannel = kv.Value.KeyboardChannel
                    }, StringComparer.OrdinalIgnoreCase)
                };
                RuntimeConfigStore.ApplyAndSave(snap);
                return Results.Json(new
                {
                    ok = true,
                    enabled = InputSyncSetting.Enabled,
                    mouseModel = InputSyncSetting.MouseModel,
                    keyboardModel = InputSyncSetting.KeyboardModel,
                    mappings = InputSyncSetting.Mappings.ToDictionary(kv => kv.Key, kv => new { mouseChannel = kv.Value.MouseChannel, keyboardChannel = kv.Value.KeyboardChannel })
                });
            }
            catch (Exception ex) { return ErrorResults.BadRequest(ex.Message); }
        })
        .WithName("SaveMonitorSyncConfig")
        .WithSummary("保存鼠标/键盘同步切换配置");

        // ── 测试功能：115 网盘（驱动本机运行中的 115Chrome）──
        // GET /api/d115/files?cid=0&limit=50   列出网盘文件（返回 115 原始 JSON）
        app.MapGet("/api/d115/files", async (string? cid, int? limit) =>
        {
            try
            {
                var svc = new D115Service();
                return Results.Text(await svc.ListFilesAsync(cid ?? "0", limit ?? 50));
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("ListD115Files")
        .WithSummary("列出 115 网盘文件（只读）")
        .WithDescription("读取登录 Cookie 后调用 webapi.115.com/files 返回 115 原始 JSON。cid=0 为根目录，limit 控制条数。");

        // GET /api/d115/search?kw=关键字&limit=500   在 115 网盘内按关键字搜索（跨全盘）
        app.MapGet("/api/d115/search", async (string kw, int? limit) =>
        {
            if (string.IsNullOrWhiteSpace(kw)) return Results.Json(new { ok = false, msg = "kw is required" });
            try
            {
                var svc = new D115Service();
                return Results.Text(await svc.SearchFilesAsync(kw, "0", limit ?? 500));
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("SearchD115Files")
        .WithSummary("在 115 网盘内按关键字搜索文件（测试功能）")
        .WithDescription("通过 CDP 驱动本机运行中的 115Chrome，读取登录 Cookie 后调用 webapi.115.com/files/search 全盘搜索。\n" +
                         "返回结构化结果：name 文件名、path 可读路径（含父目录层级）、type 类型、size 大小(字节)、sizeText 格式化大小、created/createdText 创建时间、modified/modifiedText 修改时间、id 文件id。\n" +
                         "kw 必填；limit 控制返回条数（默认 500）。注意：115 搜索接口按全盘索引，结果可能不含离线任务区。");

        // POST /api/d115/exists { codes: ["ABP-001", ...] }   批量判断哪些番号已存在于 115
        // 爬虫任务只读 Redis avfiles 索引（source=115，由 AvFileSyncService 后台定时扫描写入），
        // 不触发任何文件同步/实时搜索 115。
        app.MapPost("/api/d115/exists", async (HttpContext context, D115ExistsRequest req) =>
        {
            try
            {
                var index = context.RequestServices.GetService<AvFileIndexService>();
                if (index == null)
                    return Results.Json(new { ok = false, msg = "avfiles 索引服务未注册" });

                var existing = await index.FilterExistingAsync(req.Codes ?? new List<string>(), AvFileSources.D115);
                return Results.Json(new { ok = true, existing });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("CheckD115CodesExist")
        .WithSummary("批量判断一批 AV 番号是否已存在于 115 网盘")
        .WithDescription("只读 Redis avfiles 索引（source=115，由后台 AvFileSyncService 启动时 + 每 2 小时扫描写入），按规范化完整番号匹配；不实时请求 115，也不触发同步。返回请求中已存在的番号集合（保留传入写法）。");

        // GET /api/d115/session   读取当前缓存的 115 登录会话（过期/未获取则为空）
        app.MapGet("/api/d115/session", async () =>
        {
            var (cookie, ua, updatedAt) = await D115RedisSessionStore.ReadWithMetaAsync();
            return Results.Json(new { ok = true, cookie = cookie ?? "", userAgent = ua ?? "", updatedAt });
        })
        .WithName("GetD115Session")
        .WithSummary("读取缓存的 115 登录会话（测试功能）")
        .WithDescription("从共享 Redis 读回周期保鲜或手动保存的 d115:cookie / d115:useragent / d115:updated；过期或未获取则返回空。供 WinForms 面板与网页端观察。");

        // POST /api/d115/session { cookie, userAgent }  手动保存 / 清空
        app.MapPost("/api/d115/session", async (D115SessionSaveRequest req) =>
        {
            try
            {
                var ok = await D115RedisSessionStore.SaveManualAsync(req.Cookie, req.UserAgent);
                return Results.Json(new { ok });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("SaveD115Session")
        .WithSummary("手动保存 115 登录会话到 Redis（cookie+userAgent 均空 = 清空）")
        .WithDescription("可直接填写从 115 浏览器/Network 面板拿到的 Cookie 串与 UA 保存；两者均空则清空缓存。");

        // ── JavLibrary 本地 Chrome 会话同步 ──────────────────────────────────────
        // GET /api/javlibrary/session 只返回状态和长度，绝不返回 Cookie / UA 值。
        app.MapGet("/api/javlibrary/session", (HttpContext context) =>
        {
            var redis = context.RequestServices.GetRequiredService<RedisCacheService>();
            var s = redis.GetJavLibrarySessionInfo();
            return Results.Json(new
            {
                ok = true,
                hasCookie = s.HasCookie,
                hasUserAgent = s.HasUserAgent,
                cookieLength = s.CookieLength,
                userAgentLength = s.UserAgentLength,
                updatedAt = s.UpdatedAt,
                expiresAt = s.ExpiresAt,
                source = s.Source,
                ttlSeconds = s.TtlSeconds,
                needsRefresh = s.NeedsRefresh,
                refreshRequested = s.RefreshRequested
            });
        })
        .WithName("GetJavLibrarySession")
        .WithSummary("读取 JavLibrary Chrome 会话同步状态（不返回 Cookie 值）");

        // POST /api/javlibrary/session 由本地 Chrome 扩展上传 cf_clearance 与实际 User-Agent。
        app.MapPost("/api/javlibrary/session", (HttpContext context, JavLibrarySessionSaveRequest req) =>
        {
            try
            {
                var cookie = req.Cookie ?? "";
                var ua = req.UserAgent ?? "";
                if (cookie.Length > 32768 || ua.Length > 2048)
                    return Results.Json(new { ok = false, msg = "会话字段过长" }, statusCode: 400);
                if (!cookie.Contains("cf_clearance=", StringComparison.Ordinal))
                    return Results.Json(new { ok = false, msg = "Cookie 中没有 cf_clearance" }, statusCode: 400);
                if (string.IsNullOrWhiteSpace(ua))
                    return Results.Json(new { ok = false, msg = "User-Agent 不能为空" }, statusCode: 400);
                if (req.ExpiresAt.HasValue && req.ExpiresAt.Value <= DateTimeOffset.UtcNow)
                    return Results.Json(new { ok = false, msg = "cf_clearance 已过期，请先在 Chrome 中刷新 JavLibrary" }, statusCode: 400);

                var redis = context.RequestServices.GetRequiredService<RedisCacheService>();
                redis.SaveJavLibrarySession(cookie, ua, req.ExpiresAt, req.Source);
                var s = redis.GetJavLibrarySessionInfo();
                return Results.Json(new
                {
                    ok = true,
                    hasCookie = s.HasCookie,
                    expiresAt = s.ExpiresAt,
                    ttlSeconds = s.TtlSeconds,
                    message = "JavLibrary 会话已保存"
                });
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, msg = ex.Message }, statusCode: 400);
            }
        })
        .WithName("SaveJavLibrarySession")
        .WithSummary("保存本地 Chrome 扩展上传的 JavLibrary cf_clearance + User-Agent");

        app.MapDelete("/api/javlibrary/session", (HttpContext context) =>
        {
            var redis = context.RequestServices.GetRequiredService<RedisCacheService>();
            redis.ClearCache("javlibrary");
            return Results.Json(new { ok = true, message = "JavLibrary 会话已清空" });
        })
        .WithName("ClearJavLibrarySession")
        .WithSummary("清空 JavLibrary Redis 会话");

        // ── 115 浏览器扩展：提供本地扩展包/安装引导（帮助用户在 Chrome 上加载，自动上传登录态）──
        app.MapGet("/api/d115/extension/info", (HttpContext context) =>
        {
            var dir = FindD115ExtensionDir();
            var chrome = ResolveChromeForD115();
            var serverUrl = ResolvePublicPortalOrigin(context);
            return Results.Json(new
            {
                available = dir != null,
                path = dir ?? "",
                chromePath = chrome ?? "",
                extensionPageUrl = "chrome://extensions/",
                uploadEndpoint = "/api/d115/session",
                serverUrl,
                steps = new[]
                {
                    "下载扩展 zip（或点击「准备本地文件夹」解压到本机）",
                    "打开 Chrome → 扩展程序（chrome://extensions/），开启右上角「开发者模式」",
                    "点击「加载已解压的扩展程序」，选择解压后的 115-session-uploader 文件夹",
                    $"在扩展选项里核对服务器地址（默认 {serverUrl}，可改为本机实际地址/端口），点击「立即上传登录态」",
                    "保持 115 网页已登录；扩展每 30 分钟自动上传一次 Cookie 到 /api/d115/session，并在有批量离线任务时自动在 115 云下载页提交"
                }
            });
        })
        .WithName("GetD115ExtensionInfo")
        .WithSummary("115 上传扩展信息与安装步骤");

        app.MapGet("/api/d115/extension/zip", (HttpContext context) =>
        {
            var dir = FindD115ExtensionDir();
            if (dir == null)
                return Results.Json(new { error = "未找到 115 扩展目录（extensions/115-session-uploader）" }, statusCode: 404);
            try
            {
                var serverUrl = ResolvePublicPortalOrigin(context);
                using var ms = new MemoryStream();
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                        var entry = zip.CreateEntry("115-session-uploader/" + rel, CompressionLevel.Optimal);
                        using var es = entry.Open();
                        WritePersonalizedExtensionFile(file, es, serverUrl);
                    }
                }
                return Results.File(ms.ToArray(), "application/zip", "115-session-uploader.zip");
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("DownloadD115ExtensionZip")
        .WithSummary("下载 115 登录态上传扩展 zip（Chrome 解压后「加载已解压的扩展程序」）");

        app.MapPost("/api/d115/extension/prepare", (HttpContext context) =>
        {
            var dir = FindD115ExtensionDir();
            if (dir == null)
                return Results.Json(new { error = "未找到 115 扩展目录（extensions/115-session-uploader）" }, statusCode: 404);
            try
            {
                var serverUrl = ResolvePublicPortalOrigin(context);
                var target = Path.Combine(GetDataDirOrDefault(), "115-extension", "115-session-uploader");
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(dir, file);
                    var dest = Path.Combine(target, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var fs = File.Create(dest);
                    WritePersonalizedExtensionFile(file, fs, serverUrl);
                }
                return Results.Json(new { ok = true, path = target, serverUrl });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("PrepareD115ExtensionFolder")
        .WithSummary("把 115 扩展解压到本机数据目录并返回文件夹路径（供 Chrome「加载已解压的扩展程序」）");

        app.MapPost("/api/d115/extension/open-chrome-extensions", () =>
        {
            var chrome = ResolveChromeForD115();
            if (chrome == null)
                return Results.Json(new { ok = false, msg = "未找到 Chrome/Edge/Chromium，请先安装或配置 D115:ChromePath" });
            try
            {
                var psi = new ProcessStartInfo { FileName = chrome, UseShellExecute = false };
                psi.ArgumentList.Add("chrome://extensions/");
                Process.Start(psi);
                return Results.Json(new { ok = true, browser = chrome });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("OpenChromeExtensionsPage")
        .WithSummary("打开本机 Chrome 扩展程序页（chrome://extensions/）");

        // ── JavLibrary 本地 Chrome 会话扩展：配置中心提供 zip 下载/准备本地目录 ──
        app.MapGet("/api/javlibrary/extension/info", (HttpContext context) =>
        {
            var dir = FindJavLibraryExtensionDir();
            var serverUrl = ResolvePublicPortalOrigin(context);
            return Results.Json(new
            {
                available = dir != null,
                extensionName = "javlibrary-session-uploader",
                sessionEndpoint = "/api/javlibrary/session",
                serverUrl,
                steps = new[]
                {
                    "下载扩展 zip 并解压（或点击「准备本地文件夹」）",
                    "打开 Chrome 扩展程序页，开启右上角「开发者模式」",
                    "点击「加载已解压的扩展程序」，选择 javlibrary-session-uploader 文件夹",
                    $"扩展默认服务器地址为 {serverUrl}；如启用了访问令牌请填同一 X-Auth-Token",
                    "正常打开或使用 JavLibrary；扩展会监听 cf_clearance 变化并自动上传，也可在弹窗里立即同步或后台刷新"
                }
            });
        })
        .WithName("GetJavLibraryExtensionInfo")
        .WithSummary("JavLibrary 本地 Chrome 会话同步扩展信息与安装步骤");

        app.MapGet("/api/javlibrary/extension/zip", (HttpContext context) =>
        {
            var dir = FindJavLibraryExtensionDir();
            if (dir == null)
                return Results.Json(new { error = "未找到 JavLibrary 扩展目录（extensions/javlibrary-session-uploader）" }, statusCode: 404);
            try
            {
                var serverUrl = ResolvePublicPortalOrigin(context);
                using var ms = new MemoryStream();
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                        var entry = zip.CreateEntry("javlibrary-session-uploader/" + rel, CompressionLevel.Optimal);
                        using var es = entry.Open();
                        WritePersonalizedExtensionFile(file, es, serverUrl);
                    }
                }
                return Results.File(ms.ToArray(), "application/zip", "javlibrary-session-uploader.zip");
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("DownloadJavLibraryExtensionZip")
        .WithSummary("下载 JavLibrary 本地 Chrome 会话同步扩展 zip");

        app.MapPost("/api/javlibrary/extension/prepare", (HttpContext context) =>
        {
            var dir = FindJavLibraryExtensionDir();
            if (dir == null)
                return Results.Json(new { error = "未找到 JavLibrary 扩展目录（extensions/javlibrary-session-uploader）" }, statusCode: 404);
            try
            {
                var serverUrl = ResolvePublicPortalOrigin(context);
                var target = Path.Combine(GetDataDirOrDefault(), "javlibrary-extension", "javlibrary-session-uploader");
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(dir, file);
                    var dest = Path.Combine(target, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var fs = File.Create(dest);
                    WritePersonalizedExtensionFile(file, fs, serverUrl);
                }
                return Results.Json(new { ok = true, path = target, serverUrl });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("PrepareJavLibraryExtensionFolder")
        .WithSummary("把 JavLibrary 扩展解压到服务端数据目录并返回文件夹路径");

        // GET /api/d115/status   实时探测当前能否取得 115 会话（本地 CDP 或共享 Redis）
        app.MapGet("/api/d115/status", async () =>
        {
            try
            {
                var svc = new D115Service();
                return Results.Text(await svc.CheckSessionAsync());
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("CheckD115Session")
        .WithSummary("实时探测 115 会话可用性")
        .WithDescription("返回 { ok, cookieLength, userAgentLength } 或 { ok:false, msg }。与 /api/d115/session（读 Redis 缓存）不同，此端点会实际尝试本地 CDP 或共享 Redis 取会话。");

        // GET /api/d115/offline-tasks?cid=0&limit=50   列出 115 离线（云下载）任务
        app.MapGet("/api/d115/offline-tasks", async (string? cid, int? limit) =>
        {
            try
            {
                var svc = new D115Service();
                var raw = await svc.GetOfflineTasksAsync(cid ?? "0", limit ?? 50);
                // 与 files/search 一致：GetOfflineTasksAsync 已返回完整 JSON 字符串，直接原文返回，
                // 避免 DeserializeObject<object> 再经 System.Text.Json 序列化产生错乱结构。
                return Results.Text(raw);
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("GetD115OfflineTasks")
        .WithSummary("列出 115 离线（云下载）任务")
        .WithDescription("通过 CDP 读取登录 Cookie 后调用 clouddownload.115.com/web/?ac=task_lists（stat=0 全部状态）。返回结构化任务列表（name/type/size/status/percentDone/progress/pickCode/time/raw），字段不稳定时保留 raw 供排查。");

        // GET /api/d115/cloud-local?refresh=0   115 云下载任务 × 本地云下载目录（P:\Download\115 等）比对状态
        app.MapGet("/api/d115/cloud-local", async (bool? refresh, CancellationToken ct) =>
        {
            try
            {
                var res = await D115CloudLocalService.GetStatusAsync(refresh == true, ct);
                return Results.Json(res);
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("GetD115CloudLocalStatus")
        .WithSummary("115 云下载任务本地存在状态（服务端统一计算，server/client 共用）")
        .WithDescription("读取 115 网盘根目录「云下载」文件夹顶层条目（即 115 客户端云下载展示内容，缓存 5 分钟，refresh=true 强制刷新），与本地 115 下载目录（各驱动器 Download/115，可用环境变量 HOMEAV_D115_CLOUD_DIRS 追加）顶层条目（文件或文件夹）按名称/番号匹配，返回每个任务是否本地已有及匹配到的本地条目。");

        // POST /api/d115/cloud-local/delete { keys: [...], dryRun? }   删除本地已存在的对应云下载条目（需前端两次确认）
        app.MapPost("/api/d115/cloud-local/delete", async (HttpContext context, CancellationToken ct) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<D115CloudLocalDeleteRequest>(ct);
                var res = await D115CloudLocalService.DeleteAsync(body?.Keys, body?.DryRun == true, ct);
                return Results.Json(res);
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("DeleteD115CloudLocal")
        .WithSummary("删除选中的本地已有云下载文件/文件夹（仅限本地云下载目录顶层匹配条目）")
        .WithDescription("按条目 key 在服务端重新匹配本地条目并删除：文件同时删除同名 .115chrome_* 附属文件，文件夹递归删除；仅允许删除本地云下载目录（Download/115）顶层条目。dryRun=true 时只返回将删除的路径。");

        // ── 扩展诊断信息（角标扫描等，仅保存最近一条，TTL 1 天）──
        app.MapPost("/api/d115/diag", async (HttpContext context) =>
        {
            try
            {
                using var reader = new StreamReader(context.Request.Body);
                var raw = await reader.ReadToEndAsync();
                if (raw.Length > 8000) raw = raw[..8000];
                await new RedisClient().SetASync("d115:extension:diag", raw, 86400);
                return Results.Json(new { ok = true });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("ReportD115ExtensionDiag")
        .WithSummary("115 扩展上报诊断信息");

        app.MapGet("/api/d115/diag", async () =>
        {
            try
            {
                var raw = await new RedisClient().GetASync<string>("d115:extension:diag");
                return Results.Json(new { ok = true, raw = raw ?? "" });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("GetD115ExtensionDiag")
        .WithSummary("读取 115 扩展最近上报的诊断信息");

        // ── 115 离线下载批量队列（由 Chrome 扩展在已登录的 115 页面中执行）──
        app.MapPost("/api/d115/offline-add/enqueue", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<D115OfflineEnqueueRequest>();
                var urls = body?.Urls ?? new List<string>();
                var batch = await D115OfflineBatchQueue.EnqueueAsync(urls);
                var st = await D115OfflineBatchQueue.GetStatusAsync();
                return Results.Json(new { ok = true, batchId = batch.Id, count = batch.Urls.Count, urls = batch.Urls, pending = st.Pending });
            }
            catch (ArgumentException ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("EnqueueD115OfflineBatch")
        .WithSummary("批量入队 115 离线下载链接（一个请求 = 一个批次消息）");

        app.MapPost("/api/d115/offline-add/claim", async () =>
        {
            try
            {
                var batch = await D115OfflineBatchQueue.ClaimAsync();
                if (batch == null) return Results.Json(new { ok = true, batch = (object?)null });
                return Results.Json(new { ok = true, batch = new { id = batch.Id, urls = batch.Urls, createdAt = batch.CreatedAt, claimedAt = batch.ClaimedAt } });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("ClaimD115OfflineBatch")
        .WithSummary("扩展认领一个待处理的 115 离线下载批次（batch 包含多个链接）");

        app.MapPost("/api/d115/offline-add/result", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<D115OfflineResultRequest>();
                if (body == null || string.IsNullOrWhiteSpace(body.BatchId))
                    return Results.Json(new { ok = false, msg = "batchId is required" });
                var removed = await D115OfflineBatchQueue.CompleteAsync(body.BatchId, body.Ok, body.Msg ?? "", body.Added);
                return Results.Json(new { ok = true, removed });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("ReportD115OfflineBatchResult")
        .WithSummary("扩展回报 115 离线下载批次结果，并清理队列消息");

        app.MapGet("/api/d115/offline-add/status", async () =>
        {
            var st = await D115OfflineBatchQueue.GetStatusAsync();
            return Results.Json(new { ok = true, pending = st.Pending, processing = st.Processing, lastResult = st.LastResult });
        })
        .WithName("GetD115OfflineBatchStatus")
        .WithSummary("查询 115 离线下载批量队列状态与最近结果");

        app.MapPost("/api/d115/offline-add/clear", async () =>
        {
            await D115OfflineBatchQueue.ClearAsync();
            return Results.Json(new { ok = true });
        })
        .WithName("ClearD115OfflineBatches")
        .WithSummary("清空 115 离线下载待处理队列");

        // ── 跨主机共享输入框（115 下载页磁力链接复制用）──
        app.MapGet("/api/shared/clipboard", async () =>
        {
            try
            {
                var snap = await SharedClipboardStore.GetAsync();
                return Results.Json(new { ok = true, text = snap.Text, version = snap.Version, updatedAt = snap.UpdatedAt, updatedBy = snap.UpdatedBy });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("GetSharedClipboard")
        .WithSummary("读取跨主机共享输入框内容（115 下载页）");

        app.MapPut("/api/shared/clipboard", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<SharedClipboardPutRequest>();
                var snap = await SharedClipboardStore.SetAsync(body?.Text ?? "", body?.UpdatedBy ?? "");
                return Results.Json(new { ok = true, text = snap.Text, version = snap.Version, updatedAt = snap.UpdatedAt, updatedBy = snap.UpdatedBy });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("SetSharedClipboard")
        .WithSummary("写入跨主机共享输入框内容（整体覆盖，清空也会同步到其它端）");

        // 追加模式：保留已有内容，原内容与追加内容之间空一行（任务详情页「追加115」用）
        app.MapPost("/api/shared/clipboard/append", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<SharedClipboardPutRequest>();
                var text = body?.Text ?? "";
                if (string.IsNullOrWhiteSpace(text)) return Results.Json(new { ok = false, msg = "追加内容为空" });
                var snap = await SharedClipboardStore.AppendAsync(text, body?.UpdatedBy ?? "");
                return Results.Json(new { ok = true, text = snap.Text, version = snap.Version, updatedAt = snap.UpdatedAt, updatedBy = snap.UpdatedBy });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("AppendSharedClipboard")
        .WithSummary("追加内容到跨主机共享输入框（保留原内容，中间空一行）");

        // SSE 实时推送：客户端用 EventSource 订阅，任一端 PUT/append 后毫秒级收到新内容（每 15s 发心跳注释）
        app.MapGet("/api/shared/clipboard/stream", async (HttpContext context) =>
        {
            var ct = context.RequestAborted;
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            context.Response.ContentType = "text/event-stream; charset=utf-8";

            static string Payload(SharedClipboardStore.Snapshot s) => "data: " + JsonConvert.SerializeObject(new
            {
                ok = true,
                text = s.Text,
                version = s.Version,
                updatedAt = s.UpdatedAt,
                updatedBy = s.UpdatedBy
            }) + "\n\n";

            using var sub = SharedClipboardStore.Subscribe(out var reader);
            try
            {
                await context.Response.WriteAsync(Payload(await SharedClipboardStore.GetAsync()), ct);
                await context.Response.Body.FlushAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(15000);
                    try
                    {
                        var snap = await reader.ReadAsync(timeoutCts.Token);
                        await context.Response.WriteAsync(Payload(snap), ct);
                        await context.Response.Body.FlushAsync(ct);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // 心跳，防止空闲连接被中间层断开
                        await context.Response.WriteAsync(": ping\n\n", ct);
                        await context.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { /* 客户端断开 */ }
            catch (IOException) { /* 客户端断开 */ }
            return Results.Empty;
        })
        .WithName("StreamSharedClipboard")
        .WithSummary("SSE 实时推送跨主机共享输入框内容（EventSource 订阅）");

        // POST /api/d115/download-url { pickCode }   取文件下载直链，浏览器/下载器直接拉取
        app.MapPost("/api/d115/download-url", async (D115DownloadUrlRequest req) =>
        {
            try
            {
                var svc = new D115Service();
                var info = await svc.ResolveDownloadUrlAsync(req.PickCode ?? "");
                return Results.Json(new
                {
                    ok = info.Ok,
                    url = info.Url,
                    fileName = info.FileName,
                    size = info.Size,
                    msg = info.Msg,
                    errno = info.Errno,
                    raw = info.Raw
                });
            }
            catch (Exception ex) { return Results.Json(new { ok = false, msg = ex.Message }); }
        })
        .WithName("GetD115DownloadUrl")
        .WithSummary("取 115 文件下载直链")
        .WithDescription("用 webapi.115.com/files/download 换取文件直链（web 登录态 + UA，无签名端点，先 GET 后 POST 双保险）。返回 { ok, url, fileName, size, msg, errno }；url 可在浏览器/下载器直接拉取，下载落到发起请求的那台机器。");

        // ── List managed drives ──
        app.MapGet("/api/drives", () =>
        {
            var drives = new List<object>();
            foreach (var drive in ManagementSetting.ManagedDrives)
            {
                var removeFolder = Path.Combine(drive, FolderSetting.RemoveFolder);
                var exists = Directory.Exists(removeFolder);
                drives.Add(new
                {
                    path = drive,
                    removeFolder = removeFolder,
                    removeFolderExists = exists
                });
            }
            return Results.Json(drives);
        });

        // ── Browse folders (directory tree for folder picker) ──
        app.MapGet("/api/browse", HandleBrowse);

        // ── 本地同名封面（视频同目录同名 .jpg/.jpeg/.png）──
        app.MapGet("/api/local-cover", (string? file) =>
        {
            var coverPath = Utility.ResolveLocalCoverPath(file ?? "");
            if (coverPath == null) return Results.NotFound();
            var contentType = coverPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            return Results.File(coverPath, contentType);
        })
        .WithName("LocalCover")
        .WithSummary("读取视频同目录同名封面（jpg/jpeg/png），不存在返回 404");

        // ── Scan for small files in a folder ──
        app.MapPost("/api/remove-folder/scan", (Delegate)HandleRemoveFolderScan);

        // ── Execute remove-folder (move small files) ──
        app.MapPost("/api/remove-folder/execute", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var blocked = GuardPath(body.Path);
            if (blocked != null) return blocked;

            var opId = Guid.NewGuid().ToString("N")[..8];
            _operations[opId] = new OperationStatus { Type = "move", Status = "running" };

            try
            {
                var progress = new Progress<(int total, int current, string info)>(report =>
                {
                    _operations[opId].Total = report.total;
                    _operations[opId].Current = report.current;
                    _operations[opId].CurrentInfo = report.info;
                    _operations[opId].Logs.Add(report.info);
                });

                await FileManager.RemoveFolders(body.Path, ManagementSetting.RemoveFolderSizeGB, progress);

                _operations[opId].Status = "done";
                FileCacheInvalidator.NotifyServer("清理文件夹");
                return Results.Json(new { opId, status = "done" });
            }
            catch (Exception ex)
            {
                _operations[opId].Status = "error";
                _operations[opId].Error = ex.Message;
                _operations[opId].Logs.Add("❌ 错误: " + ex.Message);
                return ErrorResults.Internal(ex);
            }
        });

        // ── Rename (batch rename AV files by code, move to {drive}\Renamed) ──
        app.MapPost("/api/rename/execute", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var blocked = GuardPath(body.Path);
            if (blocked != null) return blocked;

            var (opId, response) = OperationRunner.StartBackground("rename", "",
                async op =>
                {
                    // remote 客户端可能把「本机浏览器选出的路径」发给服务器，而服务器视角不一定能解析 →
                    // 先校验路径归属，不在则直接报错，避免静默「找到 0 个文件」
                    if (!Directory.Exists(body.Path))
                    {
                        op.Status = "error";
                        op.Error = $@"服务器找不到该路径: {body.Path}";
                        op.Logs.Add($"❌ 服务器找不到该路径: {body.Path}");
                        op.Logs.Add("（remote 模式请填服务器视角的路径，客户端本机文件浏览器选出的盘符不一定被服务器解析）");
                        return;
                    }

                    var progress = new Progress<(int total, int current, string info)>(report =>
                    {
                        op.Total = report.total;
                        op.Current = report.current;
                        op.CurrentInfo = report.info;
                        op.Logs.Add(report.info);
                    });

                    await FileManager.RenameAvs(body.Path, progress);
                    FileCacheInvalidator.NotifyServer("批量重命名");
                    op.Logs.Add("✅ 重命名完成");
                });

            return response;
        });

        // ── Rename: 逐文件解析目标名（供 remote-客户端本机扫描时调用）。
        // 只凭「文件名里的番号 + 本机 DB/搜索」产出一个 RenameTarget，不访问文件本体。
        // 因此 remote 客户端可以把自己本机的路径字符串发来，拿到解析结果后在本机做移动。
        app.MapPost("/api/rename/resolve", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

            var target = await FileManager.ResolveRenameTargetAsync(body.Path);
            return Results.Json(target);
        });

        // ── Duplicate scan (find duplicate AV files in a folder, with pre-check) ──
        app.MapPost("/api/duplicate/scan", (Delegate)HandleDuplicateScan);

        // ── Duplicate clean (delete checked files, rename marked files) ──
        app.MapPost("/api/duplicate/clean", (Delegate)HandleDuplicateClean);

        // ── 去无字幕清理：同目录 -C 字幕版 + 普通版配对，清理普通版及其封面（移入 .trash）──
        app.MapPost("/api/duplicate/subtitle-scan", async (HttpContext context) =>
        {
            try
            {
                var body = await context.Request.ReadFromJsonAsync<SubtitleCleanupScanRequest>();
                var folders = new List<string>();
                if (!string.IsNullOrWhiteSpace(body?.Path)) folders.Add(body!.Path!.Trim());
                else if (body?.AllDrives == true) folders.AddRange(DriveConfigStore.GetScanFolders());
                if (folders.Count == 0) return ErrorResults.BadRequest("path 或 allDrives 必填");

                var groups = new List<object>();
                var allGroups = new List<Managers.SubtitleCleanupService.CleanupGroup>();
                foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(folder)) continue;
                    allGroups.AddRange(Managers.SubtitleCleanupService.Scan(folder));
                }
                int totalFiles = 0;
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
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        app.MapPost("/api/duplicate/subtitle-clean", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<SubtitleCleanupCleanRequest>();
            var groups = body?.Groups ?? new List<Managers.SubtitleCleanupService.CleanupGroup>();
            if (groups.Count == 0) return ErrorResults.BadRequest("No groups");
            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var (_, response) = OperationRunner.StartBackground("subtitle-clean", $"开始清理去无字幕文件（{groups.Count} 组）…", op =>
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
                FileCacheInvalidator.NotifyServer("去无字幕清理");
                return Task.CompletedTask;
            });
            return response;
        });

        // ── Global duplicate scan (all drives × keep/Renamed/fin) ──
        // 改异步 op 模式：立刻返回 opId，扫描在后台运行；客户端轮询 /api/operation/{opId}。
        // 原因：冷缓存同步扫描可超 100s，会被 PortalService 兜底 504；改成 async 后立刻 ack。
        app.MapPost("/api/duplicate/global-scan", (Delegate)HandleGlobalScan);

        // ── Manual rename: list files in a folder (top-level videos) ──
        app.MapPost("/api/manual-rename/list", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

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
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Manual rename: suggest code + candidates for a file ──
        app.MapPost("/api/manual-rename/match", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

            try
            {
                var (matchedCode, hasSubtitle) = await FileManager.GetPossibleNameWithInfo(body.Path);

                var videos = await FileManager.QueryVideosAsync(avId: matchedCode);
                if (videos == null || videos.Count == 0)
                {
                    videos = await FileManager.SearchJav(matchedCode);
                }

                var candidates = (videos ?? new List<VideoResult>())
                    .Where(v => !string.IsNullOrEmpty(v.Title))
                    .Select(v => (object)new
                    {
                        code = v.Code ?? "",
                        title = v.Title,
                        cover = v.PicUrl ?? v.CoverImage
                    }).ToList();

                return Results.Json(new { suggestedCode = matchedCode, hasSubtitle, candidates });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Manual rename: search candidates by query ──
        app.MapPost("/api/manual-rename/search", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<SearchQueryRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Query))
            {
                return ErrorResults.BadRequest("Query is required");
            }

            try
            {
                var videos = await FileManager.SearchJav(body.Query);
                var candidates = (videos ?? new List<VideoResult>())
                    .Where(v => !string.IsNullOrEmpty(v.Title))
                    .Select(v => (object)new
                    {
                        code = v.Code ?? "",
                        title = v.Title,
                        cover = v.PicUrl ?? v.CoverImage
                    }).ToList();

                return Results.Json(new { candidates });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Manual rename: execute move+rename ──
        app.MapPost("/api/manual-rename/execute", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<ManualRenameRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.MoveFile) || string.IsNullOrWhiteSpace(body.FinalName))
            {
                return ErrorResults.BadRequest("moveFile and finalName are required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var blocked = GuardPath(body.MoveFile);
            if (blocked != null) return blocked;

            try
            {
                var (ok, message) = FileManager.ExecuteManualRename(body.MoveFile, body.FinalName, body.Location);
                if (ok) FileCacheInvalidator.NotifyServer("手动重命名");
                return Results.Json(ok
                    ? new { success = true, target = message }
                    : new { success = false, error = message });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── ChooseKeep: recursively list all video files in a folder ──
        app.MapPost("/api/choosekeep/load", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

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
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── ChooseKeep: enrich a page of files with cover/title/code ──
        app.MapPost("/api/choosekeep/page", (Delegate)HandleChooseKeepPage);

        // ── ChooseKeep: delete the given files from disk ──
        app.MapPost("/api/choosekeep/delete", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<ChooseKeepDeleteRequest>();
            if (body == null || body.Files == null || body.Files.Count == 0)
            {
                return ErrorResults.BadRequest("No files");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            // 整批做路径白名单校验：任一文件不在受管盘内，整请求拒绝，避免部分删除。
            foreach (var p in body.Files.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                var blocked = GuardPath(p);
                if (blocked != null) return blocked;
            }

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
                catch (Exception ex)
                {
                    failed.Add($"{path}: {ex.Message}");
                }
            }

            var deletedPaths = body.Files.Where(p => !string.IsNullOrWhiteSpace(p) && !failed.Any(x => x.StartsWith(p + ":"))).ToList();
            if (deletedCount > 0) FileCacheInvalidator.NotifyFilesRemoved(deletedPaths);
            return Results.Json(new
            {
                deletedCount,
                deletedSize,
                deletedSizeFormatted = Utility.GetAutoSizeString(deletedSize, 1),
                failed
            });
        });

        // ── Play local files with PotPlayer (server-side, equals WinForms space key) ──
        app.MapPost("/api/play", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlayRequest>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0)
            {
                return ErrorResults.BadRequest("No files");
            }

            foreach (var f in files)
            {
                var blocked = GuardPath(f);
                if (blocked != null) return blocked;
            }

            try
            {
                var played = FileManager.PlayWithPotPlayer(files);
                return Results.Json(new { played, count = files.Count });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── PlayRecent: list video files in a folder (sorted by last write desc) ──
        app.MapPost("/api/playrecent/list", (Delegate)HandlePlayRecentList);

        // ── PlayRecent: move selected files to a destination folder ──
        app.MapPost("/api/playrecent/move", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlayRecentMoveRequest>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0 || string.IsNullOrWhiteSpace(body?.Dest))
            {
                return ErrorResults.BadRequest("files and dest are required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            // 目标目录必须在受管盘内，防止把文件批量移出受管区覆盖任意位置
            var destBlocked = GuardPath(body.Dest);
            if (destBlocked != null) return destBlocked;
            foreach (var f in files)
            {
                var blocked = GuardPath(f);
                if (blocked != null) return blocked;
            }

            int moved = 0;
            var failed = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var result = Utility.MoveFileIfExistsAddNumber(f, body.Dest);
                    if (result.Contains("Exception", StringComparison.OrdinalIgnoreCase) || result.Contains("System.", StringComparison.OrdinalIgnoreCase))
                    {
                        failed.Add($"{f}: {result}");
                    }
                    else
                    {
                        moved++;
                    }
                }
                catch (Exception ex)
                {
                    failed.Add($"{f}: {ex.Message}");
                }
            }

            if (moved > 0) FileCacheInvalidator.NotifyServer("最近播放移动");
            return Results.Json(new { moved, failed });
        });

        // ── PlayRecent: delete selected files from disk ──
        app.MapPost("/api/playrecent/delete", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlayRecentDeleteRequest>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0)
            {
                return ErrorResults.BadRequest("No files");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            foreach (var f in files)
            {
                var blocked = GuardPath(f);
                if (blocked != null) return blocked;
            }

            int deleted = 0;
            var deletedPaths = new List<string>();
            var failed = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Exists)
                    {
                        fi.Delete();
                        deleted++;
                        deletedPaths.Add(f);
                    }
                }
                catch (Exception ex)
                {
                    failed.Add($"{f}: {ex.Message}");
                }
            }

            if (deletedPaths.Count > 0) FileCacheInvalidator.NotifyFilesRemoved(deletedPaths);
            return Results.Json(new { deleted, failed });
        });

        // ── PlayRecent: 播放后立即累加播放次数（返回每个文件的最新次数）──
        app.MapPost("/api/playrecent/played", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlayRecentPlayedRequest>();
            var files = (body?.Files ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0) return Results.Json(new { success = true, counts = new Dictionary<string, int>() });
            try
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    var name = Path.GetFileName(f);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    counts[f] = await FileManager.SetPlayHistory(name);
                }
                return Results.Json(new { success = true, counts });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        });

        // ── PlayRecent: reset play history (Backspace in WinForms) ──
        app.MapPost("/api/playrecent/reset", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlayRecentResetRequest>();
            var names = (body?.Files ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(Path.GetFileName)
                .ToList();
            if (names.Count == 0)
            {
                return ErrorResults.BadRequest("No files");
            }

            try
            {
                var ok = await FileManager.ResetPlayHistory(names);
                return Results.Json(new { success = ok });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── PlayTab: load card library (files matched with DB metadata) ──
        // 改异步 op 模式：冷启动时 GetPlayTabFiles + GetAllDatabaseVideosAsync 一起跑会超过 100s
        // （被 PortalService 兜底 504/500），立刻返回 opId 后台跑，客户端轮询。
        app.MapPost("/api/playtab/load", (Delegate)HandlePlayTabLoad);

        // ── 本地报表：Redis avfiles（everything 来源）+ DB 元数据聚合（后台 op 生成） ──
        app.MapPost("/api/report/library", (Delegate)HandleReportLibrary);

        // ── 115 网盘报表：Redis avfiles（115 来源）+ DB 元数据聚合（后台 op 生成） ──
        app.MapPost("/api/report/115", (Delegate)HandleReport115);

        // ── 全库备份：导出全部表结构与数据 → ~/HomeAvServer/Backups（保留 8 份） ──
        // launchd 每周日 21:00 调 curl 触发（经已运行且可访问 DB 的 headless 进程执行）。
        app.MapPost("/api/db-backup/run", async (HttpContext context) =>
        {
            if (!await _dbBackupLock.WaitAsync(0))
                return Results.Json(new { ok = false, msg = "备份正在进行中" }, statusCode: StatusCodes.Status409Conflict);
            // 备份目录：优先请求参数（立即备份时用户选择的文件夹），未传时使用默认 OneDrive/Backups/HomeAvServer
            string? requestedDir = context.Request.Query["dir"].ToString();
            if (string.IsNullOrWhiteSpace(requestedDir) && context.Request.HasJsonContentType())
            {
                try
                {
                    var payload = await context.Request.ReadFromJsonAsync<DbBackupRunRequest>();
                    requestedDir = payload?.Directory ?? payload?.Dir;
                }
                catch { /* 忽略无效请求体 */ }
            }
            var outputDir = string.IsNullOrWhiteSpace(requestedDir)
                ? DbBackupService.DefaultOutputDir
                : ExpandUserPath(requestedDir.Trim());
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("DbBackup");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await DbBackupService.RunAsync(
                    CrawlerSetting.DbConnectionString,
                    CrawlerSetting.DbDatabase,
                    outputDir,
                    8,
                    msg => logger?.LogInformation("[db-backup] {Msg}", msg));
                return Results.Json(new
                {
                    ok = true,
                    file = result.FilePath,
                    sizeBytes = result.FileSizeBytes,
                    tables = result.Manifest.TableCount,
                    totalRows = result.Manifest.TotalRows,
                    elapsedMs = sw.ElapsedMilliseconds,
                    deletedOldFiles = result.DeletedOldFiles
                });
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "db-backup failed");
                return Results.Json(new { ok = false, msg = ex.Message, elapsedMs = sw.ElapsedMilliseconds }, statusCode: 500);
            }
            finally
            {
                _dbBackupLock.Release();
            }
        })
        .WithName("RunDbBackup")
        .WithSummary("立即执行一次全库备份")
        .WithDescription("导出 PostgreSQL 全部表结构与数据 → OneDrive/Backups/HomeAvServer（无 OneDrive 时 ~/HomeAvServer/Backups），保留最近 8 份；返回生成文件路径与大小。");

        // GET /api/db-backup/list  列出备份目录中的 *.zip（文件名/大小/修改时间/manifest 摘要）
        app.MapGet("/api/db-backup/list", () =>
        {
            var dir = DbBackupService.DefaultOutputDir;
            var files = new List<object>();
            try
            {
                if (Directory.Exists(dir))
                {
                    foreach (var fi in new DirectoryInfo(dir).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTimeUtc))
                    {
                        string? generatedAt = null;
                        int? tableCount = null;
                        long? totalRows = null;
                        try
                        {
                            using var zip = ZipFile.OpenRead(fi.FullName);
                            var entry = zip.GetEntry("manifest.json");
                            if (entry != null)
                            {
                                using var ms = new MemoryStream();
                                using (var es = entry.Open()) es.CopyTo(ms);
                                ms.Position = 0;
                                var m = System.Text.Json.JsonSerializer.Deserialize<DbBackupService.BackupManifest>(ms, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                if (m != null)
                                {
                                    generatedAt = m.GeneratedAt;
                                    tableCount = m.TableCount;
                                    totalRows = m.TotalRows;
                                }
                            }
                        }
                        catch { /* manifest 读取失败不影响列表 */ }
                        files.Add(new
                        {
                            name = fi.Name,
                            path = fi.FullName,
                            sizeBytes = fi.Length,
                            modifiedAt = fi.LastWriteTime,
                            generatedAt,
                            tableCount,
                            totalRows
                        });
                    }
                }
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
            return Results.Json(new { dir, files, keepCount = 8 });
        })
        .WithName("ListDbBackups")
        .WithSummary("列出数据库备份 zip（OneDrive/Backups/HomeAvServer）");

        // ── 初始化向导：状态检查 + 从备份 zip 导入数据库 ──
        app.MapGet("/api/setup/status", async () =>
        {
            var dbHost = CrawlerSetting.DbHost;
            var dbPort = CrawlerSetting.DbPort;
            var database = CrawlerSetting.DbDatabase;
            bool connected = false;
            string? dbError = null;
            long tableCount = 0;
            long videoCount = 0;
            bool hasAnyRows = false;
            try
            {
                var cs = CrawlerSetting.DbConnectionString;
                if (string.IsNullOrWhiteSpace(cs))
                    throw new InvalidOperationException("数据库未配置（Crawler:DbHost 为空）");
                await using var conn = new NpgsqlConnection(cs);
                await conn.OpenAsync();
                connected = true;
                var tables = new List<string>();
                await using (var cmd = new NpgsqlCommand(
                    "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' ORDER BY table_name", conn))
                await using (var r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync()) tables.Add(r.GetString(0));
                }
                tableCount = tables.Count;
                if (tables.Contains("videos"))
                {
                    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM public.videos", conn);
                    videoCount = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
                    hasAnyRows = videoCount > 0;
                }
                if (!hasAnyRows)
                {
                    foreach (var t in tables)
                    {
                        var quoted = "\"" + t.Replace("\"", "\"\"") + "\"";
                        await using var cmd = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM public.{quoted} LIMIT 1)", conn);
                        if (Convert.ToBoolean(await cmd.ExecuteScalarAsync() ?? false)) { hasAnyRows = true; break; }
                    }
                }
            }
            catch (Exception ex)
            {
                dbError = ex.Message;
            }

            var envDir = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
            var configDir = string.IsNullOrWhiteSpace(envDir) ? AppContext.BaseDirectory : envDir;
            var envData = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
            return Results.Json(new
            {
                dbConnected = connected,
                dbError,
                dbHost,
                dbPort,
                database,
                tableCount,
                videoCount,
                hasData = hasAnyRows,
                configDir,
                dataDir = string.IsNullOrWhiteSpace(envData) ? configDir : envData,
                backupDir = DbBackupService.DefaultOutputDir,
                authRequired = !string.IsNullOrEmpty(AvPlayerSetting.AuthToken),
                engine = "HomeAvServerHeadless"
            });
        })
        .WithName("GetSetupStatus")
        .WithSummary("初始化向导状态：数据库连通性、表数量、影片数量、配置/备份目录");

        app.MapPost("/api/setup/restore", async (HttpContext context) =>
        {
            string? zipPath = null;
            bool uploadedTemp = false;
            bool replace = false;
            try
            {
                if (context.Request.HasFormContentType)
                {
                    var form = await context.Request.ReadFormAsync();
                    replace = string.Equals(form["replace"].ToString(), "true", StringComparison.OrdinalIgnoreCase)
                              || form["replace"].ToString() == "1";
                    var file = form.Files.FirstOrDefault();
                    if (file == null || file.Length == 0)
                        return ErrorResults.BadRequest("缺少备份 zip 文件");
                    if (file.Length > 2L * 1024 * 1024 * 1024)
                        return ErrorResults.BadRequest("备份文件过大（上限 2GB）");
                    var envDir = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
                    var uploadDir = Path.Combine(string.IsNullOrWhiteSpace(envDir) ? AppContext.BaseDirectory : envDir, "uploads");
                    Directory.CreateDirectory(uploadDir);
                    var safeName = Path.GetFileName(file.FileName ?? "backup.zip");
                    zipPath = Path.Combine(uploadDir, $"restore-{DateTime.Now:yyyyMMdd_HHmmss}-{Guid.NewGuid().ToString("N")[..6]}-{safeName}");
                    await using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                    {
                        await file.CopyToAsync(fs);
                    }
                    uploadedTemp = true;
                }
                else
                {
                    var req = await context.Request.ReadFromJsonAsync<DbRestoreRequest>();
                    zipPath = req?.Path;
                    replace = req?.Replace ?? false;
                }

                if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                    return ErrorResults.BadRequest("备份文件不存在");

                if (string.IsNullOrWhiteSpace(CrawlerSetting.DbHost) || string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString))
                    return ErrorResults.BadRequest("数据库未配置（Crawler:DbHost 为空）");

                if (Interlocked.CompareExchange(ref _dbRestoreRunning, 1, 0) != 0)
                    return Results.Json(new { ok = false, error = "已有数据库导入任务在运行中" }, statusCode: StatusCodes.Status409Conflict);

                var replaceFlag = replace;
                var restorePath = zipPath;
                var isTemp = uploadedTemp;
                var (opId, _) = OperationRunner.StartBackground("db-restore", "开始导入数据库备份…", async op =>
                {
                    try
                    {
                        var result = await DbRestoreService.RunAsync(
                            CrawlerSetting.DbConnectionString,
                            CrawlerSetting.DbDatabase,
                            restorePath,
                            replaceFlag,
                            msg => op.Logs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}"));
                        op.Result = new
                        {
                            result.TableCount,
                            result.TotalRows,
                            result.CopyBlocks,
                            result.ElapsedMs,
                            backup = Path.GetFileName(restorePath)
                        };
                        op.CurrentInfo = $"导入完成：{result.CopyBlocks} 个数据块 / {result.TotalRows} 行";
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _dbRestoreRunning, 0);
                        if (isTemp)
                        {
                            try { if (File.Exists(restorePath)) File.Delete(restorePath); } catch { }
                        }
                    }
                });

                return Results.Json(new { ok = true, opId });
            }
            catch (Exception ex)
            {
                if (uploadedTemp && zipPath != null)
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                }
                return ErrorResults.BadRequest(ex.Message);
            }
        })
        .WithName("RestoreDatabaseBackup")
        .WithSummary("从备份 zip 导入数据库（multipart 上传 file，或 JSON path）；返回 opId 供轮询进度")
        .WithDescription("支持 DbBackupService 生成的 zip（backup.sql + manifest.json）。目标库已有数据时需传 replace=true（会先重置 public schema）。");

        // ── PlayTab: delete a local file ──
        app.MapPost("/api/playtab/delete", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FileRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.File))
            {
                return ErrorResults.BadRequest("file is required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var blocked = GuardPath(body.File);
            if (blocked != null) return blocked;

            try
            {
                if (File.Exists(body.File))
                {
                    File.Delete(body.File);
                    FileCacheInvalidator.NotifyFilesRemoved(new[] { body.File });
                    return Results.Json(new { success = true });
                }
                return Results.Json(new { success = false, error = "文件不存在" });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── PlayTab: refresh cover from JavBus by code derived from filename ──
        app.MapPost("/api/playtab/refresh-cover", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FileRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.File))
            {
                return ErrorResults.BadRequest("file is required");
            }

            var name = Path.GetFileNameWithoutExtension(body.File);
            var code = Utility.AvCodeRegex.Match(name).Value.ToUpperInvariant();
            if (string.IsNullOrEmpty(code))
            {
                return ErrorResults.BadRequest("无法识别番号，无法刷新封面");
            }

            try
            {
                var newCover = await FileManager.RefreshCoverFromJavBusAsync(new VideoResult { Code = code });
                return Results.Json(new { cover = newCover });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── PlayTab: build an exact .m3u playlist of the selected files for the local player ──
        // IINA / PotPlayer 打开单个文件默认会把同目录所有视频自动加进播放列表（playlistAutoAdd），
        // 但对 .m3u 是例外——播放列表精确等于清单内容。多选（或单文件）播放时前端把文件列表发来，
        // 后端按客户端 OS 生成条目：
        //   - mac：条目 = 服务器本地路径，写成本地临时 .m3u，前端 iina:// 打开文件本身；
        //   - win：条目 = 反解后的 Windows 盘符路径（G:\Keep\file.mp4，Windows 机器上的 PotPlayer
        //     才能访问），内容存内存并经 HTTP 提供（Mac 上的临时文件在 Windows 机器不可达）。
        app.MapPost("/api/playtab/playlist", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PlaylistRequest>();
            var files = (body?.Files ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct()
                .ToList();
            if (files.Count == 0)
            {
                return ErrorResults.BadRequest("files are required");
            }

            try
            {
                var forWindows = string.Equals(body?.Os, "win", StringComparison.OrdinalIgnoreCase);
                // Windows 端 PotPlayer 实测：对「http 清单里的本地盘符路径（G:\Keep\...）」不认，
                // 对 http 流地址可靠（potplayer://http://.../x.m3u → 逐条拉 http 流可播，Test B 验证）。
                // 且必须直连 Management 端口（3200）：经门户代理（3000）的大文件流是 chunked、无
                // Content-Length，PotPlayer 不认；Kestrel 直连才有 Content-Length（Test B 走 3100 直连可播）。
                // 因此 Windows 条目 = http://<主机名>:3200/api/playtab/stream?file=<服务器本地路径>，
                // 文件名不进 m3u（只进 query 且 URL 编码），彻底避开盘符路径解析。
                // 每条流地址前加 #EXTINF 标题：PotPlayer 拿 URL 末段当显示名（否则全部显示 "stream"），
                // 带标题才能在播放列表里看到真实文件名。标题 = 文件路径的文件名（兼容 / 与 \ 分隔）。
                var m3uHost = context.Request.Host.Value;
                List<string> entries;
                if (forWindows)
                {
                    entries = files.Select(f =>
                    {
                        var idx = Math.Max(f.LastIndexOf('/'), f.LastIndexOf('\\'));
                        var title = idx < 0 ? f : f.Substring(idx + 1);
                        return $"#EXTINF:-1,{title}\nhttp://{m3uHost}/api/playtab/stream?file={Uri.EscapeDataString(f)}";
                    }).ToList();
                }
                else
                {
                    entries = files;
                }
                // #EXTM3U UTF8 标记：mac 本地临时 .m3u 条目是服务器本地路径，常含日/中文。
                // 不标 UTF8 时播放器按系统 GBK 代码页解析，名字看着对但字节不对 → 报「文件可能不存在」。
                var content = "#EXTM3U UTF8\n" + string.Join("\n", entries) + "\n";

                if (forWindows)
                {
                    PrunePlaylists();
                    var id = Guid.NewGuid().ToString("N");
                    _playlists[id] = new PlaylistEntry { Content = content };
                    return Results.Json(new
                    {
                        playlistId = id,
                        mountRoot = ManagementSetting.MountRoot,
                        // 直连 Management 端口拉取 m3u（不经门户代理），与清单内流地址同源同端口。
                        m3uBaseUrl = $"{context.Request.Scheme}://{m3uHost}"
                    });
                }

                var filePath = Path.Combine(Path.GetTempPath(), $"iina-playlist-{Guid.NewGuid():N}.m3u");
                await File.WriteAllTextAsync(filePath, content);
                return Results.Json(new { playlistPath = filePath });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // Windows 端 PotPlayer 经 HTTP 拉取刚才生成的播放列表内容（3000 门户已把 /api/* 反代到 3200）。
        app.MapGet("/api/playtab/playlist/{id}.m3u", (string id) =>
        {
            if (_playlists.TryGetValue(id, out var entry))
            {
                return Results.Text(entry.Content, "audio/x-mpegurl; charset=utf-8");
            }
            return Results.NotFound();
        });

        // Windows 端 PotPlayer 播放清单条目的流式回源：按服务器本地路径读文件（Mac 上经 SMB 可读）。
        // 与 AvPlayer /stream/{id} 一致用 Results.File + range（浏览器/PotPlayer 拖动进度条走 206）。
        app.MapGet("/api/playtab/stream", (HttpContext context, string? file) =>
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                return ErrorResults.BadRequest("file is required");
            }

            // 文件读取接口也只允许受管盘内路径：杜绝把服务器任意文件（如 /etc/passwd）经此流出来
            var blocked = GuardPath(file);
            if (blocked != null) return blocked;

            string path;
            try
            {
                path = Path.GetFullPath(file);
            }
            catch
            {
                return ErrorResults.BadRequest("invalid path");
            }
            if (!File.Exists(path))
            {
                return Results.NotFound();
            }
            if (!_contentTypeProvider.TryGetContentType(path, out var contentType))
            {
                contentType = "application/octet-stream";
            }
            return Results.File(path, contentType, enableRangeProcessing: true);
        });

        // ── CodePlay: find local files matching codes (no side effects) ──
        // 改用 EverythingService 索引查询：原实现每次都遍历所有 drive × folder 重扫 SMB，
        // 10+ 盘时可超 30s；Everything 一次查询 ms 级返回。
        app.MapPost("/api/codeplay/find", (Delegate)HandleCodePlayFind);

        // ── DB: search database videos by code/prefix ──
        app.MapPost("/api/db/search", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<DbSearchRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Keyword))
            {
                return ErrorResults.BadRequest("keyword is required");
            }

            try
            {
                var results = await FileManager.SearchDatabaseVideosAsync(body.Keyword);
                var sorted = results.OrderBy(v => v.Code ?? "").ToList();
                return Results.Json(new { keyword = body.Keyword, total = sorted.Count, videos = sorted.Select(ProjectVideo).ToList() });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── DB: refresh a video's cover from JavBus ──
        app.MapPost("/api/db/refresh-cover", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<RefreshCoverRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Code))
            {
                return ErrorResults.BadRequest("code is required");
            }

            try
            {
                var video = new VideoResult
                {
                    Code = body.Code,
                    Title = body.Title ?? "",
                    Url = body.Url ?? "",
                    CoverImage = body.CoverImage ?? "",
                    Uuid = body.Uuid ?? "",
                    Infos = body.Infos ?? "",
                    Site = body.Site,
                    ReleaseDate = body.ReleaseDate,
                    FileNameWithoutExtension = body.FileNameWithoutExtension ?? ""
                };
                var newCover = await FileManager.RefreshCoverFromJavBusAsync(video);
                return Results.Json(new { cover = newCover });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── OpenClash: list switchable proxy groups ──
        app.MapGet("/api/openclash/proxies", HandleOpenClashProxies);

        // ── OpenClash: switch a group to a node ──
        app.MapPost("/api/openclash/switch", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<OpenClashSwitchRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Group) || string.IsNullOrWhiteSpace(body.Node))
            {
                return ErrorResults.BadRequest("group and node are required");
            }

            var success = await OpenClashManager.SwitchProxyAsync(body.Group, body.Node);
            return Results.Json(new { success });
        });

        // ── OpenClash: test a node's latency ──
        app.MapPost("/api/openclash/delay", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<OpenClashDelayRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Node))
            {
                return ErrorResults.BadRequest("node is required");
            }

            var delay = await OpenClashManager.TestDelayAsync(body.Node);
            return Results.Json(new { delay });
        });

        // ── OpenClash: one-click toggle DIRECT / fastest route on the main group ──
        app.MapPost("/api/openclash/toggle-direct", async () =>
        {
            try
            {
                var groupName = AppSetting.OpenClashGroupName;
                var proxies = await OpenClashManager.GetProxiesAsync();
                if (!proxies.TryGetValue(groupName, out var group))
                {
                    return Results.Json(new { success = false, error = $"未找到分组 {groupName}" });
                }

                var (directNode, fastNode) = OpenClashManager.ResolveDirectAndFastNodes(group);

                var isDirect = group.Now == directNode;
                var target = isDirect ? fastNode : directNode;
                if (string.IsNullOrEmpty(target))
                {
                    return Results.Json(new { success = false, error = "无法确定切换目标节点" });
                }

                var success = await OpenClashManager.SwitchProxyAsync(groupName, target);
                return Results.Json(new { success, now = target });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Duplicate: generate auto-combine (.txt) files from checked groups ──
        app.MapPost("/api/duplicate/generate", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<DuplicateGenerateRequest>();
            var groups = (body?.Groups ?? new List<DuplicateGenerateGroup>())
                .Where(g => !string.IsNullOrWhiteSpace(g.Code) && g.Files is { Count: > 0 })
                .ToList();
            if (groups.Count == 0)
            {
                return ErrorResults.BadRequest("No groups");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            try
            {
                var data = groups.ToDictionary(
                    g => g.Code,
                    g => g.Files.Where(f => !string.IsNullOrWhiteSpace(f)).ToList());

                var ret = FileManager.RealGenerateAutoCombineFile(data, FolderSetting.MergeFile);
                if (string.IsNullOrEmpty(ret)) FileCacheInvalidator.NotifyServer("生成合并文件");
                return Results.Json(new { success = string.IsNullOrEmpty(ret), error = ret });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Manual rename: fix missing code prefixes (补番号, long-running op) ──
        app.MapPost("/api/manual-rename/fixcode", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PathRequest>();
            if (body == null || string.IsNullOrWhiteSpace(body.Path))
            {
                return ErrorResults.BadRequest("Path is required");
            }

            var fcBlocked = GuardFileControl();
            if (fcBlocked != null) return fcBlocked;

            var (opId, response) = OperationRunner.StartBackground("fixcode", "",
                async op =>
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
                });

            return response;
        });

        // ── Duplicate: generate ffmpeg thumbnails for a group of files ──
        app.MapPost("/api/thumbnail", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<ThumbnailRequest>();
            var files = (body?.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (files.Count == 0)
            {
                return ErrorResults.BadRequest("No files");
            }

            try
            {
                var items = new List<object>();
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file);
                    var thumbs = await Utility.GetThumbnails(
                        file, FolderSetting.FfmpegLocation, FolderSetting.ThumbnailLocation,
                        name, 5, false);

                    items.Add(new
                    {
                        file,
                        name,
                        thumbs = thumbs.Select(t => "/thumbs/" + Uri.EscapeDataString(name) + "/" + Path.GetFileName(t)).ToList()
                    });
                }

                return Results.Json(new { items });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Cover hotlink proxy ──
        app.MapGet("/api/image", async (HttpContext context) =>
        {
            var url = context.Request.Query["url"].ToString();
            if (string.IsNullOrWhiteSpace(url))
            {
                return ErrorResults.BadRequest("url is required");
            }

            try
            {
                var referer = "";
                try
                {
                    var uri = new Uri(url);
                    referer = $"{uri.Scheme}://{uri.Host}/";
                }
                catch { /* 无法解析 URL 时忽略 Referer */ }

                var cached = await CoverImageCache.GetAsync(url, referer, context.RequestAborted);
                if (cached == null)
                    return Results.Json(new { error = "upstream image fetch failed" }, statusCode: 502);
                return Results.Bytes(cached.Value.Bytes, cached.Value.ContentType);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── Get operation status ──
        app.MapGet("/api/operation/{opId}", (string opId) =>
        {
            if (_operations.TryGetValue(opId, out var status))
            {
                return Results.Json(status);
            }
            return Results.Json(new { error = "Operation not found" }, statusCode: 404);
        });

        // ── List recent operations ──
        // 每项带 opId，供前端刷新后找回正在运行/最近的任务（如字幕生成）。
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

        // ── 补封面：keep/fin 下缺封面的 AV → 按番号查 DB 封面 → 下载为同名 .jpg ──
        // 进度经 GET /api/operation/{opId} 轮询（total=缺封面视频数，current=已处理数）。
        app.MapPost("/api/cover-sync/start", async (CancellationToken ct) =>
        {
            // 补封面扫描 keep/fin（通常经 SMB 挂载在 Windows 主机）：主机离线时立即提示，避免长时间等待
            var offline = await PowerControlService.GetOfflineHostStatusAsync(ct);
            if (offline != null)
                return ErrorResults.BadRequest($"{PowerControlService.DescribeOffline(offline)}，无法扫描 keep/fin 补封面；请先唤醒主机（仪表盘 → 远程电源）");
            if (Interlocked.CompareExchange(ref _coverSyncRunning, 1, 0) != 0)
                return Results.Json(new { ok = false, msg = "已有补封面任务在运行中" }, statusCode: 409);

            var cts = new CancellationTokenSource();
            _coverSyncCts = cts;
            var (opId, _) = OperationRunner.StartBackground("cover-sync", "开始扫描 keep/fin 中缺封面的 AV…", async op =>
            {
                try
                {
                    await CoverSyncRunner.RunAsync(op, cts.Token);
                }
                finally
                {
                    FileCacheInvalidator.NotifyServer("补封面");
                    Interlocked.Exchange(ref _coverSyncRunning, 0);
                    _coverSyncCts = null;
                    cts.Dispose();
                }
            });
            return Results.Json(new { ok = true, opId });
        })
        .WithName("StartCoverSync")
        .WithSummary("补封面：为 keep/fin 下缺封面的 AV 下载 DB 封面为同名 .jpg");

        app.MapPost("/api/cover-sync/stop", () =>
        {
            _coverSyncCts?.Cancel();
            return Results.Json(new { ok = true });
        })
        .WithName("StopCoverSync")
        .WithSummary("停止正在运行的补封面任务");

        // ── 字幕生成队列：一次只执行 1 个，其余排队；支持重排队列顺序 / 移除排队任务 ──
        app.MapPost("/api/subtitle/generate", (SubtitleRequest? req) =>
        {
            var videoPath = ResolveSubtitleServerPath((req?.Path ?? req?.VideoPath ?? "").Trim());
            if (videoPath.Length == 0)
                return ErrorResults.BadRequest("缺少视频路径（body: {\"path\":\"/挂载/xx.mp4\"}）");
            if (!File.Exists(videoPath))
                return ErrorResults.BadRequest($"视频不存在: {videoPath}");
            var engaged = string.IsNullOrWhiteSpace(req?.Engine) ? "whisperjav" : req!.Engine!;
            var (taskId, fileName, taskOpId, queued, position, duplicate) = SubtitleQueue.Enqueue(videoPath, engaged);
            if (duplicate)
            {
                return Results.Json(new
                {
                    ok = false,
                    duplicate = true,
                    error = queued
                        ? $"该文件已在排队中（第 {position} 位），请勿重复添加：{fileName}"
                        : $"该文件正在生成字幕，请勿重复添加：{fileName}",
                    taskId, id = taskId, video = fileName, queued, position
                }, statusCode: StatusCodes.Status409Conflict);
            }
            var historyRemoved = !string.IsNullOrWhiteSpace(req?.HistoryId) && SubtitleQueue.RemoveHistory(req!.HistoryId!);
            return Results.Json(new
            {
                ok = true,
                taskId,
                id = taskId,
                opId = taskOpId,
                video = fileName,
                queued,
                position,
                historyRemoved
            });
        })
        .WithName("StartSubtitleGenerate")
        .WithSummary("提交字幕生成任务（正在执行时自动排队，返回队列位置）");

        app.MapGet("/api/subtitle/queue", () => Results.Json(SubtitleQueue.Snapshot()))
        .WithName("GetSubtitleQueue")
        .WithSummary("查询字幕任务队列（正在执行 + 排队中）");

        app.MapPost("/api/subtitle/queue/reorder", (SubtitleReorderRequest? req) =>
        {
            var ids = req?.Ids ?? new List<string>();
            var ok = SubtitleQueue.Reorder(ids);
            return Results.Json(new { ok, msg = ok ? "" : "队列顺序参数无效（ids 必须与当前排队任务一致）" });
        })
        .WithName("ReorderSubtitleQueue")
        .WithSummary("调整字幕排队任务顺序（提交排队 id 的完整新顺序）");

        app.MapPost("/api/subtitle/queue/remove", (SubtitleRemoveRequest? req) =>
        {
            var ok = SubtitleQueue.RemoveQueued(req?.Id ?? "");
            return Results.Json(new { ok, msg = ok ? "" : "未找到该排队任务" });
        })
        .WithName("RemoveSubtitleQueueItem")
        .WithSummary("移除一个字幕排队任务");

        app.MapPost("/api/subtitle/stop", () =>
        {
            var stopped = SubtitleQueue.StopRunning();
            return Results.Json(new { ok = true, stopped });
        })
        .WithName("StopSubtitleGenerate")
        .WithSummary("停止当前正在运行的字幕生成任务（队列中的下一个会自动继续）");

        // ── 字幕选片辅助：列目录下的视频文件（前端用于定位到具体 AV 文件）──
        app.MapGet("/api/subtitle/videos", (string? dir) =>
        {
            dir = ResolveSubtitleServerPath(dir ?? "");
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return ErrorResults.BadRequest($"目录不存在: {dir}");
            var files = Directory.GetFiles(dir)
                .Where(f => Utility.VideoExtensionSet.Contains(Path.GetExtension(f).TrimStart('.').ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => new { name = Path.GetFileName(f), path = f, size = new FileInfo(f).Length })
                .ToList();
            return Results.Json(new { dir = Path.GetFullPath(dir), files });
        })
        .WithName("ListSubtitleVideos")
        .WithSummary("列出目录下的视频文件（供字幕生成选片）");

        // ── Settings ──
        app.MapGet("/api/settings", () =>
        {
            return Results.Json(new
            {
                removeFolderSizeGB = ManagementSetting.RemoveFolderSizeGB,
                port = ManagementSetting.Port,
                avPlayerPort = AvPlayerSetting.Port,
                portalPort = PortalSetting.Port,
                managedDrives = ManagementSetting.ManagedDrives,
                fileControlEnabled = ManagementSetting.FileControlEnabled
            });
        });

        // ── 远程电源：Windows 主机 WOL 开机 + 在线状态 + SSH 关机/重启（统一由 PowerControlService 实现） ──
        app.MapGet("/api/power/status", async (bool? refresh, bool? force, CancellationToken ct) =>
        {
            // 状态查询走 PowerControlService 的短 TTL 缓存 + 并发去重；refresh/force=true 强制立即重新探测。
            var status = await PowerControlService.GetStatusAsync(refresh == true || force == true, ct);
            return Results.Json(new
            {
                // 兼容原有字段
                enabled = status.Enabled,
                name = status.Name,
                macAddress = status.MacAddress,
                broadcast = status.Broadcast,
                wolPort = status.WolPort,
                checkHost = status.CheckHost,
                checkPort = status.CheckPort,
                online = status.Online,
                wakeConfigured = status.WakeConfigured,
                shutdownConfigured = status.ShutdownConfigured,
                sshTarget = status.SshTarget,
                shutdownCommand = status.ShutdownCommand,
                rebootCommand = status.RebootCommand,
                // 新增结构化字段
                state = status.State,
                monitoring = status.Monitoring,
                autoWakeOnSync = status.AutoWakeOnSync,
                lastChecked = status.LastChecked,
                cached = status.Cached,
                error = status.Error
            });
        })
        .WithName("GetPowerStatus")
        .WithSummary("查询远程电源 / Windows 主机在线状态（短 TTL 缓存 + 并发去重；refresh/force 强制刷新）");

        app.MapPost("/api/power/wake", async (bool? wait, int? timeoutSeconds, CancellationToken ct) =>
        {
            if (!PowerSetting.Enabled)
                return ErrorResults.BadRequest("远程电源功能未启用（配置中心 → 服务与网络 → 远程电源）");
            var (mac, broadcast, port) = PowerControlService.ResolveWolConfig();
            try
            {
                if (wait == true)
                {
                    var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? 180, 5, 600));
                    var res = await PowerControlService.WakeAndWaitOnlineAsync(timeout, null, ct);
                    return Results.Json(new
                    {
                        ok = res.Ok,
                        message = res.Message,
                        ports = res.Ports,
                        online = res.Online,
                        waitedMs = res.WaitedMs
                    });
                }
                var ports = await PowerControlService.WakeAsync(ct);
                return Results.Json(new
                {
                    ok = true,
                    message = $"已向 {mac} 发送开机魔术包（广播 {broadcast}，端口 {string.Join("/", ports)}）",
                    ports
                });
            }
            catch (Exception ex)
            {
                return ErrorResults.BadRequest(ex.Message);
            }
        })
        .WithName("PowerWake")
        .WithSummary("发送 Wake-on-LAN 魔术包唤醒目标主机（wait=true 时等待上线，最多 timeoutSeconds 秒）");

        async Task<IResult> RunPowerActionAsync(bool reboot, HttpContext context)
        {
            if (!PowerSetting.Enabled)
                return ErrorResults.BadRequest("远程电源功能未启用（配置中心 → 服务与网络 → 远程电源）");
            var target = (PowerSetting.ShutdownSshTarget ?? "").Trim();
            if (target.Length == 0)
                return ErrorResults.BadRequest("未配置关机 SSH 目标（配置中心 → 服务与网络 → 远程电源）");
            var command = reboot
                ? (string.IsNullOrWhiteSpace(PowerSetting.RebootCommand) ? "shutdown /r /t 5" : PowerSetting.RebootCommand.Trim())
                : (string.IsNullOrWhiteSpace(PowerSetting.ShutdownCommand) ? "shutdown /s /f /t 5" : PowerSetting.ShutdownCommand.Trim());
            var port = PowerSetting.ShutdownSshPort > 0 ? PowerSetting.ShutdownSshPort : 22;
            try
            {
                var r = await PowerControlService.RunSshAsync(target, port, command, PowerSetting.SshKeyPath, 20_000, context.RequestAborted);
                if (r.Code == 0 || r.TimedOut)
                {
                    var action = reboot ? "重启" : "关机";
                    return Results.Json(new
                    {
                        ok = true,
                        message = r.TimedOut ? $"已发送{action}指令（SSH 等待回执超时，机器可能正在关闭）" : $"已发送{action}指令",
                        command,
                        output = r.Output
                    });
                }
                var detail = !string.IsNullOrWhiteSpace(r.Error) ? r.Error : r.Output;
                return ErrorResults.BadRequest($"SSH 执行失败（退出码 {r.Code}）：{detail}");
            }
            catch (Exception ex)
            {
                return ErrorResults.BadRequest($"SSH 执行失败：{ex.Message}");
            }
        }

        app.MapPost("/api/power/shutdown", (Func<HttpContext, Task<IResult>>)(context => RunPowerActionAsync(false, context)))
        .WithName("PowerShutdown")
        .WithSummary("通过 SSH 关闭目标主机（默认 Windows: shutdown /s /f /t 5）");

        app.MapPost("/api/power/reboot", (Func<HttpContext, Task<IResult>>)(context => RunPowerActionAsync(true, context)))
        .WithName("PowerReboot")
        .WithSummary("通过 SSH 重启目标主机");

        // ── 挂载状态检查与恢复（仪表盘「挂载状态」卡片；检测 drives-config.json 中受管盘的挂载点） ──
        static object ShapeMountsStatus(MountsStatus s) => new
        {
            totalCount = s.TotalCount,
            mountedCount = s.MountedCount,
            allMounted = s.AllMounted,
            drives = s.Drives.Select(d => new
            {
                letter = d.Letter,
                mountPath = d.MountPath,
                mounted = d.Mounted,
                mountPathExists = d.MountPathExists,
            }).ToList(),
            recoverSupported = s.RecoverSupported,
            recoverScript = s.RecoverScript,
            platform = s.Platform,
        };

        app.MapGet("/api/mounts/status", () =>
        {
            try
            {
                return Results.Json(ShapeMountsStatus(MountControlService.GetStatus()));
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        })
        .WithName("GetMountsStatus")
        .WithSummary("检查受管盘（drives-config.json）的挂载状态");

        app.MapPost("/api/mounts/recover", async (CancellationToken ct) =>
        {
            try
            {
                var r = await MountControlService.RecoverAsync(ct);
                return Results.Json(new
                {
                    ok = r.Ok,
                    message = r.Message,
                    status = ShapeMountsStatus(r.Status),
                });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        })
        .WithName("RecoverMounts")
        .WithSummary("触发恢复挂载（macOS 重启挂载看门狗 / 运行 mount-smb.sh）并返回最新状态");

        // ── 统一运行时配置中心（DB/Redis/Bark/Jellyfin/定时任务；明文，局域网自用） ──
        app.MapGet("/api/config", () => Results.Json(RuntimeConfigStore.Current()));

        app.MapPut("/api/config", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<RuntimeConfigSnapshot>();
            if (body == null) return ErrorResults.BadRequest("config required");

            // Bark 地址保护：本机环回地址必须有实际 Bark 服务在监听，避免旧页面/误填把地址覆盖成本机未启动的 127.0.0.1:9096
            var barkUrl = (body.Bark?.Url ?? "").Trim();
            if (barkUrl.Length > 0 && Uri.TryCreate(barkUrl, UriKind.Absolute, out var barkUri)
                && (barkUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    || barkUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            {
                var portOpen = false;
                try
                {
                    using var tcp = new System.Net.Sockets.TcpClient();
                    var connectTask = tcp.ConnectAsync(barkUri.Host, barkUri.Port);
                    if (await Task.WhenAny(connectTask, Task.Delay(600)) == connectTask && tcp.Connected) portOpen = true;
                }
                catch { /* 端口不可达 */ }
                if (!portOpen)
                {
                    return ErrorResults.BadRequest(
                        $"Bark 地址 {barkUrl} 连接失败：本机该端口没有 Bark 服务在运行。请填写可用的 Bark 地址（例如 http://127.0.0.1:9096 或 http://<bark-host>:9096），或先在启动器启用随包 bark-server。");
                }
            }

            // 记录旧值，判断是否需要热重连/热重启
            var oldDb = CrawlerSetting.DbConnectionString;
            var oldRedis = CrawlerSetting.RedisConnection;
            var oldJelly = (JellyfinSetting.Enabled, JellyfinSetting.Host, JellyfinSetting.Port,
                            JellyfinSetting.Username, JellyfinSetting.Password);

            RuntimeConfigStore.ApplyAndSave(body);

            if (CrawlerSetting.DbConnectionString != oldDb)
            {
                try { JavLibraryServices.Database?.Reconfigure(); } catch { }
            }
            if (CrawlerSetting.RedisConnection != oldRedis)
            {
                try { JavLibraryServices.Redis?.Reconfigure(); } catch { }
                try { context.RequestServices.GetService<AvFileIndexService>()?.Reconfigure(); } catch { }
            }

            var newJelly = (JellyfinSetting.Enabled, JellyfinSetting.Host, JellyfinSetting.Port,
                            JellyfinSetting.Username, JellyfinSetting.Password);
            if (oldJelly != newJelly && JellyfinService.Current != null)
            {
                try { await JellyfinService.Current.RestartAsync(); } catch { }
            }

            try { CrawlBackgroundService.WakeSignal.Release(); } catch { }

            return Results.Json(new { ok = true });
        });

        // ── 配置备份 / 恢复（导出/导入配置目录 JSON + launcher/desktop）──
        app.MapGet("/api/config-backup/export", () =>
        {
            try
            {
                var configDir = GetConfigDirOrDefault();
                var dataDir = GetDataDirOrDefault();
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
                        scope = "server",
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
                        sw.Write(System.Text.Json.JsonSerializer.Serialize(manifest));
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
                return Results.File(bytes, "application/zip", $"homeav-server-config-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("ExportConfigBackup")
        .WithSummary("导出服务端（server）配置备份 zip；不包含 client 本机配置");

        app.MapPost("/api/config-backup/restore", async (HttpContext context) =>
        {
            try
            {
                if (!context.Request.HasFormContentType)
                    return ErrorResults.BadRequest("multipart/form-data file 必填");
                var form = await context.Request.ReadFormAsync();
                var upload = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (upload == null || upload.Length == 0)
                    return ErrorResults.BadRequest("请选择配置备份 zip 文件");
                if (upload.Length > 10 * 1024 * 1024)
                    return ErrorResults.BadRequest("配置文件备份不能超过 10MB");

                var configDir = GetConfigDirOrDefault();
                var dataDir = GetDataDirOrDefault();
                var allowed = new List<(string archivePath, string destPath, byte[] bytes)>();
                using (var zip = new ZipArchive(upload.OpenReadStream(), ZipArchiveMode.Read, leaveOpen: false))
                {
                    var backupScope = "";
                    var manifestEntry = zip.GetEntry("manifest.json");
                    if (manifestEntry != null)
                    {
                        using var manifestStream = manifestEntry.Open();
                        using var manifestMs = new MemoryStream();
                        manifestStream.CopyTo(manifestMs);
                        if (manifestMs.Length > 1024 * 1024)
                            return ErrorResults.BadRequest("配置备份 manifest 过大");
                        try
                        {
                            using var manifestDoc = System.Text.Json.JsonDocument.Parse(manifestMs.ToArray());
                            if (manifestDoc.RootElement.TryGetProperty("scope", out var scopeEl))
                                backupScope = (scopeEl.GetString() ?? "").Trim().ToLowerInvariant();
                        }
                        catch
                        {
                            return ErrorResults.BadRequest("配置备份 manifest.json 不是合法 JSON");
                        }
                    }
                    if (!string.IsNullOrEmpty(backupScope) && backupScope != "server")
                        return ErrorResults.BadRequest($"这是 {backupScope} 端配置备份，不能恢复到服务端（server）");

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
                            using var _ = System.Text.Json.JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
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

                var oldDb = CrawlerSetting.DbConnectionString;
                var oldRedis = CrawlerSetting.RedisConnection;
                var oldJelly = (JellyfinSetting.Enabled, JellyfinSetting.Host, JellyfinSetting.Port,
                                JellyfinSetting.Username, JellyfinSetting.Password);

                Directory.CreateDirectory(configDir);
                Directory.CreateDirectory(dataDir);
                foreach (var (archivePath, destPath, bytes) in allowed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    var tmp = destPath + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
                    await File.WriteAllBytesAsync(tmp, bytes);
                    File.Move(tmp, destPath, overwrite: true);
                }

                // 立即重新加载配置（端口/监听等启动项仍可能需要重启服务）
                try { RuntimeConfigStore.Load(configDir); } catch { }
                try { DriveConfigStore.Load(); } catch { }
                try { ApiConfigStore.Load(configDir); } catch { }
                try { FetcherConfigStore.Load(configDir); } catch { }
                try { MonitorConfigStore.Load(); } catch { } // 每次调用都读文件；这里仅确保恢复的 monitor-config.json 合法可读
                if (CrawlerSetting.DbConnectionString != oldDb)
                {
                    try { JavLibraryServices.Database?.Reconfigure(); } catch { }
                }
                if (CrawlerSetting.RedisConnection != oldRedis)
                {
                    try { JavLibraryServices.Redis?.Reconfigure(); } catch { }
                    try { context.RequestServices.GetService<AvFileIndexService>()?.Reconfigure(); } catch { }
                }
                var newJelly = (JellyfinSetting.Enabled, JellyfinSetting.Host, JellyfinSetting.Port,
                                JellyfinSetting.Username, JellyfinSetting.Password);
                if (oldJelly != newJelly && JellyfinService.Current != null)
                {
                    try { await JellyfinService.Current.RestartAsync(); } catch { }
                }
                try { CrawlBackgroundService.WakeSignal.Release(); } catch { }

                return Results.Json(new
                {
                    ok = true,
                    scope = "server",
                    restored = allowed.Select(x => x.archivePath).ToList(),
                    restartRequired = true,
                    msg = $"已恢复服务端（server）{allowed.Count} 个配置文件；端口等启动项需要重启服务后生效"
                });
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("RestoreConfigBackup")
        .WithSummary("从配置备份 zip 恢复配置（multipart file）");

        // ── 抓取：内置无头浏览器健康检查 / 启动测试 ──
        app.MapGet("/api/crawler/builtin/status", async () =>
        {
            try
            {
                var fetcher = BuiltinBrowserFetcher.GetShared(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                return Results.Json(await fetcher.GetHealthAsync());
            }
            catch (Exception ex) { return ErrorResults.Internal(ex); }
        })
        .WithName("GetBuiltinBrowserStatus")
        .WithSummary("内置抓取浏览器状态（路径探测/是否运行/CDP 端口）");

        app.MapPost("/api/crawler/builtin/test", async () =>
        {
            try
            {
                var fetcher = BuiltinBrowserFetcher.GetShared(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                return Results.Json(await fetcher.EnsureStartedAsync());
            }
            catch (Exception ex) { return Results.Json(new { ok = false, lastError = ex.Message }); }
        })
        .WithName("TestBuiltinBrowser")
        .WithSummary("启动/探测内置抓取浏览器（无头模式，不弹窗）");

        // ── Bark 发送（配置页测试/通知；支持多 key 目标：targets 为空=默认 device1，"all"=全部） ──
        app.MapPost("/api/bark/send", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<BarkSendRequest>();
            var title = string.IsNullOrWhiteSpace(body?.Title) ? "HomeAvServer" : body!.Title;
            var results = await BarkPushService.SendDirectAsync(title, body?.Body ?? "", body?.Targets);
            if (results.Count == 0)
                return ErrorResults.BadRequest("Bark 未配置（BarkUrl/BarkKeys 为空）");

            var ok = results.Any(r => r.Ok);
            return Results.Json(new
            {
                ok,
                status = results.FirstOrDefault(r => r.Ok)?.Status ?? results.FirstOrDefault()?.Status ?? 0,
                results = results.Select(r => new { target = r.Target, ok = r.Ok, status = r.Status, error = r.Error })
            });
        });

        // ── 喜爱（favorite_codes 表，全局共享，按规范化完整番号保存，如 vdd-100） ──
        app.MapGet("/api/favorites", async () =>
        {
            var db = JavLibraryServices.Database;
            var codes = db != null ? await db.GetFavoriteCodesAsync() : new List<string>();
            return Results.Json(new { codes });
        });

        app.MapPost("/api/favorites/toggle", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FavoriteRequest>();
            var code = FavoriteCode.Normalize(body?.Code);
            if (code.Length == 0) return ErrorResults.BadRequest("code is required");
            var db = JavLibraryServices.Database;
            if (db == null) return ErrorResults.BadRequest("数据库未配置");
            var favorited = await db.ToggleFavoriteAsync(code);
            var codes = await db.GetFavoriteCodesAsync();
            return Results.Json(new { ok = true, code, favorited, codes });
        });

        app.MapPost("/api/favorites/add", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FavoriteRequest>();
            var input = new List<string>();
            if (body?.Codes != null) input.AddRange(body.Codes);
            if (!string.IsNullOrWhiteSpace(body?.Code)) input.Add(body.Code);
            var db = JavLibraryServices.Database;
            if (db == null) return ErrorResults.BadRequest("数据库未配置");
            var normalized = FavoriteCode.NormalizeMany(input);
            var codes = await db.AddFavoriteCodesAsync(normalized);
            return Results.Json(new { ok = true, added = normalized, codes });
        });

        app.MapPost("/api/favorites/remove", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FavoriteRequest>();
            var input = new List<string>();
            if (body?.Codes != null) input.AddRange(body.Codes);
            if (!string.IsNullOrWhiteSpace(body?.Code)) input.Add(body.Code);
            var db = JavLibraryServices.Database;
            if (db == null) return ErrorResults.BadRequest("数据库未配置");
            var codes = await db.RemoveFavoriteCodesAsync(input);
            return Results.Json(new { ok = true, codes });
        });

        // ── Jellyfin：诊断 + 手动重建 catalog（文件改名/新增后可立即刷新） ──
        app.MapGet("/api/jellyfin/stats", () => Results.Json(new
        {
            enabled = JellyfinSetting.Enabled,
            dirs = JellyfinSetting.Directories?.Count ?? -1,
            scannerFolders = AvPlayerService.CurrentScanner?.GetFolders().Count ?? -1,
            scannerVideos = AvPlayerService.CurrentScanner?.GetVideos().Count ?? -1,
            catalogFolders = JellyfinCatalog.Current?.Folders.Count ?? -1,
            catalogMovies = JellyfinCatalog.Current?.AllMovies.Count ?? -1
        }));

        app.MapPost("/api/jellyfin/reload", async () =>
        {
            try
            {
                await JellyfinCatalog.BuildAsync(reloadMetadata: true, CancellationToken.None);
                return Results.Json(new
                {
                    ok = true,
                    folders = JellyfinCatalog.Current?.Folders.Count ?? -1,
                    movies = JellyfinCatalog.Current?.AllMovies.Count ?? -1
                });
            }
            catch (Exception ex)
            {
                return ErrorResults.Internal(ex);
            }
        });

        // ── AvPlayer config: VideoDirectories（只读，值由 DriveConfigStore 派生） ──
        app.MapGet("/api/avplayer/config", () =>
        {
            return Results.Json(new
            {
                directories = AvPlayerSetting.VideoDirectories.Select(d => new { path = d.Path, label = d.Label }).ToList(),
                configFile = DriveConfigStore.ConfigFilePath
            });
        });

        // ── 驱动器/文件夹统一配置（读/写） ──
        app.MapGet("/api/drives-config", () =>
        {
            return Results.Json(new
            {
                // 附上每个挂载路径是否真实存在（随符号链接解析）：盘被重新挂载/链接失效时，
                // 前端据此提示「挂载路径不存在」，引导重指 ~/mnt/{盘符}。
                drives = DriveConfigStore.Drives.Select(d => new
                {
                    letter = d.Letter,
                    mountPath = d.MountPath,
                    folders = d.Folders,
                    mountPathExists = Directory.Exists(d.MountPath)
                }).ToList(),
                conventionalFolders = DriveConfigStore.ConventionalFolders(),
                configFile = DriveConfigStore.ConfigFilePath,
                mountRoot = ManagementSetting.MountRoot
            });
        });

        app.MapPut("/api/drives-config", (Delegate)HandleDrivesConfigPut);
        // 约定文件夹列表（驱动器默认读取的子文件夹）增删：立即保存并触发重扫
        app.MapPut("/api/drives-config/folders", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<FoldersConfigUpdate>();
            if (body?.Folders == null) return ErrorResults.BadRequest("folders is required");
            var bad = body.Folders.Where(f => !string.IsNullOrWhiteSpace(f) && (f.Contains('/') || f.Contains('\\'))).ToList();
            if (bad.Count > 0) return ErrorResults.BadRequest($"文件夹名不能包含路径分隔符：{string.Join("、", bad)}");
            var saved = DriveConfigStore.SaveConventionalFolders(body.Folders);
            FileCacheInvalidator.NotifyServer("约定文件夹变更");
            return Results.Json(new { ok = true, conventionalFolders = saved, message = "已保存，后台重扫中" });
        });


        app.MapPost("/api/avplayer/rescan", () =>
        {
            var scanner = AvPlayerService.CurrentScanner;
            if (scanner == null)
            {
                return Results.Json(new { error = "AvPlayer 未启动" }, statusCode: 503);
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await scanner.ScanAsync();
                    var v = scanner.GetVideos();
                    Log.Debug($"AvPlayer manual rescan: {v.Count} videos");
                }
                catch (Exception ex)
                {
                    Log.Debug($"AvPlayer manual rescan error: {ex.Message}");
                }
            });
            return Results.Json(new { message = "重扫已启动" });
        });
    }

    /// <summary>
    /// 目录树浏览（§2.3-5 拆 lambda）：从 MapEndpoints 抽出，行为不变。
    /// </summary>
    private static IResult HandleBrowse(HttpContext context)
    {
        var path = context.Request.Query["path"].ToString();
        var items = new List<object>();
        string? current = null;
        string? parent = null;

        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                // Root level: list every mount point under the mount root (all symlinks),
                // NOT just the already-configured drives. Otherwise once you delete all
                // drives you can no longer browse to pick a new mount path.
                var mountRoot = ManagementSetting.MountRoot;
                if (!string.IsNullOrWhiteSpace(mountRoot) && Directory.Exists(mountRoot))
                {
                    foreach (var dir in Directory.GetDirectories(mountRoot)
                                 .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        items.Add(new
                        {
                            name = dir,
                            path = dir,
                            hasChildren = SafeHasChildren(dir)
                        });
                    }
                }
                else
                {
                    foreach (var drive in ManagementSetting.ManagedDrives)
                    {
                        items.Add(new
                        {
                            name = drive,
                            path = drive,
                            hasChildren = Directory.Exists(drive)
                        });
                    }
                }
            }
            else
            {
                current = Path.GetFullPath(path);
                if (!Directory.Exists(current))
                {
                    return Results.Json(new { error = "目录不存在" }, statusCode: 404);
                }

                var root = Path.GetPathRoot(current);
                parent = !string.Equals(current, root, StringComparison.OrdinalIgnoreCase)
                    ? Directory.GetParent(current)?.FullName
                    : null;

                foreach (var dir in Directory.GetDirectories(current))
                {
                    items.Add(new
                    {
                        name = Path.GetFileName(dir),
                        path = dir,
                        hasChildren = SafeHasChildren(dir)
                    });
                }
            }
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }

        return Results.Json(new { current, parent, items });
    }

    /// <summary>
    /// 扫描小文件（§2.3-5 拆 lambda）：同步 op 模式，返回已扫描列表。
    /// </summary>
    private static async Task<IResult> HandleRemoveFolderScan(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<PathRequest>();
        if (body == null || string.IsNullOrWhiteSpace(body.Path))
        {
            return ErrorResults.BadRequest("Path is required");
        }

        var opId = Guid.NewGuid().ToString("N")[..8];
        _operations[opId] = new OperationStatus { Type = "scan", Status = "running" };

        try
        {
            // 与 execute 侧一致：扫「大于（含等于）阈值」的视频文件（GetFiles 的 sizeLimitGB 是下限）。
            var files = await Utility.GetFiles(
                folder: body.Path,
                sizeLimitGB: ManagementSetting.RemoveFolderSizeGB,
                allDirectory: true,
                onlyVideo: true);

            _operations[opId] = new OperationStatus
            {
                Type = "scan",
                Status = "done",
                Total = files.Count,
                Files = files.Select(f => (object)new
                {
                    name = f.Name,
                    path = f.FullName,
                    size = f.Length,
                    sizeFormatted = Utility.GetAutoSizeString(f.Length, 1),
                    dir = f.DirectoryName
                }).ToList()
            };

            return Results.Json(new
            {
                opId,
                total = files.Count,
                files = _operations[opId].Files,
                sizeGB = ManagementSetting.RemoveFolderSizeGB
            });
        }
        catch (Exception ex)
        {
            _operations[opId] = new OperationStatus { Type = "scan", Status = "error", Error = ex.Message };
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// 重复文件扫描（§2.3-5 拆 lambda）：行为不变。
    /// </summary>
    private static object ExecuteInputSync(string sourceKey)
    {
        if (!InputSyncSetting.Enabled) return null;
        if (string.IsNullOrWhiteSpace(sourceKey)) return null;
        if (!InputSyncSetting.Mappings.TryGetValue(sourceKey.Trim(), out var map) || map == null) return null;
        if (map.MouseChannel <= 0 && map.KeyboardChannel <= 0) return null;

        Dictionary<string, object> mouse = null, keyboard = null;
        if (map.MouseChannel > 0)
        {
            var r = LogitechHidSwitcher.SwitchTo(InputSyncSetting.MouseModel, map.MouseChannel);
            mouse = new Dictionary<string, object>
            {
                ["ok"] = r.Ok, ["model"] = InputSyncSetting.MouseModel, ["channel"] = map.MouseChannel,
                ["error"] = r.Error ?? "", ["currentHost"] = r.CurrentHost
            };
        }
        if (map.KeyboardChannel > 0)
        {
            var r = LogitechHidSwitcher.SwitchTo(InputSyncSetting.KeyboardModel, map.KeyboardChannel);
            keyboard = new Dictionary<string, object>
            {
                ["ok"] = r.Ok, ["model"] = InputSyncSetting.KeyboardModel, ["channel"] = map.KeyboardChannel,
                ["error"] = r.Error ?? "", ["currentHost"] = r.CurrentHost
            };
        }
        var okAll = (mouse == null || (bool)mouse["ok"]) && (keyboard == null || (bool)keyboard["ok"]);
        return new Dictionary<string, object>
        {
            ["enabled"] = true, ["ok"] = okAll, ["mouse"] = mouse, ["keyboard"] = keyboard
        };
    }

    private static async Task<IResult> HandleDuplicateScan(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<PathRequest>();
        if (body == null || string.IsNullOrWhiteSpace(body.Path))
        {
            return ErrorResults.BadRequest("Path is required");
        }

        try
        {
            var dict = await FileManager.GetDuplicatedFilesForMerge(body.Path);
            var filtered = dict.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);

            var groups = new List<object>();
            int totalFiles = 0;
            foreach (var g in filtered)
            {
                ApplyPreCheck(g.Value, g.Key);
                totalFiles += g.Value.Count;
                groups.Add(new
                {
                    code = g.Key,
                    files = g.Value.Select(ProjectDupFile).ToList()
                });
            }

            return Results.Json(new
            {
                path = body.Path,
                totalGroups = groups.Count,
                totalFiles,
                groups
            });
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// 重复文件清理（§2.3-5 拆 lambda）：异步 op 模式。
    /// </summary>
    private static async Task<IResult> HandleDuplicateClean(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<DuplicateCleanRequest>();
        if (body == null || body.Groups == null || body.Groups.Count == 0)
        {
            return ErrorResults.BadRequest("No data");
        }

        var fcBlocked = GuardFileControl();
        if (fcBlocked != null) return fcBlocked;

        var files = body.Groups.SelectMany(g => g.Files)
            .Select(f => new MyFileInfoWin
            {
                FullName = f.FullName ?? "",
                NewFullName = f.NewFullName ?? "",
                IsDelete = f.IsDelete,
                ChangeName = f.ChangeName
            })
            .ToList();

        // 去重清理 = 批量删除 + 批量移动，全部路径先在受管盘白名单内过一遍，任一越界整请求拒绝
        foreach (var f in files)
        {
            var blocked = GuardPath(f.FullName) ?? GuardPath(f.NewFullName);
            if (blocked != null) return blocked;
        }

        var (_, response) = OperationRunner.StartBackground("duplicate-clean", "",
            op =>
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

                if (!string.IsNullOrEmpty(error))
                {
                    op.Logs.Add(error);
                }
                FileCacheInvalidator.NotifyServer("去重清理");

                op.Logs.Add("✅ 清理完成");
                return Task.CompletedTask;
            });

        return response;
    }

    /// <summary>
    /// 全量重复扫描（§2.3-5 拆 lambda）：异步 op 模式 + onError 记日志。
    /// </summary>
    private static async Task<IResult> HandleGlobalScan(HttpContext context)
    {
        _ = await context.Request.ReadFromJsonAsync<GlobalDuplicateScanRequest>();
        // 扫描目录统一由 DriveConfigStore.GetScanFolders() 决定；body.Folders 已废弃（保留兼容）。
        var folders = DriveConfigStore.GetScanFolders();

        var (_, response) = OperationRunner.StartBackground("global-dup-scan",
            $"开始扫描：{string.Join(", ", folders)}",
            async op =>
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
                    ApplyPreCheck(g.Value, g.Key);
                    totalFiles += g.Value.Count;
                    groups.Add(new
                    {
                        code = g.Key,
                        files = g.Value.Select(ProjectDupFile).ToList()
                    });
                }

                op.Result = new
                {
                    folders,
                    totalGroups = groups.Count,
                    totalFiles,
                    groups
                };
                op.Logs.Add($"✅ 完成：{groups.Count} 组 / {totalFiles} 个文件");
            },
            onError: (op, ex) =>
            {
                var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("GlobalDupScan");
                logger?.LogError(ex, "global-scan failed");
            });

        return response;
    }

    /// <summary>
    /// ChooseKeep 翻页（§2.3-5 拆 lambda）：行为不变。
    /// </summary>
    private static async Task<IResult> HandleChooseKeepPage(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<ChooseKeepPageRequest>();
        if (body == null || body.Files == null || body.Files.Count == 0)
        {
            return ErrorResults.BadRequest("No files");
        }

        try
        {
            var cards = new List<object>();
            foreach (var f in body.Files)
            {
                if (string.IsNullOrWhiteSpace(f.FullName)) continue;

                var info = new FileInfo(f.FullName);
                var originalName = f.Name ?? info.Name;
                var title = originalName;
                var code = "";
                var cover = "";

                if (!string.IsNullOrWhiteSpace(f.AvId))
                {
                    (title, code, cover) = await FileManager.ResolveVideoMetaAsync(f.AvId, originalName);
                    if (string.IsNullOrEmpty(code)) code = f.AvId;
                }

                cards.Add(new
                {
                    fullName = f.FullName,
                    name = originalName,
                    title,
                    code,
                    cover,
                    sizeFormatted = Utility.GetAutoSizeString(info.Length, 1)
                });
            }

            return Results.Json(new { cards });
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// 最近播放列表（§2.3-5 拆 lambda）：行为不变。
    /// </summary>
    private static async Task<IResult> HandlePlayRecentList(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<PathRequest>();
        if (body == null || string.IsNullOrWhiteSpace(body.Path))
        {
            return ErrorResults.BadRequest("Path is required");
        }

        try
        {
            var files = await Utility.GetFiles(folder: body.Path, sizeLimitGB: ManagementSetting.PlayRecentSizeGB, allDirectory: true, onlyVideo: true);
            var ordered = files.OrderByDescending(x => x.LastWriteTime).ToList();

            var playCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var semaphore = new SemaphoreSlim(4);
            await Task.WhenAll(ordered.Select(async f =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var playTimes = await FileManager.GetPlayHistory(Path.GetFileName(f.FullName));
                    if (playTimes > 0)
                    {
                        lock (playCounts)
                        {
                            playCounts[f.FullName] = playTimes;
                        }
                    }
                }
                catch { }
                finally
                {
                    semaphore.Release();
                }
            }));

            var list = ordered.Select(f => (object)new
            {
                fullName = f.FullName,
                name = f.Name,
                folder = f.Directory?.Name ?? "",
                size = f.Length,
                sizeFormatted = Utility.GetAutoSizeString(f.Length, 1),
                lastWrite = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                playCount = playCounts.TryGetValue(f.FullName, out var pc) ? pc : 0
            }).ToList();

            return Results.Json(new { path = body.Path, total = list.Count, files = list, mountRoot = ManagementSetting.MountRoot });
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// PlayTab 卡片库加载（§2.3-5 拆 lambda）：缓存命中同步返回，否则异步 op 重算。
    /// </summary>
    private static async Task<IResult> HandlePlayTabLoad(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<PlayTabLoadRequest>();
        var forceRefresh = body?.ForceRefresh ?? false;
        var cacheOnly = body?.CacheOnly ?? false;

        // 缓存命中：直接同步返回（不进入异步 op，保留原来即时反馈体验）。
        // 命中后仍按「文件是否存在」过滤：盘被重新挂载/路径失效时，不把死文件列表返回给用户；
        // 过滤后为空则落入下方异步重扫，让列表自愈。
        if (!forceRefresh)
        {
            try
            {
                var redisFast = new RedisClient();
                var cachedItems = await redisFast.GetASync<List<PlayTabFileItem>>(FileManager.PlayTabFileItemsRedisKey);
                // Redis 未过期就直接返回（不再逐条 File.Exists — 走 SMB 会拖到 ~8s，形同每次刷新）。
                // 需要清理失效文件时点「刷新扫描」强制重算即可。
                if (cachedItems != null && cachedItems.Count > 0)
                {
                    var cachedMetadata = await FileManager.GetDatabaseMetadata();
                    return Results.Json(new
                    {
                        files = cachedItems.Select(ProjectPlayTabItem).ToList(),
                        actors = cachedMetadata.Actors ?? new List<string>(),
                        directors = cachedMetadata.Directors ?? new List<string>(),
                        publishers = cachedMetadata.Publishers ?? new List<string>(),
                        fromCache = true,
                        mountRoot = ManagementSetting.MountRoot,
                        drivesOffline = GetOfflineDrives()
                    });
                }
            }
            catch { /* 缓存读失败 → 走异步重算 */ }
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
                    mountRoot = ManagementSetting.MountRoot,
                    drivesOffline = GetOfflineDrives()
                });
            }
        }

        var (_, response) = OperationRunner.StartBackground("playtab-load",
            $"开始加载卡片库（forceRefresh={forceRefresh}）",
            async op =>
            {
                var redis = new RedisClient();

                var scanTask = FileManager.GetPlayTabFiles(forceRefresh);
                var apiTask = FileManager.GetAllDatabaseVideosAsync();
                await Task.WhenAll(scanTask, apiTask);

                var allFiles = scanTask.Result;
                var allVideos = apiTask.Result;

                // 类型(genres)：只查「文件里实际出现的番号」，一次性取回供客户端按类型筛选。
                var genresByCode = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var db = JavLibraryServices.Database;
                    if (db != null && allFiles.Count > 0)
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

                var items = allFiles.Count == 0
                    ? new List<PlayTabFileItem>()
                    : FileManager.MatchPlayTabFileItems(allFiles, allVideos, genresByCode);

                if (items.Count > 0)
                {
                    // 结果保存到 Redis，TTL 24h（除非点「刷新扫描」强制重算）。
                    await redis.SetASync(FileManager.PlayTabFileItemsRedisKey, JsonConvert.SerializeObject(items), 60 * 60 * 24);
                }

                var metadata = await FileManager.GetDatabaseMetadata();
                var projected = items.Select(ProjectPlayTabItem).ToList();

                op.Result = new
                {
                    files = projected,
                    actors = metadata.Actors ?? new List<string>(),
                    directors = metadata.Directors ?? new List<string>(),
                    publishers = metadata.Publishers ?? new List<string>(),
                    fromCache = false,
                    mountRoot = ManagementSetting.MountRoot,
                    drivesOffline = GetOfflineDrives()
                };
                op.Logs.Add($"✅ 完成：{projected.Count} 个文件");
            },
            onError: (op, ex) =>
            {
                var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("PlayTabLoad");
                logger?.LogError(ex, "playtab/load failed");
            });

        return response;
    }

    /// <summary>
    /// 当前不在线的挂载盘符列表（mountPath 目录不存在即视为离线）。
    /// 前端据此在列表为空且存在离线盘时自动轮询重试，盘挂上后无需人工「强制刷新」。
    /// </summary>
    private static List<string> GetOfflineDrives()
    {
        var offline = new List<string>();
        foreach (var drive in DriveConfigStore.Drives)
        {
            if (string.IsNullOrWhiteSpace(drive.Letter) || string.IsNullOrWhiteSpace(drive.MountPath)) continue;
            if (!Directory.Exists(drive.MountPath)) offline.Add(drive.Letter);
        }
        return offline;
    }

    /// <summary>
    /// 本地报表（Redis avfiles everything 来源 + DB 元数据聚合）：后台 op 生成。
    /// </summary>
    private static async Task<IResult> HandleReportLibrary(HttpContext context)
    {
        var (_, response) = OperationRunner.StartBackground(
            "library-report",
            "正在生成本地报表：读取 Redis 本地索引（everything）+ 数据库元数据…",
            async op =>
            {
                op.Result = await LibraryReportService.ComputeAsync();
                op.Logs.Add($"✅ 报表生成完成");
            },
            onError: (op, ex) =>
            {
                var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("LibraryReport");
                logger?.LogError(ex, "library-report failed");
            });
        return response;
    }

    /// <summary>
    /// 115 网盘报表（Redis avfiles 115 来源 + DB 元数据聚合）：后台 op 生成，不再上传 txt。
    /// </summary>
    private static IResult HandleReport115(HttpContext context)
    {
        var (_, response) = OperationRunner.StartBackground(
            "report-115",
            "正在生成 115 报表：读取 Redis 115 索引 + 数据库元数据…",
            async op =>
            {
                op.Result = await LibraryReportService.Compute115Async();
                op.Logs.Add($"✅ 115 报表生成完成");
            },
            onError: (op, ex) =>
            {
                var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("LibraryReport");
                logger?.LogError(ex, "report-115 failed");
            });
        return response;
    }

    /// <summary>
    /// Everything 番号定位（§2.3-5 拆 lambda）：行为不变。
    /// </summary>
    private static async Task<IResult> HandleCodePlayFind(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<CodePlayRequest>();
        var codes = (body?.Codes ?? new List<string>())
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .ToList();
        if (codes.Count == 0)
        {
            return ErrorResults.BadRequest("codes are required");
        }

        try
        {
            var everything = context.RequestServices.GetService<EverythingService>();
            if (everything == null)
            {
                return Results.Json(new { error = "EverythingService not registered" }, statusCode: 503);
            }

            // 视频扩展名，用于过滤 Everything 结果
            var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv", ".webm", ".m4v",
                ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".vob", ".ogm", ".rmvb",
                ".3gp", ".3g2", ".f4v", ".iso", ".img"
            };

            var matches = new List<object>();
            var notFound = new List<string>();

            foreach (var code in codes)
            {
                // Everything 大小写不敏感；用空格分隔两个 token 提高匹配精度（VDD 100 也行）
                var hits = await everything.Search(code, maxResults: 200);

                // 过滤：视频文件 + 文件名以 {CODE}- 或 {CODE}. 开头 + 路径在目标 drive/folder
                var (targetDrives, targetFolders) = EverythingService.GetSyncConfig();
                var targetDriveSet = new HashSet<char>(targetDrives);

                var builtinSearch = EverythingService.UseBuiltin;
                var localRoots = builtinSearch
                    ? CrawlerSetting.LocalScanFolders
                        .Where(r => !string.IsNullOrWhiteSpace(r))
                        .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                        .ToList()
                    : new List<string>();
                var matched = hits
                    .Where(h => !h.IsFolder)
                    .Where(h => videoExts.Contains(Path.GetExtension(h.Name)))
                    .Where(h =>
                    {
                        // 文件名前缀必须匹配 {code}- 或 {code}.
                        var n = Path.GetFileNameWithoutExtension(h.Name);
                        if (n.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase)) return true;
                        if (n.StartsWith(code + ".", StringComparison.OrdinalIgnoreCase)) return true;
                        if (n.Equals(code, StringComparison.OrdinalIgnoreCase)) return true;
                        return false;
                    })
                    .Where(h =>
                    {
                        if (builtinSearch)
                        {
                            // 内置搜索：路径必须在驱动器配置派生的本地扫描目录下
                            if (string.IsNullOrEmpty(h.Path)) return false;
                            try
                            {
                                var full = Path.GetFullPath(Path.Combine(h.Path, h.Name));
                                return localRoots.Any(root =>
                                    full.Equals(root, StringComparison.Ordinal) ||
                                    full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                            }
                            catch { return false; }
                        }
                        // Everything Windows 模式：路径必须在 {drive}:\(fin|keep|download|removefolder) 下
                        if (string.IsNullOrEmpty(h.Path) || h.Path.Length < 2 || h.Path[1] != ':') return false;
                        var drive = h.Path[0];
                        if (!targetDriveSet.Contains(drive)) return false;
                        var parts = h.Path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 2) return false;
                        return targetFolders.Any(f => parts[1].Equals(f, StringComparison.OrdinalIgnoreCase));
                    })
                    .OrderByDescending(h => h.Size)
                    .ToList();

                if (matched.Count > 0)
                {
                    var fullPath = builtinSearch
                        ? Path.Combine(matched[0].Path, matched[0].Name)
                        : $"{matched[0].Path}\\{matched[0].Name}";
                    matches.Add(new { code, file = fullPath });
                }
                else
                {
                    notFound.Add(code);
                }
            }

            // mountPrefix：本机挂载点公共父目录（如 /path/to/mnt），
            // 前端据此把 Windows 路径 O:\Keep\file.mkv 转成 /path/to/mnt/O/Keep/file.mkv。
            return Results.Json(new { matches, notFound, mountPrefix = ManagementSetting.MountRoot });
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// OpenClash 代理分组（§2.3-5 拆 lambda）：行为不变。
    /// </summary>
    private static async Task<IResult> HandleOpenClashProxies()
    {
        try
        {
            var proxies = await OpenClashManager.GetProxiesAsync();
            var groups = proxies
                .Where(p => p.Value.IsSwitchable && p.Value.All is { Count: > 0 })
                .OrderBy(p => p.Key)
                .Select(p => (object)new
                {
                    name = p.Value.Name,
                    type = p.Value.Type,
                    now = p.Value.Now,
                    nodes = p.Value.All.Select(n => (object)new { name = n }).ToList()
                })
                .ToList();

            // 主分组（漏网之鱼）的直连/最快状态，与 WinForms toggle 逻辑一致
            var mainGroupName = AppSetting.OpenClashGroupName;
            var directNode = AppSetting.OpenClashDirectNode;
            var fastNode = "";
            var mainNow = "";
            if (proxies.TryGetValue(mainGroupName, out var mainGroup))
            {
                (directNode, fastNode) = OpenClashManager.ResolveDirectAndFastNodes(mainGroup);
                mainNow = mainGroup.Now;
            }

            return Results.Json(new
            {
                groups,
                main = new
                {
                    name = mainGroupName,
                    directNode,
                    fastNode,
                    now = mainNow,
                    isDirect = mainNow == directNode
                }
            });
        }
        catch (Exception ex)
        {
            return ErrorResults.Internal(ex);
        }
    }

    /// <summary>
    /// 保存 drives-config（§2.3-5 拆 lambda）：校验 + 规整 + 持久化 + 后台重扫。
    /// </summary>
    private static async Task<IResult> HandleDrivesConfigPut(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<DriveConfigUpdate>();
        if (body?.Drives == null)
        {
            return ErrorResults.BadRequest("drives is required");
        }

        // 只校验驱动器本身（挂载路径非空）；不再校验挂载路径/子文件夹是否真实存在——
        // 每个驱动器默认读取全部约定俗成文件夹（DriveConfigStore.NormalizeDrives 统一填充）。
        var invalid = new List<string>();
        foreach (var d in body.Drives)
        {
            if (string.IsNullOrWhiteSpace(d?.MountPath))
                invalid.Add("挂载路径为空");
        }
        if (invalid.Count > 0)
            return Results.Json(new { error = $"校验未通过：{string.Join("；", invalid.Distinct().Take(10))}" }, statusCode: 400);

        var drives = body.Drives
            .Where(d => d != null && !string.IsNullOrWhiteSpace(d.MountPath))
            .Select(d => new ManagedDrive
            {
                Letter = (d.Letter ?? "").Trim(),
                MountPath = d.MountPath.Trim(),
                Folders = new List<string>()
            })
            .ToList();

        // 持久化 + 同步派生字段（Save 内部会统一设置约定俗成 folders，并从路径推导缺失盘符）
        DriveConfigStore.Save(drives);

        // 触发后台重扫（同时清 Redis 卡片库缓存并刷新本地文件索引），立即返回。
        FileCacheInvalidator.NotifyServer("驱动器配置变更");

        return Results.Json(new { message = "已保存，后台重扫中", count = drives.Count });
    }

    // DTO: PUT /api/drives-config body
    private class DriveConfigUpdate
    {
        public List<ManagedDrive>? Drives { get; set; }
    }

    private class FoldersConfigUpdate
    {
        public List<string>? Folders { get; set; }
    }

    /// <summary>
    /// 异步操作统一运行器（§2.3-5）：注册 running 状态 → 后台 Task.Run 执行 work →
    /// 成功置 done / 异常置 error 并记日志。work 内自行创建 Progress、填充 Result 与成功日志；
    /// onError 用于需要额外 error 日志的端点（global-scan / playtab）。返回 opId 与「running」响应。
    /// </summary>
    private static class SubtitleQueue
    {
        private sealed class SubtitleTask
        {
            public string Id { get; set; } = "";
            public string FilePath { get; set; } = "";
            public string FileName { get; set; } = "";
            public string Engine { get; set; } = "whisperjav";
            public string OpId { get; set; } = "";
            public long CreatedAt { get; set; }
        }

        private sealed class HistoryEntry
        {
            public string Id { get; set; } = "";
            public string FileName { get; set; } = "";
            public string FilePath { get; set; } = "";
            public string Engine { get; set; } = "";
            public string Status { get; set; } = ""; // done / error / stopped
            public string Error { get; set; } = "";       // 通俗失败原因（给用户看）
            public string ErrorDetail { get; set; } = ""; // 原始技术信息（排查用）
            public long CreatedAt { get; set; }
            public long StartedAt { get; set; }
            public long FinishedAt { get; set; }
        }

        private sealed class HistoryState
        {
            public int Done { get; set; }
            public int Error { get; set; }
            public int Stopped { get; set; }
            public List<HistoryEntry> Items { get; set; } = new();
        }

        private static readonly object Sync = new();
        private static readonly List<SubtitleTask> Queued = new();
        private static SubtitleTask Running;
        private static CancellationTokenSource RunningCts;
        private static DateTime RunningStartedUtc;
        private static HistoryState History = new();
        private static bool HistoryLoaded;
        private static bool StateLoaded;

        private sealed class QueueFileState
        {
            public SubtitleTask Running { get; set; }
            public List<SubtitleTask> Queued { get; set; } = new();
        }

        private static string StateFile() => Path.Combine(GetDataDirOrDefault(), "subtitle-queue.json");

        private static void EnsureStateLoaded()
        {
            if (StateLoaded) return;
            StateLoaded = true;
            try
            {
                var file = StateFile();
                if (File.Exists(file))
                {
                    var saved = System.Text.Json.JsonSerializer.Deserialize<QueueFileState>(File.ReadAllText(file), HistoryJson);
                    if (saved != null)
                    {
                        if (saved.Queued != null)
                        {
                            foreach (var t in saved.Queued)
                            {
                                if (t == null || string.IsNullOrWhiteSpace(t.FilePath)) continue;
                                if (string.IsNullOrWhiteSpace(t.Id)) t.Id = Guid.NewGuid().ToString("N")[..8];
                                if (string.IsNullOrWhiteSpace(t.FileName)) t.FileName = Path.GetFileName(t.FilePath);
                                if (string.IsNullOrWhiteSpace(t.Engine)) t.Engine = "whisperjav";
                                if (t.CreatedAt == 0) t.CreatedAt = Now();
                                Queued.Add(t);
                            }
                        }
                        // 上次进程退出时正在运行的任务：重新放回队首，重启后继续执行（从头开始该任务）
                        if (saved.Running != null && !string.IsNullOrWhiteSpace(saved.Running.FilePath))
                        {
                            var r = saved.Running;
                            if (string.IsNullOrWhiteSpace(r.Id)) r.Id = Guid.NewGuid().ToString("N")[..8];
                            if (string.IsNullOrWhiteSpace(r.FileName)) r.FileName = Path.GetFileName(r.FilePath);
                            if (string.IsNullOrWhiteSpace(r.Engine)) r.Engine = "whisperjav";
                            if (r.CreatedAt == 0) r.CreatedAt = Now();
                            r.OpId = "";
                            Queued.Insert(0, r);
                        }
                    }
                }
            }
            catch { /* 损坏则忽略，从空队列开始 */ }

            if (Running == null && Queued.Count > 0)
            {
                var first = Queued[0];
                Queued.RemoveAt(0);
                StartLocked(first);
            }
            SaveStateLocked();
        }

        private static void SaveStateLocked()
        {
            try
            {
                var file = StateFile();
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var state = new QueueFileState { Running = Running, Queued = Queued };
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(state, HistoryJson));
                File.Move(tmp, file, overwrite: true);
            }
            catch { /* 忽略队列状态写盘失败 */ }
        }
        private static readonly System.Text.Json.JsonSerializerOptions HistoryJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private static string HistoryFile()
        {
            var dir = GetDataDirOrDefault();
            return Path.Combine(dir, "subtitle-history.json");
        }

        private static void EnsureHistoryLoaded()
        {
            if (HistoryLoaded) return;
            HistoryLoaded = true;
            try
            {
                var file = HistoryFile();
                if (!File.Exists(file)) return;
                var loaded = System.Text.Json.JsonSerializer.Deserialize<HistoryState>(File.ReadAllText(file), HistoryJson);
                if (loaded != null)
                {
                    History = loaded;
                    if (History.Items == null) History.Items = new();
                    // 旧记录里的 Error 是原始技术文本：迁移为通俗结论 + 技术细节
                    var migrated = false;
                    foreach (var it in History.Items)
                    {
                        if (it.Status != "error") continue;
                        if (string.IsNullOrEmpty(it.ErrorDetail)) it.ErrorDetail = it.Error ?? "";
                        if (string.IsNullOrWhiteSpace(it.ErrorDetail)) continue;
                        var friendly = SubtitleErrorReport.Describe(it.ErrorDetail, it.FilePath);
                        if (!string.Equals(it.Error, friendly, StringComparison.Ordinal))
                        {
                            it.Error = friendly;
                            migrated = true;
                        }
                    }
                    if (migrated) SaveHistory();
                }
            }
            catch { /* 损坏则从空历史开始 */ }
        }

        private static void SaveHistory()
        {
            try
            {
                var file = HistoryFile();
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(History, HistoryJson));
                File.Move(tmp, file, overwrite: true);
            }
            catch { /* 忽略历史写盘失败 */ }
        }

        private static SubtitleTask StartLocked(SubtitleTask task)
        {
            Running = task;
            var cts = new CancellationTokenSource();
            RunningCts = cts;
            RunningStartedUtc = DateTime.UtcNow;
            var path = task.FilePath;
            var engine = task.Engine;
            var id = task.Id;
            var fileName = task.FileName;
            var (opId, _) = OperationRunner.StartBackground("subtitle", $"开始为 {fileName} 生成本地中文字幕…", async op =>
            {
                var status = "done";
                string err = null;
                string errDetail = "";
                try
                {
                    await SubtitleRunner.RunAsync(op, path, cts.Token, engine);
                }
                catch (Exception ex)
                {
                    if (cts.IsCancellationRequested || ex is OperationCanceledException)
                    {
                        status = "stopped";
                        err = "已停止";
                    }
                    else
                    {
                        status = "error";
                        err = SubtitleErrorReport.Describe(ex.Message, path);
                        errDetail = ex.Message;
                    }
                    throw;
                }
                finally
                {
                    if (status == "done")
                    {
                        var outFile = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + "-C.mkv");
                        FileCacheInvalidator.NotifySubtitleCreated(path, outFile);
                    }
                    CompleteTask(id, cts, status, err ?? "", errDetail);
                }
            });
            task.OpId = opId;
            return task;
        }

        private static void CompleteTask(string taskId, CancellationTokenSource cts, string status, string error, string errorDetail = "")
        {
            lock (Sync)
            {
                EnsureHistoryLoaded();
                if (Running != null && Running.Id == taskId)
                {
                    var doneStatus = status == "done" ? "done" : (status == "stopped" ? "stopped" : "error");
                    if (doneStatus == "done") History.Done++;
                    else if (doneStatus == "stopped") History.Stopped++;
                    else History.Error++;
                    History.Items.Insert(0, new HistoryEntry
                    {
                        Id = Running.Id,
                        FileName = Running.FileName,
                        FilePath = Running.FilePath,
                        Engine = Running.Engine,
                        Status = doneStatus,
                        Error = error ?? "",
                        ErrorDetail = errorDetail ?? "",
                        CreatedAt = Running.CreatedAt,
                        StartedAt = new DateTimeOffset(RunningStartedUtc).ToUnixTimeSeconds(),
                        FinishedAt = Now()
                    });
                    if (History.Items.Count > 300) History.Items = History.Items.Take(300).ToList();
                    SaveHistory();

                    Running = null;
                    RunningCts = null;
                    try { cts.Dispose(); } catch { }
                }
                if (Running == null && Queued.Count > 0)
                {
                    var next = Queued[0];
                    Queued.RemoveAt(0);
                    StartLocked(next);
                }
                SaveStateLocked();
            }
        }

        private static bool SameSubtitlePath(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try
            {
                var pa = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var pb = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public static (string Id, string FileName, string OpId, bool Queued, int Position, bool Duplicate) Enqueue(string filePath, string engine)
        {
            lock (Sync)
            {
                EnsureHistoryLoaded();
                EnsureStateLoaded();
                if (Running != null && SameSubtitlePath(Running.FilePath, filePath))
                    return (Running.Id, Running.FileName, Running.OpId, false, 0, true);
                var existed = Queued.FirstOrDefault(q => SameSubtitlePath(q.FilePath, filePath));
                if (existed != null)
                    return (existed.Id, existed.FileName, existed.OpId, true, Queued.IndexOf(existed) + 1, true);
                var task = new SubtitleTask
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    FilePath = filePath,
                    FileName = Path.GetFileName(filePath),
                    Engine = string.IsNullOrWhiteSpace(engine) ? "whisperjav" : engine,
                    CreatedAt = Now()
                };
                if (Running == null)
                {
                    StartLocked(task);
                    SaveStateLocked();
                    return (task.Id, task.FileName, task.OpId, false, 0, false);
                }
                Queued.Add(task);
                SaveStateLocked();
                return (task.Id, task.FileName, task.OpId, true, Queued.Count, false);
            }
        }

        public static bool StopRunning()
        {
            lock (Sync)
            {
                if (RunningCts == null) return false;
                try { RunningCts.Cancel(); return true; } catch { return false; }
            }
        }

        public static bool Reorder(List<string> ids)
        {
            lock (Sync)
            {
                if (ids == null || ids.Count != Queued.Count || Queued.Count == 0) return false;
                var map = Queued.ToDictionary(t => t.Id, t => t);
                var next = new List<SubtitleTask>();
                foreach (var id in ids)
                {
                    if (string.IsNullOrWhiteSpace(id) || !map.TryGetValue(id, out var t)) return false;
                    if (next.Contains(t)) return false;
                    next.Add(t);
                }
                Queued.Clear();
                Queued.AddRange(next);
                SaveStateLocked();
                return true;
            }
        }

        public static bool RemoveQueued(string id)
        {
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(id)) return false;
                var idx = Queued.FindIndex(t => t.Id == id);
                if (idx < 0) return false;
                Queued.RemoveAt(idx);
                SaveStateLocked();
                return true;
            }
        }

        public static bool RemoveHistory(string id)
        {
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(id)) return false;
                EnsureHistoryLoaded();
                var idx = History.Items.FindIndex(h => h.Id == id);
                if (idx < 0) return false;
                var item = History.Items[idx];
                if (item.Status == "done") History.Done = Math.Max(0, History.Done - 1);
                else if (item.Status == "stopped") History.Stopped = Math.Max(0, History.Stopped - 1);
                else History.Error = Math.Max(0, History.Error - 1);
                History.Items.RemoveAt(idx);
                SaveHistory();
                return true;
            }
        }

        public static object Snapshot()
        {
            lock (Sync)
            {
                EnsureHistoryLoaded();
                EnsureStateLoaded();
                object running = null;
                if (Running != null)
                {
                    running = new
                    {
                        id = Running.Id,
                        name = Running.FileName,
                        fileName = Running.FileName,
                        path = Running.FilePath,
                        opId = Running.OpId,
                        createdAt = Running.CreatedAt
                    };
                }
                var queued = Queued.Select((t, i) => new
                {
                    id = t.Id,
                    name = t.FileName,
                    fileName = t.FileName,
                    path = t.FilePath,
                    createdAt = t.CreatedAt,
                    position = i + 1
                }).ToList();
                var history = History.Items.Take(100).Select(h => new
                {
                    id = h.Id,
                    name = h.FileName,
                    fileName = h.FileName,
                    path = h.FilePath,
                    engine = h.Engine,
                    status = h.Status,
                    error = h.Error,
                    errorDetail = h.ErrorDetail,
                    createdAt = h.CreatedAt,
                    startedAt = h.StartedAt,
                    finishedAt = h.FinishedAt
                }).ToList();
                var counts = new
                {
                    running = Running != null ? 1 : 0,
                    queued = Queued.Count,
                    done = History.Done,
                    error = History.Error,
                    stopped = History.Stopped,
                    total = History.Done + History.Error + History.Stopped
                };
                return new { running, queued, history, counts };
            }
        }
    }

    private static class OperationRunner
    {
        public static (string OpId, IResult Response) StartBackground(
            string type,
            string startMessage,
            Func<OperationStatus, Task> work,
            Action<OperationStatus, Exception> onError = null)
        {
            var opId = Guid.NewGuid().ToString("N")[..8];
            var op = new OperationStatus { Type = type, Status = "running" };
            if (!string.IsNullOrEmpty(startMessage))
            {
                op.Logs.Add(startMessage);
            }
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
                    onError?.Invoke(op, ex);
                }
            });

            return (opId, Results.Json(new { opId, status = "running" }));
        }
    }

    private static bool SafeHasChildren(string dir)
    {
        try
        {
            foreach (var _ in Directory.EnumerateDirectories(dir))
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Replicates the WinForms Duplicate tab's PreCheckDuplicateGroup:
    /// keep the best file (score: -C suffix > keep folder > fin folder > size), mark the rest for deletion,
    /// then auto-rename a "-x" numeric suffix off the kept file when it's the only survivor.
    /// groupCode 用来在文件名以 "&lt;code&gt;-&lt;code&gt;" 开头时去掉重复的番号。
    /// </summary>
    private static void ApplyPreCheck(List<MyFileInfoWin> files, string groupCode = null)
    {
        // 逻辑已抽到 Managers.FileManager.PreCheckDuplicateGroup，与 WinForms Duplicate 页共用。
        FileManager.PreCheckDuplicateGroup(files, groupCode);
    }

    private static void AutoRenameDashSuffix(List<MyFileInfoWin> files, string groupCode = null)
    {
        // 逻辑已抽到 Managers.FileManager.AutoRenameDashSuffix，与 WinForms Duplicate 页共用。
        FileManager.AutoRenameDashSuffix(files, groupCode);
    }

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

    private static object ProjectVideo(VideoResult v) => new
    {
        id = v.Id,
        code = v.Code,
        title = v.Title,
        actors = v.Actors,
        director = v.Director,
        publisher = v.Publisher,
        cover = v.PicUrl ?? v.CoverImage,
        url = v.Url,
        uuid = v.Uuid,
        infos = v.Infos,
        avLength = v.AvLength,
        localPic = v.LocalPic,
        site = v.Site,
        releaseDate = v.ReleaseDate?.ToString("yyyy-MM-dd"),
        fileNameWithoutExtension = v.FileNameWithoutExtension
    };


    private static string ExpandUserPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        path = path.Trim();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path == "~") return home;
        if (path.StartsWith("~/") || path.StartsWith("~\\")) path = Path.Combine(home, path.Substring(2));
        return Path.GetFullPath(path);
    }

    private static string? FindD115ExtensionDir()
        => FindExtensionDir("115-session-uploader");

    private static string? FindJavLibraryExtensionDir()
        => FindExtensionDir("javlibrary-session-uploader");

    private static string? FindExtensionDir(string extensionFolderName)
    {
        var candidates = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            candidates.Add(Path.Combine(p, "extensions", extensionFolderName));
        }
        Add(AppContext.BaseDirectory);
        Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
        Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..")));
        Add(Environment.CurrentDirectory);
        foreach (var c in candidates.Distinct())
        {
            if (File.Exists(Path.Combine(c, "manifest.json"))) return Path.GetFullPath(c);
        }
        return null;
    }

    private static string? ResolveChromeForD115()
    {
        var configured = (D115Setting.ChromePath ?? "").Trim();
        if (configured.Length > 0 && File.Exists(configured)) return configured;
        return BuiltinBrowserFetcher.ResolveBrowserPath();
    }

    private static string GetDataDirOrDefault()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
    }

    private static string GetConfigDirOrDefault()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(GetDataDirOrDefault(), "config");
    }

    // 客户端（Windows）提交本地字幕任务时：把 Windows 盘符路径映射为服务器挂载路径
    // 例如 P:\Download\115\a.mp4 → /Users/.../mnt/P/Download/115/a.mp4（按服务器 drives-config 的盘符挂载点）
    private static string ResolveSubtitleServerPath(string path)
    {
        var raw = (path ?? "").Trim();
        if (raw.Length == 0) return raw;
        if (File.Exists(raw) || Directory.Exists(raw)) return raw;
        var m = System.Text.RegularExpressions.Regex.Match(raw, @"^([A-Za-z]):[\\/](.*)$");
        if (!m.Success) return raw;
        var letter = m.Groups[1].Value.ToUpperInvariant();
        var rest = m.Groups[2].Value.Replace('\\', '/');
        var drive = DriveConfigStore.Drives.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(d.Letter) && d.Letter.Trim().Equals(letter, StringComparison.OrdinalIgnoreCase));
        if (drive == null)
        {
            drive = DriveConfigStore.Drives.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d.MountPath) &&
                d.MountPath.Replace('\\', '/').TrimEnd('/').EndsWith("/" + letter, StringComparison.OrdinalIgnoreCase));
        }
        if (drive != null && !string.IsNullOrWhiteSpace(drive.MountPath))
        {
            var mapped = Path.Combine(drive.MountPath.TrimEnd('/', '\\').Replace('\\', '/'),
                rest.Replace('/', Path.DirectorySeparatorChar));
            return mapped;
        }
        if (!string.IsNullOrWhiteSpace(ManagementSetting.MountRoot))
        {
            return Path.Combine(ManagementSetting.MountRoot.TrimEnd('/', '\\').Replace('\\', '/'),
                letter, rest.Replace('/', Path.DirectorySeparatorChar));
        }
        return raw;
    }

    // 扩展默认连接地址跟随用户访问服务时的实际 origin（含配置的 app 端口）
    private static string ResolvePublicPortalOrigin(HttpContext context)
    {
        try
        {
            var req = context?.Request;
            if (req != null && req.Host.HasValue)
            {
                var host = req.Host.Value;
                if (!string.IsNullOrWhiteSpace(host) && !host.StartsWith("0.0.0.0", StringComparison.Ordinal))
                {
                    var scheme = string.IsNullOrWhiteSpace(req.Scheme) ? "http" : req.Scheme;
                    return $"{scheme}://{host}".TrimEnd('/');
                }
            }
        }
        catch { }
        var port = PortalSetting.Port > 0 ? PortalSetting.Port : 3000;
        return $"http://127.0.0.1:{port}";
    }

    private static void WritePersonalizedExtensionFile(string sourcePath, Stream target, string portalOrigin)
    {
        var ext = Path.GetExtension(sourcePath);
        if (ext.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".css", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            var text = File.ReadAllText(sourcePath);
            if (!string.IsNullOrWhiteSpace(portalOrigin))
                text = text.Replace("http://127.0.0.1:3000", portalOrigin.TrimEnd('/'));
            using var writer = new StreamWriter(target, new System.Text.UTF8Encoding(false), leaveOpen: true);
            writer.Write(text);
            writer.Flush();
        }
        else
        {
            using var fs = File.OpenRead(sourcePath);
            fs.CopyTo(target);
        }
    }

}

public class PathRequest
{
    public string? Path { get; set; }
}

public class DbBackupRunRequest
{
    public string? Dir { get; set; }
    public string? Directory { get; set; }
}

public class DbRestoreRequest
{
    public string? Path { get; set; }
    public bool Replace { get; set; }
}

public class SubtitleRequest
{
    public string? Path { get; set; }
    public string? VideoPath { get; set; }
    /// <summary>转写引擎：auto（默认，有 WhisperJAV 用之，否则 mw）| whisperjav | mw</summary>
    public string? Engine { get; set; }
    /// <summary>从历史记录重新加入队列时传入：入队成功后从历史中移除该记录</summary>
    public string? HistoryId { get; set; }
}

public class OperationStatus
{
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public int Total { get; set; }
    public int Current { get; set; }
    public string? CurrentInfo { get; set; }
    public string? Error { get; set; }
    public object? Files { get; set; }
    public object? Result { get; set; }
    public List<string> Logs { get; set; } = new();
}

public class DuplicateCleanRequest
{
    public List<DuplicateGroupRequest> Groups { get; set; } = new();
}

public class DuplicateGroupRequest
{
    public string Code { get; set; } = "";
    public List<DuplicateFileRequest> Files { get; set; } = new();
}

public class DuplicateFileRequest
{
    public string? FullName { get; set; }
    public bool IsDelete { get; set; }
    public bool ChangeName { get; set; }
    public string? NewFullName { get; set; }
}

public class GlobalDuplicateScanRequest
{
    public List<string> Folders { get; set; } = new();
}

public class SearchQueryRequest
{
    public string? Query { get; set; }
}

public class ManualRenameRequest
{
    public string? MoveFile { get; set; }
    public string? FinalName { get; set; }
    public string? Location { get; set; }
}

public class ChooseKeepPageRequest
{
    public List<ChooseKeepFileItem> Files { get; set; } = new();
}

public class ChooseKeepFileItem
{
    public string? FullName { get; set; }
    public string? Name { get; set; }
    public string? AvId { get; set; }
}

public class ChooseKeepDeleteRequest
{
    public List<string> Files { get; set; } = new();
}

public class PlayRequest
{
    public List<string> Files { get; set; } = new();
}

public class PlayRecentMoveRequest
{
    public List<string> Files { get; set; } = new();
    public string? Dest { get; set; }
}

public class PlayRecentDeleteRequest
{
    public List<string> Files { get; set; } = new();
}

public class PlayRecentResetRequest
{
    public List<string> Files { get; set; } = new();
}

public class BarkSendRequest
{
    public string Title { get; set; }
    public string Body { get; set; }
    /// <summary>发送目标（Bark key 名称，如 device1/device2），可多选；为空 = 默认目标（device1）；["all"] = 全部。</summary>
    public List<string> Targets { get; set; }
}

public class FavoriteRequest
{
    /// <summary>单个番号（如 VDD-100 / vdd100）。</summary>
    public string Code { get; set; }
    /// <summary>多个番号（批量添加/移除）。</summary>
    public List<string> Codes { get; set; }
}

public class PlayTabLoadRequest
{
    public bool ForceRefresh { get; set; }
    /// <summary>true = 只读取已有缓存；缓存不存在时直接返回空列表（cacheMiss），不启动后台扫描。</summary>
    public bool CacheOnly { get; set; }
}

/// <summary>PlayTab 多选播放：生成 .m3u 清单的文件列表（服务器本地路径）+ 客户端 OS。
/// os = "win" 时条目反解成盘符路径并经 HTTP 提供；mac 写本地临时文件。</summary>
public class PlaylistRequest
{
    public List<string> Files { get; set; } = new();
    public string? Os { get; set; }
}

public class FileRequest
{
    public string? File { get; set; }
}

public class CodePlayRequest
{
    public List<string> Codes { get; set; } = new();
}

public class DbSearchRequest
{
    public string? Keyword { get; set; }
}

public class RefreshCoverRequest
{
    public string? Code { get; set; }
    public string? Title { get; set; }
    public string? Url { get; set; }
    public string? CoverImage { get; set; }
    public string? Uuid { get; set; }
    public string? Infos { get; set; }
    public int? Site { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? FileNameWithoutExtension { get; set; }
}

public class OpenClashSwitchRequest
{
    public string? Group { get; set; }
    public string? Node { get; set; }
}

public class OpenClashDelayRequest
{
    public string? Node { get; set; }
}

public class DuplicateGenerateRequest
{
    public List<DuplicateGenerateGroup> Groups { get; set; } = new();
}

public class DuplicateGenerateGroup
{
    public string Code { get; set; } = "";
    public List<string> Files { get; set; } = new();
}

public class ThumbnailRequest
{
    public List<string> Files { get; set; } = new();
}

public class MonitorInputRequest
{
    public string Source { get; set; }
    /// <summary>true = 模拟显示器切换（跳过 m1ddc/命令，仅走完整流程并执行鼠标/键盘同步，供测试）。</summary>
    public bool Simulate { get; set; }
}

public class InputSyncUpdateRequest
{
    public bool Enabled { get; set; }
    public string MouseModel { get; set; }
    public string KeyboardModel { get; set; }
    public Dictionary<string, InputSyncChannelRequest> Mappings { get; set; }
}

public class InputSyncChannelRequest
{
    public int MouseChannel { get; set; }
    public int KeyboardChannel { get; set; }
}

public class D115ExistsRequest
{
    public List<string>? Codes { get; set; }
    public bool? Force { get; set; }
}

public class D115SessionSaveRequest
{
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
}

public class JavLibrarySessionSaveRequest
{
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? Source { get; set; }
}

public class D115DownloadUrlRequest
{
    public string? PickCode { get; set; }
}

public class D115OfflineEnqueueRequest
{
    public List<string>? Urls { get; set; }
}

public class D115OfflineResultRequest
{
    public string? BatchId { get; set; }
    public bool Ok { get; set; }
    public string? Msg { get; set; }
    public int Added { get; set; }
}

public class D115CloudLocalDeleteRequest
{
    public List<string>? Keys { get; set; }
    public bool DryRun { get; set; }
}

public class SharedClipboardPutRequest
{
    public string? Text { get; set; }
    public string? UpdatedBy { get; set; }
}

public class SubtitleReorderRequest
{
    public List<string>? Ids { get; set; }
}

public class SubtitleRemoveRequest
{
    public string? Id { get; set; }
}

public class SubtitleCleanupScanRequest
{
    public string? Path { get; set; }
    public bool AllDrives { get; set; }
}

public class SubtitleCleanupCleanRequest
{
    public List<Managers.SubtitleCleanupService.CleanupGroup>? Groups { get; set; }
}

public class PlayRecentPlayedRequest
{
    public List<string>? Files { get; set; }
}
