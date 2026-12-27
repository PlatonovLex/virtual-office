# One-time, user-initiated authorization/setup; never sends a model request.
# Runs in the normal Windows session so the managed launcher owns the real process.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$base = 'http://127.0.0.1:5187'
. (Join-Path $PSScriptRoot 'Configure-RuntimePaths.ps1')
$kittyHome = New-OfficeRuntimeDirectory (Join-Path $root 'backend\data\codex-kitty-home')
$samConfig = New-OfficeRuntimeDirectory (Join-Path $root 'backend\data\claude-sam-config')
Write-Host 'One-time setup: permanently activate Kitty (Codex) and Sam (Claude Code).'
Write-Host 'Separate native logins; Steve and Anna stay unchanged. No AI model requests.'
if (-not (Test-OfficeCredentialFile $kittyHome 'auth.json')) {
    Write-Host 'Kitty: sign into Codex in the native login flow.'
    & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Kitty -Login
}
if (-not (Test-OfficeCredentialFile $samConfig '.credentials.json')) {
    Write-Host 'Sam: sign into Claude Code in the native login flow.'
    & (Join-Path $PSScriptRoot 'Configure-Claude.ps1') -Sam -Login
}
if (-not (Test-OfficeCredentialFile $kittyHome 'auth.json') -or -not (Test-OfficeCredentialFile $samConfig '.credentials.json')) {
    throw 'Both independent login files are required. The current office is unchanged.'
}
# The existing managed launcher handles verified identity, idle drain, online backup, readiness and logs.
$health = $null; $rt = $null
try { $health = Invoke-RestMethod "$base/api/health" -TimeoutSec 3; $rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 3 } catch {}
function Has-Slot($snapshot,[string]$id) {
    return @($snapshot.providers | Where-Object { $_.id -eq $id -and $_.available -eq $true }).Count -eq 1
}
if (-not $health -or $health.build -ne 'V8.4' -or -not $rt -or -not (Has-Slot $rt 'codex-cli-kitty-v1') -or -not (Has-Slot $rt 'claude-code-sam-sonnet-v1')) {
    & (Join-Path $PSScriptRoot 'Restart-Office.ps1') -UsePrepared
}
$health = Invoke-RestMethod "$base/api/health" -TimeoutSec 5
$active = Get-Content -LiteralPath (Join-Path $root 'artifacts\office-host\active.json') -Raw | ConvertFrom-Json
if ($health.status -ne 'ok' -or $health.build -ne 'V8.4' -or $health.pid -ne $active.pid -or $health.managedInstance -ne $active.instance) {
    throw 'Managed V8.4 identity/readiness was not confirmed; no bindings changed.'
}
$rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
$targets = @(
    @{ Agent='kitty'; Runtime='codex-cli-kitty-v1'; Route='kitty-codex' },
    @{ Agent='sam'; Runtime='claude-code-sam-sonnet-v1'; Route='sam-claude' }
)
$before = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
foreach ($target in $targets) {
    if (-not (Has-Slot $rt $target.Runtime)) { throw "Separate runtime unavailable: $($target.Agent). No bindings changed." }
    $profile = @($before.agents | Where-Object id -eq $target.Agent)
    if ($profile.Count -ne 1 -or $profile[0].runtimeId -notin @('demo-script-v1',$target.Runtime)) { throw 'Unexpected employee binding; refusing to change it.' }
}
foreach ($target in $targets) {
    $profile = @($before.agents | Where-Object id -eq $target.Agent)[0]
    if ($profile.runtimeId -eq 'demo-script-v1') {
        $body = @{ agentId=$target.Agent } | ConvertTo-Json -Compress
        $bound = Invoke-RestMethod "$base/api/runtime/$($target.Route)/bind" -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 8
        if ($bound.id -ne $target.Agent -or $bound.runtimeId -ne $target.Runtime) { throw 'Binding was not confirmed; stop and inspect.' }
    }
}
$after = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
foreach ($id in @('steve','anna')) {
    $old = @($before.agents | Where-Object id -eq $id)[0]
    $new = @($after.agents | Where-Object id -eq $id)[0]
    if ($old.runtimeId -ne $new.runtimeId -or $old.contextId -ne $new.contextId) { throw "Unexpected change: $id" }
}
$ready = Invoke-RestMethod "$base/api/team-work/product-capabilities" -TimeoutSec 5
if (-not $ready.available) { throw 'Product workflow readiness not confirmed. Inspect the office; no model requests were made.' }
Write-Host 'Kitty and Sam are configured and bound. Reload the office and choose product review on a completed technical plan.'
Write-Host 'No model request was made. Actual provider availability/quota will be proven only on an explicitly requested run.'
