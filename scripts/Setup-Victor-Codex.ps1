# Explicit one-time authorization and permanent Victor binding, in the normal Windows session.
# No model request, Git operation, or engineering execution. No credential read/copy.
param([switch]$ForceLogin)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$base = 'http://127.0.0.1:5187'
$runtimeId = 'codex-cli-victor-v1'
. (Join-Path $PSScriptRoot 'Configure-RuntimePaths.ps1')
function Has-VictorSlot($snapshot) {
    return @($snapshot.providers | Where-Object { $_.id -eq $runtimeId -and $_.available -eq $true -and $_.isSimulation -eq $false }).Count -eq 1
}
function Get-VictorProfile($snapshot) {
    $profiles = @($snapshot.agents | Where-Object id -eq 'victor')
    if ($profiles.Count -ne 1 -or $profiles[0].runtimeId -notin @('demo-script-v1',$runtimeId)) {
        throw 'Unexpected Victor binding; refusing to replace an employee identity.'
    }
    return $profiles[0]
}

$health = $null; $rt = $null; $previous = $null
try { $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 3 } catch {}
if ($health) {
    if ($health.status -ne 'ok') { throw 'Existing service health is not confirmed.' }
    $previous = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
    [void](Get-VictorProfile $previous)
    $rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
    if (@($rt.runs | Where-Object { $_.agentId -eq 'victor' -and $_.status -eq 'running' }).Count) {
        throw 'Victor has active work. Wait until it finishes before changing native authorization.'
    }
}
Write-Host 'One-time setup: Victor (developer) uses separate OpenAI Codex authorization and personal context.'
Write-Host 'No model requests; current text-only slot cannot edit project files or push code.'
$victorHome = New-OfficeRuntimeDirectory (Join-Path $root 'backend\data\codex-victor-home')
if ($ForceLogin -or -not (Test-OfficeCredentialFile $victorHome 'auth.json')) {
    & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Victor -Login
}
if (-not (Test-OfficeCredentialFile $victorHome 'auth.json')) { throw 'Victor login file missing. No binding changed.' }

# The managed launcher handles service identity, idle drain, backup, build and readiness.
if (-not $health -or $health.build -ne 'V8.16' -or -not $rt -or -not (Has-VictorSlot $rt)) {
    & (Join-Path $PSScriptRoot 'Restart-Office.ps1') -UsePrepared
}
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
$active = Get-Content -LiteralPath (Join-Path $root 'artifacts\office-host\active.json') -Raw | ConvertFrom-Json
if ($health.status -ne 'ok' -or $health.build -ne 'V8.16' -or $health.pid -ne $active.pid -or $health.managedInstance -ne $active.instance) {
    throw 'Managed V8.16 identity/readiness was not confirmed; no binding changed.'
}
$rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
if (-not (Has-VictorSlot $rt)) { throw 'Victor runtime unavailable; no binding changed.' }
$before = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
$profile = Get-VictorProfile $before
if ($previous) {
    foreach ($employee in $previous.agents) {
        $matches = @($before.agents | Where-Object id -eq $employee.id)
        if ($matches.Count -ne 1 -or $matches[0].runtimeId -ne $employee.runtimeId -or $matches[0].contextId -ne $employee.contextId) {
            throw "Unexpected employee binding or context after startup: $($employee.id). No new binding attempted."
        }
    }
}
if ($profile.runtimeId -eq 'demo-script-v1') {
    $body = @{ agentId='victor' } | ConvertTo-Json -Compress
    $bound = Invoke-RestMethod "$base/api/runtime/victor-codex/bind" -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 8
    if ($bound.id -ne 'victor' -or $bound.runtimeId -ne $runtimeId -or $bound.contextId -ne $profile.contextId) {
        throw 'Victor binding or context preservation not confirmed; stop and inspect.'
    }
}
$after = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
foreach ($employee in $before.agents) {
    $matches = @($after.agents | Where-Object id -eq $employee.id)
    $expected = if ($employee.id -eq 'victor') { $runtimeId } else { $employee.runtimeId }
    if ($matches.Count -ne 1 -or $matches[0].runtimeId -ne $expected -or $matches[0].contextId -ne $employee.contextId) {
        throw "Unexpected binding or context after setup: $($employee.id)"
    }
}
Write-Host 'Victor is configured and bound to his own Codex slot. Reload the office; chat and text work can now be explicitly requested.'
Write-Host 'No model request was made. Quota, code editing, GitHub access and push are not confirmed by login.'
if (Test-Path -LiteralPath (Join-Path $root 'Test-Virtual-Office-GitHub.cmd') -PathType Leaf) {
    Write-Host 'Optional separate Git readiness check: Test-Virtual-Office-GitHub.cmd (no automatic invocation).'
}
