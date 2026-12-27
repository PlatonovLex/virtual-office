param([ValidateRange(1024,65535)][int]$Port = 15207)

# V4 local API integration. Only this newly compiled fake executable is configured,
# never a real installed Claude CLI, user database, or production port.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses the user office default port 5187.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$base = "http://127.0.0.1:$Port"
$run = Join-Path $PSScriptRoot ('.runs\claude-v4-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$scratch = (New-Item -ItemType Directory -Path (Join-Path $run 'empty-cli-cwd')).FullName
$db = Join-Path $run 'office.db'
$witness = Join-Path $run 'crash-witness.json'
$apiArtifacts = Join-Path $run 'api-artifacts'
$fakeArtifacts = Join-Path $run 'fake-artifacts'
$smoke = Join-Path $PSScriptRoot 'claude-smoke.mjs'

function Assert-FreePort {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1',$Port)
        if ($connected.Wait(500) -and $client.Connected) { throw "QA port $Port is occupied. Choose a new port." }
    } catch [System.AggregateException] {
        if ($_.Exception.InnerException -isnot [System.Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}
function Build-Isolated([string]$project,[string]$artifacts) {
    & $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Offline restore failed: $project" }
    & $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Isolated build failed: $project" }
}
Assert-FreePort
Build-Isolated (Join-Path $root 'backend\VirtualOffice.Api.csproj') $apiArtifacts
Build-Isolated (Join-Path $PSScriptRoot 'FakeClaudeCli\FakeClaudeCli.csproj') $fakeArtifacts
$dlls = @(Get-ChildItem -LiteralPath (Join-Path $apiArtifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
$fakeExes = @(Get-ChildItem -LiteralPath (Join-Path $fakeArtifacts 'bin') -Recurse -File -Filter 'claude.exe')
if ($dlls.Count -ne 1 -or $fakeExes.Count -ne 1) { throw 'Expected exactly one API DLL and freshly compiled fake claude.exe.' }
$dll = $dlls[0].FullName
$fake = $fakeExes[0].FullName
$fixtureLog = Join-Path $fakeExes[0].DirectoryName 'fixture-log.ndjson'

$saved = @{}
function Set-TestEnv([string]$name,[string]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name,'Process') }
    [Environment]::SetEnvironmentVariable($name,$value,'Process')
}
Set-TestEnv 'ASPNETCORE_URLS' $base
Set-TestEnv 'VirtualOffice__DbPath' $db
Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnv 'VirtualOffice__Claude__Executable' $fake
Set-TestEnv 'VirtualOffice__Claude__WorkingDirectory' $scratch
Set-TestEnv 'VirtualOffice__Claude__Enabled' 'false'
Set-TestEnv 'VirtualOffice__Codex__Enabled' 'false'
Set-TestEnv 'VirtualOffice__Codex__Executable' $fake
Set-TestEnv 'VirtualOffice__Codex__WorkingDirectory' (New-Item -ItemType Directory -Path (Join-Path $run 'codex-cwd')).FullName
Set-TestEnv 'VirtualOffice__Codex__Home' (New-Item -ItemType Directory -Path (Join-Path $run 'codex-home')).FullName
$codexLog=Join-Path $fakeExes[0].DirectoryName 'codex-fixture.ndjson'
$server = $null
$nodeClient = $null
function Start-Office([string]$phase,[bool]$enabled) {
    Assert-FreePort
    Set-TestEnv 'VirtualOffice__Claude__Enabled' $(if($enabled){'true'}else{'false'})
    $script:server = Start-Process -FilePath $dotnet -ArgumentList "`"$dll`"" `
        -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $server.Refresh()
        if ($server.HasExited) { throw "QA API exited $($server.ExitCode); inspect $run." }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok') { return }
        } catch { }
        Start-Sleep -Milliseconds 120
    } while ((Get-Date) -lt $deadline)
    throw 'QA API did not become healthy.'
}
function Stop-Office {
    if ($null -ne $script:server) {
        $script:server.Refresh()
        if (-not $script:server.HasExited) { Stop-Process -Id $script:server.Id -Force; $script:server.WaitForExit() }
        $script:server.Dispose(); $script:server = $null
    }
}
function Stop-OwnedFake {
    if (-not (Test-Path -LiteralPath $fixtureLog)) { return }
    $logs = @(Get-Content -LiteralPath $fixtureLog | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
    foreach ($entry in $logs) {
        if ($null -eq $entry.pid) { continue }
        $proc = Get-Process -Id $entry.pid -ErrorAction SilentlyContinue
        # PID reuse cannot affect an unrelated process: match exact newly built executable.
        if ($proc -and $proc.Path -and $proc.Path.Equals($fake,[StringComparison]::OrdinalIgnoreCase)) {
            Stop-Process -Id $proc.Id -Force; $proc.WaitForExit()
        }
    }
}
function Run-Phase([string]$phase) {
    & $node $smoke --base $base --phase $phase --log $fixtureLog --witness $witness --scratch $scratch
    if ($LASTEXITCODE -ne 0) { throw "V4 Claude QA phase $phase failed." }
}

try {
    Start-Office 'disabled' $false
    Run-Phase 'disabled'
    Stop-Office

    Start-Office 'enabled' $true
    # Keep the real live step request open during a forced API termination. The
    # Node client creates a witness while the fake CLI is demonstrably in flight.
    $clientOut = Join-Path $run 'enabled-client.stdout.log'
    $clientErr = Join-Path $run 'enabled-client.stderr.log'
    $clientArgs = @("`"$smoke`"",'--base',$base,'--phase','enabled-crash','--log',"`"$fixtureLog`"",'--witness',"`"$witness`"",'--scratch',"`"$scratch`"")
    $nodeClient = Start-Process -FilePath $node -ArgumentList $clientArgs -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $clientOut -RedirectStandardError $clientErr
    $deadline = (Get-Date).AddSeconds(100)
    while (-not (Test-Path -LiteralPath $witness)) {
        $nodeClient.Refresh()
        if ($nodeClient.HasExited) { Get-Content $clientOut,$clientErr; throw "Enabled QA client exited $($nodeClient.ExitCode) before crash witness." }
        if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for Claude crash witness.' }
        Start-Sleep -Milliseconds 50
    }
    Stop-Office
    Stop-OwnedFake
    if (-not $nodeClient.WaitForExit(8000)) { throw 'Isolated client did not observe API disconnect.' }
    Get-Content $clientOut,$clientErr
    if ($nodeClient.ExitCode -ne 0) { throw "Enabled/crash test client failed ($($nodeClient.ExitCode))." }
    $nodeClient.Dispose(); $nodeClient = $null

    Start-Office 'restart-disabled' $false
    Run-Phase 'restart-disabled'
    Stop-Office
    Start-Office 'restart-enabled' $true
    Run-Phase 'restart-enabled'
    & $node (Join-Path $PSScriptRoot 'consultation-smoke.mjs') $base
    if ($LASTEXITCODE -ne 0) { throw 'Consultation QA failed.' }
    Stop-Office
    Start-Office 'consultations-restart' $true
    & $node (Join-Path $PSScriptRoot 'consultation-smoke.mjs') $base 'verify'
    if ($LASTEXITCODE -ne 0) { throw 'Consultation persistence QA failed.' }
    Stop-Office
    Set-TestEnv 'VirtualOffice__Codex__Enabled' 'true'
    Start-Office 'codex-first' $true
    & $node (Join-Path $PSScriptRoot 'codex-smoke.mjs') $base $codexLog $fixtureLog 'first'
    if ($LASTEXITCODE -ne 0) { throw 'Codex QA failed.' }
    Stop-Office
    Start-Office 'codex-resume' $true
    & $node (Join-Path $PSScriptRoot 'codex-smoke.mjs') $base $codexLog $fixtureLog 'resume'
    if ($LASTEXITCODE -ne 0) { throw 'Codex resume QA failed.' }
    & $node (Join-Path $PSScriptRoot 'owner-chat-smoke.mjs') $base $codexLog $fixtureLog 'first'
    if ($LASTEXITCODE -ne 0) { throw 'Owner chat QA failed.' }
    Stop-Office
    Start-Office 'chat-restart' $true
    & $node (Join-Path $PSScriptRoot 'owner-chat-smoke.mjs') $base $codexLog $fixtureLog 'verify'
    if ($LASTEXITCODE -ne 0) { throw 'Owner chat persistence QA failed.' }
    Write-Output "PASS V7 isolated provider fixture integration, forced crash and restart. Artifacts: $run"
} finally {
    Stop-Office
    Stop-OwnedFake
    if ($null -ne $nodeClient) {
        $nodeClient.Refresh(); if (-not $nodeClient.HasExited) { Stop-Process -Id $nodeClient.Id -Force; $nodeClient.WaitForExit() }
        $nodeClient.Dispose()
    }
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name],'Process') }
    Write-Output "QA artifacts retained for diagnosis: $run"
}
