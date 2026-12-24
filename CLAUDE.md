# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

> **AI 入口与部署记忆**：新环境使用先读 [`docs/USAGE.md`](docs/USAGE.md)；部署/架构总览先读 [`AGENTS.md`](AGENTS.md) 与 [`docs/LAUNCHER.md`](docs/LAUNCHER.md)；架构或功能变更（组件/端口/配置/Redis key/DB 表/定时任务/部署流程/用户可见行为）必须在同一提交同步更新这些文档与 [`README.md`](README.md)。

## 项目描述（所有修改的基础）

HomeAvServer 是一个管理本地 AV、在局域网内提供 **管理 / 播放 / 搜索 / 下载** 功能的自托管系统。所有后续修改必须基于本节描述；若发现代码与本节不符，先记录、不要擅自修改。

### 核心事实与约束

1. **数据归属**：所有 AV 保存在一台 **Windows** 机器上（以本地盘符 `G:\` … 形式存在）。
2. **两种 server 形态，共享同一套基础能力**：
   - **HomeAvServer**（WinForms，`net10.0-windows`）——以 server 身份启动时，自托管 AvPlayer(3100) + Management(3200) + 爬虫后台任务；也可进入 **remote 模式** 只做客户端，把后端操作打到远端 API。
   - **HomeAvServerHeadless**（无头，`net10.0`）——可在 macOS / Windows / Linux 自包含运行，提供 3000 门户 + 3100 AvPlayer + 3200 Management + 爬虫任务。
   - 两者**基础 API 能力与代码完全相同**（服务源码经 `HomeAvServer/AvPlayer/*.cs` 源链接编译进两个程序集，零复制、零漂移）。区别**只在 UI 载体**：WinForms 有桌面 UI，Headless 只有 Web UI。
3. **配置只存在于部署环境，不进代码库**：server 端真实配置只在 **server 部署位置** 维护（`appsettings.json` 实值、`drives-config.json`、`avplayer-config.json` 等）。部署时**不得覆盖**部署环境的配置文件。
4. **文件夹路径因运行形态而异**：WinForms（server 身份）配成 **Windows 本地文件夹**（盘符）；Headless 配成 **server 本机路径或挂载路径**（如 `/Volumes/NAS1`），不能填 `G:\` 这类盘符。
5. **基础功能保持代码一致**：共享的 Manager / Service 逻辑不允许让 WebUI 与 WinForms 产生行为不一致。

### 已知偏差（暂记录，勿改代码）

- **`appsettings.json` 仍以「模板」形式被 git 跟踪**：现合并成唯一一份（`HomeAvServer/appsettings.json`），HomeAvServerHeadless 经 csproj `Link` 复用，JavLibraryCrawler 自身的 appsettings 已删除、配置由宿主 `Crawler:*` 段提供。值多为空。严格上仍非约束 3 的「完全不进代码库」，但真正的运行时敏感配置（`drives-config.json`、`avplayer-config.json`、`*.local.json`）已 gitignore，无泄露风险。是否移除该模板待确认。
- **`FfmpegVideoCodec` 默认统一为 `libx264`**（跨平台通用）；Windows + NVIDIA 部署需在部署环境覆盖为 `hevc_nvenc`（GPU 编码）。
- **「下载」的实际承载**：磁力搜索（`MagnetSearchService` / `/api/tasks/{id}/videos` 复制磁力链接）与 **115 云盘离线下载**并存。115 已恢复为完整功能模块（`D115Service` / `/api/d115/*` / 门户 `/d115` / Mac App「115 下载」页），登录态上传扩展 `extensions/115-session-uploader` 已随仓库与发布输出提供（门户 `/d115` 安装引导，自动 POST `/api/d115/session`）；但**浏览器本身仍在程序之外**（带 `--remote-debugging-port=9300` 且已登录 115 的 Chrome/115Chrome/Edge，profile 可由 `D115:UserDataDir` 指定），离线任务签名需要 CDP。会话可兜底存共享 Redis `d115:cookie`/`d115:useragent`/`d115:updated`。115 网盘 `av` 目录也被递归扫描进入 Redis AV 索引（`avfiles:entries:115`）。
- **115 登录态由 Mac 引擎获取、共享 Redis 兜底**（2026-12-03 起：Windows 不再启用 CDP 115）：真实登录态只存在于**引擎机（Mac）**带 `--remote-debugging-port` 的 115 浏览器；`D115Service.GetSessionAsync` 按需先探本机 CDP 直读、回退共享 Redis。Windows WinForms（remote 模式打 Mac:3200）不运行 `D115SessionRefreshService`、也不驱动任何 115 浏览器/CDP；「115下载」Tab 是门户「115下载」页的桌面版（会话状态/添加离线任务/待下载列表/网盘浏览搜索/下载直链），所有操作经 Management HTTP API（remote 打 Mac），离线任务签名由引擎机 CDP 生成、下载直链在打开链接的那台机器落地。这不是「云盘下载」回归，仅是登录态共享。

## 优化 / 重构 / 升级规范（硬性要求）

任何优化、重构、版本升级工作**必须遵循 `OPTIMIZATION.md`**（仓库根目录），其中包括：必须修复的缺陷清单、高/中收益重构清单、**不做清单**、编码规范、验证流程与升级路线图。该文档中的「不做清单」与本节约束同级的项目规范，除非另行批准不得违反。当前既定路线：修复已知缺陷 → 升级 .NET 10 LTS → 高/中收益重构 → NRT 统一（独立立项）。

## Build & Run

```bash
dotnet build                              # Build entire solution
dotnet build Managers/Managers.csproj      # Build class library only
dotnet run --project HomeAvServer/HomeAvServer.csproj  # Run the WinForms app
dotnet run --project Playground/Playground.csproj        # Run test console
```

No formal test framework exists. Use the Playground console project for manual validation.

## Architecture

Five-project .NET 10 solution (`HomeAvServer.sln`):

- **HomeAvServer** — WinForms UI (`Main.cs`, tabbed interface). In local mode self-hosts AvPlayer (3100) + Management (3200) + crawler background tasks.
- **HomeAvServerHeadless** — console server (3000 portal + 3100 AvPlayer + 3200 Management + crawler tasks). Source-links `HomeAvServer/AvPlayer/*.cs`, so the AvPlayer/Management HTTP API is shared with WinForms.
- **Managers** — class library with all business logic. Standalone, references only NuGet packages.
- **JavLibraryCrawler** — crawler library (JavLibrary/JavBus + DB/Redis/Bark/Everything/Proxy services).
- **Playground** — lightweight console app for ad-hoc testing. References Managers.

### Data flow

The UI (`Main.cs`) calls static methods on manager classes in `Managers/`. Managers reach DB/Redis/crawler through the process-internal `JavLibraryServices` singleton (no HTTP client); local file scanning uses `DriveConfigStore.GetScanFolders()`. Settings are loaded at startup by `AppConfig.Initialize(basePath)` + `RuntimeConfigStore.Load(basePath)` + `DriveConfigStore` / `FetcherConfigStore`.

**AV 文件索引（2026-12 起）**：本地/115 文件存在性只来自 Redis 无 TTL 索引（`avfiles:entries:everything`、`avfiles:entries:115`、`avfiles:byCode`、`avfiles:meta`），由 `AvFileSyncService` 在启动时与每 2 小时同步（Everything 严格查询 + 115 `av` 目录递归），旧 `local_videos` 表与相关旧端点已删除。爬虫任务与 `/api/d115/exists` 只读 Redis，不触发扫描；报表 `/api/report/library|115` 只读 Redis + DB 元数据。爬虫调度为北京时间 6:00 / 18:00（`Crawler:CrawlHours`），启动不立即抓取。DB 备份由 `DbBackupService`（CLI `--db-backup` / `POST /api/db-backup/run` / launchd 周日 21:00）导出全部 PostgreSQL public 表到 OneDrive。详见 [`AGENTS.md`](AGENTS.md) §5。

### Key managers

| Class | Purpose |
|---|---|
| `FileManager` | File scanning, duplicate detection/pre-check, rename, combine/merge |
| `DriveConfigStore` | Loads/persists `drives-config.json`; derives `ManagementSetting.ManagedDrives`, `AvPlayerSetting.VideoDirectories`, `GetScanFolders()` |
| `RedisManager` | Redis hash/string caching via CSRedis |
| `PowerControlService` | 远程电源/Windows 主机在线状态唯一实现：TCP 探测 + 短 TTL 缓存/并发去重、WOL 魔术包、SSH 关机/重启、「开机后等待上线」；`PowerHostGate` 以 `IHostPowerGate` 暴露给 JavLibraryCrawler（`AvFileSyncService` / `DashboardController`）；配置来自 `runtime-config.json` 的 `Power` 段（`PowerSetting`） |
| `AvPlayerService` / `ManagementService` | Self-hosted APIs (3100/3200); endpoints live in `HomeAvServer/AvPlayer/*.cs` |

### Settings pattern

Settings are static classes under `Managers.Settings/` (`AppSetting`, `FolderSetting`, `RedisSetting`, `ApiSetting`, `ManagementSetting`, `AvPlayerSetting`) and `JavLibraryCrawler/CrawlerSetting`. They are populated by `AppConfig.Initialize(basePath)`, which reads `appsettings.json` (including the `Crawler:*` section) and only writes a static field when the JSON value is non-empty; then `RuntimeConfigStore.Load(basePath)` applies non-empty `runtime-config.json` overrides (also syncing both Redis connection strings). The repo carries empty/placeholder templates (`appsettings.json` + `appsettings.example.json`); real values live only at the deployment location and are never committed. Runtime-editable configs beside the binary: `drives-config.json` (`DriveConfigStore`), `fetcher-config.json` (`FetcherConfigStore`), `api-config.json` (WinForms mode/remoteUrl), `avplayer-config.json`, `runtime-config.json`.

### HTTP API

The AvPlayer/Management HTTP endpoints are defined in `HomeAvServer/AvPlayer/` (`AvPlayerApi.cs`, `ManagementApi.cs`) and shared by WinForms (local mode) and HomeAvServerHeadless. There is no NSwag-generated client — the web UI (`web-ui/`) is a React app that talks to these endpoints directly. Rebuild it with `bash web-ui/build.sh`, which publishes the bundle to `HomeAvServer/wwwroot/portal`.

- Dashboard resource endpoint: `GET /api/dashboard/resources` (in `JavLibraryCrawler/Controllers/DashboardController.cs`) returns `AppResourceMonitor.Sample()` — process CPU% (delta `TotalProcessorTime` over wall time × core count), working set / managed heap, threads, PID, uptime, and the last 60 samples for sparklines. The Dashboard polls it every 3s; it is intentionally lightweight (no Redis/DB probes).
- `VideoScanner` invariants: `.trash` directories are never indexed (scan, cache load, `AddOrUpdateFile`); every scan/cache load dedupes by path (case-insensitive) and reassigns `Id == list index`, because `GetVideoById`/`/av/stream/{id}` index `_videosCache` directly. Never let duplicate paths or aliased `VideoInfo` references into `_videosCache`. Local cover URLs include a `?v=<FNV(path|size|mtime)>` version (`AvPlayerApi.CoverVersion`) and `/av/cover/{id}` sets `Cache-Control: public, max-age=3600`, so reindexing IDs never surfaces stale browser-cached covers.
- Logging: `ManagementService`, `PortalService`, `AvPlayerService`, and `ClientFilesHost` install filters `Microsoft.AspNetCore → Warning`, `Microsoft.AspNetCore.Server.Kestrel → Error`, `System.Net.Http.HttpClient → Warning` so per-request Info logs no longer flood `engine.log` (previously ~7–8 lines per request, hundreds of MB/day). Keep these filters when touching host builders.

### Web UI responsive constraints (`web-ui/`)

- The portal is mobile-portrait friendly (target 360–430px wide) **without changing desktop (≥1024/1280px) layout**: breakpoints use Tailwind `md`/`lg` (mobile styles are `<768px` or `md:` overrides). Keep the desktop single-row `TopNav` (≥md) and desktop 228px `ManageLayout` sidebar; on `<md` `TopNav` wraps (monitor shortcuts + mosaic remain reachable) and `ManageLayout` shows a page-title bar that opens a navigation drawer.
- App shell uses `.app-shell` (`100vh` fallback + `100dvh`) and inner scroll containers (`main`, `AvPlayerPage`, `CrawlerLayout`, task detail tabs). Include `env(safe-area-inset-*)` padding on the top bar, drawer, fixed action buttons, and toasts; `index.html` keeps `viewport-fit=cover`.
- Do not add new hover-only actions: wrap card action overlays in `.hover-actions` (visible on touch/narrow screens, hover/focus-only on desktop). Wide tables go in `overflow-x-auto` / `.scroll-x` containers with a `min-w-[...]`, toolbars use `flex-wrap`, and `FolderPicker` uses `basis-full sm:basis-0` so it takes a full row on mobile.
- `bash web-ui/build.sh` runs `tsc -b && vite build` and publishes to `HomeAvServer/wwwroot/portal`; verify at 390×844 (mobile) and 1440×900 (desktop) for no horizontal overflow. Pages are route-level `React.lazy` chunks (`pages.tsx` + `App.tsx` with `<Suspense>`); keep heavy page imports lazy so the initial mobile/Tailscale load stays small. Response compression (Brotli/Gzip for text/JS/CSS/JSON/SVG, never video streams or SSE) is enabled in `ManagementService` (unified port) and `PortalService`.
- Mobile browsers cannot launch desktop players (`iina://` / `potplayer://`), so `playSingleLocal`/`playLocalList`/`playLocal` short-circuit via `isMobileBrowser()` to `playOnlinePaths()` (`web-ui/src/lib/onlinePlayer.ts`): it resolves each path with `/av/api/videos/resolve?path=` and opens `<OnlinePlayerOverlay />` (mounted in `App.tsx`), which plays `/av/stream/{id}` in a native `<video>` with queue prev/next. Pages use the shared `playPaths()` helper from `playPlaylist.ts` for consistent messages; desktop behavior stays the local player / `.m3u` playlist path.

### UI structure

`Main.cs` is a tabbed form. Tab names follow the pattern `*Tab` (e.g., `ManualRenameTab`, `RemoveDuplicateTab`, `GlobalDuplicationTab`, `PlayRecentTab`). Keyboard shortcuts (Space to play in PotPlayer, Delete to remove files, Backspace to mark unplayed) are handled in `Main_KeyDown`. Custom controls `AvItem` and `Thumbnail` display media items with thumbnails.

### Domain models

- `MyFileInfoWin` — wraps file metadata (name, size, play count, AV ID parsing from filename pattern `XXX-001`)
- `ManualRenameModel` — rename operation parameters (location enum, language, episode, root folder)
- `RenameLocation` / `RenamneLanguage` — enums for categorizing media

## Code style notes

- C# 13 / .NET 10（已从 .NET 8 升级完毕）with implicit usings enabled
- Nullable reference types are **disabled** in all projects (no `<Nullable>` element) — use `string x = null` (not `string?`) in Manager methods to avoid CS8632 warnings
- Manager methods are `static` and `async` — no DI container
- Chinese character constants exist in `Utility.cs` for detecting Simplified vs Traditional Chinese file names
- `Utility.VideoExtensions` is a semicolon-delimited string of recognized video formats
- WOL / 远程电源只有 `Managers.Helper.PowerControlService` 一套实现；不要再新增 WOL 发送代码。旧配置项 `Crawler:WolBroadcast` / `Management:WakeOnLanPort`（及 `runtime-config.json` 的 `wol` 段）仅在 `Power` 段留空时兼容回退
