param(
    [ValidateRange(1024,65535)][int]$Port = 15187,
    [switch]$BootstrapOnly,
    [string]$MigrationSource,
    [string]$MigrationWitness
)

# Windows PowerShell / pwsh. No Docker, no existing office data.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses the user office default port 5187.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$sdkList = & $dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or -not ($sdkList | Where-Object { $_ -match '^10\.' })) {
    throw '.NET 10 SDK is required. No application tests have been executed.'
}
& node --version
if ($LASTEXITCODE -ne 0) { throw 'Node.js 20+ is required.' }

$base = "http://127.0.0.1:$Port"
$run = Join-Path $PSScriptRoot ('.runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$db = Join-Path $run 'office.db'
$witness = Join-Path $run 'witness.json'
$contextWitness = Join-Path $run 'context-witness.json'
$queueWitness = Join-Path $run 'queue-witness.json'
$artifacts = Join-Path $run 'artifacts'
$smoke = Join-Path $PSScriptRoot 'smoke.mjs'
$contextSmoke = Join-Path $PSScriptRoot 'context-smoke.mjs'
$queueSmoke = Join-Path $PSScriptRoot 'queue-smoke.mjs'
$frontendHttp = Join-Path $PSScriptRoot 'frontend-http.mjs'
$project = Join-Path $root 'backend\VirtualOffice.Api.csproj'

# A migration source must be an existing disposable QA artifact, never a user DB.
if ([bool]$MigrationSource -ne [bool]$MigrationWitness) { throw 'MigrationSource and MigrationWitness must be supplied together.' }
if ($MigrationSource) {
    $qaRuns = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.runs')) + [IO.Path]::DirectorySeparatorChar
    $MigrationSource = (Resolve-Path -LiteralPath $MigrationSource).Path
    $MigrationWitness = (Resolve-Path -LiteralPath $MigrationWitness).Path
    foreach ($source in @($MigrationSource, $MigrationWitness)) {
        if (-not $source.StartsWith($qaRuns, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Migration test only permits source files inside qa/.runs.'
        }
    }
    # SQLite online backup API makes a consistent copy, including committed WAL data.
    & python -c 'import sqlite3,sys; from pathlib import Path; source=sqlite3.connect(Path(sys.argv[1]).resolve().as_uri()+"?mode=ro",uri=True); target=sqlite3.connect(sys.argv[2]); source.backup(target); target.close(); source.close()' $MigrationSource $db
    if ($LASTEXITCODE -ne 0) { throw 'Cannot copy migration test database.' }
}

function Assert-FreePort {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1', $Port)
        if ($connected.Wait(500) -and $client.Connected) {
            throw "Port $Port is occupied. Select a different test port."
        }
    } catch [System.AggregateException] {
        # A refused TCP connection is expected when the port is not bound.
        if ($_.Exception.InnerException -isnot [System.Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}

Assert-FreePort
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed; integration checks not executed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed; integration checks not executed.' }
$dlls = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
if ($dlls.Count -ne 1) { throw "Expected one built API binary; found $($dlls.Count)." }
$dll = $dlls[0].FullName
$savedUrl = $env:ASPNETCORE_URLS
$savedDb = $env:VirtualOffice__DbPath
$savedFrontend = $env:VirtualOffice__FrontendPath
$savedClaude = $env:VirtualOffice__Claude__Enabled
$env:ASPNETCORE_URLS = $base
$env:VirtualOffice__DbPath = $db
$env:VirtualOffice__FrontendPath = Join-Path $root 'frontend'
$env:VirtualOffice__Claude__Enabled = 'false'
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
        if ($server.HasExited) { throw "Server exited $($server.ExitCode). Inspect $run logs." }
        try {
            $response = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($response.status -eq 'ok' -and $response.mode -eq 'demo') { return }
        } catch { }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Server did not become healthy. Inspect $run logs."
}

function Stop-Office {
    if ($null -ne $script:server) {
        $script:server.Refresh()
        if (-not $script:server.HasExited) {
            # Intentionally abrupt termination to exercise durable recovery.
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
    if ($LASTEXITCODE -ne 0) { throw 'Backend frontend asset delivery failed.' }
    if ($MigrationSource) {
        & node $smoke --base $base --verify-restart $MigrationWitness
        if ($LASTEXITCODE -ne 0) { throw 'Migration did not preserve V1 data.' }
        Write-Output 'PASS migration preserved original V1 tasks, messages, event IDs and agent bindings.'
    }
    & node $smoke --base $base --write
    if ($LASTEXITCODE -ne 0) { throw 'Initial smoke checks failed.' }
    if (-not $BootstrapOnly) {
        & node $contextSmoke --base $base --write --capture $contextWitness
        if ($LASTEXITCODE -ne 0) { throw 'Context mutation checks failed.' }
        & node $queueSmoke --base $base --write --capture $queueWitness
        if ($LASTEXITCODE -ne 0) { throw 'Work queue mutation checks failed.' }
    }
    & node $smoke --base $base --capture-state $witness
    if ($LASTEXITCODE -ne 0) { throw 'Could not capture restart witness.' }
    if (-not (Test-Path -LiteralPath $db)) { throw 'SQLite file was not created.' }
    Stop-Office
    Start-Office 'restart'
    & node $frontendHttp $base
    if ($LASTEXITCODE -ne 0) { throw 'Backend frontend asset delivery failed after restart.' }
    & node $smoke --base $base --verify-restart $witness
    if ($LASTEXITCODE -ne 0) { throw 'Restart checks failed.' }
    if (-not $BootstrapOnly) {
        & node $contextSmoke --base $base --verify-restart $contextWitness
        if ($LASTEXITCODE -ne 0) { throw 'Context restart checks failed.' }
        & node $queueSmoke --base $base --verify-restart $queueWitness
        if ($LASTEXITCODE -ne 0) { throw 'Work queue restart checks failed.' }
    }
    Write-Output "PASS isolated startup, mutation and restart smoke checks. Logs/DB/witness: $run"
} finally {
    Stop-Office
    $env:ASPNETCORE_URLS = $savedUrl
    $env:VirtualOffice__DbPath = $savedDb
    $env:VirtualOffice__FrontendPath = $savedFrontend
    $env:VirtualOffice__Claude__Enabled = $savedClaude
    Write-Output "Test artifacts retained for diagnosis: $run"
}
