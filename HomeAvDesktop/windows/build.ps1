# 构建 HomeAvDesktop Windows WebView2 壳（自包含 win-x64），可选指定输出目录。
param([string]$Output = "")
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Repo = Split-Path -Parent $Root
if ([string]::IsNullOrWhiteSpace($Output)) { $Output = Join-Path $Repo "publish\desktop-win" }
Write-Host "Building HomeAvDesktop -> $Output"
dotnet publish (Join-Path $Root "HomeAvDesktop.csproj") -c Release -r win-x64 --self-contained true -o $Output
Write-Host "Done: $Output\HomeAvDesktop.exe"
Write-Host "提示：把 HomeAvServerLauncher.exe 放在输出目录同目录或 launcher\ 子目录（可从 dotnet publish HomeAvServerLauncher -c Release -r win-x64 --self-contained 获得）。"
