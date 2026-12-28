# Disposable native Git fixture checks for the bounded multi-file source gateway.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$git = Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
$run = Join-Path $PSScriptRoot ('.runs\code-gateway-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'tests\EngineeringCodeGatewayContract\EngineeringCodeGatewayContract.csproj'
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Scoped code gateway restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Scoped code gateway build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'EngineeringCodeGatewayContract.dll')
if ($dll.Count -ne 1) { throw 'Expected one disposable code gateway contract DLL.' }
& $dotnet $dll[0].FullName $run $git.Source
$result = $LASTEXITCODE
Write-Host "Code gateway QA evidence: $run"
exit $result
