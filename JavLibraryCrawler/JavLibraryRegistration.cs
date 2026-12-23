using JavLibraryCrawler.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace JavLibraryCrawler;

/// <summary>
/// javlibrary 全量功能的“组装入口”，供宿主（HomeAvServer / HomeAvServerHeadless）调用。
/// 原 Program.cs 的启动逻辑全部迁移到这里：服务注册、中间件、网页路由、后台定时任务。
/// </summary>
public static class JavLibraryRegistration
{
    /// <summary>
    /// 注册 javlibrary 全部服务（原 Program.cs 的 Add* 部分）。
    /// </summary>
    public static IServiceCollection AddJavLibrary(this IServiceCollection services)
    {
        // 仅 API 控制器（网页 UI 已迁移到统一 React 前端，不再需要 Razor 视图）
        services.AddControllers()
            .AddApplicationPart(typeof(JavLibraryRegistration).Assembly);

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen();
        services.AddHttpClient();

        // CORS：管理端/播放端 React UI 从 3000/3100/3200 等不同端口跨源调用 API，
        // 前端 fetch 不使用 cookie/凭据（token 走 query string），故放开来源但**不带凭证**。
        // 注意：AllowCredentials + 任意来源 的组合会被现代浏览器拒绝，且属安全风险，勿恢复。
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                policy.AllowAnyOrigin()
                      .AllowAnyMethod()
                      .AllowAnyHeader();
            });
        });

        // 业务服务
        services.AddSingleton<RedisCacheService>();
        services.AddSingleton<DatabaseService>();
        services.AddSingleton<JavLibraryService>();
        services.AddSingleton<JavBusService>();
        // 以 ISourceFetcher 暴露同一单例（工厂取回具体单例，避免重复实例导致 cookie/UA 状态分叉）
        services.AddSingleton<ISourceFetcher>(sp => sp.GetRequiredService<JavLibraryService>());
        services.AddSingleton<ISourceFetcher>(sp => sp.GetRequiredService<JavBusService>());
        // 来源注册表：把配置的 EnabledSources 有序清单解析成可用 fetcher
        services.AddSingleton<SourceFetcherRegistry>();
        services.AddSingleton<MagnetSearchService>();
        services.AddSingleton<HtmlSampleService>();
        services.AddSingleton<BarkPushService>();
        services.AddSingleton<CrawlService>();
        services.AddSingleton<FileRenameService>();
        services.AddSingleton<ProxySwitchService>();
        // 远程电源 / WOL 已统一到 Managers.Helper.PowerControlService（宿主注册 PowerHostGate 门禁），
        // 旧 WakeOnLanService/WakeOnLanController 已移除。
        services.AddSingleton<NetworkShutdownService>();

        // 后台定时任务
        services.AddSingleton<CrawlBackgroundService>();

        // AV 文件索引（Everything 本地 + 115 网盘 → Redis，启动时 + 每 2 小时同步）
        services.AddSingleton<EverythingService>();
        services.AddSingleton<AvFileIndexService>();
        services.AddSingleton<AvFileSyncService>();

        return services;
    }

    /// <summary>
    /// 挂载 javlibrary 的中间件与路由（原 Program.cs 的 app.Use*/Map* 部分）。
    /// 网页界面挂到 /crawler 子路径，全部 API 保留在 /api/*。
    /// </summary>
    public static WebApplication MapJavLibraryEndpoints(this WebApplication app)
    {
        // javlibrary 静态资源（site.css 等）由宿主拷贝到 wwwroot/crawler 下，挂到 /crawler
        var crawlerRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "crawler");
        if (Directory.Exists(crawlerRoot))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(crawlerRoot),
                RequestPath = "/crawler",
                ServeUnknownFileTypes = false
            });
        }

        // Swagger（javlibrary API 文档，地址 /swagger）
        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "JavLibrary API v1");
        });

        app.UseRouting();
        app.UseCors();

        // 全部 /api/* 控制器
        app.MapControllers();

        return app;
    }

    /// <summary>
    /// 启动后台定时任务（爬虫 + AV 文件索引同步），并持续保活。
    /// 每个服务异常退出都带指数退避自动重启（含启动即崩），绝不静默消亡。
    /// 失败仅记日志，不拖累宿主启动。
    /// </summary>
    public static void StartBackgroundServices(IServiceProvider sp)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("JavLibraryCrawler.Startup");

        // 内置搜索预热（跨平台本地文件系统扫描；避免首个搜索请求等待枚举）
        if (EverythingService.UseBuiltin) EverythingService.WarmBuiltinCache();
        TryStart(sp, logger, "CrawlBackgroundService", () => sp.GetRequiredService<CrawlBackgroundService>());
        TryStart(sp, logger, "AvFileSyncService", () => sp.GetRequiredService<AvFileSyncService>());
    }

    /// <summary>
    /// 后台服务保活入口：把监督协程挂到后台，StartAsync 返回的 task 在服务退出/异常时结束。
    /// 之前用 <c>_ = StartAsync(...)</c> 直接丢弃，任何一次未捕获异常都会永久静默停摆
    /// 且无日志（2026-11 定时爬虫事故根因），这里改为可观测 + 自愈。
    /// </summary>
    private static void TryStart(IServiceProvider sp, ILogger? logger, string name, Func<BackgroundService> factory)
    {
        _ = RunSupervisedAsync(logger, name, factory);
    }

    /// <summary>
    /// 监督协程：等待后台服务的运行任务结束（异常或正常返回都解除等待）。
    /// 异常退出带指数退避自动重启（10s/20s/.../320s 封顶，最多 maxRestarts 次），避免坠机式刷屏；
    /// 正常退出（一般只发生在停机路径）则不再拉起。各服务注册为单例，ExecuteAsync 均可重入，
    /// 重启复用同一实例安全；监督串行（重启前先 await 上一个完全结束），不会产生并发双实例。
    /// </summary>
    private static async Task RunSupervisedAsync(ILogger? logger, string name, Func<BackgroundService> factory)
    {
        var restartDelay = TimeSpan.FromSeconds(10);
        const int maxRestarts = 12;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var service = factory();
                logger?.LogInformation("{Name} 已启动", name);
                // 阻塞到该后台服务结束 / 异常退出（常驻服务会一直等待到进程退出）。
                // ⚠️ BackgroundService.StartAsync 的契约：长跑服务启动后立即返回 Task.CompletedTask，
                // 并不返回 ExecuteAsync 的运行任务——直接 await 会在启动瞬间结束、监督形同虚设，
                // 「已退出」被误打、自动重启从不触发（曾踩坑，勿改回）。
                await StartAndGetCompletion(service, logger);
                logger?.LogInformation("{Name} 已退出", name);
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= maxRestarts)
                {
                    logger?.LogError(ex, "{Name} 已连续异常退出 {Attempts} 次，自动重启已停止", name, attempt + 1);
                    return;
                }

                var delay = restartDelay * (1 << Math.Min(attempt, 5));
                logger?.LogError(ex, "{Name} 异常退出，{Delay} 后自动重启（第 {Restart} 次）", name, delay, attempt + 1);
                await Task.Delay(delay);
            }
        }
    }

    /// <summary>
    /// 启动后台服务并返回【真正运行到结束/异常的】任务。
    /// 长跑服务的 <see cref="BackgroundService.StartAsync"/> 只会立即返回 Task.CompletedTask，
    /// 需反射读取其内部「运行中」的 Task 字段才能观测真正完成。字段名对运行时版本敏感
    /// （.NET 9 起为 _executeTask，此前为 _executingTask），故不按名字、按「启动后第一个
    /// 未完成的 Task 私有字段」判取；找不到时退化为 StartAsync 返回值并记警告
    /// （监督降级为不自动重启，不阻断正常启动）。
    /// </summary>
    private static Task StartAndGetCompletion(BackgroundService service, ILogger? logger)
    {
        var started = service.StartAsync(CancellationToken.None);

        var running = typeof(BackgroundService)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(f => typeof(Task).IsAssignableFrom(f.FieldType))
            .Select(f => f.GetValue(service))
            .OfType<Task>()
            .FirstOrDefault(t => !t.IsCompleted);

        if (running != null)
        {
            return running;
        }

        logger?.LogWarning("无法读取 {Type} 的后台运行任务（未找到运行中的 Task 字段），监督降级为不自动重启",
            service.GetType().Name);
        return started;
    }
}
