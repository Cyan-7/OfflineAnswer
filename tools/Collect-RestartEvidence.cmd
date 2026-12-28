@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Collect-RestartEvidence.ps1"
if errorlevel 1 (
  echo Failed to read the System log or write the report.
  pause
  exit /b 1
)
echo Done. The JSON report is next to this script.
pause
