@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0scripts\Start-Office.ps1" -ClaudeCode %*
set EXITCODE=%errorlevel%
if not "%EXITCODE%"=="0" if "%~1"=="" pause
exit /b %EXITCODE%
