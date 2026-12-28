# Offline GitHub PR gateway contract, never uses actual CLI, repository, credentials or API.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$run = Join-Path $PSScriptRoot ('.runs\github-pr-contract-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'tests\GitHubPullRequestContract\GitHubPullRequestContract.csproj'
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'GitHub PR contract restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'GitHub PR contract build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'GitHubPullRequestContract.dll')
if ($dll.Count -ne 1) { throw 'Expected one disposable GitHub PR contract DLL.' }
& $dotnet $dll[0].FullName
$result = $LASTEXITCODE
Write-Host "GitHub PR contract evidence: $run"
exit $result
