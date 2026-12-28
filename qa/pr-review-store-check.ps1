# Disposable SQLite PR review state/lease/recovery contract; no Git, external requests or provider calls.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$run = Join-Path $PSScriptRoot ('.runs\pr-review-store-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'tests\EngineeringPrReviewStoreContract\EngineeringPrReviewStoreContract.csproj'
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'PR review store contract restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'PR review store contract build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'EngineeringPrReviewStoreContract.dll')
if ($dll.Count -ne 1) { throw 'Expected one disposable PR review store contract binary.' }
& $dotnet $dll[0].FullName $run (Join-Path $root 'backend\schema.sql')
$result = $LASTEXITCODE
Write-Output "PR review store evidence: $run"
exit $result
