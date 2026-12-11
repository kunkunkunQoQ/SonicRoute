const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { pathToFileURL } = require('node:url');
const { spawn, execFileSync } = require('node:child_process');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '..');
const viewer = path.join(root, 'Viewer');
const D = require(path.join(viewer, 'data.js'));

function parseArgs(argv) {
  if (!argv[2] || !argv[3]) {
    throw new Error('Usage: node ViewerBrowserChecks.cjs <workDir> <evidenceDir> [--report <htmlPath>] [--tool <exePath>]');
  }
  const output = path.resolve(argv[2]);
  const evidenceDir = path.resolve(argv[3]);
  let realReport = null;
  let tool = null;

  const rest = argv.slice(4);
  for (let i = 0; i < rest.length; i++) {
    const arg = rest[i];
    if (!arg || arg === '-') continue;
    if (arg === '--tool') {
      if (i + 1 < rest.length && rest[i + 1]) tool = path.resolve(rest[++i]);
      continue;
    }
    if (arg.startsWith('--tool=')) {
      const val = arg.slice('--tool='.length);
      if (val) tool = path.resolve(val);
      continue;
    }
    if (arg === '--report' || arg === '--html') {
      if (i + 1 < rest.length && rest[i + 1]) realReport = path.resolve(rest[++i]);
      continue;
    }
    if (arg.startsWith('--report=') || arg.startsWith('--html=')) {
      const val = arg.slice(arg.indexOf('=') + 1);
      if (val) realReport = path.resolve(val);
      continue;
    }
    // Positional fallback (resilient to PowerShell 5.1 empty-string argument stripping & 3-arg direct callers)
    const lower = arg.toLowerCase();
    if (lower.endsWith('.exe')) {
      tool = path.resolve(arg);
    } else if (lower.endsWith('.html') || lower.endsWith('.htm')) {
      realReport = path.resolve(arg);
    } else if (!realReport) {
      realReport = path.resolve(arg);
    } else if (!tool) {
      tool = path.resolve(arg);
    }
  }

  return { output, evidenceDir, realReport, tool };
}

const cli = parseArgs(process.argv);
const output = cli.output;
const evidenceDir = cli.evidenceDir;
const realReport = cli.realReport;
const tool = cli.tool;
fs.mkdirSync(evidenceDir, { recursive: true });
fs.mkdirSync(output, { recursive: true });

function resolveEdgeExecutable() {
  const candidates = [
    process.env.EDGE_PATH,
    'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe'
  ].filter(Boolean);
  for (const candidate of candidates) {
    if (fs.existsSync(candidate)) return candidate;
  }
  throw new Error('Microsoft Edge not found. Checked: ' + candidates.join(', '));
}

function buildMultiCategoryFixture() {
  const MB = 1048576;
  const raw = JSON.parse(JSON.stringify(D.demo().source));
  raw.UsesStoredBaseline = true;
  raw.CandidateTarget = 'SonicRoute-</script><script>window.__xssPwned=1</script>.exe';
  raw.BaselineTarget = 'stored-v1.37-baseline';

  // Move live Baseline runs into BaselineRounds to simulate a stored baseline comparison
  raw.BaselineRounds = {};
  for (const sc of raw.Scenarios) {
    raw.BaselineRounds[sc.ScenarioId] = raw.Runs
      .filter(r => r.Side === 'Baseline' && r.Result.ScenarioId === sc.ScenarioId)
      .map(r => r.Result.Metrics);
  }
  raw.Runs = raw.Runs.filter(r => r.Side === 'Candidate');

  // Add Stability scenario with ShortWindowUnreliable + LeakedMtaCookiesAtExit + Timeline
  const stabBase = {
    TotalOperations: 60, SucceededOperations: 60, FailedOperations: 0, CrashCount: 0, HangCount: 0,
    RecoveryAttempts: 2, RecoverySuccesses: 2, SuccessRatePercent: 100.0,
    PrivateBytesSlopeMbPerMin: 0.05, PrivateBytesSlopeR2: 0.12,
    HandleSlopePerMin: 0.1, ThreadSlopePerMin: 0.0, GdiSlopePerMin: 0.0,
    CleanExitVerified: true, LeakedComOwnersAtExit: 0, LeakedSubscriptionsAtExit: 0, LeakedMtaCookiesAtExit: 0,
    AudioDiscontinuities: 0, AudioOverflowFrames: 0, AudioUnderrunCount: 0,
    ShortWindowUnreliable: false, Timeline: []
  };
  const stabCand = {
    TotalOperations: 60, SucceededOperations: 59, FailedOperations: 1, CrashCount: 0, HangCount: 0,
    RecoveryAttempts: 2, RecoverySuccesses: 2, SuccessRatePercent: 98.3,
    PrivateBytesSlopeMbPerMin: 0.42, PrivateBytesSlopeR2: 0.65,
    HandleSlopePerMin: 0.5, ThreadSlopePerMin: 0.0, GdiSlopePerMin: 0.1,
    CleanExitVerified: false, LeakedComOwnersAtExit: 0, LeakedSubscriptionsAtExit: 1, LeakedMtaCookiesAtExit: 2,
    AudioDiscontinuities: 1, AudioOverflowFrames: 0, AudioUnderrunCount: 0,
    ShortWindowUnreliable: true,
    Timeline: [{ ElapsedSeconds: 12.5, Severity: 'Warning', Kind: 'Recovery', Message: 'Recovered <img src=x onerror="window.__xssPwned=2">' }]
  };
  const stabMetrics = {
    DurationSeconds: 15, SampleCount: 30, TotalCpuTimeMs: 90,
    PrivateBytes: { Mean: 44 * MB }, WorkingSetBytes: { Mean: 56 * MB }, PeakWorkingSetBytes: 60 * MB,
    ThreadCount: { Mean: 15 }, HandleCount: { Mean: 290 }, GdiObjectCount: { Mean: 20 }, UserObjectCount: { Mean: 14 },
    MeasurementValid: true, ProcessExitedDuringMeasurement: false,
    SamplingQuality: { SuitableForComparison: true, RequestedIntervalMs: 200, Warnings: [] }
  };
  raw.BaselineRounds.endurance_leak_trend = [stabMetrics, stabMetrics, stabMetrics];
  raw.Scenarios.push({
    ScenarioId: 'endurance_leak_trend', ScenarioName: '长时运行与资源泄漏趋势',
    Category: 'Stability', Module: 'General', ExecutionState: 'Completed',
    BaselineSummary: stabMetrics, CandidateSummary: stabMetrics,
    BaselineStability: stabBase, CandidateStability: stabCand,
    Verdict: 0, Notes: 'XSS check: </script><script>window.__xssPwned=3</script>',
    MetricComparisons: [{
      MetricName: 'Operation Success Rate', MetricGroup: 'Stability', Unit: '%',
      BaselineValue: 100.0, CandidateValue: 98.3, DeltaAbsolute: -1.7, DeltaPercent: -1.7, DeltaPercentDefined: true, Verdict: 0
    }]
  });
  for (let r = 1; r <= 3; r++) {
    raw.Runs.push({
      Round: r, Side: 'Candidate', Order: raw.Runs.length + 1,
      Result: {
        ScenarioId: 'endurance_leak_trend', Category: 'Stability', Module: 'General', ExecutionState: 'Completed',
        Success: true, Metrics: stabMetrics, Stability: stabCand, Timeseries: [],
        Observations: { Note: '=CMD() formula cell test' }
      }
    });
  }

  // Add Latency scenario with Baseline + Candidate latency, Histogram, P99Ms & ConfidenceNote
  const makeLatReport = (p50, p95, p99) => ({
    PrimaryMetricName: 'Audio Loopback E2E',
    BottleneckSummary: 'WASAPI capture buffer dominates stage cost.',
    ConfidenceNote: 'Clock domain verified via LocalQpc.',
    UnmeasuredSegments: ['Bluetooth hardware codec delay'],
    Series: [{
      Name: 'Audio Loopback E2E', Stage: 'EndToEnd', Method: 'DirectEndToEnd', ClockDomain: 'LocalQpc',
      ValidSampleCount: 24, DroppedSampleCount: 1, P50: p50, P90: p95 - 1, P95: p95, P99: p99, Mean: p50 + 0.4, Max: p99 + 1.2, StdDev: 1.1, JitterMs: 0.7,
      ConfidenceNote: '24 valid loopback pulses',
      Histogram: [
        { LowerMs: p50 - 3, UpperMs: p50 - 1, Count: 5 },
        { LowerMs: p50 - 1, UpperMs: p50 + 1, Count: 12 },
        { LowerMs: p50 + 1, UpperMs: p95, Count: 5 },
        { LowerMs: p95, UpperMs: p99 + 1, Count: 2 }
      ]
    }],
    Stages: [
      { StageName: 'Capture Buffer', Method: 'InProcessTimestamp', MedianMs: p50 * 0.45, P95Ms: p95 * 0.48, P99Ms: p99 * 0.50, Notes: 'WASAPI shared period', ConfidenceNote: 'In-proc QPC' },
      { StageName: 'Mix & Route', Method: 'InProcessTimestamp', MedianMs: p50 * 0.25, P95Ms: p95 * 0.25, P99Ms: p99 * 0.26, Notes: 'Resampler stage' }
    ]
  });
  const latBase = makeLatReport(16.2, 21.0, 24.5);
  latBase.Series.push({
    Name: 'Legacy Control Channel RTT', Stage: 'Control', Method: 'OsProxy', ClockDomain: 'LocalQpc',
    ValidSampleCount: 10, DroppedSampleCount: 0, P50: 4.2, P90: 5.5, P95: 6.1, P99: 6.8, Mean: 4.4, Max: 7.0, StdDev: 0.6, JitterMs: 0.3,
    Histogram: [{ LowerMs: 3.5, UpperMs: 7.0, Count: 10 }]
  });
  const latCand = makeLatReport(13.8, 18.4, 21.2);
  raw.BaselineRounds.audio_forwarding_latency = [stabMetrics, stabMetrics, stabMetrics];
  raw.Scenarios.push({
    ScenarioId: 'audio_forwarding_latency', ScenarioName: '音频捕获转发端到端与分段延迟',
    Category: 'Latency', Module: 'Forwarding', ExecutionState: 'Completed',
    BaselineSummary: stabMetrics, CandidateSummary: stabMetrics,
    BaselineLatency: latBase, CandidateLatency: latCand,
    Verdict: 0, Notes: '',
    MetricComparisons: [{
      MetricName: 'Latency P50 (Audio Loopback E2E)', MetricGroup: 'Latency', Unit: 'ms',
      BaselineValue: 16.2, CandidateValue: 13.8, DeltaAbsolute: -2.4, DeltaPercent: -14.8, DeltaPercentDefined: true, Verdict: 1,
      RoundEvidence: { Method: 'welch-t', MeanDifference: -2.4, Lower95: -3.0, Upper95: -1.8, DecisionLimit: 2.43 }
    }]
  });
  for (let r = 1; r <= 3; r++) {
    raw.Runs.push({
      Round: r, Side: 'Candidate', Order: raw.Runs.length + 1,
      Result: {
        ScenarioId: 'audio_forwarding_latency', Category: 'Latency', Module: 'Forwarding', ExecutionState: 'Completed',
        Success: true, Metrics: stabMetrics, Latency: latCand, Timeseries: [],
        Observations: { Pulses: 24 }
      }
    });
  }

  return raw;
}

const edgeExe = resolveEdgeExecutable();
const profile = fs.mkdtempSync(path.join(output, 'edge-profile-'));
const profileOwner = require('node:crypto').randomUUID();
fs.writeFileSync(path.join(profile, '.benchmarklab-profile-owner'), profileOwner);
const child = spawn(edgeExe, [
  '--headless=new', '--disable-gpu', '--disable-background-networking', '--disable-extensions',
  '--disable-component-update', '--no-first-run', '--no-default-browser-check',
  '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'
], { windowsHide: true, stdio: 'ignore' });

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const exceptions = [], checks = [], pending = new Map();
let socket, nextId = 0;

async function waitFor(action, label) {
  for (let i = 0; i < 80; i++) { try { if (await action()) return; } catch {} await sleep(100); }
  throw new Error('Timed out: ' + label);
}
function call(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = ++nextId, timer = setTimeout(() => { pending.delete(id); reject(new Error(method + ' timed out')); }, 15000);
    pending.set(id, { resolve, reject, timer });
    socket.send(JSON.stringify({ id, method, params }));
  });
}
async function evaluate(expression) {
  const r = await call('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.text + ': ' + JSON.stringify(r.exceptionDetails));
  return r.result.value;
}
async function check(label, expression) { assert.equal(await evaluate(expression), true, label); checks.push(label); }
async function screenshot(name) {
  const layout = await call('Page.getLayoutMetrics');
  const r = await call('Page.captureScreenshot', {
    format: 'png', captureBeyondViewport: true,
    clip: { x: 0, y: 0, width: layout.cssContentSize.width, height: Math.min(layout.cssContentSize.height, 2600), scale: 1 }
  });
  fs.writeFileSync(path.join(evidenceDir, name), Buffer.from(r.data, 'base64'));
}

function escapeJsonForHtmlScript(obj) {
  return JSON.stringify(obj)
    .replace(/</g, '\\u003c')
    .replace(/>/g, '\\u003e')
    .replace(/&/g, '\\u0026')
    .replace(/'/g, '\\u0027');
}

function renderOfflineFixtureWithoutTool(dir, raw, reviewed) {
  const reportBytes = fs.readFileSync(path.join(dir, 'report.json'));
  const fileSha = crypto.createHash('sha256').update(reportBytes).digest('hex');
  const digest = crypto.createHash('sha256').update('report.json:' + fileSha).digest('hex');
  const review = reviewed ? {
    Schema: 'BenchmarkLab.AIReview.v1',
    ReportSha256: digest,
    Status: 'complete',
    Author: { Kind: 'ai', Model: 'QA fixture model' },
    GeneratedUtc: new Date().toISOString(),
    Summary: 'BenchmarkLab 2.0 多类别报告渲染验收夹具：验证性能、稳定性、延迟、历史基线、深浅色与离线导出。',
    Findings: [{ Title: '跨类别汇总正常', Detail: '点击可跳转对应场景。', ScenarioId: raw.Scenarios[0].ScenarioId, Severity: 'info' }],
    RootCauses: ['QA 夹具数据'],
    OptimizationDirections: ['无'],
    RetestSuggestions: ['执行真实目标测试'],
    Limitations: ['此为 QA 夹具，非实测数据'],
    Recommendations: ['正式评估请使用 5 轮以上 A/B 测试']
  } : null;
  const doc = {
    ViewerSchemaVersion: 1,
    ReaderMode: true,
    SourceName: 'report.json',
    Source: raw,
    Metadata: null,
    Summary: null,
    Review: review,
    ReviewState: review ? 'complete' : 'pending',
    ReportSha256: digest,
    ReviewHistory: review ? [{ Number: 1, RecordedUtc: review.GeneratedUtc, ReviewSha256: crypto.createHash('sha256').update(JSON.stringify(review)).digest('hex'), Review: review }] : []
  };
  const readAsset = f => fs.readFileSync(path.join(viewer, f), 'utf8');
  const html = readAsset('index.html')
    .replace('<link rel="stylesheet" href="style.css">', () => '<style>' + readAsset('style.css') + '</style>')
    .replace('<script id="report-data" type="application/json">null</script>',
      () => '<script id="report-data" type="application/json">' + escapeJsonForHtmlScript(doc) + '</script>')
    .replace('<script src="data.js"></script>', () => '<script>' + readAsset('data.js') + '</script>')
    .replace('<script src="icons.js"></script>', () => '<script>' + readAsset('icons.js') + '</script>')
    .replace('<script src="charts.js"></script>', () => '<script>' + readAsset('charts.js') + '</script>')
    .replace('<script src="workspace.js"></script>', () => '<script>' + readAsset('workspace.js') + '</script>')
    .replace('<script src="app.js"></script>', () => '<script>' + readAsset('app.js') + '</script>');
  const htmlPath = path.join(dir, 'report.html');
  fs.writeFileSync(htmlPath, html, 'utf8');
  return htmlPath;
}

function fixturePage(name, raw, reviewed = true) {
  // Store inside <output>/benchmarks/<name> so live StudioServer (--workspace <output>) also discovers it in /api/history
  const dir = path.join(output, 'benchmarks', name);
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, 'report.json'), JSON.stringify(raw));
  if (tool && fs.existsSync(tool)) {
    const cmd = extra => {
      try { return JSON.parse(execFileSync(tool, ['report', '--input', dir, ...extra, '--json'], { encoding: 'utf8', windowsHide: true })); }
      catch (error) { throw new Error(error.stdout || error.message, {cause: error}); }
    };
    const prepared = cmd([]);
    if (!reviewed) return prepared.ReportHtml;
    const file = path.join(dir, 'ai-review.json'), review = JSON.parse(fs.readFileSync(file, 'utf8'));
    Object.assign(review, {
      Status: 'complete', Author: { Kind: 'ai', Model: 'QA fixture model' }, GeneratedUtc: new Date().toISOString(),
      Summary: 'BenchmarkLab 2.0 多类别报告渲染验收夹具：验证性能、稳定性、延迟、历史基线、深浅色与离线导出。',
      Findings: [{ Title: '跨类别汇总正常', Detail: '点击可跳转对应场景。', ScenarioId: raw.Scenarios[0].ScenarioId, Severity: 'info' }],
      RootCauses: ['QA 夹具数据'], OptimizationDirections: ['无'], RetestSuggestions: ['执行真实目标测试'],
      Limitations: ['此为 QA 夹具，非实测数据'], Recommendations: ['正式评估请使用 5 轮以上 A/B 测试']
    });
    fs.writeFileSync(file, JSON.stringify(review));
    const ready = cmd(['--finalize']);
    assert.equal(ready.ReviewStatus, 'complete');
    return ready.ReportHtml;
  }
  return renderOfflineFixtureWithoutTool(dir, raw, reviewed);
}

async function navigate(file) {
  const url = pathToFileURL(path.resolve(file)).href;
  await call('Page.navigate', { url });
  await waitFor(() => evaluate('location.href.toLowerCase()===' + JSON.stringify(url.toLowerCase()) + " && document.getElementById('verdict-pill')?.textContent?.length>0"), 'report page');
}

async function verifyLiveStudioUi() {
  if (!tool || !fs.existsSync(tool)) return;
  const studioState = path.join(output, 'studio-state');
  const studioSandboxes = path.join(output, 'studio-sandboxes');
  fs.mkdirSync(path.join(studioState, 'jobs'), { recursive: true });
  fs.mkdirSync(path.join(studioState, 'baselines'), { recursive: true });
  fs.mkdirSync(studioSandboxes, { recursive: true });

  const studioChild = spawn(tool, ['ui', '--port', '0', '--no-open', '--workspace', output], {
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe'],
    env: {
      ...process.env,
      SONICROUTE_BENCHMARK_TEMP_ROOT: studioSandboxes,
      SONICROUTE_BENCHMARK_STATE_ROOT: studioState,
      SONICROUTE_BENCHMARK_STATE_DIR: path.join(studioState, 'jobs'),
      SONICROUTE_BENCHMARK_BASELINES_DIR: path.join(studioState, 'baselines')
    }
  });

  let stdoutBuf = '';
  let stderrBuf = '';
  studioChild.stdout.on('data', chunk => { stdoutBuf += chunk.toString('utf8'); });
  studioChild.stderr.on('data', chunk => { stderrBuf += chunk.toString('utf8'); });

  try {
    let studioUrl = null;
    await waitFor(() => {
      const m = stdoutBuf.match(/http:\/\/127\.0\.0\.1:(\d+)\//);
      if (m) { studioUrl = m[0]; return true; }
      if (studioChild.exitCode !== null) {
        throw new Error('StudioServer exited early: ' + stdoutBuf + ' ' + stderrBuf);
      }
      return false;
    }, 'StudioServer startup URL');

    await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 1080, deviceScaleFactor: 1, mobile: false });
    await call('Page.navigate', { url: studioUrl });
    await waitFor(
      () => evaluate("document.querySelectorAll('#console-scenario-grid .scenario-pick-item').length >= 10 && document.getElementById('cli-command-preview')?.textContent?.includes('SonicRoute.BenchmarkLab')"),
      'Studio UI bootstrap (/api/scenarios + /api/capabilities)'
    );

    await check('Studio HTML embeds all scripts and CSS', "document.querySelectorAll('script[src],link[rel=stylesheet]').length===0");
    await check('Studio renders 6 main navigation tabs', "document.querySelectorAll('[data-studio-tab]').length===6");
    await check('Studio desktop layout has no horizontal overflow', 'document.documentElement.scrollWidth<=innerWidth');

    // Mode switching & CLI preview parity
    await evaluate(`(() => {
      const cmd = document.getElementById('cfg-command');
      cmd.value = 'compare';
      cmd.dispatchEvent(new Event('change'));
      const base = document.getElementById('cfg-baseline-custom');
      base.value = 'stored-v2';
      base.dispatchEvent(new Event('input'));
    })()`);
    await check('Studio compare mode reveals baseline field and updates CLI preview', "!document.getElementById('lbl-baseline').hidden && document.getElementById('lbl-save-baseline').hidden && document.getElementById('cli-command-preview').textContent.includes('compare --baseline stored-v2')");

    await evaluate(`(() => {
      const cmd = document.getElementById('cfg-command');
      cmd.value = 'aa';
      cmd.dispatchEvent(new Event('change'));
    })()`);
    await check('Studio A/A mode updates CLI preview to compare --aa', "document.getElementById('cli-command-preview').textContent.includes('compare --aa')");

    // POST /api/plan preview
    await evaluate("document.getElementById('btn-preview-plan').click()");
    await waitFor(
      () => evaluate("!document.getElementById('plan-preview-box').hidden && document.getElementById('plan-preview-json').textContent.includes('\"Mode\"')"),
      'Studio POST /api/plan preview'
    );
    checks.push('Studio plan preview calls POST /api/plan and renders plan JSON');
    await screenshot('studio-console-light.png');

    // Switch through environment, monitor, compare, and history tabs
    await evaluate("document.querySelector('[data-studio-tab=environment]').click()");
    await check('Studio environment tab renders capability matrix', "document.querySelectorAll('#caps-table-body tr').length >= 10 && document.querySelectorAll('#scenario-caps-body tr').length >= 10");

    await evaluate("document.querySelector('[data-studio-tab=monitor]').click()");
    await check('Studio monitor tab activates cleanly', "!document.querySelector('[data-studio-pane=monitor]').hidden");

    await evaluate("document.querySelector('[data-studio-tab=compare]').click()");
    await check('Studio baselines tab activates cleanly', "!document.querySelector('[data-studio-pane=compare]').hidden");

    // History tab discovers benchmarks/ready-multi and opens embedded 7-tab report via GET /api/report
    await evaluate("document.querySelector('[data-studio-tab=history]').click()");
    await waitFor(
      () => evaluate("document.getElementById('history-table-body')?.textContent?.includes('stored-v1.37-baseline')"),
      'Studio /api/history discovers fixture report'
    );
    await evaluate(`(() => {
      const rows = [...document.querySelectorAll('#history-table-body tr')];
      const match = rows.find(tr => tr.textContent.includes('stored-v1.37-baseline')) || rows[0];
      match.querySelector('button').click();
    })()`);
    await waitFor(
      () => evaluate("!document.querySelector('[data-studio-pane=report]').hidden && document.querySelectorAll('#embedded-report-root .view-tabs button').length === 7 && document.getElementById('verdict-pill')?.textContent?.length > 0"),
      'Studio embedded report viewer via GET /api/report'
    );
    await check('Studio embedded report does not execute XSS payloads', 'window.__xssPwned === undefined');
    checks.push('Studio history opens embedded 7-tab report via GET /api/report');
    await screenshot('studio-report-embedded.png');

    // Studio dark mode & narrow viewport check
    await evaluate("document.getElementById('studio-theme-toggle').click()");
    await check('Studio dark mode toggles cleanly', "document.documentElement.getAttribute('data-theme')==='dark'");
    await evaluate("document.getElementById('studio-theme-toggle').click()");
    await check('Studio light mode restores cleanly', "document.documentElement.getAttribute('data-theme')==='light'");

    await call('Emulation.setDeviceMetricsOverride', { width: 480, height: 900, deviceScaleFactor: 1, mobile: true });
    await evaluate("document.querySelector('[data-studio-tab=console]').click()");
    await sleep(160);
    await check('Studio narrow viewport (480px) has no horizontal overflow', 'document.documentElement.scrollWidth<=innerWidth');

    // Clean shutdown via POST /api/shutdown button
    await evaluate("document.getElementById('studio-shutdown').click()");
    await waitFor(() => studioChild.exitCode !== null, 'StudioServer clean shutdown via UI');
    checks.push('StudioServer shuts down cleanly via POST /api/shutdown');
  } finally {
    if (studioChild.exitCode === null) {
      try { studioChild.kill(); } catch {}
      try { await waitFor(() => studioChild.exitCode !== null || studioChild.signalCode !== null, 'StudioServer process exit'); } catch {}
    }
  }
}

(async () => {
  try {
    await waitFor(() => fs.existsSync(path.join(profile, 'DevToolsActivePort')), 'headless browser');
    const port = Number(fs.readFileSync(path.join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0]);
    const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
    socket = new WebSocket(targets.find(t => t.type === 'page').webSocketDebuggerUrl);
    socket.addEventListener('message', event => {
      const msg = JSON.parse(event.data);
      if (msg.method === 'Runtime.exceptionThrown') exceptions.push(msg.params.exceptionDetails);
      if (pending.has(msg.id)) { const p = pending.get(msg.id); clearTimeout(p.timer); pending.delete(msg.id); msg.error ? p.reject(new Error(JSON.stringify(msg.error))) : p.resolve(msg.result); }
    });
    await new Promise((res, rej) => { socket.addEventListener('open', res, { once: true }); socket.addEventListener('error', rej, { once: true }); });
    await call('Runtime.enable'); await call('Page.enable');
    await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 1080, deviceScaleFactor: 1, mobile: false });

    const readyPage = fixturePage('ready-multi', buildMultiCategoryFixture());
    await navigate(readyPage);
    await check('offline HTML embeds all scripts and CSS', "document.querySelectorAll('script[src],link[rel=stylesheet]').length===0");
    await check('strict offline CSP meta tag is present', "Boolean(document.querySelector('meta[http-equiv=\"Content-Security-Policy\"]'))");
    await check('XSS payloads in target/notes/events never execute', 'window.__xssPwned === undefined');
    await check('7 report section tabs are present', "document.querySelectorAll('.view-tabs button').length===7");
    await check('stored baseline label is displayed in overview facts', "document.getElementById('report-facts').textContent.includes('历史基线对比')");
    await check('AI summary rendered in overview', "document.getElementById('ai-content-overview').textContent.includes('QA fixture model')");
    await check('no horizontal overflow on desktop', 'document.documentElement.scrollWidth<=innerWidth');
    await screenshot('report-overview-light.png');

    await evaluate("document.getElementById('theme-toggle').click()");
    await check('dark mode toggles cleanly', "document.documentElement.getAttribute('data-theme')==='dark'");
    await screenshot('report-overview-dark.png');
    await evaluate("document.getElementById('theme-toggle').click()");
    await check('light mode restores cleanly', "document.documentElement.getAttribute('data-theme')==='light'");

    // Performance tab: stored baseline round chart, sort & filter checks
    await evaluate("document.querySelector('[data-view=performance]').click()");
    await check('performance tab activates', "document.querySelector('[data-view=performance]').classList.contains('selected')");
    await check('stored baseline round chart plots Baseline and Candidate circles', "document.querySelectorAll('#round-chart circle').length >= 6");
    await evaluate("document.querySelector('#perf-summary-table th[data-sort=cpu]').click()");
    await check('table sort sets aria-sort ascending', "document.querySelector('#perf-summary-table th[data-sort=cpu]').getAttribute('aria-sort')==='ascending'");
    await evaluate("document.querySelector('#perf-summary-table th[data-sort=cpu]').click()");
    await check('second click flips aria-sort descending', "document.querySelector('#perf-summary-table th[data-sort=cpu]').getAttribute('aria-sort')==='descending'");
    await evaluate("(() => { const s=document.getElementById('category-select'); s.value='Latency'; s.dispatchEvent(new Event('change')); })()");
    await check('category filter narrows performance summary table', "document.querySelectorAll('#perf-summary-body tr').length===1");
    await evaluate("(() => { const s=document.getElementById('category-select'); s.value='all'; s.dispatchEvent(new Event('change')); })()");

    // Stability tab: separated Baseline A & Candidate B, MTA leak count, ShortWindowUnreliable badge
    await evaluate("document.querySelector('[data-view=stability]').click()");
    await check('stability table renders separated Baseline A and Candidate B rows', "document.getElementById('stability-body').textContent.includes('基线 A') && document.getElementById('stability-body').textContent.includes('待测 B')");
    await check('stability table shows LeakedMtaCookiesAtExit and ShortWindowUnreliable badge', "document.getElementById('stability-body').textContent.includes('MTA=2') && document.getElementById('stability-body').textContent.includes('短窗不可靠')");

    // Latency tab: histogram, stage P99Ms & ConfidenceNote, Baseline vs Candidate table (including baseline-only series)
    await evaluate("document.querySelector('[data-view=latency]').click()");
    await check('latency histogram SVG renders bars', "document.querySelectorAll('#latency-histogram svg rect').length >= 4");
    await check('latency stage waterfall displays P99 and ConfidenceNote', "document.getElementById('latency-stages').textContent.includes('P99') && document.getElementById('latency-stages').textContent.includes('In-proc QPC')");
    await check('latency table displays Baseline A, Candidate B, and unmatched baseline-only series', "document.getElementById('latency-table-body').textContent.includes('基线 A') && document.getElementById('latency-table-body').textContent.includes('待测 B') && document.getElementById('latency-table-body').textContent.includes('Legacy Control Channel RTT')");

    // Comparison & AI tabs
    await evaluate("document.querySelector('[data-view=comparison]').click()");
    await check('comparison interval chart renders SVG with tooltips', "document.querySelectorAll('#interval-chart svg g title').length > 0");
    await evaluate("document.querySelector('[data-view=ai]').click()");
    await check('AI tab displays completed review and history', "document.getElementById('ai-content').textContent.includes('QA fixture model')");

    // Evidence tab: all-scenarios filter + expandable run detail + CSV/JSON/MD export helpers
    await evaluate("document.querySelector('[data-view=evidence]').click()");
    await evaluate("(() => { const ss=document.getElementById('scenario-select'); ss.value='__all__'; ss.dispatchEvent(new Event('change')); })()");
    await check('evidence view supports all-scenarios selection and renders run rows', "document.querySelectorAll('#runs-body tr:not(.run-detail-row)').length >= 12");
    await evaluate("document.querySelector('#runs-body .run-expand-btn').click()");
    await check('clicking run detail toggle reveals observation row', "document.querySelectorAll('#runs-body tr.run-detail-row:not([hidden])').length === 1");

    await check('CSV export helper uses BOM, no locale commas, and neutralizes formula cells', `(() => {
      const csv = window.__benchmarkRenderer.getCsv();
      const safe = window.BenchmarkWorkspace.csvCell('=SUM(A1)');
      return csv.startsWith('\\uFEFF') && safe === "'=SUM(A1)" && csv.includes('audio_forwarding_latency');
    })()`);
    await check('Markdown export helper includes comparison, latency, stability, AI, and retest sections', `(() => {
      const md = window.__benchmarkRenderer.getMarkdown();
      return md.includes('## Performance Summary') && md.includes('## Comparison Deltas') && md.includes('## Latency Percentiles') && md.includes('## Stability & Leak Slopes') && md.includes('## AI Review') && md.includes('### Retest Suggestions');
    })()`);
    await check('JSON export envelope preserves schema, review, and hash', `(() => {
      const env = window.__benchmarkRenderer.getExportEnvelope();
      return env && env.ViewerSchemaVersion === 1 && env.Review && env.ReportSha256.length === 64 && Boolean(env.Source);
    })()`);

    // Narrow mobile viewport check
    await call('Emulation.setDeviceMetricsOverride', { width: 480, height: 900, deviceScaleFactor: 1, mobile: true });
    await evaluate("document.querySelector('[data-view=overview]').click()");
    await sleep(180);
    await check('no horizontal overflow on narrow viewport (480px)', 'document.documentElement.scrollWidth<=innerWidth');

    if (realReport && fs.existsSync(realReport)) {
      await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 1080, deviceScaleFactor: 1, mobile: false });
      await navigate(realReport);
      await check('explicit real report loads without error', "document.getElementById('report-error').hidden");
      await screenshot('real-report-overview.png');
    }

    // Live StudioServer UI verification when compiled tool executable is provided
    await verifyLiveStudioUi();

    assert.deepEqual(exceptions, []);
    checks.push('no browser JavaScript exceptions');
  } finally {
    if (socket?.readyState === 1) { try { await call('Browser.close'); } catch {} socket.close(); }
    await sleep(250);
    if (child.exitCode === null) child.kill();
    await waitFor(() => child.exitCode !== null || child.signalCode !== null, 'browser exit');
    fs.rmSync(path.resolve(profile), { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
  }
  fs.writeFileSync(path.join(evidenceDir, 'checks.json'), JSON.stringify({ passed: checks.length, checks, exceptions }, null, 2));
  console.log(JSON.stringify({ passed: checks.length, output: evidenceDir }));
})().catch(error => { console.error(error.stack); process.exitCode = 1; });
