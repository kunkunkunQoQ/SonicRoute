[CmdletBinding()]
param(
    [ValidateSet('Targeted', 'Light', 'Full')][string]$Mode = 'Light',
    [string[]]$Feature,
    [ValidateSet('All', 'Tool', 'Viewer')][string]$Scope = 'All',
    [switch]$Browser,
    [string]$Target,
    [string]$OutputRoot,
    [string]$RunId = ('check-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
)
$ErrorActionPreference = 'Stop'

if ($RunId -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,90}$') {
    throw "Invalid RunId '$RunId'. Expected pattern ^[A-Za-z0-9][A-Za-z0-9._-]{0,90}$."
}

$verifyFeatures = @()
$allowed = @('cpu','statistics','sampling','protocol','workflow','latency','stability','capabilities','jobs','reports','studio','sandbox','cleanup','lifecycle','viewer-data','viewer-ui')

if ($Mode -eq 'Targeted') {
    if (!$Feature) { throw "Targeted mode requires -Feature ($($allowed -join ','))." }
    foreach ($name in $Feature) { if ($name -notin $allowed) { throw "Unknown targeted feature: $name" } }
    $verifyFeatures = @($Feature | Where-Object { $_ -notlike 'viewer-*' } | Select-Object -Unique)
    $viewerSelected = @($Feature | Where-Object { $_ -like 'viewer-*' }).Count -gt 0
    $Scope = if ($verifyFeatures.Count -gt 0 -and $viewerSelected) { 'All' } elseif ($viewerSelected) { 'Viewer' } else { 'Tool' }
    if ('viewer-ui' -in $Feature) { $Browser = $true }
} elseif ($Feature) { throw '-Feature belongs to Targeted mode.' }
if ($Mode -eq 'Full') { $Browser = $true }

function Assert-NoLinkedAncestors([string]$TargetPath) {
    $current = [IO.Path]::GetFullPath($TargetPath)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $attrs = [IO.File]::GetAttributes($current)
            if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Linked/reparse-point path is not allowed for isolated checks: $current"
            }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
}

function Remove-DirectoryWithoutFollowingLinks([string]$DirPath) {
    if (!(Test-Path -LiteralPath $DirPath)) { return }
    $attrs = [IO.File]::GetAttributes($DirPath)
    if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        [IO.Directory]::Delete($DirPath, $false)
        return
    }
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($DirPath)) {
        $entryAttrs = [IO.File]::GetAttributes($entry)
        $isDir = ($entryAttrs -band [IO.FileAttributes]::Directory) -ne 0
        $isReparse = ($entryAttrs -band [IO.FileAttributes]::ReparsePoint) -ne 0
        if ($isDir) {
            if ($isReparse) {
                [IO.Directory]::Delete($entry, $false)
            } else {
                Remove-DirectoryWithoutFollowingLinks $entry
            }
        } else {
            if (($entryAttrs -band [IO.FileAttributes]::ReadOnly) -ne 0) {
                [IO.File]::SetAttributes($entry, $entryAttrs -band (-bnot [IO.FileAttributes]::ReadOnly))
            }
            [IO.File]::Delete($entry)
        }
    }
    [IO.Directory]::Delete($DirPath, $false)
}

function Remove-OwnedDirectorySafely([string]$RootPath, [string]$ExpectedOwner) {
    if (!(Test-Path -LiteralPath $RootPath)) { return $true }
    Assert-NoLinkedAncestors $RootPath
    $ownerMarker = Join-Path $RootPath '.benchmarklab-run-owner'
    if (!(Test-Path -LiteralPath $ownerMarker)) {
        throw "Refusing cleanup: missing owner marker in $RootPath"
    }
    $markerAttrs = [IO.File]::GetAttributes($ownerMarker)
    if (($markerAttrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing cleanup: owner marker is a reparse point."
    }
    if ([IO.File]::ReadAllText($ownerMarker) -ne $ExpectedOwner) {
        throw "Refusing cleanup: owner marker mismatch in $RootPath"
    }
    Remove-DirectoryWithoutFollowingLinks $RootPath
    return !(Test-Path -LiteralPath $RootPath)
}

$labRoot = $PSScriptRoot
$checksRoot = if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    Join-Path ([IO.Path]::GetTempPath()) 'SonicRoute.BenchmarkLab.Checks'
} else {
    [IO.Path]::GetFullPath($OutputRoot)
}
$scratchParent = Join-Path $checksRoot 'scratch'
$evidenceParent = Join-Path $checksRoot 'runs'
$runRoot = [IO.Path]::GetFullPath((Join-Path $scratchParent $RunId))
$evidence = [IO.Path]::GetFullPath((Join-Path $evidenceParent $RunId))

Assert-NoLinkedAncestors $checksRoot
Assert-NoLinkedAncestors $runRoot
Assert-NoLinkedAncestors $evidence

if ((Test-Path -LiteralPath $runRoot) -or (Test-Path -LiteralPath $evidence)) {
    throw "RunId '$RunId' already exists under $checksRoot; choose a fresh RunId to avoid overwriting evidence."
}

$owner = [Guid]::NewGuid().ToString('N')
$oldTempRoot = [Environment]::GetEnvironmentVariable('SONICROUTE_BENCHMARK_TEMP_ROOT', 'Process')
$oldStateRoot = [Environment]::GetEnvironmentVariable('SONICROUTE_BENCHMARK_STATE_ROOT', 'Process')
$oldStateDir = [Environment]::GetEnvironmentVariable('SONICROUTE_BENCHMARK_STATE_DIR', 'Process')
$oldBaselinesDir = [Environment]::GetEnvironmentVariable('SONICROUTE_BENCHMARK_BASELINES_DIR', 'Process')
$checks = [Collections.Generic.List[object]]::new()
$failure = $null
$cleanupSucceeded = $false

function Invoke-Check([string]$Name, [string]$Executable, [string[]]$Arguments, [int[]]$AllowedExitCodes = @(0)) {
    $native = (Get-Command -Name $Executable -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $log = Join-Path $evidence "$Name.log"
    # Windows PowerShell wraps native stderr as ErrorRecord, even when the
    # executable exits successfully. Relax that preference only while running
    # the native command; its measured exit code decides the check outcome.
    $PSNativeCommandUseErrorActionPreference = $false
    $global:LASTEXITCODE = $null
    & {
        $ErrorActionPreference = 'Continue'
        & $native @Arguments 2>&1
    } | ForEach-Object { "$_" } | Tee-Object -FilePath $log | Out-Host
    $code = $global:LASTEXITCODE
    $checks.Add([pscustomobject]@{ Name = $Name; ExitCode = $code; AllowedExitCodes = $AllowedExitCodes })
    if ($null -eq $code) { throw "$Name did not return a native exit code; evidence preserved." }
    if ($code -notin $AllowedExitCodes) { throw "$Name failed with exit code $code; evidence preserved." }
}

try {
    New-Item -ItemType Directory -Path $runRoot, $evidence -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $runRoot '.benchmarklab-run-owner'), $owner)

    $env:SONICROUTE_BENCHMARK_TEMP_ROOT = Join-Path $runRoot 'sandboxes'
    $env:SONICROUTE_BENCHMARK_STATE_ROOT = Join-Path $runRoot 'state'
    $env:SONICROUTE_BENCHMARK_STATE_DIR = Join-Path $runRoot 'state\jobs'
    $env:SONICROUTE_BENCHMARK_BASELINES_DIR = Join-Path $runRoot 'state\baselines'
    New-Item -ItemType Directory -Path $env:SONICROUTE_BENCHMARK_TEMP_ROOT, $env:SONICROUTE_BENCHMARK_STATE_DIR, $env:SONICROUTE_BENCHMARK_BASELINES_DIR -Force | Out-Null

    $tool = $null
    $verification = $null
    $needsToolBuild = ($Scope -ne 'Viewer') -or $Browser
    if ($needsToolBuild) {
        # Isolate dotnet build CWD to %TEMP% so ancestor global.json files (e.g. pinning .NET 10) cannot break .NET 8 SDK resolution
        Push-Location ([IO.Path]::GetTempPath())
        try {
            Invoke-Check 'build' 'dotnet' @('build', (Join-Path $labRoot 'SonicRoute.BenchmarkLab.csproj'), '-c', 'Release', '--nologo', '--artifacts-path', (Join-Path $runRoot 'compiled'))
        }
        finally {
            Pop-Location
        }

        $executables = @(Get-ChildItem -LiteralPath (Join-Path $runRoot 'compiled\bin') -Filter 'SonicRoute.BenchmarkLab.exe' -File -Recurse)
        if ($executables.Count -ne 1) { throw 'Expected exactly one isolated tool executable.' }
        $tool = $executables[0].FullName
    }

    if ($Scope -ne 'Viewer') {
        $verification = Join-Path $runRoot 'verification'
        $verifyArgs = @('verify', '--output', $verification)
        if ($verifyFeatures.Count -gt 0) { $verifyArgs += @('--feature', ($verifyFeatures -join ',')) }
        Invoke-Check 'verify' $tool $verifyArgs
        if ($verifyFeatures.Count -eq 0 -or 'lifecycle' -in $verifyFeatures) {
            $toolDll = [IO.Path]::ChangeExtension($tool, '.dll')
            Invoke-Check 'verify-dotnet-host' 'dotnet' @($toolDll, 'verify', '--feature', 'lifecycle', '--json', '--output', (Join-Path $runRoot 'verify-dotnet-host'))
        }

        Invoke-Check 'capabilities' $tool @('capabilities', '--json')
        Invoke-Check 'plan' $tool @('plan', '--aa', '--profile', 'light', '--suite', 'performance,stability,latency', '--json')

        if ($Mode -eq 'Targeted' -and 'workflow' -in $verifyFeatures) {
            $compareOut = Join-Path $evidence 'compare-aa-smoke'
            Invoke-Check 'compare-aa-smoke' $tool @('compare', '--aa', '--candidate', $tool, '--profile', 'custom',
                '--feature', 'self', '--rounds', '1', '--duration', '2', '--warmup', '0', '--output', $compareOut, '--json') @(4)
            $outcome = Get-Content -LiteralPath (Join-Path $evidence 'compare-aa-smoke.log') -Raw | ConvertFrom-Json
            if ($outcome.Status -ne 'INCONCLUSIVE' -or $outcome.CompletedCount -ne 2 -or $outcome.FailedCount -ne 0) {
                throw 'Host-only A/A smoke should retain both measured sides without making a regression decision.'
            }
        }

        if ($Target) {
            Invoke-Check 'target-smoke' $tool @('run', '--target', ([IO.Path]::GetFullPath($Target)), '--profile', 'light', '--scenario', 'idle_empty', '--duration', '2', '--output', (Join-Path $evidence 'target-smoke'), '--csv', '--json')
        }
    }

    if ($Scope -ne 'Tool') {
        Invoke-Check 'viewer-data' 'node' @('--test', (Join-Path $labRoot 'Viewer\data.test.cjs'))
        foreach ($asset in 'data', 'icons', 'charts', 'workspace', 'app', 'studio') {
            Invoke-Check "viewer-syntax-$asset" 'node' @('--check', (Join-Path $labRoot "Viewer\$asset.js"))
        }
        if ($Browser) {
            $html = if ($Target -and (Test-Path -LiteralPath (Join-Path $evidence 'target-smoke\report.html'))) {
                Join-Path $evidence 'target-smoke\report.html'
            } elseif ($verification -and (Test-Path -LiteralPath (Join-Path $verification 'review-workflow\report.html'))) {
                Join-Path $verification 'review-workflow\report.html'
            } elseif ($verification -and (Test-Path -LiteralPath (Join-Path $verification 'report.html'))) {
                Join-Path $verification 'report.html'
            } else {
                ''
            }
            $browserArgs = @((Join-Path $labRoot 'Verification\ViewerBrowserChecks.cjs'), (Join-Path $runRoot 'browser'), (Join-Path $evidence 'browser'))
            if (-not [string]::IsNullOrWhiteSpace($html)) { $browserArgs += @('--report', $html) }
            if (-not [string]::IsNullOrWhiteSpace($tool)) { $browserArgs += @('--tool', $tool) }
            Invoke-Check 'viewer-browser' 'node' $browserArgs
        }
    }

    if (@(Get-ChildItem -LiteralPath $env:SONICROUTE_BENCHMARK_TEMP_ROOT -Force).Count -gt 0) {
        throw 'Owned test sandboxes remain; cleanup is incomplete.'
    }
}
catch {
    $failure = $_.Exception.Message
    Write-Warning $failure
}
finally {
    [Environment]::SetEnvironmentVariable('SONICROUTE_BENCHMARK_TEMP_ROOT', $oldTempRoot, 'Process')
    [Environment]::SetEnvironmentVariable('SONICROUTE_BENCHMARK_STATE_ROOT', $oldStateRoot, 'Process')
    [Environment]::SetEnvironmentVariable('SONICROUTE_BENCHMARK_STATE_DIR', $oldStateDir, 'Process')
    [Environment]::SetEnvironmentVariable('SONICROUTE_BENCHMARK_BASELINES_DIR', $oldBaselinesDir, 'Process')
    if (Test-Path -LiteralPath $runRoot) {
        try {
            $cleanupSucceeded = Remove-OwnedDirectorySafely -RootPath $runRoot -ExpectedOwner $owner
        } catch {
            $failure = (@($failure, ('Cleanup failed: ' + $_.Exception.Message)) | Where-Object { $_ }) -join '; '
        }
    } else {
        $cleanupSucceeded = $true
    }
    if (Test-Path -LiteralPath $evidence) {
        [pscustomobject]@{
            SchemaVersion = 2; RunId = $RunId; Mode = $Mode; Scope = $Scope
            Success = (!$failure -and $cleanupSucceeded); Error = $failure
            Checks = @($checks.ToArray()); TemporaryDirectoryRemoved = $cleanupSucceeded
            EvidenceDirectory = $evidence; FinishedUtc = [DateTime]::UtcNow.ToString('O')
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $evidence 'receipt.json') -Encoding utf8
    }
}

if ($failure -or !$cleanupSucceeded) { throw "Verification incomplete. See $evidence" }
Write-Host "Verified cleanly. Evidence: $evidence"
