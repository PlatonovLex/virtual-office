# Enable PR-first publication capability in the ordinary Windows session. No commit, push or PR in this setup step.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$base = 'http://127.0.0.1:5187'
$gh = @((Join-Path $env:ProgramFiles 'GitHub CLI\gh.exe'))
if (${env:ProgramFiles(x86)}) { $gh += Join-Path ${env:ProgramFiles(x86)} 'GitHub CLI\gh.exe' }
$gh = @($gh | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
if ($gh.Count -ne 1) { throw 'Expected exactly one GitHub CLI installation in Program Files. Install and authenticate gh first.' }
$ghItem = Get-Item -LiteralPath $gh[0]
for ($p=$ghItem; $null -ne $p; $p=if($p -is [IO.FileInfo]){$p.Directory}else{$p.Parent}) {
    if (($p.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'GitHub CLI path is redirected.' }
}
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
if ($health.build -in @('V8.11','V8.12','V8.13','V8.14','V8.15','V8.16')) {
    $cap = Invoke-RestMethod "$base/api/engineering/capabilities" -TimeoutSec 5
    if ($cap.documentPublication.available -eq $true) { Write-Host 'READY: publication capability already available. Use the managed restart for upgrades.'; return }
    if ($cap.documentPublication.automatic -eq $true) { throw 'Publication automation already armed. Pause before changing the host.' }
}
if ($health.build -notin @('V8.9','V8.10','V8.11','V8.12','V8.13','V8.14','V8.15','V8.16') -or $health.status -ne 'ok') { throw 'Unexpected active office version.' }
$runtime = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
if (@($runtime.runs | Where-Object status -eq 'running').Count) { throw 'An AI request is active. No configuration change or restart.' }
$office = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
if (@($office.agents | Where-Object { $_.id -eq 'victor' -and $_.runtimeId -eq 'codex-cli-victor-v1' }).Count -ne 1) { throw 'Fixed Victor binding required.' }
$path = Join-Path $root 'backend\data\engineering-projects.json'
$item = Get-Item -LiteralPath $path
if ($item.PSIsContainer -or $item.Length -gt 65536) { throw 'Invalid engineering configuration.' }
for ($p=$item; $null -ne $p; $p=if($p -is [IO.FileInfo]){$p.Directory}else{$p.Parent}) {
    if (($p.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Engineering config path is redirected.' }
}
$config = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
$e = $config.VirtualOffice.Engineering
if ($e.Enabled -eq $false -or $e.AllowWorkspaceCreation -ne $true -or $e.AllowDocumentEngineering -ne $true) { throw 'Existing document engineering opt-in required.' }
$project = @($e.Projects | Where-Object { $_.Id -eq 'virtual-office' -and $_.BaseBranch -eq 'main' -and $_.RemoteUrl -eq 'git@github.com:PlatonovLex/virtual-office.git' })
if ($project.Count -ne 1 -or -not $project[0].RepositoryPath -or -not ([IO.Path]::GetFullPath($project[0].RepositoryPath).Equals($root,[StringComparison]::OrdinalIgnoreCase))) { throw 'Registered project does not match.' }
# PR is the source of truth. Do not arm or rely on the superseded local-only review flow.
$e | Add-Member -NotePropertyName AllowDocumentReview -NotePropertyValue $false -Force
$e | Add-Member -NotePropertyName AllowDocumentPublication -NotePropertyValue $true -Force
$e | Add-Member -NotePropertyName GitHubCliExecutable -NotePropertyValue $ghItem.FullName -Force
$temp = Join-Path $item.Directory.FullName ('engineering-projects-publication-' + [guid]::NewGuid().ToString('N') + '.tmp')
$backup = Join-Path $item.Directory.FullName ('engineering-projects-publication-' + [guid]::NewGuid().ToString('N') + '.bak')
$bytes = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Depth 12))
$stream = [IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
[IO.File]::Replace($temp,$path,$backup)
& (Join-Path $PSScriptRoot 'Restart-Office.ps1') -UsePrepared
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
$cap = Invoke-RestMethod "$base/api/engineering/capabilities" -TimeoutSec 5
if ($health.build -ne 'V8.16' -or $cap.documentPublication.available -ne $true -or $cap.documentPublication.automatic -eq $true) {
    throw 'Expected managed V8.16 publication capability with automation off. No publication authorized.'
}
Write-Host 'READY: V8.16 GitHub publication capability enabled. Automatic dispatch remains off until explicit owner activation and authenticated repository preflight. No AI, commit, push or PR performed.'
