# AGENTS.md — HomeAvServer AI 协作与部署入口

> 本文件是 AI Agent 进入本仓库的**第一入口**，也是部署架构的「活记忆」。
> 详细部署手册见 [`docs/AI-DEPLOYMENT.md`](docs/AI-DEPLOYMENT.md)；开发约束见 [`CLAUDE.md`](CLAUDE.md)、[`OPTIMIZATION.md`](OPTIMIZATION.md)；现网运维细节见 [`INFRA-RUNBOOK.md`](INFRA-RUNBOOK.md)。

## 1. 这是什么

HomeAvServer 是自托管的 AV 资料库系统：管理存放在 Windows 机器上的影片（G–P 盘），提供管理 / 播放 / 搜索 / 磁力下载 / 115 网盘离线下载 / 报表 / 字幕等能力。数据全部在自建内网里。

**开始任何部署或架构相关任务前，先完整读 `docs/AI-DEPLOYMENT.md`。**

## 2. 仓库结构

| 路径 | 说明 |
|---|---|
| `HomeAvServer/` | WinForms 桌面端（`net10.0-windows`）。local 模式自带 3100/3200/爬虫后台；remote 模式只当客户端。`AvPlayer/*.cs` 是共享后端源码 |
| `HomeAvServerLauncher/` | 单机启动器（MVP）：server/client 模式、托管本机 PostgreSQL/Redis/引擎、生成数据目录配置；详见 `docs/LAUNCHER.md` |
| `HomeAvServerHeadless/` | 跨平台无头服务（`net10.0`，控制台/自包含）。3000 门户 + 3100 AvPlayer + 3200 Management + 3400 Jellyfin + 爬虫 + AV 文件索引 + DB 备份入口 |
| `Managers/` | 业务逻辑类库（static/async，无 DI、禁用 nullable） |
| `JavLibraryCrawler/` | 爬虫库（JavLibrary/JavBus、DB、Redis、Bark、Everything、代理、AV 索引、备份） |
| `web-ui/` | React/Vite/TS/Tailwind 前端，`bash web-ui/build.sh` 发布到 `HomeAvServer/wwwroot/portal` |
| `HomeAvMacOS/` | SwiftUI 原生 Mac 客户端（只走 HTTP 调本机 3200/3100，可拉起 headless） |
| `MacMenuBarApp/` | 旧版 Swift 菜单栏辅助应用（拉起 headless 并打开 3000 门户） |
| `JavLibraryScrapling/` | Python Scrapling 抓取器（首次部署由 `ScraplingService` 调用 `bootstrap.py` 建 venv） |
| `scripts/` | Mac 挂载脚本（`setup-mount-smb.sh` / `mount-smb.sh` / `check-mounts.sh`）、`restart-headless.sh`、`lg-input.sh`、`cover-sync.py`、`scripts/avsub/`（字幕翻译）、`scripts/windows/`（PotPlayer 启动器） |
| `plan/`、`docs/` | 设计记录与记忆文档（`docs/MEMORY.md` 为操作性事实记忆） |

## 3. 现网拓扑（三机，2026-12 现状）

| 别名 | IP | 系统 / 用户 | 角色 | 关键信息 |
|---|---|---|---|---|
| m4 | <ENGINE_HOST> | macOS arm64 / `<engine-user>` | **引擎机**：Headless（3000/3100/3200/3400）、Mac App、爬虫调度、AV 索引、DB 备份 | 部署 `<HOME>/Server`，代码 `<HOME>/Code/HomeAvServer`，SMB 挂载 `~/mnt/{G..P}`，~/HomeAvServer/Backups |
| m1 | <DATA_HOST> | macOS / `<data-user>` | **数据服务机**（Docker，启动路径 `/usr/local/bin/docker`） | redis :9098、postgresql 16 :9097（库 `javlibrary`）、bark-server :9096；数据 `<DATA_HOME>/docker-volumes/postgresql`、`<DATA_HOME>/.bark-data` |
| win | <MEDIA_HOST> | Win10 / `user` | **媒体本体机**：影片 G–P 盘、Everything、WinForms 客户端 | SMB 共享 G–P；Everything HTTP :61010；WinForms 部署 `<WIN_DEPLOY_DIR>`（remote 模式 → m4:3200）；代码 `<WIN_REPO_DIR>`；PotPlayer；MySQL/Plex/RDP/VNC 为机器上其他服务 |
| 网关 | <GATEWAY_HOST> | — | OpenClash 代理 | API :9090（token/分组名见部署配置） |

**凭据不在本仓库**：所有密码 / token / Bark device_key / DB 密码只写在各部署机的 `appsettings.json`（gitignored / 部署目录保护，不在仓库）或对应服务的环境/配置里。文档里一律用 `<占位符>`。

## 4. 外部依赖（必须知道的组件）

| 组件 | 必选？ | 跑在哪 | 用途 / 备注 |
|---|---|---|---|
| PostgreSQL 16（库 `javlibrary`） | **必选** | m1 Docker :9097（或单机 Docker） | 影片元数据/番号/收藏/爬虫任务。启动自动建表/迁移；表约 817MB |
| Redis | **必选** | m1 Docker :9098（或单机 Docker） | 缓存 + **AV 文件索引**（无 TTL，仅文件删除后更新）+ 115 会话；有两个客户端（CSRedis `Redis.ConnectionString` 与 StackExchange `Crawler.RedisConnection`，必须指向同一实例） |
| Bark 推送 | 可选 | m1 Docker :9096（自建 bark-server） | 爬虫开始/完成推送；`Crawler.BarkUrl` + `Crawler.BarkKeys` 多设备 key（默认目标 `BarkDefaultKey`） |
| Everything HTTP Server | 本地索引必选（Windows） | win :61010 | 本地影片扫描数据源。`Crawler.EverythingBaseUrl`；扫描 G–P 的 `keep/fin/removefolder/renamed/download` 递归。Everything 只有 Windows 版 |
| SMB 共享 G–P + 固定挂载点 | 引擎机在 Mac 时必选 | win 共享 → m4 `~/mnt/{G..P}` | 用 `scripts/setup-mount-smb.sh` 装 launchd `com.homeavserver.mount-smb`；Windows 账号为微软账号时 SMB 用户名要带域名 `<domain>;<user>` |
| .NET 10 SDK / 运行时 | 构建必选 | 引擎机 / Windows | Headless 自包含发布则运行机免装；Mac App 需 Xcode 或 CLT（swift）；WinForms publish 需 .NET 10 SDK（含 Windows targeting） |
| FFmpeg | 必选（缩略图/合并/字幕） | 各运行机 | `Folders.FfmpegLocation`；编码默认 `libx264`，Windows+NVIDIA 可覆盖 `hevc_nvenc` |
| 115 网页浏览器 + 外部扩展/登录态 | 115 功能必选，且**运行在程序之外** | m4 `/Applications/115Browser.app`（或 115Chrome/Chrome） | 以 `--remote-debugging-port=9300` 启动并保持已登录 115；程序通过 CDP `127.0.0.1:9300` 读取会话/驱动页面生成离线签名。浏览器 profile 在 `~/Library/Application Support/115Browser`、`115Browser-HASV` 等（程序外，不随仓库部署）；所需 115 浏览器扩展/插件同样由用户在浏览器侧安装登录，程序不安装、不打包。会话可兜底缓存在 Redis `d115:cookie`/`d115:useragent`/`d115:updated`（约 2h） |
| FlareSolverr（Docker :9099）或 Scrapling workers | 爬虫必选其一 | m4 Docker / `ScraplingFetcher` 4 个 worker（127.0.0.1:9098/9100/9101/9102） | `Crawler.FetchMode`（`flareSolverr`/`scrapling`）；Scrapling 首次部署自动 `bootstrap.py` 装 venv+Chromium（需 Python3） |
| 播放器 | 可选 | win PotPlayer / Mac IINA | PotPlayer 需注册 `potplayer://` 启动器（`scripts/windows/`）；IINA 由 `open -a IINA` 拉起 |
| 字幕生成依赖 | 可选（Mac only） | m4 | 路径硬编码：`<HOME>/venvs/whisperjav/bin/whisperjav`（WhisperJAV）、Ollama `127.0.0.1:11434` 模型 `avsub:qwen2.5-14b`、`scripts/avsub/local_translate.py` 与术语/风格库 |
| 显示器输入切换 | 可选（Mac only） | m4 | `m1ddc` + `scripts/lg-input.sh`（显示器） |
| OpenClash | 可选 | 网关 :9090 | 代理组切换/测速；`Crawler.ProxyBaseUrl`、`App.OpenClashUrl` |
| OneDrive + launchd | 可选 | m4 | 每周日 21:00 自动备份 PostgreSQL 到 `~/HomeAvServer/Backups`，保留 8 份 |
| Jellyfin 兼容 API | 内置于 Headless | m4 :3400 | Jellyfin/Infuse 索引播放，无需单独服务 |
| Docker（运行机） | 可选（Windows 机器已有） | m1 / 单机 | 跑 Postgres/Redis/Bark/FlareSolverr |

## 5. 核心数据流（改架构前先读）

- **配置**：`AppConfig.Initialize(basePath)` 读 `appsettings.json` → 填静态 Settings；`RuntimeConfigStore` 读 `runtime-config.json`（非空值覆盖）并同步 Redis 两个连接串；`DriveConfigStore` 读 `drives-config.json`；`FetcherConfigStore` 读 `fetcher-config.json`；WinForms 另有 `api-config.json`（local/remote）；AvPlayer 有 `avplayer-config.json`。**部署目录真实配置永不被发布/部署覆盖**。
- **AV 文件索引**：`AvFileSyncService`（启动时 + 每 2h）并行跑 Everything 扫描（G–P 指定目录，严格查询）和 115 扫描（网盘根 `av` 目录递归）。结果写入 Redis 无 TTL：`avfiles:entries:everything`、`avfiles:entries:115`、`avfiles:byCode`、`avfiles:meta`。空结果/服务不可用保护旧数据；临时 key + Lua 原子切换；无变化不写。手动触发：`POST /api/avfiles/sync?source=all|everything|115`；查状态 `GET /api/avfiles/status`。
- **爬虫任务**：`CrawlBackgroundService` 按 `Crawler:CrawlHours`（默认 `[6,18]`，北京时间）每天两次抓取 JavLibrary + JavBus；启动/重启不立即抓取；爬虫任务**只读 Redis** 判断本地/115 是否存在（`/api/d115/exists` 已改为只查 Redis 索引），不触发文件同步。
- **报表**：`/api/report/library`（本地索引）与 `/api/report/115`（115 索引）只读 Redis + DB 元数据聚合，不扫描文件。
- **DB 备份**：`DbBackupService` 用 Npgsql 直接导出全部 public 表为 zip（`backup.sql` + `manifest.json`）；CLI `HomeAvServerHeadless --db-backup [--out dir] [--keep N]`；HTTP `POST /api/db-backup/run`（并发返回 409）；现网由 launchd `com.homeavserver.db-backup` 每周日 21:00 用 curl 调 HTTP 接口。
- **DB 恢复/首次向导**：`DbRestoreService` 流式执行 `backup.sql`（COPY 文本导入，事务内完成，空表 setval 兼容）；CLI `HomeAvServerHeadless --db-restore <zip> [--replace] [--config-dir dir]`；HTTP `GET /api/setup/status`、`POST /api/setup/restore`（multipart 上传或 JSON path，后台 op）；门户 `/setup`「初始化向导」；启动器通过 `HOMEAV_CONFIG_DIR` 让引擎读取 `<dataDir>/config/appsettings.json`。
- **115**：`D115Service` 先探本机 CDP（`D115:Port=9300`），失败回退 Redis 会话；`D115SessionRefreshService` 已不被任何宿主启动（保留参考）；Windows remote 模式不驱动 115，全部走 m4 API。
- **双端一致性**：`HomeAvServer/AvPlayer/*.cs` 通过 csproj 源码链接编进 WinForms 与 Headless，改后必须两端同行为。

## 6. 端口速查

3000 门户（Headless 静态 + 反代）｜3100 AvPlayer｜3200 Management + 爬虫 + /crawler + Swagger｜3400 Jellyfin 兼容｜9099 FlareSolverr｜9098 Redis（与 Scrapling 首个 worker 复用端口，不同主机/绑定）｜9097 PostgreSQL｜9096 Bark｜9300 115 CDP｜61010 Everything HTTP｜30000 WOL

## 7. 新环境部署要点（详见 docs/AI-DEPLOYMENT.md）

1. 先判断本机 OS：`uname`（macOS/Linux）还是 Windows（`$env:OS` / `cmd`）。Mac/Linux 跑 Headless；Windows 可跑 WinForms（local/remote）或 Headless。单机合并部署时 Postgres/Redis/Bark/FlareSolverr 用 Docker 跑在本机，把 `appsettings.json` 的 host 全部填 `127.0.0.1`。
2. 按手册安装外部组件 → 写部署目录 `appsettings.json`（从 `appsettings.example.json` 复制改占位符）→ `bash web-ui/build.sh` → `dotnet publish` → 部署（Mac 用 rsync 保护清单 + `scripts/restart-headless.sh`；Windows 备份/还原配置后 robocopy）。
3. 启动后逐项验证：`/api/dashboard/status`、`/api/avfiles/status`、`/api/config`、3000 门户、DB `videos` 行数、AV 索引条目、报表接口、Bark 测试推送、`115 /api/d115/status`。
4. 安全：真实凭据只留部署机配置；不要把 `appsettings.json`、`drives-config.json`、`runtime-config.json`、`api-config.json`、`fetcher-config.json`、`avplayer-config.json` 提交进仓库；文档写占位符。

## 8. 架构变更时的「记忆更新」硬性规则

**任何架构变更必须同步更新文档并在同一个提交里提交**，否则视为未完成。变更包括但不限于：新增/删除外部组件或服务、端口、配置项或配置文件、Redis key 及 TTL、数据库表结构、后台任务（定时/周期/触发）、API 端点新增或语义变化、部署流程/路径/launchd/脚本、双端模式差异、115/Everything/Bark 集成方式、备份/恢复机制。

要更新的文件：
- `AGENTS.md`（架构摘要、拓扑、组件表、数据流）
- `docs/AI-DEPLOYMENT.md`（部署步骤、配置、验证、故障排查）
- `docs/MEMORY.md`（操作性事实/已知偏差；过时条目删除而非续写）
- 涉及开发约束变化时更新 `CLAUDE.md` / `README.md` / `INFRA-RUNBOOK.md` / `DEPLOY-WINDOWS.md`

## 9. 关键坑位（AI 部署容易踩）

- 部署后必须用 `scripts/restart-headless.sh`（会杀光所有遗留实例并校验端口），不要手动 kill 单个 PID，否则旧实例占 3200、新实例成孤儿（表现为新端点 404）。
- headless 由 `~/.dotnet/dotnet HomeAvServerHeadless.dll` 运行（macOS 菜单栏/App 方式），部署目录 `<HOME>/Server`；发布用目录发布（`wwwroot` 不能单文件）。
- 部署/发布必须使用保护清单，不覆盖运行时配置与 `JavLibraryScrapling`/`ScraplingFetcher` 的 venv、`HomeAvServer.app`、日志。
- launchd 沙箱下启动的 dotnet 进程可能连不到局域网 DB（`No route to host`）→ 定时任务用 `curl` 调本机 HTTP API 触发，而不是在 launchd 里直接跑 dotnet 连 DB。
- m1 sshd 的 keyboard-interactive 损坏：SSH 连接加 `-o PreferredAuthentications=publickey,password`；Windows 管理员 key 在 `C:\ProgramData\ssh\administrators_authorized_keys`，SSH 默认 shell 是 cmd.exe。
- Windows git 无 GitHub 凭据时用 `git bundle` 同步；WinForms 发布后必须还原 `appsettings.json` 等配置。
- 115 依赖的浏览器/扩展/登录态是程序外的手工前置条件，新环境必须单独安装并登录；`--remote-debugging-port=9300` 不可少。
- 爬虫/索引任务不要擅自恢复实时扫描或改回本地 `local_videos`（已删除）；本地判定只看 Redis `avfiles:entries:everything`。
