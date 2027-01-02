param(
    [ValidateRange(1024,65535)][int]$Port = 15229,
    [switch]$NegativeOnly,
    [switch]$CiBundle,
    [string]$ApiDll
)

# V8.1 native Git/workspace tests: no production DB, real project .git, model calls or remote contact.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'Never run workspace QA on the production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if ($CiBundle) {
    if ($ApiDll -or $NegativeOnly) { throw 'Expected a full disposable build.' }
    $dotnet = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop).Source
} else {
    . (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
    $dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
}
$base = "http://127.0.0.1:$Port"
$run = Join-Path $PSScriptRoot ('.runs\workspace-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$fixture = Join-Path $run 'synthetic-repo'
$smoke = Join-Path $PSScriptRoot 'workspace-smoke.mjs'
$project = Join-Path $root 'backend\VirtualOffice.Api.csproj'
$expectedRemote = 'git@github.com:qa-fixture-owner/synthetic-repo.git'
$otherRemote = 'git@github.com:qa-fixture-owner/incorrect-origin.git'
$baseCommit = 'not-created'
New-Item -ItemType Directory -Path $fixture | Out-Null

if (-not $ApiDll) {
    $options = @()
    if (-not $CiBundle) { $options = @('--configfile',$env:VIRTUAL_OFFICE_NUGET_CONFIG) }
    & $dotnet restore $project --artifacts-path $artifacts @options -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Offline workspace QA restore failed.' }
    & $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Workspace QA build failed.' }
    $dlls = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
    if ($dlls.Count -ne 1) { throw 'Expected exactly one built API DLL.' }
    $ApiDll = $dlls[0].FullName
} else {
    $ApiDll = (Resolve-Path -LiteralPath $ApiDll).Path
    $runsRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.runs')) + [IO.Path]::DirectorySeparatorChar
    if ([IO.Path]::GetFileName($ApiDll) -ne 'VirtualOffice.Api.dll' -or
        -not $ApiDll.StartsWith($runsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'ApiDll must be the API built in disposable qa/.runs artifacts.'
    }
}

$saved = @{}
function Set-TestEnvironment([string]$name, [AllowNull()]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
    if ($null -eq $value) { Remove-Item -LiteralPath ("Env:" + $name) -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($name, [string]$value, 'Process') }
}
foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    if ([string]$key -match '^(?i:VirtualOffice__|GIT_)') { Set-TestEnvironment ([string]$key) $null }
}
Set-TestEnvironment 'ASPNETCORE_URLS' $base
Set-TestEnvironment 'VirtualOffice__FrontendPath' (Join-Path $root 'frontend')
Set-TestEnvironment 'VirtualOffice__Claude__Enabled' 'false'
Set-TestEnvironment 'VirtualOffice__Codex__Enabled' 'false'
Set-TestEnvironment 'VirtualOffice__ManagedHost__Instance' $null
Set-TestEnvironment 'VirtualOffice__ManagedHost__ShutdownFile' $null
Set-TestEnvironment 'GIT_CONFIG_NOSYSTEM' '1'
Set-TestEnvironment 'GIT_CONFIG_GLOBAL' 'NUL'
Set-TestEnvironment 'GIT_TERMINAL_PROMPT' '0'
Set-TestEnvironment 'GIT_OPTIONAL_LOCKS' '0'
# Additional defense in depth for the harness's own invocations; no network protocol permitted.
Set-TestEnvironment 'GIT_ALLOW_PROTOCOL' 'file'
$server = $null
$gitExe = 'not-found'
$junctionSkipped = $false

function Assert-FreePort {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1', $Port)
        if ($connected.Wait(500) -and $client.Connected) { throw 'Workspace QA port occupied; no process stopped.' }
    } catch [AggregateException] {
        if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}

function Set-Registry([string]$remote, [string]$branch = 'main') {
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'true'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__Id' 'qa-project'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__Name' 'QA synthetic project'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__RepositoryPath' $fixture
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__RemoteUrl' $remote
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__BaseBranch' $branch
}

function Start-TestServer([string]$profile, [string]$phase) {
    Assert-FreePort
    $directory = Join-Path $run $profile
    if (-not (Test-Path -LiteralPath $directory)) { New-Item -ItemType Directory -Path $directory | Out-Null }
    Set-TestEnvironment 'VirtualOffice__DbPath' (Join-Path $directory 'office.db')
    $script:server = Start-Process -FilePath $dotnet -ArgumentList "`"$ApiDll`"" `
        -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $directory "$phase.stdout.log") -RedirectStandardError (Join-Path $directory "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(25)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "Isolated server $profile/$phase exited; logs in $directory." }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id) { return }
        } catch { }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Isolated server identity not verified; logs in $directory."
}
function Stop-TestServer {
    if ($null -eq $script:server) { return }
    $script:server.Refresh()
    if (-not $script:server.HasExited) {
        Stop-Process -Id $script:server.Id -Force
        $script:server.WaitForExit()
    }
    $script:server.Dispose()
    $script:server = $null
}

function Invoke-Phase([string]$profile, [string]$phase) {
    try {
        Start-TestServer $profile $phase
        & node $smoke $base $phase $fixture (Join-Path (Join-Path $run $profile) 'office.db') $gitExe $script:server.Id $baseCommit
        if ($LASTEXITCODE -eq 3 -and $phase -eq 'junction') {
            $script:junctionSkipped = $true
            Write-Warning 'Junction fixture permission denied; no claim for that negative case.'
        } elseif ($LASTEXITCODE -ne 0) { throw "Workspace smoke failed $profile/$phase; logs in $run." }
    } finally { Stop-TestServer }
    foreach ($stream in @('stdout','stderr')) {
        $log = Get-Content -LiteralPath (Join-Path (Join-Path $run $profile) "$phase.$stream.log") -Raw
        if ($log -match 'WORKSPACE_QA_SECRET_NOT_FOR_RESPONSE') { throw 'Raw fixture marker leaked to the application log.' }
    }
}
function Invoke-Offline([string]$profile, [string]$phase) {
    if ($null -ne $script:server) { throw 'Offline fixture mutation requires isolated process stopped.' }
    & node $smoke $base $phase $fixture (Join-Path (Join-Path $run $profile) 'office.db') $gitExe '0' $baseCommit
    if ($LASTEXITCODE -ne 0) { throw "Offline isolated test failed for $profile/$phase." }
}
function Invoke-FixtureGit {
    # A Git permission denial terminates this suite, never retries via another shell or changes permissions.
    & $gitExe -C $fixture @args
    if ($LASTEXITCODE -ne 0) { throw 'Disposable fixture Git action denied/failed; stopped without further Git writes.' }
}

try {
    & node --version
    if ($LASTEXITCODE -ne 0) { throw 'Node.js missing.' }
    Set-Registry $expectedRemote
    $gitCommand = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $gitCommand) { throw 'Git CLI unavailable; native workspace acceptance not executed.' }
    $gitExe = (Resolve-Path -LiteralPath $gitCommand.Source).Path
    Set-TestEnvironment 'VirtualOffice__Engineering__GitExecutable' $gitExe
    Invoke-FixtureGit init --template= -b main
    Invoke-FixtureGit remote add origin $expectedRemote
    # Registry admission requires an ordinary .git directory. Test default opt-out on
    # an authorized but unborn synthetic repo, before any commit or workspace creation.
    Invoke-Phase 'disabled' 'disabled'
    Invoke-Offline 'disabled' 'bind-hidden-fixture'
    Invoke-Phase 'disabled' 'bind-hidden-guard'
    Set-Content -LiteralPath (Join-Path $fixture 'README.txt') -Value 'Synthetic committed content' -Encoding ASCII
    Invoke-FixtureGit add -- README.txt
    Invoke-FixtureGit -c 'user.name=Workspace QA' -c 'user.email=qa@example.invalid' -c 'commit.gpgsign=false' commit -m 'Synthetic base main'
    $baseCommit = (Invoke-FixtureGit rev-parse --verify refs/heads/main | Select-Object -Last 1).Trim()
    if ($baseCommit -notmatch '^[a-f0-9]{40}$') { throw 'Expected committed base hash.' }
    # Source is on another branch with additional committed material, dirty tracked content and untracked file.
    Invoke-FixtureGit switch -c other
    Set-Content -LiteralPath (Join-Path $fixture 'other-branch-only.txt') -Value 'Not in main' -Encoding ASCII
    Invoke-FixtureGit add -- other-branch-only.txt
    Invoke-FixtureGit -c 'user.name=Workspace QA' -c 'user.email=qa@example.invalid' -c 'commit.gpgsign=false' commit -m 'Synthetic alternate branch'
    Add-Content -LiteralPath (Join-Path $fixture 'README.txt') -Value 'Dirty source content' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $fixture 'untracked.txt') -Value 'Untracked source content' -Encoding ASCII
    Set-TestEnvironment 'VirtualOffice__Engineering__AllowWorkspaceCreation' 'true'
    if ($NegativeOnly) { Invoke-Phase 'enabled' 'negative-seed' }
    else { Invoke-Phase 'enabled' 'enabled' }
    Invoke-Offline 'enabled' 'seed-interruption'
    if ($NegativeOnly) { Invoke-Phase 'enabled' 'negative-restart' }
    else { Invoke-Phase 'enabled' 'restart' }
    if ($CiBundle) { return }
    Set-Registry $expectedRemote 'other'
    Invoke-Phase 'enabled' 'drift'
    Set-Registry $otherRemote
    Invoke-Phase 'mismatch' 'mismatch'
    Set-Registry $expectedRemote
    Invoke-FixtureGit config filter.qa.clean 'WORKSPACE_QA_SECRET_NOT_FOR_RESPONSE'
    Invoke-Phase 'unsafe-config' 'unsafe-config'
    Invoke-FixtureGit config --unset-all filter.qa.clean
    Invoke-Phase 'junction' 'junction'
    Invoke-Phase 'migration' 'migration-seed'
    Invoke-Offline 'migration' 'migration-v7'
    Invoke-Phase 'migration' 'migration-check'
    if ($NegativeOnly) { Write-Warning 'PASS executed negative/migration workspace tests only; positive native clone acceptance NOT executed.' }
    elseif ($junctionSkipped) { Write-Warning 'PASS executed workspace tests; junction fixture was skipped.' }
    else { Write-Output 'PASS isolated V8.1 workspace native Git/SQLite HTTP suite; no network or real office repository writes.' }
} finally {
    Stop-TestServer
    foreach ($key in $saved.Keys) {
        if ($null -eq $saved[$key]) { Remove-Item -LiteralPath ("Env:" + $key) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable([string]$key, [string]$saved[$key], 'Process') }
    }
    Write-Output "Workspace QA evidence: $run"
}
