# Explicit normal-user opt-in of the bounded document-engineering slice only.
# Fresh read-only GitHub proof and clean local source are required. No Git write or model call here.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$base = 'http://127.0.0.1:5187'
$remote = 'git@github.com:PlatonovLex/virtual-office.git'
$proofDir = Get-ChildItem -LiteralPath (Join-Path $root 'qa\.runs') -Directory -Filter 'github-readiness-*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $proofDir) { throw 'No GitHub readiness evidence found.' }
$proofFile = Get-Item -LiteralPath (Join-Path $proofDir.FullName 'readiness.json')
if ($proofFile.LastWriteTime -lt (Get-Date).AddMinutes(-10) -or ($proofFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Readiness evidence must be recent and ordinary.'
}
$proof = Get-Content -LiteralPath $proofFile.FullName -Raw | ConvertFrom-Json
if ($proof.baseline.state -ne 'pass' -or $proof.baseline.baselineReady -ne $true -or $proof.baseline.clean -ne $true -or
    $proof.syntheticClone.state -ne 'pass' -or $proof.syntheticClone.sourcePreserved -ne $true -or
    $proof.githubRead.state -ne 'pass' -or $proof.githubRead.equalLocalBase -ne $true -or
    $proof.githubRead.remoteMain -ne $proof.baseline.localBase) { throw 'Git readiness is incomplete. Engineering remains disabled.' }
$git = Join-Path $env:ProgramFiles 'Git\cmd\git.exe'
if (-not (Test-Path -LiteralPath $git -PathType Leaf)) { throw 'Installed Git not found.' }
$head = & $git -C $root rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0 -or $head -ne $proof.baseline.localBase) { throw 'Local HEAD changed after readiness.' }
$branch = & $git -C $root symbolic-ref --short HEAD
if ($LASTEXITCODE -ne 0 -or $branch -ne 'main') { throw 'Unexpected source branch.' }
$fetch = @(& $git -C $root remote get-url --all origin); if ($LASTEXITCODE -ne 0) { throw 'Invalid source remote.' }
$push = @(& $git -C $root remote get-url --push --all origin); if ($LASTEXITCODE -ne 0 -or $fetch.Count -ne 1 -or $push.Count -ne 1 -or $fetch[0] -ne $remote -or $push[0] -ne $remote) { throw 'Unexpected registered origin.' }
$status = @(& $git --no-optional-locks -C $root status --porcelain=v1 --untracked-files=normal)
if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0) { throw 'Source changed after readiness. Do not enable an outdated baseline.' }
$rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
if (@($rt.runs | Where-Object status -eq 'running').Count) { throw 'A live model request is running. No config or restart.' }
$office = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
if (@($office.agents | Where-Object { $_.id -eq 'victor' -and $_.runtimeId -eq 'codex-cli-victor-v1' }).Count -ne 1) { throw 'Victor must first be permanently bound to Codex.' }
$file = Join-Path $root 'backend\data\engineering-projects.json'
$item = Get-Item -LiteralPath $file
if ($item.PSIsContainer -or $item.Length -gt 65536) { throw 'Invalid engineering configuration file.' }
# Reject reparse point files or ancestors, and preserve the existing exact project allowlist.
for ($p = $item; $null -ne $p; $p = if ($p -is [IO.FileInfo]) { $p.Directory } else { $p.Parent }) {
    if (($p.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Engineering config path is redirected.' }
}
$config = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
$e = $config.VirtualOffice.Engineering
$project = @($e.Projects | Where-Object { $_.Id -eq 'virtual-office' -and $_.RemoteUrl -eq $remote -and $_.BaseBranch -eq 'main' })
if ($project.Count -ne 1 -or -not $project[0].RepositoryPath -or -not ([IO.Path]::GetFullPath($project[0].RepositoryPath).Equals($root,[StringComparison]::OrdinalIgnoreCase))) { throw 'Registered project differs from verified source.' }
if ($e.Enabled -eq $false) { throw 'Engineering configuration is explicitly disabled; no implicit override.' }
$e | Add-Member -NotePropertyName AllowWorkspaceCreation -NotePropertyValue $true -Force
$e | Add-Member -NotePropertyName AllowDocumentEngineering -NotePropertyValue $true -Force
$temp = Join-Path $item.Directory.FullName ('engineering-projects-' + [guid]::NewGuid().ToString('N') + '.tmp')
$backup = Join-Path $item.Directory.FullName ('engineering-projects-' + [guid]::NewGuid().ToString('N') + '.bak')
$bytes = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Depth 12))
$stream = [IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
[IO.File]::Replace($temp,$file,$backup)
Write-Host 'Verified current GitHub baseline and enabled isolated workspaces plus the fixed documentation-only mode.'
& (Join-Path $PSScriptRoot 'Restart-Office.ps1') -UsePrepared
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
$cap = Invoke-RestMethod "$base/api/engineering/capabilities" -TimeoutSec 5
if ($health.build -ne 'V8.16' -or $cap.workspaceCreationEnabled -ne $true -or $cap.documentEngineering.available -ne $true) {
    throw 'Managed V8.16 did not confirm document capability. Do not dispatch a task.'
}
Write-Host 'READY: V8.16 document engineering is enabled. No AI request, workspace creation, file write, commit or push performed by this setup step.'
