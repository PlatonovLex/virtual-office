param(
    [ValidateRange(1024,65535)][int]$Port = 15228,
    [switch]$SkipGitFixture,
    [switch]$MalformedConfigOnly,
    [string]$ApiDll
)

# Dedicated disposable server. No production DB, provider calls, or Git remote network.
$ErrorActionPreference = 'Stop'
if ($Port -eq 5187) { throw 'Never run engineering QA on the production port.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$base = "http://127.0.0.1:$Port"
$run = Join-Path $PSScriptRoot ('.runs\engineering-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$artifacts = Join-Path $run 'artifacts'
$fixture = Join-Path $run 'synthetic-repo'
$smoke = Join-Path $PSScriptRoot 'engineering-smoke.mjs'
$project = Join-Path $root 'backend\VirtualOffice.Api.csproj'
$expectedRemote = 'git@github.com:qa-fixture-owner/synthetic-repo.git'
$otherRemote = 'git@github.com:qa-fixture-owner/incorrect-origin.git'
$secretRemote = 'https://qa:ENGINEERING_QA_SECRET_NOT_FOR_RESPONSE@github.com/qa-fixture-owner/synthetic-repo.git'

if (-not $ApiDll) {
    & $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Offline engineering QA restore failed.' }
    & $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Engineering QA build failed.' }
    $dlls = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
    if ($dlls.Count -ne 1) { throw 'Expected exactly one built API DLL.' }
    $ApiDll = $dlls[0].FullName
}
else {
    $ApiDll = (Resolve-Path -LiteralPath $ApiDll).Path
    if ([IO.Path]::GetFileName($ApiDll) -ne 'VirtualOffice.Api.dll') { throw 'ApiDll must point at the built VirtualOffice API.' }
    $runsRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.runs')) + [IO.Path]::DirectorySeparatorChar
    if (-not $ApiDll.StartsWith($runsRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'ApiDll must reside in disposable qa/.runs artifacts.' }
}

# Process-local state only. Suppress inherited Git config injection and runtime credentials/calls.
$saved = @{}
function Set-TestEnvironment([string]$name, [AllowNull()]$value) {
    if (-not $saved.ContainsKey($name)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
    # PowerShell's [string] parameter coerces $null to ""; current .NET preserves
    # such an empty variable. It would incorrectly win over file fallback.
    if ($null -eq $value) { Remove-Item -LiteralPath ("Env:" + $name) -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($name, [string]$value, 'Process') }
}
foreach ($entry in [Environment]::GetEnvironmentVariables('Process').Keys) {
    if ([string]$entry -match '^(?i:VirtualOffice__|GIT_)') { Set-TestEnvironment ([string]$entry) $null }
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
$server = $null

function Assert-FreePort {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1', $Port)
        if ($connected.Wait(500) -and $client.Connected) { throw 'Engineering QA port already occupied; no process has been stopped.' }
    } catch [AggregateException] {
        if ($_.Exception.InnerException -isnot [Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}

function Set-Registry([string]$directory, [string]$remote, [string]$branch = 'main') {
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'true'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__Id' 'qa-project'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__Name' 'QA synthetic project'
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__RepositoryPath' $directory
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__RemoteUrl' $remote
    Set-TestEnvironment 'VirtualOffice__Engineering__Projects__0__BaseBranch' $branch
}

function Clear-RegistryEnvironment {
    foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
        if ([string]$key -match '^(?i:VirtualOffice__Engineering__)') { Set-TestEnvironment ([string]$key) $null }
    }
}

function Start-TestServer([string]$name) {
    Assert-FreePort
    Set-TestEnvironment 'VirtualOffice__DbPath' (Join-Path $run "$name.db")
    $script:server = Start-Process -FilePath $dotnet -ArgumentList "`"$ApiDll`"" `
        -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $run "$name.stdout.log") -RedirectStandardError (Join-Path $run "$name.stderr.log")
    $deadline = (Get-Date).AddSeconds(25)
    do {
        $script:server.Refresh()
        if ($script:server.HasExited) { throw "Isolated server $name exited. Logs in $run" }
        try {
            $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok' -and $health.pid -eq $script:server.Id) { return }
        } catch { }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Isolated engineering HTTP server not reachable or identity not verified. Logs in $run"
}

function Stop-TestServer {
    if ($null -eq $script:server) { return }
    $script:server.Refresh()
    if (-not $script:server.HasExited) {
        # Only our own just-started disposable process; never stop a port owner or the user's service.
        Stop-Process -Id $script:server.Id -Force
        $script:server.WaitForExit()
    }
    $script:server.Dispose()
    $script:server = $null
}

function Invoke-Phase([string]$name, [string]$mode, [string]$remote = '') {
    try {
        Start-TestServer $name
        & node $smoke $base $mode $fixture $remote
        if ($LASTEXITCODE -ne 0) { throw "Engineering smoke failed for $name; inspect logs in $run." }
    } finally { Stop-TestServer }
}

function Test-MalformedLocalConfig {
    Clear-RegistryEnvironment
    Set-Content -LiteralPath (Join-Path $run 'engineering-projects.json') -Encoding UTF8 -Value '{"VirtualOffice":{"Engineering":"ENGINEERING_QA_SECRET_NOT_FOR_RESPONSE'
    Invoke-Phase 'invalid-local-file' 'invalid'
    foreach ($stream in @('stdout', 'stderr')) {
        $log = Get-Content -LiteralPath (Join-Path $run "invalid-local-file.$stream.log") -Raw
        if ($log -match 'ENGINEERING_QA_SECRET_NOT_FOR_RESPONSE|JsonReaderException|[Uu]nhandled exception') {
            throw 'Malformed local config parser details escaped into the application log.'
        }
    }
    Write-Output 'PASS malformed local config returns sanitized 503; no parser details in HTTP/logs.'
}

try {
    & node --version
    if ($LASTEXITCODE -ne 0) { throw 'Node.js missing.' }
    if ($MalformedConfigOnly) { Test-MalformedLocalConfig; return }
    Invoke-Phase 'empty' 'empty'
    # Invalid settings must not crash the main office or disclose credentials/paths.
    # Use the existing project path only for invalid-config tests; no Git operation is requested.
    Set-Registry $root $secretRemote
    Invoke-Phase 'invalid-remote' 'invalid'
    Set-Registry 'not-an-absolute-path' $expectedRemote
    Invoke-Phase 'invalid-path' 'invalid'
    Set-Registry $root $expectedRemote '--unsafe-branch'
    Invoke-Phase 'invalid-branch' 'invalid'
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'not-boolean'
    Invoke-Phase 'invalid-enabled' 'invalid'
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'false'
    Invoke-Phase 'explicit-disabled' 'empty'

    if ($SkipGitFixture) {
        Write-Warning 'Git fixture explicitly skipped: no successful preflight demonstrated.'
        return
    }
    $gitCommand = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $gitCommand) { Write-Warning 'Git CLI unavailable; registered repository checks not executed.'; return }
    $gitExe = (Resolve-Path -LiteralPath $gitCommand.Source).Path
    New-Item -ItemType Directory -Path $fixture | Out-Null
    # Fixture setup is a standard CLI action in a separate disposable repo, not an attempt
    # to write to the protected real project's .git. Stop at the first permission failure.
    & $gitExe -C $fixture init --template= -b main
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable git init denied; no registered fixture tests executed.'; return }
    Set-TestEnvironment 'VirtualOffice__Engineering__GitExecutable' $gitExe
    & $gitExe -C $fixture remote add origin $expectedRemote
    if ($LASTEXITCODE -ne 0) {
        Write-Warning 'Disposable Git remote setup denied; only missing-origin negative test will be attempted. No further Git writes.'
        Set-Registry $fixture $expectedRemote
        Invoke-Phase 'missing-origin' 'mismatch' $expectedRemote
        return
    }

    Set-Registry $fixture $expectedRemote
    Invoke-Phase 'unborn' 'match-unborn' $expectedRemote
    Set-Registry $fixture $otherRemote
    Invoke-Phase 'mismatch' 'mismatch' $otherRemote
    Set-Registry $fixture $expectedRemote
    # Effective push URL must match origin fetch URL, and raw credentials must never leak.
    & $gitExe -C $fixture config --add remote.origin.pushurl $secretRemote
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable push URL setup denied; no more Git writes.'; return }
    Invoke-Phase 'secret-push-url' 'mismatch' $expectedRemote
    & $gitExe -C $fixture config --unset-all remote.origin.pushurl
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable push URL reset denied; no more Git writes.'; return }
    # Non-executable marker demonstrates that unsafe external program filters are blocked
    # before git status. No .gitattributes/filter references or program are installed.
    & $gitExe -C $fixture config filter.qa.clean 'ENGINEERING_QA_SECRET_NOT_FOR_RESPONSE'
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable filter setup denied; no more Git writes.'; return }
    Invoke-Phase 'unsafe-filter' 'blocked-config' $expectedRemote
    & $gitExe -C $fixture config --unset-all filter.qa.clean
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable filter reset denied; no more Git writes.'; return }
    Set-TestEnvironment 'VirtualOffice__Engineering__GitExecutable' (Join-Path $run 'nonexistent-git.exe')
    Invoke-Phase 'unavailable-cli' 'unavailable' $expectedRemote
    Set-TestEnvironment 'VirtualOffice__Engineering__GitExecutable' $gitExe
    Set-Registry $fixture $expectedRemote '--unsafe-branch'
    Invoke-Phase 'invalid-branch-on-fixture' 'invalid'
    Set-Registry $fixture $expectedRemote

    # A real local fixture commit is useful for clean/dirty status checks. No push.
    Set-Content -LiteralPath (Join-Path $fixture 'README.txt') -Value 'Synthetic engineering QA fixture.' -Encoding ASCII
    & $gitExe -C $fixture add -- README.txt
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable git add denied; committed HEAD checks not executed. No more Git writes.'; return }
    & $gitExe -C $fixture -c 'user.name=Engineering QA' -c 'user.email=qa@example.invalid' -c 'commit.gpgsign=false' commit -m 'Synthetic engineering QA fixture'
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Disposable git commit denied; committed HEAD checks not executed.'; return }
    Invoke-Phase 'committed-clean' 'match-ready' $expectedRemote
    Add-Content -LiteralPath (Join-Path $fixture 'README.txt') -Value 'Synthetic uncommitted modification.' -Encoding ASCII
    Invoke-Phase 'committed-dirty' 'match-dirty' $expectedRemote

    # Local configuration fallback is deliberately limited to the engineering module.
    # A bogus DB path is another disposable file, never production or a remote path.
    Clear-RegistryEnvironment
    $localConfig = Join-Path $run 'engineering-projects.json'
    $poisonDb = Join-Path $run 'must-not-override-db.db'
    $file = @{ VirtualOffice = @{ DbPath = $poisonDb; Engineering = @{
        Enabled = $true; GitExecutable = $gitExe; Projects = @(@{
            Id = 'qa-project'; Name = 'QA synthetic project'; RepositoryPath = $fixture; RemoteUrl = $expectedRemote; BaseBranch = 'main'
        })
    } } }
    $file | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $localConfig -Encoding UTF8
    Invoke-Phase 'file-fallback' 'match-dirty' $expectedRemote
    if (Test-Path -LiteralPath $poisonDb) { throw 'Local engineering config overrode the application DB path.' }
    if (-not (Test-Path -LiteralPath (Join-Path $run 'file-fallback.db'))) { throw 'Expected isolated application DB was not created.' }
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'false'
    Invoke-Phase 'file-override-disabled' 'empty'
    Set-TestEnvironment 'VirtualOffice__Engineering__Enabled' 'true'
    Invoke-Phase 'file-override-empty' 'empty'
    Test-MalformedLocalConfig
    Write-Output 'PASS engineering isolated HTTP fixture suite (no remote network).'
} finally {
    Stop-TestServer
    foreach ($key in $saved.Keys) {
        if ($null -eq $saved[$key]) { Remove-Item -LiteralPath ("Env:" + $key) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable([string]$key, [string]$saved[$key], 'Process') }
    }
    Write-Output "Engineering QA evidence: $run"
}
