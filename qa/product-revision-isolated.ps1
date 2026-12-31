param([ValidateRange(1024,65535)][int]$Port = 15243)
# V8.26: disposable four-role native protocol fixture; never a live provider or working database.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$base = "http://127.0.0.1:$Port"
$run = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('.runs\product-revision-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)))).FullName
$db = Join-Path $run 'office.db'
$dirs = @{}
foreach ($name in @('steve-cwd','anna-cwd','anna-home','kitty-cwd','kitty-home','sam-cwd','sam-config')) {
    $dirs[$name] = (New-Item -ItemType Directory -Path (Join-Path $run $name)).FullName
}
function Assert-FreePort {
    $socket = [Net.Sockets.TcpClient]::new()
    try {
        $task = $socket.ConnectAsync('127.0.0.1',$Port)
        if ($task.Wait(350) -and $socket.Connected) { throw 'QA port occupied; refusing to stop another process.' }
    } catch [AggregateException] { if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw } }
    finally { $socket.Dispose() }
}
function Build-Isolated([string]$project,[string]$out) {
    & $dotnet restore $project --artifacts-path $out --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $project" }
    & $dotnet build $project --artifacts-path $out --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
Assert-FreePort
Build-Isolated (Join-Path $root 'backend\VirtualOffice.Api.csproj') (Join-Path $run 'api-artifacts')
Build-Isolated (Join-Path $PSScriptRoot 'FakeClaudeCli\FakeClaudeCli.csproj') (Join-Path $run 'fake-artifacts')
$api = @(Get-ChildItem -LiteralPath (Join-Path $run 'api-artifacts\bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
$fake = @(Get-ChildItem -LiteralPath (Join-Path $run 'fake-artifacts\bin') -Recurse -File -Filter 'claude.exe')
if ($api.Count -ne 1 -or $fake.Count -ne 1) { throw 'Unexpected build artifacts.' }
$claudeLog = Join-Path $fake[0].DirectoryName 'fixture-log.ndjson'
$codexLog = Join-Path $fake[0].DirectoryName 'codex-fixture.ndjson'
$saved = @{}
function Set-TestEnv([string]$key,[AllowNull()]$value) {
    if (-not $saved.ContainsKey($key)) { $saved[$key] = [Environment]::GetEnvironmentVariable($key,'Process') }
    [Environment]::SetEnvironmentVariable($key,$value,'Process')
}
foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    if ([string]$key -match '^(?i:VirtualOffice__)') { Set-TestEnv ([string]$key) $null }
}
Set-TestEnv 'ASPNETCORE_URLS' $base
Set-TestEnv 'VirtualOffice__DbPath' $db
Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnv 'VirtualOffice__Engineering__Enabled' 'false'
foreach ($slot in @('Claude','Codex','KittyCodex','SamClaude')) {
    Set-TestEnv "VirtualOffice__${slot}__Enabled" 'true'
    Set-TestEnv "VirtualOffice__${slot}__Executable" $fake[0].FullName
}
Set-TestEnv 'VirtualOffice__Claude__WorkingDirectory' $dirs['steve-cwd']
Set-TestEnv 'VirtualOffice__Codex__WorkingDirectory' $dirs['anna-cwd']
Set-TestEnv 'VirtualOffice__Codex__Home' $dirs['anna-home']
Set-TestEnv 'VirtualOffice__KittyCodex__WorkingDirectory' $dirs['kitty-cwd']
Set-TestEnv 'VirtualOffice__KittyCodex__Home' $dirs['kitty-home']
Set-TestEnv 'VirtualOffice__SamClaude__WorkingDirectory' $dirs['sam-cwd']
Set-TestEnv 'VirtualOffice__SamClaude__ConfigDirectory' $dirs['sam-config']
$server = $null
function Start-Office([string]$phase) {
    Assert-FreePort
    $script:server = Start-Process -FilePath $dotnet -ArgumentList ('"' + $api[0].FullName + '"') -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "QA API exited: see $run" }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1 -ErrorAction Stop
            if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id -and $health.build -eq 'V8.26') { return }
        } catch {}
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $deadline)
    throw 'QA API identity/health not verified.'
}
function Stop-Office {
    if ($null -eq $script:server) { return }
    $script:server.Refresh()
    if (-not $script:server.HasExited) { Stop-Process -Id $script:server.Id -Force; $script:server.WaitForExit() }
    $script:server.Dispose(); $script:server = $null
}
function Run-Phase([string]$phase) {
    & $node (Join-Path $PSScriptRoot 'product-revision-smoke.mjs') $base $phase $run $claudeLog $codexLog ([string]$script:server.Id)
    if ($LASTEXITCODE -ne 0) { throw "Product revision QA $phase failed: $run" }
}
function Stop-OwnedFixtures {
    foreach ($log in @($claudeLog,$codexLog)) {
        if (-not (Test-Path -LiteralPath $log)) { continue }
        foreach ($entry in @(Get-Content -LiteralPath $log | ForEach-Object { try { $_ | ConvertFrom-Json } catch {} })) {
            if ($null -eq $entry.pid) { continue }
            $proc = Get-Process -Id $entry.pid -ErrorAction SilentlyContinue
            if ($proc -and $proc.Path -and $proc.Path.Equals($fake[0].FullName,[StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $proc.Id -Force; $proc.WaitForExit()
            }
        }
    }
}
$client = $null
try {
    # These disposable files are existence-only markers for a freshly compiled fake CLI. They are not credentials.
    [IO.File]::WriteAllText((Join-Path $dirs['kitty-home'] 'auth.json'),'{}')
    [IO.File]::WriteAllText((Join-Path $dirs['sam-config'] '.credentials.json'),'{}')
    Start-Office 'seed'
    Run-Phase 'seed'
    Stop-Office
    # Reproduce the V11 rejected-plan shape while keeping all provider evidence immutable.
    & $node (Join-Path $PSScriptRoot 'product-revision-smoke.mjs') $base 'downgrade' $run $claudeLog $codexLog '0'
    if ($LASTEXITCODE -ne 0) { throw 'Legacy fixture downgrade failed.' }
    Start-Office 'migration'
    Run-Phase 'migration'
    Stop-Office
    Start-Office 'legacy-quota-seed'
    Run-Phase 'legacy-quota-seed'
    Stop-Office
    & $node (Join-Path $PSScriptRoot 'product-revision-smoke.mjs') $base 'downgrade-v12' $run $claudeLog $codexLog '0'
    if ($LASTEXITCODE -ne 0) { throw 'Legacy quota V12 fixture downgrade failed.' }
    Start-Office 'configured'
    Run-Phase 'configured'
    Run-Phase 'pm-legacy-seed'
    Stop-Office
    & $node (Join-Path $PSScriptRoot 'product-revision-smoke.mjs') $base 'pm-downgrade-v13' $run $claudeLog $codexLog '0'
    if ($LASTEXITCODE -ne 0) { throw 'Legacy clipped PM V13 fixture downgrade failed.' }
    Start-Office 'pm-recover'
    Run-Phase 'pm-recover'
    Stop-Office
    Set-TestEnv 'VirtualOffice__Claude__MaxBudgetUsd' 'invalid'
    Set-TestEnv 'VirtualOffice__SamClaude__MaxBudgetUsd' '2.50'
    Start-Office 'invalid-budget'
    Run-Phase 'invalid-budget'
    Stop-Office
    Set-TestEnv 'VirtualOffice__Claude__MaxBudgetUsd' '1.25'
    Start-Office 'overrides'
    Run-Phase 'overrides'
    # Crash the disposable API only after the slow fake Sam process reports it was invoked.
    $witness = Join-Path $run 'product-crash-witness.json'
    $clientArgs = @('"' + (Join-Path $PSScriptRoot 'product-revision-smoke.mjs') + '"',$base,'crash','"' + $run + '"','"' + $claudeLog + '"','"' + $codexLog + '"',[string]$server.Id)
    $client = Start-Process -FilePath $node -ArgumentList $clientArgs -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run 'crash-client.stdout.log') -RedirectStandardError (Join-Path $run 'crash-client.stderr.log')
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path -LiteralPath $witness)) {
        $client.Refresh()
        if ($client.HasExited) { Get-Content -LiteralPath (Join-Path $run 'crash-client.stderr.log'); throw 'Crash test exited before Sam invocation.' }
        if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for synthetic Sam invocation.' }
        Start-Sleep -Milliseconds 40
    }
    Stop-Office
    Stop-OwnedFixtures
    if (-not $client.WaitForExit(10000)) { throw 'Crash client did not observe disconnect.' }
    Get-Content -LiteralPath (Join-Path $run 'crash-client.stdout.log')
    Get-Content -LiteralPath (Join-Path $run 'crash-client.stderr.log')
    $client.Refresh()
    if ($null -ne $client.ExitCode -and $client.ExitCode -ne 0) { throw 'Crash client failed.' }
    if (-not (Test-Path -LiteralPath (Join-Path $run 'revision-crash-disconnected'))) { throw 'Crash disconnect was not verified.' }
    $client.Dispose(); $client = $null
    Start-Office 'restart'
    Run-Phase 'restart'
    Stop-Office
    Write-Output "PASS V8.26 isolated product revision and PM recovery; no actual model or production database. Evidence: $run"
} finally {
    Stop-Office
    Stop-OwnedFixtures
    if ($null -ne $client) { $client.Refresh(); if (-not $client.HasExited) { Stop-Process -Id $client.Id -Force; $client.WaitForExit() }; $client.Dispose() }
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
    Write-Output "Product QA evidence: $run"
}
