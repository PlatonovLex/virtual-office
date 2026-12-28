@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0scripts\Configure-Claude.ps1" -Foxy -Login
set EXITCODE=%errorlevel%
pause
exit /b %EXITCODE%
