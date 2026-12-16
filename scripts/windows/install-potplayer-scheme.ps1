#Requires -Version 5.1
<#
  install-potplayer-scheme.ps1

  在 Windows 上注册 potplayer:// URL Scheme，指向同目录的 potplayer-launcher.bat。
  浏览器点击 potplayer://<目标> 时，launcher 剥掉前缀、把干净的本地路径或
  http 链接交给 PotPlayer 直接播放——绕开 PotPlayer 自身不可靠的协议解析。

  用法（在该脚本所在目录）：
    powershell -ExecutionPolicy Bypass -File .\install-potplayer-scheme.ps1

  顺带开启 Edge/Chrome「始终允许」复选框（需管理员权限运行 PowerShell）：
    powershell -ExecutionPolicy Bypass -File .\install-potplayer-scheme.ps1 -AlwaysAllow

  说明：
  - 注册表写在 HKCU\Software\Classes，仅当前用户生效，无需管理员。
  - 若自动检测到 PotPlayer，会写同目录 potplayer.path 供 launcher 读取；
    没检测到也不影响注册，手动建 potplayer.path 填播放器完整路径即可。
  - PotPlayer 更新/换目录后重新运行本脚本。
#>
param(
  [switch]$AlwaysAllow
)
$ErrorActionPreference = 'Stop'

$scriptDir  = Split-Path -Parent $MyInvocation.MyCommand.Path
$batPath    = Join-Path $scriptDir 'potplayer-launcher.bat'
$pathFile   = Join-Path $scriptDir 'potplayer.path'

# ---------- 1) 检测 PotPlayer 路径 ----------
function Find-PotPlayer {
  # 常见安装目录
  $candidates = @(
    "$env:ProgramFiles\DAUM\PotPlayer\PotPlayerMini64.exe",
    "${env:ProgramFiles(x86)}\DAUM\PotPlayer\PotPlayerMini.exe",
    "$env:ProgramFiles\PotPlayer\PotPlayerMini64.exe",
    "$env:ProgramFiles\PotPlayer\PotPlayerMini.exe",
    "$env:LOCALAPPDATA\Programs\PotPlayer\PotPlayerMini64.exe"
  )
  foreach ($p in $candidates) { if (Test-Path $p) { return $p } }

  # 注册表兜底：DAUM 安装键可能记录安装目录
  foreach ($rp in @(
    'HKLM:\SOFTWARE\WOW6432Node\DAUM\PotPlayerMini64',
    'HKLM:\SOFTWARE\DAUM\PotPlayerMini64',
    'HKCU:\Software\DAUM\PotPlayerMini64'
  )) {
    if (Test-Path $rp) {
      $v = (Get-ItemProperty $rp -Name 'Path' -ErrorAction SilentlyContinue).Path
      if ($v) {
        foreach ($exe in @('PotPlayerMini64.exe','PotPlayerMini.exe','PotPlayer64.exe','PotPlayer.exe')) {
          $p = Join-Path $v $exe
          if (Test-Path $p) { return $p }
        }
      }
    }
  }
  return $null
}

$pp = Find-PotPlayer
if ($pp) {
  [System.IO.File]::WriteAllText($pathFile, $pp.Trim() + [Environment]::NewLine)
  Write-Host "Detected PotPlayer: $pp"
} else {
  Write-Host 'PotPlayer auto-detection missed.' -ForegroundColor Yellow
  Write-Host "Create '$pathFile' with the full path to PotPlayerMini64.exe (one line) if the launcher reports not found."
}

# ---------- 2) 注册 potplayer:// scheme（HKCU，无需管理员） ----------
if (-not (Test-Path $batPath)) {
  Write-Error "Not found: $batPath"
}

$base = 'HKCU:\Software\Classes\potplayer'
New-Item -Path $base -Force | Out-Null
Set-ItemProperty -Path $base -Name '(default)' -Value 'URL:HomeAvServer PotPlayer launcher'
Set-ItemProperty -Path $base -Name 'URL Protocol' -Value ''

$cmd = Join-Path $base 'shell\open\command'
New-Item -Path $cmd -Force | Out-Null
Set-ItemProperty -Path $cmd -Name '(default)' -Value "`"$batPath`" `"%1`""

Write-Host "Registered potplayer:// -> `"$batPath`""

# ---------- 3) 可选：开启 Edge/Chrome「始终允许」复选框（HKLM，需管理员） ----------
if ($AlwaysAllow) {
  foreach ($policy in @(
    'HKLM:\SOFTWARE\Policies\Google\Chrome',
    'HKLM:\SOFTWARE\Policies\Microsoft\Edge'
  )) {
    New-Item -Path $policy -Force | Out-Null
    Set-ItemProperty -Path $policy -Name 'ExternalProtocolDialogShowAlwaysOpenCheckbox' -Value 1 -Type DWord
  }
  Write-Host 'Enabled "Always allow" checkbox for Chrome/Edge (policy written; run PowerShell as admin if it failed).'
}

Write-Host ''
Write-Host 'Done. 在网页点一次"本地播放"，浏览器弹窗勾选"始终允许"后，以后直接播放、不再弹窗。'
