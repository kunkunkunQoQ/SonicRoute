#!/usr/bin/env node
'use strict';
// Public evidence only: aliases are scoped to a run; never publish the private source files.
// Supports privacyVersion 1 (historical schema 1 runs) and privacyVersion 2 (rebuilt schema 2 runs).

function anonymize(input, order = 0) {
  const isV2 = input.schema === 2 || input.privacyVersion === 2;
  const already = input.privacyVersion === 1 || input.privacyVersion === 2;
  const ids = new Map(), names = new Map(), pids = new Map(), instances = new Map();
  const idPattern = /\{0\.0\.[01]\.00000000\}\.\{[0-9a-f-]{36}\}/gi;

  const endpoint = id => {
    if (typeof id !== 'string') return id;
    if (id === 'None' || id === 'unavailable' || id === 'not_tested') return id;
    if (/^Endpoint-\d+$/.test(id)) return id;
    if (!ids.has(id)) ids.set(id, 'Endpoint-' + String(ids.size + 1).padStart(2, '0'));
    return ids.get(id);
  };

  function register(v) {
    if (!v || typeof v !== 'object') return;
    if (typeof v.Id === 'string' && typeof v.Name === 'string') {
      names.set(v.Name, endpoint(v.Id));
    }
    if (typeof v.EndpointId === 'string' && typeof v.EndpointName === 'string') {
      names.set(v.EndpointName, endpoint(v.EndpointId));
    }
    for (const x of Object.values(v)) register(x);
  }
  register(input);

  // Also register endpoint names from trial Observations (Single/Multi mirror statuses & EndpointDiagnostics).
  for (const trial of input.trials || []) {
    const o = trial.Observations || {};
    const singleSinks = o.SingleMirrorStatus?.Sinks || [];
    const multiSinks = o.MultiMirrorStatus?.Sinks || [];
    const cwSinks = (o.MirrorCounterWindows || []).flatMap(w => w?.Sinks || []);
    const pairs = [
      [o.PrimarySink, singleSinks[0]?.Endpoint || multiSinks[0]?.Endpoint],
      [o.SecondarySink, multiSinks[1]?.Endpoint],
    ];
    if (Array.isArray(o.AllSinks)) {
      o.AllSinks.forEach((sinkName, idx) => {
        const sinkId = multiSinks[idx]?.Endpoint || (idx === 0 ? singleSinks[0]?.Endpoint : undefined) || cwSinks[idx]?.Endpoint;
        pairs.push([sinkName, sinkId]);
      });
    }
    for (const [name, id] of pairs) {
      if (typeof name === 'string' && name !== 'None' && typeof id === 'string') {
        names.set(name, endpoint(id));
      }
    }
    // Register any remaining endpoint labels in EndpointDiagnostics, ReferenceChain, SourceMix, NegativeControls.
    const registerName = label => {
      if (typeof label === 'string' && label !== 'None' && !/^Endpoint-\d+$/.test(label) && !names.has(label)) {
        names.set(label, endpoint('name:' + label));
      }
    };
    registerName(o.SourceMix);
    registerName(o.PrimarySink);
    registerName(o.SecondarySink);
    if (Array.isArray(o.AllSinks)) {
      for (const sName of o.AllSinks) registerName(sName);
    }
    const diagList = Array.isArray(o.EndpointDiagnostics)
      ? o.EndpointDiagnostics
      : (o.EndpointDiagnostics && typeof o.EndpointDiagnostics === 'object' ? Object.values(o.EndpointDiagnostics) : []);
    for (const diag of diagList) {
      if (diag && typeof diag === 'object') {
        // If Ready has ep={...}, map Endpoint name to that exact GUID alias first.
        if (typeof diag.Ready === 'string' && typeof diag.Endpoint === 'string' && !/^Endpoint-\d+$/.test(diag.Endpoint)) {
          const m = diag.Ready.match(idPattern);
          if (m && m[0]) names.set(diag.Endpoint, endpoint(m[0]));
        }
        registerName(diag.Endpoint);
      }
    }
    for (const ref of o.ReferenceChain || []) {
      if (ref) registerName(ref.Endpoint);
    }
    for (const nc of o.NegativeControls || []) {
      if (nc) registerName(nc.Endpoint);
    }
  }

  const scrubEndpoints = s => {
    let v = s.replace(idPattern, id => endpoint(id));
    for (const [name, alias] of [...names].sort((a, b) => b[0].length - a[0].length)) {
      if (name && name !== alias) v = v.split(name).join(alias);
    }
    for (const [id, alias] of ids) {
      if (id.length >= 16 && !id.startsWith('name:')) v = v.split('...' + id.slice(-16)).join(alias);
    }
    v = v.replace(/\.\.\.[0-9a-f-]+\}/gi, 'Endpoint (redacted)');
    return v;
  };

  const safeNames = /^(?:SonicRoute(?:-v\d+(?:\.\d+)+(?:-beta)?(?:-Lite)?-(?:x64|arm64))?|audiodg|AudioProbe)(?:\.exe)?$/i;
  const safeReason = new Set([
    'No second Windows peer or Android/iOS casting sender was available for the benchmark.',
    'A real peer or casting session was not configured for this run.',
    'This feature is Full-only.',
    'Clean shutdown could not be verified.',
    'Measurement window completed. Graceful shutdown was not verified.',
    'BenchmarkLab could not plan this test.',
    'BenchmarkLab produced no latency evidence.',
    'No AudioProbe stimulus was supplied.',
    'Operator skipped the real-device setup.',
    'Not disclosed'
  ]);

  const safeViewTitle = v => {
    if (/^(?:Main window|Quick panel|Device panel)$/.test(v)) return v;
    if (/^(?:SonicRoute(?: Lite)? v\d+\.\d+)$/.test(v)) return 'Main window';
    if (v === '设备面板') return 'Device panel';
    if (v === '快速面板' || /Quick\s*Panel/i.test(v)) return 'Quick panel';
    return 'Quick panel';
  };

  const publicText = (s, key) => {
    let v = scrubEndpoints(s);

    if (key === 'Name' || key === 'PrimaryMetricName') {
      if (safeNames.test(v) || /^Endpoint-\d+$/.test(v)) return v;
      if (/^(?:Single-Output Loopback End-to-End|Multi-Output Inter-Device Sync Skew|Forwarding Setup Control RTT|Multi-Output Sink [12] E2E \(Endpoint-\d+\)|External helper)$/.test(v)) return v;
      if (isV2 && /^(?:Source to forwarded sink WASAPI onset|Source Submit to Forwarded Sink Loopback \(Single\)|Source Submit to Source Mix Loopback|Reference Direct Render->Loopback \((?:Origin|Sink \d+)\)|Reference Direct Render-to-Loopback \((?:Origin|Sink \d+): Endpoint-\d+\)|Multi-Output Sink \d+ Observed Offset \(Endpoint-\d+\)|Multi-Output Sink \d+ Submit-to-Loopback \(Endpoint-\d+\)|Multi-Output Signed Sync Skew \(Sink 2 - Sink 1\)|Multi-Output Loopback Onset Skew|Forwarding Startup to First Audio|Volume Step COM Confirmed|Volume Step Audio-Plane Loopback|Volume Coalesced Queue Flush|Mute Toggle Session Confirmed|Mute Toggle Audio-Plane Loopback|Native Route Switch Policy Confirmed|Native Route Switch Audio Arrival|Device Enumeration Latency|App Session Enumeration Latency)$/.test(v)) return v;
      return 'External helper';
    }
    if (key === 'StageName') {
      if (/^(?:Capture Activation -> First PCM Packet|PCM Capture -> Sink Queue Dispatch \(P99\)|Render Commit First Signal \(Endpoint-\d+\)|Render Commit First Signal \(Endpoint \(redacted\)\)|True Digital Loopback End-to-End \(Single Sink\))$/.test(v)) return v;
      if (isV2 && /^(?:(?:Multi-sink · )?(?:Capture Activation -> First PCM Packet|PCM Capture -> Sink Queue Dispatch \(P99\)|Render Commit First Signal \(Endpoint-\d+\)|Render Commit First Signal \(Endpoint \(redacted\)\)|Route start to first capture callback|Route creation to first capture callback|Dispatch callback P99 \(rolling product window\)|Route creation to first non-silent render commit \((?:Endpoint-\d+|Endpoint \(redacted\))\))|Paired Digital Onsets \(Single Sink\))$/.test(v)) return v;
      return 'Measurement stage (redacted)';
    }
    if (key === 'PrimarySink' || key === 'SecondarySink' || key === 'SourceMix' || key === 'AllSinks') {
      if (v === 'None') return 'None';
      return /^Endpoint-\d+$/.test(v) ? v : endpoint(v);
    }
    if (['Endpoint', 'Id', 'defaultEndpoint', 'readback', 'finalReadback'].includes(key)) {
      if (v === 'None') return 'None';
      return /^Endpoint-\d+$/.test(v) ? v : endpoint(v);
    }
    if (key === 'activeStream') return /^ACTIVE Endpoint-\d+$/.test(v) ? v : 'Stream status (redacted)';
    if (['routeReply', 'routeCleanup'].includes(key)) return v === 'ok' ? v : 'Not disclosed';
    if (['reason', 'Error', 'ErrorMessage'].includes(key)) {
      if (safeReason.has(v)) return v;
      if (isV2 && /^(?:Single-output capture forwarding was not confirmed active\.|Insufficient paired markers, ambiguous negative control, or absent route\/counter evidence\. See UnmeasuredSegments\.)$/.test(v)) return v;
      return 'Not disclosed';
    }
    if (key === 'viewTitle' || key === 'visibleViews') return safeViewTitle(v);
    if (key === 'Notes') {
      if (/^(?:Source emit QPC -> SonicRoute capture\/forward -> WASAPI loopback recapture on 'Endpoint-\d+'\.\s*|Absolute arrival time difference \|T_sink2 - T_sink1\| between two simultaneously forwarded endpoints\.|SonicRoute MirrorMeasurement\.(?:StartToFirstPacketMs|P99DispatchMs) \(internal QPC\)|DesktopMirrorPlayer FirstSignalMs; SubmittedFrames=\d+, Overflows=\d+|Valid=\d+, Dropped=\d+)$/.test(v) || v === '') return v;
      if (isV2 && /^(?:Calibrated directional chirp paired onset delta \(Target loopback QPC - Source loopback QPC, Stage 2->8\)\. Same host QPC timeline; excludes physical DAC\/speaker\/air delay\.(?: Sink='Endpoint-\d+'\.)?|Full digital path from source WASAPI ReleaseBuffer QPC to target loopback chirp onset \(Stage 1->8\) on 'Endpoint-\d+'\.$|Source endpoint inherent render-submit to source-mix loopback delay \(Stage 1->2\) on 'Endpoint-\d+'\.$|No SonicRoute forwarding\. Direct WASAPI render ReleaseBuffer -> same-endpoint loopback chirp onset on 'Endpoint-\d+'\. Never subtracted from forwarding results\.$|Direct render ReleaseBuffer QPC -> loopback chirp onset on 'Endpoint-\d+' WITHOUT SonicRoute forwarding \(not subtracted from forwarding metrics\)\.|Stage 1->8 \(source ReleaseBuffer to Sink \d+ loopback onset\)\.|Signed QPC difference \(Sink 2 onset - Sink 1 onset\) on matched directional chirps, decoupled from source loopback\. Positive means Sink 2 lags Sink 1; separates fixed offset \(Mean\/P50\) from random jitter \(StdDev\/Jitter\) and clock drift \(OLS slope\)\.|Absolute difference \|Sink 2 onset - Sink 1 onset\| on matched directional chirps \(decoupled from source loopback\); excludes acoustic skew\.|From outputs-set IPC dispatch until first directional chirp confirmed on newly added sink loopback\.|Valid=\d+\/\d+, Censored=\d+, Dropped=\d+\. Calibrated directional chirp.*|Product StartToFirstPacketMs; startup-to-first-callback, not steady-state capture delivery latency\.|Route-relative Stopwatch; same route epoch as render first signal below, but no per-packet correlation\.|Callback entry through queue handoff, up to the last 1024 capture packets; may cover multiple sink configurations\. Excludes the wait for capture delivery, render commit and playout\.|Same route-relative Stopwatch epoch as first capture callback\. First non-silent block submitted to WASAPI, not speaker playout or a matched capture packet\.)$/.test(v)) return v;
      return 'Not disclosed';
    }
    if (key === 'ConfidenceNote') return /^(?:High|Moderate|Small|Insufficient) sample size \(N=\d+\): [A-Za-z0-9 ,>=().%-]+$/.test(v) ? v : 'Not disclosed';
    if (key === 'BottleneckSummary') {
      if (/^Single-output E2E P50=[\d.]+ms, P95=[\d.]+ms, Jitter=[\d.]+ms; internal P99 dispatch=[\d.]+ms; dual-sink sync skew P50=[\d.]+ms\.$/.test(v)) return v;
      if (isV2 && /^Paired single-output onset offset P50=[\d.]+ms, P95=[\d.]+ms, Jitter=[A-Za-z0-9.\/ -]+(?:; dual-sink abs skew P50=[\d.]+ms)?\.(?: Single dispatch P99=[\d.]+ms\.)?(?: Multi dispatch P99=[\d.]+ms\.)?$/.test(v)) return v;
      if (isV2 && /^Paired single-output onset offset has insufficient pulse evidence\./.test(v)) return v;
      return 'Not disclosed';
    }
    if (key === 'Caveats') {
      if (v === 'DirectEndToEnd loopback recapture measures digital emission -> WASAPI mixer -> VAD\\Process_Loopback capture -> SonicRoute dispatch -> target WASAPI render -> target loopback recapture in the same QPC clock domain (excludes external DAC/speaker/air/microphone acoustic path).') return v;
      if (isV2 && /^(?:WASAPI loopback timestamps measure digital audio at the Windows audio engine endpoint boundary only; physical DAC, speaker, air, Bluetooth radio, and microphone acoustic playout are excluded\.|Counter windows are deltas of product mirror-status readings bracketed by same-host Stopwatch QPC\. Capture throughput is canonical PCM16 bytes\/sec; render submissions are endpoint frames\/sec\.|Reference direct render-to-loopback chains are reported separately for attribution and are never subtracted from forwarding latency\.|Calibrated directional 12 ms linear FM chirps \(1800<->4200 Hz, alternating up\/down\) detected via quadrature normalized cross-correlation with parabolic sub-sample onset localization on the same host QPC timeline\.|Reports BOTH Stage 1->8 \(source WASAPI ReleaseBuffer to target loopback onset\) and Stage 2->8 \(paired source-mix loopback onset to target-mix loopback onset\), alongside independent no-SonicRoute ReferenceChain baselines \(never subtracted\)\.|DATA_DISCONTINUITY is tracked separately from TIMESTAMP_ERROR; right-censored timeouts \(>500 ms\) are retained explicitly and never dropped silently from tail checks\. External DAC, speaker, air, and microphone delay remain unmeasured\.)$/.test(v)) return v;
      return 'Not disclosed';
    }
    if (key === 'UnmeasuredSegments' && isV2) {
      if (/^(?:Official release binaries do not expose per-pulse correlated internal Process Loopback capture arrival \(Stage 3\), queue residence \(Stage 6\), or target render submit \(Stage 7\) timestamps; see diagnostic build results if collected separately\.|Physical DAC\/speaker\/Bluetooth\/acoustic playout \(Stage 9\)|Single-sink loopback estimate lacks sufficient pulse evidence:.*|Paired loopback onset skew lacks sufficient pulse evidence:.*|Forwarded PCM progression was not verified on every requested endpoint\.|(?:Single sink|Multi sink) (?:capture\/render throughput and loss counters|endpoint counters unavailable).*)$/.test(v)) return v;
      return 'Unmeasured segment (redacted)';
    }
    if (key === 'AttributionRule' && isV2) {
      return /^Directional 12ms 1800<->4200Hz chirp quadrature NCC >= [\d.]+; source residual within \+\/-\d+ms; target observation window 0\.\.\d+ms; timeouts retained as TimeoutCensored; signed skew decoupled from source loopback\.$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Ready' && isV2) {
      return /^READY rate=\d+ ch=\d+ bits=\d+ fmt=[A-Za-z0-9]+ buf=\d+ periodMs=[\d.]+ minPeriodMs=[\d.]+ streamLatMs=[\d.]+ event=[01] ep=Endpoint-\d+$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'CaptureFormat' && isV2) {
      // Allow only sanitized endpoint alias + numeric format specs (e.g. "Single:96000/48000 Hz, Multi:96000/48000/96000 Hz" or "48000Hz/2ch/32b Float32 period=10.00ms")
      return /^[A-Za-z0-9_., :\/+=-]+$/.test(v) && !/[\\{}]/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'SampleFormat' && isV2) {
      return /^(?:Float32|Pcm16|Pcm24|Pcm32|Unknown)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Format' && isV2) {
      return /^(?:44100|48000|88200|96000|192000|\d+)Hz \d+ch (?:32f|16i|24i|32i|pcm|float)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Phase' && isV2) {
      return /^(?:Single|Multi|Single sink|Multi sink|Reference|Pre-Single|Pre-Multi)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Label' && isV2) {
      return /^(?:Origin|Sink \d+)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Outcome' && isV2) {
      return /^(?:Matched|TimeoutCensored|SourceMiss|SourceResidualOutOfBounds|TargetMiss|SkewOutOfBounds)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'launchKind' && isV2) {
      return /^(?:firstLaunch|repeatedLaunch)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'protocol' && isV2) {
      return /^release-resource-v\d+$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'Semantics' && isV2) {
      return /^[a-z0-9._-]+$/i.test(v) ? v : 'Not disclosed';
    }
    if (key === 'description') return v === 'Quiet 400 Hz stereo PCM from the repository AudioProbe' ? v : 'Not disclosed';
    if (key === 'url' || key === 'releaseUrl') return /^https:\/\/github\.com\/kunkunkunQoQ\/SonicRoute\/releases\/(?:tag|download)\/v[\d.]+(?:-beta)?(?:\/SonicRoute-v[\d.]+(?:-beta)?(?:-Lite)?-(?:x64|arm64)\.exe)?$/.test(v) ? v : 'Not disclosed';
    if (['sha256', 'releaseCommit', 'runnerSha256', 'runnerExeSha256', 'rawEvidenceSha256', 'rawEvidenceSha256s'].includes(key)) {
      return /^[a-f0-9]{40,64}$/i.test(v) ? v : 'Not disclosed';
    }
    if (key === 'release') return /^v\d+(?:\.\d+)+(?:-beta)?$/.test(v) ? v : 'Not disclosed';
    if (key === 'runner') return /^BenchmarkLab(?: [\d.]+)?$/.test(v) ? v : 'Not disclosed';
    if (key === 'Revision') return /^benchmarklab-[\d.]+-(?:unified|calibrated)-v\d+$/.test(v) ? v : 'Not disclosed';
    if (key === 'file') return v === 'AudioProbe.exe' ? v : 'Not disclosed';
    if (key === 'name') return safeNames.test(v) ? v : 'Not disclosed';
    if (key === 'Arguments') return '';
    if (['id', 'edition', 'editionOrder', 'EditionOrder', 'status', 'ScenarioId', 'ExecutionState', 'Profile', 'Tier', 'Categories', 'Category', 'Methodology', 'Stage', 'Unit', 'Method', 'ClockDomain'].includes(key)) {
      const baseEnum = /^(?:tray|main|panel|main-close|panel-close|native-route|multi-output|device-link|casting|soak|Full|Lite|measured|not-run|unsupported|inconclusive|failed|audio_forwarding_latency|volume_routing_latency|startup_ui_latency|Completed|Failed|Skipped|Cancelled|NotRun|Inconclusive|Unsupported|EvidenceInsufficient|Custom|Light|Standard|Full|Latency|Performance|Stability|DirectEndToEnd|InProcessTimestamp|OsProxy|CrossDeviceEstimated|Unmeasured|EndToEndLoopback|PairedDigitalOnsets|Stage1To2|Stage1To8|ReferenceChain|StartupToFirstAudio|MultiSink[1-4](?:Stage1To8)?|SyncSkew|SyncSkewSigned|ControlSetup|VolumeCom|VolumeAudio|VolumeFlush|MuteSession|MuteAudio|RoutePolicy|RouteAudio|ms|LocalQpc)$/;
      if (baseEnum.test(v)) return v;
    }
    if (key === 'SingleMirrorStatus' || key === 'MultiMirrorStatus') {
      if (v === 'unavailable' || v === 'not_tested') return v;
    }
    if (key === 'CapturePath' && isV2) {
      return /^(?:StrictProcess|EndpointLoopback|ProcessFallback)$/.test(v) ? v : 'Not disclosed';
    }
    if (key === 'FallbackReason' && isV2) {
      return /^(?:None|ConfigDisabled|TargetNotActive|ForeignSession|SystemSound|TargetMultiEndpoint|SinkConflict|ShortPeriodBroken|FormatUnsupported|IncompleteEnumeration|TopologyChanged|StartupSilentTimeout|AlignmentFailed|ComError)$/.test(v) ? v : 'Not disclosed';
    }
    return v === '' ? '' : 'Not disclosed';
  };

  const baseAllowed = `schema release releaseUrl releaseCommit complete method seconds intervalSeconds soakSeconds soakIntervalSeconds startupTrials warmupSeconds stimulus file sha256 description assets Full Lite name bytes url scenarios id edition status reason startup milliseconds trayRegistered hotkeysRegistered viewTitle evidence exitCode cleanExit samples elapsedSeconds jobCpu100ns jobProcessesCreated jobActive jobTerminated processes Pid Name ProcessInstance Cpu100ns PrivateWorkingSetBytes PrivateBytes Threads Handles Error externalHelpers sharedAudioEngine endpoints Id defaultEndpoint selected routeReply readback routePolicyMilliseconds activeStream finalReadback routeCleanup stimulusCleanExit before Active EventDriven Packets CapturedFrames Discontinuities FirstPacketMs StartToFirstPacketMs P99DispatchMs DispatchAllocatedBytes Sinks Endpoint SubmittedFrames OverflowFrames EmptyAfterStart FirstSignalMs NonSilentPacketFrames after asset runner runnerSha256 rawEvidenceSha256 pulsesPerPhase protocol Revision Profile Tier Categories SampleIntervalMs Scenarios audio_forwarding_latency Category Methodology DurationSeconds WarmupSeconds Iterations Concurrency LoadScale RuleCount AllowDesktopInteraction TargetDeviceSerial TargetHost Arguments Isolated trials ScenarioId ExecutionState ErrorMessage Latency PrimaryMetricName Series Stage Unit Method ClockDomain ClockOffsetMs ClockUncertaintyMs Notes ConfidenceNote ValidSampleCount DroppedSampleCount P50 P90 P95 P99 Mean Min Max StdDev JitterMs PacketLossPercent Histogram LowerMs UpperMs Count SamplesMs Stages StageName MedianMs P95Ms P99Ms MeanMs MultiOutputSyncSkewMs BottleneckSummary UnmeasuredSegments Caveats PrimarySeries Observations PrimarySink SecondarySink SingleMirrorStatus MultiMirrorStatus LoopbackE2eSamples MultiSyncSkewSamples MissingCapabilities operatorResult workload durationSeconds startedOffsetMs durationMs`;

  const v2Allowed = `rounds alternatingEditionOrder disableDefaultHotkeys sequentialExclusiveLock notificationAreaPresent round editionOrder Round EditionOrder trialIndex launchKind trayReplyMilliseconds visibleMilliseconds visibleViews visibleViewCount preClose closeHideMilliseconds hostBusyPercent samplingQuality targetIntervalSeconds measuredIntervals meanIntervalSeconds maxIntervalSeconds delayedIntervals delayedTimeFraction WorkingSetBytes PeakWorkingSetBytes PageFaultCount GdiObjects UserObjects IoReadBytes IoWriteBytes runnerExeSha256 rawEvidenceSha256s roundMetadata experimentalEndpointLoopback CapturePath FallbackReason SourceSampleRate NativeRatePassthrough EndpointSwitches AlignedHandoffs SilentHandoffs UnalignedFallbacks PacedOverflowEvents Semantics AttemptedCount TimeoutCensoredCount ObservationWindowMs CensoredP95Exceeded CensoredP99Exceeded AllowNegativeValues MeanCi95Lower MeanCi95Upper MedianCi95Lower MedianCi95Upper MeasurementUncertaintyMs DriftSlopeMsPerMin DriftPpm DriftR2 AdjacentPairCount JitterAvailable CaptureFormat SourceMix AllSinks SourceRejectedTimestampPackets SourceDiscontinuityPackets SourceSilentPackets EndpointDiagnostics Source Sink1 Sink2 Sink3 Sink4 Ready Loopback Format SampleRate Channels BitsPerSample SampleFormat BufferFrames StreamLatencyMs UseEventCallback EventDriven IsFloat DevicePeriodMs MinPeriodMs MinimumPeriodMs MaxPeriodMs DefaultPeriodMs ReferenceChain Label Valid Attempted ValidSamples DroppedSamples CensoredSamples SubmitToLoopbackP50Ms SubmitToLoopbackP95Ms PlayoutResidualP50Ms MedianSubmitToLoopbackMs P95SubmitToLoopbackMs MeanResidualMs LoopbackDiagnostics PulseAttempts Phase Index Direction ArmOffsetMs SubmitOffsetMs PredictedSourceOffsetMs SourceOffsetMs Target1OffsetMs Target2OffsetMs Target3OffsetMs ObservedMinusPredictedMs Stage1To2Ms Delay1Ms SubmitToTarget1Ms Delay2Ms SubmitToTarget2Ms Delay3Ms SignedSkewMs AbsSkewMs SourceCorrelation Target1Correlation Target2Correlation Outcome NegativeControls DurationMs WindowMs AmbientMarkerCount AmbientMarkerOffsetMs AmbientMarkerOffsetsMs AmbientCorrelation CapturedPackets CapturedPacketsDuringControl SampleRatesHz RejectedTimestampPackets DiscontinuityPackets SilentPackets AttributionRule PairedDigitalOnsetCount MirrorCounterWindows ElapsedSeconds BoundaryTimingUncertaintyMs CapturePackets CapturedPcmFrames CapturedPcmFramesPerSecond CapturedPcmBytesPerSecond CaptureBytesPerSec CaptureFramesPerSec CaptureDiscontinuities MissingSinks SubmittedEndpointFrames SubmittedFramesPerSecond SubmittedEndpointFramesPerSec OverflowFramesReported OverflowEndpointFrames EmptyAfterStartEvents FramesInNonSilentSubmittedBlocks SingleLoopbackPlanned SingleLoopbackAttempts SingleLoopbackMisses SingleLoopbackCensored SingleLoopbackSourceMisses SingleLoopbackResidualRejects SingleLoopbackRejectedTimestampPackets SingleLoopbackDiscontinuityPackets DualLoopbackPlanned DualLoopbackAttempts DualLoopbackSink1Misses DualLoopbackSink2Misses DualLoopbackPairMisses DualLoopbackPairCensored DualLoopbackSink1RejectedTimestampPackets DualLoopbackSink2RejectedTimestampPackets DualLoopbackSink1DiscontinuityPackets DualLoopbackSink2DiscontinuityPackets`;

  const allowed = new Set((isV2 ? baseAllowed + ' ' + v2Allowed : baseAllowed).split(/\s+/).filter(Boolean));

  const roundMs = (ticks, freq) => Number(((ticks * 1000.0) / freq).toFixed(4));

  function convertQpcRecords(obs) {
    const freq = typeof obs.QpcFrequencyHz === 'number' && obs.QpcFrequencyHz > 0 ? obs.QpcFrequencyHz : null;
    if (!freq) return { pulseAttempts: obs.PulseAttempts, negativeControls: obs.NegativeControls };

    const attempts = Array.isArray(obs.PulseAttempts) ? obs.PulseAttempts : null;
    let originQpc = null;
    if (attempts && attempts.length > 0 && typeof attempts[0].ArmQpc === 'number') {
      originQpc = attempts[0].ArmQpc;
    }

    const mappedAttempts = attempts ? attempts.map(rec => {
      if (!rec || typeof rec !== 'object') return rec;
      const base = originQpc ?? rec.ArmQpc ?? 0;
      const out = { ...rec };
      const convertField = (qpcKey, offsetKey) => {
        if (typeof rec[qpcKey] === 'number') {
          out[offsetKey] = roundMs(rec[qpcKey] - base, freq);
        } else if (rec[qpcKey] === null) {
          out[offsetKey] = null;
        }
        delete out[qpcKey];
      };
      convertField('ArmQpc', 'ArmOffsetMs');
      convertField('SubmitQpc', 'SubmitOffsetMs');
      convertField('PredictedSourceQpc', 'PredictedSourceOffsetMs');
      convertField('SourceQpc', 'SourceOffsetMs');
      convertField('Target1Qpc', 'Target1OffsetMs');
      convertField('Target2Qpc', 'Target2OffsetMs');
      convertField('Target3Qpc', 'Target3OffsetMs');
      return out;
    }) : undefined;

    const mappedControls = Array.isArray(obs.NegativeControls) ? obs.NegativeControls.map(nc => {
      if (!nc || typeof nc !== 'object') return nc;
      const out = { ...nc };
      if (Array.isArray(nc.AmbientMarkerQpc)) {
        out.AmbientMarkerOffsetsMs = nc.AmbientMarkerQpc.map(v =>
          typeof v === 'number' && typeof originQpc === 'number' ? roundMs(v - originQpc, freq) : null);
      } else if (typeof nc.AmbientMarkerQpc === 'number' && typeof originQpc === 'number') {
        out.AmbientMarkerOffsetMs = roundMs(nc.AmbientMarkerQpc - originQpc, freq);
      } else if (nc.AmbientMarkerQpc === null) {
        out.AmbientMarkerOffsetMs = null;
      }
      delete out.AmbientMarkerQpc;
      return out;
    }) : undefined;

    return { pulseAttempts: mappedAttempts, negativeControls: mappedControls };
  }

  function clean(v, key = '') {
    if (v === null || v === undefined) return v;
    if (Array.isArray(v)) return v.map(x => clean(x, key));
    if (typeof v !== 'object') return typeof v === 'string' ? publicText(v, key) : v;

    let sourceObj = v;
    if (isV2 && key === 'Observations' && typeof v.QpcFrequencyHz === 'number') {
      const converted = convertQpcRecords(v);
      sourceObj = { ...v };
      delete sourceObj.QpcFrequencyHz;
      if (converted.pulseAttempts !== undefined) sourceObj.PulseAttempts = converted.pulseAttempts;
      if (converted.negativeControls !== undefined) sourceObj.NegativeControls = converted.negativeControls;
    }

    const out = {};
    for (const [k, x] of Object.entries(sourceObj)) {
      if (k === 'Pid') {
        if (x === null) out[k] = x;
        else { if (!pids.has(x)) pids.set(x, pids.size + 1); out[k] = pids.get(x); }
      } else if (k === 'ProcessInstance') {
        if (Object.hasOwn(sourceObj, 'StartUtcTicks')) continue; // Raw capture identity wins if both exist.
        if (x === null) out.ProcessInstance = null;
        else { const id = 'alias:' + String(x); if (!instances.has(id)) instances.set(id, instances.size + 1); out.ProcessInstance = instances.get(id); }
      } else if (k === 'StartUtcTicks') {
        if (x === null) out.ProcessInstance = null;
        else { const id = 'raw:' + String(sourceObj.Pid) + ':' + String(x); if (!instances.has(id)) instances.set(id, instances.size + 1); out.ProcessInstance = instances.get(id); }
      } else if (k === 'TargetDeviceSerial' || k === 'TargetHost') {
        out[k] = null;
      } else if (k === 'QpcFrequencyHz' || k === 'AudioDeviceSha256') {
        continue; // Never publish host timer frequency or hardware audio device hash.
      } else if (allowed.has(k)) {
        out[k] = clean(x, k);
      }
    }
    if (key === 'trials' && !already) {
      const start = Date.parse(v.StartedUtc), end = Date.parse(v.CompletedUtc), origin = Date.parse(input.startedUtc);
      if (Number.isFinite(start) && Number.isFinite(origin)) out.startedOffsetMs = start - origin;
      if (Number.isFinite(end) && Number.isFinite(start)) out.durationMs = end - start;
    }
    return out;
  }

  const os = (version, label) => /Windows 11/i.test(label || '') || Number(String(version).split('.')[2]) >= 22000 ? 'Windows 11' : /Windows/i.test(label || '') ? 'Windows' : 'Not disclosed';
  const build = v => /^\d+\.\d+\.\d+/.exec(v || '')?.[0] || 'Not disclosed';
  const arch = v => /^(?:x64|arm64|x86)$/i.test(v || '') ? v.toLowerCase() : 'Not disclosed';
  const powerScheme = p => {
    const s = String(p || '');
    if (/ultimate|卓越|e9a42b02/i.test(s)) return 'Ultimate Performance';
    if (/high\s*performance|高性能|8c5e7fda/i.test(s)) return 'High Performance';
    if (/power\s*saver|节能|a1841308/i.test(s)) return 'Power Saver';
    if (/balanced|平衡|381b4222/i.test(s)) return 'Balanced';
    return 'Not disclosed';
  };
  const notes = s => {
    if (!s) return '';
    if (s.startsWith('Balanced plan, interactive Windows desktop') || s.startsWith('Interactive Windows desktop; background applications present. Both')) {
      return 'Interactive Windows desktop; background applications present. Both edition soak windows ran concurrently using default features and fresh profiles for five minutes.';
    }
    if (/Sequential alternating rounds/i.test(s)) {
      return 'Interactive Windows desktop; background applications present. Sequential alternating rounds with fresh portable profiles, default feature settings, and isolated hotkeys. File cache not cleared.';
    }
    if (/Sequential standalone soak/i.test(s)) {
      return 'Interactive Windows desktop; background applications present. Sequential standalone soak with fresh portable profile, default feature settings, and isolated hotkeys.';
    }
    if (/Interactive Windows desktop/i.test(s)) {
      return 'Interactive Windows desktop; background applications present. Fresh portable profiles and default feature settings. File cache not cleared.';
    }
    return 'Additional environment notes not disclosed.';
  };

  const out = clean(input);

  // For privacyVersion 2 resource runs, normalize sharedAudioEngine Cpu100ns to window-relative delta (zero-based at first sample)
  // so boot-cumulative audiodg.exe CPU ticks are never disclosed while preserving exact window delta calculations.
  if (isV2 && Array.isArray(out.scenarios)) {
    for (const sc of out.scenarios) {
      if (!Array.isArray(sc.samples) || sc.samples.length === 0) continue;
      const baselineByKey = new Map();
      for (const sample of sc.samples) {
        for (const proc of sample.sharedAudioEngine || []) {
          if (typeof proc.Cpu100ns !== 'number') continue;
          const pKey = String(proc.Pid) + ':' + String(proc.ProcessInstance);
          if (!baselineByKey.has(pKey)) baselineByKey.set(pKey, proc.Cpu100ns);
          proc.Cpu100ns = Math.max(0, proc.Cpu100ns - baselineByKey.get(pKey));
        }
      }
    }
  }

  const e = input.environment;
  if (e) {
    out.environment = {
      os: os(e.osVersion, e.os),
      osVersion: build(e.osVersion),
      architecture: arch(e.architecture),
      logicalProcessors: e.logicalProcessors,
      memoryGiBApprox: e.memoryGiBApprox ?? Math.round(e.memoryBytes / 1073741824),
      powerScheme: powerScheme(e.powerScheme),
      notes: notes(e.notes)
    };
  }
  const h = input.host;
  if (h) {
    out.host = {
      OperatingSystem: os(h.OsVersion, h.OperatingSystem),
      OsVersion: build(h.OsVersion),
      OsArchitecture: arch(h.OsArchitecture),
      LogicalProcessorCount: h.LogicalProcessorCount,
      MemoryGiBApprox: h.MemoryGiBApprox ?? Math.round(h.TotalPhysicalMemoryMb / 1024),
      DotNetRuntime: /^\.NET \d+\.\d+/.exec(h.DotNetRuntime || '')?.[0] || 'Not disclosed'
    };
  }
  out.startedUtc = String(input.startedUtc).slice(0, 10);
  out.runOrder = already ? input.runOrder : order;
  if (input.finishedUtc !== undefined) out.finishedUtc = input.finishedUtc ? String(input.finishedUtc).slice(0, 10) : null;
  if (!already && input.finishedUtc) out.durationSeconds = (Date.parse(input.finishedUtc) - Date.parse(input.startedUtc)) / 1000;
  out.privacyVersion = isV2 ? 2 : 1;
  return out;
}

const fs = require('node:fs');
function verify(data) {
  if ((data.privacyVersion !== 1 && data.privacyVersion !== 2) || !/^\d{4}-\d{2}-\d{2}$/.test(data.startedUtc) || !Number.isInteger(data.runOrder) || data.runOrder < 0) {
    throw new Error('Missing anonymized run metadata');
  }
  if (JSON.stringify(anonymize(data)) !== JSON.stringify(data)) {
    // Object key order is not part of the privacy contract.
    const stable = v => v && typeof v === 'object' ? Array.isArray(v) ? v.map(stable) : Object.fromEntries(Object.keys(v).sort().map(k => [k, stable(v[k])])) : v;
    if (JSON.stringify(stable(anonymize(data))) !== JSON.stringify(stable(data))) {
      throw new Error('Unredacted or unexpected public evidence fields');
    }
  }
}

module.exports = { anonymize, verify };
if (require.main === module) {
  const [input, output, order = '0'] = process.argv.slice(2);
  if (!input || !output || input === output || !/^\d+$/.test(order)) {
    throw new Error('Usage: node anonymize.cjs PRIVATE.json PUBLIC.json [run-order]');
  }
  const result = anonymize(JSON.parse(fs.readFileSync(input, 'utf8').replace(/^\uFEFF/, '')), Number(order));
  verify(result);
  fs.writeFileSync(output, JSON.stringify(result, null, 2) + '\n');
}
