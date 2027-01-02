# AGENTS.md — HomeAvServer AI 协作与部署入口

> 本文件是 AI Agent 进入本仓库的**第一入口**，也是部署架构的「活记忆」。
> 用户使用指南见 [`docs/USAGE.md`](docs/USAGE.md)；启动器部署见 [`docs/LAUNCHER.md`](docs/LAUNCHER.md)；开发约束见 [`CLAUDE.md`](CLAUDE.md)、[`OPTIMIZATION.md`](OPTIMIZATION.md)。

## 1. 这是什么

HomeAvServer 是自托管的 AV 资料库系统：管理存放在 Windows 机器上的影片（G–P 盘），提供管理 / 播放 / 搜索 / 磁力下载 / 115 网盘离线下载 / 报表 / 字幕等能力。数据全部在自建内网里。

**开始任何部署或架构相关任务前，先完整读 `docs/USAGE.md` 与 `docs/LAUNCHER.md`。**

## 2. 仓库结构

| 路径 | 说明 |
|---|---|
| `HomeAvServer/` | WinForms 桌面端（`net10.0-windows`）。local 模式自带 3100/3200/爬虫后台；remote 模式只当客户端。`AvPlayer/*.cs` 是共享后端源码 |
| `HomeAvServerLauncher/` | 单机启动器（MVP）：server/client 模式、托管本机 PostgreSQL/Redis/引擎、生成数据目录配置；client 模式用 `ClientFilesSupervisor` 拉起 Headless `--client-files` 本机文件服务并写 `client-files-runtime.json`；详见 `docs/LAUNCHER.md` |
| `HomeAvServerHeadless/` | 跨平台无头服务（`net10.0`，控制台/自包含）。3000 门户 + 3100 AvPlayer + 3200 Management + 3400 Jellyfin + 爬虫 + AV 文件索引 + DB 备份入口；`--client-files` 模式运行客户端本机文件服务（`ClientFiles/`：独立 `client-config`、本机文件 API、本机索引/Everything、服务器元数据客户端） |
| `Managers/` | 业务逻辑类库（static/async，无 DI、禁用 nullable）；`Helper/PowerControlService.cs` 是远程电源/Windows 主机在线状态的唯一实现 |
| `JavLibraryCrawler/` | 爬虫库（JavLibrary/JavBus、DB、Redis、Bark、Everything、代理、AV 索引、备份） |
| `web-ui/` | React/Vite/TS/Tailwind 前端，`bash web-ui/build.sh` 生成到 `HomeAvServer/wwwroot/portal`（构建产物已 gitignore、不入库）；`lib/localService.ts` + `api/client.ts` 在桌面 client 模式下把文件类 `/api/*` 路由到本机文件服务（`X-Local-Token`），其余仍走服务器 |
| `HomeAvDesktop/` | **桌面 WebView 壳（Next）**：macOS `WKWebView`（Swift）+ Windows `WebView2`（WinForms/.NET 10），加载统一门户；共享 `native-bridge.js`（`window.homeAvNative`），托盘/关闭行为/启停本机服务/配置中心桌面区；client 模式启停本机文件服务并经 `getLocalService` 下发 `{url, token, mode}`；详见 `HomeAvDesktop/README.md` |
| `extensions/115-session-uploader/` | Chrome MV3 扩展源码：读取 115 登录 Cookie 定时上传 `/api/d115/session`；随发布输出携带，门户「115 网盘」提供安装引导 |
| `extensions/javlibrary-session-uploader/` | Chrome MV3 扩展源码：同步正常 Chrome 的 JavLibrary `cf_clearance` + 实际 UA 到 `/api/javlibrary/session`；配置中心 server 模式提供 zip/解压；无会话时可创建 `active:false` 后台标签刷新，不切换当前标签 |
| `scripts/` | Mac 挂载脚本（`setup-mount-smb.sh` / `mount-smb.sh` / `check-mounts.sh`）、Next macOS 原子部署/回滚 `deploy-next-macos.sh`、旧服务 `restart-headless.sh`、`lg-input.sh`、`cover-sync.py`、`scripts/avsub/`（字幕翻译）、`scripts/windows/`（PotPlayer 启动器） |
| `docs/` | 使用指南（USAGE.md）与启动器文档（LAUNCHER.md） |

## 3. 现网拓扑（三机，2026-12 现状）

| 别名 | IP | 系统 / 用户 | 角色 | 关键信息 |
|---|---|---|---|---|
| 引擎机 | <ENGINE_HOST> | macOS arm64 / `<engine-user>` | **引擎机**：Headless（3000/3100/3200/3400）、Mac App、爬虫调度、AV 索引、DB 备份 | 部署 `<DEPLOY_DIR>`，代码 `<REPO_DIR>`，SMB 挂载 `~/mnt/{G..P}`，~/HomeAvServer/Backups |
| 数据机 | <DATA_HOST> | macOS / `<data-user>` | **数据服务机**（Docker，启动路径 `/usr/local/bin/docker`） | redis :9098、postgresql 16 :9097（库 `javlibrary`）、bark-server :9096；数据 `<DATA_DIR>/postgresql`、`<DATA_DIR>/bark` |
| Windows 机 | <MEDIA_HOST> | Win10 / `<user>` | **媒体本体机**：影片 G–P 盘、Everything、WinForms 客户端 | SMB 共享 G–P；Everything HTTP :61010；WinForms 部署 `<WIN_DEPLOY_DIR>`（remote 模式 → 引擎机:3200）；代码 `<WIN_REPO_DIR>`；PotPlayer；MySQL/Plex/RDP/VNC 为机器上其他服务 |
| 网关 | <GATEWAY_HOST> | — | OpenClash 代理 | API :9090（token/分组名见部署配置） |

**凭据不在本仓库**：所有密码 / token / Bark device_key / DB 密码只写在各部署机的 `appsettings.json`（gitignored / 部署目录保护，不在仓库）或对应服务的环境/配置里。文档里一律用 `<占位符>`。

## 4. 外部依赖（必须知道的组件）

| 组件 | 必选？ | 跑在哪 | 用途 / 备注 |
|---|---|---|---|
| PostgreSQL 16（库 `javlibrary`） | **必选** | 数据机 Docker :9097（或单机 Docker） | 影片元数据/番号/收藏/爬虫任务。启动自动建表/迁移；表约 817MB |
| Redis | **必选** | 数据机 Docker :9098（或单机 Docker） | 缓存 + **AV 文件索引**（无 TTL，仅文件删除后更新）+ 115 会话；有两个客户端（CSRedis `Redis.ConnectionString` 与 StackExchange `Crawler.RedisConnection`，必须指向同一实例） |
| Bark 推送 | 可选 | 随包 bark-server（启动器 managed，默认 127.0.0.1:9096，无需 Docker）/ 公共 `https://api.day.app` / 外部 :9096 | 爬虫开始/完成推送；`Crawler.BarkUrl` + `Crawler.BarkKeys` 多设备 key（默认目标 `BarkDefaultKey`）；`scripts/download-bark-server.{sh,ps1}` 下载 release 二进制到 `runtime/bark-server/` |
| Everything HTTP Server | 本地索引必选（Windows） | Windows 机 :61010 | 本地影片扫描数据源。`Crawler.EverythingBaseUrl`；扫描 G–P 的 `keep/fin/removefolder/renamed/download` 递归。Everything 只有 Windows 版 |
| SMB 共享 G–P + 固定挂载点 | 引擎机在 Mac 时必选 | Windows 机 共享 → 引擎机 `~/mnt/{G..P}` | 用 `scripts/setup-mount-smb.sh` 装 launchd `com.homeavserver.mount-smb`；Windows 账号为微软账号时 SMB 用户名要带域名 `<domain>;<用户名>` |
| .NET 10 SDK / 运行时 | 构建必选 | 引擎机 / Windows | Headless 自包含发布则运行机免装；Mac App 需 Xcode 或 CLT（swift）；WinForms publish 需 .NET 10 SDK（含 Windows targeting） |
| FFmpeg | 必选（缩略图/合并/字幕） | 各运行机 | `Folders.FfmpegLocation`；编码默认 `libx264`，Windows+NVIDIA 可覆盖 `hevc_nvenc` |
| 115 登录态 / 扩展 | 115 只读功能必选 | Chrome（115 网页登录） | 扩展 `extensions/115-session-uploader` 定时上传登录 Cookie 到 `/api/d115/session` → Redis；当前 115 仅只读（网盘浏览/搜索/离线任务列表/下载直链），不提供添加离线任务 |
| JavLibrary 会话 / 扩展 | JavLibrary 直连抓取推荐 | 正常 Chrome | `extensions/javlibrary-session-uploader` 监听 `.javlibrary.com` Cookie（兼容 Chrome CHIPS 分区 Cookie：`partitionKey.topLevelSite=https://javlibrary.com` / www）并上传 `cf_clearance` + 真实 UA 到 `/api/javlibrary/session` → Redis（Cookie/UA 按实际到期时间，未知时 7 天）；HomeAV 同出口复用。常规同步 5 分钟，另每 30 秒轻量 GET 状态；403/Challenge 清 Cookie 并写 `javlibrary:session:refresh-requested`（1h）。扩展收到请求后只删除被拒绝的 `cf_clearance`、用 cache-bust 后台标签让 Cloudflare 重新签发再上传；`JavLibraryService` 在当前 URL 等待新会话最多 45 秒并重试，超时后 5 分钟冷却，避免把剩余页瞬间扫成失败。仪表盘 `/api/dashboard/status` 的 `javlibrary.session` 与「JavLibrary Cookie」卡片展示可用性、同步/到期时间、来源、长度和刷新请求，不返回 Cookie 值 |
| FlareSolverr（可选，:9099） | 可选（按抓取策略） | 本机/局域网 Docker 或外部实例 | 配置 `Crawler.FlareSolverrUrl`；每个来源独立 3 级抓取优先级（直连 / FlareSolverr / 失败）；不配置时默认仅直连 |
| 播放器 | 可选 | Windows 机 PotPlayer / Mac IINA | PotPlayer 需注册 `potplayer://` 启动器（`scripts/windows/`）；IINA 由 `open -a IINA` 拉起 |
| 字幕生成依赖 | 可选（Mac only） | 引擎机 | 路径硬编码：项目内 `runtime/whisperjav/bin/whisperjav`（WhisperJAV，可用 `HOMEAV_WHISPERJAV` 覆盖）、Ollama `127.0.0.1:11434` 模型 `avsub:qwen2.5-14b`、`scripts/avsub/local_translate.py` 与术语/风格库 |
| 显示器输入切换 | 可选（Mac only） | 引擎机 | 配置文件 `config/monitor-config.json`（默认 LG 32UN880：`m1ddc` input-alt 144/145/208/209；支持 `m1ddc` / `command` 动作自定义）；配置中心可编辑 |
| 鼠标/键盘同步切换 | 可选 | server 配置 + macOS 引擎/Windows 客户端本机 HID | `runtime-config.json` 的 `InputSync`（默认关闭）；仅支持 Logitech MX Master 3（`mx_master_3`）/ MX Keys（`mx_keys`）；HID++ `0x1814 Change Host`；macOS 用 IOKit HID、Windows 客户端用 HidSharp（Unifying 接收器索引 1..6）；`/api/monitor/input` 返回 `syncPlan`，客户端本机 `/api/hidpp/switch` 切连接在客户端的设备；`GET/PUT /api/monitor/sync-config` 配置；`POST /api/monitor/input {source, simulate:true}` 可模拟显示器切换 |
| 远程电源 / Windows 主机在线状态 | 可选 | 引擎机（server 配置） | `runtime-config.json` 的 `Power` 段（`PowerSetting`：enabled/name/macAddress/broadcast/wolPort/checkHost/checkPort/SSH 关机重启/sshKeyPath/autoWakeOnSync 默认关闭）；统一由 `Managers.Helper.PowerControlService` 提供短 TTL 缓存 + 并发去重的 TCP 在线探测、唯一 WOL 魔术包发送、SSH 关机/重启与「开机后等待上线」；`/api/power/status`（结构化：enabled/online/checkHost/checkPort/lastChecked/state/cached 等）、`POST /api/power/wake`（可 `wait=true`）、`POST /api/power/shutdown|reboot`。旧 `Crawler:WolBroadcast` / `Management:WakeOnLanPort` / `runtime-config wol` 仅作兼容回退；旧 `WakeOnLanService`/`WakeOnLanController` 与 `Utility` 旧 WOL 已移除 |
| 本地小模型（重命名兜底） | 可选 | 引擎机（server 配置） | `runtime-config.json` 的 `smallModel`（enabled/url/model，OpenAI 兼容或 Ollama `/api/chat`）；识别出的固定文件名替换模式存 DB 表 `filename_patterns`，重命名前自动应用 |
| OpenClash | 可选 | 网关 :9090 | 代理组切换/测速；`Crawler.ProxyBaseUrl`、`App.OpenClashUrl` |
| OneDrive + launchd | 可选 | 引擎机 | 每周日 21:00 自动备份 PostgreSQL 到 `~/HomeAvServer/Backups`，保留 8 份 |
| Jellyfin 兼容 API | 内置于 Headless | 引擎机 :3400 | Jellyfin/Infuse 索引播放，无需单独服务 |
| Docker（运行机） | 可选（Windows 机器已有） | 数据机 / 单机 | 跑 Postgres/Redis/Bark/FlareSolverr |

## 5. 核心数据流（改架构前先读）

- **配置**：`AppConfig.Initialize(basePath)` 读 `appsettings.json` → 填静态 Settings；`RuntimeConfigStore` 读 `runtime-config.json`（非空值覆盖）并同步 Redis 两个连接串；`DriveConfigStore` 读 `drives-config.json`（`LoadClient()` 为客户端本机模式：空则保持空列表、不播种盘符、MountRoot=null）；`FetcherConfigStore` 读 `fetcher-config.json`；WinForms 另有 `api-config.json`（local/remote）；AvPlayer 有 `avplayer-config.json`。**部署目录真实配置永不被发布/部署覆盖**。
- **客户端/服务器文件管理分离**：桌面壳 client 模式 → `HomeAvServerLauncher --mode client` → `ClientFilesSupervisor` 拉起 `HomeAvServerHeadless --client-files --port <随机> --token <随机> --server-url <url> --data-dir <dataDir> --config-dir <dataDir>/client-config`（仅 127.0.0.1）。本机文件服务使用独立 `client-config/`（`drives-config.json`、`conventional-folders.json`、`client-files.json`）与 `<dataDir>/{thumbnails,merge,playlists}`，实现与服务器同契约的本机文件端点（`/api/drives-config`、`/api/browse`、`/api/playtab/*`、`/api/playrecent/*`、`/api/codeplay/find`、`/api/remove-folder/*`、`/api/rename/execute`、`/api/duplicate/*`、`/api/thumbnail`+`/thumbs`、`/api/choosekeep/*`、`/api/manual-rename/*`、`/api/subtitle/*`、`/api/cover-sync/*`、`/api/operation*`、`/api/settings`、`/api/client-files/config`）；本机 opId 以 `lf` 开头供前端路由。非文件信息走服务器：`/api/client/metadata/{playtab,choosekeep,playhistory,covers,site-cover}`（DB/番号解析/封面），本机变更后异步 `POST /api/client/notify-rescan`（服务器清卡片库缓存、重扫自己的 AvPlayer/AvFiles，不合并客户端配置）；重命名解析 `POST /api/rename/resolve`、手动重命名 match/search、`/api/playrecent/reset`、`/api/playtab/refresh-cover` 仍由服务器提供（只按文件名/DB，不访问客户端文件）。本机文件夹配置用于全局去重、卡片库、补封面、番号播放索引等批量扫描；其他文件操作（清理、重命名、选择保留、最近播放、去重清理、单目录去重等）允许用户在页面自由选择任意本机文件夹，不做受管驱动器路径白名单限制（仅保留本机 token 鉴权）；`FileManager.GetDestRoot` 在非 Windows 未命中配置驱动器时取所选文件夹父目录（避免 `/Remove`、`/Renamed`）。本机索引方式 `builtin`（本机递归扫描）或 `everything`（Everything HTTP，结果按本机配置过滤）。**文件控制开关**：服务器 `runtime-config.json` 的 `fileControl.enabled`（`ManagementSetting.FileControlEnabled`，默认 false）只控制服务器 Web 端是否提供修改文件功能；客户端 `client-files.json` 的 `fileControlEnabled`（默认 true）独立控制客户端，不受服务器开关影响（本机服务 `/api/settings` 返回 `fileControlEnabled` 客户端有效值及 client/server 分项，其中客户端有效值只看本机开关）。关闭时：前端 `/api/settings` 经 `web-ui/src/lib/fileControl.ts` 隐藏清理文件夹/批量重命名/手动重命名/去重/选择保留入口与页面及播放/最近播放的删除按钮；服务器（用服务器开关）与客户端本机服务（用客户端开关）对 `remove-folder/execute`、`rename/execute`、`duplicate/clean|generate`、`manual-rename/execute|fixcode`、`choosekeep/delete`、`playrecent/move|delete`、`playtab/delete` 返回 403（读取/扫描/补封面/番号播放/字幕生成等不受影响）。所有请求要求本机 token（`X-Local-Token` 或 `localToken`），CORS 放开以便远端门户调用；Web 门户/普通浏览器始终走服务器配置与文件。
- **AV 文件索引**：`AvFileSyncService`（启动时 + 每 2h）并行跑本地扫描（G–P 约定目录；Everything 为严格模式，内置模式逐根目录检查）和 115 扫描（网盘根 `av` 目录递归 + 云下载任务列表）。**启动重试**：本地来源在启动扫描失败后于后台每 20 秒重试，最多 8 次（约 2 分 20 秒），适应 macOS 重启后 SMB 挂载晚于引擎启动的时序；成功或达到上限后写最终 meta，115 扫描不等待重试。结果写入 Redis 无 TTL：`avfiles:entries:everything`、`avfiles:entries:115`、`avfiles:byCode`、`avfiles:meta`。**失败保旧**：115 的 AV 目录或云下载列表任一失败、Everything 任一查询失败/截断、内置本地扫描任一已有缓存根目录缺失或枚举失败，都让整个来源扫描失败，只更新 `avfiles:meta` 的失败状态，绝不覆盖 entries/byCode；115 目录与云下载分页会核对接口 `count` 与已读取条目，提前空页/短页即失败。空结果或服务不可用同样保护旧数据；单个超长 SMB 文件无法读取大小时按未知大小 0 记录，不让整盘永久失败，并把不可读数量/最多 20 条样例写入 meta 供诊断。**缩量保护**：成功结果数量少于旧缓存总数时，只新增/更新本次命中项，不删除本次未出现的旧项；本次数量不少于旧总数时才按完整结果删除消失项，`meta.preserved` 记录暂缓删除数。用户明确确认要清理已删除文件时，可用手动触发参数 `allowShrink=true` 临时关闭缩量保护并允许零结果/按完整结果删除；自动定时扫描永不开启。仪表盘「AV 文件 Redis 索引」卡片展示两来源状态、失败原因、缩量待清理数、SMB 元数据不可读样例，并提供立即同步与确认后清理按钮。提交时先写临时 key，再在串行提交锁内用 Lua 原子切换 entries/byCode；无变化不写。**Windows 主机在线门禁**：宿主通过 `IHostPowerGate`（`Managers.Helper.PowerHostGate` → `PowerControlService`）注入；仅当启用远程电源且配置 `checkHost` 时生效——主机离线时本地（Everything/SMB 内置）扫描快速跳过（`ScanOutcome.HostOffline=true`，保留 Redis 旧数据并写入失败原因），不影响 115 扫描；`Power.autoWakeOnSync`（默认关闭）开启时仅在「定时」周期自动 WOL 并等待上线（最多 3 分钟），启动扫描与手动触发不自动唤醒。手动触发：`POST /api/avfiles/sync?source=all|everything|115`；查状态 `GET /api/avfiles/status`；明细导出 `GET /api/avfiles/export?source=everything|115`（`AvFileCsvExporter`，UTF-8 BOM + CRLF CSV，本地与 115 同列：文件名/文件大小（字节）/番号/番号前缀/格式/来源/路径或目录）。
- **远程电源 / Windows 主机在线状态**：`PowerControlService` 是唯一实现——TCP 探测 `checkHost:checkPort`（默认 445）判定在线，状态查询带 6 秒 TTL 缓存 + 并发去重（同一时刻仅一个探测任务；`?refresh=1` 强制刷新），返回 `PowerStatus`（enabled/online/state/monitoring/checkHost/checkPort/lastChecked/cached/wakeConfigured/shutdownConfigured 等，保持旧 `/api/power/status` 字段兼容）；WOL 魔术包同时发配置端口与标准 9/7 端口；`WaitUntilOnlineAsync` / `WakeAndWaitOnlineAsync` 提供显式「开机后等待上线」。依赖 Windows 主机/SMB 挂载的功能接入：`AvFileSyncService`（离线跳过）、`D115CloudLocalService`（离线时 `/api/d115/cloud-local` 快速返回 `hostOffline` 提示与唤醒配置，不枚举 SMB 目录）、`DashboardController`（`/api/dashboard/status` 的 everything 健康与 `everything-search` 离线快速提示）、`/api/cover-sync/start`（离线拒绝）。前端 `web-ui/src/lib/power.ts` 统一轮询 `/api/power/status`：仪表盘展示在线/离线与唤醒入口/离线横幅，115 页云下载本地状态离线提示并在主机上线后自动刷新，配置中心有「远程电源（Windows 主机）」区。不默认自动 WOL，保留「Windows NAS 按需开机省电」初衷。
- **挂载状态**：`Managers.Helper.MountControlService` 读取 `drives-config.json` 的受管盘并解析系统 `mount` 输出判定各挂载点是否已挂载；`GET /api/mounts/status` 返回 `totalCount/mountedCount/allMounted/drives[{letter,mountPath,mounted,mountPathExists}]/recoverSupported/recoverScript/platform`；`POST /api/mounts/recover` 在 macOS 通过 `launchctl kickstart -k gui/<uid>/com.homeavserver.mount-smb` 重启挂载看门狗（无 LaunchAgent 时直接运行项目内 `scripts/mount-smb.sh`，可用 `HOMEAV_MOUNT_SCRIPT` 覆盖）并等待约 10 秒返回最新状态。仪表盘「挂载状态」卡片逐盘显示已挂载/未挂载，提供「重新检测」「恢复挂载」按钮。
- **爬虫任务**：`CrawlBackgroundService` 按 `Crawler:CrawlHours`（默认 `[6,18]`，北京时间）每天两次抓取 JavLibrary + JavBus；启动/重启不立即抓取；爬虫任务**只读 Redis** 判断本地/115 是否存在（`/api/d115/exists` 只查 Redis 索引），不触发文件同步。JavLibrary / JavBus 按来源分别配置 3 级优先级（`Crawler.JavLibrarySteps` / `Crawler.JavBusSteps`：`direct` / `flaresolverr` / `fail`，遇 `fail` 立即停止）；`Crawler.FlareSolverrUrl` 为可选 FlareSolverr 组件地址；`FlareSolverrClient` 使用持久 session。JavLibrary 认证优先由本地 Chrome 扩展 `extensions/javlibrary-session-uploader` 同步：`GET/POST/DELETE /api/javlibrary/session`（状态端点不返回 Cookie 值），`/api/javlibrary/extension/zip|prepare` 下载/解压时把默认服务器地址写为当前 server origin；直连只在明确 403/Challenge/Access denied 时清 Redis，不再因普通正文含 `Cloudflare`/`ray ID` 误清。磁力站点固定 `sukebei.nyaa.si`。任务详情标签页（`web-ui/src/lib/taskTabs.ts` + `TopNav.tsx`，localStorage `homeav_task_detail_tabs_v1`）显示在主界面顶部标题栏「脱敏」之后，`TaskTab.taskIds[]` 支持同网站多任务；普通点击按单任务新增/激活，Shift+点击按 JavLibrary / JavBus / 多源归并：无同站标签则创建，已有则并入并合并重复同站标签。`TaskDetailsPage` 对 `taskIds[]` 并行取数，经 `web-ui/src/lib/taskMerge.ts` 按规范化番号去重 AV、磁力按 URL 取并集并按 `fileSizeBytes` 降序；首次打开默认 `filter=remote`（本地没有）、`hideVr=true`、`hideIn115=true`，均可取消；标签显示任务数，筛选/选择/滚动状态保留。点击顶部标签进入 `TaskDetailWindowPage`（所有标签常驻挂载仅 hidden 切换；兼容 `/crawler/tasks-window?add=<id>`）。「去VR」与「去115」是独立复选项，可以同时勾选，和「全部/本地已有/本地没有」筛选按交集组合。详情页选中磁力后除「复制选中」外还有「追加115」：`POST /api/shared/clipboard/append` 把同样内容追加到共享输入框（不替换，原内容与追加内容间空一行）；共享文本非空时显示「清除115」，连续两次确认后 `PUT /api/shared/clipboard {text:""}`。
- **从 URL 创建爬虫任务**（2026-12-25 起）：`POST /api/tasks/crawl/tabs` 的 `items` 每项是一个 URL，粘贴框按回车/换行分隔；`CrawlUrlHelper` 严格限定 `javlibrary.com` / `javbus.com`（含子域）http(s) URL，其他行跳过。`ISourceFetcher.GetUrlPageAsync` 抓一次 HTML 后按页面结构区分详情页/列表页：详情页处理当前 AV；列表页（演员/系列/类型等）从输入页开始跟随页面自身 `next` 链接，默认翻到末页，`maxPages`（1–2000，可空）限制每个列表最高页数。单个链接/条目失败、重复番号、循环分页都只记日志并继续；每条 AV 仍取按大小前 5 条磁力，页内详情与磁力搜索沿用 `BuiltinBrowserConcurrency` / `MagnetSearchConcurrency` / `MagnetSearchDelayMs`。Chrome 标签导入保持详情页-only（`allowListPages=false`），不展开列表页。
- **报表**：`/api/report/library`（本地索引）与 `/api/report/115`（115 索引）只读 Redis + DB 元数据聚合，不扫描文件；报表页两张卡片均有「导出明细 CSV」，直接导出当前 Redis 索引全部条目（`/api/avfiles/export?source=everything|115`），字段与 AV 文件索引导出一致。
- **DB 备份**：`DbBackupService` 用 Npgsql 直接导出全部 public 表为 zip（`backup.sql` + `manifest.json`）；CLI `HomeAvServerHeadless --db-backup [--out dir] [--keep N]`；HTTP `POST /api/db-backup/run`（并发返回 409）；现网由 launchd `com.homeavserver.db-backup` 每周日 21:00 用 curl 调 HTTP 接口。
- **配置备份/恢复**：`GET /api/config-backup/export` / `POST /api/config-backup/restore`（服务端与客户端本机 `ClientFileApi` 各一套）：每端只导出自己的配置目录全部顶层 `*.json` + 该端数据根的 `launcher.json`/`desktop.json`，新增配置文件放入对应配置目录即自动包含；服务端实际覆盖 runtime-config / appsettings / drives-config / conventional-folders / monitor-config / fetcher-config / api-config，客户端覆盖 api-config / client-files / conventional-folders / drives-config / fetcher-config。备份 `manifest.json` v2 带 `scope: server|client`，服务端文件名 `homeav-server-config-*.zip`、客户端 `homeav-client-config-*.zip`，恢复时验证范围并拒绝跨端（旧版无 scope 的备份仅按 server 兼容）；备份页按当前端显示范围与确认文案。恢复只覆盖包内对应文件，不删除当前端额外配置；恢复后立即重载已知 Store（server：RuntimeConfig/DriveConfig/ApiConfig/FetcherConfig/Monitor/Jellyfin；client：DriveConfig.LoadClient/ClientFilesConfig/ApiConfig），端口/启动项需重启。DB 备份导出 public schema 全部表（新增表如 `filename_patterns` 自动包含）。Redis 临时状态（如 `shared:clipboard`）、缓存（avplayer-cache / cover-cache）、任务队列与浏览器 localStorage 不属于配置备份范围。
- **DB 恢复/首次向导**：`DbRestoreService` 流式执行 `backup.sql`（COPY 文本导入，事务内完成，空表 setval 兼容）；CLI `HomeAvServerHeadless --db-restore <zip> [--replace] [--config-dir dir]`；HTTP `GET /api/setup/status`、`POST /api/setup/restore`（multipart 上传或 JSON path，后台 op）；门户 `/backup`「备份恢复」；启动器通过 `HOMEAV_CONFIG_DIR` 让引擎读取 `<dataDir>/config/appsettings.json`。
- **115 网盘（只读）**：登录态来自 Redis（Chrome 扩展 `extensions/115-session-uploader` 上传或手动保存）；前端「115 网盘」页（原「115下载」）只保留三块：① 会话状态（实时可用置顶、Redis 缓存会话、重检）② Chrome 扩展安装引导 ③ 共享输入框；网盘浏览/搜索/离线任务列表/批量添加离线下载/下载直链的前端入口已移除（后端 `/api/d115/*`、`offline-add/*` 端点保留，扩展仍用其认领批量离线任务）。**跨主机共享输入框**：115 网盘页「共享输入框」内容存共享 Redis key `shared:clipboard`（JSON `{text,version,updatedAt,updatedBy}`，`SharedClipboardStore`），端点 `GET/PUT /api/shared/clipboard`、`POST /api/shared/clipboard/append`（追加，中间空一行） + SSE `GET /api/shared/clipboard/stream`（`text/event-stream`，事件为同结构 JSON，15s 心跳；`SetAsync` 后进程内订阅广播，单实例引擎适用）；server 网页与 client 桌面端同一份内容，前端 EventSource 订阅实时更新 + 120ms 防抖 PUT（5s 兜底轮询），一端粘贴/清空另一端近实时同步，支持一键复制。**云下载本地状态**（115 网盘页最下方卡片，`D115CloudLocalService`）：读取 115 网盘根目录「云下载」文件夹的顶层内容（即 115 客户端云下载中展示的文件或文件夹；`D115Service.ListCloudDownloadFolderAsync`，内存缓存 5 分钟，`refresh=1` 强制刷新），与本地 115 下载目录顶层条目（各驱动器 `Download/115`，如 `P:\Download\115`，可用环境变量 `HOMEAV_D115_CLOUD_DIRS` 追加；跳过 `.115chrome_*` 附属文件）按名称（忽略大小写/去站点前缀/去扩展名/去重复后缀 `(1)`）与番号提取匹配，在每个任务名后标注「本地已有/本地无」并列出匹配到的顶层文件/文件夹；状态由服务端统一计算，server/client 共用。Windows 主机离线（启用远程电源在线检测时）快速返回 `ok=false, hostOffline=true` 与清晰提示/唤醒配置，不尝试枚举 SMB 目录；主机上线后前端自动刷新。端点 `GET /api/d115/cloud-local`、`POST /api/d115/cloud-local/delete { keys, dryRun? }`（只允许删除本地云下载目录顶层匹配条目：文件同时删同名 `.115chrome_*` 附属文件，文件夹递归删除；不信任客户端路径；前端删除需两次确认，支持多选与「全选本地已有」）。
- **配置中心**：门户 `/config`（`ConfigPage.tsx`）按区域读写 `/api/config`（`RuntimeConfigSnapshot`：统一应用端口/鉴权、驱动器与约定文件夹、文件控制功能开关 `fileControl.enabled`（默认关闭）、远程电源 `power`（Windows 主机在线检测/WOL/SSH 关机重启/`autoWakeOnSync` 默认关闭）、抓取优先级与 FlareSolverr 组件、Bark（`externalAccess`/`port` 同步 `launcher.json` 的 `bark.host/port`，启动器检测变化自动重启随包 Bark）、Jellyfin、搜索索引、`smallModel` 小模型等）与 `/api/drives-config`；显示器配置读写 `config/monitor-config.json`（`/api/monitor/config`、`/api/monitor/input`）。client 模式隐藏服务器专属配置（服务与网络、远程电源、抓取与爬虫、Bark、Jellyfin、小模型、显示器）。桌面 WebView 壳内额外显示「桌面应用」区（server/client 模式、外部地址、关闭行为、启停本机服务），经 `window.homeAvNative` → `launcher.json`/`desktop.json`。WinForms 配置页「远程电源（Windows 主机）」写同一 `power` 段（旧 `wol` 段原样保留回写）。
- **封面/去无字幕/回收站**：字幕封装成功后复制源视频同名封面为 `-C` 同名封面；补封面（`CoverSyncRunner`）单次并行扫描 keep/fin，先回填历史 `-C` 封面、补缺封面，再把无同名视频的孤儿 `.jpg` 移入同目录 `.trash/`；去重页「去无字幕 / 多余封面」按同一目录 `XXX-C.*` ↔ `XXX.*` 配对，先复制 `XXX.jpg → XXX-C.jpg`，再把普通版视频及普通版 `.jpg` 移入 `.trash/`（`Managers/SubtitleCleanupService.cs`、`TrashHelper.cs`）；接口 `/api/duplicate/subtitle-scan|clean`。`SubtitleCleanupService` 只把 ≥1MB 且不小于普通版 30% 的 `-C` 视频视为有效字幕版，失败任务残留的空/半截 `-C.mkv` 不会触发把普通版清走。JavBus 任务封面经 `/api/imageproxy` 加载；JavBus 的 `/pics/cover/...` 对新片常 404，此时自动回退同番号其它来源（JavLibrary 抓到的 DMM 封面，`DatabaseService.GetAlternateCoverUrlAsync`）并缓存映射，成功结果走 `CoverImageCache`。
- **字幕生成稳定性**：转写前先做 ffmpeg 音频预检（前 5 秒，瞬时读取失败重试 3 次，损坏/无音轨快速失败并给出明确错误）；WhisperJAV 失败时完整 stdout/stderr 写 `<dataDir>/subtitle-logs/` 且保留任务临时目录；`local_translate.py` 限制 `num_predict`/`repeat_penalty`、单次超时 180s，异常时自动拆半批次重试。任务失败时 `SubtitleErrorReport` 把原始异常归纳成通俗中文写入队列历史 `error`（旧记录读取时自动迁移），原始技术文本另存 `errorDetail` 供前端折叠查看；失败/取消时删除不完整的 `-C.mkv`，避免重新入队误判已存在。
- **双端一致性**：`HomeAvServer/AvPlayer/*.cs` 通过 csproj 源码链接编进 WinForms 与 Headless，改后必须两端同行为（含 `ClientBridgeApi.cs`、`CoverSyncRunner.cs` 的客户端注入钩子）。

- **桌面壳番号模糊查找（Spotlight 风格）**：`SpotlightOverlay.tsx` 挂在 App 根部，输入番号或片段后防抖调用 `/api/spotlight/search`（server 模式 `SpotlightController` 查 Redis 本地 AV 索引，client 模式经 localService 路由查客户端本机索引/Everything），`SpotlightFuzzyMatcher` 统一做忽略大小写/空格/连字符的精确、前缀、包含、字符顺序子序列与 Levenshtein 近似打分，按番号去重后**最多返回/展示 8 个结果**；方向键选择，选中项用 `Cover localFile`（server 结果可回退 DB 远程封面）显示缩略图；仅 `Space` 复用 `playSingleLocal` 播放，`Enter` 不触发播放以免与中文输入法切换英文冲突；`Esc` 关闭。独立原生面板无结果/搜索中只保留输入框，结果出现后 `ResizeObserver` 通过 `resizeSpotlight` 调整原生窗口高度：保持顶部位置不变、底部向下扩展，8 条结果在 760px 上限内完整展示不滚动，空结果不做无意义留白。server 端将 Redis 本地索引反序列化为进程内快照缓存 2 分钟（并发单飞重建）、DB 封面缓存 10 分钟，避免每次按键 HGETALL；client builtin 索引已有 10 分钟缓存。macOS 原生壳用 Carbon `RegisterEventHotKey` 注册全局 `⌘\``（失败时退回 `NSEvent` App 内监听），Windows 壳用 `RegisterHotKey` 注册全局 `Ctrl+\``；热键打开独立无边框浮动面板加载 `/spotlight`（macOS `SpotlightPanel: NSPanel`、Windows 无边框置顶小 `Form`），**不调用/不拉起主窗口**，关闭面板调用原生 `hideSpotlight` 并恢复之前的前台应用；macOS `NSEvent` 本地监听与 Windows `IMessageFilter` 都在原生层捕获 `Esc` 并隐藏面板，避免被输入法/网页吞键。主窗口与面板共用原生桥，桥请求 id 使用随机起点，macOS/Windows 原生层按请求来源把异步回复发回实际发起的 WebView（避免面板等待 `getLocalService` 永不返回）。普通浏览器/主页面内也监听 `Meta/Ctrl+Backquote`并在当前页弹出同一组件。

## 6. 端口速查

> Next 单机版已将门户/管理 API/AvPlayer 合并到同一应用端口（默认 3000，`/av` 前缀为 AvPlayer）；Jellyfin 仍独立 3400（可选）。

3000 统一应用端口（门户 + 管理 API + /av AvPlayer）｜3400 Jellyfin 兼容（可选）｜9099 FlareSolverr（可选）｜9098 Redis｜9097 PostgreSQL｜9096 Bark｜9300 115 CDP（旧功能可选）｜61010 Everything HTTP（Windows 可选）｜30000 WOL（可选；实际端口由 `power.wolPort` 配置，0 时回退旧 `Management:WakeOnLanPort`，并同时发送标准 9/7 端口）

## 7. 新环境部署要点（详见 docs/USAGE.md / docs/LAUNCHER.md）

1. 先判断本机 OS：`uname`（macOS/Linux）还是 Windows（`$env:OS` / `cmd`）。Mac/Linux 跑 Headless；Windows 可跑 WinForms（local/remote）或 Headless。单机合并部署时 Postgres/Redis/Bark/FlareSolverr 用 Docker 跑在本机，把 `appsettings.json` 的 host 全部填 `127.0.0.1`。
2. 按手册安装外部组件 → 写部署目录 `appsettings.json`（从 `appsettings.example.json` 复制改占位符）→ `bash web-ui/build.sh` → `dotnet publish` → 部署（Mac 用 rsync 保护清单 + `scripts/restart-headless.sh`；Windows 备份/还原配置后 robocopy）。
3. 启动后逐项验证：`/api/dashboard/status`、`/api/avfiles/status`、`/api/config`、`/api/power/status`、3000 门户、DB `videos` 行数、AV 索引条目、报表接口、Bark 测试推送、`115 /api/d115/status`。
4. 安全：真实凭据只留部署机配置；不要把 `appsettings.json`、`drives-config.json`、`runtime-config.json`、`api-config.json`、`fetcher-config.json`、`avplayer-config.json` 提交进仓库；文档写占位符。

## 8. 架构变更时的「记忆更新」硬性规则

**任何架构变更必须同步更新文档并在同一个提交里提交**，否则视为未完成。变更包括但不限于：新增/删除外部组件或服务、端口、配置项或配置文件、Redis key 及 TTL、数据库表结构、后台任务（定时/周期/触发）、API 端点新增或语义变化、部署流程/路径/launchd/脚本、双端模式差异、115/Everything/Bark 集成方式、备份/恢复机制。

要更新的文件：
- `AGENTS.md`（架构摘要、拓扑、组件表、数据流）
- `README.md`（**每次改动都要同步检查/更新**：项目简介、项目初衷、特性、运行形态、端口、配置、部署说明、项目结构等）
- `docs/USAGE.md`（用户可见功能、配置中心、页面行为变化时）
- `docs/LAUNCHER.md`（启动器/数据目录/部署流程变化时）
- `HomeAvDesktop/README.md`（桌面壳/客户端行为变化时）
- 涉及开发约束变化时更新 `CLAUDE.md`
- 同步 `/Users/shuangqiu/OneDrive/HomeAvServer/Memory/` 对应文档与 `00-PROJECT-MEMORY.md`

## 9. 关键坑位（AI 部署容易踩）

- 部署后必须用 `scripts/restart-headless.sh`（会杀光所有遗留实例并校验端口），不要手动 kill 单个 PID，否则旧实例占 3200、新实例成孤儿（表现为新端点 404）。
- headless 由 `~/.dotnet/dotnet HomeAvServerHeadless.dll` 运行（macOS 菜单栏/App 方式），部署目录 `<DEPLOY_DIR>`；发布用目录发布（`wwwroot` 不能单文件）。
- 部署/发布必须使用保护清单，不覆盖数据目录中的运行时配置与日志、上传/备份目录。
- launchd 沙箱下启动的 dotnet 进程可能连不到局域网 DB（`No route to host`）→ 定时任务用 `curl` 调本机 HTTP API 触发，而不是在 launchd 里直接跑 dotnet 连 DB。
- 数据机 sshd 的 keyboard-interactive 损坏：SSH 连接加 `-o PreferredAuthentications=publickey,password`；Windows 管理员 key 在 `C:\ProgramData\ssh\administrators_authorized_keys`，SSH 默认 shell 是 cmd.exe。
- Windows git 无 GitHub 凭据时用 `git bundle` 同步；WinForms 发布后必须还原 `appsettings.json` 等配置。
- 115 依赖的浏览器/扩展/登录态是程序外的手工前置条件，新环境必须单独安装并登录；`--remote-debugging-port=9300` 不可少。
- 爬虫/索引任务不要擅自恢复实时扫描或改回本地 `local_videos`（已删除）；本地判定只看 Redis `avfiles:entries:everything`。
