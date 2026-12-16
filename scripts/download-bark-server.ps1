# 下载便携版 bark-server 到 <repo>\runtime\bark-server\win-amd64\bark-server.exe（无需 Docker）。
# 用法（PowerShell）: powershell -ExecutionPolicy Bypass -File scripts\download-bark-server.ps1 [-Version v2.4.0]
param([string]$Version = "v2.4.0")
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Dest = Join-Path $Root "runtime\bark-server"
New-Item -ItemType Directory -Force -Path $Dest | Out-Null
$Url = "https://github.com/Finb/bark-server/releases/download/$Version/bark-server_windows_amd64.exe"
$Out = Join-Path $Dest "bark-server.exe"
Write-Host "Downloading $Url ..."
Invoke-WebRequest -Uri $Url -OutFile $Out -UseBasicParsing
Write-Host "Saved to $Out"
