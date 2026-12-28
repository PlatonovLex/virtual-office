# Offline launcher deadline contract: parse the real launcher and run only two extracted
# functions against synthetic environment settings and a mock clock/API. No server or CLI.
$ErrorActionPreference = 'Stop'
$launcher = Join-Path (Split-Path $PSScriptRoot -Parent) 'scripts\Restart-Office.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($launcher,[ref]$tokens,[ref]$errors)
if ($errors.Count) { throw 'Restart-Office.ps1 parse failed.' }
foreach ($name in @('Assert-PrReviewTimeout','Wait-Idle')) {
    $definition = $ast.Find({ param($a) $a -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $name },$false)
    if (-not $definition) { throw "Missing launcher function: $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}
$key = 'VirtualOffice__Claude__PrReviewTimeoutSeconds'
$previous = [Environment]::GetEnvironmentVariable($key,'Process')
try {
    foreach ($value in @($null,'90','120','240')) {
        [Environment]::SetEnvironmentVariable($key,$value,'Process')
        Assert-PrReviewTimeout
    }
    foreach ($value in @('89','241','0','-1','NaN','90.5','+90',' 90')) {
        [Environment]::SetEnvironmentVariable($key,$value,'Process')
        $rejected = $false
        try { Assert-PrReviewTimeout } catch { $rejected = $_.Exception.Message -like 'Invalid VirtualOffice__Claude__PrReviewTimeoutSeconds:*' }
        if (-not $rejected) { throw "Invalid timeout accepted: $value" }
    }
    Write-Host 'PASS launcher timeout syntax/bounds; missing and allowed values pass, invalid explicit overrides fail before takeover.'
} finally {
    [Environment]::SetEnvironmentVariable($key,$previous,'Process')
}

# No actual waits. These mocks can only be used by the extracted Wait-Idle function.
$base = 'http://synthetic-fixture.invalid'
$script:epoch = [datetime]'2025-01-01T00:00:00'
$script:elapsed = 0.0
$script:busySeconds = 260
function Get-Date { return $script:epoch.AddSeconds($script:elapsed) }
function Start-Sleep([int]$Milliseconds) { $script:elapsed += $Milliseconds / 1000.0 }
function Invoke-RestMethod([string]$Uri,[int]$TimeoutSec) {
    if ($Uri -ne "$base/api/runtime" -or $TimeoutSec -ne 3) { throw 'Unexpected synthetic API request.' }
    return @{ runs = @(@{ status = if ($script:elapsed -lt $script:busySeconds) { 'running' } else { 'succeeded' } }) }
}
Wait-Idle
if ($script:elapsed -ne 260) { throw 'PR long run did not drain after synthetic 260s.' }
$script:elapsed = 0.0
$script:busySeconds = 360
$rejected = $false
try { Wait-Idle } catch { $rejected = $_.Exception.Message -like '*Current server was not stopped.' }
if (-not $rejected -or $script:elapsed -ne 330) { throw 'Idle preflight failed to enforce a bounded 330s wait.' }
Write-Host 'PASS launcher preflight waits for a full PR model+verification window, then fails safely after 330s.'

# Inspect exact WaitForExit branches without executing any process or shutdown request.
$calls = @($ast.FindAll({ param($a) $a -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and $a.Member.Value -eq 'WaitForExit' },$true))
$existing = @($calls | Where-Object { $_.Expression.Extent.Text -eq '$existing' -and $_.Arguments[0].Value -eq 1200000 })
$child = @($calls | Where-Object { $_.Expression.Extent.Text -eq '$child' -and $_.Arguments[0].Value -eq 1200000 })
if ($existing.Count -ne 1 -or $child.Count -ne 1) { throw 'Expected bounded 1200s managed drain for both existing and new host.' }
if ($ast.Extent.Text -match 'Stop-Process\s+-Id\s+\$child\.Id') { throw 'New managed child is still forcibly stopped on timeout.' }
Write-Host 'PASS managed shutdown waits 1200s for complete revision dispatch drain; new managed process is never force-killed on startup failure.'
Write-Host 'All deadline checks are synthetic: no real server, provider, credentials, or network.'
