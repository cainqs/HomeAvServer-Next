# HomeAvServer 优化指南

> 本文档是项目 **优化 / 重构 / 版本升级** 工作的唯一依据。新代码、重构、升级一律按此执行。
> 核心前提（源自 CLAUDE.md）：**保留全部功能、不改行为**；WinForms 与 Headless 共享代码**零漂移**。

## 0. 总原则

1. **行为不变优先**：任何重构都以「对外行为完全一致」为验收标准。发现代码与文档不符时先记录，不要擅自修改。
2. **双端一致**：`HomeAvServer/AvPlayer/*.cs` 被 WinForms（net8.0-windows→net10.0-windows）与 Headless（net8.0→net10.0）源码链接共享，改动必须双端验证。
3. **小步、可回滚**：每个改动独立成小步，跑通构建 + 冒烟再进下一步，不做大爆炸式重写。
4. **只改值得改的**：优先处理「高收益/低风险」项；「不做清单」里的一律不动，除非另行批准。
5. **配置不进代码库**：任何优化不得改变部署环境配置（`appsettings.json` 实值、`drives-config.json`、`avplayer-config.json`）的读取方式与行为。

---

## 1. .NET 版本升级（目标：.NET 10 LTS / C# 14）

### 1.1 版本决策

| 版本 | 状态 | 结论 |
|---|---|---|
| .NET 8（当前） | 支持至 2026-11-10（LTS） | 必须升级 |
| .NET 9 | 2026-05 已 EOL（STS） | 不选 |
| .NET 10 | 当前 LTS（2025-11 发布，支持至 2028-11） | **唯一目标** |

升级自动获得 **C# 14**（当前 C# 12），LangVersion 无需显式设置。

### 1.2 升级步骤（顺序执行）

1. **安装 .NET 10 SDK**：
   - 本机 `~/.dotnet` 已装 **10.0.400**（2026-09-07 ✅，含 runtime 10.0.11，顺带满足 Mac 部署端运行时）。
     ⚠️ 脚本安装的 muxer 会被 macOS 26 taskgated 以 "Code Signature Invalid" 杀掉（连 `--version` 都 exit 137）；
     修复：`codesign --force --sign - ~/.dotnet/dotnet`（ad-hoc 重签一次即可）。
   - **Windows 构建机待装**（WinForms publish 在那做）。
2. **改 TargetFramework**（6 个 csproj）：
   - `HomeAvServer/HomeAvServer.csproj`：`net8.0-windows` → `net10.0-windows`
   - 其余（Managers / HomeAvServerHeadless / Playground / JavLibraryCrawler / JavLibraryCrawler.Tests / FileRenameTool）：`net8.0` → `net10.0`
3. **包版本顺带 bump**（可选但建议）：
   - Npgsql `8.0.2` → `10.x`；Microsoft.AspNetCore.OpenApi `8.0.25` → `10.x`；Microsoft.Extensions.Configuration\* `8.0.0` → `10.0.0`；测试包（xunit / Test.Sdk）→ 最新
   - **删除冗余引用**：FileRenameTool 的 `System.Text.Json 8.0.0`（net8+ 已随框架内置）
   - 其余（Newtonsoft.Json 13.0.3 / CSRedisCore / HtmlAgilityPack / SSH.NET / Quartz / Swashbuckle / StackExchange.Redis）**兼容，可不动**
4. **Mac 部署端运行时**：`MacMenuBarApp/main.swift` 以框架依赖方式启动（`~/.dotnet/dotnet HomeAvServerHeadless.dll`）→ 部署机 `~/.dotnet` 需装 .NET 10 运行时；或改为自包含发布 + 直接启动 apphost。
5. **Dockerfile**：`JavLibraryCrawler/Dockerfile.api` / `Dockerfile.web` 固定 `sdk:8.0`/`aspnet:8.0`，javlibrary 已并入 headless，属死产物——确认无使用后删除或更新镜像。

### 1.3 升级验证清单

- [ ] `dotnet build HomeAvServer.sln`（Windows 上含 WinForms；macOS 上需 `EnableWindowsTargeting`）
- [ ] Headless 在 Mac 部署机启动，3000 / 3100 / 3200 三端口正常
- [ ] WinForms 在 Windows 启动，本地 + remote 两种模式
- [ ] 爬虫定时任务、DB / Redis / Everything / 磁力搜索冒烟

---

## 2. 已知缺陷与重构清单

### 2.1 必须修复的缺陷（优先于一切重构）

1. **`GetAllReferenceData` 并发 bug** — `JavLibraryCrawler/Services/DatabaseService.cs:640-698`
   三次 `Task.Run` 跑在同一 `NpgsqlConnection` 上并 `.Result` 阻塞。Npgsql 连接非线程安全，并发 reader 互相中断。
   改法：**串行执行**（3 次查询 <10ms）或各自独立连接。同时把 `DatabaseController.cs:124-131` 的旧 3 次串行调用切到新方法。
2. **CORS 全开放** — `JavLibraryCrawler/JavLibraryRegistration.cs:32-41`
   `SetIsOriginAllowed(_ => true).AllowCredentials()` → 收紧为 `WithOrigins(...)` 或去掉 `AllowCredentials`。
3. **SQL 注入模板** — `JavLibraryCrawler/Services/DatabaseService.cs:1601-1612`
   `ClearLocalVideosByDrives` 字符串拼接 `IN (...)` → 参数化 `= ANY(@drives)`。

### 2.2 高收益 / 低风险重构（行为零变化，可做）

| 项 | 位置 |
|---|---|
| 删死代码 `ProcessPb` + `JDuBar` | `HomeAvServer/Main.cs:14, 264-281` |
| 合并 `ScanRequest` + `ExecuteRequest` → `PathRequest` | `HomeAvServer/AvPlayer/ManagementApi.cs:1624-1632` |
| 抽 `ApiResults` helper（`ErrorResults.Internal` / `ErrorResults.BadRequest`） | `ManagementApi.cs` 20+ 处 500 / 25+ 处 400 模板 |
| **4 份 `AvCodeRegex` 合一** | `Managers/Models/FileModel.cs:181`、`Managers/FileManager.cs:21`、`HomeAvServer/AvPlayer/AvPlayerApi.cs:18`、`HomeAvServer/AvPlayer/ManagementApi.cs:20` |
| 抽 `FileManager.ResolveVideoMetaAsync(code)`（DB→SearchJav 兜底） | `AvPlayerApi.cs:210-229`、`ManagementApi.cs:585-609`、`Tabs/Main.GlobalDuplication.cs:417-461` |
| 抽 `OpenClashManager.ResolveDirectAndFastNodes(...)` | `ManagementApi.cs:1144-1153, 1214-1220`、`Tabs/Main.OpenClash.cs:190-198` |
| 去多余 `Task.Run` 包装 | `Tabs/Main.ManualRename.cs:113` |

### 2.3 中收益重构（每个做完跑构建 + 冒烟，双端验证）

| 项 | 位置 |
|---|---|
| `Backend.cs` 21 个「IsLocal / remote」同模板 → 抽 `RunLocalOrRemote` | `HomeAvServer/Backend.cs` |
| `Duplicate` / `GlobalDuplication` 双子 tab → 抽 `DuplicateTreePresenter` | `Tabs/Main.Duplicate.cs`、`Tabs/Main.GlobalDuplication.cs` |
| UI 直接 `File.Delete` → 走 Backend（API 已存在） | `Main.cs:121`、`GlobalDuplication.cs:311`、`PlayTab.cs:424-426` |
| UI 直接 `new RedisClient()` → 收敛到 Manager | `Tabs/Main.PlayTab.cs:57,119`、`Tabs/Main.GlobalDuplication.cs:369-373` |
| `ManagementApi.cs` 11 个 >40 行 lambda → 拆具名方法；4 处异步 op 模板 → 抽 `OperationRunner` | `ManagementApi.cs` |
| `VideoScanner` 三字典参数 → 封装 `IncrementalScanState` | `HomeAvServer/AvPlayer/VideoScanner.cs` |
| FlareSolverr 三份 retry → 抽 `FlareSolverrClient` | `JavLibraryService.cs:168`、`JavBusService.cs:143`、`MagnetSearchService.cs:131` |
| 文件大小解析 4 份实现合一（**必须配单测**） | `DatabaseService.cs:1324`、`MagnetSearchService.cs:193`、`Managers/Helper/Utility.cs:106,165` |

### 2.4 不做清单（硬约束，除非另行批准）

- **`async void` 事件处理器**（25+ 处）：WinForms 事件唯一可行写法，已统一 try/catch → 保留
- **启动期 `GetAwaiter().GetResult()`**（`AvPlayerService.cs:45,110`、`ManagementService.cs:97`）：非 UI 线程、无死锁风险 → 保留
- **`JavLibraryServices` 静态单例**：刻意设计，替代 HTTP 自调 → 保留（DI 化是独立立项，不混入本指南的常规工作）
- **`Managers/Helper/Utility.cs:16-17` 繁简字表**：纯数据 → 不动
- **`DatabaseService.cs:103-222` 大段建表 SQL**：改 ORM/migration 成本大于收益 → 不动
- **无谓的大规模「语法糖现代化 rewrite」**：收益低、漂移风险高 → 不做
- **NRT（可空性）**：见 §3.3，暂维持现状，单独决策

---

## 3. 编码规范（新代码 / 改动一律照此）

### 3.1 双端一致性

- `HomeAvServer/AvPlayer/*.cs` 是共享源码：**不得引入 WinForms / System.Drawing / Windows 专用 API**；改动必须同时验证 WinForms（本地 + remote）与 Headless。
- 共享业务逻辑放 Managers；UI 只负责展示与交互。

### 3.2 分层与门面

- UI（Tabs）**不得**直接操作文件删除 / Redis / 拼缓存 key / 拼 SQL，一律走 `Backend` 门面（remote 模式才真正降级为 HTTP）。
- 缓存 key、Redis 序列化收敛到 Manager 层。
- 控制器/API 只做参数校验与编排，长流程逻辑下沉到 Manager。

### 3.3 可空性（NRT）— 待统一

- 现状：Managers / HomeAvServer **未启用** NRT；JavLibraryCrawler **已启用**；共享代码已出现 130+ 个 `string?`（构建 CS8632 警告 ×132）。
- **决策待定，暂维持现状**。方向建议：整体启用 NRT 并修一遍警告（独立一次工作），与升级 / 重构**分开做**。
- 新代码：在未启用 NRT 的项目里**不要**新增 `string?`；在已启用项目里遵循 NRT。

### 3.4 常量与正则

- 番号正则、User-Agent、FlareSolverr URL 等跨文件常量**必须集中**（§2.2 已列）。
- 新正则用 `[GeneratedRegex]`（C# 12+）。

### 3.5 async 约定

- 业务方法 async/await；库代码用 `ConfigureAwait(false)`（UI 层不需要）。
- 不在非必要处用 `Task.Run` 包装已有 async 方法；不用 `.Result` / `.Wait()` 阻塞（启动期例外见 §2.4）。
- 后台任务（fire-and-forget）必须有异常记录，不静默吞异常。

### 3.6 语法糖使用原则

- 已用：`var`、`??`、`??=`、插值 `$""`、元组解构、`new()`、集合表达式、模式匹配。
- 升级 net10 后可用 C# 14（`field` 关键字、扩展成员、lock 改进）。**新代码**可用；**不回改**已有代码，除非顺手且零风险。
- switch expression 可替换多分支 if/else（保持行为逐分支等价）。

### 3.7 其它

- 错误信息与用户提示保持中文，风格与现有代码一致。
- 保留「已踩过的坑」注释（如 `Main.cs` 托盘 ShowInTaskbar 的说明），不做与现有注释风格相悖的改写。

---

## 4. 验证流程（每次改动必须）

1. `dotnet build HomeAvServer.sln`（Windows 含 WinForms；macOS 加 `-p:EnableWindowsTargeting=true` 或只编非 Windows 项目）。
2. 行为相关改动：`dotnet run --project Playground` 手动冒烟；涉及爬虫 / 磁力 / DB 用部署环境联调。
3. 双端：WinForms（本地 + remote 两模式）+ Headless（3000 / 3100 / 3200）各冒烟。
4. 前端改动：`bash web-ui/build.sh` 在 `dotnet publish` 前执行。
5. 确认无新增编译警告（当前基线：Managers 5 个 / Headless 67 个，其中 CS8632×132 来自 NRT 不一致，见 §3.3）。

---

## 5. 路线图（建议执行顺序）

> 执行进度（2026-09-07）：§2.1 ✅（提交 15cfdf9）、§1 代码侧 ✅（提交 6b7f0da）、§2.2 ✅（提交 a5aba02 / d75fa81 / 7038a0a / a8807d4）。

1. **缺陷修复**（§2.1）：并发 bug → CORS → SQL 注入 ✅ 已完成
2. **.NET 10 升级**（§1）：代码侧已完成；**待办**——① Windows 构建机装 SDK 并重新 publish WinForms
   ② Mac 重新 publish + 部署 headless（net10）③ 清理死 Dockerfile（`Dockerfile.api`/`Dockerfile.web`/`docker-compose.yml`，
   `JavLibraryWeb/` 目录已不存在，确认无使用后删除）
3. **高收益 / 低风险重构**（§2.2）：7 项全部完成。注：`ResolveVideoMetaAsync` 只合一两个 server 端
   站点（AvPlayerApi / ManagementApi）；`GlobalDuplication.LoadKeepVideo` 因走 Backend（remote 需 HTTP 端点）
   + 变异 VideoResult 保留搜索命中 `Id`（下游 ChooseKeepShow 决策用到）而保留原样，避免行为漂移。
4. **中收益重构**（§2.3）：逐项小步
5. **NRT 统一**（§3.3）：独立立项（升级后 CS8632 警告仍在，正好以此为索引）
