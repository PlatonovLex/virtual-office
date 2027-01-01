param(
    [ValidateRange(1024,65535)][int]$Port = 15239,
    [switch]$SeedPreparedFixtures,
    [switch]$Review
)
# V8.9 isolated API acceptance. Default mode exercises native provisioning, then document
# proposal/apply. Explicit fixture mode tests document integration with independent synthetic
# native Git repositories and offline ready-row fixtures (does NOT prove clone provisioning).
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$git = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$run = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('.runs\victor-doc-' + [guid]::NewGuid().ToString('N')))).FullName
$base = "http://127.0.0.1:$Port"
$source = (New-Item -ItemType Directory -Path (Join-Path $run 'source')).FullName
$cwd = (New-Item -ItemType Directory -Path (Join-Path $run 'victor-cwd')).FullName
$homeDir = (New-Item -ItemType Directory -Path (Join-Path $run 'victor-home')).FullName
$server = $null
$saved = @{}
function Set-TestEnv([string]$name, [AllowNull()]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name,'Process') }
    [Environment]::SetEnvironmentVariable($name,$value,'Process')
}
function Assert-FreePort {
    $client = [Net.Sockets.TcpClient]::new()
    try { if ($client.ConnectAsync('127.0.0.1',$Port).Wait(400) -and $client.Connected) { throw 'QA port occupied; no process stopped.' } }
    catch [AggregateException] { if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw } }
    finally { $client.Dispose() }
}
function Build-Isolated([string]$project,[string]$out) {
    & $dotnet restore $project --artifacts-path $out --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $project" }
    & $dotnet build $project --artifacts-path $out --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
function Start-Office([string]$phase) {
    Assert-FreePort
    $script:server = Start-Process -FilePath $dotnet -ArgumentList ('"' + $api[0].FullName + '"') -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "QA API exited: see $run" }
        try { $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1; if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id -and $health.build -eq 'V8.31') { return } } catch {}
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
function Invoke-Phase([string]$phase, [switch]$Offline) {
    $pidArgument = '0'
    if (-not $Offline) { $pidArgument = [string]$script:server.Id }
    elseif ($null -ne $script:server) { throw 'Offline fixture operation requires isolated API stopped.' }
    $seedMode = if ($SeedPreparedFixtures) { 'seeded' } else { 'native' }
    $reviewMode = if ($Review) { 'review' } else { 'no-review' }
    & $node (Join-Path $PSScriptRoot 'victor-document-smoke.mjs') $base $phase $run $codexLog $git $pidArgument $seedMode $reviewMode
    if ($LASTEXITCODE -ne 0) { throw "Victor document QA $phase failed or blocked: $run" }
}
try {
    Assert-FreePort
    Build-Isolated (Join-Path $root 'backend\VirtualOffice.Api.csproj') (Join-Path $run 'api-artifacts')
    Build-Isolated (Join-Path $PSScriptRoot 'FakeClaudeCli\FakeClaudeCli.csproj') (Join-Path $run 'fake-artifacts')
    $api = @(Get-ChildItem -LiteralPath (Join-Path $run 'api-artifacts\bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
    $fake = @(Get-ChildItem -LiteralPath (Join-Path $run 'fake-artifacts\bin') -Recurse -File -Filter 'claude.exe')
    if ($api.Count -ne 1 -or $fake.Count -ne 1) { throw 'Unexpected build artifacts.' }
    $codexLog = Join-Path $fake[0].DirectoryName 'codex-fixture.ndjson'
    foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
        if ([string]$key -match '^(?i:VirtualOffice__|GIT_)') { Set-TestEnv ([string]$key) $null }
    }
    Set-TestEnv 'ASPNETCORE_URLS' $base
    Set-TestEnv 'VirtualOffice__DbPath' (Join-Path $run 'office.db')
    Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
    foreach ($slot in @('Claude','Codex','KittyCodex','SamClaude')) { Set-TestEnv "VirtualOffice__${slot}__Enabled" 'false' }
    Set-TestEnv 'VirtualOffice__VictorCodex__Enabled' 'true'
    Set-TestEnv 'VirtualOffice__VictorCodex__Executable' $fake[0].FullName
    Set-TestEnv 'VirtualOffice__VictorCodex__WorkingDirectory' $cwd
    Set-TestEnv 'VirtualOffice__VictorCodex__Home' $homeDir
    [IO.File]::WriteAllText((Join-Path $homeDir 'auth.json'),'{}')
    if ($Review) {
        $steveCwd = (New-Item -ItemType Directory -Path (Join-Path $run 'steve-cwd')).FullName
        Set-TestEnv 'VirtualOffice__Claude__Enabled' 'true'
        Set-TestEnv 'VirtualOffice__Claude__Executable' $fake[0].FullName
        Set-TestEnv 'VirtualOffice__Claude__WorkingDirectory' $steveCwd
        Set-TestEnv 'VirtualOffice__Engineering__AllowDocumentReview' 'true'
    }
    Set-TestEnv 'VirtualOffice__Engineering__Enabled' 'true'
    Set-TestEnv 'VirtualOffice__Engineering__AllowWorkspaceCreation' 'true'
    Set-TestEnv 'VirtualOffice__Engineering__AllowDocumentEngineering' 'false'
    Set-TestEnv 'VirtualOffice__Engineering__GitExecutable' $git
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__Id' 'virtual-office'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__Name' 'Disposable document QA'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__RepositoryPath' $source
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__RemoteUrl' 'git@github.com:PlatonovLex/virtual-office.git'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__BaseBranch' 'main'
    Set-TestEnv 'GIT_CONFIG_NOSYSTEM' '1'
    Set-TestEnv 'GIT_CONFIG_GLOBAL' 'NUL'
    Set-TestEnv 'GIT_TERMINAL_PROMPT' '0'
    Set-TestEnv 'GIT_OPTIONAL_LOCKS' '0'
    Set-TestEnv 'GIT_ALLOW_PROTOCOL' 'file'
    Set-TestEnv 'GIT_AUTHOR_DATE' '2026-01-01T00:00:00Z'
    Set-TestEnv 'GIT_COMMITTER_DATE' '2026-01-01T00:00:00Z'
    Invoke-Phase 'source' -Offline
    Start-Office 'disabled'; Invoke-Phase 'disabled'; Stop-Office
    Set-TestEnv 'VirtualOffice__Engineering__AllowDocumentEngineering' 'true'
    Start-Office 'tasks'; Invoke-Phase 'tasks'; Stop-Office
    if ($SeedPreparedFixtures) { Invoke-Phase 'seed-ready' -Offline }
    Start-Office 'propose-apply'; Invoke-Phase 'propose-apply'; Stop-Office
    Start-Office 'restart'; Invoke-Phase 'restart'; Stop-Office
    if ($Review) {
        Start-Office 'review'; Invoke-Phase 'review'; Stop-Office
        Start-Office 'review-restart'; Invoke-Phase 'review-restart'; Stop-Office
    }
    if ($SeedPreparedFixtures) { Write-Warning 'PASS V8.9 document API with offline seeded independent native Git repositories; native workspace clone provisioning NOT tested.' }
    else { Write-Output 'PASS V8.9 native provisioning, document proposal/explicit apply, restart, rejection and accounting.' }
} finally {
    Stop-Office
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
    Write-Output "Victor document QA evidence: $run"
}
