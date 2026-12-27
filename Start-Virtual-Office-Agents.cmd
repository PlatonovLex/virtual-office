@echo off
cd /d "%~dp0"
if /I "%~1"=="-NoRun" (
    powershell.exe -NoProfile -File "%~dp0scripts\Restart-Office.ps1" -PrepareOnly
) else (
    call "%~dp0Restart-Virtual-Office.cmd" %*
)
exit /b %errorlevel%
