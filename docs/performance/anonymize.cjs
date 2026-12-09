#!/usr/bin/env node
'use strict';
// Public evidence only: aliases are scoped to a run; never publish the private source files.
function anonymize(input, order = 0) {
  const already = input.privacyVersion === 1;
  const ids = new Map(), names = new Map(), pids = new Map(), instances = new Map();
  const idPattern = /\{0\.0\.[01]\.00000000\}\.\{[0-9a-f-]{36}\}/gi;
  const endpoint = id => {
    if (typeof id !== 'string' || /^Endpoint-\d+$/.test(id)) return id;
    if (!ids.has(id)) ids.set(id, 'Endpoint-' + String(ids.size + 1).padStart(2, '0'));
    return ids.get(id);
  };
  function register(v) {
    if (!v || typeof v !== 'object') return;
    if (typeof v.Id === 'string' && typeof v.Name === 'string') names.set(v.Name, endpoint(v.Id));
    for (const x of Object.values(v)) register(x);
  }
  register(input);
  for (const trial of input.trials || []) {
    const o = trial.Observations || {};
    const sinks = o.MultiMirrorStatus?.Sinks || [];
    for (const [name, id] of [[o.PrimarySink, o.SingleMirrorStatus?.Sinks?.[0]?.Endpoint || sinks[0]?.Endpoint], [o.SecondarySink, sinks[1]?.Endpoint]]) {
      if (typeof name === 'string' && typeof id === 'string') names.set(name, endpoint(id));
    }
  }
  const safeNames = /^(?:SonicRoute(?:-v\d+(?:\.\d+)+(?:-beta)?(?:-Lite)?-(?:x64|arm64))?|audiodg|AudioProbe)(?:\.exe)?$/i;
  const safeReason = new Set(['No second Windows peer or Android/iOS casting sender was available for the benchmark.', 'This feature is Full-only.', 'Clean shutdown could not be verified.', 'BenchmarkLab could not plan this test.', 'BenchmarkLab produced no latency evidence.', 'Not disclosed']);
  const publicText = (s, key) => {
    let v = s.replace(idPattern, id => endpoint(id));
    for (const [name, alias] of [...names].sort((a,b)=>b[0].length-a[0].length)) if (name && name !== alias) v = v.split(name).join(alias);
    for (const [id, alias] of ids) if (id.length >= 16) v = v.split('...' + id.slice(-16)).join(alias);
    v = v.replace(/\.\.\.[0-9a-f-]+\}/gi, 'Endpoint (redacted)');
    if (key === 'Name' || key === 'PrimaryMetricName') {
      if (safeNames.test(v) || /^Endpoint-\d+$/.test(v) || /^(?:Single-Output Loopback End-to-End|Multi-Output Inter-Device Sync Skew|Forwarding Setup Control RTT|Multi-Output Sink [12] E2E \(Endpoint-\d+\)|External helper)$/.test(v)) return v;
      return 'External helper';
    }
    if (key === 'StageName') return /^(?:Capture Activation -> First PCM Packet|PCM Capture -> Sink Queue Dispatch \(P99\)|Render Commit First Signal \(Endpoint-\d+\)|Render Commit First Signal \(Endpoint \(redacted\)\)|True Digital Loopback End-to-End \(Single Sink\))$/.test(v) ? v : 'Measurement stage (redacted)';
    if (key === 'PrimarySink' || key === 'SecondarySink') return /^Endpoint-\d+$/.test(v) ? v : endpoint(v);
    if (['Endpoint','Id','defaultEndpoint','readback','finalReadback'].includes(key)) return /^Endpoint-\d+$/.test(v) ? v : endpoint(v);
    if (key === 'activeStream') return /^ACTIVE Endpoint-\d+$/.test(v) ? v : 'Stream status (redacted)';
    if (['routeReply','routeCleanup'].includes(key)) return v === 'ok' ? v : 'Not disclosed';
    if (['reason','Error','ErrorMessage'].includes(key)) return safeReason.has(v) ? v : 'Not disclosed';
    if (key === 'viewTitle') return /^(?:Main window|Quick panel|Device panel)$/.test(v) ? v : /^(?:SonicRoute(?: Lite)? v\d+\.\d+)$/.test(v) ? 'Main window' : v === '设备面板' ? 'Device panel' : 'Quick panel';
    if (key === 'Notes') return /^(?:Source emit QPC -> SonicRoute capture\/forward -> WASAPI loopback recapture on 'Endpoint-\d+'\.\s*|Absolute arrival time difference \|T_sink2 - T_sink1\| between two simultaneously forwarded endpoints\.|SonicRoute MirrorMeasurement\.(?:StartToFirstPacketMs|P99DispatchMs) \(internal QPC\)|DesktopMirrorPlayer FirstSignalMs; SubmittedFrames=\d+, Overflows=\d+|Valid=\d+, Dropped=\d+)$/.test(v) || v === '' ? v : 'Not disclosed';
    if (key === 'ConfidenceNote') return /^(?:Moderate|Small) sample size \(N=\d+\): [A-Za-z0-9 ,>=().]+$/.test(v) ? v : 'Not disclosed';
    if (key === 'BottleneckSummary') return /^Single-output E2E P50=[\d.]+ms, P95=[\d.]+ms, Jitter=[\d.]+ms; internal P99 dispatch=[\d.]+ms; dual-sink sync skew P50=[\d.]+ms\.$/.test(v) ? v : 'Not disclosed';
    if (key === 'Caveats') return v === 'DirectEndToEnd loopback recapture measures digital emission -> WASAPI mixer -> VAD\\Process_Loopback capture -> SonicRoute dispatch -> target WASAPI render -> target loopback recapture in the same QPC clock domain (excludes external DAC/speaker/air/microphone acoustic path).' ? v : 'Not disclosed';
    if (key === 'description') return v === 'Quiet 400 Hz stereo PCM from the repository AudioProbe' ? v : 'Not disclosed';
    if (key === 'url' || key === 'releaseUrl') return /^https:\/\/github\.com\/kunkunkunQoQ\/SonicRoute\/releases\/(?:tag|download)\/v[\d.]+(?:-beta)?(?:\/SonicRoute-v[\d.]+(?:-beta)?(?:-Lite)?-(?:x64|arm64)\.exe)?$/.test(v) ? v : 'Not disclosed';
    if (['sha256','releaseCommit','runnerSha256','rawEvidenceSha256'].includes(key)) return /^[a-f0-9]{40,64}$/i.test(v) ? v : 'Not disclosed';
    if (key === 'release') return /^v\d+(?:\.\d+)+(?:-beta)?$/.test(v) ? v : 'Not disclosed';
    if (key === 'runner') return /^BenchmarkLab(?: [\d.]+)?$/.test(v) ? v : 'Not disclosed';
    if (key === 'Revision') return /^benchmarklab-[\d.]+-unified-v\d+$/.test(v) ? v : 'Not disclosed';
    if (key === 'file') return v === 'AudioProbe.exe' ? v : 'Not disclosed';
    if (key === 'name') return safeNames.test(v) ? v : 'Not disclosed';
    if (key === 'Arguments') return '';
    if (['id','edition','status','ScenarioId','ExecutionState','Profile','Tier','Categories','Category','Methodology','Stage','Unit','Method','ClockDomain'].includes(key) && /^(?:tray|main|panel|native-route|multi-output|device-link|casting|soak|Full|Lite|measured|not-run|unsupported|inconclusive|failed|audio_forwarding_latency|Completed|Failed|Skipped|Cancelled|NotRun|Inconclusive|Unsupported|Custom|Light|Standard|Full|Latency|Performance|Stability|DirectEndToEnd|InProcessTimestamp|EndToEndLoopback|MultiSink1|MultiSink2|SyncSkew|ControlSetup|ms|LocalQpc)$/.test(v)) return v;
    return v === '' ? '' : 'Not disclosed';
  };
  const allowed = new Set(`schema release releaseUrl releaseCommit complete method seconds intervalSeconds soakSeconds soakIntervalSeconds startupTrials warmupSeconds stimulus file sha256 description assets Full Lite name bytes url scenarios id edition status reason startup milliseconds trayRegistered hotkeysRegistered viewTitle evidence exitCode cleanExit samples elapsedSeconds jobCpu100ns jobProcessesCreated jobActive jobTerminated processes Pid Name ProcessInstance Cpu100ns PrivateWorkingSetBytes PrivateBytes Threads Handles Error externalHelpers sharedAudioEngine endpoints Id defaultEndpoint selected routeReply readback routePolicyMilliseconds activeStream finalReadback routeCleanup stimulusCleanExit before Active EventDriven Packets CapturedFrames Discontinuities FirstPacketMs StartToFirstPacketMs P99DispatchMs DispatchAllocatedBytes Sinks Endpoint SubmittedFrames OverflowFrames EmptyAfterStart FirstSignalMs NonSilentPacketFrames after asset runner runnerSha256 rawEvidenceSha256 pulsesPerPhase protocol Revision Profile Tier Categories SampleIntervalMs Scenarios audio_forwarding_latency Category Methodology DurationSeconds WarmupSeconds Iterations Concurrency LoadScale RuleCount AllowDesktopInteraction TargetDeviceSerial TargetHost Arguments Isolated trials ScenarioId ExecutionState ErrorMessage Latency PrimaryMetricName Series Stage Unit Method ClockDomain ClockOffsetMs ClockUncertaintyMs Notes ConfidenceNote ValidSampleCount DroppedSampleCount P50 P90 P95 P99 Mean Min Max StdDev JitterMs PacketLossPercent Histogram LowerMs UpperMs Count SamplesMs Stages StageName MedianMs P95Ms P99Ms MeanMs MultiOutputSyncSkewMs BottleneckSummary UnmeasuredSegments Caveats PrimarySeries Observations PrimarySink SecondarySink SingleMirrorStatus MultiMirrorStatus LoopbackE2eSamples MultiSyncSkewSamples MissingCapabilities operatorResult workload durationSeconds startedOffsetMs durationMs`.split(' '));
  function clean(v, key = '') {
    if (v === null || v === undefined) return v;
    if (Array.isArray(v)) return v.map(x => clean(x, key));
    if (typeof v !== 'object') return typeof v === 'string' ? publicText(v, key) : v;
    const out = {};
    for (const [k,x] of Object.entries(v)) {
      if (k === 'Pid') {
        if (x === null) out[k]=x;
        else { if (!pids.has(x)) pids.set(x,pids.size+1); out[k]=pids.get(x); }
      } else if (k === 'ProcessInstance') {
        if (Object.hasOwn(v, 'StartUtcTicks')) continue; // Raw capture identity wins if both exist.
        if (x === null) out.ProcessInstance=null;
        else { const id='alias:'+String(x); if(!instances.has(id))instances.set(id,instances.size+1);out.ProcessInstance=instances.get(id); }
      } else if (k === 'StartUtcTicks') {
        if (x === null) out.ProcessInstance=null;
        else { const id='raw:'+String(v.Pid)+':'+String(x); if(!instances.has(id))instances.set(id,instances.size+1);out.ProcessInstance=instances.get(id); }
      } else if (k === 'TargetDeviceSerial' || k === 'TargetHost') out[k]=null;
      else if (allowed.has(k)) out[k] = clean(x,k);
    }
    if (key === 'trials' && !already) {
      const start=Date.parse(v.StartedUtc), end=Date.parse(v.CompletedUtc), origin=Date.parse(input.startedUtc);
      if (Number.isFinite(start)&&Number.isFinite(origin)) out.startedOffsetMs=start-origin;
      if (Number.isFinite(end)&&Number.isFinite(start)) out.durationMs=end-start;
    }
    return out;
  }
  const os = (version, label) => /Windows 11/i.test(label || '') || Number(String(version).split('.')[2])>=22000 ? 'Windows 11' : /Windows/i.test(label || '') ? 'Windows' : 'Not disclosed';
  const build = v => /^\d+\.\d+\.\d+/.exec(v || '')?.[0] || 'Not disclosed';
  const arch = v => /^(?:x64|arm64|x86)$/i.test(v || '') ? v.toLowerCase() : 'Not disclosed';
  const notes = s => {
    if (!s) return '';
    if (s.startsWith('Balanced plan, interactive Windows desktop') || s.startsWith('Interactive Windows desktop; background applications present. Both')) return 'Interactive Windows desktop; background applications present. Both edition soak windows ran concurrently using default features and fresh profiles for five minutes.';
    if (/Interactive Windows desktop/i.test(s)) return 'Interactive Windows desktop; background applications present. Fresh portable profiles and default feature settings. File cache not cleared.';
    return 'Additional environment notes not disclosed.';
  };
  const out = clean(input);
  const e=input.environment;
  if(e) out.environment={os:os(e.osVersion,e.os),osVersion:build(e.osVersion),architecture:arch(e.architecture),logicalProcessors:e.logicalProcessors,memoryGiBApprox:e.memoryGiBApprox??Math.round(e.memoryBytes/1073741824),powerScheme:/balanced|平衡|381b4222/i.test(e.powerScheme||'')?'Balanced':'Not disclosed',notes:notes(e.notes)};
  const h=input.host;
  if(h) out.host={OperatingSystem:os(h.OsVersion,h.OperatingSystem),OsVersion:build(h.OsVersion),OsArchitecture:arch(h.OsArchitecture),LogicalProcessorCount:h.LogicalProcessorCount,MemoryGiBApprox:h.MemoryGiBApprox??Math.round(h.TotalPhysicalMemoryMb/1024),DotNetRuntime:/^\.NET \d+\.\d+/.exec(h.DotNetRuntime||'')?.[0]||'Not disclosed'};
  out.startedUtc=String(input.startedUtc).slice(0,10);
  out.runOrder=already?input.runOrder:order;
  if (input.finishedUtc !== undefined) out.finishedUtc=input.finishedUtc?String(input.finishedUtc).slice(0,10):null;
  if (!already && input.finishedUtc) out.durationSeconds=(Date.parse(input.finishedUtc)-Date.parse(input.startedUtc))/1000;
  out.privacyVersion=1;
  return out;
}
const fs = require('node:fs');
function verify(data) {
  if(data.privacyVersion!==1 || !/^\d{4}-\d{2}-\d{2}$/.test(data.startedUtc) || !Number.isInteger(data.runOrder) || data.runOrder<0) throw new Error('Missing anonymized run metadata');
  if(JSON.stringify(anonymize(data))!==JSON.stringify(data)) {
    // Object key order is not part of the privacy contract.
    const stable = v => v && typeof v==='object' ? Array.isArray(v)?v.map(stable):Object.fromEntries(Object.keys(v).sort().map(k=>[k,stable(v[k])])):v;
    if(JSON.stringify(stable(anonymize(data)))!==JSON.stringify(stable(data))) throw new Error('Unredacted or unexpected public evidence fields');
  }
}
module.exports={anonymize,verify};
if(require.main===module){
  const [input,output,order='0']=process.argv.slice(2);
  if(!input||!output||input===output||!/^\d+$/.test(order)) throw new Error('Usage: node anonymize.cjs PRIVATE.json PUBLIC.json [run-order]');
  const result=anonymize(JSON.parse(fs.readFileSync(input,'utf8')),Number(order));
  verify(result);
  fs.writeFileSync(output,JSON.stringify(result,null,2)+'\n');
}
