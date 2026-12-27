@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0scripts\Setup-Victor-Codex.ps1" %*
set EXITCODE=%errorlevel%
pause
exit /b %EXITCODE%
