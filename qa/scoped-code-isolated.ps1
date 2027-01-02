param([ValidateRange(1024,65535)][int]$Port = 15261)
# Disposable scoped code API QA. Independent Git fixtures + offline prepared rows; native clone provisioning NOT tested.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'QA refuses production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$node = (Get-Command node -ErrorAction Stop).Source
$git = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$run = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('.runs\scoped-code-api-' + [Guid]::NewGuid().ToString('N')))).FullName
$base = "http://127.0.0.1:$Port"
$dirs = @{}
foreach ($name in @('source','victor-cwd','victor-home','foxy-cwd','foxy-config')) { $dirs[$name]=(New-Item -ItemType Directory -Path (Join-Path $run $name)).FullName }
$server=$null
$saved=@{}
function Set-TestEnv([string]$name,[AllowNull()]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process') }
    [Environment]::SetEnvironmentVariable($name,$value,'Process')
}
function Assert-FreePort {
    $socket=[Net.Sockets.TcpClient]::new()
    try { if ($socket.ConnectAsync('127.0.0.1',$Port).Wait(400) -and $socket.Connected) { throw 'QA port occupied; refusing to interfere.' } }
    catch [AggregateException] { if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw } }
    finally { $socket.Dispose() }
}
function Build-Isolated([string]$project,[string]$out) {
    & $dotnet restore $project --artifacts-path $out --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $project" }
    & $dotnet build $project --artifacts-path $out --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
function Start-Office([string]$phase) {
    Assert-FreePort
    $script:server=Start-Process -FilePath $dotnet -ArgumentList ('"'+$api[0].FullName+'"') -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline=(Get-Date).AddSeconds(30)
    do {
        $script:server.Refresh(); if ($script:server.HasExited) { throw "QA API exited: $run" }
        try { $h=Invoke-RestMethod "$base/api/health" -TimeoutSec 1; if ($h.status -eq 'ok' -and $h.pid -eq $script:server.Id -and $h.build -eq 'V8.32') { return } } catch {}
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $deadline)
    throw 'QA API identity/version not verified.'
}
function Stop-Office {
    if ($null -eq $script:server) { return }
    $script:server.Refresh(); if (-not $script:server.HasExited) { Stop-Process -Id $script:server.Id -Force; $script:server.WaitForExit() }
    $script:server.Dispose(); $script:server=$null
}
function Phase([string]$phase) {
    & $node (Join-Path $PSScriptRoot 'scoped-code-smoke.mjs') $base $phase $run $fixtureLog $git ([string]$(if ($script:server) { $script:server.Id } else { 0 }))
    if ($LASTEXITCODE -ne 0) { throw "Scoped code QA $phase failed: $run" }
}
try {
    Assert-FreePort
    Build-Isolated (Join-Path $root 'backend\VirtualOffice.Api.csproj') (Join-Path $run 'api-artifacts')
    Build-Isolated (Join-Path $PSScriptRoot 'FakeClaudeCli\FakeClaudeCli.csproj') (Join-Path $run 'fake-artifacts')
    $api=@(Get-ChildItem -LiteralPath (Join-Path $run 'api-artifacts\bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
    $fake=@(Get-ChildItem -LiteralPath (Join-Path $run 'fake-artifacts\bin') -Recurse -File -Filter 'claude.exe')
    if ($api.Count -ne 1 -or $fake.Count -ne 1) { throw 'Unexpected build artifacts.' }
    $fixtureLog=Join-Path $fake[0].DirectoryName 'code-fixture.ndjson'
    foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) { if ([string]$key -match '^(?i:VirtualOffice__|GIT_)') { Set-TestEnv ([string]$key) $null } }
    Set-TestEnv 'ASPNETCORE_URLS' $base
    Set-TestEnv 'VirtualOffice__DbPath' (Join-Path $run 'office.db')
    Set-TestEnv 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
    foreach ($slot in @('Claude','Codex','KittyCodex','SamClaude')) { Set-TestEnv "VirtualOffice__${slot}__Enabled" 'false' }
    foreach ($slot in @('VictorCodex','FoxyClaude')) { Set-TestEnv "VirtualOffice__${slot}__Enabled" 'true'; Set-TestEnv "VirtualOffice__${slot}__Executable" $fake[0].FullName }
    Set-TestEnv 'VirtualOffice__VictorCodex__WorkingDirectory' $dirs['victor-cwd']
    Set-TestEnv 'VirtualOffice__VictorCodex__Home' $dirs['victor-home']
    Set-TestEnv 'VirtualOffice__FoxyClaude__WorkingDirectory' $dirs['foxy-cwd']
    Set-TestEnv 'VirtualOffice__FoxyClaude__ConfigDirectory' $dirs['foxy-config']
    [IO.File]::WriteAllText((Join-Path $dirs['victor-home'] 'auth.json'),'{}')
    [IO.File]::WriteAllText((Join-Path $dirs['foxy-config'] '.credentials.json'),'{}')
    Set-TestEnv 'VirtualOffice__Engineering__Enabled' 'true'
    Set-TestEnv 'VirtualOffice__Engineering__AllowWorkspaceCreation' 'true'
    Set-TestEnv 'VirtualOffice__Engineering__AllowDocumentEngineering' 'true'
    Set-TestEnv 'VirtualOffice__Engineering__AllowScopedCodeEngineering' 'false'
    Set-TestEnv 'VirtualOffice__Engineering__GitExecutable' $git
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__Id' 'virtual-office'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__Name' 'Disposable Scoped Code QA'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__RepositoryPath' $dirs['source']
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__RemoteUrl' 'git@github.com:PlatonovLex/virtual-office.git'
    Set-TestEnv 'VirtualOffice__Engineering__Projects__0__BaseBranch' 'main'
    Set-TestEnv 'GIT_CONFIG_NOSYSTEM' '1'; Set-TestEnv 'GIT_CONFIG_GLOBAL' 'NUL'; Set-TestEnv 'GIT_TERMINAL_PROMPT' '0'
    Set-TestEnv 'GIT_OPTIONAL_LOCKS' '0'; Set-TestEnv 'GIT_ALLOW_PROTOCOL' 'file'
    Set-TestEnv 'GIT_AUTHOR_DATE' '2026-01-01T00:00:00Z'; Set-TestEnv 'GIT_COMMITTER_DATE' '2026-01-01T00:00:00Z'
    Phase 'source'
    Start-Office 'disabled'; Phase 'tasks'; Stop-Office
    Phase 'seed'
    Set-TestEnv 'VirtualOffice__Engineering__AllowScopedCodeEngineering' 'true'
    Start-Office 'propose-apply'; Phase 'propose-apply'; Stop-Office
    Start-Office 'restart'; Phase 'restart'; Stop-Office
    Write-Output 'PASS scoped code V8.32 API synthetic peers, local apply, rejection, restart; prepared fixtures, no clone/real provider/remote writes.'
} finally {
    Stop-Office
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
    Write-Output "Scoped code QA evidence: $run"
}
