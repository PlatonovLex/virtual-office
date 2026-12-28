@echo off
setlocal
cd /d "%~dp0"
echo [1/3] Review and publish current office source baseline to GitHub main (explicit confirmation).
node.exe "%~dp0scripts\publish-office-baseline.mjs"
set "PUBLISH=%ERRORLEVEL%"
if not "%PUBLISH%"=="0" goto NotReady
echo.
echo [2/3] Check clean GitHub baseline and isolated synthetic workspace creation. No source writes in this check.
choice /C YN /N /M "Also check existing authenticated READ access to GitHub? [Y/N] "
if "%ERRORLEVEL%"=="1" (
  powershell.exe -NoProfile -File "%~dp0qa\github-readiness.ps1" -ProbeGitHub
) else (
  powershell.exe -NoProfile -File "%~dp0qa\github-readiness.ps1"
)
set "QA=%ERRORLEVEL%"
if not "%QA%"=="0" goto NotReady
echo.
echo [3/3] Activate managed V8.11 with isolated workspaces and documentation-only engineering.
powershell.exe -NoProfile -File "%~dp0scripts\Enable-Office-Documentation.ps1"
set "ENABLE=%ERRORLEVEL%"
echo Enable engineering exit code: %ENABLE%.
echo No automatic task dispatch or model call performed.
pause
exit /b %ENABLE%
:NotReady
echo NOT READY: publication was cancelled/failed or the readiness checks were incomplete. Engineering remains disabled.
echo Publication code: %PUBLISH% (0 confirmed, 2 cancelled, 1 failed). Readiness code: %QA% (0 ready, 1 failed, 2 stale baseline, 3 remote not checked).
pause
if not "%PUBLISH%"=="0" exit /b %PUBLISH%
exit /b %QA%
