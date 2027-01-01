# Normal-user opt-in for the bounded V8.31 code pilot. No live model invocation.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$base = 'http://127.0.0.1:5187'
$remote = 'git@github.com:PlatonovLex/virtual-office.git'
$proofDir = Get-ChildItem -LiteralPath (Join-Path $root 'qa\.runs') -Directory -Filter 'github-readiness-*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $proofDir) { throw 'Missing GitHub readiness evidence.' }
$proofFile = Get-Item -LiteralPath (Join-Path $proofDir.FullName 'readiness.json')
if ($proofFile.LastWriteTime -lt (Get-Date).AddMinutes(-10) -or ($proofFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'GitHub readiness evidence is stale or redirected.' }
$proof = Get-Content -LiteralPath $proofFile.FullName -Raw | ConvertFrom-Json
if ($proof.baseline.state -ne 'pass' -or $proof.baseline.baselineReady -ne $true -or $proof.baseline.clean -ne $true -or
    $proof.syntheticClone.state -ne 'pass' -or $proof.syntheticClone.sourcePreserved -ne $true -or
    $proof.githubRead.state -ne 'pass' -or $proof.githubRead.equalLocalBase -ne $true -or
    $proof.githubRead.remoteMain -ne $proof.baseline.localBase) { throw 'Clean exact GitHub baseline and synthetic clone are required.' }
$git = Join-Path $env:ProgramFiles 'Git\cmd\git.exe'
if (-not (Test-Path -LiteralPath $git -PathType Leaf)) { throw 'Trusted Git is unavailable.' }
function Assert-Baseline {
    $head = & $git -C $root rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or $head -ne $proof.baseline.localBase) { throw 'HEAD changed after readiness.' }
    $branch = & $git -C $root symbolic-ref --short HEAD
    if ($LASTEXITCODE -ne 0 -or $branch -ne 'main') { throw 'Unexpected source branch.' }
    $fetch = @(& $git -C $root remote get-url --all origin)
    if ($LASTEXITCODE -ne 0 -or $fetch.Count -ne 1 -or $fetch[0] -ne $remote) { throw 'Unexpected fetch origin.' }
    $push = @(& $git -C $root remote get-url --push --all origin)
    if ($LASTEXITCODE -ne 0 -or $push.Count -ne 1 -or $push[0] -ne $remote) { throw 'Unexpected push origin.' }
    $status = @(& $git --no-optional-locks -C $root status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0) { throw 'Source is no longer clean; refusing stale baseline.' }
}
Assert-Baseline
$rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
if (@($rt.runs | Where-Object status -eq 'running').Count) { throw 'A model request is running.' }
$office = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
foreach ($pair in @(@('victor','codex-cli-victor-v1'),@('foxy','claude-code-foxy-sonnet-v1'))) {
    if (@($office.agents | Where-Object { $_.id -eq $pair[0] -and $_.runtimeId -eq $pair[1] }).Count -ne 1 -or
        @($rt.providers | Where-Object { $_.id -eq $pair[1] -and $_.available -eq $true }).Count -ne 1) { throw 'Both permanent developer bindings must be available.' }
}
$file = Join-Path $root 'backend\data\engineering-projects.json'
$item = Get-Item -LiteralPath $file
if ($item.PSIsContainer -or $item.Length -gt 65536) { throw 'Invalid engineering configuration file.' }
for ($p = $item; $null -ne $p; $p = if ($p -is [IO.FileInfo]) { $p.Directory } else { $p.Parent }) {
    if (($p.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Engineering config path is redirected.' }
}
$originalHash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
$config = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
$e = $config.VirtualOffice.Engineering
$project = @($e.Projects | Where-Object { $_.Id -eq 'virtual-office' -and $_.RemoteUrl -eq $remote -and $_.BaseBranch -eq 'main' })
if ($project.Count -ne 1 -or -not $project[0].RepositoryPath -or -not ([IO.Path]::GetFullPath($project[0].RepositoryPath).Equals($root,[StringComparison]::OrdinalIgnoreCase)) -or
    $e.Enabled -eq $false -or $e.AllowWorkspaceCreation -ne $true -or $e.AllowDocumentEngineering -ne $true) { throw 'Registered engineering project or opt-ins differ from expected.' }
& (Join-Path $PSScriptRoot 'Restart-Office.ps1') -PrepareOnly -UsePrepared
if ((Get-Content -LiteralPath (Join-Path $root 'artifacts\office-host\status.json') -Raw | ConvertFrom-Json).state -ne 'prepared') { throw 'Release not prepared.' }
Assert-Baseline
if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $originalHash) { throw 'Engineering configuration changed.' }
$e | Add-Member -NotePropertyName AllowScopedCodeEngineering -NotePropertyValue $true -Force
$temp = Join-Path $item.Directory.FullName ('engineering-projects-' + [guid]::NewGuid().ToString('N') + '.tmp')
$backup = Join-Path $item.Directory.FullName ('engineering-projects-' + [guid]::NewGuid().ToString('N') + '.bak')
$bytes = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Depth 12))
$stream = [IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
[IO.File]::Replace($temp,$file,$backup)
& (Join-Path $PSScriptRoot 'Restart-Office.ps1') -UsePrepared
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
$cap = Invoke-RestMethod "$base/api/engineering/capabilities" -TimeoutSec 5
if ($health.build -ne 'V8.31' -or $cap.codeEngineering.available -ne $true) { throw 'Managed V8.31 did not confirm scoped code capability. Do not dispatch a task.' }
Write-Host 'READY: code proposal and explicit local apply enabled. Tests, code PR publication and review remain pending.'
