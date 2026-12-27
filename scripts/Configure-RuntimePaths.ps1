# Shared directory/credential metadata checks for optional per-employee native CLI slots.
# No native credentials are read or copied. Refuse links (including junctions) before any mkdir/login.
function New-OfficeRuntimeDirectory([string]$Path, [switch]$Empty) {
    $full = [IO.Path]::GetFullPath($Path)
    $cursor = $full
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            $item = Get-Item -LiteralPath $cursor -Force -ErrorAction Stop
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'A native runtime directory or ancestor is not an ordinary directory.'
            }
        }
        $parent = [IO.Directory]::GetParent($cursor)
        $cursor = if ($parent) { $parent.FullName } else { $null }
    }
    $directory = (New-Item -ItemType Directory -Path $full -Force).FullName
    $created = Get-Item -LiteralPath $directory -Force
    if (-not $created.PSIsContainer -or ($created.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The native runtime directory is not an ordinary directory.'
    }
    if ($Empty -and (Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1)) {
        throw 'The dedicated native workspace must stay empty.'
    }
    return $directory
}

function Test-OfficeCredentialFile([string]$Directory, [string]$Filename) {
    $path = Join-Path $Directory $Filename
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if (-not $item) { return $false }
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The native credential location is not an ordinary file. Do not copy/link another login.'
    }
    return $true
}
