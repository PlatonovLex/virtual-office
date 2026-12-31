param([ValidateRange(1024,65535)][int]$Port = 15232, [string]$ApiDll)

# Offline synthetic native providers + disposable SQLite only. Never point at
# the user's production database or installed Claude Code / Codex executable.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses the production office port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$base = "http://127.0.0.1:$Port"
$run = Join-Path $PSScriptRoot ('.runs\token-usage-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run | Out-Null
$scratch = (New-Item -ItemType Directory -Path (Join-Path $run 'claude-cwd')).FullName
$codexCwd = (New-Item -ItemType Directory -Path (Join-Path $run 'codex-cwd')).FullName
$codexHome = (New-Item -ItemType Directory -Path (Join-Path $run 'codex-home')).FullName
$db = Join-Path $run 'office.db'
$smoke = Join-Path $PSScriptRoot 'token-usage-smoke.mjs'

function Assert-FreePort {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $t = $client.ConnectAsync('127.0.0.1',$Port)
        if ($t.Wait(500) -and $client.Connected) { throw "QA port $Port is occupied; no process stopped." }
    } catch [AggregateException] {
        if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}
function Build-Isolated([string]$project,[string]$artifacts) {
    & $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Offline restore failed: $project" }
    & $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Isolated build failed: $project" }
}
Assert-FreePort
if (-not $ApiDll) {
    $apiArtifacts = Join-Path $run 'api-artifacts'
    Build-Isolated (Join-Path $root 'backend\VirtualOffice.Api.csproj') $apiArtifacts
    $dlls = @(Get-ChildItem -LiteralPath (Join-Path $apiArtifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
    if ($dlls.Count -ne 1) { throw 'Expected exactly one newly built API DLL.' }
    $ApiDll = $dlls[0].FullName
} else {
    $ApiDll = (Resolve-Path -LiteralPath $ApiDll).Path
    $runsRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.runs')) + [IO.Path]::DirectorySeparatorChar
    if ([IO.Path]::GetFileName($ApiDll) -ne 'VirtualOffice.Api.dll' -or
        -not $ApiDll.StartsWith($runsRoot,[StringComparison]::OrdinalIgnoreCase)) { throw 'API must be built under disposable qa/.runs.' }
}
$fakeArtifacts = Join-Path $run 'fake-artifacts'
Build-Isolated (Join-Path $PSScriptRoot 'FakeClaudeCli\FakeClaudeCli.csproj') $fakeArtifacts
$fakeExes = @(Get-ChildItem -LiteralPath (Join-Path $fakeArtifacts 'bin') -Recurse -File -Filter 'claude.exe')
if ($fakeExes.Count -ne 1) { throw 'Expected exactly one fresh synthetic CLI fixture.' }
$fake = $fakeExes[0].FullName
$claudeLog = Join-Path $fakeExes[0].DirectoryName 'fixture-log.ndjson'
$codexLog = Join-Path $fakeExes[0].DirectoryName 'codex-fixture.ndjson'
$saved = @{}
function Set-TestEnv([string]$name,[AllowNull()]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name,'Process') }
    if ($null -eq $value) { Remove-Item -LiteralPath ("Env:" + $name) -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($name,[string]$value,'Process') }
}
foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    if ([string]$key -match '^(?i:VirtualOffice__)') {
        Set-TestEnv ([string]$key) $null
    }
}
Set-TestEnv 'ASPNETCORE_URLS' $base
Set-TestEnv 'VirtualOffice__DbPath' $db
Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnv 'VirtualOffice__Engineering__Enabled' 'false'
Set-TestEnv 'VirtualOffice__Claude__Executable' $fake
Set-TestEnv 'VirtualOffice__Claude__WorkingDirectory' $scratch
Set-TestEnv 'VirtualOffice__Codex__Executable' $fake
Set-TestEnv 'VirtualOffice__Codex__WorkingDirectory' $codexCwd
Set-TestEnv 'VirtualOffice__Codex__Home' $codexHome
Set-TestEnv 'VirtualOffice__Claude__Enabled' 'true'
Set-TestEnv 'VirtualOffice__Codex__Enabled' 'true'
$server = $null

function Start-Office([string]$phase) {
    Assert-FreePort
    Set-TestEnv 'VirtualOffice__DbPath' $db
    $opts = @{
        FilePath=$dotnet
        ArgumentList=('"' + $ApiDll + '"')
        WorkingDirectory=(Join-Path $root 'backend')
        WindowStyle='Hidden'
        PassThru=$true
        RedirectStandardOutput=(Join-Path $run "$phase.stdout.log")
        RedirectStandardError=(Join-Path $run "$phase.stderr.log")
    }
    $script:server = Start-Process @opts
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "QA API exited $($script:server.ExitCode); inspect $run." }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1 -ErrorAction Stop
            if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id -and $health.build -eq 'V8.27') { return }
        } catch {}
        Start-Sleep -Milliseconds 120
    } while ((Get-Date) -lt $deadline)
    throw 'QA API identity/version or health not verified.'
}
function Stop-Office {
    if ($null -ne $script:server) {
        $script:server.Refresh()
        if (-not $script:server.HasExited) {
            Stop-Process -Id $script:server.Id -Force
            $script:server.WaitForExit()
        }
        $script:server.Dispose(); $script:server = $null
    }
}
function Stop-OwnedFake {
    foreach ($log in @($claudeLog,$codexLog)) {
        if (-not (Test-Path -LiteralPath $log)) { continue }
        foreach ($entry in @(Get-Content -LiteralPath $log | ForEach-Object { try { $_ | ConvertFrom-Json } catch {} })) {
            if ($null -eq $entry.pid) { continue }
            $proc = Get-Process -Id $entry.pid -ErrorAction SilentlyContinue
            if ($proc -and $proc.Path -and $proc.Path.Equals($fake,[StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $proc.Id -Force
                $proc.WaitForExit()
            }
        }
    }
}
function Run-Phase([string]$phase) {
    $pidArg = if ($null -ne $script:server) {[string]$script:server.Id} else {'offline'}
    & $node $smoke $base $phase $db $claudeLog $codexLog $pidArg
    if ($LASTEXITCODE -ne 0) { throw "Token usage QA phase $phase failed; artifacts $run." }
}

try {
    Start-Office 'setup'
    Run-Phase 'setup'
    Stop-Office
    Run-Phase 'downgrade-v9'
    Start-Office 'live-fixture'
    Run-Phase 'live-fixture'
    Stop-Office
    Run-Phase 'seed-boundaries'
    Start-Office 'restart'
    Run-Phase 'restart'
    Stop-Office
    $overflowDir = (New-Item -ItemType Directory -Path (Join-Path $run 'overflow')).FullName
    $db = Join-Path $overflowDir 'office.db'
    Start-Office 'overflow-setup'
    Run-Phase 'overflow-setup'
    Stop-Office
    Run-Phase 'overflow-seed'
    Start-Office 'overflow'
    Run-Phase 'overflow'
    Stop-Office
    Write-Output "PASS V8.27 token usage isolation, migration and restart. No real model calls. Evidence: $run"
} finally {
    Stop-Office
    Stop-OwnedFake
    foreach ($name in $saved.Keys) {
        if ($null -eq $saved[$name]) { Remove-Item -LiteralPath ("Env:" + $name) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name,$saved[$name],'Process') }
    }
    Write-Output "QA evidence retained: $run"
}
