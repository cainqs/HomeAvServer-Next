# 单机启动器与初始化向导（MVP）

> 目标：让新用户安装后只需选择「本机运行服务」或「连接外部服务器」即可使用；数据库为空时可直接导入已有备份。
> 本文档对应 MVP 阶段实现；打包安装器（.dmg/.msi）与内置二进制分发将在后续补齐。

## 1. 组成

| 组件 | 作用 |
|---|---|
| `HomeAvServerLauncher/`（新增） | 单机启动器：首次运行交互选择模式；server 模式拉起/守护 PostgreSQL、Redis、Headless 引擎并打开门户；client 模式保存远端地址并打开远端门户 |
| `DbRestoreService`（`JavLibraryCrawler/Services/`） | 从备份 zip（`backup.sql` + `manifest.json`）恢复全库；支持空库直接导入、`replace` 覆盖、旧版 setval 兼容 |
| `HomeAvServerHeadless --db-restore <zip> [--replace]` | 命令行导入数据库（不需要先启动服务） |
| `GET /api/setup/status`、`POST /api/setup/restore` | 初始化向导状态查询与上传 zip 导入（后台 op，可轮询进度） |
| 门户「初始化向导」页（`/setup`） | 查看数据库连接/影片数；选择备份 zip 导入；已有数据时需勾选「覆盖已有数据」 |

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

# 连接外部服务器（只保存地址并打开远端门户）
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
| `--no-managed-db` / `--no-managed-redis` | 不拉起本机进程，使用 `config/appsettings.json` 中已有的（外部）数据库/Redis 配置 |
| `--portal-port` / `--management-port` / `--avplayer-port` / `--postgres-port` / `--redis-port` | 覆盖默认端口（3000/3200/3100/9097/9098） |
| `--no-open` | 不自动打开浏览器 |

### 2.3 内置服务查找顺序

- PostgreSQL：配置 `postgres.binDir` → 环境变量 `HOMEAV_PG_BIN` → 安装目录 `runtime/postgres/bin`、`runtime/pgsql/bin`、`runtime/postgresql/bin`、`runtime/pg/bin`、`postgres/bin`、`pgsql/bin` → `PATH` 中的 `initdb`/`postgres`。
- Redis/Valkey：配置 `redis.binDir` → `HOMEAV_REDIS_BIN` → `runtime/redis/bin`、`runtime/valkey/bin`、`redis/bin`、`valkey/bin` → `PATH` 中的 `redis-server`/`valkey-server`。
- 首次启动 PostgreSQL 会执行 `initdb`（默认 `--auth=trust`，仅监听 `127.0.0.1`）并自动创建 `javlibrary` 数据库；Redis 以 `--bind 127.0.0.1 --appendonly yes` 启动，数据持久化在数据目录。
- 端口已被占用时视为已有服务运行中并跳过拉起；退出时按 引擎 → Redis → PostgreSQL 顺序优雅停止。
- 使用外部数据库/Redis：先运行一次生成 `config/appsettings.json`，然后编辑其中的 `Crawler:Db*` / `Redis:ConnectionString` / `Crawler:RedisConnection`，再以 `--no-managed-db --no-managed-redis` 启动。

## 3. 数据目录布局

```
<dataDir>/
  launcher.json            启动器配置（模式、远端地址、端口、内置服务设置）
  config/
    appsettings.json       引擎配置（首次启动生成；之后可手动或通过 Web 修改，不会被覆盖）
    drives-config.json     驱动器/视频目录配置（门户「驱动器」页可编辑）
  data/postgres|redis      内置 PostgreSQL / Redis 数据
  logs/                    launcher.log / postgres.log / redis.log / engine.log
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

## 5. 验证清单（MVP）

1. `HomeAvServerLauncher --mode server`：日志依次出现 PostgreSQL 就绪、Redis 就绪、引擎就绪，浏览器打开 `http://127.0.0.1:3000`。
2. 门户「初始化向导」显示数据库已连接；空库时显示导入卡片。
3. 上传备份 zip 导入成功后 `GET /api/setup/status` 的 `tableCount/videoCount/hasData` 更新；数据库有数据时不带 `replace` 导入会被拒绝。
4. `HomeAvServerLauncher --mode client --server-url http://<host>:3000` 写入 `launcher.json` 并可打开远端门户；再次 `--mode server` 切回本机服务。
5. Ctrl+C / SIGINT 后引擎、Redis、PostgreSQL 全部退出（`ps`/端口检查无残留）。

## 6. 当前限制与后续

- 尚未制作安装包（.dmg/.pkg / Windows 安装器）与便携版 Postgres/Redis/FFmpeg 二进制内嵌分发；目前需要自行准备二进制或使用 PATH/Docker/外部服务。
- 本机服务模式生成配置默认仅监听 `127.0.0.1`、`AvPlayer:AuthToken` 为空（仅本机使用）；如需局域网访问请修改 `config/appsettings.json` 的 Host 并设置访问令牌。
- Master/Everything 本地索引仍依赖 Windows Everything；非 Windows 单机的内置文件系统扫描 fallback 尚未实现（115 索引与 DB 导入不受影响）。
- 115 引擎浏览器/扩展、Bark、FlareSolverr、字幕等仍为可选外部依赖，启动器暂未自动拉起或检测。
- 配置仍由 `config/appsettings.json` + `drives-config.json` 维护，尚未合并为单一 schema 配置向导；后续可加配置校验与更完整的首次配置页。
