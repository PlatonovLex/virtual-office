# Disposable SQLite state-machine test. No native Git, AI or network.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$run = Join-Path $PSScriptRoot ('.runs\code-store-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'tests\EngineeringCodeStoreContract\EngineeringCodeStoreContract.csproj'
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Code store restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Code store build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'EngineeringCodeStoreContract.dll')
if ($dll.Count -ne 1) { throw 'Expected one code store binary.' }
& $dotnet $dll[0].FullName $run (Join-Path $root 'backend\schema.sql')
$result = $LASTEXITCODE
Write-Output "Code store evidence: $run"
exit $result
