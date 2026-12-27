@echo off
cd /d "%~dp0"
echo Claude Code live smoke test: up to two real requests may consume subscription quota.
echo Uses only synthetic test data, a disposable database and separate port 15217.
choice /C YN /M "Run the live test"
if errorlevel 2 exit /b 0
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -File "%~dp0qa\run-claude-live-check.ps1" -ConfirmLive -Port 15217
set EXITCODE=%errorlevel%
echo.
echo Exit code: %EXITCODE%
pause
exit /b %EXITCODE%
