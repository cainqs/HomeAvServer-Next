# HomeAV Next 桌面 WebView 壳

同一套门户 WebUI（`web-ui/`，由 Headless 引擎的 :3000 提供）在桌面壳里以 WebView 加载：

| 平台 | 技术 | 源目录 | 产物 |
|---|---|---|---|
| macOS | WKWebView + AppKit（Swift Package） | `HomeAvDesktop/macOS/` | `publish/desktop-macos/HomeAvDesktop.app` |
| Windows | WebView2（WinForms / .NET 10） | `HomeAvDesktop/windows/` | `publish/desktop-win/HomeAvDesktop.exe` |

两端加载同一个 React 门户（布局/功能完全一致，仅 WebKit/Chromium 渲染差异），并通过**同一份** `HomeAvDesktop/native-bridge.js` 暴露 `window.homeAvNative` 原生桥（仅在桌面壳内存在，普通浏览器中不可见）。

## 功能

- **加载行为**：`server` 模式自动拉起 `HomeAvServerLauncher --mode server --no-open --data-dir <dataDir>` 并等待门户就绪后加载；`client` 模式直接加载配置的外部服务器地址。启动中显示加载页（可重试）。
- **原生桥**（`window.homeAvNative`）：`getConfig/saveConfig/getStatus/startService/stopService/restartService/reconnect/quit/openExternal/openLogs/reload/showWindow`。
- **托盘 / 菜单栏**：显示主窗口、打开网页版、启动/重连服务、重新加载、打开日志目录、退出。
- **关闭行为**（配置中心 `/config` 「桌面应用（WebView 壳）」区域，或 `desktop.json`）：
  - `closeBehavior = tray`（默认）：关闭窗口只隐藏到托盘（Windows）/ 菜单栏（macOS），服务继续运行；
  - `closeBehavior = exit`：关闭窗口彻底退出 App；
  - `startMinimized`：启动时直接隐藏到托盘/菜单栏；
  - `autoStartServer`：打开 App 时自动启动本机服务；
  - `stopServiceOnExit`：退出 App 时停止由 App 拉起的服务（通过 stdin 写 `quit`，启动器优雅停止 引擎→Redis→PostgreSQL→Bark，超时才强杀）。
- **配置中心桌面区**：编辑运行模式（server/client）、外部服务器地址、桌面壳/启动器端口（portal/management/avPlayer）、关闭行为、三个开关，按钮：保存、保存并应用/重连、启动/停止/重启本机服务、打开日志目录、退出应用。
- **WebView 权限处理**：
  - 文件上传（初始化向导的 zip 选择）→ 原生文件选择器；
  - 扩展 zip 等带 `Content-Disposition: attachment` / 不可显示 MIME 的响应 → 下载到系统下载目录（重名自动加序号）；
  - `target=_blank` / 外部链接 → 交给系统默认浏览器打开，不在 WebView 内加载任意外部页面；
  - 原生壳仅暴露上面的有限命令，文件操作（重命名/删除/移动）仍由本机 Headless 引擎执行（引擎有当前用户权限）。

## 配置文件

- `<dataDir>/launcher.json`：与 `HomeAvServerLauncher` 共用；桌面壳读写其中 `mode / serverUrl / portalPort / managementPort / avPlayerPort`（合并写回，保留其它字段）。
- `<dataDir>/desktop.json`：桌面壳专用：`closeBehavior / startMinimized / autoStartServer / stopServiceOnExit`。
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

WebView 中的脚本不能直接读写任意路径/启动进程；能力只来自本机引擎 API 与原生桥。原生桥只在桌面壳注入的受控页面中可用，并且只暴露上述命令；`openExternal` 仅允许 http/https。client 模式加载的是用户配置的远端 WebUI，该页面同样会获得壳体桥（用于桌面设置与启停本机服务）；如连接不可信服务器，请改用普通浏览器打开远端门户。
