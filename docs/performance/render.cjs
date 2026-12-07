#!/usr/bin/env node
const fs = require('node:fs');
const path = require('node:path');
const { verify } = require('./anonymize.cjs');

const output = path.join(__dirname, 'generated');
const results = path.join(__dirname, 'results');
const check = process.argv[2] === '--check';
if (process.argv.length !== (check ? 3 : 2)) throw new Error('Usage: node docs/performance/render.cjs [--check]');
const collator = new Intl.Collator('en', { numeric: true });
const editions = ['Full', 'Lite'];
const scenarios = ['tray', 'main', 'panel', 'native-route', 'multi-output', 'device-link', 'casting', 'soak'];
const statuses = ['measured', 'not-run', 'unsupported', 'inconclusive', 'failed'];
const metrics = ['PrivateWorkingSetBytes', 'PrivateBytes', 'Threads', 'Handles'];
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
const publicText = message => String(message ?? '').replaceAll('|', '\\|').replace(/[\r\n]+/g, ' ');
const day = utc => new Date(utc).toISOString().slice(0, 10);

function readRun(tag, file) {
  const local = path.join(results, tag, file);
  const run = JSON.parse(fs.readFileSync(local, 'utf8'));
  if (run.schema !== 1 || run.release !== tag || !Array.isArray(run.scenarios) ||
      !isNumber(run.environment?.logicalProcessors) || run.environment.logicalProcessors < 1) {
    throw new Error('Invalid run: ' + local);
  }
  verify(run);
  const seen = new Set();
  run.scenarios.forEach(row => {
    const key = row.id + ':' + row.edition;
    if (!scenarios.includes(row.id) || !editions.includes(row.edition) || !statuses.includes(row.status) ||
        !run.assets[row.edition] || seen.has(key) ||
        !Array.isArray(row.samples) || !Array.isArray(row.startup)) throw new Error('Invalid scenario in ' + local + ': ' + key);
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
runs.sort((a, b) => collator.compare(a.release, b.release) || a.startedUtc.localeCompare(b.startedUtc) || a.runOrder - b.runOrder);
const audioRuns = versionDirs.flatMap(tag => fs.readdirSync(path.join(results, tag))
  .filter(file => /^latency-.+\.json$/.test(file))
  .map(file => {
    const data = JSON.parse(fs.readFileSync(path.join(results, tag, file), 'utf8'));
    verify(data);
    if (data.schema !== 1 || data.release !== tag || !editions.includes(data.edition) ||
        !Array.isArray(data.trials) ||
        !runs.some(run => run.release === tag && run.assets[data.edition]?.sha256 === data.asset.sha256)) {
      throw new Error('Invalid latency evidence: ' + tag + '/' + file);
    }
    return { ...data, source: '../results/' + tag + '/' + file };
  }));
audioRuns.sort((a, b) => collator.compare(a.release, b.release) || a.startedUtc.localeCompare(b.startedUtc) || a.runOrder - b.runOrder);

function processTotals(sample, metric, field) {
  const processes = sample[field];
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
  return { mean: complete ? integral / elapsed : null, min: Math.min(...valid), max: Math.max(...valid),
    first: values[0], last: values.at(-1), validSamples: valid.length };
}

function sideCpu(samples, field) {
  const first = samples[0][field];
  const last = samples.at(-1)[field];
  const key = process => process.Pid + ':' + process.ProcessInstance;
  const expected = new Map(first.map(process => [key(process), process.Cpu100ns]));
  if (samples.some(sample => sample[field].length !== expected.size ||
      sample[field].some(process => !isNumber(process.Cpu100ns) || !isNumber(process.ProcessInstance) || !expected.has(key(process))))) return null;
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
  const shared = Object.fromEntries(metrics.map(metric => [metric, valid && samples.some(sample => sample.sharedAudioEngine.length) ?
    stats(samples, metric, ['sharedAudioEngine']) : null]));
  const extraCpu = valid ? sideCpu(samples, 'externalHelpers') : null;
  const cpu = ticks => isNumber(ticks) && seconds > 0 ? ticks / 1e7 / seconds / run.environment.logicalProcessors * 100 : null;
  const jobTicks = valid ? last.jobCpu100ns - first.jobCpu100ns : null;
  const sharedTicks = valid && samples.some(sample => sample.sharedAudioEngine.length) ? sideCpu(samples, 'sharedAudioEngine') : null;
  const started = row.startup.map(trial => trial.milliseconds);
  const pidCount = valid ? Math.max(...samples.map(sample => sample.jobActive + sample.externalHelpers.length)) : null;
  const inventory = [...new Set(samples.flatMap(sample => [...sample.processes, ...sample.externalHelpers]
    .map(p => 'Process-' + p.Pid + ' ' + (p.Name ?? '(unavailable)'))))].sort(collator.compare);
  return { edition: row.edition, scenario: row.id, status: row.status, reason: row.reason, samples: samples.length,
    seconds, startupMedianMs: started.length && started.every(isNumber) ? median(started) : null,
    routePolicyMs: row.evidence.routePolicyMilliseconds ?? null,
    metrics: totals, cpuPercent: isNumber(jobTicks) && isNumber(extraCpu) ? cpu(jobTicks + extraCpu) : null,
    jobCpuPercent: cpu(jobTicks), sharedAudioEngine: { metrics: shared, cpuPercent: cpu(sharedTicks) },
    peakConcurrentProcesses: pidCount, jobProcessesCreated: last?.jobProcessesCreated ?? null, inventory };
}

const summaries = runs.map(run => ({ run, rows: run.scenarios.map(row => describe(run, row)) }));

function vitals(run) {
  const { architecture, logicalProcessors, osVersion, memoryGiBApprox, powerScheme, notes } = run.environment;
  const { seconds, intervalSeconds, warmupSeconds, startupTrials } = run.method;
  return JSON.stringify({ schema: run.schema, architecture, logicalProcessors, osVersion, memoryGiBApprox, powerScheme,
    notes, seconds, intervalSeconds, warmupSeconds, startupTrials });
}

function trayPair(entry) {
  return editions.map(edition => entry.rows.find(row => row.edition === edition && row.scenario === 'tray' &&
    row.status === 'measured' && isNumber(row.metrics.PrivateWorkingSetBytes?.mean) && isNumber(row.cpuPercent)));
}

const paired = summaries.filter(entry => trayPair(entry).every(Boolean));
const current = paired.at(-1);
if (!current) throw new Error('No completed Full/Lite tray pair is available.');
const pairsByVersion = new Map();
for (const entry of paired) {
  if (vitals(entry.run) === vitals(current.run)) pairsByVersion.set(entry.run.release, entry);
}
const history = [...pairsByVersion.values()].map(entry => ({
  release: entry.run.release, utcDay: day(entry.run.startedUtc), source: entry.run.source,
  editions: Object.fromEntries(trayPair(entry).map(row => [row.edition, {
    pwsMiB: round(row.metrics.PrivateWorkingSetBytes.mean / 1048576, 3), cpuPercent: round(row.cpuPercent, 8)
  }]))
}));

const release = current.run.release;
const published = history.at(-1);
const tray = trayPair(current);
const panelPair = entry => editions.map(edition => entry.rows.find(row => row.edition === edition &&
  row.scenario === 'panel' && row.status === 'measured' && isNumber(row.metrics.PrivateWorkingSetBytes?.mean)));
const panelRun = summaries.findLast(entry => entry.run.release === release &&
  vitals(entry.run) === vitals(current.run) && panelPair(entry).every(Boolean));
const panel = panelRun ? panelPair(panelRun) : null;
const forwarding = editions.map(edition => audioRuns.findLast(run => run.release === release &&
  run.edition === edition)?.trials.find(trial => trial.ExecutionState === 'Completed')?.Latency?.Series.find(series =>
    series.Stage === 'EndToEndLoopback' && series.Method === 'DirectEndToEnd' &&
    series.ValidSampleCount >= 6 && series.ValidSampleCount >= series.DroppedSampleCount));
const routePair = entry => editions.map(edition => entry.rows.find(row => row.edition === edition &&
  row.scenario === 'native-route' && row.status === 'measured' && isNumber(row.routePolicyMs)));
const routing = summaries.findLast(entry => entry.run.release === release && routePair(entry).every(Boolean));
const presentation = {
  release, date: published.utcDay, architecture: current.run.environment.architecture,
  memory: tray.map(row => mib(row.metrics.PrivateWorkingSetBytes.mean) + ' MiB'),
  memoryMb: tray.map(row => value(row.metrics.PrivateWorkingSetBytes.mean / 1000000, 0) + ' MB'),
  panelMemoryMb: panel ? panel.map(row => value(row.metrics.PrivateWorkingSetBytes.mean / 1000000, 0) + ' MB') : null,
  cpu: tray.map(row => percent(row.cpuPercent)),
  startup: tray.map(row => value(row.startupMedianMs, 0) + ' ms'),
  loopback: forwarding.every(Boolean) ? forwarding.map(series => value(median(series.SamplesMs), 0) + ' ms') : null,
  routePolicy: routing ? routePair(routing).map(row => value(row.routePolicyMs, 0) + ' ms') : null,
};
const outputs = new Map();
outputs.set('latest.json', JSON.stringify(presentation, null, 2) + '\n');
outputs.set('history.json', JSON.stringify(history, null, 2) + '\n');
outputs.set('summary.json', JSON.stringify(summaries.map(({ run, rows }) => ({
  release: run.release, source: run.source, startedUtc: run.startedUtc, runOrder: run.runOrder, privacyVersion: run.privacyVersion, complete: run.complete,
  method: run.method, environment: run.environment, assets: run.assets, scenarios: rows
})), null, 2) + '\n');

function tableEntry(run, row) {
  const metric = (key, convert) => {
    const stat = row.metrics[key];
    return stat && isNumber(stat.mean) ? convert(stat.mean) + ' / ' + convert(stat.max) : '—';
  };
  const delta = key => {
    const stat = row.metrics[key];
    return stat && isNumber(stat.first) && isNumber(stat.last) ? stat.last - stat.first : null;
  };
  const changes = row.scenario === 'soak' ? [delta(metrics[0]), delta(metrics[1])].map(number =>
    isNumber(number) ? (number >= 0 ? '+' : '') + mib(number) : '—').join(' / ') +
    ' MiB · Δ threads ' + value(delta('Threads'), 0) + ' · Δ handles ' + value(delta('Handles'), 0) : '';
  const columns = [row.edition, row.scenario, row.status, row.samples ? value(row.seconds) + ' s / ' + row.samples : '—',
    metric(metrics[0], mib), metric(metrics[1], mib), percent(row.cpuPercent), value(row.startupMedianMs, 0),
    metric('Threads', value), metric('Handles', value), row.peakConcurrentProcesses ?? '—',
    [publicText(row.reason), isNumber(row.routePolicyMs) ? 'Policy readback ' + value(row.routePolicyMs, 1) + ' ms.' : '', changes]
      .filter(Boolean).join(' ')];
  return '| ' + columns.join(' | ') + ' |';
}

const report = ['<!-- Generated by docs/performance/render.cjs. -->', '# SonicRoute release comparisons', '',
  '[Protocol and reproduction](../README.md) · [Machine-readable summary](summary.json) · [Comparable tray history](history.json)', '',
  'CPU is the mean share of total host CPU capacity. Memory, threads and handles show time-weighted mean / sampled maximum. File and memory units are MiB. Startup is milliseconds from launch to the tray reply and, for UI runs, the visible window. Each run lists every attempted scenario, including partial samples. Readings with gaps have no mean.', ''];
report.push('## Digital audio loopback', '',
  'The table includes each recorded latency series and all missed detections reported by the capture tool. Arrival at a Windows render endpoint is the digital measurement boundary.', '');
if (!audioRuns.length) report.push('No digital loopback run is available.', '');
for (const run of [...audioRuns].reverse()) {
  report.push('### ' + run.release + ' · ' + run.edition + ' · ' + day(run.startedUtc), '', '[Pulse samples, status and endpoint evidence](' + run.source + ')', '');
  if (!run.trials.length) report.push(publicText(run.reason), '');
  for (const trial of run.trials) {
    report.push(publicText(trial.ExecutionState) + (trial.ErrorMessage ? ' · ' + publicText(trial.ErrorMessage) : ''), '');
    if (trial.Latency?.Series.length) {
      report.push('| Measurement | Median ms | Valid | Dropped |',
        '| --- | --- | --- | --- |',
        ...trial.Latency.Series.map(series => '| ' + [publicText(series.Name),
          series.SamplesMs.length ? value(median(series.SamplesMs), 1) : '—',
          series.ValidSampleCount, series.DroppedSampleCount].join(' | ') + ' |'), '');
    }
  }
}
for (const { run, rows } of [...summaries].reverse()) {
  report.push('## ' + run.release + ' · ' + day(run.startedUtc) + ' · ' + run.file.replace(/\.json$/, ''), '',
    '[Raw run](' + run.source + ') · [Official release](' + run.releaseUrl + ')', '',
    ...(!run.complete ? ['This run was stopped after the following observations were recorded. Its remaining scenarios are absent from this file.', ''] : []),
    publicText(run.environment.os) + ' ' + run.environment.osVersion + ' · ' + run.environment.architecture + ' · ' +
      run.environment.logicalProcessors + ' logical CPUs · ' +
      '~' + run.environment.memoryGiBApprox + ' GiB RAM', '',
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
        const { metrics, cpuPercent } = row.sharedAudioEngine;
        return '| ' + [row.edition, row.scenario, mib(metrics.PrivateWorkingSetBytes?.mean),
          mib(metrics.PrivateBytes?.mean), percent(cpuPercent), value(metrics.Threads?.mean), value(metrics.Handles?.mean)].join(' | ') + ' |';
      }), '');
  }
}
outputs.set('comparison.md', report.join('\n'));

const escape = text => String(text).replace(/[<>&"']/g, ch => ({ '<':'&lt;', '>':'&gt;', '&':'&amp;', '"':'&quot;', "'":'&apos;' })[ch]);

function trend() {
  const panels = [['pwsMiB', 'Private working set (MiB)'], ['cpuPercent', 'Total CPU capacity (%)']];
  const colors = ['#1565ab', '#a04017'];
  const left = 68, right = 704, height = 113;
  const x = i => history.length === 1 ? (left + right) / 2 : left + (right - left) * i / (history.length - 1);
  const svg = ['<svg xmlns="http://www.w3.org/2000/svg" width="760" height="395" viewBox="0 0 760 395" role="img">',
    '<title>SonicRoute comparable release tray history</title>',
    '<rect width="760" height="395" rx="10" fill="#fff"/>',
    '<g font-family="system-ui,sans-serif" fill="#172b3f">',
    '<text x="24" y="32" font-size="19" font-weight="600">SonicRoute tray history</text>',
    '<text x="24" y="53" font-size="12">' +
      (history.length === 1 ? 'One release measured under this protocol' : 'Latest completed tray pair per release with matching public environment and protocol') +
    '</text>',
    ...editions.map((edition, index) => '<text x="' + (570 + index * 80) + '" y="34" font-size="14" fill="' + colors[index] + '">● ' + edition + '</text>')];
  panels.forEach(([metric, label], index) => {
    const top = 87 + index * 151;
    const max = Math.max(0.001, ...history.flatMap(point => editions.map(edition => point.editions[edition][metric]))) * 1.15;
    const y = number => top + height - height * number / max;
    svg.push('<text x="24" y="' + (top - 6) + '" font-size="13">' + label + '</text>');
    for (const tick of [0, max / 2, max]) {
      svg.push('<path d="M' + left + ' ' + y(tick) + 'H' + right + '" stroke="#d5dee8"/>',
        '<text x="' + (left - 6) + '" y="' + (y(tick) + 4) + '" font-size="10" text-anchor="end">' +
        (metric === 'pwsMiB' ? value(tick, 0) : value(tick, 4)) + '</text>');
    }
    editions.forEach((edition, i) => {
      const points = history.map((entry, n) => ({ x: x(n), y: y(entry.editions[edition][metric]), entry }));
      if (points.length > 1) svg.push('<polyline fill="none" stroke="' + colors[i] + '" stroke-width="2" points="' +
        points.map(point => point.x + ',' + point.y).join(' ') + '"/>');
      for (const point of points) {
        const overlap = point.entry.editions.Full[metric] === point.entry.editions.Lite[metric];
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

if (!check) fs.mkdirSync(output, { recursive: true });
for (const [file, contents] of outputs) {
  const destination = path.join(output, file);
  if (!check) fs.writeFileSync(destination, contents);
  else if (!fs.existsSync(destination) || fs.readFileSync(destination, 'utf8').replaceAll('\r\n', '\n') !== contents) {
    throw new Error('Stale performance output: ' + file);
  }
}
