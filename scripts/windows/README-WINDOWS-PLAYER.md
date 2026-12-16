# Windows 浏览器唤起 PotPlayer 播放（potplayer:// 启动器）

## 问题

在 Windows 浏览器里点「本地播放」，会出现：

1. **弹窗问要不要用 PotPlayer 打开** —— 这是浏览器对自定义协议 `potplayer://`
   的**原生安全确认框**，任何网页代码都无法屏蔽。但它是**一次性**的：勾选
   「始终允许 / Always allow」后，以后直接打开、不再弹窗。
2. **选打开后只拉起 PotPlayer、却不播放** —— 两层原因：
   - PotPlayer 自带的 `potplayer://` 协议解析不可靠：Windows 把
     `potplayer://G:/Keep/xxx.mp4` 整个字符串丢给 PotPlayer，它还原不出文件路径，
     于是开一个空窗口。
   - **文件名编码**：中文/空格文件名直接拼进 URL 后，会被浏览器百分号转码、
     cmd 按 GBK 代码页接，路径乱码 → PotPlayer 找不到文件。新版前端已改为
     Windows 一律走后端 HTTP `.m3u`，文件名不再进 URL，从 UTF-8 的 m3u 里读原样
     盘符路径，这层问题消除。

## 解决思路

注册 `potplayer://` scheme 指向同目录的 **potplayer-launcher.bat**：浏览器点链接 →
bat 剥掉 `potplayer://` 前缀 → 把干净的 http 播放列表地址（`.m3u`，单文件/多选都用）
交给 PotPlayer 直接播放。

> 这套「本地 launcher + 自定义 scheme」的做法与 Jellyfin 外部播放器、
> url-scheme-handler 等成熟项目一致；PotPlayer 自带的协议解析不可依赖。

## 安装（Windows 机器上一步搞定）

### 方式 A：双击一次（推荐，无需管理员、无需命令行）

把 **`potplayer-launcher.bat` + `install-potplayer-launcher.bat`** 拷到 Windows
任意目录（例如 `D:\HomeAvServer\`），然后**双击 `install-potplayer-launcher.bat`** 一次：

- 自动检测 PotPlayer 安装路径并写入 `potplayer.path`；没检测到就手动建
  `potplayer.path`，里面写一行 PotPlayerMini64.exe 的完整路径。
- 在 `HKCU\Software\Classes\potplayer` 注册 `potplayer://` → launcher
  （仅当前用户，无需管理员）。

> 两个 bat 必须放在同一目录。部署时若已同步到 SMB 共享，也可直接在 Windows 上
> 打开对应盘符的目录双击。

### 方式 B：PowerShell（可选，管理员开「始终允许」复选框）

```powershell
powershell -ExecutionPolicy Bypass -File .\install-potplayer-scheme.ps1
```

自动检测 PotPlayer 写入 `potplayer.path`，并注册 `potplayer://`（仅当前用户）。

## 去掉弹窗（可选，推荐）

**先**用管理员身份执行一次，让 Edge/Chrome 显示「始终允许」复选框：

```powershell
powershell -ExecutionPolicy Bypass -File .\install-potplayer-scheme.ps1 -AlwaysAllow
```

**再**在网页点一次「本地播放」，弹窗里**勾选「始终允许」并允许**，从此不再弹窗、
直接播放。

> 说明：`-AlwaysAllow` 写的是 `HKLM\SOFTWARE\Policies\...` 组策略，需要管理员
> PowerShell；不执行它也能用，只是旧版 Chrome 可能不显示勾选框、每次都要点一次。
> 新版 Edge/Chrome 默认已带勾选框。

## 验证 / 排障

- **测试链接**：地址栏手动输入 `potplayer://G:/Keep/xxx.mp4`（替换成真实文件）
  回车，应直接打开 PotPlayer 并播放。
- **提示 PotPlayer not found**：编辑 `potplayer.path`，确认里面是 PotPlayerMini64.exe
  的**完整路径**（64 位通常是 `C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe`）。
- **PotPlayer 更新/换目录后**：重新运行 `install-potplayer-scheme.ps1`。

## 文件清单

| 文件 | 作用 |
|---|---|
| `potplayer-launcher.bat` | 剥掉 `potplayer://` 前缀，以干净参数启动 PotPlayer（含调试日志 `potplayer-launcher.log`） |
| `install-potplayer-launcher.bat` | **双击一次**注册 scheme、检测并写入 PotPlayer 路径（无需管理员） |
| `install-potplayer-scheme.ps1` | 同上的 PowerShell 版，`-AlwaysAllow` 可开「始终允许」复选框（需管理员） |
| `potplayer.path` | （运行生成，已 gitignore）PotPlayer 完整路径，一行 |
