[CmdletBinding()]
param(
    [string]$Tag,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$AssetDirectory,
    [string]$ReleaseCommit,
    [string]$AudioProbe,
    [string]$PrimaryEndpoint,
    [string[]]$MirrorEndpoints,
    [ValidateSet('Full','Lite')][string[]]$Editions = @('Full','Lite'),
    [ValidateSet('tray','main','panel','main-close','panel-close','native-route','multi-output','device-link','casting','soak')]
    [string[]]$Scenarios = @('tray','main','panel','main-close','panel-close','native-route','multi-output','device-link','casting'),
    [ValidateRange(10,300)][int]$Seconds = 30,
    [ValidateRange(60,86400)][int]$SoakSeconds = 300,
    [ValidateRange(1,60)][int]$IntervalSeconds = 2,
    [ValidateRange(1,60)][int]$SoakIntervalSeconds = 10,
    [ValidateRange(5,120)][int]$WarmupSeconds = 20,
    [ValidateRange(1,10)][int]$StartupTrials = 3,
    [ValidateRange(1,10)][int]$Rounds = 1,
    [switch]$Offline,
    [switch]$AllowNoNotificationArea,
    [switch]$InteractiveDevices,
    [string]$DeviceUnavailableReason = 'No second Windows peer or Android/iOS casting sender was available for the benchmark.',
    [string]$EnvironmentNotes = '',
    [ValidateRange(0,1000000)][int]$PublicRunOrder = 0
)

$ErrorActionPreference = 'Stop'
$null = Get-Command node -ErrorAction Stop
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit PowerShell on Windows.'
}
if ([Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    throw 'Run from the signed-in Windows desktop.'
}
if ($IntervalSeconds -gt $Seconds -or $SoakIntervalSeconds -gt $SoakSeconds) {
    throw 'The sampling interval must fit the observation window.'
}
if ($Editions.Count -ne @($Editions | Select-Object -Unique).Count -or $Scenarios.Count -ne @($Scenarios | Select-Object -Unique).Count) {
    throw 'Choose each edition and scenario at most once.'
}
if ($AudioProbe) { $AudioProbe = (Get-Item -LiteralPath $AudioProbe).FullName }
if (!('SonicRoute.ReleasePerformance.Probe' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'ProcessProbe.cs')
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
function Write-Utf8NoBom([string]$path, [string]$content) {
    [IO.File]::WriteAllText($path, $content, $utf8NoBom)
}

function Read-LineWithTimeout($reader, [int]$timeoutMs) {
    $task = $reader.ReadLineAsync()
    if (!$task.Wait($timeoutMs)) {
        throw "Timed out waiting for AudioProbe line after $timeoutMs ms."
    }
    return $task.Result
}

# Prevent concurrent performance runs from interfering with CPU/memory/audio measurements.
$perfMutex = New-Object System.Threading.Mutex($false, 'Local\SonicRoute.PerformanceMeasureLock')
$mutexAcquired = $false
try {
    try {
        $mutexAcquired = $perfMutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
        $mutexAcquired = $true
    }
    if (!$mutexAcquired) {
        throw 'Another SonicRoute performance measurement is already running. Run measurements strictly sequentially.'
    }

    $arch = switch ([Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE')) {
        'ARM64' { 'arm64' }
        'AMD64' { 'x64' }
        default { if ([Environment]::Is64BitOperatingSystem) { 'x64' } else { 'x86' } }
    }

    $root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RunDirectory)
    if (Test-Path -LiteralPath $root) { throw 'Use a new run directory to retain all existing observations.' }
    $null = New-Item -ItemType Directory -Path $root
    if (!$AssetDirectory) { $AssetDirectory = Join-Path $root 'downloads' }

    $assets = [ordered]@{}
    $releaseUrl = $null
    $commitSha = $ReleaseCommit

    if ($Offline) {
        if (!$Tag -or $Tag -notmatch '^v\d+\.\d+(?:\.\d+)?$') { throw 'Supply -Tag (e.g. v2.02) when using -Offline.' }
        if (!(Test-Path -LiteralPath $AssetDirectory)) { throw 'Supply an existing -AssetDirectory when using -Offline.' }
        $releaseUrl = "https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/$Tag"
        $sumsPath = Join-Path $AssetDirectory 'SHA256SUMS.txt'
        $expectedSums = @{}
        if (Test-Path -LiteralPath $sumsPath) {
            foreach ($line in Get-Content -LiteralPath $sumsPath) {
                if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
                    $expectedSums[$matches[2].Trim()] = $matches[1].ToLowerInvariant()
                }
            }
        }
        foreach ($edition in $Editions) {
            $name = if ($edition -eq 'Lite') { "SonicRoute-$Tag-Lite-$arch.exe" } else { "SonicRoute-$Tag-$arch.exe" }
            $cached = Join-Path $AssetDirectory $name
            if (!(Test-Path -LiteralPath $cached)) { throw "Missing offline release asset: $cached" }
            $item = Get-Item -LiteralPath $cached
            $hash = (Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($expectedSums.ContainsKey($name) -and $expectedSums[$name] -ne $hash) {
                throw "Offline SHA256SUMS.txt mismatch for $name."
            }
            $assets[$edition] = [ordered]@{
                name = $name
                bytes = $item.Length
                sha256 = $hash
                url = "https://github.com/kunkunkunQoQ/SonicRoute/releases/download/$Tag/$name"
                local = $item.FullName
            }
        }
        if (!$commitSha) {
            try {
                $gitSha = (& git -C (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path rev-parse "$Tag^{commit}" 2>$null)
                if ($LASTEXITCODE -eq 0 -and $gitSha -match '^[0-9a-f]{40}$') { $commitSha = $gitSha.Trim() }
            } catch {}
        }
    }
    else {
        $api = 'https://api.github.com/repos/kunkunkunQoQ/SonicRoute'
        $headers = @{ 'User-Agent' = 'SonicRoute-PerformanceRunner' }
        $release = if ($Tag) {
            Invoke-RestMethod "$api/releases/tags/$([uri]::EscapeDataString($Tag))" -Headers $headers -TimeoutSec 30
        } else {
            Invoke-RestMethod "$api/releases/latest" -Headers $headers -TimeoutSec 30
        }
        $Tag = $release.tag_name
        if ($release.draft -or $release.prerelease -or $Tag -notmatch '^v\d+\.\d+(?:\.\d+)?$') {
            throw 'Select a published stable release.'
        }
        $releaseUrl = $release.html_url
        if (!$commitSha) {
            $revision = (Invoke-RestMethod "$api/git/ref/tags/$Tag" -Headers $headers -TimeoutSec 30).object
            while ($revision.type -eq 'tag') {
                $revision = (Invoke-RestMethod "$api/git/tags/$($revision.sha)" -Headers $headers -TimeoutSec 30).object
            }
            if ($revision.type -ne 'commit') { throw 'Release tag did not resolve to a commit.' }
            $commitSha = $revision.sha
        }
        foreach ($edition in $Editions) {
            $name = if ($edition -eq 'Lite') { "SonicRoute-$Tag-Lite-$arch.exe" } else { "SonicRoute-$Tag-$arch.exe" }
            $asset = $release.assets | Where-Object { $_.name -eq $name } | Select-Object -First 1
            if (!$asset -or $asset.digest -notmatch '^sha256:[0-9a-f]{64}$') { throw "Missing public SHA-256 for $name." }
            $cached = Join-Path $AssetDirectory $name
            if (!(Test-Path -LiteralPath $cached)) {
                $null = New-Item -ItemType Directory -Force -Path $AssetDirectory
                Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $cached -TimeoutSec 120
            }
            $item = Get-Item -LiteralPath $cached
            $hash = (Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash.ToLowerInvariant()
            if ("sha256:$hash" -ne $asset.digest -or $item.Length -ne $asset.size) {
                throw "Release verification failed for $name."
            }
            $assets[$edition] = [ordered]@{
                name = $name
                bytes = $item.Length
                sha256 = $hash
                url = $asset.browser_download_url
                local = $item.FullName
            }
        }
    }

    function Readings([string]$name) {
        $list = @()
        foreach ($process in [Diagnostics.Process]::GetProcessesByName($name)) {
            try { $list += [SonicRoute.ReleasePerformance.Probe]::Sample($process.Id) }
            finally { $process.Dispose() }
        }
        return $list
    }

    function Control([string]$verb, [string[]]$arguments = @(), [int]$timeoutMs = 6000) {
        $request = @{ Verb = $verb; Args = @($arguments) } | ConvertTo-Json -Compress
        $reply = [SonicRoute.ReleasePerformance.Probe]::Control($identity, $edition, $product.Id, $request, $timeoutMs)
        if ($reply.StartsWith('error:')) { throw $reply }
        return $reply
    }

    function Start-Product([string]$view, $job, $timer) {
        $start = New-Object System.Diagnostics.ProcessStartInfo($exe)
        $start.WorkingDirectory = Split-Path -Parent $exe
        $start.Arguments = $view
        $removeKeys = @()
        foreach ($key in $start.EnvironmentVariables.Keys) {
            if ($key -like 'SONICROUTE_*') { $removeKeys += $key }
        }
        foreach ($key in $removeKeys) { $start.EnvironmentVariables.Remove($key) }
        $start.EnvironmentVariables['SONICROUTE_DATA_DIRECTORY'] = $profilePath
        $start.EnvironmentVariables['SONICROUTE_INSTANCE_ID'] = $identity
        $start.EnvironmentVariables['SONICROUTE_DISABLE_DEFAULT_HOTKEYS'] = '1'
        $start.EnvironmentVariables['SONICROUTE_CANDIDATE_METRICS'] = '1'
        $timer.Restart()
        return $job.Start($start)
    }

    $hasNotificationArea = [SonicRoute.ReleasePerformance.Probe]::HasNotificationArea()
    if (!$hasNotificationArea -and !$AllowNoNotificationArea) {
        throw 'No Windows notification area (Shell_TrayWnd) on this desktop. Run on the interactive desktop or pass -AllowNoNotificationArea to record trayRegistered=false explicitly.'
    }

    function Wait-Product([string]$scenario, $timer, [int]$trialNumber) {
        $status = $null
        while ($timer.Elapsed.TotalSeconds -lt 15 -and !$product.HasExited) {
            try {
                $candidate = Control 'status' @() 5000 | ConvertFrom-Json
                if ($candidate.TrayRegistered -or (!$hasNotificationArea -and $AllowNoNotificationArea -and $candidate.Window -ne 0)) {
                    $status = $candidate
                    break
                }
            } catch {
                if ($timer.Elapsed.TotalSeconds -ge 14.5) { throw }
            }
            Start-Sleep -Milliseconds 15
        }
        $trayReplyMs = [Math]::Round($timer.Elapsed.TotalMilliseconds, 3)
        if (!$status) { throw 'Timed out waiting for isolated Native AOT instance readiness.' }
        $expectedDataDir = [IO.Path]::GetFullPath($profilePath)
        $actualDataDir = if ($status.DataDirectory) { [IO.Path]::GetFullPath([string]$status.DataDirectory) } else { '' }
        $trayOk = if ($hasNotificationArea) { [bool]$status.TrayRegistered } else { $status.Window -ne 0 }
        if ($status.Pid -ne $product.Id -or $status.Edition -ne $edition -or !$trayOk -or
            !$status.NativeAot -or $actualDataDir -ne $expectedDataDir) {
            throw "Product did not report the expected isolated Native AOT instance (pid=$($status.Pid)/$($product.Id), ed=$($status.Edition)/$edition, tray=$($status.TrayRegistered), win=$($status.Window), aot=$($status.NativeAot))."
        }
        $needsUi = $scenario -in @('main','panel','main-close','panel-close')
        $expectsMain = $scenario -in @('main','main-close')
        $title = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
        $views = @([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id))
        $visibleMs = $null
        if ($needsUi) {
            while ((!$title -or ($expectsMain -and $title -notmatch ' v\d+\.') -or (!$expectsMain -and $title -match ' v\d+\.')) -and
                   $timer.Elapsed.TotalSeconds -lt 15 -and !$product.HasExited) {
                Start-Sleep -Milliseconds 10
                $title = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
                $views = @([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id))
            }
            if (!$title -or ($expectsMain -and $title -notmatch ' v\d+\.') -or
                (!$expectsMain -and $title -match ' v\d+\.')) {
                throw "Expected native view did not appear for $scenario (observed: $($views -join ', '))."
            }
            $visibleMs = [Math]::Round($timer.Elapsed.TotalMilliseconds, 3)
            $readyMs = $visibleMs
            # For Full panel mode, wait briefly (<=250 ms) AFTER recording startup latency to observe companion view if it spawns right after quick panel.
            if (!$expectsMain -and $edition -eq 'Full') {
                Start-Sleep -Milliseconds 250
                $views = @([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id))
                $title = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
            }
        } else {
            $readyMs = $trayReplyMs
        }
        return [ordered]@{
            trialIndex = $trialNumber
            launchKind = if ($trialNumber -eq 1) { 'firstLaunch' } else { 'repeatedLaunch' }
            milliseconds = $readyMs
            trayReplyMilliseconds = $trayReplyMs
            visibleMilliseconds = $visibleMs
            trayRegistered = [bool]$status.TrayRegistered
            notificationAreaPresent = [bool]$hasNotificationArea
            hotkeysRegistered = [int]$status.Hotkeys
            viewTitle = $title
            visibleViews = @($views)
            visibleViewCount = $views.Count
            language = $status.Language
        }
    }

    function Start-Stimulus($stimJob) {
        $start = New-Object System.Diagnostics.ProcessStartInfo($AudioProbe)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $dur = $Seconds + $WarmupSeconds + 120
        $start.Arguments = "--source 64 `"`" $dur"
        $prevInEnc = $null
        try { $prevInEnc = [Console]::InputEncoding; [Console]::InputEncoding = $utf8NoBom } catch {}
        try {
            $process = [Diagnostics.Process]::Start($start)
        }
        finally {
            if ($null -ne $prevInEnc) { try { [Console]::InputEncoding = $prevInEnc } catch {} }
        }
        try {
            $stimJob.AssignExistingProcess($process)
            $read = Read-LineWithTimeout $process.StandardOutput 8000
            if ($read -ne 'READY') { throw "AudioProbe did not initialize the PCM source ($read)." }
            return $process
        }
        catch {
            try { $process.StandardInput.Close() } catch {}
            try { if (!$process.HasExited) { $process.Kill() } } catch {}
            $process.Dispose()
            throw
        }
    }

    function Observe([int]$duration, [int]$interval, [string]$scenario, $row) {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $hostStart = [SonicRoute.ReleasePerformance.Probe]::HostTimes()
        $next = 0.0
        $prevElapsed = $null
        $intervalDeltas = New-Object System.Collections.Generic.List[double]
        $delayedCount = 0
        $delayedTime = 0.0
        $delayThreshold = $interval * 1.5
        do {
            $now = $timer.Elapsed.TotalSeconds
            if ($null -ne $prevElapsed) {
                $dt = $now - $prevElapsed
                $intervalDeltas.Add($dt)
                if ($dt -gt $delayThreshold) {
                    $delayedCount++
                    $delayedTime += $dt
                }
            }
            $prevElapsed = $now
            if ($product.HasExited) { throw 'Product exited during sampling.' }
            if ($source -and $source.HasExited) { throw 'Audio stimulus exited during sampling.' }
            $accounting = $job.Accounting()
            $ids = @($job.ProcessIds())
            $processes = @($ids | ForEach-Object { [SonicRoute.ReleasePerformance.Probe]::Sample($_) })
            $shared = @(Readings 'audiodg')
            $sharedPids = @($shared | ForEach-Object { $_.Pid })
            $external = @($extraIds | Where-Object { $_ -notin $ids -and $_ -notin $sharedPids } |
                ForEach-Object { [SonicRoute.ReleasePerformance.Probe]::Sample($_) })
            $layer = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
            $views = @([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id))
            $row.samples.Add([ordered]@{
                elapsedSeconds = [math]::Round($now, 6)
                jobCpu100ns = $accounting[0]
                jobProcessesCreated = $accounting[1]
                jobActive = $accounting[2]
                jobTerminated = $accounting[3]
                viewTitle = $layer
                visibleViews = @($views)
                visibleViewCount = $views.Count
                processes = $processes
                externalHelpers = $external
                sharedAudioEngine = $shared
                stimulus = if ($source) { [SonicRoute.ReleasePerformance.Probe]::Sample($source.Id) } else { $null }
            })
            if ($product.Id -notin $ids) { throw 'The product was missing from job accounting.' }
            if (($scenario -in @('tray','soak','main-close','panel-close')) -and $layer) {
                throw "A product view was unexpectedly visible during $scenario ($layer)."
            }
            if (($scenario -in @('main','panel')) -and $layer -ne $row.startup[$row.startup.Count - 1].viewTitle) {
                throw 'The measured view closed or changed.'
            }
            if ($now -ge $duration) { break }
            $next = [Math]::Min([double]$duration, [Math]::Max($next + $interval, [Math]::Floor($now / $interval) * $interval + $interval))
            $delay = [math]::Max(0.0, $next - $timer.Elapsed.TotalSeconds)
            if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][math]::Ceiling($delay * 1000)) }
        } while ($true)

        $hostEnd = [SonicRoute.ReleasePerformance.Probe]::HostTimes()
        $dIdle = [double]($hostEnd[0] - $hostStart[0])
        $dKernel = [double]($hostEnd[1] - $hostStart[1])
        $dUser = [double]($hostEnd[2] - $hostStart[2])
        $dTotal = $dKernel + $dUser
        if ($dTotal -gt 0) {
            $row.evidence.hostBusyPercent = [math]::Round(([math]::Max(0.0, ($dTotal - $dIdle) / $dTotal)) * 100.0, 2)
        }
        $totalSpan = if ($row.samples.Count -ge 2) { $row.samples[$row.samples.Count - 1].elapsedSeconds - $row.samples[0].elapsedSeconds } else { 0.0 }
        $meanDt = if ($intervalDeltas.Count -gt 0) { ($intervalDeltas | Measure-Object -Average).Average } else { 0.0 }
        $maxDt = if ($intervalDeltas.Count -gt 0) { ($intervalDeltas | Measure-Object -Maximum).Maximum } else { 0.0 }
        $row.evidence.samplingQuality = [ordered]@{
            targetIntervalSeconds = $interval
            measuredIntervals = $intervalDeltas.Count
            meanIntervalSeconds = [math]::Round($meanDt, 4)
            maxIntervalSeconds = [math]::Round($maxDt, 4)
            delayedIntervals = $delayedCount
            delayedTimeFraction = if ($totalSpan -gt 0) { [math]::Round($delayedTime / $totalSpan, 4) } else { 0.0 }
        }
    }

    function Write-Report($report) {
        $private = Join-Path $root 'run.private.json'
        $privateTemp = Join-Path $root 'run.private.json.tmp'
        $publicTemp = Join-Path $root 'run.json.tmp'
        Write-Utf8NoBom $privateTemp ($report | ConvertTo-Json -Depth 15)
        Move-Item -LiteralPath $privateTemp -Destination $private -Force
        & node (Join-Path $PSScriptRoot 'anonymize.cjs') $private $publicTemp $PublicRunOrder
        if ($LASTEXITCODE -ne 0) { throw 'Public report anonymization failed.' }
        Move-Item -LiteralPath $publicTemp -Destination (Join-Path $root 'run.json') -Force
    }

    $cpu = @(Get-CimInstance Win32_Processor | Select-Object NumberOfLogicalProcessors)
    $os = Get-CimInstance Win32_OperatingSystem
    $computer = Get-CimInstance Win32_ComputerSystem
    $display = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    $workloads = New-Object System.Collections.Generic.List[object]
    $report = [ordered]@{
        schema = 2
        release = $Tag
        releaseUrl = $releaseUrl
        releaseCommit = $commitSha
        startedUtc = [DateTime]::UtcNow.ToString('o')
        finishedUtc = $null
        complete = $false
        method = [ordered]@{
            protocol = 'release-resource-v2'
            seconds = $Seconds
            intervalSeconds = $IntervalSeconds
            soakSeconds = $SoakSeconds
            soakIntervalSeconds = $SoakIntervalSeconds
            startupTrials = $StartupTrials
            warmupSeconds = $WarmupSeconds
            rounds = $Rounds
            alternatingEditionOrder = ($Rounds -gt 1 -and $Editions.Count -gt 1)
            disableDefaultHotkeys = $true
            sequentialExclusiveLock = $true
            notificationAreaPresent = [bool]$hasNotificationArea
        }
        environment = [ordered]@{
            os = $os.Caption
            osVersion = "$($os.Version).$($display.UBR)"
            osRelease = $display.DisplayVersion
            architecture = $arch
            logicalProcessors = [int](($cpu | Measure-Object NumberOfLogicalProcessors -Sum).Sum)
            memoryBytes = [int64]$computer.TotalPhysicalMemory
            powerScheme = ((& powercfg /getactivescheme) -join ' ').Trim()
            powerShell = $PSVersionTable.PSVersion.ToString()
            notes = $EnvironmentNotes
        }
        stimulus = if ($AudioProbe) {
            [ordered]@{
                file = (Split-Path -Leaf $AudioProbe)
                sha256 = (Get-FileHash -LiteralPath $AudioProbe -Algorithm SHA256).Hash.ToLowerInvariant()
                description = 'Quiet 400 Hz stereo PCM from the repository AudioProbe'
            }
        } else { $null }
        assets = [ordered]@{}
        scenarios = $workloads
    }
    foreach ($edition in $Editions) {
        $public = [ordered]@{}
        foreach ($key in @('name','bytes','sha256','url')) { $public[$key] = $assets[$edition][$key] }
        $report.assets[$edition] = $public
    }
    Write-Report $report

    for ($round = 1; $round -le $Rounds; $round++) {
        $roundEditions = if ($round % 2 -eq 0 -and $Editions.Count -gt 1) {
            $rev = @($Editions)
            [Array]::Reverse($rev)
            $rev
        } else {
            @($Editions)
        }

        foreach ($scenario in $Scenarios) {
            foreach ($edition in $roundEditions) {
                $row = [ordered]@{
                    id = $scenario
                    edition = $edition
                    round = $round
                    editionOrder = @($roundEditions)
                    status = 'not-run'
                    reason = $null
                    startup = New-Object System.Collections.Generic.List[object]
                    evidence = [ordered]@{}
                    samples = New-Object System.Collections.Generic.List[object]
                }
                $workloads.Add($row)
                Write-Host "$Tag [Round $round/$Rounds] $edition $scenario"

                if ($scenario -in @('device-link','casting') -and ($edition -eq 'Lite' -or !$InteractiveDevices)) {
                    $row.status = if ($edition -eq 'Lite') { 'unsupported' } else { 'not-run' }
                    $row.reason = if ($edition -eq 'Lite') { 'This feature is Full-only.' } else { $DeviceUnavailableReason }
                    Write-Report $report
                    continue
                }
                if ($scenario -in @('native-route','multi-output') -and !$AudioProbe) {
                    $row.reason = 'No AudioProbe stimulus was supplied.'
                    Write-Report $report
                    continue
                }

                $asset = $assets[$edition]
                $caseDirectory = Join-Path (Join-Path $root 'profiles') ("r{0}-{1}-{2}" -f $round, $edition, $scenario)
                $null = New-Item -ItemType Directory -Path $caseDirectory
                $exe = Join-Path $caseDirectory $asset.name
                Copy-Item -LiteralPath $asset.local -Destination $exe
                if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $asset.sha256) {
                    throw "Copied release digest failed for $($asset.name)."
                }
                $source = $null
                $stimJob = $null
                $product = $null
                $job = $null
                $extraIds = @()
                $routed = $false
                try {
                    $trials = if ($scenario -in @('tray','main','panel')) { $StartupTrials } else { 1 }
                    for ($trial = 1; $trial -le $trials; $trial++) {
                        $identity = 'Perf_' + [guid]::NewGuid().ToString('N')
                        $profilePath = Join-Path $caseDirectory "trial-$trial"
                        $job = New-Object SonicRoute.ReleasePerformance.Job
                        $timer = New-Object System.Diagnostics.Stopwatch
                        $view = switch ($scenario) {
                            'main' { '--main' }
                            'main-close' { '--main' }
                            'panel' { '--panel' }
                            'panel-close' { '--panel' }
                            default { '' }
                        }
                        $product = Start-Product $view $job $timer
                        $row.startup.Add((Wait-Product $scenario $timer $trial))
                        if ($trial -lt $trials) {
                            $null = Control 'exit'
                            if (!$product.WaitForExit(8000)) { throw 'Product did not exit between startup repetitions.' }
                            $product.Dispose()
                            $product = $null
                            $job.Dispose()
                            $job = $null
                        }
                    }

                    if ($scenario -in @('main-close','panel-close')) {
                        # Hold UI open briefly to establish steady open footprint, snapshot pre-close memory/handles/threads, then close.
                        Start-Sleep -Seconds 5
                        $preIds = @($job.ProcessIds())
                        $preViews = @([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id))
                        $row.evidence.preClose = [ordered]@{
                            visibleViews = @($preViews)
                            visibleViewCount = $preViews.Count
                            processes = @($preIds | ForEach-Object { [SonicRoute.ReleasePerformance.Probe]::Sample($_) })
                        }
                        $closeTimer = [Diagnostics.Stopwatch]::StartNew()
                        if ($scenario -eq 'panel-close') {
                            try { $null = Control 'panel' } catch { $null = [SonicRoute.ReleasePerformance.Probe]::CloseVisibleViews($product.Id) }
                        } else {
                            $null = [SonicRoute.ReleasePerformance.Probe]::CloseVisibleViews($product.Id)
                        }
                        while (@([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id)).Count -gt 0 -and $closeTimer.Elapsed.TotalSeconds -lt 10) {
                            Start-Sleep -Milliseconds 10
                            if ($closeTimer.Elapsed.TotalMilliseconds -gt 1500) {
                                $null = [SonicRoute.ReleasePerformance.Probe]::CloseVisibleViews($product.Id)
                            }
                        }
                        if (@([SonicRoute.ReleasePerformance.Probe]::VisibleViews($product.Id)).Count -gt 0) {
                            throw "UI view did not hide for $scenario."
                        }
                        $row.evidence.closeHideMilliseconds = [Math]::Round($closeTimer.Elapsed.TotalMilliseconds, 3)
                    }

                    if ($scenario -in @('native-route','multi-output')) {
                        $default = Control 'default' @('render','multimedia')
                        $parsedDevices = (Control 'devices' @('render')) | ConvertFrom-Json
                        $devices = @()
                        foreach ($devItem in $parsedDevices) { $devices += $devItem }
                        $other = @($devices | Where-Object { $_.Id -ne $default } | Sort-Object Name, Id)
                        $row.evidence.endpoints = @($devices | Select-Object Name, Id)
                        $row.evidence.defaultEndpoint = $default
                        $selected = @(if ($scenario -eq 'native-route' -and $PrimaryEndpoint) {
                            $other | Where-Object { $_.Name -eq $PrimaryEndpoint -or $_.Name -like "*$PrimaryEndpoint*" } | Select-Object -First 1
                        } elseif ($scenario -eq 'multi-output' -and $MirrorEndpoints) {
                            $matched = @()
                            foreach ($pat in $MirrorEndpoints) {
                                $hit = $other | Where-Object { $_.Name -eq $pat -or $_.Name -like "*$pat*" } | Select-Object -First 1
                                if ($hit -and !($matched | Where-Object { $_.Id -eq $hit.Id })) { $matched += $hit }
                            }
                            $matched
                        } elseif ($scenario -eq 'multi-output') {
                            $other | Select-Object -First 2
                        } else {
                            $other | Select-Object -First 1
                        })
                        $required = if ($scenario -eq 'multi-output') { 2 } else { 1 }
                        if ($selected.Count -ne $required) {
                            $row.status = 'unsupported'
                            throw "Need $required distinct non-default render endpoint(s) matching the selection."
                        }
                        $row.evidence.selected = @($selected | Select-Object Name, Id)
                        $stimJob = New-Object SonicRoute.ReleasePerformance.Job
                        $source = Start-Stimulus $stimJob
                        $sourceId = [string]$source.Id
                        if ($scenario -eq 'native-route') {
                            $routed = $true
                            $routeTimer = [Diagnostics.Stopwatch]::StartNew()
                            $row.evidence.routeReply = Control 'route' @($sourceId,'render',$selected[0].Id)
                            $row.evidence.readback = Control 'route' @($sourceId,'render')
                            if ($row.evidence.readback -ne $selected[0].Id) { throw 'Native route policy readback failed.' }
                            $row.evidence.routePolicyMilliseconds = [Math]::Round($routeTimer.Elapsed.TotalMilliseconds, 3)
                            $source.StandardInput.AutoFlush = $true
                            $source.StandardInput.WriteLine('reopen-policy')
                            $row.evidence.activeStream = Read-LineWithTimeout $source.StandardOutput 8000
                            if ($row.evidence.activeStream -ne "ACTIVE $($selected[0].Id)") {
                                $row.status = 'inconclusive'
                                throw 'The audio source did not reopen on the endpoint returned by Windows policy.'
                            }
                        }
                        else {
                            $defaultToken = '@@SYSTEM_DEFAULT@@'
                            $sinkArgs = @($sourceId, $defaultToken, $defaultToken) + @($selected | ForEach-Object { $_.Id })
                            $row.evidence.routeReply = Control 'outputs-set' $sinkArgs
                        }
                    }

                    if ($scenario -in @('device-link','casting')) {
                        $null = Control 'activate'
                        $description = Read-Host "Set up the real $scenario workload in the isolated Full instance. Enter the peer model, transport, and workload (or blank to skip)"
                        if (!$description.Trim()) {
                            $row.reason = 'Operator skipped the real-device setup.'
                            continue
                        }
                        $row.evidence.operatorSetup = $description
                        $entered = Read-Host 'Enter any dedicated local helpers outside the job as space-separated PIDs, or press Enter'
                        $extraIds = @($entered.Split(' ', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { [int]$_ } | Sort-Object -Unique)
                    }

                    Start-Sleep -Seconds $report.method.warmupSeconds
                    if ($scenario -eq 'multi-output') {
                        $row.evidence.before = Control 'mirror-status' @($sourceId) | ConvertFrom-Json
                    }
                    $duration = if ($scenario -eq 'soak') { $SoakSeconds } else { $Seconds }
                    $interval = if ($scenario -eq 'soak') { $SoakIntervalSeconds } else { $IntervalSeconds }
                    Observe $duration $interval $scenario $row
                    if ($scenario -eq 'multi-output') {
                        $row.evidence.after = Control 'mirror-status' @($sourceId) | ConvertFrom-Json
                        foreach ($target in $selected) {
                            $first = @($row.evidence.before.Sinks | Where-Object { $_.Endpoint -eq $target.Id })
                            $last = @($row.evidence.after.Sinks | Where-Object { $_.Endpoint -eq $target.Id })
                            if (!$row.evidence.after.Active -or $first.Count -ne 1 -or $last.Count -ne 1 -or
                                $last[0].SubmittedFrames -le $first[0].SubmittedFrames) {
                                $row.status = 'inconclusive'
                                throw 'Both selected WASAPI mirror sinks must submit frames through the full window.'
                            }
                        }
                    }
                    if ($scenario -eq 'native-route') {
                        $row.evidence.finalReadback = Control 'route' @($sourceId,'render')
                        if ($row.evidence.finalReadback -ne $selected[0].Id) { throw 'Native policy changed during the run.' }
                    }
                    if ($scenario -in @('device-link','casting')) {
                        $row.evidence.operatorResult = Read-Host 'Describe what the real peer received for the entire window. Leave blank if unverified'
                        if (!$row.evidence.operatorResult.Trim()) { $row.status = 'inconclusive'; throw 'Real-device workload was not confirmed.' }
                    }
                    $row.status = 'measured'
                }
                catch {
                    if ($row.status -notin @('unsupported','inconclusive')) { $row.status = 'failed' }
                    $row.reason = $_.Exception.Message.Replace($root, '<run-directory>')
                    Write-Warning "$edition ${scenario} (R$round): $($row.reason)"
                }
                finally {
                    if ($routed -and $source -and !$source.HasExited -and $product -and !$product.HasExited) {
                        try { $row.evidence.routeCleanup = Control 'route' @([string]$source.Id,'render','default') }
                        catch { $row.evidence.routeCleanup = $_.Exception.Message; $row.status = 'failed'; $row.reason = 'Native route cleanup did not confirm.' }
                    }
                    if ($source) {
                        try {
                            try { $source.StandardInput.Close() } catch {}
                            $row.evidence.stimulusCleanExit = $source.WaitForExit(4000) -and $source.ExitCode -eq 0
                        }
                        finally { $source.Dispose() }
                    }
                    if ($stimJob) { $stimJob.Dispose() }
                    if ($product) {
                        try {
                            if (!$product.HasExited) { $null = Control 'exit'; $null = $product.WaitForExit(8000) }
                            if ($product.HasExited) { $row.evidence.exitCode = $product.ExitCode }
                            $row.evidence.cleanExit = $product.HasExited -and $row.evidence.exitCode -eq 0
                        }
                        catch {
                            $row.evidence.cleanExit = $false
                            $row.evidence.exitError = $_.Exception.Message.Replace($root, '<run-directory>')
                        }
                        finally { $product.Dispose() }
                    }
                    if ($job) { $job.Dispose() }
                    if ($row.status -eq 'measured' -and (!$row.evidence.cleanExit -or ($source -and !$row.evidence.stimulusCleanExit))) {
                        $row.reason = 'Clean shutdown could not be verified.'
                    }
                    Write-Report $report
                }
            }
        }
    }

    $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
    $report.complete = $true
    Write-Report $report
    Write-Host (Join-Path $root 'run.json')
}
finally {
    if ($mutexAcquired) {
        try { $perfMutex.ReleaseMutex() } catch {}
    }
    $perfMutex.Dispose()
}
