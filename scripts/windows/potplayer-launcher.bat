@echo off
setlocal EnableExtensions
rem ================================================================
rem  potplayer:// URL scheme launcher for HomeAvServer
rem
rem  Browser opens a potplayer:// link -> Windows runs this script
rem  with the full URL as %1. PotPlayer's own potplayer:// parsing
rem  is unreliable (it gets the scheme-prefixed string and opens an
rem  empty window), so here we strip the scheme and hand PotPlayer a
rem  clean argument: a local drive path (G:/x -> G:\x) or an http
rem  URL (for the multi-select .m3u playlist). It can then play.
rem
rem  PotPlayer location is resolved from the sidecar file
rem  "potplayer.path" (next to this script, written by
rem  install-potplayer-scheme.ps1), then a few common install paths.
rem  To force a path, just create/edit "potplayer.path" with one line
rem  containing the full path to PotPlayerMini64.exe.
rem ================================================================

rem ---- Resolve PotPlayer ----
set "POTPLAYER="
if exist "%~dp0potplayer.path" set /p POTPLAYER=<"%~dp0potplayer.path"
if not defined POTPLAYER if exist "%ProgramFiles%\DAUM\PotPlayer\PotPlayerMini64.exe" set "POTPLAYER=%ProgramFiles%\DAUM\PotPlayer\PotPlayerMini64.exe"
if not defined POTPLAYER if exist "%ProgramFiles(x86)%\DAUM\PotPlayer\PotPlayerMini.exe" set "POTPLAYER=%ProgramFiles(x86)%\DAUM\PotPlayer\PotPlayerMini.exe"
if not defined POTPLAYER if exist "%ProgramFiles%\PotPlayer\PotPlayerMini64.exe" set "POTPLAYER=%ProgramFiles%\PotPlayer\PotPlayerMini64.exe"
if not defined POTPLAYER if exist "%LocalAppData%\Programs\PotPlayer\PotPlayerMini64.exe" set "POTPLAYER=%LocalAppData%\Programs\PotPlayer\PotPlayerMini64.exe"

rem ---- Parse the URL ----
set "URL=%~1"
set "URL=%URL:potplayer://=%"
if not defined URL exit /b 1

rem Local drive path: forward slashes back to backslashes. http(s) URLs stay as-is.
if /i not "%URL:~0,7%"=="http://" if /i not "%URL:~0,8%"=="https://" set "URL=%URL:/=\%"

if not defined POTPLAYER (
  echo [HomeAvServer] PotPlayer not found. Put the full path to PotPlayerMini64.exe into "%~dp0potplayer.path"
  exit /b 1
)

rem Debug log: what we received and what we launch (helps remote diagnosis).
> "%~dp0potplayer-launcher.log" echo [%date% %time%] received=%1 URL=%URL% POTPLAYER=%POTPLAYER%

start "" "%POTPLAYER%" "%URL%"
exit /b 0
