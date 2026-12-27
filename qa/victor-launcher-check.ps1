# Offline Victor launcher verification. Runs metadata-only Configure-Codex against disposable
# paths with a non-executable stand-in file; never uses real CLI, login, production DB or service.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
foreach ($name in @('Configure-Codex.ps1','Configure-RuntimePaths.ps1','Setup-Victor-Codex.ps1','Start-Office.ps1','Restart-Office.ps1')) {
    $tokens = $null; $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root "scripts\$name"),[ref]$tokens,[ref]$errors)
    if ($errors.Count) { throw "PowerShell parse failed: $name" }
}
$run = (New-Item -ItemType Directory -Path (Join-Path $root ('qa\.runs\victor-launcher-' + [guid]::NewGuid().ToString('N')))).FullName
$scripts = (New-Item -ItemType Directory -Path (Join-Path $run 'scripts')).FullName
Copy-Item -LiteralPath (Join-Path $root 'scripts\Configure-Codex.ps1') -Destination $scripts
Copy-Item -LiteralPath (Join-Path $root 'scripts\Configure-RuntimePaths.ps1') -Destination $scripts
$exe = Join-Path $run 'codex.exe'
Set-Content -LiteralPath $exe -Value 'Metadata fixture only, never executed.' -Encoding ASCII
$envKeys = @('VIRTUAL_OFFICE_CODEX_EXE','VirtualOffice__Codex__Enabled','VirtualOffice__KittyCodex__Enabled')
$envKeys += @('Enabled','Executable','Home','WorkingDirectory' | ForEach-Object { "VirtualOffice__VictorCodex__$_" })
$old = @{}
foreach ($key in $envKeys) { $old[$key]=[Environment]::GetEnvironmentVariable($key,'Process') }
try {
    $env:VIRTUAL_OFFICE_CODEX_EXE = $exe
    $env:VirtualOffice__Codex__Enabled = 'anna-test-sentinel'
    $env:VirtualOffice__KittyCodex__Enabled = 'kitty-test-sentinel'
    $configure = Join-Path $scripts 'Configure-Codex.ps1'
    & $configure -Victor
    if ($env:VirtualOffice__VictorCodex__Enabled -ne 'false') { throw 'Victor unexpectedly enabled without separate credential metadata.' }
    $fixtureHome = Join-Path $run 'backend\data\codex-victor-home'
    $workspace = Join-Path $run 'backend\data\codex-victor-workspace'
    if ($env:VirtualOffice__VictorCodex__Home -ne $fixtureHome -or $env:VirtualOffice__VictorCodex__WorkingDirectory -ne $workspace -or
        (Get-ChildItem -LiteralPath $workspace -Force | Select-Object -First 1)) { throw 'Victor paths not isolated.' }
    # A completely synthetic credential marker, not a usable authorization token.
    Set-Content -LiteralPath (Join-Path $fixtureHome 'auth.json') -Value '{}' -Encoding ASCII
    & $configure -Victor
    if ($env:VirtualOffice__VictorCodex__Enabled -ne 'true') { throw 'Victor own credential metadata not recognized.' }
    if ($env:VirtualOffice__Codex__Enabled -ne 'anna-test-sentinel' -or $env:VirtualOffice__KittyCodex__Enabled -ne 'kitty-test-sentinel') { throw 'Other slots changed.' }
    $refused = $false
    try { & $configure -Victor -Kitty } catch { $refused = $true }
    if (-not $refused) { throw 'Multiple employee slot switches accepted.' }
    Set-Content -LiteralPath (Join-Path $workspace 'not-empty.txt') -Value 'fixture' -Encoding ASCII
    $refused = $false
    try { & $configure -Victor } catch { $refused = $true }
    if (-not $refused -or $env:VirtualOffice__VictorCodex__Enabled -ne 'false') { throw 'Nonempty workspace accepted.' }
    Write-Host 'PASS Victor launcher: scripts parse, absent own credential metadata disables slot, separate paths enable only Victor, dual switches and nonempty workspace blocked.'
    Write-Host "Disposable metadata fixture: $run. No real auth, CLI, web, production server or model calls."
} finally {
    foreach ($key in $envKeys) { [Environment]::SetEnvironmentVariable($key,$old[$key],'Process') }
}
