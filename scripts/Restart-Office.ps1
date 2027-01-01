param([switch]$PrepareOnly, [switch]$UsePrepared)
# Managed production launcher. No provider invocation, no new credentials, no arbitrary process killing.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$backend = (Resolve-Path (Join-Path $root 'backend')).Path
$project = Join-Path $backend 'VirtualOffice.Api.csproj'
$database = Join-Path $backend 'data\virtual-office.db'
$hostDir = (New-Item -ItemType Directory -Path (Join-Path $root 'artifacts\office-host') -Force).FullName
$releases = (New-Item -ItemType Directory -Path (Join-Path $hostDir 'releases') -Force).FullName
$activePath = Join-Path $hostDir 'active.json'
$preparedPath = Join-Path $hostDir 'prepared.json'
$statusPath = Join-Path $hostDir 'status.json'
$base = 'http://127.0.0.1:5187'
$instance = [guid]::NewGuid().ToString('N')
$encoding = New-Object System.Text.UTF8Encoding($false)
$lock = $null
$child = $null
$stopRequest = $null
$phase = 'preparing'
function Write-State([string]$state, [string]$message) {
    $record = [ordered]@{state=$state; message=$message; time=(Get-Date).ToString('o'); instance=$instance; phase=$phase}
    [IO.File]::WriteAllText($statusPath, ($record | ConvertTo-Json -Compress), $encoding)
    Write-Host "$state - $message"
}
function Read-Json([string]$file) { if (Test-Path -LiteralPath $file -PathType Leaf) { Get-Content -LiteralPath $file -Raw | ConvertFrom-Json } }
function Get-SourceDigest {
    # Backend source is currently flat. Include schema, project and SDK pin, not runtime data.
    $files = @(Get-ChildItem -LiteralPath $backend -File | Where-Object { $_.Extension -in @('.cs','.csproj','.sql','.mjs') } | Sort-Object Name)
    $files += Get-Item -LiteralPath (Join-Path $root 'global.json')
    $body = ($files | ForEach-Object { $_.Name + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join ';'
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($body))).Replace('-','') } finally { $sha.Dispose() }
}
function Get-ReleaseExe([string]$id) {
    if ($id -notmatch '^[a-f0-9]{32}$') { throw 'Invalid release ID.' }
    Join-Path (Join-Path $releases $id) 'bin\VirtualOffice.Api\debug\VirtualOffice.Api.exe'
}
function Get-Health {
    try { Invoke-RestMethod "$base/api/health" -TimeoutSec 2 -ErrorAction Stop } catch { $null }
}
function Get-ListenerIds {
    $ids = @()
    try { $ids = @(Get-NetTCPConnection -LocalPort 5187 -State Listen -ErrorAction Stop | Select-Object -ExpandProperty OwningProcess -Unique) } catch {}
    if (-not $ids.Count) {
        $ids = @(& "$env:SystemRoot\System32\netstat.exe" -ano -p tcp | ForEach-Object {
            if ($_ -match '^\s*TCP\s+\S+:5187\s+\S+\s+LISTENING\s+(\d+)\s*$') { [int]$Matches[1] }
        } | Sort-Object -Unique)
    }
    return $ids
}
function Assert-Providers($rt) {
    foreach ($id in @('claude-code-sonnet-v1','codex-cli-v1')) {
        if (-not @($rt.providers | Where-Object { $_.id -eq $id -and $_.available -eq $true }).Count) {
            throw "Required provider unavailable: $id"
        }
    }
}
function Assert-PrReviewTimeout {
    # Validate any explicit env override before stopping the old server, using the same bounds
    # and integer syntax as the adapter. Missing uses the backend's 240s default.
    $value = [Environment]::GetEnvironmentVariable('VirtualOffice__Claude__PrReviewTimeoutSeconds','Process')
    if ($null -eq $value) { return }
    $seconds = 0
    if (-not [int]::TryParse($value,[Globalization.NumberStyles]::None,[Globalization.CultureInfo]::InvariantCulture,[ref]$seconds) -or
        $seconds -lt 90 -or $seconds -gt 240) {
        throw 'Invalid VirtualOffice__Claude__PrReviewTimeoutSeconds: expected an integer from 90 through 240. Current server was not stopped.'
    }
}
function Wait-Idle {
    # A pinned PR review may use 240s of model time, then final verification and persistence.
    # The maximum review work lease is 330s. Give a claimed run that full window to finish.
    $until = (Get-Date).AddSeconds(330)
    do {
        $rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 3
        if (-not @($rt.runs | Where-Object { $_.status -eq 'running' }).Count) { return }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $until)
    throw 'A model request is still in progress. Current server was not stopped.'
}
try {
    # Separate launcher exclusion lock; never touch the SQLite owner lock.
    $lock = [IO.File]::Open((Join-Path $hostDir 'restart.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    Write-State 'working' 'Preparing release; existing server stays online.'
    $originalAppData = $env:APPDATA; $originalTemp = $env:TEMP; $originalTmp = $env:TMP
    . (Join-Path $PSScriptRoot 'Initialize-LocalSdk.ps1')
    $digest = Get-SourceDigest
    $prepared = Read-Json $preparedPath
    $reuse = $false
    if ($UsePrepared -and $prepared -and $prepared.digest -eq $digest -and $prepared.instance -match '^[a-f0-9]{32}$') {
        $candidate = Get-ReleaseExe $prepared.instance
        if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and
            (Get-FileHash -LiteralPath (Join-Path (Split-Path $candidate) 'VirtualOffice.Api.dll') -Algorithm SHA256).Hash -eq $prepared.dllHash) {
            $instance = $prepared.instance; $reuse = $true
        }
    }
    $release = Join-Path $releases $instance
    $exe = Get-ReleaseExe $instance
    if (-not $reuse) {
        & $env:VIRTUAL_OFFICE_DOTNET_EXE restore $project --artifacts-path $release --configfile $env:VIRTUAL_OFFICE_NUGET_CONFIG -p:NuGetAudit=false --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed. The current server was not stopped.' }
        & $env:VIRTUAL_OFFICE_DOTNET_EXE build $project --artifacts-path $release --no-restore --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Build failed. The current server was not stopped.' }
        if ((Get-SourceDigest) -ne $digest) { throw 'Sources changed during build. Run again.' }
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected backend executable missing.' }
        $dllHash = (Get-FileHash -LiteralPath (Join-Path (Split-Path $exe) 'VirtualOffice.Api.dll') -Algorithm SHA256).Hash
        [IO.File]::WriteAllText($preparedPath,(@{instance=$instance;digest=$digest;dllHash=$dllHash}|ConvertTo-Json -Compress),$encoding)
    }
    if ($PrepareOnly) { Write-State 'prepared' 'Release built successfully; server unchanged.'; return }

    # Preflight both installed CLI paths, but never invoke the AI or read tokens.
    $env:APPDATA=$originalAppData; $env:TEMP=$originalTemp; $env:TMP=$originalTmp
    Assert-PrReviewTimeout
    . (Join-Path $PSScriptRoot 'Configure-Claude.ps1')
    . (Join-Path $PSScriptRoot 'Configure-Codex.ps1')
    # PO/PM are separate optional native accounts. Missing login or invalid optional paths must
    # never stop existing Steve/Anna or fall back to their identity. Do not invoke login here.
    try { & (Join-Path $PSScriptRoot 'Configure-Claude.ps1') -Sam }
    catch { $env:VirtualOffice__SamClaude__Enabled = 'false'; Write-Warning 'Optional Sam slot could not be prepared. Steve remains available.' }
    try { & (Join-Path $PSScriptRoot 'Configure-Claude.ps1') -Foxy }
    catch { $env:VirtualOffice__FoxyClaude__Enabled = 'false'; Write-Warning 'Optional Foxy slot could not be prepared. Steve and Sam remain available.' }
    try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Kitty }
    catch { $env:VirtualOffice__KittyCodex__Enabled = 'false'; Write-Warning 'Optional Kitty slot could not be prepared. Anna remains available.' }
    try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Victor }
    catch { $env:VirtualOffice__VictorCodex__Enabled = 'false'; Write-Warning 'Optional Victor slot could not be prepared. Anna and Kitty remain unchanged.' }
    try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Luis }
    catch { $env:VirtualOffice__LuisCodex__Enabled = 'false'; Write-Warning 'Optional Luis slot unavailable.' }
    try { & (Join-Path $PSScriptRoot 'Configure-Codex.ps1') -Squirry }
    catch { $env:VirtualOffice__SquirryCodex__Enabled = 'false'; Write-Warning 'Optional Squirry slot unavailable.' }
    $node = Get-Command node.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($node) { $env:VirtualOffice__QaNode = $node.Source }
    # Configure-Codex is dot-sourced and uses its own $exe variable; restore the backend path.
    $exe = Get-ReleaseExe $instance
    $env:ASPNETCORE_URLS=$base
    $env:VirtualOffice__DbPath=$database
    $env:VirtualOffice__FrontendPath=(Resolve-Path (Join-Path $root 'frontend')).Path
    $phase='takeover'
    $health = Get-Health
    $listeners = @(Get-ListenerIds)
    $previousBindings = @{}
    $existing = $null
    $oldRequest = $null
    if ($health -or $listeners.Count) {
        if (-not $health -or $health.status -ne 'ok' -or $listeners.Count -ne 1) { throw 'Cannot safely identify the server on port 5187. No process stopped.' }
        $existing = Get-Process -Id $listeners[0] -ErrorAction Stop
        $existingPath = $existing.Path
        $legacyExe = Join-Path $backend 'bin\Debug\net10.0\VirtualOffice.Api.exe'
        $legacy = $existingPath -and $existingPath.Equals($legacyExe,[StringComparison]::OrdinalIgnoreCase)
        $active = Read-Json $activePath
        $managed = $false
        if ($active -and $active.instance -match '^[a-f0-9]{32}$' -and $active.pid -eq $existing.Id -and $health.managedInstance -eq $active.instance) {
            $managedExe = Get-ReleaseExe $active.instance
            $managed = $existingPath -and $existingPath.Equals($managedExe,[StringComparison]::OrdinalIgnoreCase) -and $health.pid -eq $existing.Id
            if ($managed) { $oldRequest = Join-Path (Join-Path $releases $active.instance) 'shutdown.request' }
        }
        if (-not ($legacy -or $managed)) { throw 'Port belongs to an unverified process. Refusing to stop it.' }
        $snapshot = Invoke-RestMethod "$base/api/office" -TimeoutSec 5
        foreach ($a in $snapshot.agents) { $previousBindings[$a.id] = $a.runtimeId }
        if (-not $previousBindings.ContainsKey('steve') -or -not $previousBindings.ContainsKey('anna')) { throw 'Existing API is not the expected office.' }
        $rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 3
        if ($rt.enabled) { [void](Invoke-RestMethod "$base/api/runtime/stop" -Method POST -ContentType 'application/json' -Body '{}' -TimeoutSec 5) }
        Write-State 'working' 'Waiting for active employee reply to finish.'
        Wait-Idle
    }
    if (Test-Path -LiteralPath $database -PathType Leaf) {
        $phase='backup'
        $backup = Join-Path (Split-Path $database) "backup-before-managed-$([guid]::NewGuid().ToString('N')).db"
        $node = Get-Command node.exe -ErrorAction Stop
        & $node.Source (Join-Path $PSScriptRoot 'backup-office-db.mjs') $database $backup
        if ($LASTEXITCODE -ne 0) { throw 'Database backup failed; existing server not stopped.' }
    }
    if ($existing) {
        $phase='stopping'
        if ($oldRequest) {
            $stopRequest=$oldRequest
            [IO.File]::WriteAllText($oldRequest,'stop',$encoding)
            # One bounded revision can hold the gate through two model calls, exact verification,
            # a fast-forward push and the new COMMENT. Never interrupt those stages.
            if (-not $existing.WaitForExit(1200000)) {
                Remove-Item -LiteralPath $oldRequest -ErrorAction SilentlyContinue
                $stopRequest=$null
                throw 'Managed stop timed out; no process forcibly killed.'
            }
        } else {
            # First takeover from the old console app: only the exact apphost, verified port and idle dispatcher.
            Wait-Idle
            $currentIds=@(Get-ListenerIds)
            $existing.Refresh()
            if ($existing.HasExited -or $currentIds.Count -ne 1 -or $currentIds[0] -ne $existing.Id -or
                -not $existing.Path.Equals($legacyExe,[StringComparison]::OrdinalIgnoreCase)) {
                throw 'Legacy process changed during takeover; refusing to stop.'
            }
            Stop-Process -Id $existing.Id -ErrorAction Stop
            if (-not $existing.WaitForExit(15000)) { throw 'Legacy server did not exit.' }
        }
    }
    if (@(Get-ListenerIds).Count -or (Get-Health)) { throw 'Port 5187 still occupied; no second server started.' }
    $phase='starting'
    # A new start always has a unique marker, even when reusing a prepared build.
    $runId=[guid]::NewGuid().ToString('N')
    $shutdownFile=Join-Path $release 'shutdown.request'
    if (Test-Path -LiteralPath $shutdownFile) { throw 'Prepared release already used; build a fresh release.' }
    $env:VirtualOffice__ManagedHost__Instance=$instance
    $env:VirtualOffice__ManagedHost__ShutdownFile=$shutdownFile
    $child = Start-Process -FilePath $exe -WorkingDirectory $backend -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $release "server-$runId.stdout.log") `
        -RedirectStandardError (Join-Path $release "server-$runId.stderr.log")
    $deadline=(Get-Date).AddSeconds(35)
    do {
        $child.Refresh()
        if ($child.HasExited) { throw "New backend exited $($child.ExitCode). See server logs in $release." }
        $newHealth=Get-Health
        if ($newHealth -and $newHealth.status -eq 'ok' -and $newHealth.managedInstance -eq $instance -and $newHealth.pid -eq $child.Id) { break }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $deadline)
    if (-not $newHealth -or $newHealth.managedInstance -ne $instance -or $newHealth.pid -ne $child.Id) { throw 'New server health check timed out.' }
    $fresh=Invoke-RestMethod "$base/api/office" -TimeoutSec 5
    if ($null -eq $fresh.PSObject.Properties['ownerChatTurns']) { throw 'Direct chat API is missing.' }
    foreach ($a in $fresh.agents) {
        if ($previousBindings.ContainsKey($a.id) -and $previousBindings[$a.id] -ne $a.runtimeId) { throw "Employee binding changed: $($a.id)" }
    }
    $newRuntime = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 5
    Assert-Providers $newRuntime
    $kittyReady = @($newRuntime.providers | Where-Object { $_.id -eq 'codex-cli-kitty-v1' -and $_.available -eq $true }).Count -eq 1
    $samReady = @($newRuntime.providers | Where-Object { $_.id -eq 'claude-code-sam-sonnet-v1' -and $_.available -eq $true }).Count -eq 1
    $luisReady = @($newRuntime.providers | Where-Object { $_.id -eq 'codex-cli-luis-v1' -and $_.available -eq $true }).Count -eq 1
    $squirryReady = @($newRuntime.providers | Where-Object { $_.id -eq 'codex-cli-squirry-v1' -and $_.available -eq $true }).Count -eq 1
    $victorReady = @($newRuntime.providers | Where-Object { $_.id -eq 'codex-cli-victor-v1' -and $_.available -eq $true }).Count -eq 1
    $foxyReady = @($newRuntime.providers | Where-Object { $_.id -eq 'claude-code-foxy-sonnet-v1' -and $_.available -eq $true }).Count -eq 1
    [IO.File]::WriteAllText($activePath,(@{instance=$instance;pid=$child.Id;exe=$exe;startedAt=(Get-Date).ToString('o')}|ConvertTo-Json -Compress),$encoding)
    $phase='ready'
    Write-State 'ready' "Virtual Office $($newHealth.build) is serving port 5187. PID $($child.Id). Steve/Anna adapters available. Kitty configured: $kittyReady; Sam configured: $samReady; Victor configured: $victorReady; Foxy configured: $foxyReady. Luis configured: $luisReady. Squirry configured: $squirryReady."
    # The prepared build is consumed; next restart must create a new marker/release.
    if (Test-Path -LiteralPath $preparedPath) { Remove-Item -LiteralPath $preparedPath }
} catch {
    if ($phase -ne 'ready' -and $child) {
        try {
            $child.Refresh()
            if (-not $child.HasExited) {
                # This is the exact process just launched by this script, not a port-based kill.
                if ($shutdownFile) { [IO.File]::WriteAllText($shutdownFile,'stop',$encoding) }
                if (-not $child.WaitForExit(1200000)) {
                    Write-Warning 'New server did not stop gracefully; shutdown request left in place, no process forcibly killed.'
                }
            }
        } catch {}
    }
    if ($phase -ne 'ready') { Write-State 'failed' $_.Exception.Message }
    throw
} finally {
    if ($lock) { $lock.Dispose() }
    if ($child) { $child.Dispose() }
    if ($existing) { $existing.Dispose() }
}
