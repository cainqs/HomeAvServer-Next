# HomeAvServerHeadless（跨平台无头版）

无头版 HomeAvServer：保留 WinForms 版全部功能，去掉桌面 UI，只保留两个内嵌 Web 服务，可在 **macOS / Windows / Linux** 上自包含运行（免装 .NET）。

- **AvPlayer**（默认 3100）：视频库 + 流播放
- **Management**（默认 3200）：管理端 React Web UI，浏览器打开 `http://<本机IP>:3200`

## 在 Mac 上运行

拿到 `publish/osx-arm64`（Apple Silicon）或 `publish/osx-x64`（Intel）文件夹后：

```bash
chmod +x HomeAvServerHeadless
./HomeAvServerHeadless
```

然后浏览器打开 `http://localhost:3200`（或 `http://<MacIP>:3200`）。

> 首次运行前会因缺少配置而无内容，属正常现象。先编辑同目录下的 `appsettings.json`（见下），再重启。

## 必填配置（`appsettings.json`）

```jsonc
{
  "Folders": {
    "FfmpegLocation": "/opt/homebrew/bin/ffmpeg",   // Intel 用 /usr/local/bin/ffmpeg
    "PlayerApp": "IINA",                              // 本地播放器（macOS 用 open -a 拉起）
    "FfmpegVideoCodec": "libx264"                     // 可选 h264_videotoolbox（更省电/更快）
  },
  "Management": {
    "ManagedDrives": [ "/Volumes/NAS1", "/Volumes/NAS2" ]  // 你的视频盘挂载路径
  },
  "AvPlayer": {
    "VideoDirectories": [                             // 视频库根目录
      { "Name": "fin", "Path": "/Volumes/NAS1/fin" },
      { "Name": "keep", "Path": "/Volumes/NAS1/keep" }
    ]
  }
}
```

- 视频必须通过 SMB/NFS 等挂载成 Mac 上的一个路径，**不能**填 `G:\` 这种 Windows 盘符。
- `Folders:ThumbnailLocation` / `MergeFile` / `PotPlayerPlayListLocation` 支持 `~/setting/...` 写法，程序会自动展开为用户主目录。
- 本地播放器默认 **IINA**，装好后可用；想换别的改 `Folders:PlayerApp` 即可。

## 自行构建

```bash
# Apple Silicon
dotnet publish HomeAvServerHeadless/HomeAvServerHeadless.csproj -c Release -r osx-arm64 --self-contained true -o publish/osx-arm64

# Intel
dotnet publish HomeAvServerHeadless/HomeAvServerHeadless.csproj -c Release -r osx-x64 --self-contained true -o publish/osx-x64
```

> 必须用「目录发布」而不是单文件：`wwwroot`（React 静态资源）要与可执行文件同目录，无法打进单文件。
