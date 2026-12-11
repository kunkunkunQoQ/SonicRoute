const { test } = require('node:test');
const assert = require('node:assert/strict');
const D = require('./data.js');
test('probe-only timing, mixed capability gaps, and explicit invalid states remain distinct', () => {
  const probe = { ScenarioId: 'network_transport_latency', Success: true, ExecutionState: 'Completed',
    Metrics: { DurationSeconds: 0.035, SampleCount: 0, MeasurementValid: true },
    Latency: { PrimaryMetricName: 'Echo', Series: [{ Name: 'Echo', ValidSampleCount: 8, P50: 0.2 }] } };
  assert.equal(D.normalize([probe]).status, 'measured');
  assert.equal(D.normalize([probe, { ScenarioId: 'phone', ExecutionState: 'Unsupported' }]).status, 'inconclusive');
  assert.equal(D.normalize([{ ...probe, ExecutionState: 'Failed' }]).status, 'error');
  assert.equal(D.normalize([{ ...probe, ExecutionState: 'Unknown' }]).status, 'inconclusive');
});

const clone = value => JSON.parse(JSON.stringify(value));
const demoRaw = () => { const raw = clone(D.demo().source); delete raw.SyntheticExample; return raw; };

test('ready report loads AI-authored summary and history without altering the raw verdict', () => {
  const hash = 'a'.repeat(64);
  const review = {
    Schema: 'BenchmarkLab.AIReview.v1', Status: 'complete', ReportSha256: hash,
    Author: { Kind: 'ai', Model: 'QA' }, GeneratedUtc: '2026-12-05T00:00:00Z',
    Summary: '仅测试报告呈现', Findings: [], Limitations: ['合成数据'], Recommendations: []
  };
  const model = D.normalize({ ViewerSchemaVersion: 1, Source: D.demo().source, ReportSha256: hash, Review: review, ReviewHistory: [{ Number: 1, Review: review }] });
  assert.equal(model.review.Summary, review.Summary);
  assert.equal(model.reviewHistory.length, 1);
  assert.equal(model.status, 'pass');
  assert.equal(model.demo, true);
  assert.throws(() => D.normalize({ ViewerSchemaVersion: 1, Source: D.demo().source, ReportSha256: 'b'.repeat(64), Review: review }), /不匹配/);
});

test('example survives export/import with its visible synthetic identity', () => {
  const demo = D.demo();
  const [restored] = D.importDocuments([{ name: 'example.json', data: { ViewerSchemaVersion: 1, SyntheticExample: true, Source: demo.source } }]);
  assert.equal(restored.demo, true);
  assert.equal(D.normalize(demo.source).demo, true);
});

test('failure, unsupported, and changed source never display PASS', () => {
  const raw = demoRaw();
  raw.Runs[1].Result.Success = false; raw.Runs[1].Result.ErrorMessage = 'Load missing';
  assert.equal(D.normalize(raw).status, 'error');

  const changed = demoRaw(); changed.SourceFilesUnchanged = false;
  assert.equal(D.normalize(changed).status, 'error');

  const unsup = demoRaw();
  unsup.Scenarios[0].Unsupported = true;
  unsup.Scenarios[0].ExecutionState = 'Unsupported';
  unsup.Runs[0].Result.ExecutionState = 'Unsupported';
  unsup.Runs[0].Result.Success = false;
  assert.equal(D.normalize(unsup).status, 'inconclusive');
});

test('A/A control never displays a product regression', () => {
  const raw = demoRaw(); raw.IsAaControl = true; raw.OverallVerdict = 1;
  const model = D.normalize(raw);
  assert.equal(model.status, 'inconclusive');
  assert.match(model.warnings[0], /A\/A/);
});

test('single-target multi-category run preserves latency and stability reports', () => {
  const ev = [
    {
      ScenarioId: 'audio_forwarding_latency', Category: 'Latency', ExecutionState: 'Completed', Success: true,
      Metrics: { DurationSeconds: 5, SampleCount: 20, TotalCpuTimeMs: 40, PrivateBytes: { Mean: 40 * 1048576 }, MeasurementValid: true },
      Latency: { PrimaryMetricName: 'Single-Output Loopback End-to-End', Series: [{ Name: 'Single-Output Loopback End-to-End', Method: 'DirectEndToEnd', ValidSampleCount: 10, P50: 14.2, P95: 18.5 }] }
    },
    {
      ScenarioId: 'android_reconnect_stability', Category: 'Stability', ExecutionState: 'Unsupported', Success: false, ErrorMessage: 'No ADB device',
      Metrics: { DurationSeconds: 0, SampleCount: 0, MeasurementValid: false }
    }
  ];
  const model = D.normalize(ev, 'run_evidence.json', { Target: 'SonicRoute.exe', Profile: 'Standard' }, {});
  assert.equal(model.kind, 'run');
  assert.equal(model.scenarios.length, 2);
  assert.equal(model.scenarios[0].candidateLatency.Series[0].P50, 14.2);
  assert.equal(model.scenarios[1].verdict, 'unsupported');
  assert.equal(D.methodLabel('DirectEndToEnd'), '真实端到端');
});

test('HTML-like report text remains data with no evaluation', () => {
  const raw = demoRaw(); raw.CandidateTarget = '</script><script>global.pwned=1</script>.exe';
  const model = D.normalize(raw);
  assert.equal(model.candidate, raw.CandidateTarget);
  assert.equal(global.pwned, undefined);
});

test('round distribution handles edge cases accurately', () => {
  const s = D.distribution([0, 2, 4, null]);
  assert.equal(s.count, 3); assert.equal(s.median, 2); assert.equal(s.mean, 2); assert.equal(s.sd, 2);
  assert.equal(D.distribution([3]).sd, null);
});

test('numeric C# enums for Category, Module, ExecutionState, and Method normalize cleanly', () => {
  assert.equal(D.methodLabel(0), '真实端到端');
  assert.equal(D.methodLabel(1), '软件内部时间戳');
  assert.equal(D.methodLabel(2), '系统代理指标');
  assert.equal(D.methodLabel(3), '跨设备时钟估算');
  assert.equal(D.methodLabel(4), '未测量 / 不支持');

  const expectedModules = ['All', 'General', 'Automation', 'Hotkey', 'Ui', 'Audio', 'Forwarding', 'Android', 'Network', 'Self'];
  expectedModules.forEach((name, idx) => {
    assert.equal(D.moduleLabel(idx), name);
    assert.equal(D.moduleLabel(name), name);
  });

  const ev = [
    {
      ScenarioId: 'idle_empty', Category: 0, Module: 1, ExecutionState: 0, Success: true,
      Metrics: { DurationSeconds: 5, SampleCount: 15, TotalCpuTimeMs: 25, PrivateBytes: { Mean: 32 * 1048576 }, MeasurementValid: true }
    },
    {
      ScenarioId: 'endurance_leak_trend', Category: 1, Module: 6, ExecutionState: 4, Success: false, ErrorMessage: 'Too few valid samples',
      Metrics: { DurationSeconds: 1, SampleCount: 2, TotalCpuTimeMs: 5, MeasurementValid: false }
    },
    {
      ScenarioId: 'audio_forwarding_latency', Category: 2, Module: 5, ExecutionState: 3, Success: false, ErrorMessage: 'Canceled before start',
      Metrics: { DurationSeconds: 0, SampleCount: 0, MeasurementValid: false }
    },
    {
      ScenarioId: 'android_session_perf', Category: 0, Module: 7, ExecutionState: 2, Success: false, ErrorMessage: 'No ADB device',
      Metrics: { DurationSeconds: 0, SampleCount: 0, MeasurementValid: false }
    }
  ];

  const model = D.normalize(ev, 'run_evidence.json', { Target: 'SonicRoute.exe', Profile: 'Standard' }, {});
  assert.equal(model.runs[0].category, 'Performance');
  assert.equal(model.runs[0].module, 'General');
  assert.equal(model.runs[0].status, 'measured');

  assert.equal(model.runs[1].category, 'Stability');
  assert.equal(model.runs[1].module, 'Forwarding');
  assert.equal(model.runs[1].executionState, 'EvidenceInsufficient');
  assert.equal(model.runs[1].status, 'inconclusive');

  assert.equal(model.runs[2].category, 'Latency');
  assert.equal(model.runs[2].module, 'Audio');
  assert.equal(model.runs[2].executionState, 'NotRun');
  assert.equal(model.runs[2].status, 'notrun');

  assert.equal(model.runs[3].module, 'Android');
  assert.equal(model.runs[3].executionState, 'Unsupported');
  assert.equal(model.runs[3].status, 'unsupported');

  // EvidenceInsufficient / NotRun must NOT escalate the run to 'error'
  assert.equal(model.status, 'inconclusive');
  assert.equal(model.scenarios[1].verdict, 'inconclusive');
  assert.equal(model.scenarios[2].verdict, 'notrun');
});

test('EvidenceInsufficient and NotRun in comparison mode stay inconclusive rather than error', () => {
  const raw = demoRaw();
  raw.OverallVerdict = 2; // Inconclusive
  raw.Scenarios[0].ExecutionState = 4; // EvidenceInsufficient
  raw.Runs[0].Result.ExecutionState = 4;
  raw.Runs[0].Result.Success = false;
  raw.Scenarios[1].ExecutionState = 3; // NotRun
  raw.Runs[2].Result.ExecutionState = 3;
  raw.Runs[2].Result.Success = false;

  const model = D.normalize(raw);
  assert.equal(model.status, 'inconclusive');
  assert.equal(model.scenarios[0].verdict, 'inconclusive');
  assert.equal(model.scenarios[1].verdict, 'notrun');
  assert.equal(model.runs[0].status, 'inconclusive');
  assert.equal(model.runs[2].status, 'notrun');
});

test('UsesStoredBaseline validates BaselineRounds count for PASS gating', () => {
  const raw = demoRaw();
  raw.UsesStoredBaseline = true;
  // Remove live Baseline runs so only Candidate runs remain (just like real stored-baseline comparison)
  const baseRunsByScenario = {};
  for (const sc of raw.Scenarios) {
    baseRunsByScenario[sc.ScenarioId] = raw.Runs
      .filter(r => r.Side === 'Baseline' && r.Result.ScenarioId === sc.ScenarioId)
      .map(r => r.Result.Metrics);
  }
  raw.Runs = raw.Runs.filter(r => r.Side === 'Candidate');
  raw.BaselineRounds = baseRunsByScenario;

  const passModel = D.normalize(raw);
  assert.equal(passModel.usesStoredBaseline, true);
  assert.equal(passModel.status, 'pass');

  // Truncate historical rounds to < 3 -> PASS must downgrade to inconclusive
  const shortRaw = clone(raw);
  shortRaw.BaselineRounds[shortRaw.Scenarios[0].ScenarioId] = shortRaw.BaselineRounds[shortRaw.Scenarios[0].ScenarioId].slice(0, 2);
  const incModel = D.normalize(shortRaw);
  assert.equal(incModel.status, 'inconclusive');
});

test('PartialResult sets status to partial on both comparison and single-target runs', () => {
  const compRaw = demoRaw();
  compRaw.PartialResult = true;
  assert.equal(D.normalize(compRaw).status, 'partial');

  const ev = [{
    ScenarioId: 'idle_empty', Category: 'Performance', ExecutionState: 'Completed', Success: true,
    Metrics: { DurationSeconds: 5, SampleCount: 15, TotalCpuTimeMs: 25, PrivateBytes: { Mean: 32 * 1048576 }, MeasurementValid: true }
  }];
  const runModel = D.normalize(ev, 'run_evidence.json', { Target: 'SonicRoute.exe', Profile: 'Standard', PartialResult: true }, {});
  assert.equal(runModel.partial, true);
  assert.equal(runModel.status, 'partial');
});

test('NaN, Infinity, and zero-baseline edge cases are sanitized without fabricated percentages', () => {
  assert.equal(D.num(NaN), null);
  assert.equal(D.num(Infinity), null);
  assert.equal(D.num(-Infinity), null);
  assert.equal(D.num(0), 0);
  assert.equal(D.avg([NaN, Infinity, 10, 20]), 15);
  assert.equal(D.avg([NaN, null]), null);

  const dist = D.distribution([NaN, Infinity, -Infinity, 4, 8]);
  assert.equal(dist.count, 2);
  assert.equal(dist.mean, 6);

  const raw = demoRaw();
  raw.Scenarios[0].MetricComparisons[0].BaselineValue = 0;
  raw.Scenarios[0].MetricComparisons[0].CandidateValue = 45;
  raw.Scenarios[0].MetricComparisons[0].DeltaAbsolute = 45;
  raw.Scenarios[0].MetricComparisons[0].DeltaPercent = 0;
  raw.Scenarios[0].MetricComparisons[0].DeltaPercentDefined = false;
  raw.Scenarios[0].MetricComparisons[0].Verdict = 2; // Regressed

  const model = D.normalize(raw);
  const cpuComp = model.scenarios[0].comparisons[0];
  assert.equal(cpuComp.a, 0);
  assert.equal(cpuComp.b, 45);
  assert.equal(cpuComp.percent, null);
  assert.equal(cpuComp.status, 'regression');
});

test('importDocuments merges multi-file run artifacts and rejects metadata-only import', () => {
  const ev = [{
    ScenarioId: 'idle_empty', Category: 'Performance', ExecutionState: 'Completed', Success: true,
    Metrics: { DurationSeconds: 10, SampleCount: 50, TotalCpuTimeMs: 50, PrivateBytes: { Mean: 40 * 1048576 }, MeasurementValid: true }
  }];
  const meta = { Target: 'C:\\Test\\SonicRoute.exe', TargetFiles: { executable: 'abc' }, Tier: 'Standard', Profile: 'Standard', Protocol: { Revision: 'v4', SampleIntervalMs: 200 } };
  const summary = { idle_empty: ev[0].Metrics };

  const models = D.importDocuments([
    { name: 'run_metadata.json', data: meta },
    { name: 'run_summary.json', data: summary },
    { name: 'run_evidence.json', data: ev },
    { name: 'report.json', data: demoRaw() }
  ]);
  assert.equal(models.length, 2);
  assert.equal(models[0].kind, 'comparison');
  assert.equal(models[1].kind, 'run');
  assert.equal(models[1].title, 'SonicRoute.exe');
  assert.equal(models[1].protocol.SampleIntervalMs, 200);

  assert.throws(() => D.importDocuments([{ name: 'run_metadata.json', data: meta }]), /一起导入/);
});

test('multi-round single-target run aggregates Stability across all rounds cleanly', () => {
  const mkRun = (ops, ok, crashes, leaks, shortWin, msg) => ({
    ScenarioId: 'endurance_leak_trend',
    Category: 'Stability',
    ExecutionState: 'Completed',
    Success: true,
    Metrics: { DurationSeconds: 10, SampleCount: 50, TotalCpuTimeMs: 40, PrivateBytes: { Mean: 40 * 1048576 }, MeasurementValid: true },
    Stability: {
      TotalOperations: ops, SucceededOperations: ok, FailedOperations: ops - ok,
      CrashCount: crashes, HangCount: 0, RecoveryAttempts: 1, RecoverySuccesses: 1,
      ShortWindowUnreliable: shortWin,
      PrivateBytesSlopeMbPerMin: 0.4, PrivateBytesSlopeR2: 0.9,
      HandleSlopePerMin: 0.2, ThreadSlopePerMin: 0.0, GdiSlopePerMin: 0.1,
      CleanExitVerified: leaks === 0, LeakedComOwnersAtExit: leaks, LeakedSubscriptionsAtExit: 0, LeakedMtaCookiesAtExit: leaks,
      AudioDiscontinuities: 1, AudioOverflowFrames: 2, AudioUnderrunCount: 0,
      Timeline: [{ ElapsedSeconds: 5, Severity: 'Warning', Kind: 'Test', Message: msg }]
    }
  });
  const ev = [mkRun(60, 60, 0, 0, false, 'round-1'), mkRun(60, 58, 1, 2, true, 'round-2')];
  const model = D.normalize(ev, 'run_evidence.json', { Target: 'SonicRoute.exe', Profile: 'Standard' }, {});
  const st = model.scenarios[0].candidateStability;
  assert.equal(st.TotalOperations, 120);
  assert.equal(st.SucceededOperations, 118);
  assert.equal(st.CrashCount, 1);
  assert.equal(st.RecoveryAttempts, 2);
  assert.equal(st.CleanExitVerified, false);
  assert.equal(st.LeakedComOwnersAtExit, 2);
  assert.equal(st.LeakedMtaCookiesAtExit, 2);
  assert.equal(st.ShortWindowUnreliable, true);
  assert.equal(st.PrivateBytesSlopeMbPerMin, null);
  assert.equal(st.PrivateBytesSlopeR2, null);
  assert.equal(st.Timeline.length, 2);
});
