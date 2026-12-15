<#
.SYNOPSIS
On-demand maintenance for the SonicRoute workspace outputs/ directory.
Zero background polling: run manually, in a task hook, or after a release cycle.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('All', 'PruneRuns', 'StripBuildArtifacts', 'PruneWorktrees')]
    [string]$Mode = 'All',
    [ValidateRange(0, 365)][int]$KeepRunDays = 3,
    [ValidateRange(1, 50)][int]$MaxHistoryPerTopic = 3,
    [ValidateRange(1, 100)][int]$KeepLogCount = 10,
    [ValidateRange(0, 365)][int]$StripOlderThanDays = 2,
    [string]$OutputsRoot
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'WorkspaceOutputs.ps1')

$containerRoot = Resolve-WorkspaceContainerRoot -StartPath $repositoryRoot
if (-not $OutputsRoot) {
    $OutputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repositoryRoot
} else {
    $OutputsRoot = [IO.Path]::GetFullPath($OutputsRoot)
}

if (-not (Test-Path -LiteralPath $OutputsRoot -PathType Container)) {
    Write-Host "Outputs directory not found: $OutputsRoot"
    return
}

function Get-RunningOutputRoots {
    $paths = [Collections.Generic.List[string]]::new()
    foreach ($proc in Get-Process -ErrorAction SilentlyContinue) {
        try {
            $exe = $proc.Path
            if ($exe -and $exe.StartsWith($OutputsRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
                $paths.Add([IO.Path]::GetFullPath($exe))
            }
        } catch [System.ComponentModel.Win32Exception] {
        } catch [System.InvalidOperationException] {
        }
    }
    return $paths
}

function Test-PathContainsRunningProcess([string]$DirectoryPath, [string[]]$RunningExePaths) {
    $prefix = [IO.Path]::GetFullPath($DirectoryPath).TrimEnd('\', '/') + '\'
    foreach ($exe in $RunningExePaths) {
        if ($exe.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Get-DirectoryBytesSafe([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $lp = if ($full.StartsWith('\\?\')) { $full } else { '\\?\' + $full }
    if (-not [IO.Directory]::Exists($lp)) { return 0L }
    [long]$sum = 0
    $stack = [Collections.Generic.Stack[string]]::new()
    $stack.Push($lp)
    while ($stack.Count -gt 0) {
        $cur = $stack.Pop()
        try {
            if (([IO.File]::GetAttributes($cur) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            foreach ($f in [IO.Directory]::EnumerateFiles($cur)) {
                try { $sum += ([IO.FileInfo]::new($f)).Length } catch {}
            }
            foreach ($d in [IO.Directory]::EnumerateDirectories($cur)) {
                $stack.Push($d)
            }
        } catch {}
    }
    return $sum
}

$runningExes = @(Get-RunningOutputRoots)
$protectedTopNames = @(
    'cache', 'archive', 'runs', 'native-product', 'native-product-stable', 'native-product-beta',
    'nuget-packages', 'dotnet-home', 'artifacts', 'diagnostics-tools', 'native-sdk-tools',
    'native-aot-phase1-20261125', 'native-aot-main-migration-20261126', 'beta-worktree-migration-20261204',
    'workspace-consolidation-20261104'
)
$protectedWorktreePaths = @(
    (Join-Path $OutputsRoot 'native-legacy-ui-repair\source'),
    (Join-Path $OutputsRoot 'native-aot-phase1-20261125\source')
) | ForEach-Object { [IO.Path]::GetFullPath($_).ToLowerInvariant() }

[long]$totalReclaimed = 0

if ($Mode -in @('All', 'PruneRuns')) {
    $runsRoot = Join-Path $OutputsRoot 'runs'
    $cutoff = (Get-Date).AddDays(-$KeepRunDays)

    $logsRoot = Join-Path $runsRoot 'logs'
    if (Test-Path -LiteralPath $logsRoot -PathType Container) {
        foreach ($catDir in Get-ChildItem -LiteralPath $logsRoot -Directory) {
            $groups = Get-ChildItem -LiteralPath $catDir.FullName -File | Group-Object {
                if ($_.Name -match '^(.+?)-\d{8}-\d{6}(?:\.[^.]+)?$') { $Matches[1] + $_.Extension } else { $_.Name }
            }
            foreach ($g in $groups) {
                $staleLogs = @($g.Group | Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip $KeepLogCount)
                foreach ($f in $staleLogs) {
                    if ($PSCmdlet.ShouldProcess($f.FullName, 'Prune rotated log')) {
                        $totalReclaimed += $f.Length
                        Remove-Item -LiteralPath $f.FullName -Force
                    }
                }
            }
        }
    }

    $historyRoot = Join-Path $runsRoot 'history'
    if (Test-Path -LiteralPath $historyRoot -PathType Container) {
        foreach ($topicDir in Get-ChildItem -LiteralPath $historyRoot -Directory) {
            $ordered = @(Get-ChildItem -LiteralPath $topicDir.FullName -Directory | Sort-Object LastWriteTimeUtc -Descending)
            for ($i = 0; $i -lt $ordered.Count; $i++) {
                $d = $ordered[$i]
                if ($i -lt $MaxHistoryPerTopic -and $d.LastWriteTime -ge $cutoff) { continue }
                if (Test-PathContainsRunningProcess $d.FullName $runningExes) { Write-Warning "Skip active run: $($d.FullName)"; continue }
                if ($PSCmdlet.ShouldProcess($d.FullName, 'Prune expired history run')) {
                    $totalReclaimed += Get-DirectoryBytesSafe $d.FullName
                    Remove-OutputsDirectorySafe -TargetPath $d.FullName
                }
            }
        }
    }

    $activeRoot = Join-Path $runsRoot 'active'
    if (Test-Path -LiteralPath $activeRoot -PathType Container) {
        foreach ($slotDir in Get-ChildItem -LiteralPath $activeRoot -Directory) {
            if ($slotDir.LastWriteTime -ge $cutoff) { continue }
            if (Test-PathContainsRunningProcess $slotDir.FullName $runningExes) { Write-Warning "Skip active slot: $($slotDir.FullName)"; continue }
            if ($PSCmdlet.ShouldProcess($slotDir.FullName, 'Prune expired active slot')) {
                $totalReclaimed += Get-DirectoryBytesSafe $slotDir.FullName
                Remove-OutputsDirectorySafe -TargetPath $slotDir.FullName
            }
        }
    }
}

if ($Mode -in @('All', 'StripBuildArtifacts')) {
    $stripCutoff = (Get-Date).AddDays(-$StripOlderThanDays)
    $candidates = [Collections.Generic.List[string]]::new()

    foreach ($top in Get-ChildItem -LiteralPath $OutputsRoot -Directory) {
        if ($top.Name -in $protectedTopNames) { continue }
        if ($top.LastWriteTime -gt $stripCutoff) { continue }
        if (Test-PathContainsRunningProcess $top.FullName $runningExes) { continue }

        foreach ($sub in [IO.Directory]::EnumerateDirectories($top.FullName, '*', [IO.SearchOption]::AllDirectories)) {
            if ($sub -match '\\\.git(\\|$)') { continue }
            $name = [IO.Path]::GetFileName($sub)
            if ($name -in @('obj', 'build-artifacts')) {
                $candidates.Add($sub)
            } elseif ($name -eq 'build') {
                if (-not [IO.File]::Exists((Join-Path $sub 'Version.props')) -and
                    -not [IO.File]::Exists((Join-Path $sub 'FullRelease.files.json')) -and
                    -not [IO.File]::Exists((Join-Path $sub 'build.gradle')) -and
                    -not [IO.File]::Exists((Join-Path $sub 'build.gradle.kts'))) {
                    $hasCompile = [IO.Directory]::Exists((Join-Path $sub 'obj')) -or
                        [IO.Directory]::Exists((Join-Path $sub 'bin')) -or
                        [IO.Directory]::Exists((Join-Path $sub 'Full-x64')) -or
                        [IO.Directory]::Exists((Join-Path $sub 'Lite-x64')) -or
                        [IO.Directory]::Exists((Join-Path $sub 'Product')) -or
                        [IO.Directory]::Exists((Join-Path $sub 'Audio'))
                    if ($hasCompile) { $candidates.Add($sub) }
                }
            }
        }
    }

    $sorted = $candidates | Sort-Object Length
    $rootsOnly = [Collections.Generic.List[string]]::new()
    foreach ($c in $sorted) {
        $nested = $false
        foreach ($r in $rootsOnly) {
            if ($c.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)) { $nested = $true; break }
        }
        if (-not $nested) { $rootsOnly.Add($c) }
    }

    foreach ($dir in $rootsOnly) {
        if (Test-PathContainsRunningProcess $dir $runningExes) { continue }
        if ($PSCmdlet.ShouldProcess($dir, 'Strip compiler intermediates')) {
            $totalReclaimed += Get-DirectoryBytesSafe $dir
            Remove-OutputsDirectorySafe -TargetPath $dir
        }
    }
}

if ($Mode -in @('All', 'PruneWorktrees')) {
    $gitRoots = @(
        (Join-Path $containerRoot '当前项目'),
        (Join-Path $containerRoot 'SonicRoute app')
    ) | Where-Object { Test-Path -LiteralPath (Join-Path $_ '.git') }

    foreach ($repo in $gitRoots) {
        $porcelain = & git -C $repo worktree list --porcelain 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        $current = @{}; $entries = @()
        foreach ($line in $porcelain) {
            if ($line -match '^worktree (.+)$') {
                if ($current.Count) { $entries += [pscustomobject]$current }
                $current = @{ Path = $Matches[1]; Head = '' }
            } elseif ($line -match '^HEAD (.+)$') {
                $current['Head'] = $Matches[1]
            }
        }
        if ($current.Count) { $entries += [pscustomobject]$current }

        foreach ($entry in $entries) {
            $wtFull = [IO.Path]::GetFullPath($entry.Path)
            if (-not $wtFull.StartsWith($OutputsRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($wtFull.ToLowerInvariant() -in $protectedWorktreePaths) { continue }
            if (Test-PathContainsRunningProcess $wtFull $runningExes) {
                Write-Warning "Skip worktree with active process: $wtFull"
                continue
            }
            if (-not (Test-Path -LiteralPath $wtFull)) { continue }

            $dirty = @(& git -C $wtFull status --porcelain 2>$null)
            if ($dirty.Count -gt 0) {
                Write-Host "[SKIP dirty ($($dirty.Count))] $wtFull"
                continue
            }

            $branches = @(& git -C $repo branch -a --contains $entry.Head 2>$null) -join ','
            $merged = $branches -match 'codex/native-legacy-ui-repair-20261125|release/windows-link-2.01-beta|master|Beta|\bmain\b'
            if (-not $merged) {
                Write-Host "[SKIP unmerged] $wtFull ($($entry.Head.Substring(0, [Math]::Min(7, $entry.Head.Length))))"
                continue
            }

            if ($PSCmdlet.ShouldProcess($wtFull, 'git worktree remove')) {
                $totalReclaimed += Get-DirectoryBytesSafe $wtFull
                & git -C $repo worktree remove $wtFull
                if ($LASTEXITCODE -ne 0) { Write-Warning "Failed git worktree remove: $wtFull" }
            }
        }
        if ($PSCmdlet.ShouldProcess($repo, 'git worktree prune')) {
            & git -C $repo worktree prune | Out-Null
        }
    }
}

Write-Host ("Maintenance complete. Reclaimed={0} MB ({1} GB)" -f [math]::Round($totalReclaimed / 1MB, 2), [math]::Round($totalReclaimed / 1GB, 2))
