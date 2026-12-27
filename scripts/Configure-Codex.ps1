# Find only a separately installed, user-facing Codex CLI, not desktop internal tooling.
param([switch]$Login)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$exe = $env:VIRTUAL_OFFICE_CODEX_EXE
if (-not $exe) {
    $native = Get-Command codex.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($native) { $exe = $native.Source }
}
if (-not $exe) {
    $shim = Get-Command codex.cmd -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($shim) {
        $package = Join-Path (Split-Path -Parent $shim.Source) 'node_modules\@openai'
        $candidates = @(Get-ChildItem -LiteralPath $package -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -in @('codex','codex-win32-x64','codex-win32-arm64') } |
            ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -Filter 'codex.exe' -ErrorAction SilentlyContinue })
        $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'aarch64' } else { 'x86_64' }
        $matched = @($candidates | Where-Object {$_.FullName -match "$arch-pc-windows-msvc"})
        if ($matched.Count -eq 1) { $exe = $matched[0].FullName }
        elseif ($candidates.Count -eq 1) { $exe = $candidates[0].FullName }
    }
}
# Launchers use Windows PowerShell 5.1 (.NET Framework), which lacks IsPathFullyQualified.
# Require an absolute drive or UNC path; IsPathRooted alone accepts C:relative and \relative.
if (-not $exe -or $exe -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+[\\/])' -or [IO.Path]::GetExtension($exe) -ne '.exe' -or
    -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw 'Standalone Codex CLI not found. Install with npm install -g @openai/codex; open a new terminal and run the login script again.'
}
$exe = (Resolve-Path -LiteralPath $exe).Path
$codexHome = (New-Item -ItemType Directory -Path (Join-Path $root 'backend\data\codex-anna-home') -Force).FullName
$codexWorkspace = (New-Item -ItemType Directory -Path (Join-Path $root 'backend\data\codex-anna-workspace') -Force).FullName
if (Get-ChildItem -LiteralPath $codexWorkspace -Force | Select-Object -First 1) { throw 'Anna Codex workspace must remain empty.' }
if ($Login) {
    # Separate local auth/session state; never copy or expose the user's main login token.
    Get-ChildItem Env: | Where-Object { $_.Name -match '^(CODEX_|OPENAI_|CHATGPT_)' } | ForEach-Object {
        [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process')
    }
    $env:CODEX_HOME = $codexHome
    Push-Location -LiteralPath $codexWorkspace
    try {
        & $exe -c 'cli_auth_credentials_store="file"' -c 'forced_login_method="chatgpt"' login
        if ($LASTEXITCODE -ne 0) { throw 'Codex login failed.' }
        & $exe -c 'cli_auth_credentials_store="file"' -c 'forced_login_method="chatgpt"' login status
        if ($LASTEXITCODE -ne 0) { throw 'Codex login not confirmed.' }
    } finally { Pop-Location }
    Write-Host 'Anna Codex login complete. No model request was made.'
} else {
    $env:VirtualOffice__Codex__Enabled = 'true'
    $env:VirtualOffice__Codex__Executable = $exe
    $env:VirtualOffice__Codex__Home = $codexHome
    $env:VirtualOffice__Codex__WorkingDirectory = $codexWorkspace
    Write-Host 'Codex CLI configured for manual Anna runs only. Login via Login-Anna-Codex.cmd before running.'
}
