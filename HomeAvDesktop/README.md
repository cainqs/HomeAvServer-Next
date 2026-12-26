# HomeAV Next 桌面 WebView 壳

同一套门户 WebUI（`web-ui/`，由 Headless 引擎的 :3000 提供）在桌面壳里以 WebView 加载：

| 平台 | 技术 | 源目录 | 产物 |
|---|---|---|---|
| macOS | WKWebView + AppKit（Swift Package） | `HomeAvDesktop/macOS/` | `publish/desktop-macos/HomeAvDesktop.app` |
| Windows | WebView2（WinForms / .NET 10） | `HomeAvDesktop/windows/` | `publish/desktop-win/HomeAvDesktop.exe` |

两端加载同一个 React 门户（布局/功能完全一致，仅 WebKit/Chromium 渲染差异），并通过**同一份** `HomeAvDesktop/native-bridge.js` 暴露 `window.homeAvNative` 原生桥（仅在桌面壳内存在，普通浏览器中不可见）。

## 功能

- **加载行为**：`server` 模式自动拉起 `HomeAvServerLauncher --mode server --no-open --data-dir <dataDir>` 并等待门户就绪后加载；`client` 模式加载配置的外部服务器门户地址，同时自动拉起本机文件服务 `HomeAvServerLauncher --mode client --server-url <url> --no-open --data-dir <dataDir>`（仅监听 127.0.0.1，运行 Headless 引擎的 `--client-files` 模式）。启动中显示加载页（可重试）。
- **客户端/服务器文件管理分离（client 模式）**：客户端有独立的本机驱动器/文件夹配置（`<dataDir>/client-config/drives-config.json`，不与服务器共享/同步，也不调用服务器文件 API）；配置用于全局去重、卡片库、补封面、番号播放索引等批量扫描功能，清理/重命名/选择保留/最近播放等在各自页面自由选择任意本机文件夹即可（非 Windows 上未配置的文件夹，整理目标目录取所选文件夹的父目录，不会落到 `/`）。所有文件读写/扫描/删除/重命名/播放清单/缩略图在本机文件服务执行；DB 元数据、播放次数、番号解析等非文件信息仍从服务器获取；本机文件变更后异步通知服务器刷新其自身索引（服务器仍只扫描自己配置的盘）。本机索引可选「内置本机扫描」或「Everything HTTP」（配置中心「本机文件索引（客户端）」卡片）。**文件控制开关**：服务器配置中心的「文件控制功能（服务器）」默认关闭，只控制服务器 Web 端；客户端的「在本机客户端提供文件控制功能」默认开启（存于 `client-files.json` 的 `fileControlEnabled`），独立控制客户端，不受服务器开关影响。本机开关关闭时客户端隐藏清理/重命名/保留/去重等修改文件入口/删除按钮并由本机服务返回 403；补封面、番号播放等读取类功能不受影响。Web 门户（普通浏览器）始终使用服务器端配置与文件。
- **原生桥**（`window.homeAvNative`）：`getConfig/saveConfig/getStatus/startService/stopService/restartService/reconnect/quit/openExternal/openLogs/reload/showWindow/hideSpotlight/resizeSpotlight/prepareExtension/openChromeExtensions/deleteFiles/openLocalPlaylist/getLocalService`。`getLocalService` 返回本机文件服务 `{ok, mode, url, token, port, error}`（仅 client 模式提供），前端据此把文件类 `/api/*` 路由到本机服务。
- **托盘 / 菜单栏**：显示主窗口、打开网页版、启动/重连服务、重新加载、打开日志目录、退出。
- **关闭行为**（配置中心 `/config` 「桌面应用（WebView 壳）」区域，或 `desktop.json`）：
  - `closeBehavior = tray`（默认）：关闭窗口只隐藏到托盘（Windows）/ 菜单栏（macOS），服务继续运行；
  - `closeBehavior = exit`：关闭窗口彻底退出 App；
  - `startMinimized`：启动时直接隐藏到托盘/菜单栏；
  - `autoStartServer`：打开 App 时自动启动本机服务（client 模式下为拉起本机文件服务）；
  - `stopServiceOnExit`：退出 App 时停止由 App 拉起的服务（通过 stdin 写 `quit`，启动器优雅停止 引擎→Redis→PostgreSQL→Bark / 本机文件服务，超时才强杀）。
- **单实例（Windows）**：`HomeAvDesktop.exe` 通过命名互斥量（`Local\HomeAvDesktop.SingleInstance`）保证同一会话只运行一个实例；开机自启或已在托盘隐藏时再次启动不会叠加第二个进程，而是通知已运行实例显示主窗口并立即退出。macOS 壳依赖 LaunchServices 的默认单实例行为。
- **配置中心桌面区**：编辑运行模式（server/client）、外部服务器地址、桌面壳/启动器端口（portal/management/avPlayer）、关闭行为、三个开关，按钮：保存、保存并应用/重连、启动/停止/重启本机服务、打开日志目录、退出应用。
- **Spotlight 番号快速查找**：macOS 注册全局 `⌘\``（Carbon `RegisterEventHotKey`，注册失败退回 App 内本地监听），Windows 注册全局 `Ctrl+\``（`RegisterHotKey`）；触发时只显示独立无边框浮动面板加载门户 `/spotlight`，不调用主窗口显示/激活。面板宽度 840px，无结果时保持单行输入框高度，有结果后通过 `resizeSpotlight` 保持顶部位置不变并向下扩展，最多 8 项完整展示不滚动。面板内输入番号/片段调用 `/api/spotlight/search` 做模糊匹配，最多 8 项；方向键选择并显示本地同名封面缩略图，仅 `Space` 调用现有本地播放链路，`Enter` 留给中文输入法；`Esc` 由 macOS `NSEvent` 本地监听/Windows `IMessageFilter` 在原生层捕获并隐藏面板，恢复之前的前台应用，再次按全局热键可切换隐藏。原生桥请求 id 使用随机起点，并按发起消息的 WebView 路由异步回复，保证独立面板可正常调用 `getLocalService` 读取客户端本机索引。
- **配置备份 / 恢复**：备份页通过 `getLocalService` 自动识别当前端；client 模式只备份/恢复 `<dataDir>/client-config/*.json` 与客户端 `launcher.json`/`desktop.json`，server 模式只处理服务端配置。备份 manifest 带 `scope: client|server`，界面显示当前范围并拒绝跨端恢复。
- **WebView 权限处理**：
  - 文件上传（初始化向导的 zip 选择）→ 原生文件选择器；
  - 扩展 zip 等带 `Content-Disposition: attachment` / 不可显示 MIME 的响应 → 下载到系统下载目录（重名自动加序号）；
  - `target=_blank` / 外部链接 → 交给系统默认浏览器打开，不在 WebView 内加载任意外部页面；
  - 原生壳仅暴露上面的有限命令，文件操作（重命名/删除/移动）仍由本机 Headless 引擎执行（引擎有当前用户权限）。

## 配置文件

- `<dataDir>/launcher.json`：与 `HomeAvServerLauncher` 共用；桌面壳读写其中 `mode / serverUrl / portalPort / managementPort / avPlayerPort`（合并写回，保留其它字段）。
- `<dataDir>/desktop.json`：桌面壳专用：`closeBehavior / startMinimized / autoStartServer / stopServiceOnExit`。
- `<dataDir>/client-config/`（client 模式本机文件服务）：`drives-config.json`（本机驱动器/约定文件夹）、`conventional-folders.json`、`client-files.json`（本机索引方式：`builtin` / `everything`、Everything Base URL、`fileControlEnabled`（默认 `true`））。与服务器 `config/` 目录完全独立。
- `<dataDir>/client-files-runtime.json`：client 模式启动器写入的运行时信息（`port / token / serverUrl / pid`），桌面壳用 `getLocalService` 读取并做健康检查；退出时删除。
- `<dataDir>/thumbnails`、`<dataDir>/merge`、`<dataDir>/playlists`：client 模式本机生成的缩略图/合并清单/播放列表目录。
- 数据目录：macOS `~/Library/Application Support/HomeAvServer`，Windows `%LOCALAPPDATA%\HomeAvServer`；可用环境变量 `HOMEAV_DATA_DIR` 覆盖。

## 构建与运行

### macOS

```bash
cd HomeAvServer-Next
bash HomeAvDesktop/macOS/build.sh           # -> publish/desktop-macos/HomeAvDesktop.app
open publish/desktop-macos/HomeAvDesktop.app
```

需要 Xcode 或 Command Line Tools。把 `HomeAvServerLauncher`（来自 `dotnet publish HomeAvServerLauncher -c Release -r osx-arm64 --self-contained`）放到 App 同目录（或 `launcher/` 子目录，或设置 `HOMEAV_LAUNCHER`）；`engine/` 与 `runtime/postgres|redis|bark-server` 按 `docs/LAUNCHER.md` 布局。

### Windows

```powershell
powershell -ExecutionPolicy Bypass -File HomeAvDesktop\windows\build.ps1
# 产物：publish\desktop-win\HomeAvDesktop.exe
```

需要 Windows 10/11 上的 **WebView2 Runtime**（通常系统自带；缺失时 App 会提示下载地址）。把 `HomeAvServerLauncher.exe` 放到 exe 同目录或 `launcher\` 子目录。

### 无头/开发

- `HomeAvDesktop/macOS` 是独立 Swift Package：`swift build -c release`；`HomeAvDesktop/windows` 可在 macOS 上交叉编译校验：`dotnet build HomeAvDesktop/windows/HomeAvDesktop.csproj`（`EnableWindowsTargeting=true`）。
- 也可不启用桌面壳：直接运行 `HomeAvServerLauncher --mode server`，浏览器打开门户，`/config` 的桌面区块会提示仅在桌面壳内可用。

## 安全说明

WebView 中的脚本不能直接读写任意路径/启动进程；能力只来自本机服务 API 与原生桥。原生桥只在桌面壳注入的受控页面中可用，并且只暴露上述命令；`openExternal` 仅允许 http/https。client 模式加载的是用户配置的远端 WebUI，该页面同样会获得壳体桥（用于桌面设置、启停本机服务与获取本机文件服务信息）；如连接不可信服务器，请改用普通浏览器打开远端门户。本机文件服务仅监听 `127.0.0.1`，所有 `/api/*` 与 `/thumbs/*` 请求都要求 `X-Local-Token` 头或 `localToken` 查询参数（随机 token 每次启动生成，只写入用户数据目录的 `client-files-runtime.json`），并对跨源请求放开 CORS 以便远端门户页面调用；播放器的 m3u/流地址在查询参数中携带该 token。
