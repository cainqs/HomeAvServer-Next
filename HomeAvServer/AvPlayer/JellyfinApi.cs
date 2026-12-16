using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace HomeAvServer.AvPlayer;

/// <summary>Jellyfin 兼容 API 的认证：token 派生 + 校验。</summary>
public static class JellyfinAuth
{
    private static string? _token;

    public static string Token => _token ?? "";

    /// <summary>启动时算一次确定性 token（重启不变，Infuse 缓存可用）；未配凭据抛错。</summary>
    public static void Initialize()
    {
        if (!string.IsNullOrWhiteSpace(JellyfinSetting.AccessToken))
        {
            _token = JellyfinSetting.AccessToken.Trim();
            return;
        }
        if (string.IsNullOrEmpty(JellyfinSetting.Username) || string.IsNullOrEmpty(JellyfinSetting.Password))
            throw new InvalidOperationException("Jellyfin 已启用但未配置 Username/Password（拒绝匿名启动）。");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(JellyfinSetting.Username + "\0" + JellyfinSetting.Password));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        var h = hex.Substring(0, 32);
        // GUID 格式（Infuse/Jellyfin 对 accessToken 期望 GUID 形态）
        _token = $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }

    private static readonly Regex TokenFromHeader = new(@"Token\s*=\s*""([^""]+)""", RegexOptions.Compiled);

    /// <summary>从 X-Emby-Token / X-Emby-Authorization / ?api_key= 提取 token 并定长比较。</summary>
    public static bool Verify(HttpContext ctx)
    {
        var expect = _token;
        if (string.IsNullOrEmpty(expect)) return false;

        string? provided = ctx.Request.Headers["X-Emby-Token"].ToString();
        if (string.IsNullOrEmpty(provided))
        {
            var auth = ctx.Request.Headers["X-Emby-Authorization"].ToString();
            if (!string.IsNullOrEmpty(auth))
            {
                var m = TokenFromHeader.Match(auth);
                if (m.Success) provided = m.Groups[1].Value;
            }
        }
        if (string.IsNullOrEmpty(provided))
        {
            // Emby 客户端常用 Authorization: MediaBrowser Client="...", Token="<token>" 传 token
            var authz = ctx.Request.Headers["Authorization"].ToString();
            if (!string.IsNullOrEmpty(authz))
            {
                var m = TokenFromHeader.Match(authz);
                if (m.Success) provided = m.Groups[1].Value;
            }
        }
        if (string.IsNullOrEmpty(provided))
        {
            foreach (var k in ctx.Request.Query.Keys)
            {
                if (string.Equals(k, "api_key", StringComparison.OrdinalIgnoreCase))
                {
                    provided = ctx.Request.Query[k].ToString();
                    break;
                }
            }
        }
        if (string.IsNullOrEmpty(provided))
        {
            var hdrs = ctx.Request.Headers
                .Where(h => h.Key.ToLowerInvariant().Contains("emby") || h.Key.ToLowerInvariant().Contains("token") || h.Key.ToLowerInvariant().Contains("auth"))
                .Select(h => $"{h.Key}={h.Value.ToString().Substring(0, Math.Min(60, h.Value.ToString().Length))}");
            Console.WriteLine($"[Jellyfin-diag] no token. headers=[{string.Join(" | ", hdrs)}]");
            return false;
        }

        var match = provided.Length == expect.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expect));
        if (!match)
        {
            Console.WriteLine($"[Jellyfin-diag] mismatch: provided.len={provided.Length} expect.len={expect.Length} provided.head='{provided.Substring(0, Math.Min(20, provided.Length))}'");
        }
        return match;
    }
}

/// <summary>Jellyfin/Emby 兼容 API 的路由（单入口，认证/LAN 集中）。</summary>
public sealed class JellyfinApi
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public async Task HandleAsync(HttpContext ctx)
    {
        var resp = ctx.Response;
        var req = ctx.Request;
        var method = req.Method.ToUpperInvariant();
        var path = req.Path.Value ?? "/";
        var remote = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

        // 诊断：记录完整请求（含 query 和 Accept header），帮助定位 Infuse 行为
        if (!remote.StartsWith("127.0.0.1") && !remote.StartsWith("::1"))
        {
            var accept = req.Headers["Accept"].ToString();
            var authz = req.Headers["Authorization"].ToString();
            Console.WriteLine($"[Jellyfin-diag] {method} {req.Path}{req.QueryString} Accept='{accept}' Auth='{authz.Substring(0, Math.Min(80, authz.Length))}'");
        }

        if (!JellyfinSetting.AllowNonLan && !IpUtil.IsLan(ctx.Connection.RemoteIpAddress))
        {
            resp.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // ---- 匿名端点 ----
        if (method == "OPTIONS")
        {
            resp.Headers["Allow"] = "GET, POST, HEAD, OPTIONS";
            resp.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (path.Equals("/System/Info/Public", StringComparison.OrdinalIgnoreCase)) { WriteSystemInfo(ctx); return; }
        if (path.Equals("/System/Ping", StringComparison.OrdinalIgnoreCase)) { resp.StatusCode = 200; await resp.WriteAsync("HomeAvServer", ctx.RequestAborted); return; }
        if (path.Equals("/Users/AuthenticateByName", StringComparison.OrdinalIgnoreCase) && method == "POST") { await AuthenticateAsync(ctx); return; }

        // ---- 认证端点 ----
        if (!JellyfinAuth.Verify(ctx))
        {
            resp.StatusCode = StatusCodes.Status401Unauthorized;
            await resp.WriteAsJsonAsync(new { error = "Unauthorized" }, ctx.RequestAborted);
            return;
        }

        if (path.Equals("/System/Info", StringComparison.OrdinalIgnoreCase)) { WriteSystemInfo(ctx); return; }
        if (path.Equals("/Plugins", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted); return; }
        if (path.Equals("/Packages", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted); return; }
        if (path.Equals("/Library/VirtualFolders", StringComparison.OrdinalIgnoreCase) || path.Equals("/Library/MediaFolders", StringComparison.OrdinalIgnoreCase))
        {
            var vf = new object[]
            {
                new {
                    Name = JellyfinSetting.LibraryName,
                    Locations = new[] { "/" + JellyfinSetting.LibraryName },
                    CollectionType = "movies",
                    ItemId = CatalogSnapshot.LibraryId,
                    PrimaryImageItemId = CatalogSnapshot.LibraryId,
                    LibraryOptions = new { EnablePhotos = false, EnableRealtimeMonitor = false, SaveLocalMetadata = false, EnableInternetProviders = false, AutomaticRefreshIntervalDays = 0, PreferredMetadataLanguage = "", ContentType = "movies" }
                }
            };
            JellyfinJson.Write(ctx, vf);
            return;
        }
        if (path.StartsWith("/InfuseSync/", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted); return; }
        if (path.Equals("/Items/Filters", StringComparison.OrdinalIgnoreCase) || path.Equals("/Items/Filters2", StringComparison.OrdinalIgnoreCase))
        {
            JellyfinJson.Write(ctx, new
            {
                Genres = Array.Empty<string>(),
                Studios = Array.Empty<string>(),
                Tags = Array.Empty<string>(),
                Years = Array.Empty<int>(),
                OfficialRatings = Array.Empty<string>()
            });
            return;
        }
        if (path.Equals("/Genres", StringComparison.OrdinalIgnoreCase) || path.Equals("/Studios", StringComparison.OrdinalIgnoreCase) || path.Equals("/Providers", StringComparison.OrdinalIgnoreCase))
        {
            await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted);
            return;
        }
        if (path.Equals("/Sessions", StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (path.Equals("/Persons", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/Persons/", StringComparison.OrdinalIgnoreCase)) { await WritePersonsAsync(ctx); return; }
        if (path.StartsWith("/DisplayPreferences", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/Branding", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(new { }, ctx.RequestAborted); return; }
        if (path.Equals("/UserViews", StringComparison.OrdinalIgnoreCase)
            || (method == "GET" && path.EndsWith("/Views", StringComparison.OrdinalIgnoreCase)))
        { WriteViews(ctx); return; }
        if (method == "GET" && path.EndsWith("/GroupingOptions", StringComparison.OrdinalIgnoreCase))
        {
            // 返回库分组选项（Jellyfin 语义：库列表），Infuse 据此提供分组入口
            var opts = new object[] { new { Name = JellyfinSetting.LibraryName, Id = CatalogSnapshot.LibraryId.Replace("-", "") } };
            JellyfinJson.Write(ctx, opts);
            return;
        }
        if (path.StartsWith("/Shows/", StringComparison.OrdinalIgnoreCase)) { await WriteEmptyItemsAsync(ctx); return; }
        if (path.StartsWith("/MediaSegments/", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted); return; }
        if (path.EndsWith("/LocalTrailers", StringComparison.OrdinalIgnoreCase)) { await resp.WriteAsJsonAsync(Array.Empty<object>(), ctx.RequestAborted); return; }
        if (path.Contains("/Items/Resume", StringComparison.OrdinalIgnoreCase) || path.Contains("/Items/Latest", StringComparison.OrdinalIgnoreCase)) { await WriteEmptyItemsAsync(ctx); return; }
        if (path.StartsWith("/Users/", StringComparison.OrdinalIgnoreCase) && path.Contains("/Items", StringComparison.OrdinalIgnoreCase))
        {
            var parentId = ExtractItemsParentId(path);
            if (parentId.Length == 0)
                await WriteItemsAsync(ctx, "");        // 空 id → 列表（根）
            else
                await WriteItemAsync(ctx, parentId);   // 具体 id → 单 item 详情
            return;
        }
        if (path.Equals("/Items", StringComparison.OrdinalIgnoreCase)) { await WriteItemsAsync(ctx, ""); return; }
        if (path.Equals("/Users/Me", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/Users/", StringComparison.OrdinalIgnoreCase))
        { await WriteUserStubAsync(ctx); return; }

        // /Items/{id}/PlaybackInfo
        if (method == "POST" && path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
        {
            var id = Seg(path, "/Items/", "/PlaybackInfo");
            await WritePlaybackInfoAsync(ctx, id); return;
        }
        // /Videos/{id}/stream[.ext]
        if (method is "GET" or "HEAD" && path.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase) && path.Contains("/stream", StringComparison.OrdinalIgnoreCase))
        {
            var vid = Seg(path, "/Videos/", "/stream");
            await WriteStreamFileAsync(ctx, vid); return;
        }
        // /Items/{id}/Images/{kind}
        if (method == "GET" && path.StartsWith("/Items/", StringComparison.OrdinalIgnoreCase) && path.Contains("/Images/", StringComparison.OrdinalIgnoreCase))
        {
            var iid = Seg(path, "/Items/", "/Images/");
            await WriteImageAsync(ctx, iid); return;
        }
        // /Items/{id}/SpecialFeatures（本库无特别收录 → 空列表，避免 404 让 Infuse 误判索引失败）
        if (method == "GET" && path.StartsWith("/Items/", StringComparison.OrdinalIgnoreCase)
            && path.Contains("/SpecialFeatures", StringComparison.OrdinalIgnoreCase))
        {
            await WriteEmptyItemsAsync(ctx);
            return;
        }
        // /Items/{id}
        if (method == "GET" && path.StartsWith("/Items/", StringComparison.OrdinalIgnoreCase))
        {
            var iid = path.Substring("/Items/".Length);
            await WriteItemAsync(ctx, iid); return;
        }
        // /Sessions/* 上报端点 → 204 stub
        if (path.StartsWith("/Sessions/", StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (path.StartsWith("/DisplayPreferences", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/System/", StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        resp.StatusCode = StatusCodes.Status404NotFound;
        await resp.WriteAsJsonAsync(new { error = "Not found" }, ctx.RequestAborted);
    }

    // ---------------- helpers ----------------

    private static string Seg(string path, string before, string after)
    {
        var a = path.IndexOf(before, StringComparison.OrdinalIgnoreCase);
        var b = path.IndexOf(after, StringComparison.OrdinalIgnoreCase);
        if (a < 0 || b < 0 || b <= a) return "";
        return path.Substring(a + before.Length, b - a - before.Length);
    }

    /// <summary>从 legacy 路径 /Users/{uid}/Items/{parentId} 提取 parentId（尾部斜杠去掉）。</summary>
    private static string ExtractItemsParentId(string path)
    {
        var idx = path.IndexOf("/Items", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        return path.Substring(idx + "/Items".Length).Trim('/');
    }

    /// <summary>归一化 id：去掉连字符并小写，兼容 GUID 的 D 格式(带连字符)与 N 格式(无连字符)。</summary>
    private static string NormId(string id) => (id ?? "").Replace("-", "");

    private static CatalogSnapshot? Snap() => JellyfinCatalog.Current;

    private void WriteSystemInfo(HttpContext ctx)
    {
        var host = ctx.Request.Host.Value;
        var scheme = ctx.Request.Scheme;
        var info = new SystemInfoDto
        {
            ServerName = JellyfinSetting.ServerName,
            ProductName = "HomeAvServer",
            Id = CatalogSnapshot.ServerId,
            OperatingSystem = Environment.OSVersion.Platform.ToString(),
            LocalAddress = $"{scheme}://{host}",
        };
        JellyfinJson.Write(ctx, info);
    }

    private void WriteViews(HttpContext ctx)
    {
        JellyfinJson.Write(ctx, new QueryResultDto { Items = new List<BaseItemDto> { ToLibraryDto() }, TotalRecordCount = 1 });
    }

    private async Task WriteEmptyItemsAsync(HttpContext ctx)
    {
        await ctx.Response.WriteAsJsonAsync(new QueryResultDto(), JellyfinJson.Options, ctx.RequestAborted);
    }

    private async Task WritePersonsAsync(HttpContext ctx)
    {
        var snap = Snap();
        if (snap == null) { JellyfinJson.Write(ctx, new QueryResultDto()); return; }
        var q = ctx.Request.Query;
        var limitStr = q["Limit"].ToString();
        var limit = limitStr.Length == 0 ? snap.SortedActorNames.Count : Math.Clamp(Int32From(limitStr, 100), 1, 10000);
        var persons = snap.SortedActorNames.Take(limit)
            .Select(name => new PersonDto { Name = name, Id = JellyfinCatalog.StableId("person:" + name), Type = "Person" })
            .ToList();
        await ctx.Response.WriteAsJsonAsync(new { Items = persons, TotalRecordCount = snap.SortedActorNames.Count }, JellyfinJson.Options, ctx.RequestAborted);
    }

    private async Task WriteUserStubAsync(HttpContext ctx)
    {
        var user = new UserDto { Id = CatalogSnapshot.UserId, Name = JellyfinSetting.Username };
        await ctx.Response.WriteAsJsonAsync(user, JellyfinJson.Options, ctx.RequestAborted);
    }

    private async Task AuthenticateAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        string username = "", pw = "";
        var keys = new List<string>();
        try
        {
            using var sr = new StreamReader(req.Body);
            var body = await sr.ReadToEndAsync(ctx.RequestAborted);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            foreach (var prop in doc.RootElement.EnumerateObject()) keys.Add(prop.Name);
            if (doc.RootElement.TryGetProperty("Username", out var u)) username = u.GetString() ?? "";
            if (username.Length == 0 && doc.RootElement.TryGetProperty("UserName", out var u2)) username = u2.GetString() ?? "";
            if (username.Length == 0 && doc.RootElement.TryGetProperty("Name", out var n)) username = n.GetString() ?? "";

            if (doc.RootElement.TryGetProperty("Pw", out var p)) pw = p.GetString() ?? "";
            if (pw.Length == 0 && doc.RootElement.TryGetProperty("Password", out var p2)) pw = p2.GetString() ?? "";
        }
        catch { /* 空/坏 body → 401 */ }

        var ok = !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(pw)
            && username == JellyfinSetting.Username
            && pw.Length == JellyfinSetting.Password.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pw), Encoding.UTF8.GetBytes(JellyfinSetting.Password));

        if (!ok)
        {
            Log.Debug($"[Jellyfin] auth fail: username='{username}' pwLen={pw.Length} keys=[{string.Join(",", keys)}]");
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "Invalid username or password" }, ctx.RequestAborted);
            return;
        }

        var auth = new AuthResultDto
        {
            User = new UserDto { Id = CatalogSnapshot.UserId, Name = JellyfinSetting.Username, ServerId = CatalogSnapshot.ServerId, ServerName = JellyfinSetting.ServerName },
            AccessToken = JellyfinAuth.Token,
            ServerId = CatalogSnapshot.ServerId,
        };
        JellyfinJson.Write(ctx, auth);
    }

    // ---------------- /Items ----------------

    private async Task WriteItemsAsync(HttpContext ctx, string parentIdFromPath = "")
    {
        var snap = Snap();
        if (snap == null) { JellyfinJson.Write(ctx, new QueryResultDto()); return; }

        var q = ctx.Request.Query;
        var parentId = parentIdFromPath;
        if (parentId.Length == 0) parentId = q["parentId"].ToString();
        if (parentId.Length == 0) parentId = q["ParentId"].ToString();
        var recursive = IsTrue(q["Recursive"]) || IsTrue(q["recursive"]);
        var searchTerm = q["searchTerm"].ToString();
        if (searchTerm.Length == 0) searchTerm = q["SearchTerm"].ToString();
        var sortBy = q["SortBy"].ToString();
        var sortOrder = q["SortOrder"].ToString();
        var includeTypes = q["IncludeItemTypes"].ToString();
        var startIndex = Int32From(q["StartIndex"], 0);
        var limitStr = q["Limit"].ToString();
        // 无 Limit 参数时返回全部；limit=0 表示「只要总数」（Items 返回空）；其余按分页。
        var limitRaw = limitStr.Length == 0 ? int.MaxValue : Int32From(limitStr, JellyfinSetting.ItemLimitDefault);
        var limit = limitRaw <= 0 ? 0 : Math.Clamp(limitRaw, 1, JellyfinSetting.ItemLimitMax);

        // 1) 选集合
        List<BaseItemDto> source;
        var personIds = q["PersonIds"].ToString();
        var personIdSet = string.IsNullOrEmpty(personIds)
            ? null
            : personIds.Split(',').Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (NormId(parentId) == NormId(CatalogSnapshot.LibraryId))
        {
            // 平铺：库下直接是全部电影（海报墙），可按演员筛选
            var movies = snap.AllMovies;
            if (personIdSet != null)
                movies = movies.Where(m => m.Actors.Any(a => personIdSet.Contains(JellyfinCatalog.StableId("person:" + a)))).ToList();
            source = movies.Select(ToMovieDto).ToList();
        }
        else if (snap.Folders.Any(f => NormId(f.Id) == NormId(parentId)))
        {
            var folder = snap.Folders.First(f => NormId(f.Id) == NormId(parentId));
            var movies = folder.Movies;
            if (personIdSet != null)
                movies = movies.Where(m => m.Actors.Any(a => personIdSet.Contains(JellyfinCatalog.StableId("person:" + a)))).ToList();
            source = movies.Select(ToMovieDto).ToList();
        }
        else
        {
            // 无 parentId（根 /Users/{uid}/Items）：返回库 CollectionFolder（小响应），Infuse 据此递归
            source = new List<BaseItemDto> { ToLibraryDto() };
        }

        // 1.5) 类型过滤：本库全部按「电影」暴露；请求 Season/Episode 等时应返回空，
        //      否则 Infuse 会把电影当成剧集/季索引来解析，导致「获取索引失败」。
        if (!string.IsNullOrEmpty(includeTypes))
        {
            var wanted = includeTypes.Split(',')
                .Select(x => x.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!wanted.Contains("Movie") && !wanted.Contains("Video"))
                source = new List<BaseItemDto>();
        }

        // 2) 搜索
        if (!string.IsNullOrEmpty(searchTerm))
        {
            var t = searchTerm.Trim();
            source = source.Where(d =>
                (d.Name ?? "").Contains(t, StringComparison.OrdinalIgnoreCase)
                || (d.OriginalTitle ?? "").Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // 3) 排序
        if (sortBy.Equals("Random", StringComparison.OrdinalIgnoreCase))
        {
            Shuffle(source);
        }
        else if (sortBy.Equals("ProductionYear", StringComparison.OrdinalIgnoreCase) || sortBy.Equals("DateCreated", StringComparison.OrdinalIgnoreCase))
        {
            source = source.OrderBy(d => d.ProductionYear ?? 0).ToList();
        }
        else
        {
            source = source.OrderBy(d => d.SortName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (!sortBy.Equals("Random", StringComparison.OrdinalIgnoreCase)
            && sortOrder.Equals("Descending", StringComparison.OrdinalIgnoreCase))
        {
            source.Reverse();
        }

        // 4) 分页
        var total = source.Count;
        var page = source.Skip(startIndex).Take(limit).ToList();
        JellyfinJson.Write(ctx, new QueryResultDto { Items = page, TotalRecordCount = total });
    }

    private async Task WriteItemAsync(HttpContext ctx, string id)
    {
        var snap = Snap();
        if (snap == null) { ctx.Response.StatusCode = 404; return; }
        var nid = NormId(id);
        if (nid == NormId(CatalogSnapshot.LibraryId))
        {
            JellyfinJson.Write(ctx, ToLibraryDto());
            return;
        }
        var folder = snap.Folders.FirstOrDefault(f => NormId(f.Id) == nid);
        if (folder != null)
        {
            JellyfinJson.Write(ctx, ToFolderDto(folder));
            return;
        }
        if (snap.MovieById.TryGetValue(id, out var m))
        {
            JellyfinJson.Write(ctx, ToMovieDto(m));
            return;
        }
        var movie = snap.AllMovies.FirstOrDefault(x => NormId(x.Id) == nid);
        if (movie != null)
        {
            JellyfinJson.Write(ctx, ToMovieDto(movie));
            return;
        }
        ctx.Response.StatusCode = 404;
    }

    private async Task WritePlaybackInfoAsync(HttpContext ctx, string id)
    {
        var snap = Snap();
        if (snap == null || !snap.MovieById.TryGetValue(id, out var m)) { ctx.Response.StatusCode = 404; return; }
        var token = JellyfinAuth.Token;
        var src = new MediaSourceDto
        {
            Id = m.Id,
            Path = m.Path,
            Container = m.Container,
            Size = m.SizeBytes,
            Name = m.DisplayTitle,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = false,
            IsRemote = false,
            DirectStreamUrl = $"/Videos/{m.Id}/stream?static=true&api_key={Uri.EscapeDataString(token)}",
            DefaultMediaSourceId = m.Id,
        };
        var info = new PlaybackInfoDto
        {
            MediaSources = new List<MediaSourceDto> { src },
            PlaySessionId = Guid.NewGuid().ToString(),
        };
        JellyfinJson.Write(ctx, info);
    }

    // 用 Results.File 支持 Range/206/HEAD
    private async Task WriteStreamFileAsync(HttpContext ctx, string id)
    {
        var snap = Snap();
        if (snap == null) { ctx.Response.StatusCode = 404; return; }
        var nid = NormId(id);
        snap.MovieById.TryGetValue(id, out var m);
        m ??= snap.AllMovies.FirstOrDefault(x => NormId(x.Id) == nid);
        m ??= snap.AllMovies.FirstOrDefault(x => string.Equals(x.Code, id, StringComparison.OrdinalIgnoreCase));
        if (m == null || string.IsNullOrEmpty(m.Path) || !File.Exists(m.Path))
        {
            // 文件已改名/不存在 → 404（不要让 Results.File 抛 500，否则 Infuse 认为索引/播放失败）
            ctx.Response.StatusCode = 404;
            return;
        }
        var ct = MediaTypes.Get(m.Path);
        // 用 Results.File 让 ASP.NET 处理 Range/206/HEAD
        var result = Microsoft.AspNetCore.Http.Results.File(m.Path, ct, enableRangeProcessing: true);
        await result.ExecuteAsync(ctx);
    }

    private async Task WriteImageAsync(HttpContext ctx, string id)
    {
        var snap = Snap();
        if (snap == null || !snap.MovieById.TryGetValue(id, out var m)) { ctx.Response.StatusCode = 404; return; }

        var jpg = Path.ChangeExtension(m.Path, ".jpg");
        if (File.Exists(jpg))
        {
            ctx.Response.ContentType = "image/jpeg";
            await ctx.Response.SendFileAsync(jpg, ctx.RequestAborted);
            return;
        }
        // 回退远程封面 URL
        if (!string.IsNullOrEmpty(m.CoverRemoteUrl))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, m.CoverRemoteUrl);
                try { var u = new Uri(m.CoverRemoteUrl); req.Headers.Referrer = new Uri($"{u.Scheme}://{u.Host}/"); } catch { }
                using var resp = await _http.SendAsync(req, ctx.RequestAborted);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ctx.RequestAborted);
                    ctx.Response.ContentType = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                    ctx.Response.ContentLength = bytes.Length;
                    await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
                    return;
                }
            }
            catch { }
        }
        ctx.Response.StatusCode = 404;
    }

    // ---------------- DTO 映射 ----------------

    private static BaseItemDto ToMovieDto(MovieEntry m)
    {
        var people = new List<PersonDto>();
        foreach (var a in m.Actors)
            if (!string.IsNullOrWhiteSpace(a)) people.Add(new PersonDto { Name = a, Id = JellyfinCatalog.StableId("person:" + a), Type = "Actor" });
        if (!string.IsNullOrWhiteSpace(m.Director)) people.Add(new PersonDto { Name = m.Director, Id = JellyfinCatalog.StableId("person:" + m.Director), Type = "Director" });

        var studios = new List<StudioDto>();
        if (!string.IsNullOrWhiteSpace(m.Publisher)) studios.Add(new StudioDto { Name = m.Publisher });
        if (!string.IsNullOrWhiteSpace(m.Studio) && m.Studio != m.Publisher) studios.Add(new StudioDto { Name = m.Studio });

        var images = m.HasLocalCover ? new Dictionary<string, string> { ["Primary"] = m.Id } : new Dictionary<string, string>();

        return new BaseItemDto
        {
            Id = m.Id,
            Name = m.Code,
            OriginalTitle = m.DisplayTitle,
            SortName = m.Code,
            ServerId = CatalogSnapshot.ServerId,
            Etag = m.Id,
            LocationType = "FileSystem",
            Type = "Movie",
            MediaType = "Video",
            Path = m.Path,
            ParentId = CatalogSnapshot.LibraryId,
            IndexNumber = m.IndexNumber > 0 ? m.IndexNumber : null,
            ProductionYear = m.ProductionYear,
            Genres = m.Genres.Count > 0 ? m.Genres : null,
            Studios = studios.Count > 0 ? studios : null,
            People = people.Count > 0 ? people : null,
            ImageTags = images,
            UserData = new UserDataDto { Key = m.Id },
            Overview = "",
            IsFolder = false,
            Container = m.Container,
            Size = m.SizeBytes,
            MediaSources = new List<MediaSourceDto>
            {
                new MediaSourceDto
                {
                    Id = m.Id,
                    Path = m.Path,
                    Container = m.Container,
                    Size = m.SizeBytes,
                    Name = m.DisplayTitle,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = true,
                    SupportsTranscoding = false,
                    IsRemote = false,
                    DefaultMediaSourceId = m.Id,
                    DirectStreamUrl = $"/Videos/{m.Id}/stream?static=true&api_key={Uri.EscapeDataString(JellyfinAuth.Token)}",
                    MediaStreams = new List<MediaStreamDto>
                    {
                        new MediaStreamDto { Type = "Video", Index = 0, IsDefault = true, Codec = "h264" },
                        new MediaStreamDto { Type = "Audio", Index = 1, IsDefault = true, Codec = "aac" },
                    },
                }
            },
        };
    }

    private static BaseItemDto ToLibraryDto()
    {
        var snap = JellyfinCatalog.Current;
        return new BaseItemDto
        {
            Id = CatalogSnapshot.LibraryId,
            Name = JellyfinSetting.LibraryName,
            Type = "CollectionFolder",
            CollectionType = "movies",
            MediaType = "Folder",
            Path = "/" + JellyfinSetting.LibraryName,
            IsFolder = true,
            ServerId = CatalogSnapshot.ServerId,
            LocationType = "FileSystem",
            ImageTags = new Dictionary<string, string> { ["Primary"] = CatalogSnapshot.LibraryId },
            UserData = new UserDataDto { Key = CatalogSnapshot.LibraryId },
            ChildCount = snap?.AllMovies.Count ?? 0,
            RecursiveItemCount = snap?.AllMovies.Count ?? 0,
        };
    }

    private static BaseItemDto ToFolderDto(FolderEntry f)
    {
        return new BaseItemDto
        {
            Id = f.Id,
            Name = f.Name,
            Type = "Folder",
            MediaType = "Folder",
            Path = f.Path,
            ParentId = CatalogSnapshot.LibraryId,
            ServerId = CatalogSnapshot.ServerId,
            LocationType = "FileSystem",
            IsFolder = true,
            ImageTags = new Dictionary<string, string>(),
            UserData = new UserDataDto { Key = f.Id },
            ChildCount = f.Movies.Count,
            RecursiveItemCount = f.Movies.Count,
        };
    }

    // ---------------- 小工具 ----------------

    private static bool IsTrue(string? v) => v != null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1");

    private static int Int32From(string v, int def) => int.TryParse(v, out var n) ? n : def;

    private static void Shuffle<T>(List<T> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}