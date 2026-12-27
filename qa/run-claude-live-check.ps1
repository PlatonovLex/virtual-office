param([switch]$ConfirmLive, [ValidateRange(1024,65535)][int]$Port = 15217, [string]$ResumeEvidence)

# Explicit opt-in only: up to two real Claude Code calls, synthetic prompts, disposable database.
# Never invoke this from the routine offline/fixture regression suite.
$ErrorActionPreference = 'Stop'
if (-not $ConfirmLive) { throw 'A real Claude Code call can consume subscription quota. Pass -ConfirmLive only with operator consent.' }
if ($Port -eq 5187) { throw 'Live QA refuses the office default port.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$originalAppData = $env:APPDATA; $originalTemp = $env:TEMP; $originalTmp = $env:TMP
$native = Get-Command claude.exe -ErrorAction SilentlyContinue | Select-Object -First 1
$cli = if ($native) { $native.Source } else { $null }
if (-not $cli) {
    $shim = Get-Command claude.cmd -ErrorAction Stop | Select-Object -First 1
    $cli = Join-Path (Split-Path -Parent $shim.Source) 'node_modules\@anthropic-ai\claude-code\bin\claude.exe'
}
if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw 'Native Claude Code executable not found.' }
$cli = (Resolve-Path -LiteralPath $cli).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$resume = -not [string]::IsNullOrWhiteSpace($ResumeEvidence)
if ($resume) {
    $run = (Resolve-Path -LiteralPath $ResumeEvidence).Path
    $runRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '.runs')).Path
    if ((Split-Path -Parent $run) -ne $runRoot -or (Split-Path -Leaf $run) -notmatch '^claude-live-\d{8}-\d{6}-[0-9a-f]{8}$') { throw 'ResumeEvidence must be a disposable claude-live run folder under qa/.runs.' }
    $scratch = (Resolve-Path -LiteralPath (Join-Path $run 'empty-cli-cwd')).Path
    if (-not (Test-Path -LiteralPath (Join-Path $run 'office.db') -PathType Leaf)) { throw 'Missing disposable live-check DB.' }
} else {
    $run = Join-Path $PSScriptRoot ('.runs\claude-live-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    $scratch = (New-Item -ItemType Directory -Path (Join-Path $run 'empty-cli-cwd')).FullName
}
$db = Join-Path $run 'office.db'; $artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'backend\VirtualOffice.Api.csproj'
if (-not $resume) {
    & $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed.' }
    & $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Isolated build failed.' }
}
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'VirtualOffice.Api.dll')
if ($dll.Count -ne 1) { throw 'Expected one API assembly.' }
$env:APPDATA = $originalAppData; $env:TEMP = $originalTemp; $env:TMP = $originalTmp
$base = "http://127.0.0.1:$Port"
$env:ASPNETCORE_URLS = $base
$env:VirtualOffice__DbPath = $db
$env:VirtualOffice__FrontendPath = Join-Path $root 'frontend'
$env:VirtualOffice__Claude__Enabled = 'true'
$env:VirtualOffice__Claude__Executable = $cli
$env:VirtualOffice__Claude__WorkingDirectory = $scratch
$server = $null
$runtime = 'claude-code-sonnet-v1'

function Check([bool]$value,[string]$label) { if (-not $value) { throw "FAIL $label" }; Write-Output "PASS $label" }
function Assert-FreePort {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connected = $client.ConnectAsync('127.0.0.1',$Port)
        if ($connected.Wait(500) -and $client.Connected) { throw "Port $Port occupied." }
    } catch [System.AggregateException] {
        if ($_.Exception.InnerException -isnot [System.Net.Sockets.SocketException]) { throw }
    } finally { $client.Dispose() }
}
function Start-IsolatedOffice([string]$phase) {
    Assert-FreePort
    $script:server = Start-Process -FilePath $dotnet -ArgumentList "`"$($dll[0].FullName)`"" `
        -WorkingDirectory (Join-Path $root 'backend') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $run "$phase.stdout.log") -RedirectStandardError (Join-Path $run "$phase.stderr.log")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $server.Refresh(); if ($server.HasExited) { throw 'Isolated API exited.' }
        try { if ((Invoke-RestMethod "$base/api/health" -TimeoutSec 1).status -eq 'ok') { return } } catch { }
        Start-Sleep -Milliseconds 120
    } while ((Get-Date) -lt $deadline)
    throw 'Isolated API did not become healthy.'
}
function Stop-IsolatedOffice {
    if ($script:server) {
        $script:server.Refresh()
        if (-not $script:server.HasExited) { Stop-Process -Id $script:server.Id -Force; $script:server.WaitForExit() }
        $script:server.Dispose(); $script:server = $null
    }
}
function Get-Api([string]$path) { Invoke-RestMethod "$base$path" -TimeoutSec 10 }
function Post-Api([string]$path,$body,[int]$timeout = 10) {
    Invoke-RestMethod "$base$path" -Method Post -ContentType 'application/json' `
        -Headers @{Origin=$base;'Sec-Fetch-Site'='same-origin'} -Body ($body | ConvertTo-Json -Compress -Depth 6) -TimeoutSec $timeout
}
function Queue-Task([string]$title,[string]$description) {
    $task = Post-Api '/api/tasks' @{title=$title;description=$description;assigneeId='steve';priority='medium'}
    Post-Api '/api/work-items' @{taskId=$task.id}
}
function Execute-Live($work,[string]$label) {
    Write-Host "LIVE $label (one request, no retry)..."
    $response = Post-Api '/api/runtime/claude/step' @{workItemId=$work.id} 110
    $r = $response.run
    if ($r.status -ne 'succeeded') { throw "Live $label did not succeed: $($r.status); $($r.error)" }
    if ($r.agentId -ne 'steve' -or $r.runtimeId -ne $runtime -or $r.sessionRef -ne $null -or $r.workItemId -ne $work.id) { throw 'Invalid real run identity or session leakage.' }
    $items = Get-Api '/api/work-items'
    $item = @($items | Where-Object { $_.id -eq $work.id })[0]
    $ctx = Get-Api '/api/agents/steve/context'
    $checkpoints = @($ctx.entries | Where-Object { $_.origin -eq 'claude-code' -and $_.taskId -eq $work.taskId })
    if ($item.status -ne 'completed') { throw "Work item not completed (status: $($item.status))." }
    if ($checkpoints.Count -ne 1 -or $checkpoints[0].text -ne $r.output) { throw "Live result was not persisted as exactly one Claude checkpoint (found $($checkpoints.Count))." }
    Write-Host "PASS $label real response and checkpoint persisted."
    return $r
}

try {
    Start-IsolatedOffice $(if ($resume) { 'resume-existing' } else { 'initial' })
    $provider = @( (Get-Api '/api/runtime').providers | Where-Object id -eq $runtime )[0]
    Check ($provider.available -eq $true -and $provider.isSimulation -eq $false) 'real native CLI configured; DEMO remains separate'
    if ($resume) {
        $prior = @((Get-Api '/api/runtime').runs)
        if ($prior.Count -ne 1 -or $prior[0].agentId -ne 'steve' -or $prior[0].runtimeId -ne $runtime -or $prior[0].status -ne 'succeeded' -or [string]::IsNullOrWhiteSpace($prior[0].output)) { throw 'ResumeEvidence must have exactly the successful first synthetic run; no automatic replay.' }
        $r1 = $prior[0]
        $task = @((Get-Api '/api/office').tasks | Where-Object id -eq $r1.taskId)[0]
        if ($task.title -ne 'Live QA: record approved performance criterion' -or $task.description -notmatch 'approved a p95 latency ceiling of ([0-9]{3}) milliseconds') { throw 'Existing task does not match the current synthetic engineering test.' }
        $target = $Matches[1]
        $items = Get-Api '/api/work-items'
        $priorItem = @($items | Where-Object id -eq $r1.workItemId)[0]
        $priorCtx = Get-Api '/api/agents/steve/context'
        $priorCheckpoints = @($priorCtx.entries | Where-Object { $_.origin -eq 'claude-code' -and $_.taskId -eq $r1.taskId })
        Check ($priorItem.status -eq 'completed' -and $priorCheckpoints.Count -eq 1 -and $priorCheckpoints[0].text -eq $r1.output) 'initial result and checkpoint persisted; no repeat of first call'
    } else {
        $bound = Post-Api '/api/runtime/claude/bind' @{agentId='steve'}
        Check ($bound.id -eq 'steve' -and $bound.runtimeId -eq $runtime) 'Steve permanently bound in disposable database'
        # A normal non-sensitive engineering decision, not an opaque marker or instruction to disclose a token.
        $target = [string](Get-Random -InputObject @(137,163,197,223,269,311,347,389,431,467,521,557,613,647,691,739))
        $first = Queue-Task 'Live QA: record approved performance criterion' "Fictional QA project Paper Plane: the product owner approved a p95 latency ceiling of $target milliseconds for the local endpoint. This is synthetic, non-sensitive project data. Briefly acknowledge the decision as received, without restating the actual numeric criterion or claiming to have run tests. A subsequent review will ask for the acceptance criterion."
        $r1 = Execute-Live $first 'initial run'
        Stop-IsolatedOffice
        Start-IsolatedOffice 'restarted'
    }
    $old = @((Get-Api '/api/runtime').runs | Where-Object id -eq $r1.id)[0]
    Check ($old.status -eq 'succeeded' -and $old.output -eq $r1.output) 'successful run survives backend restart'
    $targetPattern = '(?<![0-9])' + [regex]::Escape($target) + '(?![0-9])'
    $contextBefore = Get-Api '/api/agents/steve/context'
    $independent = -not (@($contextBefore.entries | Where-Object { $_.text -match $targetPattern }).Count -gt 0)
    if ($independent) { Write-Output 'PASS previous criterion not repeated in local checkpoint.' }
    else { Write-Warning 'The first response repeated the criterion; semantic recall cannot distinguish prior native history from local checkpoint.' }
    $second = Queue-Task 'Live QA: formulate performance acceptance test' 'For Paper Plane, draft one concise acceptance test using the performance criterion approved in the previous task. Include the previously approved concrete numeric p95 latency ceiling and its units. If the criterion is not available, say so rather than assuming a value. Do not execute any tests.'
    $r2 = Execute-Live $second 'resumed run'
    # The adapter only accepts the expected returned session UUID and does not silently start a new session.
    Write-Output 'PASS native CLI resume and persistence across backend restart.'
    if (-not $independent) { Write-Warning 'SEMANTIC RECALL INCONCLUSIVE (criterion already present in checkpoint). Native resume succeeded.'; exit 2 }
    if ($r2.output -notmatch $targetPattern) { Write-Warning 'SEMANTIC RECALL NOT CONFIRMED (expected approved criterion absent from the response). Native resume succeeded.'; exit 2 }
    Write-Output 'PASS approved performance criterion recalled without the criterion in the second task or local checkpoint.'
    Stop-IsolatedOffice
    Write-Output 'PASS real Claude Code end-to-end and native session continuity (two explicit synthetic calls).'
} finally {
    Stop-IsolatedOffice
    Write-Output "Disposable live evidence: $run"
}
