(function (root, factory) {
  const api = factory();
  if (typeof module === 'object' && module.exports) module.exports = api;
  else root.BenchmarkData = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';
  const MAX_SAMPLES = 500000;
  const own = (o, k) => !!o && Object.prototype.hasOwnProperty.call(o, k);
  const get = (o, k, fallback = null) => own(o, k) ? o[k] : own(o, k[0].toLowerCase() + k.slice(1)) ? o[k[0].toLowerCase() + k.slice(1)] : fallback;
  const num = v => typeof v === 'number' && Number.isFinite(v) ? v : null;
  const list = v => Array.isArray(v) ? v : [];
  const filename = v => String(v || '').split(/[\\/]/).pop() || '未命名目标';
  const avg = values => { const v = values.filter(x => num(x) !== null); return v.length ? v.reduce((a, b) => a + b, 0) / v.length : null; };
  const metric = (s, key, stat = 'Mean') => num(get(get(s, key), stat));

  const labels = {
    idle_empty: '后台待机（无规则）',
    cold_warm_startup: '首次与重复启动速度',
    rules_scaling_1: '规则运行（1 条）',
    rules_scaling_10: '规则运行（10 条）',
    rules_scaling_100: '规则运行（100 条）',
    target_absent: '规则目标未启动时',
    app_lifecycle_churn: '其他应用频繁开关',
    fast_foreground_switch: '快速切换窗口',
    long_delay_step: '延时任务执行',
    rule_save_hotkeys: '保存规则与刷新快捷键',
    schedule_rule_churn: '定时规则频繁变动',
    window_tray_transitions: '主窗口打开、关闭与内存释放',
    ui_rendering_interaction: '主窗口 / 快捷面板 / 音量提示交互',
    audio_session_device_mgmt: '音频设备与软件列表刷新',
    audio_forwarding_perf: '音频转发资源占用（单路 / 多路）',
    android_session_perf: '检测手机连接时的资源占用',
    tool_self_overhead: '测试工具自身开销',
    generic_process: '通用程序监控',
    endurance_leak_trend: '长时间运行与内存泄漏检查',
    window_lifecycle_stress: '反复开关窗口稳定性',
    high_load_scale_stress: '大量规则与多任务压力',
    audio_forwarding_stability: '音频持续转发稳定性',
    audio_device_churn_recovery: '音频切换与异常恢复',
    concurrent_ops_cancellation: '多操作并发与中途取消',
    config_crash_recovery: '配置保存与意外重启恢复',
    android_reconnect_stability: '手机连接 (ADB) 稳定性',
    startup_ui_latency: '启动与界面响应速度',
    volume_routing_latency: '调节音量与切换输出速度',
    audio_forwarding_latency: '音频转发延迟（主/副设备信号差）',
    android_transport_latency: '手机连接传输延迟 (ADB / Wi-Fi)',
    network_transport_latency: '局域网传输延迟与重连速度'
  };
  const scenarioLabel = id => labels[id] || id || '未标记场景';

  const methodLabels = {
    0: '真实端到端', DirectEndToEnd: '真实端到端',
    1: '软件内部时间戳', InProcessTimestamp: '软件内部时间戳',
    2: '系统代理指标', OsProxy: '系统代理指标',
    3: '跨设备时钟估算', CrossDeviceEstimated: '跨设备时钟估算',
    4: '未测量 / 不支持', Unmeasured: '未测量 / 不支持'
  };
  const methodLabel = m => own(methodLabels, m) ? methodLabels[m] : String(m || '未知口径');

  // Matches C# BenchmarkCategory / TestCategory (0..2), BenchmarkModule (0..9), ScenarioExecutionState (0..4)
  const categoryMap = {
    0: 'Performance', 1: 'Stability', 2: 'Latency',
    Performance: 'Performance', Stability: 'Stability', Latency: 'Latency'
  };
  const moduleMap = {
    0: 'All', 1: 'General', 2: 'Automation', 3: 'Hotkey', 4: 'Ui',
    5: 'Audio', 6: 'Forwarding', 7: 'Android', 8: 'Network', 9: 'Self',
    All: 'All', General: 'General', Automation: 'Automation', Hotkey: 'Hotkey', Ui: 'Ui',
    Audio: 'Audio', Forwarding: 'Forwarding', Android: 'Android', Network: 'Network', Self: 'Self',
    Startup: 'Startup', SelfOverhead: 'SelfOverhead'
  };
  const moduleLabel = m => {
    if (m === null || m === undefined || m === '') return 'General';
    if (own(moduleMap, m)) return moduleMap[m];
    return String(m);
  };
  const execStateMap = {
    0: 'Completed', 1: 'Failed', 2: 'Unsupported', 3: 'NotRun', 4: 'EvidenceInsufficient',
    Completed: 'Completed', Failed: 'Failed', Unsupported: 'Unsupported', NotRun: 'NotRun', EvidenceInsufficient: 'EvidenceInsufficient'
  };

  function verdict(value, kind = 'overall') {
    const numeric = kind === 'metric' ? ['stable', 'improved', 'regression', 'inconclusive', 'unmeasured'] : ['pass', 'regression', 'inconclusive'];
    if (typeof value === 'number') return numeric[value] || 'inconclusive';
    const key = String(value || '').replace(/[_\s-]/g, '').toLowerCase();
    return ({
      pass: 'pass', stable: 'stable', improved: 'improved', regressed: 'regression',
      regression: 'regression', regressiondetected: 'regression', inconclusive: 'inconclusive',
      unmeasured: 'unmeasured', executionerror: 'error', unsupported: 'unsupported',
      notrun: 'notrun', partial: 'partial', measured: 'measured', evidenceinsufficient: 'inconclusive'
    })[key] || 'inconclusive';
  }

  function normalizeRun(entry, index, side = 'Candidate') {
    const result = get(entry, 'Result', entry);
    const metrics = get(result, 'Metrics', {});
    const samples = list(get(result, 'Timeseries'));
    if (samples.length > MAX_SAMPLES) throw new Error('单轮样本过多，请分段导入。');

    const rawState = get(result, 'ExecutionState');
    const execState = own(execStateMap, rawState) ? execStateMap[rawState] : rawState == null ? 'Completed' : 'EvidenceInsufficient';
    const isUnsupported = execState === 'Unsupported';
    const isNotRun = execState === 'NotRun';
    const isEvidenceInsufficient = execState === 'EvidenceInsufficient';

    const duration = num(get(metrics, 'DurationSeconds'));
    const sampleCount = num(get(metrics, 'SampleCount'));
    const transport = ['network_transport_latency', 'android_transport_latency'].includes(get(result, 'ScenarioId'));
    const valid = execState === 'Completed'
      && get(result, 'Success') === true && get(metrics, 'MeasurementValid') === true
      && get(metrics, 'ProcessExitedDuringMeasurement') !== true
      && duration !== null && (transport ? duration > 0 && list(get(get(result,'Latency'), 'Series')).some(s => num(get(s, 'ValidSampleCount')) > 0) : duration >= 0.5 && sampleCount !== null && sampleCount >= 3);
    const quality = get(metrics, 'SamplingQuality');
    const rawCat = get(result, 'Category');
    const cat = own(categoryMap, rawCat) ? categoryMap[rawCat] : inferCategory(String(get(result, 'ScenarioId', '')));

    let status;
    if (isUnsupported) status = 'unsupported';
    else if (isNotRun) status = 'notrun';
    else if (isEvidenceInsufficient) status = 'inconclusive';
    else if (!valid) status = 'error';
    else if (get(quality, 'SuitableForComparison') === false) status = 'inconclusive';
    else status = 'measured';

    return {
      order: num(get(entry, 'Order')) ?? index + 1,
      round: num(get(entry, 'Round')) ?? null,
      side: get(entry, 'Side', side) === 'Baseline' ? 'Baseline' : 'Candidate',
      scenarioId: String(get(result, 'ScenarioId', 'unknown')),
      category: cat,
      module: moduleLabel(get(result, 'Module', 'General')),
      executionState: execState,
      metrics,
      latency: get(result, 'Latency'),
      stability: get(result, 'Stability'),
      samples,
      success: valid,
      unsupported: isUnsupported,
      error: String(get(result, 'ErrorMessage', get(metrics, 'MeasurementError', '')) || ''),
      observations: get(result, 'Observations', {}),
      quality,
      status
    };
  }

  function inferCategory(id) {
    if (id.includes('latency')) return 'Latency';
    if (id.includes('stability') || id.includes('stress') || id.includes('leak') || id.includes('recovery') || id.includes('cancellation')) return 'Stability';
    return 'Performance';
  }

  function inferRounds(runs) {
    const counts = new Map();
    for (const run of runs) {
      const key = run.scenarioId + ':' + run.side;
      const next = (counts.get(key) || 0) + 1;
      counts.set(key, next);
      if (run.round === null) run.round = next;
    }
    return runs;
  }

  function normalizedScenario(raw, id) {
    const rawState = get(raw, 'ExecutionState');
    const execState = own(execStateMap, rawState)
      ? execStateMap[rawState]
      : (get(raw, 'Unsupported') === true ? 'Unsupported' : 'Completed');
    const isUnsupported = get(raw, 'Unsupported') === true || execState === 'Unsupported';
    const rawCat = get(raw, 'Category');
    const scVerdict = isUnsupported ? 'unsupported'
      : execState === 'NotRun' ? 'notrun'
      : execState === 'EvidenceInsufficient' ? 'inconclusive'
      : verdict(get(raw, 'Verdict'));

    return {
      id: String(get(raw, 'ScenarioId', id)),
      name: String(get(raw, 'ScenarioName', scenarioLabel(id))),
      category: own(categoryMap, rawCat) ? categoryMap[rawCat] : inferCategory(String(get(raw, 'ScenarioId', id))),
      module: moduleLabel(get(raw, 'Module', 'General')),
      unsupported: isUnsupported,
      executionState: execState,
      baseline: get(raw, 'BaselineSummary'),
      candidate: get(raw, 'CandidateSummary'),
      baselineLatency: get(raw, 'BaselineLatency'),
      candidateLatency: get(raw, 'CandidateLatency'),
      baselineStability: get(raw, 'BaselineStability'),
      candidateStability: get(raw, 'CandidateStability'),
      verdict: scVerdict,
      notes: String(get(raw, 'Notes', '')),
      comparisons: list(get(raw, 'MetricComparisons')).map(m => ({
        name: String(get(m, 'MetricName', '未命名指标')),
        group: String(get(m, 'MetricGroup', 'Performance')),
        unit: String(get(m, 'Unit', '')),
        a: num(get(m, 'BaselineValue')),
        b: num(get(m, 'CandidateValue')),
        delta: num(get(m, 'DeltaAbsolute')),
        percent: get(m, 'DeltaPercentDefined') === false ? null : num(get(m, 'DeltaPercent')),
        status: verdict(get(m, 'Verdict'), 'metric'),
        details: String(get(m, 'Details', '')),
        interval: get(m, 'RoundEvidence')
      }))
    };
  }

  function combineMetrics(runs) {
    if (!runs.length) return null;
    if (runs.length === 1) return runs[0].metrics;
    const summaries = runs.map(r => r.metrics), result = {};
    const fullMean = values => values.every(v => v !== null) ? avg(values) : null;
    for (const key of ['DurationSeconds', 'TotalCpuTimeMs', 'SampleCount', 'PeakWorkingSetBytes', 'MonitorSelfCpuTimeMs', 'SamplerReadOverheadMeanMs', 'IoReadBytesTotal', 'IoWriteBytesTotal'])
      result[key] = fullMean(summaries.map(s => num(get(s, key))));
    for (const key of ['WorkingSetBytes', 'PrivateBytes', 'ThreadCount', 'HandleCount', 'GdiObjectCount', 'UserObjectCount'])
      result[key] = { Mean: fullMean(summaries.map(s => metric(s, key))) };
    for (const key of ['PeakWorkingSetBytes','WindowMaxWorkingSetBytes']) {
      const values = summaries.map(s => num(get(s, key)));
      if (values.every(x => x !== null)) result[key] = Math.max(...values);
      else delete result[key];
    }
    result.GcTelemetry = null;
    return result;
  }

  function combineStability(reports) {
    const valid = (reports || []).filter(Boolean);
    if (!valid.length) return null;
    if (valid.length === 1) return valid[0];

    const sumField = key => valid.reduce((acc, r) => acc + (num(get(r, key)) ?? 0), 0);
    const sumNullable = key => {
      const vals = valid.map(r => num(get(r, key))).filter(v => v !== null);
      return vals.length === valid.length ? vals.reduce((a, b) => a + b, 0) : null;
    };
    const totalOps = sumField('TotalOperations');
    const okOps = sumField('SucceededOperations');
    const shortWindow = valid.some(r => get(r, 'ShortWindowUnreliable') === true);
    const cleanChecks = valid.map(r => get(r, 'CleanExitVerified')).filter(v => v !== null && v !== undefined).map(Boolean);
    const heapSlopes = valid.map(r => num(get(r, 'ManagedHeapSlopeMbPerMin'))).filter(v => v !== null);

    return {
      TotalOperations: totalOps,
      SucceededOperations: okOps,
      FailedOperations: sumField('FailedOperations'),
      CanceledOperations: sumField('CanceledOperations'),
      NonCanceledSuccessPercent: totalOps > sumField('CanceledOperations') ? 100 * okOps / (totalOps - sumField('CanceledOperations')) : null,
      SuccessRatePercent: totalOps > 0 ? (okOps / totalOps) * 100 : null,
      CrashCount: sumField('CrashCount'),
      HangCount: sumField('HangCount'),
      RecoveryAttempts: sumField('RecoveryAttempts'),
      RecoverySuccesses: sumField('RecoverySuccesses'),
      ShortWindowUnreliable: shortWindow,
      PrivateBytesSlopeMbPerMin: shortWindow ? null : avg(valid.map(r => num(get(r, 'PrivateBytesSlopeMbPerMin')))),
      PrivateBytesSlopeR2: null,
      HandleSlopePerMin: shortWindow ? null : avg(valid.map(r => num(get(r, 'HandleSlopePerMin')))),
      ThreadSlopePerMin: shortWindow ? null : avg(valid.map(r => num(get(r, 'ThreadSlopePerMin')))),
      GdiSlopePerMin: shortWindow ? null : avg(valid.map(r => num(get(r, 'GdiSlopePerMin')))),
      UserObjectSlopePerMin: shortWindow ? null : avg(valid.map(r => num(get(r, 'UserObjectSlopePerMin')))),
      ManagedHeapSlopeMbPerMin: (!shortWindow && heapSlopes.length) ? avg(heapSlopes) : null,
      CleanExitVerified: cleanChecks.includes(false) ? false : cleanChecks.length === valid.length ? true : null,
      LeakedComOwnersAtExit: sumNullable('LeakedComOwnersAtExit'),
      LeakedSubscriptionsAtExit: sumNullable('LeakedSubscriptionsAtExit'),
      LeakedMtaCookiesAtExit: sumNullable('LeakedMtaCookiesAtExit'),
      AudioDiscontinuities: sumNullable('AudioDiscontinuities'),
      AudioOverflowFrames: sumNullable('AudioOverflowFrames'),
      AudioUnderrunCount: sumNullable('AudioUnderrunCount'),
      Timeline: valid.flatMap(r => list(get(r, 'Timeline'))).slice(0, 200)
    };
  }

  function normalize(raw, sourceName = 'report.json', metadata = null, summary = null) {
    if (!raw || typeof raw !== 'object') throw new Error('报告不是有效的数据对象。');
    if (raw.ViewerSchemaVersion === 1 && raw.Source) {
      const restored = normalize(raw.Source, raw.SourceName || sourceName, raw.Metadata, raw.Summary);
      restored.demo = restored.demo || raw.SyntheticExample === true;
      restored.reportHash = raw.ReportSha256 || '';
      restored.review = readReview(raw.Review, restored.reportHash, restored.scenarios.map(s => s.id));
      restored.reviewHistory = list(raw.ReviewHistory).map(entry => ({ ...entry, Review: readReview(entry.Review, restored.reportHash, restored.scenarios.map(s => s.id)) }));
      if (restored.reviewHistory.some(entry => !entry.Review)) throw Error('总结日志不完整，请重新生成报告。');
      return restored;
    }

    let model = {
      sourceName, source: raw, metadata, summary,
      demo: get(raw, 'SyntheticExample') === true,
      kind: 'comparison',
      usesStoredBaseline: get(raw, 'UsesStoredBaseline') === true,
      isAaControl: get(raw, 'IsAaControl') === true,
      profile: String(get(raw, 'Profile', get(metadata, 'Profile', 'Standard')) || 'Standard'),
      partial: get(raw, 'PartialResult') === true || get(metadata, 'PartialResult') === true,
      scenarios: [], runs: [], warnings: [],
      protocol: get(raw, 'Protocol'),
      timestamp: get(raw, 'TimestampUtc', get(metadata, 'TimestampUtc', '')),
      baseline: get(raw, 'BaselineTarget', ''),
      candidate: get(raw, 'CandidateTarget', get(metadata, 'Target', '')),
      status: 'inconclusive',
      environment: get(raw, 'Environment', get(metadata, 'Environment', {})),
      schema: get(raw, 'SchemaVersion', get(metadata, 'SchemaVersion'))
    };

    if (Array.isArray(get(raw, 'Scenarios'))) {
      model.scenarios = list(get(raw, 'Scenarios')).map(s => normalizedScenario(s, get(s, 'ScenarioId', 'unknown')));
      model.runs = inferRounds(list(get(raw, 'Runs')).map((r, i) => normalizeRun(r, i)));
      model.status = verdict(get(raw, 'OverallVerdict'));
      model.warnings = list(get(raw, 'Limitations')).map(String);
      const hardFailure = get(raw, 'SourceFilesUnchanged') === false || model.runs.some(r => r.status === 'error');
      if (hardFailure) model.status = 'error';
      else if (model.partial) model.status = 'partial';
      else if (model.status !== 'regression' && (!model.runs.length || !model.scenarios.length || model.runs.some(r => r.status === 'inconclusive' || r.status === 'unsupported' || r.status === 'notrun')))
        model.status = 'inconclusive';

      if (model.status === 'pass') {
        const incomplete = model.scenarios.some(s => {
          if (s.unsupported || s.executionState === 'NotRun' || s.executionState === 'EvidenceInsufficient') return true;
          const a = model.runs.filter(r => r.scenarioId === s.id && r.side === 'Baseline');
          const b = model.runs.filter(r => r.scenarioId === s.id && r.side === 'Candidate');
          const historicalA = list(get(get(raw, 'BaselineRounds'), s.id));
          return s.verdict !== 'pass' || b.length < 3 || (model.usesStoredBaseline ? historicalA.length < 3 : a.length < 3 || a.length !== b.length);
        });
        if (incomplete) { model.status = 'inconclusive'; model.warnings.push('部分轮次或测试项数据不完整，本次结果仅供参考。'); }
      }
      if (model.isAaControl) {
        model.warnings.unshift('A/A 同版本重复测试：差异仅反映测试波动，不能当作版本变好或变差的结论。');
        if (['pass', 'regression'].includes(model.status)) model.status = 'inconclusive';
      }
    } else {
      model.kind = 'run'; model.status = 'measured'; model.protocol = get(metadata, 'Protocol');
      const evidence = Array.isArray(raw) ? raw : get(raw, 'Metrics') ? [raw] : null;
      const summaries = evidence ? summary : raw;
      if (evidence) model.runs = inferRounds(evidence.map((r, i) => normalizeRun(r, i)));
      const ids = evidence ? [...new Set(model.runs.map(r => r.scenarioId))] : Object.keys(summaries).filter(id => get(summaries[id], 'TotalCpuTimeMs') !== null && get(summaries[id], 'DurationSeconds') !== null);
      if (!ids.length) throw new Error('未找到基准数据。请导入完整 report.json、run_summary.json 或 run_evidence.json。');
      model.scenarios = ids.map(id => {
        const scRuns = model.runs.filter(r => r.scenarioId === id);
        const allUnsup = scRuns.length > 0 && scRuns.every(r => r.status === 'unsupported');
        const allNotRun = scRuns.length > 0 && scRuns.every(r => r.status === 'notrun');
        const anyFail = scRuns.some(r => r.status === 'error');
        const anyInconclusive = scRuns.some(r => r.status === 'inconclusive' || r.status === 'notrun');
        const pooled = get(get(summaries, id), 'PooledLatency');
        const latency = pooled || (scRuns.length === 1 ? scRuns[0].latency : null);
        const aggStab = combineStability(scRuns.map(r => r.stability).filter(Boolean));
        return {
          id,
          name: scenarioLabel(id),
          category: scRuns[0]?.category || inferCategory(id),
          module: scRuns[0]?.module || 'General',
          unsupported: allUnsup,
          executionState: allUnsup ? 'Unsupported' : allNotRun ? 'NotRun' : anyFail ? 'Failed' : anyInconclusive ? 'EvidenceInsufficient' : 'Completed',
          baseline: null,
          candidate: get(summaries, id) || combineMetrics(scRuns),
          baselineLatency: null,
          candidateLatency: latency,
          baselineStability: null,
          candidateStability: aggStab,
          verdict: allUnsup ? 'unsupported' : allNotRun ? 'notrun' : anyFail ? 'error' : anyInconclusive ? 'inconclusive' : 'measured',
          comparisons: [],
          notes: allUnsup ? (scRuns[0]?.error || '环境不支持') : allNotRun ? (scRuns[0]?.error || '未执行') : ''
        };
      });
      if (model.runs.some(r => r.status === 'error')) model.status = 'error';
      else if (model.partial) model.status = 'partial';
      else if (model.runs.length > 0 && model.runs.every(r => r.status === 'unsupported')) model.status = 'unsupported';
      else if (model.runs.length > 0 && model.runs.every(r => r.status === 'notrun')) model.status = 'notrun';
      else if (model.runs.some(r => ['inconclusive','unsupported','notrun'].includes(r.status)) ||
          get(get(model.environment,'Calibration'), 'Consistent') === false || get(model.environment,'AudioDevicesUnchanged') === false)
        model.status = 'inconclusive';
      if (get(metadata, 'SourceFilesUnchanged') === false) { model.status = 'error'; model.warnings.push(String(get(metadata, 'SourceError', '测试期间程序文件被改动。'))); }
      if (!model.runs.length) { model.status = 'inconclusive'; model.warnings.push('只有汇总数据，缺少每轮明细，不能作为正式对比依据。'); }
      model.warnings.push('单版本测试仅记录当前表现，不会判断变好或变差。');
    }

    let sampleCount = 0;
    for (const run of model.runs) sampleCount += run.samples.length;
    if (sampleCount > MAX_SAMPLES) throw new Error('报告数据量过大，请拆分为多个报告。');
    model.title = filename(model.candidate || model.runs[0]?.observations?.TargetPath || sourceName);
    if (!model.protocol) model.warnings.push('旧版格式报告，可以查看，但不建议与新版本直接对比。');
    return model;
  }

  function importDocuments(documents) {
    const comparisons = documents.filter(d => Array.isArray(get(d.data, 'Scenarios')) || d.data?.ViewerSchemaVersion === 1);
    const rest = documents.filter(d => !comparisons.includes(d));
    const models = comparisons.map(d => normalize(d.data, d.name));
    const metadata = rest.find(d => (get(d.data, 'TargetFiles') || get(d.data, 'Target')) && (get(d.data, 'Tier') || get(d.data, 'Profile')));
    const evidence = rest.find(d => Array.isArray(d.data) || get(d.data, 'Metrics'));
    const summaries = rest.filter(d => d !== metadata && d !== evidence);
    if (metadata && !evidence && !summaries.length) throw new Error('元数据需要和 run_evidence.json 或 run_summary.json 一起导入。');
    if (evidence) models.push(normalize(evidence.data, evidence.name, metadata?.data, summaries[0]?.data));
    else for (const document of summaries) models.push(normalize(document.data, document.name, metadata?.data));
    if (!models.length) throw new Error('未找到可读取的基准报告。');
    return models;
  }

  function readReview(review, hash, ids) {
    if (!review) return null;
    if (review.Schema !== 'BenchmarkLab.AIReview.v1' || review.Status !== 'complete' || !hash || review.ReportSha256 !== hash
      || review.Author?.Kind !== 'ai' || typeof review.Author.Model !== 'string' || !review.Author.Model.trim()
      || typeof review.Summary !== 'string' || !review.Summary.trim()
      || !Array.isArray(review.Findings) || !Array.isArray(review.Limitations) || !Array.isArray(review.Recommendations)
      || review.Findings.some(f => !f || typeof f.Title !== 'string' || typeof f.Detail !== 'string' || (f.ScenarioId != null && !ids.includes(f.ScenarioId)))
      || review.Limitations.some(v => typeof v !== 'string') || review.Recommendations.some(v => typeof v !== 'string'))
      throw Error('AI 总结与报告不匹配或格式不完整，请由执行 AI 重新生成。');
    return review;
  }

  function demo() {
    const MB = 1024 * 1024, runs = [], scenarios = [];
    for (const [si, id] of ['idle_empty', 'rules_scaling_10', 'target_absent'].entries()) {
      const summaries = { Baseline: [], Candidate: [] };
      for (let r = 1; r <= 3; r++) for (const side of r % 2 ? ['Baseline', 'Candidate'] : ['Candidate', 'Baseline']) {
        const candidate = side === 'Candidate', samples = [], duration = 30;
        const rate = (candidate ? 5.1 : 7.4) + si * 0.7 + (r - 2) * 0.16;
        for (let i = 0; i <= 150; i++) {
          const elapsed = i * 200, wave = Math.sin(i * 0.21 + r) * 0.12 + Math.sin(i * 0.077) * 0.09;
          samples.push({ ElapsedMs: elapsed, TotalCpuTimeMs: rate * elapsed / 1000, InstantCpuPercentPerCore: Math.max(0, rate / 10 + wave), PrivateBytes: Math.round((candidate ? 40.8 : 46.5) * MB + si * MB), WorkingSetBytes: Math.round((candidate ? 52 : 58.1) * MB), ThreadCount: 14, HandleCount: 276, GdiObjectCount: 18, UserObjectCount: 12, CollectionDurationMs: 0.3 });
        }
        const metrics = { DurationSeconds: duration, SampleCount: samples.length, TotalCpuTimeMs: rate * duration, PrivateBytes: { Mean: Math.round((candidate ? 40.8 : 46.5) * MB + si * MB), LinearSlopePerSecond: 0, LinearSlopeR2: 0 }, WorkingSetBytes: { Mean: Math.round((candidate ? 52 : 58.1) * MB) }, PeakWorkingSetBytes: (candidate ? 54 : 60) * MB, ThreadCount: { Mean: 14 }, HandleCount: { Mean: 276 }, GdiObjectCount: { Mean: 18 }, UserObjectCount: { Mean: 12 }, MonitorSelfCpuTimeMs: 82, SamplerReadOverheadMeanMs: 0.3, IoReadBytesTotal: 0, IoWriteBytesTotal: 0, MeasurementValid: true, ProcessExitedDuringMeasurement: false, SamplingQuality: { SuitableForComparison: true, RequestedIntervalMs: 200, IntervalsMs: { Max: 201.5 }, DelayedIntervalCount: 0, DelayedTimeFraction: 0, Warnings: [] } };
        summaries[side].push(metrics);
        runs.push({ Round: r, Side: side, Order: runs.length + 1, Result: { ScenarioId: id, Category: 'Performance', ExecutionState: 'Completed', Success: true, Metrics: metrics, Timeseries: samples, Observations: { SyntheticExample: true } } });
      }
      const a = combineMetrics(summaries.Baseline.map(metrics => ({ metrics }))), b = combineMetrics(summaries.Candidate.map(metrics => ({ metrics })));
      scenarios.push({ ScenarioId: id, ScenarioName: scenarioLabel(id), Category: 'Performance', BaselineSummary: a, CandidateSummary: b, Verdict: 0, MetricComparisons: [
        { MetricName: 'Total CPU Time', MetricGroup: 'Performance', Unit: 'ms', BaselineValue: a.TotalCpuTimeMs, CandidateValue: b.TotalCpuTimeMs, DeltaAbsolute: b.TotalCpuTimeMs - a.TotalCpuTimeMs, DeltaPercent: (b.TotalCpuTimeMs / a.TotalCpuTimeMs - 1) * 100, DeltaPercentDefined: true, Verdict: 1 },
        { MetricName: 'Private Memory', MetricGroup: 'Performance', Unit: 'MB', BaselineValue: a.PrivateBytes.Mean / MB, CandidateValue: b.PrivateBytes.Mean / MB, DeltaAbsolute: (b.PrivateBytes.Mean - a.PrivateBytes.Mean) / MB, DeltaPercent: (b.PrivateBytes.Mean / a.PrivateBytes.Mean - 1) * 100, DeltaPercentDefined: true, Verdict: 1 },
        { MetricName: 'Thread Count', MetricGroup: 'Performance', Unit: 'threads', BaselineValue: 14, CandidateValue: 14, DeltaAbsolute: 0, DeltaPercent: 0, DeltaPercentDefined: true, Verdict: 0 },
        { MetricName: 'Handle Count', MetricGroup: 'Performance', Unit: 'handles', BaselineValue: 276, CandidateValue: 276, DeltaAbsolute: 0, DeltaPercent: 0, DeltaPercentDefined: true, Verdict: 0 }
      ] });
    }
    const raw = { SchemaVersion: 4, Profile: 'Standard', OverallVerdict: 0, BaselineTarget: '示例 · v1.37.exe', CandidateTarget: '示例 · v2.01.exe', TimestampUtc: '2026-12-05T00:00:00Z', Protocol: { Revision: 'SYNTHETIC DEMO — NOT A MEASUREMENT', SampleIntervalMs: 200 }, SourceFilesUnchanged: true, Rounds: 3, Runs: runs, Scenarios: scenarios, Limitations: ['以下数字均为演示数据，仅用于展示页面效果，不代表 SonicRoute 真实表现。'] };
    for (const s of scenarios) for (const m of s.MetricComparisons) {
      const limit = Math.max(m.MetricName === 'Total CPU Time' ? 30 : m.Unit === 'MB' ? 2 : 8, Math.abs(m.BaselineValue) * (m.MetricName === 'Total CPU Time' ? 0.05 : 0.1));
      const half = m.MetricName === 'Total CPU Time' ? 3 : m.Unit === 'MB' ? 0.3 : 0.2;
      m.RoundEvidence = { Method: 'synthetic-example', MeanDifference: m.DeltaAbsolute, Lower95: m.DeltaAbsolute - half, Upper95: m.DeltaAbsolute + half, DecisionLimit: limit };
    }
    raw.SyntheticExample = true;
    const model = normalize(raw, '合成示例.json'); model.demo = true; model.title = 'BenchmarkLab 2.0 合成示例'; return model;
  }

  function distribution(values) {
    const valid = values.filter(v => num(v) !== null).sort((a, b) => a - b);
    if (!valid.length) return { count: 0, mean: null, median: null, min: null, max: null, sd: null, cv: null };
    const mean = avg(valid), n = valid.length, sd = n > 1 ? Math.sqrt(valid.reduce((s, v) => s + (v - mean) ** 2, 0) / (n - 1)) : null;
    return { count: n, mean, median: n % 2 ? valid[(n - 1) / 2] : (valid[n / 2 - 1] + valid[n / 2]) / 2, min: valid[0], max: valid.at(-1), sd, cv: sd !== null && mean > 0 ? sd / mean : null };
  }

  return { normalize, importDocuments, demo, get, num, metric, avg, filename, scenarioLabel, methodLabel, moduleLabel, verdict, combineMetrics, combineStability, distribution };
});
