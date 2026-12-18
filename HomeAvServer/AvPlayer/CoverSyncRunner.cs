using JavLibraryCrawler;
using Managers;
using Managers.Helper;
using Managers.Settings;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 「补封面」作业：扫描所有受管驱动挂载根下的 keep / fin 文件夹（名称大小写不敏感），
/// 找出「缺封面」的视频（同目录下没有与视频同名的 .jpg/.jpeg/.png）作为分母；
/// 按文件名里的番号查 DB 封面 URL（cover_image 优先、pic_url 兜底），下载到视频所在目录，
/// 以「与视频同名 .jpg」落盘，播放器 / Infuse 可自动加载为封面。每完成一个更新一次进度。
/// 由 ManagementApi 经 OperationRunner 后台运行，进度经 GET /api/operation/{opId} 轮询。
/// </summary>
public static class CoverSyncRunner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private const int MaxParallel = 12;
    private const string UserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0 Safari/537.36";

    /// <summary>视为「已有封面」的扩展名（大小写不敏感）。</summary>
    private static readonly HashSet<string> CoverExts = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png" };

    // 联网兜底（DB 无封面URL 时搜 JavBus/JavLibrary）：限并发避免打爆站点；缓存 code→URL（空串=确认没有）
    private static readonly SemaphoreSlim SiteSearchGate = new(2);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SiteCoverCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed class CoverTask
    {
        public string VideoPath = "";
        public string JpgPath = "";
        public string Code = "";
    }

    /// <summary>
    /// 客户端本机服务注入：从服务器获取「番号→封面 URL」映射（客户端进程没有本地 DB）。
    /// 为空时走原服务器路径（JavLibraryServices.Database）。
    /// </summary>
    public static Func<IReadOnlyList<string>, CancellationToken, Task<Dictionary<string, string>>>? CoverMapProvider { get; set; }

    /// <summary>
    /// 客户端本机服务注入：DB 无封面时的联网兜底搜索（由服务器代为访问站点）。
    /// 为空时走原服务器路径（FileManager.SearchJavBusByCodeAsync / SearchJavLibraryByCodeAsync）。
    /// </summary>
    public static Func<string, CancellationToken, Task<string?>>? SiteCoverResolver { get; set; }

    /// <summary>单个封面任务的结果：ok / skip / fail + 原因（用于写日志）。</summary>
    private readonly record struct CoverResult(string Outcome, string Reason);

    public static async Task RunAsync(OperationStatus op, CancellationToken ct)
    {
        // 一次性列举全部 keep/fin 目录文件（SMB 下 3 万+ 文件很慢；回填/补缺/清孤儿共用同一份列表）
        var dirs = EnumerateKeepFinDirs().ToList();
        var dirFiles = new Dictionary<string, string[]>(StringComparer.Ordinal);
        op.CurrentInfo = $"扫描 keep/fin 目录（0/{dirs.Count}）…";
        op.Logs.Add(op.CurrentInfo);
        using (var gate = new SemaphoreSlim(4))
        {
            var done = 0;
            await Task.WhenAll(dirs.Select(async dir =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string[] files;
                    try { files = Directory.GetFiles(dir); } catch { files = Array.Empty<string>(); }
                    lock (dirFiles) dirFiles[dir] = files;
                    var d = Interlocked.Increment(ref done);
                    var driveName = Path.GetFileName(Path.GetDirectoryName(dir) ?? "") ?? "";
                    op.CurrentInfo = $"扫描 keep/fin 目录（{d}/{dirs.Count}）：{driveName}/{Path.GetFileName(dir)}";
                }
                finally { gate.Release(); }
            }));
        }

        // 0) 历史 -C 字幕版封面回填：XXX-C.mkv 缺封面但同目录有 XXX 封面时先复制为 XXX-C 封面
        var backfilled = BackfillSubtitleCovers(op, dirs, dirFiles, ct);
        if (backfilled > 0) op.Logs.Add($"已为 {backfilled} 个 -C 字幕版回填同名封面");

        // 1) 扫描：keep/fin 下缺封面的视频（分母）
        var tasks = ScanMissingCovers(dirs, dirFiles);
        op.Total = tasks.Count;
        op.Current = 0;
        op.CurrentInfo = $"扫描完成：keep/fin 下共 {tasks.Count} 个缺封面的视频";
        op.Logs.Add(op.CurrentInfo);
        if (tasks.Count == 0)
        {
            var orphan0 = CleanOrphanCovers(op, ct, dirs, dirFiles);
            op.CurrentInfo += $"；孤儿封面移入回收站 {orphan0} 个";
            if (orphan0 > 0) op.Logs.Add($"🧹 孤儿封面清理：{orphan0} 个 .jpg 已移入同目录 .trash");
            return;
        }

        // 2) 番号 → 封面 URL
        Dictionary<string, string> map;
        if (CoverMapProvider != null)
        {
            op.CurrentInfo = "正在从服务器读取数据库封面…";
            var codes = tasks.Select(t => t.Code).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            map = await CoverMapProvider(codes, ct) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            var db = JavLibraryServices.Database;
            if (db == null) throw new InvalidOperationException("数据库不可用（JavLibraryServices.Database 未初始化）");
            op.CurrentInfo = "正在读取数据库封面…";
            map = await db.GetAllCodeCovers();
        }
        op.Logs.Add($"DB 中可用封面 {map.Count} 个番号");

        // 3) 并发下载：每完成一个推进进度；失败/跳过原因先收集到并发队列，结束后写入 op.Logs（List 非线程安全）
        int ok = 0, skip = 0, fail = 0, processed = 0;
        var issues = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            await Parallel.ForEachAsync(
                tasks,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct },
                async (t, token) =>
                {
                    var r = await DownloadOneAsync(t, map, token);
                    if (r.Outcome == "ok") Interlocked.Increment(ref ok);
                    else if (r.Outcome == "skip") Interlocked.Increment(ref skip);
                    else Interlocked.Increment(ref fail);

                    var codeLabel = t.Code.Length == 0 ? "无番号" : t.Code;
                    if (r.Outcome == "fail")
                        issues.Enqueue($"❌ 失败：{Path.GetFileName(t.VideoPath)}（{codeLabel}）— {r.Reason}");
                    else if (r.Outcome == "skip" && r.Reason != "已存在")
                        issues.Enqueue($"⚠️ 跳过：{Path.GetFileName(t.VideoPath)}（{codeLabel}）— {r.Reason}");

                    var done = Interlocked.Increment(ref processed);
                    op.Current = done;
                    op.CurrentInfo = $"已处理 {done}/{tasks.Count}：成功 {Volatile.Read(ref ok)}，跳过 {Volatile.Read(ref skip)}，失败 {Volatile.Read(ref fail)}";
                });
        }
        catch (OperationCanceledException)
        {
            DrainIssues(op, issues);
            op.CurrentInfo = $"已停止（已处理 {Volatile.Read(ref processed)}/{tasks.Count}）";
            op.Logs.Add(op.CurrentInfo);
            return;
        }

        DrainIssues(op, issues);
        op.CurrentInfo = $"完成：成功 {ok}，跳过(无URL/已存在) {skip}，失败 {fail}";
        op.Logs.Add(op.CurrentInfo);

        // 4) 孤儿封面清理（keep/fin；先补封面再清理，避免误删刚补的封面）
        var orphan = CleanOrphanCovers(op, ct, dirs, dirFiles);
        op.CurrentInfo += $"；孤儿封面移入回收站 {orphan} 个";
        if (orphan > 0) op.Logs.Add($"🧹 孤儿封面清理：{orphan} 个 .jpg 已移入同目录 .trash");
    }

    private static bool IsSubtitleStem(string stem) =>
        !string.IsNullOrEmpty(stem) && stem.EndsWith("-C", StringComparison.OrdinalIgnoreCase);

    private static string FindSameNameCover(string dir, string stem)
    {
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png" })
        {
            try
            {
                var p = Path.Combine(dir, stem + ext);
                if (File.Exists(p) && new FileInfo(p).Length > 0) return p;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    private static bool LooksLikeCoverStem(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return false;
        if (Utility.AvCodeRegex.IsMatch(stem)) return true;
        if (IsSubtitleStem(stem) && Utility.AvCodeRegex.IsMatch(stem[..^2])) return true;
        return false;
    }

    /// <summary>遍历受管驱动的 keep/fin 目录，对每个 -C 视频回填同目录源视频的封面（幂等）。</summary>
    private static int BackfillSubtitleCovers(OperationStatus op, List<string> dirs, Dictionary<string, string[]> dirFiles, CancellationToken ct)
    {
        var count = 0;
        for (var di = 0; di < dirs.Count; di++)
        {
            var dir = dirs[di];
            ct.ThrowIfCancellationRequested();
            var driveName = Path.GetFileName(Path.GetDirectoryName(dir) ?? "") ?? "";
            op.CurrentInfo = $"回填 -C 字幕版封面（{di + 1}/{dirs.Count}）：{driveName}/{Path.GetFileName(dir)}…";
            if (!dirFiles.TryGetValue(dir, out var files)) continue;
            foreach (var file in files)
            {
                var ext = Path.GetExtension(file).TrimStart('.');
                if (ext.Length == 0 || !Utility.VideoExtensionSet.Contains(ext)) continue;
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!IsSubtitleStem(stem)) continue;
                if (HasCover(dir, stem)) continue;
                var baseStem = stem[..^2];
                if (string.IsNullOrWhiteSpace(baseStem)) continue;
                var srcCover = FindSameNameCover(dir, baseStem);
                if (srcCover == null) continue;
                try
                {
                    var dest = Path.ChangeExtension(Path.Combine(dir, stem), Path.GetExtension(srcCover));
                    if (!File.Exists(dest))
                    {
                        File.Copy(srcCover, dest);
                        count++;
                        op.Logs.Add($"📋 -C 封面回填：{Path.GetFileName(srcCover)} → {Path.GetFileName(dest)}");
                    }
                }
                catch (Exception ex)
                {
                    op.Logs.Add($"⚠️ -C 封面回填失败（{Path.GetFileName(file)}）：{ex.Message}");
                }
            }
        }
        return count;
    }

    /// <summary>清理 keep/fin 中同目录无同名视频（含 -C 视频）的孤儿 .jpg，移入同目录 .trash。</summary>
    private static int CleanOrphanCovers(OperationStatus op, CancellationToken ct, List<string> dirs, Dictionary<string, string[]> dirFiles)
    {
        var count = 0;
        for (var di = 0; di < dirs.Count; di++)
        {
            var dir = dirs[di];
            ct.ThrowIfCancellationRequested();
            if (!dirFiles.TryGetValue(dir, out var files)) continue;
            var driveName = Path.GetFileName(Path.GetDirectoryName(dir) ?? "") ?? "";
            op.CurrentInfo = $"清理孤儿封面（{di + 1}/{dirs.Count}）：{driveName}/{Path.GetFileName(dir)}…";
            var videoStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).TrimStart('.');
                if (ext.Length > 0 && Utility.VideoExtensionSet.Contains(ext))
                    videoStems.Add(Path.GetFileNameWithoutExtension(f));
            }
            // 目录为空/无任何视频（可能是挂载异常）时跳过，避免误删
            if (videoStems.Count == 0) continue;

            foreach (var f in files)
            {
                if (!string.Equals(Path.GetExtension(f), ".jpg", StringComparison.OrdinalIgnoreCase)) continue;
                var stem = Path.GetFileNameWithoutExtension(f);
                if (videoStems.Contains(stem)) continue;
                if (!LooksLikeCoverStem(stem)) continue;
                try
                {
                    var moved = Managers.Helper.TrashHelper.MoveToTrash(f);
                    if (moved != null)
                    {
                        count++;
                        op.Logs.Add($"🗑️ 孤儿封面 → {TrashHelper.TrashFolderName}：{Path.GetFileName(f)}");
                    }
                }
                catch (Exception ex)
                {
                    op.Logs.Add($"⚠️ 孤儿封面移入回收站失败（{Path.GetFileName(f)}）：{ex.Message}");
                }
            }
        }
        return count;
    }

    private static IEnumerable<string> EnumerateKeepFinDirs()
    {
        foreach (var drive in DriveConfigStore.Drives)
        {
            var mount = drive.MountPath;
            if (string.IsNullOrWhiteSpace(mount)) continue;
            string[] subdirs;
            try
            {
                if (!Directory.Exists(mount)) continue;
                subdirs = Directory.GetDirectories(mount);
            }
            catch { continue; }
            foreach (var dir in subdirs)
            {
                var folderName = Path.GetFileName(dir);
                if (folderName.Equals("keep", StringComparison.OrdinalIgnoreCase)
                    || folderName.Equals("fin", StringComparison.OrdinalIgnoreCase))
                    yield return dir;
            }
        }
    }

    /// <summary>把收集到的失败/跳过逐条写入日志（上限 1000 条，避免日志爆炸）。</summary>
    private static void DrainIssues(OperationStatus op, System.Collections.Concurrent.ConcurrentQueue<string> issues)
    {
        const int cap = 1000;
        var total = issues.Count;
        var n = 0;
        foreach (var line in issues)
        {
            if (n >= cap) break;
            op.Logs.Add(line);
            n++;
        }
        if (total > cap) op.Logs.Add($"…另有 {total - cap} 条失败/跳过未列出（日志上限 {cap}）");
    }

    /// <summary>枚举每个受管挂载根下名为 keep/fin 的直接子目录（大小写不敏感），收集缺封面的视频。</summary>
    private static List<CoverTask> ScanMissingCovers(List<string> dirs, Dictionary<string, string[]> dirFiles)
    {
        var list = new List<CoverTask>();
        foreach (var dir in dirs)
        {
            if (!dirFiles.TryGetValue(dir, out var files)) continue;

            foreach (var file in files)
            {
                {
                    var ext = Path.GetExtension(file).TrimStart('.');
                    if (ext.Length == 0 || !Utility.VideoExtensionSet.Contains(ext)) continue;

                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (HasCover(dir, stem)) continue;

                    list.Add(new CoverTask
                    {
                        VideoPath = file,
                        JpgPath = Path.Combine(dir, stem + ".jpg"),
                        Code = ExtractCode(Path.GetFileName(file)),
                    });
                }
            }
        }
        return list;
    }

    // 文件名开头的番号（KAAD-85 / XMOM-77 / MURIKURI-006 / T-28583 / UD-815R / T28-572 等）
    // 前缀允许字母后带数字（T28/T38 类），也允许单个字母（T-28583）。
    private static readonly Regex LeadingCode = new(@"^([A-Za-z]{1,10}\d{0,5}-\d{1,6}[A-Za-z]?)", RegexOptions.Compiled);

    private static string ExtractCode(string fileName)
    {
        var m = LeadingCode.Match(fileName);
        if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
        var m2 = Utility.AvCodeRegex.Match(fileName); // 兜底：文件名中段出现番号
        return m2.Success ? m2.Value.ToUpperInvariant() : "";
    }

    /// <summary>番号变体：NEOB-001 ↔ NEOB-0001、GCF-0004 ↔ GCF-004 等（数字位宽 1..5）。</summary>
    private static IEnumerable<string> CodeVariants(string code)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(code) && seen.Add(code)) yield return code;

        var m = Regex.Match(code, @"^(.*)-(\d+)([A-Za-z]*)$");
        if (!m.Success) yield break;
        var prefix = m.Groups[1].Value;
        var suffix = m.Groups[3].Value;
        if (!int.TryParse(m.Groups[2].Value, out var n)) yield break;

        foreach (var width in new[] { 1, 2, 3, 4, 5 })
        {
            var cand = $"{prefix}-{n.ToString("D" + width)}{suffix}";
            if (seen.Add(cand)) yield return cand;
        }
    }

    private static string LookupCoverFromMap(string code, Dictionary<string, string> map)
    {
        foreach (var v in CodeVariants(code))
        {
            if (map.TryGetValue(v, out var u) && !string.IsNullOrWhiteSpace(u)) return u;
        }
        return null;
    }

    /// <summary>单番号联网搜索预算：未启用组件时 30 秒；使用 FlareSolverr 组件时放宽到 150 秒（挑战通常需 20~60 秒）。</summary>
    private static int SiteSearchBudgetSeconds
    {
        get
        {
            var usesComponent = (CrawlerSetting.JavLibrarySteps?.Contains(SourceFetchStep.FlareSolverr) ?? false)
                || (CrawlerSetting.JavBusSteps?.Contains(SourceFetchStep.FlareSolverr) ?? false);
            return usesComponent ? 150 : 30;
        }
    }

    /// <summary>搜站点番号候选：原番号优先，其次数字补 3 位的变体（最多 2 个）。</summary>
    private static List<string> SiteCodeCandidates(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        var list = new List<string>();
        if (c.Length > 0) list.Add(c);

        var m = Regex.Match(c, @"^(.*)-(\d+)([A-Za-z]*)$");
        if (m.Success)
        {
            var digits = m.Groups[2].Value;
            if (digits.Length is 1 or 2 && int.TryParse(digits, out var n))
            {
                var padded = $"{m.Groups[1].Value}-{n.ToString("D3")}{m.Groups[3].Value}";
                if (!list.Contains(padded, StringComparer.OrdinalIgnoreCase)) list.Add(padded);
            }
        }
        return list;
    }

    /// <summary>DB 无封面URL 时联网搜 JavBus/JavLibrary（限并发 2 + 单番号 30 秒预算 + 结果缓存，含「确认没搜到」）。</summary>
    private static async Task<string> ResolveCoverFromSitesAsync(string code, CancellationToken ct)
    {
        if (SiteCoverCache.TryGetValue(code, out var cached))
            return string.IsNullOrEmpty(cached) ? null : cached;

        var budgetSeconds = SiteSearchBudgetSeconds;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
        var token = budget.Token;

        try
        {
            await SiteSearchGate.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            SiteCoverCache[code] = "";
            return null;
        }

        try
        {
            if (SiteCoverResolver != null)
            {
                try
                {
                    var injected = await SiteCoverResolver(code, token);
                    SiteCoverCache[code] = injected ?? "";
                    return string.IsNullOrWhiteSpace(injected) ? null : injected;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // 单番号预算耗尽
                    SiteCoverCache[code] = "";
                    return null;
                }
                catch
                {
                    SiteCoverCache[code] = "";
                    return null;
                }
            }

            foreach (var candidate in SiteCodeCandidates(code))
            {
                foreach (var bus in new[] { true, false })
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        var list = bus
                            ? await FileManager.SearchJavBusByCodeAsync(candidate, token)
                            : await FileManager.SearchJavLibraryByCodeAsync(candidate, token);
                        var hit = list?.FirstOrDefault(x =>
                            !string.IsNullOrWhiteSpace(x.PicUrl ?? x.CoverImage) &&
                            (string.Equals(x.Code, candidate, StringComparison.OrdinalIgnoreCase)
                             || (x.Code ?? "").Contains(candidate, StringComparison.OrdinalIgnoreCase)));
                        var cover = hit?.PicUrl ?? hit?.CoverImage;
                        if (!string.IsNullOrWhiteSpace(cover))
                        {
                            SiteCoverCache[code] = cover;
                            return cover;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        // 单番号预算耗尽
                        break;
                    }
                    catch
                    {
                        // 当前站点/候选失败，继续下一个
                    }
                }
                if (token.IsCancellationRequested) break;
            }
        }
        finally
        {
            SiteSearchGate.Release();
        }

        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        SiteCoverCache[code] = ""; // 标记「确认没搜到」，同一番号不再重复搜
        return null;
    }

    private static bool HasCover(string dir, string stem)
    {
        foreach (var ext in CoverExts)
        {
            try
            {
                var p = Path.Combine(dir, stem + ext);
                if (File.Exists(p) && new FileInfo(p).Length > 0) return true;
            }
            catch { /* 忽略单个文件探测异常 */ }
        }
        return false;
    }

    /// <summary>下载单个封面：无番号/DB 无 URL/已存在 → skip；成功 → ok；重试 3 次仍失败 → fail（带原因）。</summary>
    private static async Task<CoverResult> DownloadOneAsync(CoverTask t, Dictionary<string, string> map, CancellationToken ct)
    {
        if (t.Code.Length == 0) return new("skip", "无法识别番号");

        // 1) DB 封面表：精确 + 编号位数变体（NEOB-001↔NEOB-0001、GCF-0004↔GCF-004 等）
        var url = LookupCoverFromMap(t.Code, map);
        // 2) DB 没有 → 联网搜 JavBus/JavLibrary 兜底（限并发 + 缓存）
        if (string.IsNullOrWhiteSpace(url))
            url = await ResolveCoverFromSitesAsync(t.Code, ct);
        if (string.IsNullOrWhiteSpace(url))
            return new("skip", "DB 与 JavLibrary/JavBus 均无封面URL");

        try
        {
            if (File.Exists(t.JpgPath) && new FileInfo(t.JpgPath).Length > 0) return new("skip", "已存在");
        }
        catch { /* 探测失败则继续尝试下载 */ }

        // 防盗链：用封面 URL 的源站作 Referer（与 cover-sync.py 一致）
        var referer = "";
        var host = "";
        try
        {
            var u = new Uri(url);
            referer = $"{u.Scheme}://{u.Authority}/";
            host = u.Host;
        }
        catch { /* URL 异常则不带 Referer */ }

        var lastReason = "未知错误";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                if (referer.Length > 0) req.Headers.TryAddWithoutValidation("Referer", referer);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastReason = $"下载失败 HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}（{host}）";
                    await BackoffAsync(attempt, ct);
                    continue;
                }

                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length < 200)
                {
                    lastReason = $"下载内容过小（{bytes.Length} 字节，{host}）";
                    await BackoffAsync(attempt, ct);
                    continue;
                }

                try
                {
                    // 直接写目标 .jpg：File.Move 在超长文件名（SMB + 长 Unicode）上会 EINVAL；直写可成功。
                    await File.WriteAllBytesAsync(t.JpgPath, bytes, ct);
                    return new("ok", "");
                }
                catch (Exception ex)
                {
                    // 兜底：短临时名写入后 Copy 覆盖（避免部分写的原子性问题）
                    try
                    {
                        var tmp = Path.Combine(Path.GetDirectoryName(t.JpgPath) ?? "",
                                               ".cover_" + Guid.NewGuid().ToString("N") + ".part");
                        await File.WriteAllBytesAsync(tmp, bytes, ct);
                        File.Copy(tmp, t.JpgPath, true);
                        File.Delete(tmp);
                        return new("ok", "");
                    }
                    catch { }
                    var nameBytes = System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(t.JpgPath));
                    var reason = (ex.Message.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase) || nameBytes > 255)
                        ? $"目标封面文件名过长（{nameBytes} 字节，超过 255），SMB/文件系统拒绝创建；请在 Windows 端补封面或缩短文件名"
                        : $"写入封面失败：{ex.Message}";
                    return new("fail", reason);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastReason = $"下载异常：{ex.Message}";
                await BackoffAsync(attempt, ct);
            }
        }
        return new("fail", lastReason);
    }

    private static Task BackoffAsync(int attempt, CancellationToken ct) => Task.Delay(500 * (attempt + 1), ct);
}