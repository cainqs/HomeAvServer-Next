# HomeAvServer

自托管的本地 AV 资料库与家庭媒体管家：把散落在本地磁盘 / NAS 上的影片统一整理、播放、检索和管理，所有数据都留在你自己的机器与局域网内。后端 .NET 10、前端 React，桌面端与无头服务共享同一套 API。

> **新用户使用指南**：先读 [`docs/USAGE.md`](docs/USAGE.md)（安装、配置中心、页面功能、抓取策略与排障）。
> **AI Agent / 新环境部署**：先读 [`AGENTS.md`](AGENTS.md)（架构与外部组件总览）与 [`docs/USAGE.md`](docs/USAGE.md)；架构或功能变更时必须同步更新 README、相关文档与 OneDrive 记忆。

---

## 项目初衷

HomeAvServer 为「**NAS + 常开小主机**」的家庭组合而设计，让合适的设备做合适的事：

- **小主机常在线，负责「动脑」**：一台低功耗小主机（如 Mac mini / 迷你主机）7×24 待命，运行抓取任务、元数据库、Redis 索引、Bark 推送、115 会话与定时后台任务，随时为家里提供最新的番号信息、封面与检索能力。
- **Windows NAS 按需开机，负责「动手」**：存影片的 Windows NAS 不必全天候耗电。需要整理影片、批量重命名、去重、清理、播放，或使用 Jellyfin / Infuse 时再开机，由桌面客户端直接在存放文件的机器上完成本地操作。
- **分工协作，省电又顺手**：抓取与元数据交给全天在线的小主机，文件整理与播放交给 Windows NAS；高功耗的存储与媒体机按需唤醒，低功耗的小主机持续提供信息服务，既保持随时可用，又能实实在在省电。

---

## 特性

- **影片库管理**：按盘符（G–P 多盘）与目录管理影片，自动扫描、缩略图、分类（`Renamed` / `Fin` / `Keep` / `RemoveFolder` 等规则目录）
- **本地播放**：空格 / 点击直接拉起本机播放器（PotPlayer / IINA），支持多选批量复制播放列表；番号（`XXX-001`）识别与番号直达播放
- **AvPlayer 播放服务**：浏览器内在线播放（`/av` 前缀，统一端口），M3U 播放列表导出；扫描索引自动排除任意层级的 `.trash` 回收站目录，并清理/去重历史缓存中的重复路径（避免回收站条目重复导致首页全是同一个视频）；本地封面 URL 带路径/大小/修改时间版本号（`/av/cover/{id}?v=...`）并设置缓存头，索引重排后不会命中旧封面缓存
- **仪表盘应用监控**：`/api/dashboard/resources` 返回当前引擎进程的 CPU 使用率（整机核心占比）、工作集/托管堆内存、线程数、PID、运行时长及最近 60 次采样历史；仪表盘顶部「当前应用占用」卡片每 3 秒轮询并绘制 CPU/内存趋势图
- **日志精简**：引擎/门户/本机文件服务将 ASP.NET Core 逐请求 Info 日志降为 Warning、Kestrel 连接断开警告降为 Error、`System.Net.Http.HttpClient` Info 降为 Warning，保留启动与爬虫/数据库等应用层日志，`engine.log` 不再按请求暴涨
- **管理后台**（3200）：仪表盘、驱动器配置、查重 / 全局查重、手动 / 规则重命名、删减文件夹、番号查询、最近播放
- **爬虫后台任务**：JavLibrary / JavBus 元数据与磁力抓取；每个来源可配置 3 级抓取优先级（直连 / FlareSolverr 组件 / 失败），任务列表 / 详情（JavBus 封面 404 时自动回退同番号 DMM 封面）、磁力链接复制；点击任务只在顶部新增/激活详情标签并留在列表页，可连续打开多个任务，点击顶部标签再查看详情；详情页「去VR」「去115」为可同时勾选的独立筛选项，结果取交集
- **按网站合并任务详情（Shift+点击）**：任务列表普通点击仍为单任务标签；Shift+点击时，若当前没有同网站（JavLibrary / JavBus / 多源）标签则创建，已有则把点击任务并入同网站标签。合并页按规范化番号去重 AV，磁力按 URL 取并集并按大小降序重排；任务标签显示合并数量，筛选/选择/滚动状态保留。详情首次打开默认选中「本地没有」「去VR」「去115」，均可手动取消。悬浮栏在「复制选中」「追加115」之后，若 115 共享输入框非空则显示「清除115」，清空需连续两次确认
- **从 URL 创建任务**：多行输入按回车分隔，只接受 JavLibrary / JavBus 链接并自动跳过其他行；详情页抓当前 AV，演员/系列/类型等列表页从当前页逐页跟随 next 直到末页，可填每个列表最高页数（留空=全部，1–2000）；每条 AV 取按大小排序前 5 条磁力，单行失败不中断任务
- **JavLibrary 本地 Chrome 会话扩展**：配置中心「抓取与爬虫」（仅 server 模式）内置 `extensions/javlibrary-session-uploader` 下载/解压。扩展读取正常 Chrome 的 `.javlibrary.com` `cf_clearance` 与真实 UA，Cookie 变化立即上传并默认每 5 分钟同步；服务端 `/api/javlibrary/session` 只返回状态/长度，不泄露 Cookie。无有效会话时可创建 `active:false` 后台标签让正常 Chrome 自行通过 Cloudflare，上传后关闭，不切换当前标签；Access denied/人工验证会停止并提示。HomeAV 同出口直连复用会话，明确 403/Challenge 时清缓存等待扩展重传；仪表盘「JavLibrary Cookie」卡片显示可用性、同步/到期时间、来源与刷新请求状态
- **本地文件索引**：Everything HTTP / 内置文件系统扫描 G–P 指定目录，连同 115 网盘 `av` 目录与云下载任务列表写入 Redis（启动 + 每 2h，无 TTL）；启动扫描若因 SMB 尚未挂载等原因失败，会每 20 秒重试、最多 8 次（后台进行，不阻塞 115 扫描），挂载稍晚完成时会自动补扫；任一部分获取失败、115 分页总数不符或 Everything 结果截断都放弃该来源本次更新并保留旧数据；成功结果少于旧缓存总数时暂缓删除未命中旧项，用户确认删除后可用手动同步 `allowShrink=true` 或仪表盘索引卡片显式清理；卡片同时展示失败原因、暂缓删除数及无法读取大小的 SMB 路径样例；Windows 主机离线时快速跳过本地扫描并保留旧数据（`Power.autoWakeOnSync` 默认关闭）。本地与 115 索引均可在报表页导出当前全部明细 CSV（文件名、文件大小字节、番号、番号前缀、格式、来源、路径/目录）
- **115 网盘（只读）**：门户「115 网盘」页（`/d115`，原「115下载」）包含：会话状态（实时可用置顶）、内置 Chrome 扩展（`extensions/115-session-uploader`）安装引导上传登录态、跨主机实时同步（SSE）的「共享输入框」（server 与 client 共用，用于复制磁力链接，支持一键复制；任务详情页「追加115」可把选中磁力追加进去，保留原内容空一行分隔）；页面最下方「云下载本地状态」列出 115 网盘「云下载」文件夹内展示的条目，比对各驱动器 `Download/115` 顶层文件/文件夹，标注每个条目是否已下载到本地，支持多选/全选本地已有并两次确认后删除本地文件或文件夹；Windows 主机离线时快速提示离线并提供唤醒入口，不等待 SMB 目录枚举；后端仍保留网盘浏览/搜索/离线任务/下载直链等只读 API
- **远程电源与 Windows 主机在线状态（统一能力）**：`PowerControlService` 统一 TCP 在线探测（短 TTL 缓存 + 并发去重）、WOL 开机与 SSH 关机/重启；仪表盘展示在线/离线状态、唤醒入口与离线横幅，依赖 Windows 主机的功能（定时/手动 AV 索引同步、115 云下载本地状态、本地文件搜索、补封面）离线时快速跳过或给出清晰提示；配置在配置中心「远程电源（Windows 主机）」（`runtime-config.json` 的 `Power` 段，兼容读取旧 WOL 配置）；默认不自动唤醒，保留按需开机省电
- **挂载状态检测与恢复**：`GET /api/mounts/status` 检测 `drives-config.json` 受管盘挂载点状态，`POST /api/mounts/recover` 触发恢复挂载（macOS 重启 `com.homeavserver.mount-smb` 看门狗 / 运行项目内 `scripts/mount-smb.sh`）；仪表盘「挂载状态」卡片逐盘展示并对未挂载项提供一键恢复
- **配置中心**：门户 `/config` 按区域管理端口/鉴权、驱动器与约定文件夹、文件控制功能开关（默认服务器关闭 / 客户端开启）、远程电源（Windows 主机在线检测/WOL/SSH 关机重启/定时同步自动唤醒开关）、抓取优先级与 FlareSolverr 组件、Bark（可切换允许局域网访问与端口）、Jellyfin、搜索索引、显示器切换配置、本地小模型（重命名兜底）等；client 模式仅展示客户端本机配置
- **播放与字幕体验**：本地播放页/最近播放/选择保留/番号播放等位置对有中文字幕（`-C` / 中文字幕标记）的文件显示「中字」胶囊；所有按钮具备悬停/按下/抬起反馈并使用统一紫红强调色；
- **智能处理与清理**：小模型分析无法匹配的文件名并记录 `filename_patterns` 替换规则；字幕生成成功后复制 `-C` 同名封面；补封面清理孤儿封面；去重页支持同目录 `-C` 与普通版配对清理（`去无字幕 / 多余封面`）——清理文件统一移入同目录 `.trash/` 回收站
- **播放页增强**：`仅中文` 筛选（影响展示/翻页/随机）；实验性 `猜我喜欢`（按收藏偏好加权随机 25 个，每次换一批）；最近播放播放后即时更新次数与主题色高亮
- **显示器联动键鼠切换（可选）**：切换显示器输入源时同步把 Logitech MX Master 3 / MX Keys 切到配置的设备通道（HID++ Change Host；默认关闭，server 端配置映射；macOS 服务端与 Windows 客户端本机服务各自切换连接在本机的设备）
- **桌面 WebView 壳（HomeAvDesktop/）**：macOS WKWebView + Windows WebView2 加载同一门户；托盘/关闭行为、启停本机服务、配置中心桌面区；client 模式下文件管理/操作在本机执行（独立本机驱动器配置 + 本机文件服务，DB 等元数据仍来自服务器），详见 `HomeAvDesktop/README.md`
- **桌面壳 Spotlight 风格番号模糊查找**：全局 `⌘\``（macOS）/`Ctrl+\``（Windows）只弹出独立无边框浮动面板，不把主窗口拉到前台；无结果或搜索中只显示输入框，有结果后保持顶部不动、按内容向下扩展，8 条结果尽量一次展示且不滚动；输入完整番号或片段后对全部本地文件做大小写/连字符无关、前缀/包含/近似拼写模糊匹配，按匹配度展示最多 8 个结果与当前项封面缩略图；方向键选择，仅 `Space` 直接用本地播放器打开（`Enter` 保留给中文输入法切换英文），`Esc` 由原生层捕获并隐藏面板回到之前的应用；server/client 模式分别查服务器本地索引/客户端本机索引，server 索引快照缓存 2 分钟、封面缓存 10 分钟，避免每次按键重复读取 Redis
- **报表**：本地报表与 115 报表（仅读 Redis 索引 + DB 元数据）；两张报表卡片各带「导出明细 CSV」，本地与 115 使用完全相同的列结构
- **收藏「喜爱」**：三端共享（`favorite_codes`）
- **Bark 推送**：爬虫开始/完成多设备推送；支持随包 bark-server / 公共 `https://api.day.app` / 自建服务
- **DB 备份 / 恢复**：导出/导入 PostgreSQL 全量 zip；支持立即备份到指定文件夹、备份恢复页导入备份
- **配置备份 / 恢复**：服务端与客户端本机各导出自己的全部顶层 JSON 配置（新增 JSON 自动纳入）+ 对应端 `launcher.json`/`desktop.json`；备份 manifest 带 `server/client` 范围标识并拒绝跨端恢复，备份页按当前端显示范围与确认提示
- **缓存**：Redis（CSRedis + StackExchange.Redis）
- **多端**：Windows 桌面客户端（WinForms）+ 跨平台无头服务（macOS / Windows / Linux）+ 桌面 WebView 壳（HomeAvDesktop）
- **手机竖屏 H5 适配**：门户 Web UI 针对手机竖屏（约 360–430px 宽）做了响应式改造——顶部导航自动换行/横向滑动（显示器快捷切换与「脱敏」开关在手机端仍可用）、管理台侧栏在窄屏改为「当前页面标题 + 抽屉菜单」、多列网格折成单列、宽表格放入容器内横向滚动、弹窗限制高度并内部滚动、卡片悬浮操作在触屏/窄屏常驻、使用 `100dvh` 与 iOS 安全区（`env(safe-area-inset-*)`）；播放/最近播放/番号播放/字幕页在手机端自动把「本地播放」切换为浏览器内「在线播放」（AvPlayer 流，点击立即弹出加载态、首项解析完成即起播，支持队列上一项/下一项，不离开当前页面）；断点统一用 Tailwind `md`（≥768px），桌面横屏（≥1024/1280px）与桌面 WebView 壳外观保持不变。针对 Tailscale / 慢网络：门户按路由懒加载（首屏主包由约 500KB 降至约 270KB），引擎对文本类响应（JS/CSS/HTML/JSON/SVG）启用 Brotli/Gzip 压缩（视频流与 SSE 不压缩），首屏传输体积约缩小 5 倍

## 2026-12-25 稳定性与交互修复汇总

- **爬虫任务多开**（PR #20）：任务列表点击只新增/激活顶部详情标签，仍留在列表页，可连续打开多个任务；点击顶部标签才进入详情，各标签筛选与滚动状态继续保留。
- **任务详情多选筛选**（PR #21）：`去VR` 与 `去115` 改为独立复选项，可同时勾选，并与 `全部 / 本地已有 / 本地没有` 基础筛选取交集。
- **AV 文件索引失败保旧**（PR #22）：115 的 `av` 目录或云下载列表任一失败、本地已有缓存根目录缺失或枚举失败时，整次来源更新作废，只写失败 meta，不覆盖 Redis entries/byCode。
- **缩量保护**（PR #22）：成功扫描结果少于旧缓存总数时，只新增/更新命中项，不删除本次未出现的旧项；四类 `avfiles:*` key 均无 TTL。
- **超长 SMB 路径容忍**（PR #23）：文件已成功枚举但大小无法读取时按未知大小 0 记录，不阻断整盘扫描；仅根目录缺失或枚举失败才放弃整次更新。
- **显式清理已删除项**（PR #24）：用户确认删除后，手动同步可传 `allowShrink=true` 按本次完整结果清理历史失效条目；自动定时扫描仍保持缩量保护。
- **AV 索引可运维性**（PR #27）：115 目录与云下载任务分页核对接口总数，提前空页/短页判失败保旧；仪表盘新增 AV 索引卡片，显示失败原因、缩量待清理数、SMB 大小不可读样例，并支持立即同步与确认后清理。
- **原子部署与回滚**（PR #27）：`scripts/deploy-next-macos.sh` 只允许干净的 `origin/main`，构建后先准备完整引擎，等待旧进程链和全部端口释放，再原子切换；健康检查失败自动恢复上一版，数据目录配置不动。
- **工程卫生**（PR #26）：门户 hashed assets 不再提交 Git，只在构建/发布时生成；移除废弃 `WithOpenApi`、显式丢弃后台任务、清理无用字段与重复 using，完整构建警告由上千条降至 22 条既有 nullable 提示。

## 两种运行形态

| 形态 | 说明 |
|---|---|
| **HomeAvServer**（WinForms，`net10.0-windows`） | Windows 桌面 UI。可作为 server 自托管 AvPlayer(3100) + Management(3200) + 爬虫后台任务；也可进入 **remote 模式** 只做客户端，把操作打到远端 API |
| **HomeAvServerHeadless**（无头，`net10.0`） | 控制台程序，可自包含运行于 macOS / Windows / Linux。推荐经启动器运行：单一应用端口同时提供门户、管理 API、AvPlayer 与爬虫 API |

> 两者的**后端 API 能力与代码完全相同**：`HomeAvServer/AvPlayer/*.cs` 经 csproj `Link` 源链接同时编进两个程序集，零复制、零漂移。区别只在 UI 载体——WinForms 有桌面 UI，Headless 只有 Web UI。

## 端口一览

| 端口 | 服务 | 说明 |
|---|---|---|
| 3000 | 统一应用端口 | 门户 + 管理 API（`/api/*`）+ AvPlayer（`/av/*`）+ 爬虫 API；默认值 |
| 3400 | Jellyfin 兼容 API | 可选独立端口，供 Jellyfin/Infuse |
| 9096 | Bark 推送 | 自建/外部 bark-server |
| 9097 | PostgreSQL | 影片元数据/番号/收藏/爬虫任务 |
| 9098 | Redis | 缓存 + AV 文件索引 + 115 会话 |
| 9099 | FlareSolverr | 可选抓取组件（Docker/外部实例），`/v1` API |
| 9300 | 115 调试端口 | 旧版 115 功能可选；当前 115 只读浏览不依赖 |
| 61010 | Everything HTTP | Windows 媒体机 Everything 搜索服务（可选） |
| 30000 | Wake-on-LAN | UDP 唤醒（旧配置默认端口；实际端口由 `power.wolPort` 配置，0 时回退旧 `Management:WakeOnLanPort`，同时发送标准 9/7 端口） |

> 旧版 WinForms local 模式仍可能使用 3100（AvPlayer）/ 3200（Management）独立端口；Next 推荐单端口运行。

使用说明见 [`docs/USAGE.md`](docs/USAGE.md)，启动器部署见 [`docs/LAUNCHER.md`](docs/LAUNCHER.md)，架构与开发约定见 [`AGENTS.md`](AGENTS.md) / [`CLAUDE.md`](CLAUDE.md)。

## 技术栈

- **后端**：.NET 10 / C# 13，5 个工程（`HomeAvServer` / `HomeAvServerHeadless` / `Managers` / `JavLibraryCrawler` / `Playground`）
- **前端**：React 18 + Vite + TypeScript + Tailwind（`web-ui/`，构建产物打进 `wwwroot/portal`）
- **数据**：PostgreSQL 16（`javlibrary`）+ Redis（缓存 / AV 文件索引 / 115 会话）
- **媒体处理**：FFmpeg（缩略图 / 合并 / 字幕封装）；本地播放 PotPlayer / IINA
- **爬虫**：JavLibrary / JavBus（可按来源配置直连 / FlareSolverr 组件 / 失败优先级）；可选 FlareSolverr（Docker）+ Bark 推送
- **桌面壳**：macOS WKWebView（Swift，`HomeAvDesktop/macOS/`）+ Windows WebView2（`HomeAvDesktop/windows/`）

## 快速开始

```bash
# 构建整个解决方案
dotnet build

# 只构建业务类库
dotnet build Managers/Managers.csproj

# 运行 WinForms 桌面版
dotnet run --project HomeAvServer/HomeAvServer.csproj

# 构建 Web UI 到 wwwroot/portal（生成目录，不提交 Git；在 dotnet publish 前执行）
bash web-ui/build.sh

# 手动验证用 Playground 控制台
dotnet run --project Playground/Playground.csproj
```

> 无正式测试框架，用 `Playground` 控制台工程做手工验证。

## 配置

配置只在**部署环境**维护，代码库只带空模板（`HomeAvServer/appsettings.json`）；部署时不得覆盖部署机上的真实配置。运行时敏感配置（`drives-config.json`、`avplayer-config.json`、`*.local.json`）已 gitignore，不进代码库。

| 配置 | 内容 |
|---|---|
| `appsettings.json` | `App` / `Folders`（FFmpeg、PotPlayer、IINA、规则目录名）/ `Redis` / `Search` / `Management` / `AvPlayer` / `Portal` / `Crawler:*`（DB、Redis、Bark、Everything、Proxy；旧 `Crawler:WolBroadcast` 仅兼容回退）/ `Api`（`local` 或 `remote`） |
| `runtime-config.json` | 配置中心保存的运行时配置（端口/鉴权/驱动器/文件控制/`power` 远程电源段/抓取/Bark/Jellyfin/搜索/小模型等）；`power` 段由 `PowerControlService` 唯一消费，旧 `wol` 段仅作 `power.broadcast`/`power.wolPort` 为空时的兼容回退 |
| `drives-config.json` | 驱动器配置（`mountPath`；`folders` 自动为全部约定俗成文件夹），门户「配置中心 → 驱动器与文件夹」可增删驱动器 |
| `avplayer-config.json` | AvPlayer 视频目录（覆盖 `appsettings` 的 `VideoDirectories`） |

路径与运行形态相关：WinForms（server 身份）用 **Windows 本地盘符**；Headless 用 **server 本机路径或挂载路径**（如 `/Volumes/NAS1`），不能填 `G:\`。

## 部署

- **单机启动器（MVP，推荐新用户）**：`HomeAvServerLauncher` 首次运行选择「本机运行服务 / 连接外部服务器」；本机服务自动拉起 PostgreSQL、Redis 与 Headless 引擎，门户「备份恢复」可在空库时导入备份 zip。详见 [`docs/LAUNCHER.md`](docs/LAUNCHER.md)。
- **Next / macOS / m4 发布**：运行 `scripts/deploy-next-macos.sh`。脚本只允许干净的 `origin/main`，先构建门户并发布到临时目录，等待旧桌面壳/启动器/引擎/PG/Redis/Bark 全部退出且端口释放，再原子切换引擎目录；新版本健康检查失败自动恢复上一版，数据目录配置不会被覆盖。

- **新环境使用 / 部署**：[`docs/USAGE.md`](docs/USAGE.md)（使用指南）+ [`docs/LAUNCHER.md`](docs/LAUNCHER.md)（启动器）
- **macOS + NAS 挂载**：Headless 部署于本机，NAS 共享通过 `~/mnt/{盘符}` 固定挂载点接入，重挂载 / 重启路径永不漂移（LaunchAgent 掉线看门狗）。完整方案见 [`scripts/mount-smb-README.md`](scripts/mount-smb-README.md)，诊断脚本 `scripts/check-mounts.sh`
- **一键启动**：`start-all.sh`（挂载视频盘 → 启动 Headless）；部署后重启统一用 `scripts/restart-headless.sh`
- **115 扩展**：登录态上传扩展 `extensions/115-session-uploader` 已内置（门户 `/d115` 下载/解压/加载已解压的扩展程序）；当前 115 为只读浏览/搜索/下载直链，不提供添加离线任务
- **JavLibrary 扩展**：本地 Chrome 会话同步扩展 `extensions/javlibrary-session-uploader` 已内置，在配置中心「抓取与爬虫」下载或解压到 server 数据目录；默认服务器地址跟随当前 server origin

## 项目结构

```
HomeAvServer/               WinForms 桌面 UI（Main.cs，tab 界面）；AvPlayer/*.cs 源链接共享
HomeAvServerHeadless/       无头控制台服务（统一端口 + 爬虫 + 索引 + 备份 + DB 恢复 CLI）
HomeAvServerLauncher/       单机启动器（server/client 模式、托管本机 PostgreSQL/Redis/引擎、首次向导）
Managers/                   业务逻辑类库（设置 / 文件管理 / 驱动器 / Redis 缓存 / 报表）
JavLibraryCrawler/          爬虫库（JavLibrary / JavBus + DB / Redis / Bark / Everything / 代理 / AV 索引 / DB 备份）
Playground/                 手工验证用控制台
extensions/                 Chrome MV3 扩展（115 登录态、JavLibrary 会话同步）
web-ui/                     React 前端（Vite），build.sh 发布到 wwwroot/portal
scripts/                    macOS NAS 挂载 / 诊断 / 重启 / 字幕 / Windows PotPlayer 启动器
docs/                       USAGE.md（使用指南）、LAUNCHER.md（启动器）
AGENTS.md                   AI 入口：架构、外部组件、部署与文档更新规则
CLAUDE.md                   开发约定（C#/前端/双端一致性）
start-all.sh                一键启动
```

## 常见问题

- **重新挂载后不认盘？** 见 [`scripts/mount-smb-README.md`](scripts/mount-smb-README.md) —— 固定挂载点方案已根治；诊断用 `scripts/check-mounts.sh`。
- **Web 端「本地播放」没反应？** 需本机已注册对应协议（PotPlayer / IINA），浏览器可能拦截播放器启动。
- **爬虫抓取失败？** 到门户 `/config` 配置每个来源的抓取优先级（直连 / FlareSolverr / 失败）与 FlareSolverr 组件地址，确认 PostgreSQL/Redis 可用并查看「抓取任务」日志；详见 [`docs/USAGE.md`](docs/USAGE.md) §8。
- **更全的故障排查？** 见 [`docs/USAGE.md`](docs/USAGE.md) §8。
