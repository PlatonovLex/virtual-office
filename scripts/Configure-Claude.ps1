# Use the installed native CLI (never invoke a user-supplied shell command).
param([switch]$Sam, [switch]$Login)
$ErrorActionPreference = 'Stop'
if ($Login -and -not $Sam) { throw 'This separate login launcher is only for Sam. Steve keeps his established Claude login.' }
if ($Sam) { $env:VirtualOffice__SamClaude__Enabled = 'false' }
$native = Get-Command claude.exe -ErrorAction SilentlyContinue | Select-Object -First 1
$claudeExe = if ($native) { $native.Source } else { $null }
if (-not $claudeExe) {
    $shim = Get-Command claude.cmd -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($shim) { $claudeExe = Join-Path (Split-Path -Parent $shim.Source) 'node_modules\@anthropic-ai\claude-code\bin\claude.exe' }
}
if (-not $claudeExe -or -not (Test-Path -LiteralPath $claudeExe -PathType Leaf)) { throw 'Claude Code native executable not found. Install/sign in to Claude Code first.' }
$claudeExe = (Resolve-Path -LiteralPath $claudeExe).Path
if ($Sam) {
    . (Join-Path $PSScriptRoot 'Configure-RuntimePaths.ps1')
    $dataDir = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\backend')).Path 'data'
    $samConfig = New-OfficeRuntimeDirectory (Join-Path $dataDir 'claude-sam-config')
    $samWorkspace = New-OfficeRuntimeDirectory (Join-Path $dataDir 'claude-sam-workspace') -Empty
    $hasLoginFile = Test-OfficeCredentialFile $samConfig '.credentials.json'
    if ($Login) {
        # No account-state copying. Explicit user interaction for separate native authorization.
        Get-ChildItem Env: | Where-Object { $_.Name -match '^(ANTHROPIC_|CLAUDE_CODE_|CLAUDE_CONFIG_DIR$|CLAUDECODE$)' } | ForEach-Object {
            [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process')
        }
        $env:CLAUDE_CONFIG_DIR = $samConfig
        Push-Location -LiteralPath $samWorkspace
        try {
            & $claudeExe auth login
            if ($LASTEXITCODE -ne 0) { throw 'Sam Claude login failed.' }
        } finally { Pop-Location }
        if (-not (Test-OfficeCredentialFile $samConfig '.credentials.json')) {
            throw 'A separate Claude credential file was not found. Sam remains disabled; do not copy existing auth.'
        }
        Write-Host 'Sam Claude login file present. No model request was made. The office will recognize this slot at its next startup.'
    } else {
        $env:VirtualOffice__SamClaude__Executable = $claudeExe
        $env:VirtualOffice__SamClaude__ConfigDirectory = $samConfig
        $env:VirtualOffice__SamClaude__WorkingDirectory = $samWorkspace
        if ($hasLoginFile) {
            $env:VirtualOffice__SamClaude__Enabled = 'true'
            Write-Host 'Sam Claude slot configured; native login validity remains unverified.'
        } else {
            Write-Host 'Sam Claude slot unavailable until separate login (Login-Sam-Claude.cmd). Steve is unchanged.'
        }
    }
    return
}
$working = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\backend')).Path 'data\claude-steve-workspace'
New-Item -ItemType Directory -Path $working -Force | Out-Null
if (Get-ChildItem -LiteralPath $working -Force | Select-Object -First 1) { throw 'Claude Code workspace must remain empty. Do not put project files here.' }
$env:VirtualOffice__Claude__Enabled = 'true'
$env:VirtualOffice__Claude__Executable = $claudeExe
$env:VirtualOffice__Claude__WorkingDirectory = (Resolve-Path -LiteralPath $working).Path
