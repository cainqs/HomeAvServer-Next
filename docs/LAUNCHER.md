# 单机启动器与初始化向导（MVP）

> 目标：让新用户安装后只需选择「本机运行服务」或「连接外部服务器」即可使用；数据库为空时可直接导入已有备份。
> 本文档对应 MVP 阶段实现；打包安装器（.dmg/.msi）与内置二进制分发将在后续补齐。

## 1. 组成

| 组件 | 作用 |
|---|---|
| `HomeAvServerLauncher/`（新增） | 单机启动器：首次运行交互选择模式；server 模式拉起/守护 PostgreSQL、Redis、可选随包 bark-server、Headless 引擎并打开门户；client 模式保存远端地址，并拉起 Headless 引擎的 `--client-files` 本机文件服务（仅 127.0.0.1），写 `client-files-runtime.json` 后打开远端门户 |
| `HomeAvServerHeadless --client-files` | 客户端本机文件服务：独立 `client-config/` 配置；本机文件读写/扫描/删除/重命名/播放清单/缩略图；服务器只提供 DB 元数据/播放次数/番号解析（`/api/client/metadata/*`）并接收变更后的索引刷新通知（`/api/client/notify-rescan`） |
| `DbRestoreService`（`JavLibraryCrawler/Services/`） | 从备份 zip（`backup.sql` + `manifest.json`）恢复全库；支持空库直接导入、`replace` 覆盖、旧版 setval 兼容 |
| `HomeAvServerHeadless --db-restore <zip> [--replace]` | 命令行导入数据库（不需要先启动服务） |
| `GET /api/setup/status`、`POST /api/setup/restore` | 初始化向导状态查询与上传 zip 导入（后台 op，可轮询进度） |
| 门户「配置中心」页（`/config`） | 按区域编辑服务端口/鉴权、驱动器与约定文件夹、抓取优先级与 FlareSolverr 组件、Bark、Jellyfin、搜索索引等（写入 `runtime-config.json`，多数热生效，端口需重启） |
| `extensions/115-session-uploader/` + `/api/d115/extension/*` | Chrome MV3 扩展：读取 115 登录 Cookie 并定时 POST `/api/d115/session`；门户「115 下载」页提供下载 zip、准备本地文件夹、打开 `chrome://extensions/`、一键启动带调试端口+扩展的浏览器 |
| `extensions/javlibrary-session-uploader/` + `/api/javlibrary/extension/*` + `/api/javlibrary/session` | Chrome MV3 扩展：同步正常 Chrome 的 JavLibrary `cf_clearance` + 实际 UA；配置中心 server 模式提供下载/解压。Redis 只存服务端会话与状态，后台刷新标签 `active:false` 不切焦点 |
| `HomeAvDesktop/`（macOS WKWebView / Windows WebView2） | 桌面 WebView 壳：加载统一门户；托盘/菜单栏、关闭到托盘或彻底退出、启动最小化、自动拉起 `HomeAvServerLauncher` 并可优雅停止（stdin `quit`）、打开外部链接/下载文件/文件选择；client 模式经原生桥 `getLocalService` 向页面提供本机文件服务地址/令牌，文件类请求由前端路由到本机服务；配置中心「桌面应用」区经 `window.homeAvNative` 读写 `launcher.json`/`desktop.json`。详见 `HomeAvDesktop/README.md` |
| 门户「备份恢复」页（`/backup`） | 查看数据库连接/影片数；选择备份 zip 导入；已有数据时需勾选「覆盖已有数据」；配置备份按当前端导出 server 或 client 范围的 JSON + launcher/desktop，恢复时校验范围并拒绝跨端 |

## 2. 快速使用（开发/未打包形态）

### 2.1 准备引擎与启动器

```bash
# 构建启动器（自包含发布示例）
dotnet publish HomeAvServerLauncher/HomeAvServerLauncher.csproj -c Release -r osx-arm64 --self-contained true -o publish/launcher-osx-arm64

# 发布引擎（先构建前端）
bash web-ui/build.sh
dotnet publish HomeAvServerHeadless/HomeAvServerHeadless.csproj -c Release -r osx-arm64 --self-contained true -o publish/engine-osx-arm64
```

把启动器可执行文件与 `appsettings.template.json` 放在一起，把引擎发布目录放到其旁边的 `engine/` 目录（或通过 `--engine` / `HOMEAV_ENGINE` 指定）：

```
HomeAvServer/
  HomeAvServerLauncher
  appsettings.template.json
  engine/
    HomeAvServerHeadless
    appsettings.json(.example)
    wwwroot/
    ...
```

### 2.2 运行

```bash
# 首次启动（交互式选择「本机运行服务 / 连接外部服务器」）
./HomeAvServerLauncher

# 显式本机服务模式（自动在数据目录生成配置并启动）
./HomeAvServerLauncher --mode server

# 连接外部服务器（启动本机文件服务并打开远端门户；客户端文件操作全部在本机执行）
./HomeAvServerLauncher --mode client --server-url http://<ENGINE_HOST>:3000

# 切回本机服务只需再次执行
./HomeAvServerLauncher --mode server
```

常用选项：

| 选项 | 说明 |
|---|---|
| `--mode server\|client` | 运行模式；省略时沿用 `<dataDir>/launcher.json` 中上次保存的模式 |
| `--server-url <url>` | 外部服务器门户地址（隐含 `--mode client`） |
| `--data-dir <dir>` | 数据目录；默认 macOS `~/Library/Application Support/HomeAvServer`、Windows `%LOCALAPPDATA%\HomeAvServer`、Linux `~/.local/share/HomeAvServer` |
| `--engine <path>` | 引擎可执行文件或 `.dll`（默认在安装目录 `engine/` 下查找） |
| `--pg-bin <dir>` / `--redis-bin <dir>` | 便携版 PostgreSQL / Redis（或 Valkey）的 bin 目录；也可用环境变量 `HOMEAV_PG_BIN` / `HOMEAV_REDIS_BIN` |
| `--portal-port` / `--postgres-port` / `--redis-port` | 覆盖默认端口（应用端口 3000、PostgreSQL 9097、Redis 9098） |
| `--no-open` | 不自动打开浏览器 |

### 2.3 内置服务查找顺序

- PostgreSQL：配置 `postgres.binDir` → 环境变量 `HOMEAV_PG_BIN` → 安装目录 `runtime/postgres/bin`、`runtime/pgsql/bin`、`runtime/postgresql/bin`、`runtime/pg/bin`、`postgres/bin`、`pgsql/bin` → `PATH` 中的 `initdb`/`postgres`。
- Redis/Valkey：配置 `redis.binDir` → `HOMEAV_REDIS_BIN` → `runtime/redis/bin`、`runtime/valkey/bin`、`redis/bin`、`valkey/bin` → `PATH` 中的 `redis-server`/`valkey-server`。
- 首次启动 PostgreSQL 会执行 `initdb`（默认 `--auth=trust`，仅监听 `127.0.0.1`）并自动创建 `javlibrary` 数据库；Redis 以 `--bind 127.0.0.1 --appendonly yes` 启动，数据持久化在数据目录。
- 端口已被占用时视为已有服务运行中并跳过拉起；退出时按 引擎 → Redis → PostgreSQL 顺序优雅停止。
- 启动器强制使用本机托管的 PostgreSQL/Redis（忽略配置中心/`appsettings.json` 中的外部数据库/Redis 地址）。

## 3. 数据目录布局

```
<dataDir>/
  launcher.json            启动器配置（模式、远端地址、端口、内置服务设置）
  config/
    appsettings.json       引擎配置（首次启动生成；之后可手动或通过 Web 修改，不会被覆盖）
    drives-config.json     驱动器配置（门户「配置中心 → 驱动器与文件夹」可编辑；每盘自动读取全部约定俗成文件夹）
  client-config/           client 模式本机文件服务独立配置（不读写服务器 config/）
    drives-config.json     本机驱动器/约定文件夹（只客户端生效，不同步服务器）
    conventional-folders.json
    client-files.json      本机索引：indexMode=builtin|everything + everythingBaseUrl
  client-files-runtime.json client 模式运行时信息（port/token/serverUrl/pid；退出删除）
  thumbnails/ merge/ playlists/  客户端本机生成的缩略图/合并清单/播放列表
  data/postgres|redis      内置 PostgreSQL / Redis 数据
  logs/                    launcher.log / postgres.log / redis.log / engine.log / client-files.log
  backups/ uploads/ ...    默认备份目录与上传临时文件
```

引擎通过环境变量 `HOMEAV_CONFIG_DIR` 读取 `<dataDir>/config`（无需把配置放到二进制目录）；`HOMEAV_DATA_DIR` 指向数据目录。
未使用启动器时，`HomeAvServerHeadless --config-dir <dir>` 也可以指定配置目录。

## 4. 首次向导与数据库导入

引擎启动后打开门户，侧边栏「初始化向导」（`/setup`）：

- 显示数据库连接状态、表数量 / 影片数、配置目录、默认备份目录（`~/HomeAvServer/Backups`）、访问令牌是否启用。
- 数据库没有任何行时提示可导入备份：选择 `*.zip`（HomeAvServer 导出的 `backup.sql` + `manifest.json`），上传后在后台导入并显示进度/日志。
- 目标库已有数据时，必须勾选「覆盖已有数据（重置 public schema）」才会允许导入；否则后端拒绝，避免误覆盖。
- 导入完成后自动刷新状态；空库也可以跳过导入，之后在「驱动器」配置视频目录并运行爬虫/同步。

命令行/接口：

```bash
# 停止服务后直接导入（先启动过引擎或数据库可连即可）
HomeAvServerHeadless --db-restore /path/to/javlibrary_YYYYMMDD_HHMMSS.zip --config-dir <dataDir>/config
# 目标库有数据时追加 --replace（会 DROP SCHEMA public CASCADE 后重建）
HomeAvServerHeadless --db-restore backup.zip --replace --config-dir <dataDir>/config
```

```http
GET  /api/setup/status
POST /api/setup/restore
  Content-Type: multipart/form-data
  file=@backup.zip
  replace=true|false        # 目标库有数据时必须 true
  → { "ok": true, "opId": "..." }，轮询 GET /api/operation/{opId}
POST /api/setup/restore
  Content-Type: application/json
  { "path": "/abs/path/backup.zip", "replace": true }
```

实现细节：
- 恢复在一个事务里执行：先重置 public schema，再按 `backup.sql` 顺序执行普通 SQL，`COPY ... FROM stdin` 数据块用 Npgsql 文本 COPY 流式导入，失败整体回滚。
- 兼容旧版备份中的 `setval(seq, COALESCE(MAX(...),0), true)`（空表会触发 PostgreSQL 报错）自动改写为空表 `(1,false)` / 非空表 `(max,true)`；新备份生成也用同样安全的写法。
- 备份仍由 `DbBackupService` 输出到 `~/HomeAvServer/Backups`（默认保留 8 份）；API 上传的临时 zip 导入后自动删除。
- 配置备份只包含当前端：server 导出 `config/*.json` + `launcher.json`/`desktop.json`，client 导出 `client-config/*.json` + 自己的 `launcher.json`/`desktop.json`；新增顶层 JSON 自动包含，manifest 带 `scope` 并拒绝跨端恢复。数据库备份/恢复不受配置范围影响。

## 5. 验证清单（MVP）

1. `HomeAvServerLauncher --mode server`：日志依次出现 PostgreSQL 就绪、Redis 就绪、引擎就绪，浏览器打开 `http://127.0.0.1:3000`。
2. 门户「备份恢复」显示数据库已连接；空库时显示导入卡片。
3. 上传备份 zip 导入成功后 `GET /api/setup/status` 的 `tableCount/videoCount/hasData` 更新；数据库有数据时不带 `replace` 导入会被拒绝。
4. `HomeAvServerLauncher --mode client --server-url http://<host>:3000` 写入 `launcher.json`，本机文件服务就绪（日志出现本机端口、`client-files-runtime.json` 生成，`GET /api/local/health` 带 `X-Local-Token` 返回 ok）并可打开远端门户；桌面壳客户端模式下文件操作全部走本机服务（`client-config/drives-config.json` 独立保存），服务器只提供元数据与接收索引刷新通知；stdin `quit` 后本机文件服务退出且 runtime 文件清理。再次 `--mode server` 切回本机服务。
5. Ctrl+C / SIGINT 后引擎、Redis、PostgreSQL（或 client 模式本机文件服务）全部退出（`ps`/端口检查无残留）。

## 6. 当前限制与后续

- 尚未制作安装包（.dmg/.pkg / Windows 安装器）与便携版 Postgres/Redis/FFmpeg 二进制内嵌分发；目前需要自行准备二进制或使用 PATH/Docker/外部服务。
- 本机服务模式生成配置默认仅监听 `127.0.0.1`、`AvPlayer:AuthToken` 为空（仅本机使用）；如需局域网访问请修改 `config/appsettings.json` 的 Host 并设置访问令牌。
- 搜索默认使用跨平台内置文件系统扫描（扫描驱动器配置中的约定文件夹）；Windows 可选 Everything HTTP。
- 115 当前为只读功能（网盘浏览/搜索/离线任务列表/下载直链），不提供添加离线任务；登录态由 `extensions/115-session-uploader` 扩展定时上传到 `/api/d115/session`，可在门户「115 下载」页按引导安装。
- 抓取按来源（JavLibrary / JavBus）分别配置 3 级优先级（直连 / FlareSolverr / 失败）；FlareSolverr 为可选外部组件，填写地址后生效。
- Bark 可使用随包 `bark-server`（`runtime/bark-server`）、Bark 公共服务器或外部地址；未随包放置二进制时会告警并继续启动。
- 字幕（ffmpeg / whisper / Ollama）等仍为可选外部依赖，启动器暂未自动拉起或检测。
- 桌面 WebView 壳已提供首版（`HomeAvDesktop/`：macOS WKWebView、Windows WebView2）；开头自启（开机登录项）尚未接入，Windows 壳为 macOS 上交叉编译校验、需在 Windows 实机验证 WebView2 运行与托盘行为。

## 7. macOS / m4 原子部署与回滚

`scripts/deploy-next-macos.sh` 用于 Next 单机版的 macOS 发布，不覆盖数据目录配置：

```bash
scripts/deploy-next-macos.sh
```

执行顺序：校验工作区干净且 `HEAD == origin/main` → 构建 `web-ui` → `dotnet publish` 到临时目录 → 在 `publish/desktop-macos/launcher` 内准备新引擎目录 → 向桌面壳发 TERM 并等待整条进程链退出、4300/4340/19097/19098/9096 全部释放 → 原子切换引擎目录 → `open -a HomeAvDesktop` → 轮询 `/api/auth/status`。失败时自动停止新实例、切回 `launcher/engine-backups/` 中的上一版并重新启动。

端口、数据目录、桌面壳和 dotnet 路径可用 `HOMEAV_APP_PORT`、`HOMEAV_JELLYFIN_PORT`、`HOMEAV_PG_PORT`、`HOMEAV_REDIS_PORT`、`HOMEAV_BARK_PORT`、`HOMEAV_DATA_DIR`、`HOMEAV_DESKTOP_APP`、`HOMEAV_DOTNET` 覆盖。部署器只替换程序目录，不触碰 `<dataDir>/config`、数据库、Redis 数据与任务状态。
