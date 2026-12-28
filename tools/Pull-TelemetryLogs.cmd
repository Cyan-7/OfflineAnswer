@echo off
setlocal
chcp 65001 >nul

where pwsh >nul 2>nul
if %errorlevel%==0 (
    pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0Pull-TelemetryLogs.ps1" %*
) else (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Pull-TelemetryLogs.ps1" %*
)

echo.
pause
