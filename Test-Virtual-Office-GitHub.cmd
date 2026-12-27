@echo off
setlocal
cd /d "%~dp0"
echo This check reads the local Git baseline and writes only synthetic QA files.
echo It does not commit or push source code, change GitHub rules or call AI.
choice /C YN /N /M "Also check existing authenticated READ access to GitHub? [Y/N] "
if "%ERRORLEVEL%"=="1" (
  powershell.exe -NoProfile -File "%~dp0qa\github-readiness.ps1" -ProbeGitHub
) else (
  powershell.exe -NoProfile -File "%~dp0qa\github-readiness.ps1"
)
set "RESULT=%ERRORLEVEL%"
echo Readiness check exit code: %RESULT%
pause
exit /b %RESULT%
