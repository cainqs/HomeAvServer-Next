@echo off
setlocal EnableExtensions
rem ================================================================
rem  One-click installer for the potplayer:// launcher (no admin).
rem
rem  Registers this folder's potplayer-launcher.bat as the handler
rem  for the "potplayer://" URL scheme in HKCU (current user only),
rem  and writes potplayer.path with PotPlayer's detected location.
rem
rem  Usage: double-click this file once. That is all.
rem  The launcher bat and this installer must stay in the same folder.
rem ================================================================

echo.
echo [HomeAvServer] Installing potplayer:// launcher ...

rem ---- Locate PotPlayer ----
set "POTPLAYER="
for %%p in (^
  "%ProgramFiles%\DAUM\PotPlayer\PotPlayerMini64.exe" ^
  "%ProgramFiles%\DAUM\PotPlayer\PotPlayerMini.exe" ^
  "%ProgramFiles(x86)%\DAUM\PotPlayer\PotPlayerMini64.exe" ^
  "%ProgramFiles(x86)%\DAUM\PotPlayer\PotPlayerMini.exe" ^
  "%ProgramFiles%\PotPlayer\PotPlayerMini64.exe" ^
  "%LocalAppData%\Programs\PotPlayer\PotPlayerMini64.exe" ^
) do if not defined POTPLAYER if exist %%p set "POTPLAYER=%%~p"

rem Registry fallback: HKLM DAUM PotPlayer install path
if not defined POTPLAYER (
  for /f "tokens=2,*" %%a in ('reg query "HKLM\SOFTWARE\WOW6432Node\DAUM\PotPlayer" /v InstallPath 2^>nul') do if not defined POTPLAYER set "POTPLAYER=%%b"
)
if not defined POTPLAYER (
  for /f "tokens=2,*" %%a in ('reg query "HKLM\SOFTWARE\DAUM\PotPlayer" /v InstallPath 2^>nul') do if not defined POTPLAYER set "POTPLAYER=%%b"
)
if defined POTPLAYER if not exist "%POTPLAYER%\PotPlayerMini64.exe" if not exist "%POTPLAYER%\PotPlayerMini.exe" set "POTPLAYER="

if defined POTPLAYER (
  > "%~dp0potplayer.path" echo %POTPLAYER%
  echo [HomeAvServer] PotPlayer found: %POTPLAYER%
  echo [HomeAvServer] Wrote potplayer.path
) else (
  echo [HomeAvServer] WARNING: PotPlayer not auto-detected.
  echo [HomeAvServer] Create "%~dp0potplayer.path" manually with one line:
  echo   C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe
)

rem ---- Register potplayer:// ----
reg add "HKCU\Software\Classes\potplayer" /ve /d "URL:potplayer Protocol" /f >nul
reg add "HKCU\Software\Classes\potplayer" /v "URL Protocol" /d "" /f >nul
reg add "HKCU\Software\Classes\potplayer\shell\open\command" /ve /d "\"%~dp0potplayer-launcher.bat\" \"%%1\"" /f >nul

echo [HomeAvServer] Registered potplayer:// -> "%~dp0potplayer-launcher.bat"
echo.
echo [HomeAvServer] Done. In the browser, click "local play" once;
echo [HomeAvServer] if a dialog asks, check "Always allow" and allow.
echo.
pause
endlocal
