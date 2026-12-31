@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0scripts\Configure-Codex.ps1" -Luis -Login
pause
