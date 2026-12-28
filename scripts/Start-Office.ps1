param([switch]$NoRun, [switch]$ClaudeCode, [switch]$Codex)
$ErrorActionPreference = 'Stop'
$originalAppData = $env:APPDATA
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
. (Join-Path $PSScriptRoot 'Initialize-LocalSdk.ps1')
$project = Join-Path $PSScriptRoot '..\backend\VirtualOffice.Api.csproj'
& $env:VIRTUAL_OFFICE_DOTNET_EXE restore $project --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed.' }
& $env:VIRTUAL_OFFICE_DOTNET_EXE build $project --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Backend build failed.' }
if (-not $NoRun) {
    if ($ClaudeCode) {
        . (Join-Path $PSScriptRoot 'Configure-Claude.ps1')
        # Restore the original user environment after offline SDK build, so CLI auth/session storage is
        # resolved through the user's installed Claude Code rather than the isolated SDK home.
        $env:APPDATA = $originalAppData
        $env:TEMP = $originalTemp
        $env:TMP = $originalTmp
        Write-Host 'Claude Code available for explicit Steve runs only. Sign in with claude auth login if required. No automatic provider calls.'
        try { & (Join-Path $PSScriptRoot 'Configure-Claude.ps1') -Sam }
        catch { $env:VirtualOffice__SamClaude__Enabled = 'false'; Write-Warning 'Optional Sam slot could not be prepared. Steve remains available.' }
        try { & (Join-Path $PSScriptRoot 'Configure-Claude.ps1') -Foxy }
        catch { $env:VirtualOffice__FoxyClaude__Enabled = 'false'; Write-Warning 'Optional Foxy slot could not be prepared. Steve and Sam remain available.' }
    }
    if ($Codex) {
        $env:APPDATA = $originalAppData
        $env:TEMP = $originalTemp
        $env:TMP = $originalTmp
        . (Join-Path $PSScriptRoot 'Configure-Codex.ps1')
        try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Kitty }
        catch { $env:VirtualOffice__KittyCodex__Enabled = 'false'; Write-Warning 'Optional Kitty slot could not be prepared. Anna remains available.' }
        try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Victor }
        catch { $env:VirtualOffice__VictorCodex__Enabled = 'false'; Write-Warning 'Optional Victor slot could not be prepared. Anna and Kitty remain unchanged.' }
    }
    & $env:VIRTUAL_OFFICE_DOTNET_EXE run --project $project --no-build --no-restore
    exit $LASTEXITCODE
}
