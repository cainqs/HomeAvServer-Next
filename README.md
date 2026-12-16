# HomeAvServer

自托管的本地 AV 管理系统：把存放在本地 / NAS 上的影片统一管理起来，在局域网内提供 **管理 / 播放 / 搜索 / 下载** 能力。数据全部存在你自己的机器上，后端 .NET 10、前端 React，桌面端 + 无头服务两种运行形态共享同一套 API。

> **AI Agent / 新环境部署**：先读 [`AGENTS.md`](AGENTS.md)（架构与外部组件总览），再按 [`docs/AI-DEPLOYMENT.md`](docs/AI-DEPLOYMENT.md) 从 clone 到完整功能部署；架构变更时必须同步更新这两份文档。

---

## 特性

- **影片库管理**：按盘符（G–P 多盘）与目录管理影片，自动扫描、缩略图、分类（`Renamed` / `Fin` / `Keep` / `RemoveFolder` 等规则目录）
- **本地播放**：空格 / 点击直接拉起本机播放器（PotPlayer / IINA），支持多选批量复制播放列表；番号（`XXX-001`）识别与番号直达播放
- **AvPlayer 播放服务**（3100）：浏览器内在线播放，M3U 播放列表导出
- **管理后台**（3200）：仪表盘、驱动器配置、查重 / 全局查重、手动 / 规则重命名、删减文件夹、番号查询、最近播放
- **爬虫后台任务**：JavLibrary / JavBus 磁力搜索与元数据抓取（FlareSolverr 过验证码），任务列表 / 详情、磁力链接复制
- **本地文件索引**：Everything HTTP 扫描 G–P 指定目录，内存放 Redis（启动 + 每 2h，无 TTL）；115 网盘 `av` 目录同步扫描
- **115 云盘**：网盘离线下载 / 浏览 / 搜索 / 索引 / 本地判定（由引擎机程序外的 115 浏览器 CDP :9300 驱动）
- **报表**：本地报表与 115 报表（仅读 Redis 索引 + DB 元数据）
- **收藏「喜爱」**：三端共享（`favorite_codes`）
- **Bark 推送**：爬虫开始/完成多设备推送
- **DB 备份**：每周日 21:00 自动导出全部 PostgreSQL 数据到 OneDrive（保留 8 份）
- **缓存**：Redis（CSRedis + StackExchange.Redis）
- **OpenClash 集成**：代理组切换与节点管理
- **多端**：Windows 桌面客户端（WinForms）+ 跨平台无头服务（macOS / Windows / Linux）+ 原生 macOS 客户端（HomeAvMacOS）

## 两种运行形态

| 形态 | 说明 |
|---|---|
| **HomeAvServer**（WinForms，`net10.0-windows`） | Windows 桌面 UI。可作为 server 自托管 AvPlayer(3100) + Management(3200) + 爬虫后台任务；也可进入 **remote 模式** 只做客户端，把操作打到远端 API |
| **HomeAvServerHeadless**（无头，`net10.0`） | 控制台程序，可自包含运行于 macOS / Windows / Linux。提供 3000 门户 + 3100 AvPlayer + 3200 Management + 爬虫任务 |

> 两者的**后端 API 能力与代码完全相同**：`HomeAvServer/AvPlayer/*.cs` 经 csproj `Link` 源链接同时编进两个程序集，零复制、零漂移。区别只在 UI 载体——WinForms 有桌面 UI，Headless 只有 Web UI。

## 端口一览

| 端口 | 服务 | 说明 |
|---|---|---|
| 3000 | Web 门户 | 仅 Headless，统一入口（静态 SPA + /api 反代） |
| 3100 | AvPlayer | 在线播放 |
| 3200 | Management | 管理 API + 爬虫 API 与网页 `/crawler` + Swagger |
| 3400 | Jellyfin 兼容 API | 内置，供 Jellyfin/Infuse |
| 9096 | Bark 推送 | 自建 bark-server |
| 9097 | PostgreSQL 16 | `javlibrary` 库 |
| 9098 | Redis | 缓存 + AV 文件索引（m4 同端口为 Scrapling 首 worker，绑 127.0.0.1） |
| 9099 | FlareSolverr | Docker 容器，映射 8191，爬虫过验证用 |
| 9300 | 115 浏览器 CDP | 程序外 115 浏览器的远程调试端口 |
| 61010 | Everything HTTP | Windows 媒体机 Everything 搜索服务 |
| 30000 | Wake-on-LAN | UDP 唤醒 |

现网拓扑、外部组件与部署细节见 [`AGENTS.md`](AGENTS.md) / [`docs/AI-DEPLOYMENT.md`](docs/AI-DEPLOYMENT.md) / [`INFRA-RUNBOOK.md`](INFRA-RUNBOOK.md)。

## 技术栈

- **后端**：.NET 10 / C# 13，5 个工程（`HomeAvServer` / `HomeAvServerHeadless` / `Managers` / `JavLibraryCrawler` / `Playground`）
- **前端**：React 18 + Vite + TypeScript + Tailwind（`web-ui/`，构建产物打进 `wwwroot/portal`）
- **数据**：PostgreSQL 16（`javlibrary`）+ Redis（缓存 / AV 文件索引 / 115 会话）
- **媒体处理**：FFmpeg（缩略图 / 合并 / 字幕封装）；本地播放 PotPlayer / IINA
- **爬虫**：JavLibrary / JavBus + FlareSolverr（Docker）或 Scrapling（Python workers）+ Bark 推送
- **macOS 客户端**：SwiftUI（`HomeAvMacOS/`）；菜单栏辅助 `MacMenuBarApp/`

## 快速开始

```bash
# 构建整个解决方案
dotnet build

# 只构建业务类库
dotnet build Managers/Managers.csproj

# 运行 WinForms 桌面版
dotnet run --project HomeAvServer/HomeAvServer.csproj

# 构建 Web UI 并发布到 wwwroot/portal（在 dotnet publish 前执行）
bash web-ui/build.sh

# 手动验证用 Playground 控制台
dotnet run --project Playground/Playground.csproj
```

> 无正式测试框架，用 `Playground` 控制台工程做手工验证。

## 配置

配置只在**部署环境**维护，代码库只带空模板（`HomeAvServer/appsettings.json`）；部署时不得覆盖部署机上的真实配置。运行时敏感配置（`drives-config.json`、`avplayer-config.json`、`*.local.json`）已 gitignore，不进代码库。

| 配置 | 内容 |
|---|---|
| `appsettings.json` | `App` / `Folders`（FFmpeg、PotPlayer、IINA、规则目录名）/ `Redis` / `Search` / `Management` / `AvPlayer` / `Portal` / `Crawler:*`（DB、Redis、Bark、Everything、Proxy、WOL）/ `Api`（`local` 或 `remote`） |
| `drives-config.json` | 驱动器与扫描目录（`mountPath` / `folders`），Web「驱动器」页可在线编辑 |
| `avplayer-config.json` | AvPlayer 视频目录（覆盖 `appsettings` 的 `VideoDirectories`） |

路径与运行形态相关：WinForms（server 身份）用 **Windows 本地盘符**；Headless 用 **server 本机路径或挂载路径**（如 `/Volumes/NAS1`），不能填 `G:\`。

## 部署

- **单机启动器（MVP，推荐新用户）**：`HomeAvServerLauncher` 首次运行选择「本机运行服务 / 连接外部服务器」；本机服务自动拉起 PostgreSQL、Redis 与 Headless 引擎，门户「初始化向导」可在空库时导入备份 zip。详见 [`docs/LAUNCHER.md`](docs/LAUNCHER.md)。

- **AI / 新环境从零部署（推荐入口）**：[`AGENTS.md`](AGENTS.md) + [`docs/AI-DEPLOYMENT.md`](docs/AI-DEPLOYMENT.md)（三机拓扑与单机部署、PostgreSQL/Redis/Bark/Everything/115 浏览器与扩展、WinForms/Headless/Mac 构建发布、验证与排障）
- **现网三机运维**：[`INFRA-RUNBOOK.md`](INFRA-RUNBOOK.md)
- **Windows 桌面部署**：见 [`DEPLOY-WINDOWS.md`](DEPLOY-WINDOWS.md)（历史路径以 `docs/AI-DEPLOYMENT.md` / `docs/MEMORY.md` 为准）
- **macOS + NAS 挂载**：Headless 部署于本机，NAS 共享通过 `~/mnt/{盘符}` 固定挂载点接入，重挂载 / 重启路径永不漂移（LaunchAgent 掉线看门狗）。完整方案见 [`scripts/mount-smb-README.md`](scripts/mount-smb-README.md)，诊断脚本 `scripts/check-mounts.sh`
- **一键启动**：`start-all.sh`（挂载视频盘 → 启动 Headless）；部署后重启统一用 `scripts/restart-headless.sh`
- **115 外部依赖**：登录态/浏览器扩展运行在程序外，需在引擎机运行带 `--remote-debugging-port=9300` 且已登录的 115 浏览器（详见 `docs/AI-DEPLOYMENT.md` §2.6）

## 项目结构

```
HomeAvServer/               WinForms 桌面 UI（Main.cs，tab 界面）；AvPlayer/*.cs 源链接共享
HomeAvServerHeadless/       无头控制台服务（3000/3100/3200/3400 + 爬虫 + 索引 + 备份 + DB 恢复 CLI）
HomeAvServerLauncher/       单机启动器（server/client 模式、托管本机 PostgreSQL/Redis/引擎、首次向导）
Managers/                   业务逻辑类库（设置 / 文件管理 / 驱动器 / Redis 缓存 / 报表）
JavLibraryCrawler/          爬虫库（JavLibrary / JavBus + DB / Redis / Bark / Everything / 代理 / AV 索引 / DB 备份）
Playground/                 手工验证用控制台
web-ui/                     React 前端（Vite），build.sh 发布到 wwwroot/portal
HomeAvMacOS/                原生 macOS SwiftUI 客户端（调本机 3200/3100）
MacMenuBarApp/              macOS 菜单栏小应用（拉起 Headless 并打开门户）
JavLibraryScrapling/        Python Scrapling 抓取器
scripts/                    macOS NAS 挂载 / 诊断 / 重启 / 字幕 / Windows PotPlayer 启动器
docs/                       AI-DEPLOYMENT.md（部署手册）、MEMORY.md（操作性记忆）
AGENTS.md                   AI 入口：架构、外部组件、部署与文档更新规则
start-all.sh                一键启动
```

## 常见问题

- **重新挂载后不认盘？** 见 [`scripts/mount-smb-README.md`](scripts/mount-smb-README.md) —— 固定挂载点方案已根治；诊断用 `scripts/check-mounts.sh`。
- **Web 端「本地播放」没反应？** 需本机已注册对应协议（PotPlayer / IINA），浏览器可能拦截播放器启动。
- **爬虫抓取失败？** 确认 FlareSolverr（Docker，9099）或 Scrapling workers 与 PostgreSQL（9097）、Redis（9098）可用。
- **更全的故障排查？** 见 [`docs/AI-DEPLOYMENT.md`](docs/AI-DEPLOYMENT.md) §9。
