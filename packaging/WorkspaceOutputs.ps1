# Shared workspace outputs root, cache, and bounded run-slot helpers.
# Prevents unbounded per-run top-level folder creation across worktrees and scripts.

function Resolve-WorkspaceContainerRoot {
    param([Parameter(Mandatory)][string]$StartPath)

    $cursor = [IO.Path]::GetFullPath($StartPath)
    if ([IO.File]::Exists($cursor)) {
        $cursor = Split-Path -Parent $cursor
    }

    $repoRoot = $null
    while ($cursor) {
        if ([IO.File]::Exists((Join-Path $cursor 'LOCAL_WORKSPACE.md'))) {
            return $cursor
        }
        if (-not $repoRoot -and (Test-Path -LiteralPath (Join-Path $cursor '.git'))) {
            $repoRoot = $cursor
        }
        $parent = Split-Path -Parent $cursor
        if (-not $parent -or $parent -eq $cursor) { break }
        $cursor = $parent
    }

    if ($repoRoot) {
        return $repoRoot
    }

    return [IO.Path]::GetFullPath($StartPath)
}

function Resolve-WorkspaceOutputsRoot {
    param([Parameter(Mandatory)][string]$StartPath)

    if (-not [string]::IsNullOrWhiteSpace($env:SONICROUTE_OUTPUTS_ROOT)) {
        return [IO.Path]::GetFullPath($env:SONICROUTE_OUTPUTS_ROOT)
    }
    $container = Resolve-WorkspaceContainerRoot -StartPath $StartPath
    if ([IO.File]::Exists((Join-Path $container 'LOCAL_WORKSPACE.md'))) {
        return Join-Path $container 'outputs'
    }
    return Join-Path $container 'build-artifacts\outputs'
}

function Resolve-SharedToolchainDirectory {
    param([Parameter(Mandatory)][string]$OutputsRoot)

    $preferred = Join-Path $OutputsRoot 'cache\toolchain'
    if (Test-Path -LiteralPath $preferred -PathType Container) {
        return $preferred
    }

    $legacy = Join-Path $OutputsRoot 'native-aot-phase1-20261125\toolchain'
    if (Test-Path -LiteralPath $legacy -PathType Container) {
        return $legacy
    }

    return $preferred
}

function Initialize-SharedDotnetCache {
    param([Parameter(Mandatory)][string]$OutputsRoot)

    $useSharedCache = -not $env:GITHUB_ACTIONS -and (
        -not [string]::IsNullOrWhiteSpace($env:SONICROUTE_OUTPUTS_ROOT) -or
        [IO.File]::Exists((Join-Path (Split-Path -Parent $OutputsRoot) 'LOCAL_WORKSPACE.md')) -or
        (Test-Path -LiteralPath (Join-Path $OutputsRoot 'cache\nuget-packages'))
    )
    if ($useSharedCache) {
        $dotnetHome = Join-Path $OutputsRoot 'cache\dotnet-home'
        $nugetCache = Join-Path $OutputsRoot 'cache\nuget-packages'
        if (-not (Test-Path -LiteralPath $dotnetHome) -and (Test-Path -LiteralPath (Join-Path $OutputsRoot 'dotnet-home'))) {
            $dotnetHome = Join-Path $OutputsRoot 'dotnet-home'
        }
        if (-not (Test-Path -LiteralPath $nugetCache) -and (Test-Path -LiteralPath (Join-Path $OutputsRoot 'nuget-packages'))) {
            $nugetCache = Join-Path $OutputsRoot 'nuget-packages'
        }
        $env:DOTNET_CLI_HOME = $dotnetHome
        $env:NUGET_PACKAGES = $nugetCache
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
}

function Assert-NoActiveProcessInDirectory {
    param([Parameter(Mandatory)][string]$DirectoryPath)

    $normalized = [IO.Path]::GetFullPath($DirectoryPath).TrimEnd('\', '/') + '\'
    foreach ($proc in Get-Process -ErrorAction SilentlyContinue) {
        try {
            $procPath = $proc.Path
            if ($procPath -and $procPath.StartsWith($normalized, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Active process $($proc.Name) (PID $($proc.Id)) is running inside '$DirectoryPath'. Exit it before reusing or cleaning this slot."
            }
        } catch [System.ComponentModel.Win32Exception] {
        } catch [System.InvalidOperationException] {
        }
    }
}

function Remove-OutputsDirectorySafe {
    param([Parameter(Mandatory)][string]$TargetPath)

    $full = [IO.Path]::GetFullPath($TargetPath)
    $longPath = if ($full.StartsWith('\\?\')) { $full } else { '\\?\' + $full }
    if (-not [IO.Directory]::Exists($longPath)) { return }

    Assert-NoActiveProcessInDirectory -DirectoryPath $full

    try {
        [IO.Directory]::Delete($longPath, $true)
    } catch {
        try {
            foreach ($file in [IO.Directory]::EnumerateFiles($longPath, '*', [IO.SearchOption]::AllDirectories)) {
                $attr = [IO.File]::GetAttributes($file)
                if ($attr -band [IO.FileAttributes]::ReadOnly) {
                    [IO.File]::SetAttributes($file, ($attr -band (-bnot [IO.FileAttributes]::ReadOnly)))
                }
            }
            [IO.Directory]::Delete($longPath, $true)
        } catch {
            $empty = Join-Path ([IO.Path]::GetTempPath()) ('sr-empty-' + [guid]::NewGuid().ToString('N'))
            $null = [IO.Directory]::CreateDirectory($empty)
            try {
                & robocopy $empty $full /MIR /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
                [IO.Directory]::Delete($longPath, $true)
            } finally {
                if ([IO.Directory]::Exists($empty)) { [IO.Directory]::Delete($empty, $true) }
            }
        }
    }
}

# A custom destination can be fresh, but -Reuse never grants ownership of an existing
# arbitrary tree. Only the current run's slot or Store's exact version directory is reusable.
function Assert-ManagedOutputReuse {
    [CmdletBinding(DefaultParameterSetName='Run')]
    param(
        [Parameter(Mandatory)][string]$OutputsRoot,
        [Parameter(Mandatory)][string]$TargetPath,
        [Parameter(Mandatory,ParameterSetName='Run')][ValidatePattern('\A[\w-]+(?:\.[\w-]+)*\z')][string]$SlotName,
        [Parameter(Mandatory,ParameterSetName='Store')][ValidatePattern('\Av[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:-Lite)?\z')][string]$StoreFolder
    )
    $root = [IO.Path]::GetFullPath($OutputsRoot).TrimEnd('\', '/')
    $full = [IO.Path]::GetFullPath($TargetPath).TrimEnd('\', '/')
    $comparison = [StringComparison]::OrdinalIgnoreCase
    if ($PSCmdlet.ParameterSetName -eq 'Store') {
        $owned = $full.Equals((Join-Path $root "native-product-stable\store\$StoreFolder"), $comparison)
    } else {
        $owned = $full.Equals((Join-Path $root "runs\active\$SlotName"), $comparison) -or (
            [string]::Equals([IO.Path]::GetDirectoryName($full), (Join-Path $root "runs\history\$SlotName"), $comparison) -and
            [IO.Path]::GetFileName($full) -match '\A[0-9]{8}-[0-9]{6}\z')
    }
    if (-not $owned) { throw 'Refusing to reuse an unmanaged directory. Supply a fresh custom output path.' }
    for ($dir = [IO.DirectoryInfo]::new($full); $dir; $dir = $dir.Parent) {
        if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'A reusable output directory must be a real directory, not a redirected path.'
        }
        if ($dir.FullName.Equals($root, $comparison)) { break }
    }
    # The cleanup fallback must not traverse a nested link to unrelated files.
    if (Get-ChildItem -LiteralPath $full -Recurse -Force -Attributes ReparsePoint -ErrorAction Stop | Select-Object -First 1) {
        throw 'Refusing to reuse an output tree containing a reparse point.'
    }
}

function Resolve-ManagedRunDirectory {
    param(
        [Parameter(Mandatory)][string]$OutputsRoot,
        [Parameter(Mandatory)][ValidatePattern('\A[\w-]+(?:\.[\w-]+)*\z')][string]$SlotName,
        [string]$ExplicitDirectory,
        [switch]$Reuse,
        [switch]$KeepHistory,
        [int]$MaxHistory = 3,
        [string]$AlreadyExistsMessage = 'Use a fresh output directory; -Reuse is limited to this managed slot.'
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitDirectory)) {
        $resolved = [IO.Path]::GetFullPath($ExplicitDirectory)
        if (Test-Path -LiteralPath $resolved) {
            if (-not $Reuse) { throw $AlreadyExistsMessage }
            Assert-ManagedOutputReuse -OutputsRoot $OutputsRoot -SlotName $SlotName -TargetPath $resolved
            Remove-OutputsDirectorySafe -TargetPath $resolved
        }
        return $resolved
    }

    if ($KeepHistory) {
        $historyBase = Join-Path $OutputsRoot ("runs\history\$SlotName")
        if (Test-Path -LiteralPath $historyBase) {
            $existing = @(Get-ChildItem -LiteralPath $historyBase -Directory |
                Where-Object { $_.Name -match '\A[0-9]{8}-[0-9]{6}\z' } | Sort-Object LastWriteTimeUtc -Descending)
            if ($MaxHistory -gt 0 -and $existing.Count -ge $MaxHistory) {
                foreach ($stale in ($existing | Select-Object -Skip ($MaxHistory - 1))) {
                    try {
                        Assert-ManagedOutputReuse -OutputsRoot $OutputsRoot -SlotName $SlotName -TargetPath $stale.FullName
                        Remove-OutputsDirectorySafe -TargetPath $stale.FullName
                    } catch { Write-Warning $_.Exception.Message }
                }
            }
        }
        return Join-Path $historyBase (Get-Date -Format 'yyyyMMdd-HHmmss')
    }

    $activeSlot = Join-Path $OutputsRoot ("runs\active\$SlotName")
    if (Test-Path -LiteralPath $activeSlot) {
        Assert-ManagedOutputReuse -OutputsRoot $OutputsRoot -SlotName $SlotName -TargetPath $activeSlot
        Remove-OutputsDirectorySafe -TargetPath $activeSlot
    }
    return $activeSlot
}

function Get-RotatedLogPath {
    param(
        [Parameter(Mandatory)][string]$OutputsRoot,
        [Parameter(Mandatory)][string]$Category,
        [Parameter(Mandatory)][string]$Prefix,
        [string]$Extension = '.log',
        [int]$KeepCount = 10
    )

    $logDir = Join-Path $OutputsRoot ("runs\logs\$Category")
    [IO.Directory]::CreateDirectory($logDir) | Out-Null

    if ($KeepCount -gt 0) {
        $existing = @(Get-ChildItem -LiteralPath $logDir -File -Filter "$Prefix-*$Extension" | Sort-Object LastWriteTimeUtc -Descending)
        if ($existing.Count -ge $KeepCount) {
            foreach ($stale in ($existing | Select-Object -Skip ($KeepCount - 1))) {
                Remove-Item -LiteralPath $stale.FullName -Force -ErrorAction SilentlyContinue
            }
        }
    }

    return Join-Path $logDir ("$Prefix-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + $Extension)
}
