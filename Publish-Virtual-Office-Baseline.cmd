@echo off
cd /d "%~dp0"
node.exe "%~dp0scripts\publish-office-baseline.mjs" %*
set "RESULT=%ERRORLEVEL%"
echo Exit code: %RESULT%
pause
exit /b %RESULT%
