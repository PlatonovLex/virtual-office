@echo off
setlocal
cd /d "%~dp0"
echo [1/3] Review, commit and publish the current source baseline to GitHub main (no force; explicit confirmation).
node.exe "%~dp0scripts\publish-office-baseline.mjs"
if errorlevel 1 goto Failed
echo [2/3] Confirm clean local main, exact GitHub main and disposable Git clone (read-only remote verification).
powershell.exe -NoProfile -File "%~dp0qa\github-readiness.ps1" -ProbeGitHub
if errorlevel 1 goto Failed
echo [3/3] Enable the bounded source-code pilot and activate the managed release.
powershell.exe -NoProfile -File "%~dp0scripts\Enable-Office-ScopedCode.ps1"
if errorlevel 1 goto Failed
echo READY. No task, model request, source test, PR or merge was started by the launcher.
pause
exit /b 0
:Failed
echo STOPPED. Inspect the first failure above. No automatic replay, force push or process termination.
pause
exit /b 1
