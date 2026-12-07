#Requires -Version 7.4
[CmdletBinding()]
param(
    [string]$Tag,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$AssetDirectory,
    [string]$AudioProbe,
    [string]$PrimaryEndpoint,
    [string[]]$MirrorEndpoints,
    [ValidateSet('Full','Lite')][string[]]$Editions = @('Full','Lite'),
    [ValidateSet('tray','main','panel','native-route','multi-output','device-link','casting','soak')]
    [string[]]$Scenarios = @('tray','main','panel','native-route','multi-output','device-link','casting','soak'),
    [ValidateRange(10,300)][int]$Seconds = 30,
    [ValidateRange(60,86400)][int]$SoakSeconds = 300,
    [ValidateRange(1,60)][int]$IntervalSeconds = 2,
    [ValidateRange(1,60)][int]$SoakIntervalSeconds = 10,
    [ValidateRange(1,10)][int]$StartupTrials = 3,
    [switch]$InteractiveDevices,
    [string]$DeviceUnavailableReason = 'A real peer or casting session was not configured for this run.',
    [string]$EnvironmentNotes = '',
    [ValidateRange(0,1000000)][int]$PublicRunOrder = 0
)

$ErrorActionPreference = 'Stop'
$null = Get-Command node -ErrorAction Stop
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell on Windows.' }
if ([Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) { throw 'Run from the signed-in Windows desktop.' }
if ($IntervalSeconds -gt $Seconds -or $SoakIntervalSeconds -gt $SoakSeconds) { throw 'The interval must fit the window.' }
if ($Editions.Count -ne @($Editions | Select-Object -Unique).Count -or $Scenarios.Count -ne @($Scenarios | Select-Object -Unique).Count) {
    throw 'Choose each edition and scenario at most once.'
}
if ($AudioProbe) { $AudioProbe = (Get-Item -LiteralPath $AudioProbe).FullName }
if (!('SonicRoute.ReleasePerformance.Probe' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'ProcessProbe.cs') }

$api = 'https://api.github.com/repos/kunkunkunQoQ/SonicRoute'
$release = if ($Tag) { Invoke-RestMethod "$api/releases/tags/$([uri]::EscapeDataString($Tag))" } else { Invoke-RestMethod "$api/releases/latest" }
$Tag = $release.tag_name
if ($release.draft -or $release.prerelease -or $Tag -notmatch '^v\d+\.\d+(?:\.\d+)?$') { throw 'Select a published stable release.' }
$revision = (Invoke-RestMethod "$api/git/ref/tags/$Tag").object
while ($revision.type -eq 'tag') { $revision = (Invoke-RestMethod "$api/git/tags/$($revision.sha)").object }
if ($revision.type -ne 'commit') { throw 'Release tag did not resolve to a commit.' }

$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RunDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new run directory to retain all existing observations.' }
$null = New-Item -ItemType Directory -Path $root
if (!$AssetDirectory) { $AssetDirectory = Join-Path $root 'downloads' }
$assets = @{}
$arch = ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture).ToString().ToLowerInvariant()
foreach ($edition in $Editions) {
    $name = if ($edition -eq 'Lite') { "SonicRoute-$Tag-Lite-$arch.exe" } else { "SonicRoute-$Tag-$arch.exe" }
    $asset = $release.assets | Where-Object name -eq $name
    if (!$asset -or $asset.digest -notmatch '^sha256:[0-9a-f]{64}$') { throw "Missing public SHA-256 for $name." }
    $cached = Join-Path $AssetDirectory $name
    if (!(Test-Path -LiteralPath $cached)) {
        $null = New-Item -ItemType Directory -Force -Path $AssetDirectory
        Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $cached
    }
    $item = Get-Item -LiteralPath $cached
    $hash = (Get-FileHash -LiteralPath $cached).Hash.ToLowerInvariant()
    if ("sha256:$hash" -ne $asset.digest -or $item.Length -ne $asset.size) { throw "Release verification failed for $name." }
    $assets[$edition] = [ordered]@{ name=$name; bytes=$item.Length; sha256=$hash; url=$asset.browser_download_url; local=$item.FullName }
}

function Readings([string]$name) {
    foreach ($process in [Diagnostics.Process]::GetProcessesByName($name)) {
        try { [SonicRoute.ReleasePerformance.Probe]::Sample($process.Id) }
        finally { $process.Dispose() }
    }
}

function Control([string]$verb, [string[]]$arguments = @(), [int]$timeoutMs = 6000) {
    $request = @{ Verb=$verb; Args=$arguments } | ConvertTo-Json -Compress
    $reply = [SonicRoute.ReleasePerformance.Probe]::Control($identity, $edition, $product.Id, $request, $timeoutMs)
    if ($reply.StartsWith('error:')) { throw $reply }
    $reply
}

function Start-Product([string]$view, $job, $timer) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = Split-Path -Parent $exe
    $start.Arguments = $view
    foreach ($key in @($start.Environment.Keys | Where-Object { $_ -like 'SONICROUTE_*' })) {
        $null = $start.Environment.Remove($key)
    }
    $start.Environment['SONICROUTE_DATA_DIRECTORY'] = $profilePath
    $start.Environment['SONICROUTE_INSTANCE_ID'] = $identity
    $timer.Restart()
    return $job.Start($start)
}

function Wait-Product([string]$scenario, $timer) {
    $status = Control 'status' @() 15000 | ConvertFrom-Json
    if ($status.Pid -ne $product.Id -or $status.Edition -ne $edition -or !$status.TrayRegistered -or
        !$status.NativeAot -or $status.DataDirectory -ne $profilePath) {
        throw 'Product did not report the expected isolated Native AOT tray instance.'
    }
    $title = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
    if ($scenario -in 'main','panel') {
        while (!$title -and $timer.Elapsed.TotalSeconds -lt 15 -and !$product.HasExited) {
            Start-Sleep -Milliseconds 20
            $title = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
        }
        if (!$title -or ($scenario -eq 'main' -and $title -notmatch ' v\d+\.') -or
            ($scenario -eq 'panel' -and $title -match ' v\d+\.')) { throw 'Expected native view did not appear.' }
    }
    [ordered]@{ milliseconds=[Math]::Round($timer.Elapsed.TotalMilliseconds,3); trayRegistered=$status.TrayRegistered
        hotkeysRegistered=$status.Hotkeys; viewTitle=$title; language=$status.Language }
}

function Start-Stimulus {
    $start = [Diagnostics.ProcessStartInfo]::new($AudioProbe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    foreach ($argument in @('--source','64','',"$($Seconds + 60)")) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $read = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(8)).GetAwaiter().GetResult()
        if ($read -ne 'READY') { throw "AudioProbe did not initialize the PCM source ($read)." }
        return $process
    }
    catch {
        $process.StandardInput.Close()
        $process.Dispose()
        throw
    }
}

function Observe([int]$duration, [int]$interval, [string]$scenario, $row) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $next = 0
    do {
        $now = $timer.Elapsed.TotalSeconds
        if ($product.HasExited) { throw 'Product exited during sampling.' }
        if ($source -and $source.HasExited) { throw 'Audio stimulus exited during sampling.' }
        $accounting = $job.Accounting()
        $ids = @($job.ProcessIds())
        $processes = @($ids | ForEach-Object { [SonicRoute.ReleasePerformance.Probe]::Sample($_) })
        $shared = @(Readings 'audiodg')
        $external = @($extraIds | Where-Object { $_ -notin $ids -and $_ -notin $shared.Pid } |
            ForEach-Object { [SonicRoute.ReleasePerformance.Probe]::Sample($_) })
        $layer = [SonicRoute.ReleasePerformance.Probe]::VisibleView($product.Id)
        $row.samples.Add([ordered]@{ elapsedSeconds=[math]::Round($now,6); jobCpu100ns=$accounting[0]
            jobProcessesCreated=$accounting[1]; jobActive=$accounting[2]; jobTerminated=$accounting[3]
            viewTitle=$layer; processes=$processes; externalHelpers=$external; sharedAudioEngine=$shared
            stimulus=if ($source) { [SonicRoute.ReleasePerformance.Probe]::Sample($source.Id) } else { $null } })
        if ($product.Id -notin $ids) { throw 'The product was missing from job accounting.' }
        if (($scenario -in 'tray','soak') -and $layer) { throw 'A product view opened during the tray measurement.' }
        if (($scenario -in 'main','panel') -and $layer -ne $row.startup[-1].viewTitle) { throw 'The measured view closed or changed.' }
        if ($now -ge $duration) { break }
        $next = [Math]::Min($duration, [Math]::Max($next + $interval, [Math]::Floor($now / $interval) * $interval + $interval))
        $delay = [math]::Max(0.0, $next - $timer.Elapsed.TotalSeconds)
        if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][math]::Ceiling($delay * 1000)) }
    } while ($true)
}

function Write-Report($report) {
    $private = Join-Path $root 'run.private.json'
    $privateTemp = Join-Path $root 'run.private.json.tmp'
    $publicTemp = Join-Path $root 'run.json.tmp'
    $report | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $privateTemp -Encoding utf8NoBOM
    Move-Item -LiteralPath $privateTemp -Destination $private -Force
    & node (Join-Path $PSScriptRoot 'anonymize.cjs') $private $publicTemp $PublicRunOrder
    if ($LASTEXITCODE -ne 0) { throw 'Public report anonymization failed.' }
    Move-Item -LiteralPath $publicTemp -Destination (Join-Path $root 'run.json') -Force
}

$cpu = @(Get-CimInstance Win32_Processor | Select-Object NumberOfLogicalProcessors)
$os = Get-CimInstance Win32_OperatingSystem
$computer = Get-CimInstance Win32_ComputerSystem
$display = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$workloads = [Collections.Generic.List[object]]::new()
$report = [ordered]@{ schema=1; release=$Tag; releaseUrl=$release.html_url; releaseCommit=$revision.sha
    startedUtc=[DateTime]::UtcNow.ToString('o'); finishedUtc=$null; complete=$false
    method=[ordered]@{ seconds=$Seconds; intervalSeconds=$IntervalSeconds; soakSeconds=$SoakSeconds
        soakIntervalSeconds=$SoakIntervalSeconds; startupTrials=$StartupTrials; warmupSeconds=10 }
    environment=[ordered]@{ os=$os.Caption; osVersion="$($os.Version).$($display.UBR)"
        osRelease=$display.DisplayVersion; architecture=$arch; logicalProcessors=($cpu | Measure-Object NumberOfLogicalProcessors -Sum).Sum
        memoryBytes=$computer.TotalPhysicalMemory; powerScheme=((& powercfg /getactivescheme) -join ' ').Trim()
        powerShell=$PSVersionTable.PSVersion.ToString(); notes=$EnvironmentNotes }
    stimulus=if ($AudioProbe) { [ordered]@{ file=(Split-Path -Leaf $AudioProbe); sha256=(Get-FileHash -LiteralPath $AudioProbe).Hash.ToLowerInvariant()
        description='Quiet 400 Hz stereo PCM from the repository AudioProbe' } } else { $null }
    assets=[ordered]@{}; scenarios=$workloads }
foreach ($edition in $Editions) {
    $public = [ordered]@{}
    foreach ($key in 'name','bytes','sha256','url') { $public[$key] = $assets[$edition][$key] }
    $report.assets[$edition] = $public
}
Write-Report $report

# Alternate editions per workload. Launch a fresh release process for each observation.
foreach ($scenario in $Scenarios) {
    foreach ($edition in $Editions) {
        $row = [ordered]@{ id=$scenario; edition=$edition; status='not-run'; reason=$null
            startup=[Collections.Generic.List[object]]::new(); evidence=[ordered]@{}
            samples=[Collections.Generic.List[object]]::new() }
        $workloads.Add($row)
        Write-Host "$Tag $edition $scenario"
        if ($scenario -in 'device-link','casting' -and ($edition -eq 'Lite' -or !$InteractiveDevices)) {
            $row.status = if ($edition -eq 'Lite') { 'unsupported' } else { 'not-run' }
            $row.reason = if ($edition -eq 'Lite') { 'This feature is Full-only.' } else { $DeviceUnavailableReason }
            Write-Report $report
            continue
        }
        if ($scenario -in 'native-route','multi-output' -and !$AudioProbe) {
            $row.reason = 'No AudioProbe stimulus was supplied.'
            Write-Report $report
            continue
        }
        $asset = $assets[$edition]
        $caseDirectory = Join-Path $root "profiles/$edition-$scenario"
        $null = New-Item -ItemType Directory -Path $caseDirectory
        $exe = Join-Path $caseDirectory $asset.name
        Copy-Item -LiteralPath $asset.local -Destination $exe
        if ((Get-FileHash -LiteralPath $exe).Hash -ne $asset.sha256) { throw "Copied release digest failed for $($asset.name)." }
        $source = $null
        $product = $null
        $job = $null
        $extraIds = @()
        $routed = $false
        try {
            $trials = if ($scenario -in 'tray','main','panel') { $StartupTrials } else { 1 }
            for ($trial = 1; $trial -le $trials; $trial++) {
                $identity = 'Perf_' + [guid]::NewGuid().ToString('N')
                $profilePath = Join-Path $caseDirectory "trial-$trial"
                $job = [SonicRoute.ReleasePerformance.Job]::new()
                $timer = [Diagnostics.Stopwatch]::new()
                $view = switch ($scenario) { 'main' { '--main' }; 'panel' { '--panel' }; default { '' } }
                $product = Start-Product $view $job $timer
                $row.startup.Add((Wait-Product $scenario $timer))
                if ($trial -lt $trials) {
                    $null = Control 'exit'
                    if (!$product.WaitForExit(8000)) { throw 'Product did not exit between startup repetitions.' }
                    $product.Dispose()
                    $product = $null
                    $job.Dispose()
                    $job = $null
                }
            }

            if ($scenario -in 'native-route','multi-output') {
                $default = Control 'default' @('render','multimedia')
                $devices = @(Control 'devices' @('render') | ConvertFrom-Json)
                $other = @($devices | Where-Object Id -ne $default | Sort-Object Name,Id)
                $row.evidence.endpoints = @($devices | Select-Object Name, Id)
                $row.evidence.defaultEndpoint = $default
                $selected = if ($scenario -eq 'native-route' -and $PrimaryEndpoint) { @($other | Where-Object Name -eq $PrimaryEndpoint) }
                    elseif ($scenario -eq 'multi-output' -and $MirrorEndpoints) { @($other | Where-Object Name -in $MirrorEndpoints) }
                    elseif ($scenario -eq 'multi-output') { @($other | Select-Object -First 2) }
                    else { @($other | Select-Object -First 1) }
                $required = if ($scenario -eq 'multi-output') { 2 } else { 1 }
                if ($selected.Count -ne $required) {
                    $row.status = 'unsupported'
                    throw "Need $required distinct non-default render endpoint(s) matching the selection."
                }
                $row.evidence.selected = @($selected | Select-Object Name, Id)
                $source = Start-Stimulus
                $sourceId = [string]$source.Id
                if ($scenario -eq 'native-route') {
                    $routed = $true
                    $routeTimer = [Diagnostics.Stopwatch]::StartNew()
                    $row.evidence.routeReply = Control 'route' @($sourceId,'render',$selected[0].Id)
                    $row.evidence.readback = Control 'route' @($sourceId,'render')
                    if ($row.evidence.readback -ne $selected[0].Id) { throw 'Native route policy readback failed.' }
                    $row.evidence.routePolicyMilliseconds = [Math]::Round($routeTimer.Elapsed.TotalMilliseconds,3)
                    $source.StandardInput.AutoFlush = $true
                    $source.StandardInput.WriteLine('reopen-policy')
                    $row.evidence.activeStream = $source.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(8)).GetAwaiter().GetResult()
                    if ($row.evidence.activeStream -ne "ACTIVE $($selected[0].Id)") {
                        $row.status = 'inconclusive'
                        throw 'The audio source did not reopen on the endpoint returned by Windows policy.'
                    }
                }
                else {
                    $defaultToken = '@@SYSTEM_DEFAULT@@'
                    $row.evidence.routeReply = Control 'outputs-set' (@($sourceId,$defaultToken,$defaultToken) + @($selected.Id))
                }
            }

            if ($scenario -in 'device-link','casting') {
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
            if ($scenario -eq 'multi-output') { $row.evidence.before = Control 'mirror-status' @($sourceId) | ConvertFrom-Json }
            $duration = if ($scenario -eq 'soak') { $SoakSeconds } else { $Seconds }
            $interval = if ($scenario -eq 'soak') { $SoakIntervalSeconds } else { $IntervalSeconds }
            Observe $duration $interval $scenario $row
            if ($scenario -eq 'multi-output') {
                $row.evidence.after = Control 'mirror-status' @($sourceId) | ConvertFrom-Json
                foreach ($target in $selected) {
                    $first = @($row.evidence.before.Sinks | Where-Object Endpoint -eq $target.Id)
                    $last = @($row.evidence.after.Sinks | Where-Object Endpoint -eq $target.Id)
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
            if ($scenario -in 'device-link','casting') {
                $row.evidence.operatorResult = Read-Host 'Describe what the real peer received for the entire window. Leave blank if unverified'
                if (!$row.evidence.operatorResult.Trim()) { $row.status = 'inconclusive'; throw 'Real-device workload was not confirmed.' }
            }
            $row.status = 'measured'
        }
        catch {
            if ($row.status -notin 'unsupported','inconclusive') { $row.status = 'failed' }
            $row.reason = $_.Exception.Message.Replace($root, '<run-directory>')
            Write-Warning "$edition ${scenario}: $($row.reason)"
        }
        finally {
            if ($routed -and $source -and !$source.HasExited -and $product -and !$product.HasExited) {
                try { $row.evidence.routeCleanup = Control 'route' @([string]$source.Id,'render','default') }
                catch { $row.evidence.routeCleanup = $_.Exception.Message; $row.status = 'failed'; $row.reason = 'Native route cleanup did not confirm.' }
            }
            if ($source) {
                try {
                    $source.StandardInput.Close()
                    $row.evidence.stimulusCleanExit = $source.WaitForExit(4000) -and $source.ExitCode -eq 0
                }
                finally { $source.Dispose() }
            }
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
                $row.reason = 'Measurement window completed. Graceful shutdown was not verified.'
            }
            Write-Report $report
        }
    }
}
$report.finishedUtc = [DateTime]::UtcNow.ToString('o')
$report.complete = $true
Write-Report $report
Write-Host (Join-Path $root 'run.json')
