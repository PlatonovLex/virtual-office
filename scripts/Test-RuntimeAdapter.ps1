$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Initialize-LocalSdk.ps1')
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'tests\RuntimeAdapterContract\RuntimeAdapterContract.csproj'
$artifacts = Join-Path $root '.dotnet-home\adapter-contract-v3'
& $env:VIRTUAL_OFFICE_DOTNET_EXE restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed.' }
& $env:VIRTUAL_OFFICE_DOTNET_EXE build $project --artifacts-path $artifacts --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Adapter test build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Filter RuntimeAdapterContract.dll -Recurse -File)
if ($dll.Count -ne 1) { throw 'Expected exactly one contract-test assembly.' }
& $env:VIRTUAL_OFFICE_DOTNET_EXE $dll[0].FullName
if ($LASTEXITCODE -ne 0) { throw 'Adapter contract tests failed.' }
