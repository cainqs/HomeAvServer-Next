using JavLibraryCrawler.Services;

namespace JavLibraryCrawler;

/// <summary>
/// javlibrary 服务的静态定位器，供 Managers（FileManager）直接代码调用，替代原先的 HTTP API 调用。
/// 宿主在启动成功后调用 <see cref="Initialize"/> 完成赋值；未初始化或启动瞬时连不上时各属性为 null，
/// 调用方（FileManager）需自行判空降级。
/// <para>为避免「启动瞬间 DB/Redis 短暂不可达 → 静态定位器永久为 null」的问题，属性改为**懒解析自愈**：
/// 只要宿主注入过 IServiceProvider，后续每次访问若仍为 null 都会尝试重新解析（DI 会重试构造失败的单例）。</para>
/// </summary>
public static class JavLibraryServices
{
    private static IServiceProvider? _sp;

    private static RedisCacheService? _redis;
    private static DatabaseService? _database;
    private static AvFileIndexService? _avFiles;
    private static JavLibraryService? _javLibrary;
    private static JavBusService? _javBus;
    private static FileRenameService? _rename;
    private static MagnetSearchService? _magnet;
    private static CrawlService? _crawl;

    /// <summary>一次性解析并缓存各服务实例；单个服务解析失败不抛错（留待后续懒解析重试）。</summary>
    public static void Initialize(IServiceProvider sp)
    {
        _sp = sp;
        _redis = SafeGet<RedisCacheService>();
        _database = SafeGet<DatabaseService>();
        _avFiles = SafeGet<AvFileIndexService>();
        _javLibrary = SafeGet<JavLibraryService>();
        _javBus = SafeGet<JavBusService>();
        _rename = SafeGet<FileRenameService>();
        _magnet = SafeGet<MagnetSearchService>();
        _crawl = SafeGet<CrawlService>();
    }

    private static T? SafeGet<T>() where T : class
    {
        try { return _sp?.GetService(typeof(T)) as T; }
        catch { return null; }
    }

    /// <summary>从根 ServiceProvider 懒解析服务（供缓存刷新等静态辅助类使用）。</summary>
    public static T? GetService<T>() where T : class => SafeGet<T>();

    public static RedisCacheService? Redis
    {
        get { if (_redis == null) _redis = SafeGet<RedisCacheService>(); return _redis; }
        private set => _redis = value;
    }
    public static DatabaseService? Database
    {
        get { if (_database == null) _database = SafeGet<DatabaseService>(); return _database; }
        private set => _database = value;
    }
    public static AvFileIndexService? AvFiles
    {
        get { if (_avFiles == null) _avFiles = SafeGet<AvFileIndexService>(); return _avFiles; }
        private set => _avFiles = value;
    }
    public static JavLibraryService? JavLibrary
    {
        get { if (_javLibrary == null) _javLibrary = SafeGet<JavLibraryService>(); return _javLibrary; }
        private set => _javLibrary = value;
    }
    public static JavBusService? JavBus
    {
        get { if (_javBus == null) _javBus = SafeGet<JavBusService>(); return _javBus; }
        private set => _javBus = value;
    }
    public static FileRenameService? Rename
    {
        get { if (_rename == null) _rename = SafeGet<FileRenameService>(); return _rename; }
        private set => _rename = value;
    }
    public static MagnetSearchService? Magnet
    {
        get { if (_magnet == null) _magnet = SafeGet<MagnetSearchService>(); return _magnet; }
        private set => _magnet = value;
    }
    public static CrawlService? Crawl
    {
        get { if (_crawl == null) _crawl = SafeGet<CrawlService>(); return _crawl; }
        private set => _crawl = value;
    }
}
