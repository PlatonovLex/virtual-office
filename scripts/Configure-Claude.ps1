# Use the installed native CLI (never invoke a user-supplied shell command).
$native = Get-Command claude.exe -ErrorAction SilentlyContinue | Select-Object -First 1
$claudeExe = if ($native) { $native.Source } else { $null }
if (-not $claudeExe) {
    $shim = Get-Command claude.cmd -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($shim) { $claudeExe = Join-Path (Split-Path -Parent $shim.Source) 'node_modules\@anthropic-ai\claude-code\bin\claude.exe' }
}
if (-not $claudeExe -or -not (Test-Path -LiteralPath $claudeExe -PathType Leaf)) { throw 'Claude Code native executable not found. Install/sign in to Claude Code first.' }
$working = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\backend')).Path 'data\claude-steve-workspace'
New-Item -ItemType Directory -Path $working -Force | Out-Null
if (Get-ChildItem -LiteralPath $working -Force | Select-Object -First 1) { throw 'Claude Code workspace must remain empty. Do not put project files here.' }
$env:VirtualOffice__Claude__Enabled = 'true'
$env:VirtualOffice__Claude__Executable = (Resolve-Path -LiteralPath $claudeExe).Path
$env:VirtualOffice__Claude__WorkingDirectory = (Resolve-Path -LiteralPath $working).Path
