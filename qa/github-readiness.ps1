param([switch]$ProbeGitHub)
$ErrorActionPreference = 'Stop'
# Explicit optional network consent. No provider, production database or repo write.
$node = Get-Command node.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $node) { throw 'Node.js is required for this readiness check.' }
$script = Join-Path $PSScriptRoot 'github-readiness.mjs'
if ($ProbeGitHub) { & $node.Source $script '--probe-github' }
else { & $node.Source $script }
exit $LASTEXITCODE
