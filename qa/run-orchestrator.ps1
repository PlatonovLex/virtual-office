param(
    [ValidateRange(1024,65535)][int]$Port = 15197,
    [string]$MigrationSource,
    [ValidateSet('2','3','4','5','6')][string]$MigrationSourceVersion = '2',
    [ValidateSet('3','4')][string]$MigrationTargetVersion = '4'
)

# Isolated QA only; do not point at user data or the normal 5187 office.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses the user office default port 5187.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$sdkList = & $dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or -not ($sdkList | Where-Object {$_ -match '^10\.'})) { throw '.NET 10 SDK is required.' }
$base = "http://127.0.0.1:$Port"
$qaRuns = Join-Path $PSScriptRoot '.runs'
$run = Join-Path $qaRuns ('runtime-v3-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$db = Join-Path $run 'office.db'
$witness = Join-Path $run 'runtime-witness.json'
$migrationWitness = Join-Path $run "v$MigrationSourceVersion-storage-witness.json"
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'backend\VirtualOffice.Api.csproj'
$runtimeSmoke = Join-Path $PSScriptRoot 'runtime-smoke.mjs'
$migrationCheck = Join-Path $PSScriptRoot 'verify-v2-migration.py'
$frontendHttp = Join-Path $PSScriptRoot 'frontend-http.mjs'

if ($MigrationSource) {
    $source = (Resolve-Path -LiteralPath $MigrationSource).Path
    $allowed = [IO.Path]::GetFullPath($qaRuns) + [IO.Path]::DirectorySeparatorChar
    if (-not $source.StartsWith($allowed,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Migration tests accept existing disposable qa/.runs databases only.'
    }
    & python -c 'import sqlite3,sys; from pathlib import Path; source=sqlite3.connect(Path(sys.argv[1]).resolve().as_uri()+"?mode=ro",uri=True); target=sqlite3.connect(sys.argv[2]); source.backup(target); target.close(); source.close()' $source $db
    if ($LASTEXITCODE -ne 0) { throw 'Could not make disposable V2 database copy.' }
    & python $migrationCheck snapshot $db $migrationWitness --source-version $MigrationSourceVersion --target-version $MigrationTargetVersion
    if ($LASTEXITCODE -ne 0) { throw 'Migration witness failed before backend start.' }
}

function Assert-FreePort {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1',$Port)
        if ($connected.Wait(500) -and $client.Connected) { throw "QA port $Port is occupied. Choose a new port." }
    } catch [System.AggregateException] {
        if ($_.Exception.InnerException -isnot [System.Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}

Assert-FreePort
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Isolated build failed.' }
$dlls = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
if ($dlls.Count -ne 1) { throw "Expected one API assembly, found $($dlls.Count)." }
$dll = $dlls[0].FullName

$saved = @{}
function Set-TestEnv([string]$name,[string]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name,'Process') }
    [Environment]::SetEnvironmentVariable($name,$value,'Process')
}
Set-TestEnv 'ASPNETCORE_URLS' $base
Set-TestEnv 'VirtualOffice__DbPath' $db
Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnv 'VirtualOffice__Claude__Enabled' 'false'

$server = $null
function Start-Office([string]$phase) {
    Assert-FreePort
    $script:server = Start-Process -FilePath $dotnet `
        -ArgumentList "`"$dll`"" -WorkingDirectory (Join-Path $root 'backend') `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") `
        -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $server.Refresh()
        if ($server.HasExited) { throw "QA API exited $($server.ExitCode); inspect $run" }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok' -and $health.mode -eq 'demo') { return }
        } catch { }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $deadline)
    throw "QA API did not become healthy. Inspect $run"
}

function Stop-Office {
    if ($null -ne $script:server) {
        $script:server.Refresh()
        if (-not $script:server.HasExited) {
            # Stop only this exact disposable process. Forced termination is deliberate.
            Stop-Process -Id $script:server.Id -Force
            $script:server.WaitForExit()
        }
        $script:server.Dispose()
        $script:server = $null
    }
}

try {
    Start-Office 'initial'
    & node $frontendHttp $base
    if ($LASTEXITCODE -ne 0) { throw 'Frontend HTTP asset delivery failed.' }
    if ($MigrationSource) {
        & node $runtimeSmoke --base $base
        if ($LASTEXITCODE -ne 0) { throw 'Migrated runtime read-only startup check failed.' }
        & python $migrationCheck verify $db $migrationWitness --source-version $MigrationSourceVersion --target-version $MigrationTargetVersion
        if ($LASTEXITCODE -ne 0) { throw 'Schema migration witness verification failed.' }
        Write-Output "PASS V$MigrationSourceVersion to V$MigrationTargetVersion isolated migration. Artifacts: $run"
    } else {
        & node $runtimeSmoke --base $base --write --capture $witness
        if ($LASTEXITCODE -ne 0) { throw 'Initial runtime integration checks failed.' }
        # The test captures an in-flight run immediately before process termination.
        Stop-Office
        Start-Office 'restart'
        & node $frontendHttp $base
        if ($LASTEXITCODE -ne 0) { throw 'Frontend HTTP delivery failed after restart.' }
        & node $runtimeSmoke --base $base --verify-restart $witness
        if ($LASTEXITCODE -ne 0) { throw 'Runtime crash recovery failed.' }
        Write-Output "PASS DEMO runtime integration and forced restart. Artifacts: $run"
    }
} finally {
    Stop-Office
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name],'Process') }
    Write-Output "QA artifacts retained for diagnosis: $run"
}
