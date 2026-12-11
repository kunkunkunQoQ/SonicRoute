#!/usr/bin/env node
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { verify } = require('./anonymize.cjs');

const output = path.join(__dirname, 'generated');
const results = path.join(__dirname, 'results');
const check = process.argv[2] === '--check';
if (process.argv.length !== (check ? 3 : 2)) throw new Error('Usage: node docs/performance/render.cjs [--check]');

const collator = new Intl.Collator('en', { numeric: true });
const editions = ['Full', 'Lite'];
const scenarios = ['tray', 'main', 'panel', 'main-close', 'panel-close', 'native-route', 'multi-output', 'device-link', 'casting', 'soak'];
const statuses = ['measured', 'not-run', 'unsupported', 'inconclusive', 'failed'];
const metrics = ['PrivateWorkingSetBytes', 'PrivateBytes', 'WorkingSetBytes', 'Threads', 'Handles'];
const isNumber = value => typeof value === 'number' && Number.isFinite(value);
const sum = values => values.reduce((total, value) => total + value, 0);
const round = (value, digits) => Number(value.toFixed(digits));
const mib = value => isNumber(value) ? (value / 1048576).toFixed(1) : '—';
const percent = value => !isNumber(value) ? '—' : value > 0 && value < 0.001 ? '<0.001%' : value.toFixed(3) + '%';
const value = (number, digits = 1) => isNumber(number) ? number.toFixed(digits) : '—';
const median = numbers => {
  const ordered = [...numbers].sort((a, b) => a - b);
  const mid = Math.floor(ordered.length / 2);
  return ordered.length % 2 ? ordered[mid] : (ordered[mid - 1] + ordered[mid]) / 2;
};
const percentile = (numbers, p) => {
  if (!numbers.length) return null;
  const ordered = [...numbers].sort((a, b) => a - b);
  if (ordered.length === 1) return ordered[0];
  const idx = (p / 100) * (ordered.length - 1);
  const lo = Math.floor(idx), hi = Math.ceil(idx);
  return lo === hi ? ordered[lo] : ordered[lo] + (ordered[hi] - ordered[lo]) * (idx - lo);
};
const mean = numbers => numbers.length ? sum(numbers) / numbers.length : null;
const stddev = numbers => {
  if (numbers.length < 2) return 0;
  const avg = mean(numbers);
  return Math.sqrt(sum(numbers.map(x => (x - avg) ** 2)) / (numbers.length - 1));
};
const publicText = message => String(message ?? '').replaceAll('|', '\\|').replace(/[\r\n]+/g, ' ');
const day = utc => new Date(utc).toISOString().slice(0, 10);

function readRun(tag, file) {
  const local = path.join(results, tag, file);
  const run = JSON.parse(fs.readFileSync(local, 'utf8'));
  if ((run.schema !== 1 && run.schema !== 2) || run.release !== tag || !Array.isArray(run.scenarios) ||
      !isNumber(run.environment?.logicalProcessors) || run.environment.logicalProcessors < 1) {
    throw new Error('Invalid run: ' + local);
  }
  verify(run);
  const seen = new Set();
  run.scenarios.forEach(row => {
    const roundNum = row.round ?? 1;
    const key = row.id + ':' + row.edition + ':' + roundNum;
    if (!scenarios.includes(row.id) || !editions.includes(row.edition) || !statuses.includes(row.status) ||
        !run.assets[row.edition] || seen.has(key) ||
        !Array.isArray(row.samples) || !Array.isArray(row.startup)) {
      throw new Error('Invalid scenario in ' + local + ': ' + key);
    }
    seen.add(key);
  });
  return { ...run, file, source: '../results/' + tag + '/' + file };
}

for (const dir of fs.readdirSync(results).filter(dir => /^validation-/.test(dir))) {
  for (const file of fs.readdirSync(path.join(results, dir)).filter(file => file.endsWith('.json'))) {
    verify(JSON.parse(fs.readFileSync(path.join(results, dir, file), 'utf8')));
  }
}

const versionDirs = fs.readdirSync(results).filter(dir => /^v\d+\.\d+(?:\.\d+)?$/.test(dir));
const runs = versionDirs.flatMap(tag => fs.readdirSync(path.join(results, tag))
  .filter(file => file.endsWith('.json') && !file.startsWith('latency-'))
  .map(file => readRun(tag, file)));
runs.sort((a, b) => collator.compare(a.release, b.release) || a.schema - b.schema || a.startedUtc.localeCompare(b.startedUtc) || a.runOrder - b.runOrder);

const audioRuns = versionDirs.flatMap(tag => fs.readdirSync(path.join(results, tag))
  .filter(file => /^latency-.+\.json$/.test(file))
  .map(file => {
    const data = JSON.parse(fs.readFileSync(path.join(results, tag, file), 'utf8'));
    verify(data);
    if ((data.schema !== 1 && data.schema !== 2) || data.release !== tag || !editions.includes(data.edition) ||
        !Array.isArray(data.trials) ||
        !runs.some(run => run.release === tag && run.assets[data.edition]?.sha256 === data.asset?.sha256)) {
      throw new Error('Invalid latency evidence: ' + tag + '/' + file);
    }
    return { ...data, file, source: '../results/' + tag + '/' + file };
  }));
audioRuns.sort((a, b) => collator.compare(a.release, b.release) || a.schema - b.schema || a.startedUtc.localeCompare(b.startedUtc) || a.runOrder - b.runOrder);

function processTotals(sample, metric, field) {
  const processes = sample[field] || [];
  if (field === 'processes' && (!processes.length || processes.length !== sample.jobActive)) return null;
  const values = processes.map(process => process[metric]);
  return values.every(isNumber) ? sum(values) : null;
}

function stats(samples, metric, fields) {
  const values = samples.map(sample => {
    const totals = fields.map(field => processTotals(sample, metric, field));
    return totals.every(isNumber) ? sum(totals) : null;
  });
  const valid = values.filter(isNumber);
  if (!valid.length) return null;
  const elapsed = samples.at(-1).elapsedSeconds - samples[0].elapsedSeconds;
  const complete = valid.length === values.length && elapsed > 0;
  const integral = complete ? sum(values.slice(1).map((reading, index) =>
    (reading + values[index]) / 2 * (samples[index + 1].elapsedSeconds - samples[index].elapsedSeconds))) : null;
  return {
    mean: complete ? integral / elapsed : null,
    min: Math.min(...valid),
    max: Math.max(...valid),
    first: values[0],
    last: values.at(-1),
    validSamples: valid.length
  };
}

function sideCpu(samples, field) {
  const first = samples[0][field] || [];
  const last = samples.at(-1)[field] || [];
  const key = process => process.Pid + ':' + process.ProcessInstance;
  const expected = new Map(first.map(process => [key(process), process.Cpu100ns]));
  if (samples.some(sample => (sample[field] || []).length !== expected.size ||
      (sample[field] || []).some(process => !isNumber(process.Cpu100ns) || !isNumber(process.ProcessInstance) || !expected.has(key(process))))) return null;
  return sum(last.map(process => process.Cpu100ns - expected.get(key(process))));
}

function describe(run, row) {
  const samples = row.samples;
  const valid = samples.length >= 2 && samples.every((sample, i) => isNumber(sample.elapsedSeconds) &&
    (!i || (sample.elapsedSeconds > samples[i - 1].elapsedSeconds && sample.jobCpu100ns >= samples[i - 1].jobCpu100ns)));
  if (row.status === 'measured' && !valid) throw new Error('Incomplete measured window: ' + run.source + ' ' + row.id);
  const first = samples[0];
  const last = samples.at(-1);
  const seconds = valid ? last.elapsedSeconds - first.elapsedSeconds : null;
  const metricFields = ['processes', 'externalHelpers'];
  const totals = Object.fromEntries(metrics.map(metric => [metric, valid ? stats(samples, metric, metricFields) : null]));
  const shared = Object.fromEntries(metrics.map(metric => [metric, valid && samples.some(sample => (sample.sharedAudioEngine || []).length) ?
    stats(samples, metric, ['sharedAudioEngine']) : null]));
  const extraCpu = valid ? sideCpu(samples, 'externalHelpers') : null;
  const cpuMachine = ticks => isNumber(ticks) && seconds > 0 ? ticks / 1e7 / seconds / run.environment.logicalProcessors * 100 : null;
  const cpuSingleCore = ticks => isNumber(ticks) && seconds > 0 ? ticks / 1e7 / seconds * 100 : null;
  const jobTicks = valid ? last.jobCpu100ns - first.jobCpu100ns : null;
  const sharedTicks = valid && samples.some(sample => (sample.sharedAudioEngine || []).length) ? sideCpu(samples, 'sharedAudioEngine') : null;
  const started = row.startup.map(trial => trial.milliseconds);
  const firstLaunchMs = row.startup.length > 0 && isNumber(row.startup[0].milliseconds) ? row.startup[0].milliseconds : null;
  const repeatedLaunches = row.startup.slice(1).map(t => t.milliseconds).filter(isNumber);
  const trayReplies = row.startup.map(t => t.trayReplyMilliseconds).filter(isNumber);
  const visibleMsList = row.startup.map(t => t.visibleMilliseconds).filter(isNumber);
  const visibleViews = row.startup.at(-1)?.visibleViews || (row.startup.at(-1)?.viewTitle ? [row.startup.at(-1).viewTitle] : []);
  const pidCount = valid ? Math.max(...samples.map(sample => sample.jobActive + (sample.externalHelpers || []).length)) : null;
  const inventory = [...new Set(samples.flatMap(sample => [...(sample.processes || []), ...(sample.externalHelpers || [])]
    .map(p => 'Process-' + p.Pid + ' ' + (p.Name ?? '(unavailable)'))))].sort(collator.compare);

  let preClosePwsBytes = null;
  if (Array.isArray(row.evidence?.preClose?.processes) && row.evidence.preClose.processes.length) {
    const vals = row.evidence.preClose.processes.map(p => p.PrivateWorkingSetBytes);
    if (vals.every(isNumber)) preClosePwsBytes = sum(vals);
  }

  const totalTicks = isNumber(jobTicks) && isNumber(extraCpu) ? jobTicks + extraCpu : null;
  return {
    edition: row.edition,
    scenario: row.id,
    round: row.round ?? 1,
    editionOrder: row.editionOrder ?? null,
    status: row.status,
    reason: row.reason,
    samples: samples.length,
    seconds,
    startupMedianMs: started.length && started.every(isNumber) ? median(started) : null,
    startupFirstMs: firstLaunchMs,
    startupRepeatedMedianMs: repeatedLaunches.length ? median(repeatedLaunches) : null,
    trayReplyMedianMs: trayReplies.length ? median(trayReplies) : null,
    visibleMedianMs: visibleMsList.length ? median(visibleMsList) : null,
    visibleViews,
    visibleViewCount: visibleViews.length,
    preClosePwsBytes,
    closeHideMs: isNumber(row.evidence?.closeHideMilliseconds) ? row.evidence.closeHideMilliseconds : null,
    routePolicyMs: row.evidence?.routePolicyMilliseconds ?? null,
    hostBusyPercent: isNumber(row.evidence?.hostBusyPercent) ? row.evidence.hostBusyPercent : null,
    samplingQuality: row.evidence?.samplingQuality ?? null,
    metrics: totals,
    cpuPercent: cpuMachine(totalTicks),
    cpuSingleCorePercent: cpuSingleCore(totalTicks),
    jobCpuPercent: cpuMachine(jobTicks),
    sharedAudioEngine: { metrics: shared, cpuPercent: cpuMachine(sharedTicks), cpuSingleCorePercent: cpuSingleCore(sharedTicks) },
    peakConcurrentProcesses: pidCount,
    jobProcessesCreated: last?.jobProcessesCreated ?? null,
    inventory
  };
}

const summaries = runs.map(run => ({ run, rows: run.scenarios.map(row => describe(run, row)) }));

// Aggregate multi-round rows within a single run for presentation and charts.
function aggregateScenarioRows(rows, edition, scenario) {
  const matched = rows.filter(r => r.edition === edition && r.scenario === scenario && r.status === 'measured');
  if (!matched.length) return null;
  const pwsMeans = matched.map(r => r.metrics.PrivateWorkingSetBytes?.mean).filter(isNumber);
  const pbMeans = matched.map(r => r.metrics.PrivateBytes?.mean).filter(isNumber);
  const wsMeans = matched.map(r => r.metrics.WorkingSetBytes?.mean).filter(isNumber);
  const cpus = matched.map(r => r.cpuPercent).filter(isNumber);
  const startups = matched.map(r => r.startupMedianMs).filter(isNumber);
  const routes = matched.map(r => r.routePolicyMs).filter(isNumber);
  const preCloses = matched.map(r => r.preClosePwsBytes).filter(isNumber);
  return {
    edition,
    scenario,
    rounds: matched.length,
    pwsBytesMean: pwsMeans.length ? median(pwsMeans) : null,
    pwsBytesMin: pwsMeans.length ? Math.min(...pwsMeans) : null,
    pwsBytesMax: pwsMeans.length ? Math.max(...pwsMeans) : null,
    pbBytesMean: pbMeans.length ? median(pbMeans) : null,
    wsBytesMean: wsMeans.length ? median(wsMeans) : null,
    cpuPercent: cpus.length ? median(cpus) : null,
    startupMedianMs: startups.length ? median(startups) : null,
    routePolicyMs: routes.length ? median(routes) : null,
    preClosePwsBytes: preCloses.length ? median(preCloses) : null,
    visibleViews: matched.at(-1).visibleViews,
    rows: matched
  };
}

function vitals(run) {
  const { architecture, logicalProcessors, osVersion, memoryGiBApprox, powerScheme, notes } = run.environment;
  const { seconds, intervalSeconds, warmupSeconds, startupTrials, protocol, rounds, disableDefaultHotkeys } = run.method;
  return JSON.stringify({
    schema: run.schema, protocol: protocol ?? 'legacy-v1',
    architecture, logicalProcessors, osVersion, memoryGiBApprox, powerScheme, notes,
    seconds, intervalSeconds, warmupSeconds, startupTrials, rounds: rounds ?? 1, disableDefaultHotkeys: Boolean(disableDefaultHotkeys)
  });
}

function trayPair(entry) {
  return editions.map(edition => {
    const agg = aggregateScenarioRows(entry.rows, edition, 'tray');
    return agg && isNumber(agg.pwsBytesMean) && isNumber(agg.cpuPercent) ? agg : null;
  });
}

// Prefer latest schema 2 paired run if present; otherwise fall back to latest schema 1 paired run.
const paired = summaries.filter(entry => trayPair(entry).every(Boolean));
const maxSchema = paired.length ? Math.max(...paired.map(e => e.run.schema)) : 1;
const current = paired.filter(e => e.run.schema === maxSchema).at(-1);
if (!current) throw new Error('No completed Full/Lite tray pair is available.');

const pairsByVersion = new Map();
for (const entry of paired) {
  if (vitals(entry.run) === vitals(current.run)) pairsByVersion.set(entry.run.release, entry);
}
const history = [...pairsByVersion.values()].map(entry => ({
  release: entry.run.release,
  schema: entry.run.schema,
  protocol: entry.run.method?.protocol ?? 'release-resource-v1-legacy',
  utcDay: day(entry.run.startedUtc),
  source: entry.run.source,
  editions: Object.fromEntries(trayPair(entry).map(agg => [agg.edition, {
    pwsMiB: round(agg.pwsBytesMean / 1048576, 3),
    cpuPercent: round(agg.cpuPercent, 8),
    rounds: agg.rounds
  }]))
}));

const release = current.run.release;
const published = history.at(-1);
const tray = trayPair(current);
const panelPair = entry => editions.map(edition => {
  const agg = aggregateScenarioRows(entry.rows, edition, 'panel');
  return agg && isNumber(agg.pwsBytesMean) ? agg : null;
});
const panelRun = summaries.findLast(entry => entry.run.release === release &&
  vitals(entry.run) === vitals(current.run) && panelPair(entry).every(Boolean));
const panel = panelRun ? panelPair(panelRun) : null;

// Aggregate audio forwarding latency for an audioRun across its completed trials.
function summarizeAudioRun(run) {
  const completedTrials = (run.trials || []).filter(t => t.ExecutionState === 'Completed');
  const primaryStage = run.schema === 2 ? 'PairedDigitalOnsets' : 'EndToEndLoopback';
  const expectedMethods = run.schema === 2 ? ['OsProxy', 'DirectEndToEnd'] : ['DirectEndToEnd'];

  const aggregateStage = stageName => {
    const seriesList = completedTrials
      .map(t => t.Latency?.Series?.find(s => s.Stage === stageName))
      .filter(Boolean);
    if (!seriesList.length) return null;
    const allSamples = seriesList.flatMap(s => Array.isArray(s.SamplesMs) ? s.SamplesMs : []).filter(isNumber);
    const valid = sum(seriesList.map(s => s.ValidSampleCount || 0));
    const dropped = sum(seriesList.map(s => s.DroppedSampleCount || 0));
    const attempted = sum(seriesList.map(s => s.AttemptedCount || ((s.ValidSampleCount || 0) + (s.DroppedSampleCount || 0))));
    const censored = sum(seriesList.map(s => s.TimeoutCensoredCount || 0));
    const roundP50s = seriesList.map(s => isNumber(s.P50) ? s.P50 : (s.SamplesMs?.length ? median(s.SamplesMs) : null)).filter(isNumber);
    return {
      stage: stageName,
      name: seriesList[0].Name,
      method: seriesList[0].Method,
      rounds: seriesList.length,
      valid,
      dropped,
      attempted,
      censored,
      p50: allSamples.length ? round(percentile(allSamples, 50), 2) : (roundP50s.length ? round(median(roundP50s), 2) : null),
      p90: allSamples.length ? round(percentile(allSamples, 90), 2) : null,
      p95: allSamples.length ? round(percentile(allSamples, 95), 2) : null,
      p99: allSamples.length ? round(percentile(allSamples, 99), 2) : null,
      mean: allSamples.length ? round(mean(allSamples), 2) : null,
      min: allSamples.length ? round(Math.min(...allSamples), 2) : null,
      max: allSamples.length ? round(Math.max(...allSamples), 2) : null,
      stdDev: allSamples.length >= 2 ? round(stddev(allSamples), 2) : null,
      roundP50s: roundP50s.map(v => round(v, 2)),
      censoredP95Exceeded: seriesList.some(s => Boolean(s.CensoredP95Exceeded)),
      censoredP99Exceeded: seriesList.some(s => Boolean(s.CensoredP99Exceeded))
    };
  };

  const primary = aggregateStage(primaryStage);
  const validPrimary = primary && expectedMethods.includes(primary.method) &&
    primary.valid >= (run.schema === 2 ? 20 : 6) && primary.valid >= primary.dropped && !primary.censoredP95Exceeded;

  return {
    release: run.release,
    edition: run.edition,
    schema: run.schema,
    protocol: run.protocol?.Revision ?? (run.schema === 2 ? 'benchmarklab-2.2-calibrated-v4' : 'benchmarklab-2.0-unified-v1'),
    startedUtc: run.startedUtc,
    runOrder: run.runOrder,
    source: run.source,
    runner: run.runner,
    rounds: run.rounds ?? completedTrials.length,
    pulsesPerPhase: run.pulsesPerPhase,
    validPrimary,
    primary,
    stage1To2: aggregateStage('Stage1To2'),
    stage1To8: aggregateStage('Stage1To8'),
    syncSkewAbs: aggregateStage('SyncSkew'),
    syncSkewSigned: aggregateStage('SyncSkewSigned'),
    startupToFirstAudio: aggregateStage('StartupToFirstAudio'),
    controlSetup: aggregateStage('ControlSetup')
  };
}

const audioSummaries = audioRuns.map(summarizeAudioRun);
const releaseAudio = audioSummaries.filter(a => a.release === release && a.validPrimary);
const bestAudioSchema = releaseAudio.length ? Math.max(...releaseAudio.map(a => a.schema)) : 0;
const forwarding = editions.map(edition =>
  releaseAudio.filter(a => a.schema === bestAudioSchema && a.edition === edition).at(-1) || null
);

const routePair = entry => editions.map(edition => {
  const agg = aggregateScenarioRows(entry.rows, edition, 'native-route');
  return agg && isNumber(agg.routePolicyMs) ? agg : null;
});
const routing = summaries.findLast(entry => entry.run.release === release && entry.run.schema === current.run.schema && routePair(entry).every(Boolean))
  || summaries.findLast(entry => entry.run.release === release && routePair(entry).every(Boolean));

const presentation = {
  release,
  schema: current.run.schema,
  protocol: current.run.method?.protocol ?? 'release-resource-v1-legacy',
  date: published.utcDay,
  architecture: current.run.environment.architecture,
  memory: tray.map(agg => mib(agg.pwsBytesMean) + ' MiB'),
  memoryMb: tray.map(agg => value(agg.pwsBytesMean / 1000000, 0) + ' MB'),
  panelMemoryMb: panel ? panel.map(agg => value(agg.pwsBytesMean / 1000000, 0) + ' MB') : null,
  panelVisibleViews: panel ? panel.map(agg => agg.visibleViews) : null,
  cpu: tray.map(agg => percent(agg.cpuPercent)),
  startup: tray.map(agg => value(agg.startupMedianMs, 0) + ' ms'),
  loopback: forwarding.every(Boolean) ? forwarding.map(a => value(a.primary.p50, 0) + ' ms') : null,
  loopbackExactMs: forwarding.every(Boolean) ? forwarding.map(a => a.primary.p50) : null,
  loopbackP95Ms: forwarding.every(Boolean) ? forwarding.map(a => a.primary.p95) : null,
  loopbackProtocol: forwarding.every(Boolean) ? forwarding[0].protocol : null,
  loopbackBoundary: forwarding.every(Boolean)
    ? (bestAudioSchema === 2 ? 'Digital WASAPI loopback onset (Stage 2->8, excludes physical DAC/speaker/air)' : 'Legacy digital WASAPI loopback (schema 1)')
    : null,
  syncSkewAbsMs: forwarding.every(a => a?.syncSkewAbs?.p50 != null) ? forwarding.map(a => a.syncSkewAbs.p50) : null,
  routePolicy: routing ? routePair(routing).map(agg => value(agg.routePolicyMs, 0) + ' ms') : null
};

const outputs = new Map();
outputs.set('latest.json', JSON.stringify(presentation, null, 2) + '\n');
outputs.set('history.json', JSON.stringify(history, null, 2) + '\n');
outputs.set('summary.json', JSON.stringify({
  schemaVersion: 2,
  latest: presentation,
  resourceRuns: summaries.map(({ run, rows }) => ({
    release: run.release, schema: run.schema, protocol: run.method?.protocol ?? 'release-resource-v1-legacy',
    source: run.source, startedUtc: run.startedUtc, runOrder: run.runOrder, privacyVersion: run.privacyVersion,
    complete: run.complete, method: run.method, environment: run.environment, assets: run.assets, scenarios: rows
  })),
  audioRuns: audioSummaries
}, null, 2) + '\n');

function tableEntry(run, row) {
  const metric = (key, convert) => {
    const stat = row.metrics[key];
    return stat && isNumber(stat.mean) ? convert(stat.mean) + ' / ' + convert(stat.max) : '—';
  };
  const delta = key => {
    const stat = row.metrics[key];
    return stat && isNumber(stat.first) && isNumber(stat.last) ? stat.last - stat.first : null;
  };
  const changes = row.scenario === 'soak' ? [delta('PrivateWorkingSetBytes'), delta('PrivateBytes')].map(number =>
    isNumber(number) ? (number >= 0 ? '+' : '') + mib(number) : '—').join(' / ') +
    ' MiB · Δ threads ' + value(delta('Threads'), 0) + ' · Δ handles ' + value(delta('Handles'), 0) : '';
  const closeNote = isNumber(row.preClosePwsBytes) && isNumber(row.metrics.PrivateWorkingSetBytes?.mean)
    ? 'Pre-close ' + mib(row.preClosePwsBytes) + ' MiB → post-close ' + mib(row.metrics.PrivateWorkingSetBytes.mean) + ' MiB' +
      (isNumber(row.closeHideMs) ? ' (hide ' + value(row.closeHideMs, 1) + ' ms).' : '.')
    : '';
  const viewNote = row.visibleViewCount > 1 ? 'Views: ' + row.visibleViews.join(' + ') + '.' : '';
  const roundLabel = run.schema === 2 && (run.method?.rounds ?? 1) > 1 ? ` (R${row.round})` : '';
  const columns = [
    row.edition + roundLabel,
    row.scenario,
    row.status,
    row.samples ? value(row.seconds) + ' s / ' + row.samples : '—',
    metric('PrivateWorkingSetBytes', mib),
    metric('PrivateBytes', mib),
    percent(row.cpuPercent),
    value(row.startupMedianMs, 0),
    metric('Threads', value),
    metric('Handles', value),
    row.peakConcurrentProcesses ?? '—',
    [publicText(row.reason), isNumber(row.routePolicyMs) ? 'Policy readback ' + value(row.routePolicyMs, 1) + ' ms.' : '', viewNote, closeNote, changes]
      .filter(Boolean).join(' ')
  ];
  return '| ' + columns.join(' | ') + ' |';
}

const report = [
  '<!-- Generated by docs/performance/render.cjs. -->',
  '# SonicRoute release comparisons', '',
  '[Protocol and reproduction](../README.md) · [Machine-readable summary](summary.json) · [Comparable tray history](history.json)', '',
  'CPU is the mean share of total host CPU capacity (all logical processors = 100%). Memory, threads and handles show time-weighted mean / sampled maximum. File and memory units are MiB. Startup is milliseconds from launch to the tray reply and, for UI runs, the visible window. **Legacy Schema 1 records are preserved for auditability and are NOT directly comparable to Calibrated Schema 2 records** due to measurement boundary, warmup, chirp correlation, and sequential-isolation changes.', ''
];

report.push('## Digital audio loopback', '',
  'Arrival at a Windows render endpoint (WASAPI loopback) is the digital measurement boundary; physical DAC, speaker, Bluetooth radio, and acoustic delays are excluded. Legacy Schema 1 (`benchmarklab-2.0-unified-v1`) and Calibrated Schema 2 (`benchmarklab-2.2-calibrated-v4`) runs are explicitly separated and must not be merged into a single trend.', '');

if (!audioRuns.length) report.push('No digital loopback run is available.', '');
for (const run of [...audioRuns].reverse()) {
  const badge = run.schema === 2
    ? 'Calibrated Protocol v2 (`' + (run.protocol?.Revision || 'benchmarklab-2.2-calibrated-v4') + '`)'
    : 'Legacy Protocol v1 (`' + (run.protocol?.Revision || 'benchmarklab-2.0-unified-v1') + '` — historical, not directly comparable to v2)';
  report.push('### ' + run.release + ' · ' + run.edition + ' · ' + day(run.startedUtc) + ' · ' + badge, '',
    '[Pulse samples, status and endpoint evidence](' + run.source + ')' +
    (run.rounds ? ' · Rounds: ' + run.rounds + ' · Pulses/phase: ' + run.pulsesPerPhase : ''), '');
  if (!run.trials.length) report.push(publicText(run.reason), '');
  for (const trial of run.trials) {
    const roundPrefix = trial.Round ? `Round ${trial.Round}` + (Array.isArray(trial.EditionOrder) ? ` (${trial.EditionOrder.join(' → ')})` : '') + ' · ' : '';
    report.push(roundPrefix + publicText(trial.ExecutionState) + (trial.ErrorMessage ? ' · ' + publicText(trial.ErrorMessage) : ''), '');
    if (trial.Latency?.Series?.length) {
      if (run.schema === 2) {
        report.push('| Measurement | Stage | P50 ms | P90 ms | P95 ms | P99 ms | Mean ms | SD ms | Jitter ms | Valid / Attempted | Censored | Dropped |',
          '| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |',
          ...trial.Latency.Series.map(series => '| ' + [
            publicText(series.Name),
            publicText(series.Stage),
            isNumber(series.P50) ? value(series.P50, 2) : (series.SamplesMs?.length ? value(median(series.SamplesMs), 2) : '—'),
            isNumber(series.P90) ? value(series.P90, 2) : '—',
            isNumber(series.P95) ? (series.CensoredP95Exceeded ? '>' + value(series.ObservationWindowMs, 0) : value(series.P95, 2)) : '—',
            isNumber(series.P99) ? (series.CensoredP99Exceeded ? '>' + value(series.ObservationWindowMs, 0) : value(series.P99, 2)) : '—',
            isNumber(series.Mean) ? value(series.Mean, 2) : '—',
            isNumber(series.StdDev) ? value(series.StdDev, 2) : '—',
            series.JitterAvailable === false ? 'N/A' : (isNumber(series.JitterMs) ? value(series.JitterMs, 2) : '—'),
            series.ValidSampleCount + ' / ' + (series.AttemptedCount ?? (series.ValidSampleCount + series.DroppedSampleCount)),
            series.TimeoutCensoredCount ?? 0,
            series.DroppedSampleCount
          ].join(' | ') + ' |'), '');
      } else {
        report.push('| Measurement | Median ms | Valid | Dropped |',
          '| --- | --- | --- | --- |',
          ...trial.Latency.Series.map(series => '| ' + [
            publicText(series.Name),
            series.SamplesMs?.length ? value(median(series.SamplesMs), 1) : '—',
            series.ValidSampleCount,
            series.DroppedSampleCount
          ].join(' | ') + ' |'), '');
      }
    }
  }
}

for (const { run, rows } of [...summaries].reverse()) {
  const schemaBadge = run.schema === 2
    ? 'Protocol v2 (`' + (run.method?.protocol || 'release-resource-v2') + '`)'
    : 'Legacy Protocol v1 (historical)';
  report.push('## ' + run.release + ' · ' + day(run.startedUtc) + ' · ' + run.file.replace(/\.json$/, '') + ' · ' + schemaBadge, '',
    '[Raw run](' + run.source + ') · [Official release](' + run.releaseUrl + ')', '',
    ...(!run.complete ? ['This run was stopped after the following observations were recorded. Its remaining scenarios are absent from this file.', ''] : []),
    publicText(run.environment.os) + ' ' + run.environment.osVersion + ' · ' + run.environment.architecture + ' · ' +
      run.environment.logicalProcessors + ' logical CPUs · ' +
      '~' + run.environment.memoryGiBApprox + ' GiB RAM · Power: ' + publicText(run.environment.powerScheme), '',
    ...(run.environment.notes ? [publicText(run.environment.notes), ''] : []),
    ...Object.entries(run.assets).map(([edition, asset]) => '- ' + edition + ' · ' + asset.bytes.toLocaleString('en-US') +
      ' bytes (' + mib(asset.bytes) + ' MiB) · [release asset](' + asset.url + ') · SHA-256 `' + asset.sha256 + '`'), '',
    '| Edition | Workload | Status | Window / samples | Private WS MiB | Private Bytes MiB | CPU | Startup ms | Threads | Handles | Peak app processes | Notes |',
    '| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |',
    ...rows.map(row => tableEntry(run, row)), '');
  if (rows.some(row => row.samples > 0)) {
    report.push('### Shared Windows audio engine', '',
      '| Edition | Workload | Private WS MiB | Private Bytes MiB | CPU | Threads | Handles |',
      '| --- | --- | --- | --- | --- | --- | --- |',
      ...rows.filter(row => row.samples > 0).map(row => {
        const { metrics: m, cpuPercent } = row.sharedAudioEngine;
        const roundLabel = run.schema === 2 && (run.method?.rounds ?? 1) > 1 ? ` (R${row.round})` : '';
        return '| ' + [row.edition + roundLabel, row.scenario, mib(m.PrivateWorkingSetBytes?.mean),
          mib(m.PrivateBytes?.mean), percent(cpuPercent), value(m.Threads?.mean), value(m.Handles?.mean)].join(' | ') + ' |';
      }), '');
  }
}
outputs.set('comparison.md', report.join('\n'));

const escape = text => String(text).replace(/[<>&"']/g, ch => ({ '<': '&lt;', '>': '&gt;', '&': '&amp;', '"': '&quot;', "'": '&apos;' })[ch]);

function trend() {
  const panels = [['pwsMiB', 'Private working set (MiB)'], ['cpuPercent', 'Total host CPU capacity (%)']];
  const colors = ['#1565ab', '#a04017'];
  const left = 68, right = 704, height = 113;
  const x = i => history.length === 1 ? (left + right) / 2 : left + (right - left) * i / (history.length - 1);
  const svg = [
    '<svg xmlns="http://www.w3.org/2000/svg" width="760" height="395" viewBox="0 0 760 395" role="img">',
    '<title>SonicRoute comparable release tray history</title>',
    '<rect width="760" height="395" rx="10" fill="#fff"/>',
    '<g font-family="system-ui,sans-serif" fill="#172b3f">',
    '<text x="24" y="32" font-size="19" font-weight="600">SonicRoute tray history</text>',
    '<text x="24" y="53" font-size="12">' +
      escape((history.length === 1 ? 'One release measured under ' : 'Latest completed tray pair per release under ') + (published.protocol || 'this protocol')) +
    '</text>',
    ...editions.map((edition, index) => '<text x="' + (570 + index * 80) + '" y="34" font-size="14" fill="' + colors[index] + '">● ' + edition + '</text>')
  ];
  panels.forEach(([metric, label], index) => {
    const top = 87 + index * 151;
    const rawMax = Math.max(...history.flatMap(point => editions.map(edition => point.editions[edition][metric])));
    const max = metric === 'pwsMiB' ? Math.max(10, rawMax * 1.15) : Math.max(0.1, rawMax * 1.25);
    const y = number => top + height - height * number / max;
    svg.push('<text x="24" y="' + (top - 6) + '" font-size="13">' + label + '</text>');
    for (const tick of [0, max / 2, max]) {
      svg.push('<path d="M' + left + ' ' + y(tick) + 'H' + right + '" stroke="#d5dee8"/>',
        '<text x="' + (left - 6) + '" y="' + (y(tick) + 4) + '" font-size="10" text-anchor="end">' +
        (metric === 'pwsMiB' ? value(tick, 0) : value(tick, 2) + '%') + '</text>');
    }
    editions.forEach((edition, i) => {
      const points = history.map((entry, n) => ({ x: x(n), y: y(entry.editions[edition][metric]), entry }));
      if (points.length > 1) svg.push('<polyline fill="none" stroke="' + colors[i] + '" stroke-width="2" points="' +
        points.map(point => point.x + ',' + point.y).join(' ') + '"/>');
      for (const point of points) {
        const overlap = Math.abs(point.entry.editions.Full[metric] - point.entry.editions.Lite[metric]) < (metric === 'pwsMiB' ? 0.5 : 0.002);
        const radius = overlap && i === 0 ? 6 : 3.5;
        svg.push('<circle cx="' + point.x + '" cy="' + point.y + '" r="' + radius + '" fill="' + colors[i] +
          '"><title>' + escape(point.entry.release + ' ' + edition + ' · ' + point.entry.editions[edition][metric]) + '</title></circle>');
      }
    });
  });
  for (const [index, point] of history.entries()) {
    const stride = Math.max(1, Math.ceil(history.length / 12));
    if (index === history.length - 1 || (index % stride === 0 && index <= history.length - 1 - stride)) {
      svg.push('<text x="' + x(index) + '" y="373" font-size="11" text-anchor="middle">' + escape(point.release) + '</text>');
    }
  }
  return svg.concat('</g>', '</svg>', '').join('\n');
}
outputs.set('tray-history.svg', trend());

// Generate latency comparison chart if paired audio runs exist for current release.
if (forwarding.every(Boolean)) {
  const colors = { Full: '#1565ab', Lite: '#a04017' };
  const rows = [
    { label: 'Single Forwarding P50 (Stage 2→8)', full: forwarding[0].primary?.p50, lite: forwarding[1].primary?.p50 },
    { label: 'Single Forwarding P95 (Stage 2→8)', full: forwarding[0].primary?.p95, lite: forwarding[1].primary?.p95 },
    { label: 'Submit to Sink P50 (Stage 1→8)', full: forwarding[0].stage1To8?.p50, lite: forwarding[1].stage1To8?.p50 },
    { label: 'Source Mix Inherent P50 (Stage 1→2)', full: forwarding[0].stage1To2?.p50, lite: forwarding[1].stage1To2?.p50 },
    { label: 'Dual-Sink Abs Skew P50', full: forwarding[0].syncSkewAbs?.p50, lite: forwarding[1].syncSkewAbs?.p50 }
  ].filter(r => isNumber(r.full) || isNumber(r.lite));

  if (rows.length) {
    const maxVal = Math.max(10, ...rows.flatMap(r => [r.full || 0, r.lite || 0])) * 1.18;
    const h = 105 + rows.length * 54;
    const left = 250, right = 700, barW = right - left;
    const svg = [
      `<svg xmlns="http://www.w3.org/2000/svg" width="760" height="${h}" viewBox="0 0 760 ${h}" role="img">`,
      `<title>SonicRoute ${escape(release)} digital audio forwarding latency</title>`,
      `<rect width="760" height="${h}" rx="10" fill="#fff"/>`,
      '<g font-family="system-ui,sans-serif" fill="#172b3f">',
      `<text x="24" y="32" font-size="18" font-weight="600">SonicRoute ${escape(release)} digital audio latency (ms)</text>`,
      `<text x="24" y="52" font-size="11.5" fill="#4a6078">${escape(presentation.loopbackProtocol || '')} · WASAPI digital boundary only (excludes physical playout)</text>`,
      `<text x="570" y="32" font-size="13" fill="${colors.Full}">● Full</text>`,
      `<text x="640" y="32" font-size="13" fill="${colors.Lite}">● Lite</text>`
    ];
    rows.forEach((r, idx) => {
      const y0 = 76 + idx * 54;
      svg.push(`<text x="${left - 12}" y="${y0 + 22}" font-size="12" text-anchor="end">${escape(r.label)}</text>`);
      if (isNumber(r.full)) {
        const w = Math.max(2, (r.full / maxVal) * barW);
        svg.push(`<rect x="${left}" y="${y0 + 4}" width="${w.toFixed(1)}" height="14" rx="3" fill="${colors.Full}"/>`);
        svg.push(`<text x="${(left + w + 6).toFixed(1)}" y="${y0 + 15}" font-size="11">${r.full.toFixed(1)} ms</text>`);
      }
      if (isNumber(r.lite)) {
        const w = Math.max(2, (r.lite / maxVal) * barW);
        svg.push(`<rect x="${left}" y="${y0 + 22}" width="${w.toFixed(1)}" height="14" rx="3" fill="${colors.Lite}"/>`);
        svg.push(`<text x="${(left + w + 6).toFixed(1)}" y="${y0 + 33}" font-size="11">${r.lite.toFixed(1)} ms</text>`);
      }
    });
    outputs.set('latency-comparison.svg', svg.concat('</g>', '</svg>', '').join('\n'));
  }
}

// Generate memory comparison chart across measured scenarios for current run.
{
  const memScenarios = ['tray', 'main', 'main-close', 'panel', 'panel-close', 'native-route', 'multi-output'];
  const colors = { Full: '#1565ab', Lite: '#a04017' };
  const rows = memScenarios.map(sc => ({
    label: sc,
    full: aggregateScenarioRows(current.rows, 'Full', sc)?.pwsBytesMean / 1048576,
    lite: aggregateScenarioRows(current.rows, 'Lite', sc)?.pwsBytesMean / 1048576
  })).filter(r => isNumber(r.full) || isNumber(r.lite));

  if (rows.length) {
    const maxVal = Math.max(20, ...rows.flatMap(r => [isNumber(r.full) ? r.full : 0, isNumber(r.lite) ? r.lite : 0])) * 1.18;
    const h = 100 + rows.length * 46;
    const left = 135, right = 695, barW = right - left;
    const svg = [
      `<svg xmlns="http://www.w3.org/2000/svg" width="760" height="${h}" viewBox="0 0 760 ${h}" role="img">`,
      `<title>SonicRoute ${escape(release)} Private Working Set by workload</title>`,
      `<rect width="760" height="${h}" rx="10" fill="#fff"/>`,
      '<g font-family="system-ui,sans-serif" fill="#172b3f">',
      `<text x="24" y="32" font-size="18" font-weight="600">SonicRoute ${escape(release)} Private Working Set (MiB)</text>`,
      `<text x="24" y="52" font-size="11.5" fill="#4a6078">Time-weighted mean Private Working Set across workloads (${escape(published.protocol)})</text>`,
      `<text x="570" y="32" font-size="13" fill="${colors.Full}">● Full</text>`,
      `<text x="640" y="32" font-size="13" fill="${colors.Lite}">● Lite</text>`
    ];
    rows.forEach((r, idx) => {
      const y0 = 74 + idx * 46;
      svg.push(`<text x="${left - 12}" y="${y0 + 20}" font-size="12" text-anchor="end">${escape(r.label)}</text>`);
      if (isNumber(r.full)) {
        const w = Math.max(2, (r.full / maxVal) * barW);
        svg.push(`<rect x="${left}" y="${y0 + 3}" width="${w.toFixed(1)}" height="13" rx="3" fill="${colors.Full}"/>`);
        svg.push(`<text x="${(left + w + 6).toFixed(1)}" y="${y0 + 13}" font-size="11">${r.full.toFixed(1)} MiB</text>`);
      }
      if (isNumber(r.lite)) {
        const w = Math.max(2, (r.lite / maxVal) * barW);
        svg.push(`<rect x="${left}" y="${y0 + 19}" width="${w.toFixed(1)}" height="13" rx="3" fill="${colors.Lite}"/>`);
        svg.push(`<text x="${(left + w + 6).toFixed(1)}" y="${y0 + 29}" font-size="11">${r.lite.toFixed(1)} MiB</text>`);
      }
    });
    outputs.set('memory-comparison.svg', svg.concat('</g>', '</svg>', '').join('\n'));
  }
}

if (!check) fs.mkdirSync(output, { recursive: true });
for (const [file, contents] of outputs) {
  const destination = path.join(output, file);
  if (!check) fs.writeFileSync(destination, contents);
  else if (!fs.existsSync(destination) || fs.readFileSync(destination, 'utf8').replaceAll('\r\n', '\n') !== contents) {
    throw new Error('Stale performance output: ' + file);
  }
}
