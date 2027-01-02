# HomeAvServer 使用指南（用户 / AI）

> 目标读者：第一次接触本项目的用户、部署者和 AI 协作代理。本文覆盖「怎么装、怎么配、每个页面做什么、抓取策略怎么选、日常排障」。
> 更偏运维/开发约束的文档见 [`AGENTS.md`](../AGENTS.md)、[`docs/LAUNCHER.md`](LAUNCHER.md)。

## 1. 项目是什么

HomeAvServer 是自托管的本地 AV 资料库系统，数据只保存在你自己的机器和局域网内：

- 管理存放在本地磁盘 / NAS 上的影片（目录规则：`Keep`、`Fin`、`Renamed`、`RemoveFolder`、`Download` 等约定文件夹）；
- 提供 Web 门户、在线播放（AvPlayer）、本地播放器拉起（PotPlayer / IINA）、搜索、报表、去重/重命名/清理文件夹/选择保留/补封面/字幕等工具；
- 可选抓取 JavLibrary / JavBus 的元数据和磁力链接，结果写入 PostgreSQL/Redis；
- 可选 115 网盘只读浏览/搜索（通过 Chrome 扩展上传登录态）；
- 可选 Bark 推送、Jellyfin/Infuse 兼容 API、Everything 搜索、显示器输入源切换。

### 项目初衷

HomeAvServer 适合「NAS + 常开小主机」的家庭组合：低功耗小主机 7×24 在线，负责抓取元数据、定时任务、数据库、Redis 索引、Bark 与 115 会话等「信息服务」；存影片的 Windows NAS 按需开机，负责影片整理、批量重命名、去重、清理、播放以及 Jellyfin/Infuse 等「文件与媒体服务」。小主机全天在线随时提供抓取信息，Windows NAS 开机后即可整理和播放 AV，在保持随时可用的同时节省电力。

### 运行形态

| 形态 | 说明 |
|---|---|
| **HomeAvServerHeadless** | 推荐。跨平台无头服务（macOS / Windows / Linux），一个进程提供门户、管理 API、AvPlayer（`/av` 前缀），Jellyfin 兼容 API 可选独立端口 |
| **HomeAvServer（WinForms）** | Windows 桌面端；可 local 模式自带后端，也可 remote 模式连接远端 Headless；文件类操作必须在文件所在机器执行 |
| **HomeAvDesktop** | 桌面 WebView 壳：macOS 用 WKWebView，Windows 用 WebView2，加载同一套 React 门户；含托盘/菜单栏、关闭到托盘/退出、启动本机服务等 |
| **HomeAvServerLauncher** | 单机启动器：首次运行选择「本机运行服务 / 连接外部服务器」，server 模式自动拉起本机 PostgreSQL、Redis、可选 bark-server 与 Headless 引擎；client 模式拉起本机文件服务 |

> **重要原则**：文件重命名、删除、移动、清理等操作由**持有文件的引擎进程**执行。分体部署时（例如影片在 Windows、引擎在另一台机器），这些操作必须走 Windows 本机引擎 / WinForms local 模式，不能把远端路径直接交给另一台机器。

### 客户端 / 服务器文件管理分离（桌面客户端 client 模式）

桌面客户端（HomeAvDesktop，Windows / macOS）选择「连接外部服务器（client）」时：

- **本机文件夹配置独立**：客户端有自己的驱动器/约定文件夹配置，保存在本机 `<dataDir>/client-config/drives-config.json`，与服务器 `config/drives-config.json` 互不共享、不同步；配置中心「驱动器与文件夹（本机客户端）」编辑的是本机配置（普通浏览器/Web 门户始终编辑服务器配置）。该配置用于全局去重、卡片库、补封面、番号播放索引等批量扫描功能；清理文件夹、批量重命名、手动重命名、选择保留、最近播放等操作可在各自页面自由选择任意本机文件夹，不要求在配置中登记（在已配置驱动器内仍沿用该驱动器挂载根；macOS/Linux 上未配置的文件夹，清理/重命名等目标目录取所选文件夹的父目录，例如 `~/Videos/AV` → `~/Videos/Remove`）。
- **文件操作全部本机执行**：浏览目录、卡片库扫描、播放列表/本地流、缩略图、删除、重命名、去重、清理文件夹、选择保留、最近播放列表、番号查找、补封面、字幕生成等由桌面壳自动拉起的本机文件服务（Headless `--client-files`，仅监听 `127.0.0.1`）完成，不调用服务器文件 API。例：Windows 客户端配置 G–P 盘，服务器只配置 G 盘 → Web/服务器只能看到 G，客户端能看到 G–P 的所有文件。
- **非文件信息仍来自服务器**：数据库元数据（标题/封面/演员/类型/番号解析）、播放次数、收藏、爬虫任务、Redis 统计、Bark、115 等仍请求服务器；本机扫描出文件后把番号发给服务器换元数据（`/api/client/metadata/*`）。
- **索引方式可选**：配置中心「本机文件索引（客户端）」可选「内置本机文件扫描」（跨平台）或「Everything HTTP」（Windows 可选，填本机 Everything HTTP 地址）；结果只保留本机驱动器/约定文件夹内的文件。配置保存在 `<dataDir>/client-config/client-files.json`。
- **文件控制开关**：配置中心「文件控制功能（服务器）」控制是否在**服务器 Web 端**提供修改/移动/删除现有文件的功能（清理文件夹、批量重命名、手动重命名、选择保留、去重、删除/移动文件等）；服务器默认关闭，开启后服务器 Web 端才展示这些功能。关闭服务器开关**只影响 Web 端**，不影响已连接的桌面客户端。客户端另有「在本机客户端提供文件控制功能」开关（配置保存在 `<dataDir>/client-config/client-files.json` 的 `fileControlEnabled`，默认开启），客户端由该本机开关独立控制。关闭时对应端修改接口返回 403；补封面、番号播放、卡片库加载、字幕生成等文件读取/处理类功能不受影响。
- **通知服务器刷新索引**：客户端本机文件变更后异步调用服务器 `POST /api/client/notify-rescan`，服务器只刷新自己的索引（清卡片库缓存、重扫自己配置的盘/Everything），不接收客户端驱动器配置。
- **安全**：本机文件服务仅监听 `127.0.0.1`，所有请求要求桌面壳生成的随机本机令牌（`X-Local-Token` 头或 `localToken` 查询参数）；令牌只写入用户数据目录的 `client-files-runtime.json`，不写入仓库/日志。

## 2. 端口与数据目录

### 统一端口（Next）

- 默认 **3000**：门户 WebUI + 管理 API（`/api/*`）+ AvPlayer（`/av/api/*`、`/av/stream/*`）+ 爬虫 API（`/api/tasks/*`）**共用一个应用端口**。
- Jellyfin 兼容 API：独立端口，默认 **3400**（在配置中心开启后使用）。
- 内部/外部可选服务：PostgreSQL（默认 9097）、Redis（默认 9098）、Bark（默认 9096）、FlareSolverr（默认 9099）、Everything HTTP（默认 61010）、115 调试端口（默认 9300，仅旧功能使用）。
- 启动器托管本机 PostgreSQL/Redis 时会自动选择可用端口并通过环境变量传给引擎，通常无需手工改。

### 数据目录

- macOS：`~/Library/Application Support/HomeAvServer`
- Windows：`%LOCALAPPDATA%\HomeAvServer`
- Linux：`~/.local/share/HomeAvServer`
- 可用 `HOMEAV_DATA_DIR` 覆盖。

目录中常见文件：

```
<dataDir>/
  launcher.json                 启动器配置（模式/端口/内置服务）
  desktop.json                  桌面壳配置（关闭行为、自启动等）
  config/
    appsettings.json            引擎基础配置（首次生成，不要提交到仓库）
    runtime-config.json         配置中心保存的运行时配置
    drives-config.json          驱动器与挂载路径
    conventional-folders.json   约定俗成文件夹列表
  client-config/                client 模式本机文件服务独立配置目录
    drives-config.json          客户端本机驱动器/约定文件夹（不共享服务器）
    conventional-folders.json
    client-files.json           客户端本机索引配置（builtin / everything）
  client-files-runtime.json     client 模式本机文件服务运行时信息（退出删除）
  data/postgres, data/redis     本机托管的数据库/缓存数据
  logs/                         各进程日志（含 engine.log、client-files.log）；引擎框架请求级 Info 日志已默认关闭（降为 Warning，Kestrel 断连降为 Error），仅保留启动与爬虫/数据库/错误日志
  uploads/ backups/             上传与备份
```

## 3. 构建与启动

### 3.1 环境准备

- .NET 10 SDK；
- Node.js 18+（仅构建前端时需要，运行门户不需要 Node）；
- PostgreSQL 16 与 Redis（可由启动器托管，或自行提供）；
- FFmpeg（缩略图/合并/字幕封装）；
- 可选：FlareSolverr（爬虫组件）、Everything HTTP Server（Windows 本地搜索可选）、Chrome/Edge/Chromium（自建抓取兜底）、115 浏览器（115 只读功能）。

### 3.2 构建

```bash
# 1) 构建前端并输出到 HomeAvServer/wwwroot/portal
bash web-ui/build.sh

# 2) 构建 .NET 解决方案（非 Windows 机器构建 WinForms 需要 EnableWindowsTargeting=true）
dotnet build

# 3) 发布自包含无头引擎（按目标平台替换 RID：osx-arm64 / osx-x64 / win-x64 / linux-x64）
dotnet publish HomeAvServerHeadless/HomeAvServerHeadless.csproj -c Release -r osx-arm64 --self-contained true -o publish/engine

# 4) 发布启动器
dotnet publish HomeAvServerLauncher/HomeAvServerLauncher.csproj -c Release -r osx-arm64 --self-contained true -o publish/launcher
```

> 发布引擎前必须先执行 `web-ui/build.sh`。`HomeAvServer/wwwroot/portal` 是生成目录且不入库，干净 checkout 中不会自带 hashed assets；发布目录布局与启动器查找顺序见 [`docs/LAUNCHER.md`](LAUNCHER.md)。

### 3.3 用启动器启动（推荐）

```bash
# 交互式首次运行：选择本机服务 / 外部服务器
./HomeAvServerLauncher

# 本机运行服务（自动拉起本机 PostgreSQL / Redis / 引擎）
./HomeAvServerLauncher --mode server --no-open

# 连接已有服务器（同时拉起客户端本机文件服务，文件操作在本机执行）
./HomeAvServerLauncher --mode client --server-url http://<server-ip>:3000
```

首次启动会生成 `<dataDir>/config/appsettings.json`。引擎默认只监听 `127.0.0.1`；如需局域网访问，修改 `config/appsettings.json` 的 `Host` 并建议设置 `AvPlayer:AuthToken`（门户「配置中心 → 服务与网络」可配置访问令牌，或直接编辑 appsettings）。

浏览器打开 `http://127.0.0.1:<端口>/`，进入门户。数据库为空时可进入侧边栏「备份恢复」上传备份 zip 导入。

### 3.4 桌面 WebView 壳

- macOS：`bash HomeAvDesktop/macOS/build.sh` → `publish/desktop-macos/HomeAvDesktop.app`
- Windows：`powershell -ExecutionPolicy Bypass -File HomeAvDesktop\windows\build.ps1`
- 需要把 `HomeAvServerLauncher` 放到 App 同目录或 `launcher/` 子目录，并按 `docs/LAUNCHER.md` 放入 `engine/` 与可选的 `runtime/` 目录。
- 桌面壳功能：托盘/菜单栏、关闭到托盘或退出、启动/停止/重连本机服务、文件选择/下载、外部浏览器打开链接、`window.homeAvNative` 原生桥。
- **番号模糊查找（Spotlight 风格）**：macOS 在任意应用按 `⌘\``、Windows 按 `Ctrl+\`` 只弹出独立的无边框浮动面板，**不会把 Next 主窗口拉到前台**；按 `Esc` 由原生层捕获并隐藏面板、切回之前的前台应用。面板无结果或正在搜索时只显示输入框，有结果后保持顶部位置不动、按内容向下扩展，8 条结果一次完整展示且不滚动。输入完整番号或片段后自动防抖搜索当前端可访问的全部本地文件（server 查服务器本地索引，client 查客户端本机索引）。搜索忽略大小写、空格和连字符，按“精确 > 前缀 > 包含 > 字符顺序 > 少量拼写差异”评分，按番号去重后最多展示 8 个结果；方向键切换，右侧显示选中项的同名封面缩略图和文件名（本地无封面时 server 结果可回退 DB 远程封面）。仅按 `Space` 或点“播放所选”调用本地播放器；`Enter` 不触发播放，保留给中文输入法切换英文/上屏。server 首次查询会把 Redis 本地索引载入进程内快照（缓存 2 分钟，之后按键搜索不再重复读取 Redis），因此部署/重启后的第一次会稍慢，后续为毫秒级；客户端首次 builtin 扫描可能稍慢，结果缓存 10 分钟。普通浏览器页面激活时也支持 `⌘\`` / `Ctrl+\``并在页面内显示同一弹层。

## 4. 配置中心（`/config`）各区域说明

配置中心保存到 `config/runtime-config.json`（不覆盖 `appsettings.json` 模板）。大部分配置热生效，端口/监听地址等需要重启。

### 服务与网络
- **应用端口**：门户 + 管理 API + AvPlayer 共用端口；修改后重启生效。
- **Jellyfin 端口**：Jellyfin 兼容 API 端口。
- **访问令牌**：留空 = 局域网无鉴权；启用后所有 `/api/*` 需要 `X-Auth-Token` / Bearer / `?token=`（115 扩展也可填同一令牌）。

### 远程电源（Windows 主机）
- 配置中心「远程电源（Windows 主机）」保存到 `runtime-config.json` 的 `power` 段（由 `PowerControlService` 唯一消费）：启用开关、显示名称、MAC 地址、WOL 广播地址、WOL 端口（0 = 沿用旧 WOL 端口）、在线检测地址/端口（TCP 连接成功即视为在线，Windows 一般 445 或 22）、关机 SSH 目标/端口/命令、重启命令、SSH 私钥路径、定时同步自动唤醒（默认关闭）。
- **在线状态**：`GET /api/power/status`（服务端短 TTL 缓存 + 并发去重，5 秒轮询不会每次都建立 TCP 连接；`?refresh=1` 强制立即探测）返回 `enabled/online/state/monitoring/checkHost/checkPort/lastChecked/cached/wakeConfigured/shutdownConfigured` 等结构化字段（兼容原有字段）。
- **开机**：`POST /api/power/wake` 发送 Wake-on-LAN 魔术包（同时发往配置端口与标准 9/7 端口；`wait=true&timeoutSeconds=180` 可等待主机上线）；**关机/重启**：`POST /api/power/shutdown`、`POST /api/power/reboot` 通过 SSH 执行命令。
- **离线联动**：启用并配置在线检测地址后，Windows 主机离线时：定时/手动 AV 文件索引同步快速跳过并保留 Redis 旧数据；115 网盘页「云下载本地状态」返回清晰离线提示与唤醒入口；仪表盘离线横幅/文件搜索提示离线；补封面（`/api/cover-sync/start`）快速拒绝。主机上线后相关页面自动刷新。
- **自动唤醒**：仅当显式开启「定时同步自动唤醒」时，每 2 小时定时索引同步发现主机离线才会自动 WOL 并等待上线（最多约 3 分钟）；启动扫描与手动触发不会自动唤醒；默认关闭，保留 Windows NAS 按需开机省电。
- **兼容**：旧 `runtime-config.json` 的 `wol` 段 / appsettings 的 `Crawler:WolBroadcast`、`Management:WakeOnLanPort` 仅在 `power.broadcast` 为空 / `power.wolPort` 为 0 时作为回退读取，不再有独立 WOL 入口。

### 驱动器与文件夹
- `+ 添加驱动器` / `-` 移除驱动器；每行填写盘符/标识与挂载路径。
- 每个驱动器读取下方全部约定文件夹，不需要逐个配置子文件夹是否存在；约定文件夹以胶囊形式增删（+ 添加，右上角 × 移除，立即保存）。
- 默认约定文件夹：`Keep / Fin / Renamed / RemoveFolder / NeedToMerge / OkToUpload / NotFound / Temp / VR / US / Uncensored / Download`。

### 文件控制功能
- **开关**：配置中心「文件控制功能（服务器）」复选框（保存到 `runtime-config.json` 的 `fileControl.enabled`），**默认关闭**，只控制服务器 Web 端；桌面客户端另有本机开关（`client-files.json` 的 `fileControlEnabled`），**默认开启**，独立控制客户端，不受服务器开关影响。
- **关闭时隐藏/禁用**：清理文件夹、批量重命名、手动重命名、去重、选择保留的侧边栏入口与页面不展示；播放卡片库和最近播放中的删除按钮隐藏；对应修改文件接口返回 403（服务器与客户端本机服务都校验）。
- **不受影响**：补封面、番号播放/本机索引、卡片库加载与播放、缩略图、字幕生成、目录浏览、扫描/列表等读取或处理类功能。
- **文件缓存自动清理**：通过 App 移动 / 删除 / 重命名 / 清理 / 生成合并文件 / 补封面 / 字幕生成等文件变更后，自动清除卡片库 Redis 缓存、刷新 AvPlayer 扫描缓存、重扫本地文件索引（客户端同时清本机索引缓存并通知 server 重扫）。

### 抓取与爬虫
- **FlareSolverr 组件地址**：例如 `http://127.0.0.1:9099/v1` 或局域网 Docker 实例；留空表示未配置组件。FlareSolverr 为外部可选组件，Next 启动器不会自启动它（需 Docker/外部实例单独运行）。
- **JavLibrary / JavBus 抓取优先级**：每个来源 3 个下拉，对应优先级 1 → 2 → 3，每个下拉可选：
  - `直连`：直接用 HTTP 请求抓取；
  - `FlareSolverr`：调用组件（跳过直连，或作为失败后的下一优先级）；
  - `失败`：立即停止并判定失败（例如优先级 1 选「失败」则直接失败，不再执行 2/3）。
  - 默认不配置 = `直连 → 失败 → 失败`（只直连，失败即失败）。
  - 示例：JavLibrary `FlareSolverr → 失败 → 失败`；JavBus `直连 → FlareSolverr → 失败`。
- **磁力站点**：当前固定为 `sukebei.nyaa.si`（只读展示）；磁力搜索并发与间隔可调。
- **定时抓取**：启用/停用、北京时间抓取小时点（默认 6, 18）。
- **JavLibrary 本地 Chrome 会话扩展（server）**：直接从配置中心下载扩展 zip 或解压到服务端数据目录；默认服务器地址按当前访问的 server origin 写入。扩展只读 `.javlibrary.com` Cookie 和真实 UA，Cookie 变化立即上传、每 5 分钟检查；`/api/javlibrary/session` 只显示是否同步/长度/到期时间，不返回 Cookie。没有有效 `cf_clearance` 时，扩展可在后台创建 `active:false` 标签让正常 Chrome 自行完成 Cloudflare，取得新 Cookie 后上传并关闭，不切换当前标签；Access denied 或人工验证会停止并提示。
- 自建浏览器配置已从配置中心移除；爬虫失败时请结合任务日志排查。

### Bark 推送
- 服务器地址：随包 bark-server（启动器托管时默认 `http://127.0.0.1:9096`）、公共 `https://api.day.app` 或自建地址；
- 随包 Bark 服务：配置「对外提供服务（允许局域网访问）」开关与端口（不暴露 host）；开启时监听 `0.0.0.0:<端口>`，关闭时仅 `127.0.0.1`；保存后自动同步 `launcher.json` 并由启动器自动重启 Bark；
- 设备 key 多目标（如 `device1`、`device2`），默认目标可选；密码类输入框支持眼睛切换明文/密文；
- 仪表盘可测试发送；爬虫开始/完成会推送。

### 显示器切换配置
- 配置文件：server 端 `config/monitor-config.json`（默认 LG 32UN880，`m1ddc` `input-alt` 码值 HDMI1=144 / HDMI2=145 / DP=208 / Type-C=209）。
- 结构：`activeProfile` + `profiles[]`（`id/name/description/sources[]`）；输入源字段 `key/label/desc/enabled/action`：
  - `action.type = "m1ddc"`：`channel`（默认 `input-alt`）+ `value`，或显式 `args`；
  - `action.type = "command"`：`command` + `args`（自定义脚本/工具）。
- 配置中心「显示器切换」可直接选择型号并编辑 JSON 保存/恢复默认；显示器页面、顶部快捷按钮按配置文件展示输入源，点击按配置 action 执行；URL `/display?source=<key>` 仍可用于快捷指令。

### 鼠标/键盘同步切换（Logitech，默认关闭）
- 配置中心（server 模式）「鼠标/键盘同步切换（Logitech）」：启用开关、设备型号（目前仅支持鼠标 `mx_master_3` = MX Master 3、键盘 `mx_keys` = MX Keys）、按显示器输入源（动态来自当前显示器配置）映射鼠标/键盘设备通道（不切换 / 设备1 / 设备2 / 设备3）。
- 配置保存在 server `runtime-config.json` 的 `InputSync` 段；`GET/PUT /api/monitor/sync-config` 可读写。
- 点击显示器输入源时：server 先执行显示器切换并尝试切换连接在 server 上的 Logitech 设备；若 server 端未成功且返回 `syncPlan`，客户端桌面 App 会调用本机服务 `POST /api/hidpp/switch` 切换连接在客户端本机的设备（Windows Unifying 接收器 / 蓝牙；macOS IOKit HID）。`GET /api/hidpp/status` 查询客户端本机设备状态。
- 物理限制：HID++ 切换只能从设备当前连接的那台电脑发出；设备切到另一台主机后，原主机无法再控制它。设备连接到 M1 等其他机器时需在该机器运行 helper 或按设备 Easy-Switch 键切回。
- 测试：`POST /api/monitor/input` 请求体加 `"simulate": true` 可跳过 m1ddc/显示器命令，仅执行完整的同步切换流程（返回 `simulated:true` 与 `sync`）。

### 本地小模型（重命名兜底，仅 server 配置）
- 配置中心「本地小模型（重命名兜底）」：启用开关、模型 URL（OpenAI 兼容 `/v1/chat/completions` 或 Ollama `/api/chat`，默认 `http://127.0.0.1:11434/api/chat`）、模型名（默认 `avsub:qwen2.5-14b`）；保存在 server `runtime-config.json` 的 `smallModel`。
- 规则提取不到番号时调用小模型：返回番号（格式校验后使用）或固定噪声模式（prefix/suffix/regex）→ 存入 DB 表 `filename_patterns`，后续重命名先应用替换规则再提取番号；模型不可用自动回退原逻辑。

### Jellyfin
- 启用后提供 Jellyfin/Infuse 兼容 API（独立端口），可配置用户名/密码/库名/目录。

### 搜索与文件索引
- **搜索方式**：
  - `内置文件系统搜索（跨平台，推荐）`：服务端直接扫描「驱动器与文件夹」配置的全部约定文件夹，不依赖 Everything；
  - `Everything HTTP（Windows 可选）`：连接 Windows 上运行的 Everything HTTP Server。
- 忽略前缀：扫描/搜索时忽略的目录前缀。
- **缓存保旧规则**：本地与 115 索引都存 Redis 且无 TTL。115 的 `av` 目录和云下载任务列表必须全部获取成功，并核对接口 `count` 与已读取分页；提前空页/短页判本次失败。Everything 任一查询失败/截断，或内置本地扫描中已有缓存的根目录缺失或枚举失败，整次来源更新就会放弃，只把失败原因写入 `avfiles:meta`，不会修改 `avfiles:entries:*` / `avfiles:byCode`。即使扫描成功，只要本次数量少于旧缓存总数，也只新增/更新命中项而不删除旧项；本次数量不少于旧总数时才删除真正消失的条目。提交使用临时 key + 原子切换，写入中途失败同样保留旧索引。路径已枚举但大小不可读的 SMB 文件按 0 记录，数量和最多 20 条样例写入 meta 并在仪表盘展示。用户确认删除了一批文件后，可在仪表盘点「确认后清理失效项」，或手动调用 `POST /api/avfiles/sync?source=everything&wait=true&allowShrink=true`（115 同理换 `source=115`）显式关闭缩量保护并按本次完整结果清理；自动扫描不会带此参数。
- Windows 主机离线（已启用远程电源在线检测）时，本地（Everything / 内置 SMB）索引同步会在开始前快速跳过并保留 Redis 旧数据（失败原因写入 `avfiles:meta`），不会清空旧索引；115 扫描不受影响。

### 桌面应用（仅桌面壳中显示）
- 运行模式（本机服务 / 连接外部服务器）、外部服务器地址、应用端口；
- 关闭行为（最小化到托盘/菜单栏 vs 彻底退出）、启动时最小化、打开 App 自动启动本机服务、退出时停止本机服务；
- 启动/停止/重启本机服务、打开日志目录、退出。

## 5. 门户页面功能速览

> **手机竖屏访问**：门户支持手机竖屏（约 360–430px 宽）浏览与操作，无需横屏。手机端顶部导航分两行显示（第一行 HomeServer 标识 + 显示器输入源快捷切换，第二行「管理 / AvPlayer / 爬虫」与「脱敏」开关，打开的爬虫任务详情标签横向滚动）；管理台侧栏改为页面标题栏 + 抽屉菜单（点击「当前页面标题」展开全部导航，点选后自动收起）；仪表盘/配置中心等页面多列网格折成单列，宽表格（115 云下载本地状态、最近播放、番号播放、清理文件夹）在卡片内部横向滚动，弹窗限制在视口内并可内部滚动，播放页卡片操作（本地播放/刷新封面/生成字幕/删除）在触屏上常驻显示；支持 iOS 刘海与底部安全区（`viewport-fit=cover` + `env(safe-area-inset-*)`）与动态视口高度 `100dvh`。手机浏览器无法唤起 PotPlayer/IINA 等本地播放器，因此播放页、最近播放、番号播放、字幕完成记录的「本地播放」在手机端会自动变为「在线播放」：按文件路径解析为 AvPlayer 扫描 id 后，在当前页面弹出全屏播放浮层（`/av/stream/{id}`，原生视频控件、可全屏、多文件队列支持上一个/下一个）；点击后立即弹出播放器加载态（「正在解析文件路径…」→「正在加载视频流…」），单文件/队列首项解析完成即起播、其余队列项后台补齐，关闭后保留原页面筛选与滚动位置；若文件不在 AvPlayer 索引中会提示先到 AvPlayer 页刷新扫描后重试。桌面端（≥768px 起逐步恢复，≥1024px 与原先一致）及桌面 WebView 壳保持原布局与本地播放器/播放列表逻辑，快捷键（如 `M` 脱敏、空格播放、PageUp/PageDown 翻页）不变。若经 Tailscale / 外网访问较慢：门户已按路由懒加载，且引擎对 JS/CSS/HTML/JSON/SVG 启用 Brotli/Gzip 响应压缩（视频流与 SSE 不压缩），首屏下载量明显减小；手机与 Mac 之间的 Tailscale 若被中继（非直连）或走蜂窝网络，加载 500KB 脚本和播放 GB 级视频仍会受链路带宽限制，建议在同一局域网使用局域网 IP 或确认 Tailscale 为直连。

侧边栏顺序（清理文件夹、批量重命名、手动重命名、去重、选择保留仅在文件控制功能开启时显示）：

1. **仪表盘**：顶部「当前应用占用」实时卡片每 3 秒轮询 `/api/dashboard/resources`，展示引擎进程 CPU 使用率（占本机所有核心合计）、内存工作集及占系统内存比例、托管堆、线程数、PID、运行时长，以及最近 60 次采样的 CPU / 内存趋势图；「AV 文件 Redis 索引」卡片展示本地/115 缓存数、最近成功与失败原因、缩量保护暂缓删除数、SMB 大小不可读数量及样例，并提供立即同步和确认后清理失效项；Redis / PostgreSQL / Bark / 抓取方式（FlareSolverr 可达性）等健康状态；「JavLibrary Cookie」卡片显示本地 Chrome 扩展同步的会话是否可用、上次同步、Cookie 到期时间、来源、Cookie/UA 长度，以及是否已请求扩展刷新（不展示 Cookie 内容）；远程电源卡片（Windows 主机在线/离线、最近检测时间、WOL 开机 / SSH 关机 / 重启 / 立即检测）；挂载状态卡片（逐个受管盘显示已挂载/未挂载，提供「重新检测」和「恢复挂载」按钮，恢复会重启挂载看门狗 `com.homeavserver.mount-smb` 重新挂载 `~/mnt/{盘符}`）；主机离线时顶部显示离线横幅与唤醒入口；连接数；115 会话；文件搜索（主机离线时禁用并提示）等。
2. **清理文件夹**：统计/移动 `RemoveFolder` 中的视频（≥ 阈值，默认 0.5GB）。
3. **批量重命名**：按规则/数据库匹配批量重命名影片文件。
4. **手动重命名**：按番号/标题搜索并手动确认重命名。
5. **去重（含全局）**：可选择文件夹扫描或勾选「全部（所有驱动器）」执行全局去重；清理完成后自动重新扫描最新结果。
6. **选择保留**：勾选要删除的卡片，或勾选「保留所选（删除其余）」反向操作；删除前有应用内确认框。
7. **最近播放**：播放历史表格，可删除记录/本地文件、批量操作。
8. **播放**：影片列表、封面刷新、本地播放/播放器拉起。
9. **数据库**：影片元数据搜索与查看。
10. **报表**：本地库报表与 115 报表（只读 Redis 索引 + DB 元数据）。每张卡片都有「导出明细 CSV」，直接导出当前索引全部条目（不需要先生成统计报表）：列为文件名、文件大小（字节）、番号、番号前缀、格式、来源、路径/目录；本地与 115 列结构一致，UTF-8 BOM + CRLF 可直接用 Excel/WPS 打开。接口 `GET /api/avfiles/export?source=everything|115`。
11. **115网盘**（只读，原「115下载」）：页面从上到下依次为 ① 会话状态（「实时可用」置顶、Redis 缓存会话、重检会话）② Chrome 扩展安装引导 ③ 「共享输入框（跨主机实时同步）」；网盘文件浏览/搜索、离线任务列表、批量添加离线下载的页面入口已移除（后端接口保留）。共享输入框：服务端网页与客户端桌面 App 共用同一内容（存共享 Redis，经 SSE 实时推送），任一端粘贴/修改/清空另一端几乎即时同步（输入停顿约 0.1 秒后自动提交，无需发送按钮），提供「一键复制」「清空」按钮，用于跨主机复制磁力链接。④ 页面最下方「云下载本地状态（115 云下载 × 本地已下载）」：列出 115 客户端「云下载」文件夹中展示的顶层条目（文件或文件夹，等价于 115 网盘根目录「云下载」文件夹内容），并在每个条目名后标注「本地已有 / 本地无」（对照本地云下载目录 `Download/115` 顶层文件或文件夹，支持搜索与「只看本地已有」筛选、分页）；可勾选本地已有的条目（支持多选与「全选本地已有」），点击删除后需两次确认，永久删除本地对应文件/文件夹（文件同时删除 `.115chrome_*` 附属文件；文件夹递归删除）；状态由服务端计算，server 与 client 看到一致。启用远程电源在线检测且 Windows 主机离线时，该卡片显示主机离线提示与「唤醒（WOL）」入口，不等待本地 SMB 目录枚举；主机上线后自动刷新。
12. **字幕生成**：调用本机 ffmpeg/WhisperJAV/Ollama 链路生成中文字幕（可选外部依赖）；支持排队/调整顺序/完成历史/重新入队；同一文件正在执行或排队时重复提交会返回 409 且前端按钮做防抖；转写前做音频预检（瞬时失败重试、损坏文件快速报错）；失败完整日志写到 `<dataDir>/subtitle-logs/`；失败原因在队列历史里以通俗中文显示（可展开「技术细节」），失败残留的半成品 `-C` 文件会被清理且不会被当作有效字幕版去清理普通版。
13. **补封面**：为 `keep/fin` 下缺封面视频从 DB 或 JavLibrary/JavBus 查封面下载为同名 `.jpg`；扫描时同步回填历史 `-C` 同名封面，并把无同名视频的孤儿 `.jpg` 移入同目录 `.trash/`（字幕生成成功后也会自动复制 `-C` 同名封面）；Windows 主机离线时立即提示离线而不等待目录扫描。
14. **显示器切换**：按 server `config/monitor-config.json` 当前型号配置展示/执行输入源（默认 LG 32UN880：HDMI1 / HDMI2 / DP / Type-C，可配置 `m1ddc` 或 `command` 行为）。
15. **播放**：卡片库支持 `仅中文`（`-C` / `[中文字幕]`）筛选（展示/翻页/随机均只在中文内）；实验性 `猜我喜欢` 按收藏的演员/导演/发行商/类型/系列偏好加权随机出 25 个，每次点击换一批。
16. **最近播放**：已播放行使用主题紫红高亮；播放成功立即更新播放次数与高亮，Backspace 重置后立即清零并取消高亮；无行前复选框（表头提供全选/取消全选）。
17. **去重页「去无字幕 / 多余封面」**：同目录 `XXX-C.*` 与 `XXX.*` 配对，先复制 `XXX.jpg → XXX-C.jpg`，再把普通版视频及普通版 `.jpg` 移入同目录 `.trash/` 回收站（可单选文件夹或全部驱动器）。
--- 分割线 ---
18. **配置中心**（`/config`）
19. **备份恢复**（`/backup`）：立即备份（可选文件夹）与从备份 zip 文件恢复。

顶部导航还包含 **AvPlayer**（`/avplayer`）与 **抓取任务**（`/crawler/tasks`，任务列表 → 详情页查看磁力、复制选中、追加115、删除任务）；AvPlayer 扫描索引不包含任意层级 `.trash` 回收站目录，加载缓存时会自动剔除回收站与重复路径并重排文件 ID（如遇历史异常可点 AvPlayer 页「刷新」重新扫描）。在任务列表普通点击任务时，只在顶部标题栏「脱敏」之后新增/激活任务详情标签，**当前仍留在任务列表页**；**Shift+点击**按任务网站（JavLibrary / JavBus / 多源）归组：没有同网站标签就创建一个，已有同网站标签则把当前任务的 AV 合并进去。合并页按规范化番号去重 AV，磁力按 URL 取并集并按文件大小降序重排，后并入的新 AV 追加在后；顶部标签显示网站与合并任务数量。**任务详情首次打开默认选中「本地没有」「去VR」「去115」**，三项均可手动取消；点击顶部任务标签才进入详情主内容区（不再弹独立窗口）。切换标签或切到其它页面再切回时，各标签的筛选（全部/本地已有/本地没有）、去VR、去115、翻页、已选磁力与滚动位置均保持不变。「去VR」与「去115」是两个独立复选项，可同时勾选；同时使用时隐藏所有命中任一排除条件的条目，即与基础筛选取交集。详情页选中磁力后的悬浮按钮组有「复制选中」和「**追加115**」；共享输入框有内容时后面还显示「**清除115**」，清空会连续两次确认，确认后经 `PUT /api/shared/clipboard {text:""}` 同步清空所有端。

## 6. 备份与恢复

- 数据库备份格式：zip（`backup.sql` + `manifest.json`），由 `DbBackupService` 导出全部 public 表。
- 默认输出目录：OneDrive/Backups/HomeAvServer（无 OneDrive 回退 `~/HomeAvServer/Backups`），保留最近 8 份；可用环境变量 `HOMEAV_BACKUP_DIR` 覆盖。
- 门户「备份恢复」：
  - **立即备份**：弹出文件夹选择框，选择本次输出目录后生成备份；
  - **从备份文件恢复**：选择 zip 上传恢复；当前库已有数据时会弹应用内确认覆盖。
- 命令行：`HomeAvServerHeadless --db-backup` / `--db-restore <zip> [--replace]`。
- **配置备份与恢复（与数据库备份相互独立）**：
  - 服务端（server）只导出服务端 `config/*.json`（runtime-config、appsettings、drives-config、conventional-folders、monitor-config、fetcher-config、api-config 等）及服务端数据根的 `launcher.json`/`desktop.json`；客户端（client）只导出本机 `client-config/*.json`（api-config、client-files、conventional-folders、drives-config、fetcher-config 等）及客户端自己的 `launcher.json`/`desktop.json`，不包含服务端配置。
  - 配置目录中**新增的顶层 `*.json` 会自动纳入导出**，不需要改白名单；备份包只包含文件，不包含数据库、Redis 缓存、封面/播放器缓存、字幕任务队列或浏览器 localStorage。
  - 备份 `manifest.json` 带 `scope: server|client`，文件名分别为 `homeav-server-config-*.zip` / `homeav-client-config-*.zip`；恢复接口会校验范围并拒绝跨端恢复。旧版没有 scope 的服务端备份仍可恢复到 server，但不能恢复到 client。
  - 备份页会显示当前范围是「服务端（server）」还是「客户端本机（client）」，确认提示和恢复目标一致。恢复只覆盖备份包内对应文件，不删除当前端额外配置；恢复后热重载已知配置 Store，端口/监听地址/启动模式等仍需重启对应服务或客户端。

## 7. 115 网盘（只读）与 Chrome 扩展

- 页面保留：会话状态、Chrome 扩展安装引导、共享输入框；网盘浏览/搜索/离线任务列表/批量添加离线下载入口已移除（后端只读接口保留）。
- 登录态来源：Chrome 扩展 `extensions/115-session-uploader` 读取 115 Cookie 定时上传到 `/api/d115/session`，或手动粘贴保存。
- 安装：打开门户「115网盘」页，下载 zip 或点击「准备本地文件夹」，Chrome 打开 `chrome://extensions/` 开启开发者模式，选择「加载已解压的扩展程序」；扩展选项里的默认服务器地址会跟随下载/准备时的服务地址与端口。
- 登录态过期时页面会提示「登录超时」；重新在 Chrome 登录 115 并触发扩展上传即可。
- 扩展每 30 分钟上传一次 Cookie（离线任务队列每分钟轮询 `/api/d115/offline-add/claim`）；Redis 中的 115 会话有约 2 小时 TTL。若引擎长时间停止、或 Mac/Chrome 休眠错过多次上传，会话会过期，恢复服务后点一下扩展图标手动上传（或等下一个 30 分钟周期）即可。
- 扩展的服务器地址建议直接填写 `http://<局域网IP>:<端口>` 或 `http://<Tailscale IP>:<端口>`；若填写域名，OpenClash 的 fake-ip / DNS 劫持可能把域名解析成 `198.18.x.x` 导致无法连接（可在 OpenClash 的 fake-ip-filter / 直连规则中放行 `*.ts.net`、`*.115.com` 等，或给扩展填裸 IP 绕过 DNS）。

## 8. 抓取策略说明与常见问题

### 8.0 JavLibrary 本地 Chrome 会话扩展

- 配置中心「抓取与爬虫」只在 server 模式显示扩展区，可下载 `javlibrary-session-uploader.zip`，或点击「解压到服务端数据目录」。默认服务器地址随下载/解压时的 server 地址与端口写入；如启用访问令牌，在扩展选项填同一 `X-Auth-Token`。
- 安装：打开 `chrome://extensions/` → 开发者模式 → 加载已解压的扩展程序 → 选择 `javlibrary-session-uploader`。
- 扩展监听 `.javlibrary.com` 的 `cf_clearance` 变化并立即上传，默认每 5 分钟常规同步；另每 30 秒轻量查询服务端 `refreshRequested`，HomeAV 直连 403/Challenge 后可较快触发后台刷新。同时查询普通 Cookie 与 Chrome CHIPS 分区 Cookie（`topLevelSite` 为 `https://javlibrary.com` / `https://www.javlibrary.com`）。Chrome 关闭后服务端继续使用 Redis 中尚未过期的会话，过期后等 Chrome 再次运行并同步/刷新。
- 失效刷新：扩展检测到当前 Chrome 无有效 Cookie 时，可手动或按设置后台创建 `active:false` 的 JavLibrary 标签；正常 Chrome 完成 Cloudflare 且页面不再是挑战页后才上传新会话，默认成功后关闭。不会切换当前标签或抢焦点。Cloudflare 返回 `Access denied` 或要求人工验证时停止并提示。
- 服务端明确 403/Challenge 后，扩展只删除被拒绝的 `cf_clearance`（保留其它站点 Cookie），用 cache-bust 后台导航强制 Cloudflare 签发新 clearance；HomeAV 会等待新会话最多 45 秒并重试当前 URL，避免在扩展刷新完成前快速把剩余页面全部判失败。扩展未运行或 45 秒未恢复时进入 5 分钟冷却并快速失败。
- 服务端 JavLibrary 直连策略建议 `直连 → 失败 → 失败`；403/挑战时清 Redis，让扩展下一次检查重新上传。HomeAV 与 Chrome 必须使用相同出口（同一 OpenClash 节点）和扩展上传的实际 UA。
- 仪表盘「JavLibrary Cookie」卡片与 `/api/dashboard/status` 的 `javlibrary.session` 实时显示同一状态：可用时显示同步/到期/来源；403/挑战后会显示「已失效，等待扩展刷新」；无会话时提示去配置中心安装扩展。接口和卡片都不返回 Cookie/UA 明文。

### 8.1 FlareSolverr 组件

- 可选依赖，通过 HTTP 协议 `POST /v1`（`request.get`）调用；可用官方 Docker 镜像运行在本机或局域网机器，Next 端只需配置地址。
- Next 客户端（Windows/Mac）都通过同一配置中心填写地址；留空时涉及组件的优先级会失败。
- FlareSolverr 客户端支持持久化 session：首次解完 Cloudflare 后复用浏览器 Cookie，避免每个详情页重复挑战。
- 常见问题：
  - `Connection refused`：地址填错或组件未启动；
  - 挑战超时：组件所在机器网络/出口被 Cloudflare 限制，可重试或更换出口；
  - 多个请求并发过载：FlareSolverr 浏览器较重，避免同时发起大量请求。

### 8.2 JavLibrary / JavBus 抓取失败排查

- 先看「抓取任务」详情日志/仪表盘状态，确认失败发生在哪一优先级。
- **JavLibrary**：直连经常被 Cloudflare 403；配置 `直连 → FlareSolverr → 失败` 或 `FlareSolverr → 失败 → 失败`。直连已强制 IPv4（IPv6 可能不可达）。
- **JavBus**：站点可能返回 `driver-verify` 年龄/人机验证页；服务端已识别该页面并让任务明确失败而不是空完成。直连使用现代桌面 Chrome 请求头（UA + Sec-Fetch/sec-ch-ua）与 IPv4。
- 任务日志显示 0 视频但状态 completed 属于旧逻辑，新版本所有页都失败会标记 `failed` 并写明原因。

### 8.3 其他常见问题

- **PostgreSQL 启动失败（locale/multithreaded）**：确认系统 locale 环境变量（`LC_ALL` / `LANG`）为有效值后重启启动器。
- **配置文件优先级**：`runtime-config.json`（配置中心写入）覆盖 `appsettings.json`；端口/监听地址修改后需要重启服务。
- **任务无法删除/停止无反应**：桌面壳内已使用应用内确认弹窗（不依赖原生 `window.confirm`）；如仍无效，查看后台日志或在 API 层检查。
- **端口冲突**：修改配置中心应用端口，或检查是否有旧实例占用端口。
- **局域网访问**：修改 `config/appsettings.json` 中 Host 为 `0.0.0.0`，并设置访问令牌避免未授权访问。
- **Windows 主机离线导致本地索引跳过 / 115 云下载本地状态提示离线**：确认配置中心「远程电源（Windows 主机）」的在线检测地址/端口可达；在仪表盘「远程电源」卡片或离线横幅点击「唤醒（WOL）」，主机上线后会自动恢复（也可点「立即检测」强制刷新）。如需定时同步自动唤醒，可在配置中心开启「定时同步自动唤醒」（默认关闭）。旧版 `runtime-config.json` 的 `wol` 配置仍作为广播地址/端口回退。

### 8.4 从 URL 创建爬取任务

- 入口：爬虫首页「从标签页导入（粘贴 URL）」卡片。多行文本框**每行一个链接、回车换行分隔**；只接受 `http(s)://*.javlibrary.com/...` 与 `http(s)://*.javbus.com/...`，其他域名、空行、重复行和非法 URL 自动跳过，不阻断其他链接。
- **详情页 URL**：抓取该 AV 的元数据并入库，再按文件大小取前 5 条磁力写入任务；最高页数对详情页不生效。
- **列表页 URL**：支持演员、系列、类型等带分页的列表页。从用户粘贴的当前页开始，使用页面自身的 next/下一页链接逐页抓取；`每个列表页最多抓取页数` 留空表示一直翻到末页，填写 `1–2000` 则达到上限即停止（适用于数百页的番号列表）。每条 AV 的详情与磁力搜索沿用爬虫并发/间隔配置，页内并发处理。
- 容错与去重：单个 URL 或单个条目抓取失败只写入任务日志并继续；同一任务中重复出现的番号只处理一次，重复/循环分页地址会停止。任务详情仍复用现有视频与磁力列表、复制、追加 115 功能。
- Chrome 标签页一键导入保持旧语义，仅处理详情页；若当前 Chrome 打开的是列表页会被记录为跳过，不会意外展开数百页。

## 9. 给 AI / 开发者的阅读与修改顺序

1. 先读 [`AGENTS.md`](../AGENTS.md)（架构与外部组件）、[`CLAUDE.md`](../CLAUDE.md)（代码约束）和本文件；
2. 后端共享源码：`HomeAvServer/AvPlayer/*.cs` 通过 csproj `Link` 同时编进 WinForms 与 Headless，双端必须一致；
3. `Managers/` 为静态 + async、无 DI 的业务层；所有项目禁用 nullable reference types；
4. 前端在 `web-ui/`，修改后执行 `bash web-ui/build.sh` 更新 `HomeAvServer/wwwroot/portal`；
5. 架构/组件/端口/配置/Redis key/DB 表/定时任务变更时同步更新 `AGENTS.md` 与 `docs/USAGE.md` / `docs/LAUNCHER.md`；
6. 不要提交任何真实配置、密码、token、Bark device_key、内网 IP 或本机绝对路径；模板只使用空值或 `<placeholder>`。
