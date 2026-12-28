# Dot-source to prepare project-local .NET SDK and NuGet settings. No system installation or PATH changes outside this process.
$voRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$voScratch = Join-Path $voRoot '.dotnet-home'
$voCandidate = if ($env:VIRTUAL_OFFICE_DOTNET_ROOT) { Join-Path $env:VIRTUAL_OFFICE_DOTNET_ROOT 'dotnet.exe' } else { Join-Path $voRoot '..\todo-planner\artifacts\dotnet-sdk-10.0.405\dotnet.exe' }
$voSystem = Get-Command dotnet -ErrorAction SilentlyContinue
$voDotnet = $null
if ($env:VIRTUAL_OFFICE_DOTNET_ROOT) {
    if (-not (Test-Path -LiteralPath $voCandidate -PathType Leaf)) { throw 'VIRTUAL_OFFICE_DOTNET_ROOT does not contain dotnet.exe.' }
    $voDotnet = (Resolve-Path -LiteralPath $voCandidate).Path
} elseif ($voSystem -and ((& $voSystem.Source --list-sdks) | Where-Object { $_ -match '^10\.' })) {
    $voDotnet = $voSystem.Source
} elseif (Test-Path -LiteralPath $voCandidate -PathType Leaf) {
    $voDotnet = (Resolve-Path -LiteralPath $voCandidate).Path
}
if (-not $voDotnet -or -not ((& $voDotnet --list-sdks) | Where-Object { $_ -match '^10\.' })) { throw '.NET 10 SDK not found. Set VIRTUAL_OFFICE_DOTNET_ROOT to an existing SDK directory.' }
New-Item -ItemType Directory -Path $voScratch,(Join-Path $voScratch 'app-data'),(Join-Path $voRoot '.packages') -Force | Out-Null
$env:PATH = (Split-Path -Parent $voDotnet) + [IO.Path]::PathSeparator + $env:PATH
$env:VIRTUAL_OFFICE_DOTNET_EXE = $voDotnet
$env:DOTNET_ROOT = Split-Path -Parent $voDotnet
$env:DOTNET_CLI_HOME = $voScratch
$env:APPDATA = Join-Path $voScratch 'app-data'
$env:TEMP = $voScratch
$env:TMP = $voScratch
$env:NUGET_PACKAGES = Join-Path $voRoot '.packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $voScratch 'http-cache'
$env:NUGET_SCRATCH = Join-Path $voScratch 'nuget-scratch'
$env:NUGET_CERT_REVOCATION_MODE = 'offline'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$voFeed = if ($env:VIRTUAL_OFFICE_NUGET_FEED) { $env:VIRTUAL_OFFICE_NUGET_FEED } else { Join-Path $voRoot '..\todo-planner\artifacts\verification\feed' }
if (-not (Test-Path -LiteralPath $voFeed -PathType Container)) { throw 'Offline NuGet feed not found. Set VIRTUAL_OFFICE_NUGET_FEED to a folder of .nupkg files.' }
$voFeed = (Resolve-Path -LiteralPath $voFeed).Path
$voEscapedFeed = [System.Security.SecurityElement]::Escape($voFeed)
# Parallel disposable QA/managed builds must never interleave writes to the same XML.
$env:VIRTUAL_OFFICE_NUGET_CONFIG = Join-Path $voScratch ('offline-' + [Guid]::NewGuid().ToString('N') + '.nuget.config')
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear/><add key="local-cache" value="$voEscapedFeed"/></packageSources></configuration>
"@ | Set-Content -LiteralPath $env:VIRTUAL_OFFICE_NUGET_CONFIG -Encoding UTF8
Write-Output "Virtual Office SDK: $(& $voDotnet --version); offline feed: $voFeed"
