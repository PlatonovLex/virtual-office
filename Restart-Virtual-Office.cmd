@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0scripts\Restart-Office.ps1" -UsePrepared %*
exit /b %errorlevel%
