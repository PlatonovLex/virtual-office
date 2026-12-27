param([switch]$NegativeOnly)
# Disposable engineering document test. Never use real source, database, credentials or Git remote.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'scripts\Initialize-LocalSdk.ps1')
$dotnet = $env:VIRTUAL_OFFICE_DOTNET_EXE
$git = Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
$run = Join-Path $PSScriptRoot ('.runs\document-gateway-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$artifacts = Join-Path $run 'artifacts'
$project = Join-Path $root 'tests\EngineeringDocumentContract\EngineeringDocumentContract.csproj'
& $dotnet restore $project --artifacts-path $artifacts --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Document gateway contract restore failed.' }
& $dotnet build $project --artifacts-path $artifacts --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Document gateway contract build failed.' }
$dll = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -File -Filter 'EngineeringDocumentContract.dll')
if ($dll.Count -ne 1) { throw 'Expected one disposable document contract DLL.' }
$args = @($dll[0].FullName, $run, $git.Source)
if ($NegativeOnly) { $args += '--negative-only' }
& $dotnet @args
$result = $LASTEXITCODE
Write-Host "Document gateway evidence: $run"
exit $result
