param([ValidateRange(1024,65535)][int]$Port = 15250)
# Six fixed runtime slots; all auth files and provider processes are synthetic fixtures.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$base = "http://127.0.0.1:$Port"
$run = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('.runs\foxy-runtime-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)))).FullName
$dirs = @{}
foreach ($name in @('steve-cwd','anna-cwd','anna-home','kitty-cwd','kitty-home','sam-cwd','sam-config','victor-cwd','victor-home','foxy-cwd','foxy-config')) {
    $dirs[$name] = (New-Item -ItemType Directory -Path (Join-Path $run $name)).FullName
}
function Assert-FreePort {
    $socket = [Net.Sockets.TcpClient]::new()
    try { if ($socket.ConnectAsync('127.0.0.1',$Port).Wait(350) -and $socket.Connected) { throw 'QA port occupied; refusing to interfere.' } }
    catch [AggregateException] { if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw } }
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
$codexLog = Join-Path $fake[0].DirectoryName 'fixture-log.ndjson'
$saved = @{}
function Set-TestEnv([string]$key,[AllowNull()]$value) {
    if (-not $saved.ContainsKey($key)) { $saved[$key] = [Environment]::GetEnvironmentVariable($key,'Process') }
    [Environment]::SetEnvironmentVariable($key,$value,'Process')
}
foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    if ([string]$key -match '^(?i:VirtualOffice__)') { Set-TestEnv ([string]$key) $null }
}
Set-TestEnv 'ASPNETCORE_URLS' $base
Set-TestEnv 'VirtualOffice__DbPath' (Join-Path $run 'office.db')
Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnv 'VirtualOffice__Engineering__Enabled' 'false'
foreach ($slot in @('Claude','Codex','KittyCodex','SamClaude','VictorCodex','FoxyClaude')) {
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
Set-TestEnv 'VirtualOffice__VictorCodex__WorkingDirectory' $dirs['victor-cwd']
Set-TestEnv 'VirtualOffice__VictorCodex__Home' $dirs['victor-home']
Set-TestEnv 'VirtualOffice__FoxyClaude__WorkingDirectory' $dirs['foxy-cwd']
Set-TestEnv 'VirtualOffice__FoxyClaude__ConfigDirectory' $dirs['foxy-config']
$server = $null
function Start-Office([string]$phase) {
    Assert-FreePort
    $script:server = Start-Process -FilePath $dotnet -ArgumentList ('"' + $api[0].FullName + '"') -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "QA API exited: see $run" }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id -and $health.build -eq 'V8.29') { return }
        } catch {}
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $deadline)
    throw 'QA API identity/version not verified.'
}
function Stop-Office {
    if ($null -eq $script:server) { return }
    $script:server.Refresh()
    if (-not $script:server.HasExited) { Stop-Process -Id $script:server.Id -Force; $script:server.WaitForExit() }
    $script:server.Dispose(); $script:server = $null
}
function Run-Phase([string]$phase) {
    & $node (Join-Path $PSScriptRoot 'foxy-runtime-smoke.mjs') $base $phase $run $codexLog ([string]$(if ($script:server) { $script:server.Id } else { 0 }))
    if ($LASTEXITCODE -ne 0) { throw "Foxy QA $phase failed: $run" }
}
try {
    [IO.File]::WriteAllText((Join-Path $dirs['kitty-home'] 'auth.json'),'{}')
    [IO.File]::WriteAllText((Join-Path $dirs['sam-config'] '.credentials.json'),'{}')
    [IO.File]::WriteAllText((Join-Path $dirs['victor-home'] 'auth.json'),'{}')
    Start-Office 'missing-auth'; Run-Phase 'missing-auth'; Stop-Office
    Run-Phase 'legacy-role'
    Set-TestEnv 'VirtualOffice__FoxyClaude__ConfigDirectory' $dirs['sam-config']
    Start-Office 'overlap'; Run-Phase 'overlap'; Stop-Office
    Set-TestEnv 'VirtualOffice__FoxyClaude__ConfigDirectory' $dirs['foxy-config']
    [IO.File]::WriteAllText((Join-Path $dirs['foxy-config'] '.credentials.json'),'{}')
    Start-Office 'configured'; Run-Phase 'configured'; Stop-Office
    Start-Office 'restart'; Run-Phase 'restart'; Stop-Office
    Write-Output "PASS V8.29 synthetic Foxy runtime isolation, accounting, restart. Evidence: $run"
} finally {
    Stop-Office
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
    Write-Output "Foxy QA evidence: $run"
}
