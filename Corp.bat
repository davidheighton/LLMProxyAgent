@echo off
rem Double-click to open the corp launcher menu, or pass the same arguments as Corp.ps1:
rem   Corp.bat start            Corp.bat status            Corp.bat stop -Members 03
rem See docs\CORP_LAUNCHER.md.
setlocal
where pwsh >nul 2>nul
if %errorlevel%==0 (
    pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0Corp.ps1" %*
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Corp.ps1" %*
)
set "code=%errorlevel%"
rem Keep the window open when started by double-click (no arguments), so the last screen can be read.
if "%~1"=="" pause
exit /b %code%
