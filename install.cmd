@echo off
rem Builds MoSnip, installs it for this user, sets it to start with Windows, adds shortcuts and starts it.
rem It installs to a local folder on purpose: from a OneDrive folder, Windows skips it at sign-in because
rem OneDrive isn't running yet.
cd /d "%~dp0"
call "%~dp0build.cmd" || exit /b 1
set "DEST=%LOCALAPPDATA%\MoSnip"
taskkill /IM MoSnip.exe /F >nul 2>&1
ping -n 2 127.0.0.1 >nul
if not exist "%DEST%" mkdir "%DEST%"
copy /y MoSnip.exe "%DEST%\" >nul || exit /b 1
copy /y make-shortcuts.ps1 "%DEST%\" >nul
copy /y MoSnip.ico "%DEST%\" >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%DEST%\make-shortcuts.ps1"
reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v MoSnip /t REG_SZ /d "\"%DEST%\MoSnip.exe\"" /f >nul
start "" "%DEST%\MoSnip.exe"
echo MoSnip is installed in %DEST% and running.
