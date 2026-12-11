(function () {
  'use strict';
  const TOKEN = window.__BENCHMARKLAB_TOKEN__ || '';
  const D = window.BenchmarkData;
  const I = window.BenchmarkIcons;
  const C = window.BenchmarkCharts;
  const $ = id => document.getElementById(id);

  const JOB_STATES = ['Pending', 'Running', 'Completed', 'Failed', 'Canceled', 'Partial'];
  const JOB_STATE_ZH = { Pending: '准备中', Running: '测试中', Completed: '已完成', Failed: '出错', Canceled: '已取消', Partial: '部分结果' };
  const CATEGORY_ZH = { Performance: '性能', Stability: '稳定性', Latency: '延迟' };
  const MODULE_ZH = {
    All: '全部', General: '基础运行', Automation: '自动化规则', Hotkey: '快捷键', Ui: '界面与托盘',
    Audio: '音频管理', Forwarding: '音频转发', Android: '手机连接', Network: '网络传输', Self: '工具自身',
    Startup: '启动', SelfOverhead: '工具自身'
  };
  const PHASE_ZH = { Preparing: '准备中', Warmup: '预热中', Measuring: '测量中', Cooldown: '收尾中', Finalizing: '生成报告', Completed: '已完成', Canceled: '已取消', Failed: '出错' };
  const VERDICT_ZH = {
    pass: '通过', regression: '性能变差', regression_detected: '性能变差', measured: '已完成',
    inconclusive: '待确认', partial: '部分结果', partial_canceled: '已取消（部分结果）',
    canceled: '已取消', unsupported: '不支持', notrun: '未运行', error: '出错', execution_error: '测试出错'
  };
  const MAX_LOG_LINES = 500;
  const MAX_SSE_ERRORS = 5;
  const TARGETLESS_SCENARIOS = new Set(['tool_self_overhead', 'network_transport_latency', 'android_transport_latency']);

  function jobStateName(val) {
    if (typeof val === 'number') return JOB_STATES[val] || 'Failed';
    return String(val || 'Pending');
  }
  const jobStateZh = val => JOB_STATE_ZH[jobStateName(val)] || jobStateName(val);
  const categoryZh = c => CATEGORY_ZH[c] || String(c || '');
  const moduleZh = m => MODULE_ZH[m] || String(m || '');
  const commandZh = cmd => String(cmd || '').toLowerCase() === 'compare' ? '版本对比' : '单版本测试';
  const phaseZh = p => PHASE_ZH[p] || (p ? String(p) : '—');
  const verdictZh = v => {
    const key = String(v || '').trim().toLowerCase().replace(/[\s-]+/g, '_');
    return VERDICT_ZH[key] || (v ? String(v) : '无结论');
  };

  function isActiveState(st) {
    const name = jobStateName(st);
    return name === 'Running' || name === 'Pending';
  }

  function isTerminalState(st) {
    const name = jobStateName(st);
    return name === 'Completed' || name === 'Failed' || name === 'Canceled' || name === 'Partial';
  }

  // Matches C# BenchmarkRunConfig.BuildCliCommand quoting for whitespace & shell metacharacters
  function quoteCliArg(value) {
    const s = String(value ?? '');
    if (s.length === 0) return '""';
    if (!/[\s"&|<>^();%!$`']/.test(s)) return s;
    let escaped = s.replace(/(\\*)"/g, '$1$1\\"');
    escaped = escaped.replace(/(\\+)$/, '$1$1');
    return `"${escaped}"`;
  }

  const state = {
    capabilities: null,
    scenarios: [],
    selectedScenarios: new Set(),
    activeJobId: null,
    isJobRunning: false,
    isSubmittingJob: false,
    livePoints: [],
    liveKey: null,
    renderTimer: null,
    planRequest: 0,
    planConfig: null,
    recommendedBaseline: null,
    capabilityRequest: 0,
    visibleTab: 'console',
    requireScenario: false,
    logLines: [],
    history: [],
    baselines: [],
    reportRenderer: null,
    presentedJobId: null,
    monitorReport: null,
    cancelingJobId: null,
    eventSource: null,
    sseErrorCount: 0,
    shuttingDown: false
  };

  function toast(msg) {
    const t = $('studio-toast');
    t.textContent = msg; t.hidden = false;
    clearTimeout(toast._timer);
    toast._timer = setTimeout(() => { t.hidden = true; }, 3500);
  }

  async function api(path, options = {}) {
    const headers = Object.assign({ 'X-BenchmarkLab-Token': TOKEN }, options.headers || {});
    if (options.body && !headers['Content-Type']) headers['Content-Type'] = 'application/json';
    const resp = await fetch(path, { ...options, headers });
    const text = await resp.text();
    let json = null;
    try { json = JSON.parse(text); } catch {}
    if (!resp.ok) throw new Error(json?.error || text || resp.statusText);
    return json;
  }

  function startReadiness(config) {
    if (!state.scenarios.length) return '正在加载测试项…';
    if (state.requireScenario && !config.Scenarios.length) return '请先在下方勾选至少一个测试项。';
    const targetless = config.Command === 'run' && !config.SaveBaseline && config.Scenarios.length > 0
      && config.Scenarios.every(id => TARGETLESS_SCENARIOS.has(id));
    if (!targetless && !(config.Target || config.Candidate))
      return state.capabilities ? '请先选择测试版本，或手动填写程序路径。' : '正在查找可测试的程序…';
    if ($('cfg-command').value === 'compare' && !config.Baseline) return '请先在高级设置中选择要对比的旧版本或历史基线。';
    return '';
  }

  function syncStartButton() {
    const btn = $('btn-start-job');
    if (!btn) return;
    const busy = state.isSubmittingJob || state.isJobRunning;
    const config = buildConfig();
    const reason = startReadiness(config);
    btn.disabled = busy || Boolean(reason);
    $('start-readiness').textContent = busy ? '当前已有测试在运行，请等待完成或先取消。' : reason ||
      (config.Target || config.Candidate ? '已就绪，点击「开始测试」后才会启动程序。' : '当前测试项无需启动 SonicRoute，可直接开始。');
    $('btn-host-smoke').disabled = busy || !state.scenarios.some(s => s.Id === 'tool_self_overhead');
    btn.textContent = state.isSubmittingJob ? '正在启动…'
      : state.isJobRunning ? '正在测试…'
      : state.recommendedBaseline && $('cfg-command').value === 'run' && $('cfg-auto-compare').checked
        ? '开始并与 ' + state.recommendedBaseline.Version + ' 对比' : '开始测试';
  }

  function renderLiveCharts() {
    C.renderLiveSparkline($('mon-cpu-chart'), state.livePoints, 'CpuPercentPerCore', '%', '--accent');
    C.renderLiveSparkline($('mon-mem-chart'), state.livePoints, 'PrivateMb', 'MB', '--chart-secondary');
  }

  function initTheme() {
    const saved = (() => { try { return localStorage.getItem('benchmarklab-theme'); } catch { return null; } })();
    const prefersDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches;
    const apply = theme => {
      document.documentElement.setAttribute('data-theme', theme);
      const btn = $('studio-theme-toggle');
      btn.setAttribute('aria-pressed', String(theme === 'dark'));
      btn.replaceChildren(I.make(theme === 'dark' ? 'sun' : 'moon', 15), document.createTextNode(theme === 'dark' ? '切换浅色模式' : '切换深色模式'));
      try { localStorage.setItem('benchmarklab-theme', theme); } catch {}
    };
    apply(saved || (prefersDark ? 'dark' : 'light'));
    $('studio-theme-toggle').onclick = () => {
      apply(document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark');
      if (state.reportRenderer) state.reportRenderer.render();
      renderLiveCharts();
    };
  }

  function switchTab(tab) {
    for (const btn of document.querySelectorAll('[data-studio-tab]')) {
      const sel = btn.dataset.studioTab === tab;
      btn.classList.toggle('selected', sel);
      btn.setAttribute('aria-pressed', String(sel));
    }
    for (const pane of document.querySelectorAll('[data-studio-pane]'))
      pane.hidden = pane.dataset.studioPane !== tab;
    if (['environment','compare'].includes(tab)) $('nav-tools').open = true;
    state.visibleTab = tab;
    if (tab === 'history') loadHistory();
    if (tab === 'compare') loadBaselines();
    if (tab === 'monitor') {
      loadJobs();
      if ($('monitor-details').open) renderLiveCharts();
    }
    if (tab === 'report' && state.reportRenderer) state.reportRenderer.render();
  }

  function buildConfig() {
    const mode = $('cfg-command').value;
    const target = $('cfg-target-custom').value.trim() || $('cfg-target-select').value;
    const baseline = $('cfg-baseline-custom').value.trim() || $('cfg-baseline-select').value;
    const suites = [...document.querySelectorAll('.cfg-suite:checked')].map(c => c.value);
    const numOrNull = id => {
      const el = $(id);
      if (!el) return null;
      const v = el.value.trim();
      if (v === '') return null;
      const n = Number(v);
      return Number.isFinite(n) ? n : null;
    };

    const thresholdCpu = numOrNull('cfg-threshold-cpu');
    const thresholdMem = numOrNull('cfg-threshold-mem');
    const thresholdLatency = numOrNull('cfg-threshold-latency');
    const baselineMaxAge = numOrNull('cfg-baseline-max-age-days');

    return {
      Command: mode === 'run' ? 'run' : 'compare',
      AaControl: mode === 'aa',
      Target: mode === 'run' ? (target || null) : null,
      Candidate: mode !== 'run' ? (target || null) : null,
      Baseline: mode === 'compare' ? (baseline || null) : null,
      Profile: $('cfg-profile').value,
      Suites: state.selectedScenarios.size > 0 ? [] : suites,
      Features: [],
      Scenarios: [...state.selectedScenarios],
      Module: $('cfg-module').value || 'all',
      Rounds: numOrNull('cfg-rounds'),
      DurationSeconds: numOrNull('cfg-duration'),
      WarmupSeconds: numOrNull('cfg-warmup'),
      SampleIntervalMs: numOrNull('cfg-interval') ?? 200,
      Iterations: numOrNull('cfg-iterations'),
      Concurrency: numOrNull('cfg-concurrency'),
      LoadScale: numOrNull('cfg-load-scale'),
      RuleCount: numOrNull('cfg-rule-count'),
      TargetDeviceSerial: $('cfg-device').value.trim() || null,
      TargetHost: $('cfg-host').value.trim() || null,
      GenericArgs: $('cfg-args').value.trim() || null,
      SaveBaseline: mode === 'run' ? ($('cfg-save-baseline').value.trim() || null) : null,
      OutputDirectory: $('cfg-output').value.trim() || null,
      AllowDesktopInteraction: $('cfg-desktop').checked,
      ExportCsv: $('cfg-csv').checked,
      ThresholdCpuPercent: thresholdCpu ?? 5.0,
      ThresholdMemPercent: thresholdMem ?? 10.0,
      ThresholdLatencyPercent: thresholdLatency ?? 15.0,
      BaselineMaxAgeDays: baselineMaxAge ?? 7.0,
      ScenarioTimeoutSeconds: numOrNull('cfg-timeout')
    };
  }

  function formatCliFromConfig(cfg) {
    const isCompare = String(cfg.Command || '').toLowerCase() === 'compare';
    const parts = ['SonicRoute.BenchmarkLab', isCompare ? 'compare' : 'run'];
    if (isCompare) {
      if (cfg.AaControl) parts.push('--aa');
      else if (cfg.Baseline) parts.push('--baseline', quoteCliArg(cfg.Baseline));
      if (cfg.Candidate) parts.push('--candidate', quoteCliArg(cfg.Candidate));
    } else if (cfg.Target) {
      parts.push('--target', quoteCliArg(cfg.Target));
    }
    if (cfg.Profile) parts.push('--profile', quoteCliArg(cfg.Profile.toLowerCase()));
    if (cfg.Suites?.length) parts.push('--suite', quoteCliArg(cfg.Suites.join(',')));
    if (cfg.Features?.length) parts.push('--feature', quoteCliArg(cfg.Features.join(',')));
    if (cfg.Scenarios?.length) parts.push('--scenario', quoteCliArg(cfg.Scenarios.join(',')));
    if (cfg.Module && cfg.Module.toLowerCase() !== 'all') parts.push('--module', quoteCliArg(cfg.Module));
    if (cfg.Rounds !== null) parts.push('--rounds', String(cfg.Rounds));
    if (cfg.DurationSeconds !== null) parts.push('--duration', String(cfg.DurationSeconds));
    if (cfg.WarmupSeconds !== null) parts.push('--warmup', String(cfg.WarmupSeconds));
    if (cfg.SampleIntervalMs !== null) parts.push('--interval', String(cfg.SampleIntervalMs));
    if (cfg.Iterations !== null) parts.push('--iterations', String(cfg.Iterations));
    if (cfg.Concurrency !== null) parts.push('--concurrency', String(cfg.Concurrency));
    if (cfg.LoadScale !== null) parts.push('--load-scale', String(cfg.LoadScale));
    if (cfg.RuleCount !== null) parts.push('--rule-count', String(cfg.RuleCount));
    if (cfg.ScenarioTimeoutSeconds !== null) parts.push('--timeout', String(cfg.ScenarioTimeoutSeconds));
    if (cfg.TargetDeviceSerial) parts.push('--device', quoteCliArg(cfg.TargetDeviceSerial));
    if (cfg.TargetHost) parts.push('--host', quoteCliArg(cfg.TargetHost));
    if (cfg.GenericArgs) parts.push('--args', quoteCliArg(cfg.GenericArgs));
    if (cfg.AllowDesktopInteraction) parts.push('--allow-desktop-interaction');
    if (cfg.ExportCsv) parts.push('--csv');
    if (!isCompare && cfg.SaveBaseline) parts.push('--save-baseline', quoteCliArg(cfg.SaveBaseline));
    if (cfg.OutputDirectory) parts.push('--output', quoteCliArg(cfg.OutputDirectory));
    if (isCompare) {
      if (Math.abs(cfg.ThresholdCpuPercent - 5.0) > 1e-9) parts.push('--threshold-cpu', String(cfg.ThresholdCpuPercent));
      if (Math.abs(cfg.ThresholdMemPercent - 10.0) > 1e-9) parts.push('--threshold-mem', String(cfg.ThresholdMemPercent));
      if (Math.abs(cfg.ThresholdLatencyPercent - 15.0) > 1e-9) parts.push('--threshold-latency', String(cfg.ThresholdLatencyPercent));
      if (Math.abs(cfg.BaselineMaxAgeDays - 7.0) > 1e-9) parts.push('--baseline-max-age-days', String(cfg.BaselineMaxAgeDays));
    }
    return parts.join(' ');
  }

  function updateCliPreview() {
    const cfg = buildConfig();
    const signature = JSON.stringify([cfg, $('cfg-auto-compare').checked]);
    if (signature !== state.planConfig) {
      state.planRequest++;
      state.planConfig = signature;
      state.recommendedBaseline = null;
      $('plan-preview-box').hidden = true;
    }
    syncStartButton();
    const mode = $('cfg-command').value;
    $('lbl-baseline').hidden = mode !== 'compare';
    const isRun = mode === 'run';
    $('lbl-save-baseline').hidden = !isRun;
    $('cfg-save-baseline').disabled = !isRun;
    const quick = mode === 'run' && cfg.Profile === 'light' && !cfg.Scenarios.length &&
      cfg.Suites.length === 1 && cfg.Suites[0] === 'performance' && cfg.Module === 'all';
    const full = mode === 'run' && cfg.Profile === 'full' && !cfg.Scenarios.length && cfg.Suites.length === 3;
    $('btn-preset-quick').setAttribute('aria-pressed', String(quick));
    $('btn-preset-full').setAttribute('aria-pressed', String(full));
    $('btn-preset-custom').setAttribute('aria-pressed', String(state.requireScenario || cfg.Scenarios.length > 0));
    $('cli-command-preview').textContent = formatCliFromConfig(cfg);
  }

  function populateBaselineSelect() {
    const bSel = $('cfg-baseline-select');
    if (!bSel) return;
    const prev = bSel.value;
    bSel.replaceChildren();

    const saved = state.baselines || [];
    const discovered = state.capabilities?.DiscoveredTargets || [];

    if (!saved.length && !discovered.length) {
      const emptyOpt = new Option('（暂无可选基线，请在下方手动填写）', '');
      emptyOpt.disabled = true;
      emptyOpt.selected = true;
      bSel.append(emptyOpt);
      return;
    }

    if (saved.length) {
      const grpSaved = document.createElement('optgroup');
      grpSaved.label = '已保存的历史基线';
      for (const b of saved) {
        grpSaved.append(new Option(`${b.Name} · ${D.filename(b.TargetPath)} (v${b.Version})`, b.Name));
      }
      bSel.append(grpSaved);
    }

    if (discovered.length) {
      const grpExe = document.createElement('optgroup');
      grpExe.label = '本地找到的程序版本';
      for (const t of discovered) {
        grpExe.append(new Option(`${t.Label} (v${t.Version}, ${t.Edition})`, t.Path));
      }
      bSel.append(grpExe);
    }

    if (prev && [...bSel.options].some(o => o.value === prev)) {
      bSel.value = prev;
    }
  }

  function renderScenarioPicker() {
    const filter = ($('scenario-search').value || '').trim().toLowerCase();
    const box = $('console-scenario-grid'); box.replaceChildren();
    const capMap = new Map((state.capabilities?.Scenarios || []).map(s => [s.ScenarioId, s]));
    const capsLoaded = state.capabilities !== null;

    for (const s of state.scenarios) {
      const label = D.scenarioLabel(s.Id);
      const catText = categoryZh(s.Category);
      const modText = moduleZh(s.Module);
      const hay = `${s.Id} ${s.Name} ${label} ${s.Category} ${catText} ${s.Module} ${modText}`.toLowerCase();
      if (filter && !hay.includes(filter)) continue;
      const lbl = document.createElement('label'); lbl.className = 'scenario-pick-item';
      const cb = document.createElement('input'); cb.type = 'checkbox'; cb.checked = state.selectedScenarios.has(s.Id);
      cb.onchange = () => {
        if (cb.checked) state.selectedScenarios.add(s.Id);
        else state.selectedScenarios.delete(s.Id);
        updateCliPreview();
      };
      const cap = capMap.get(s.Id);
      const badgeCls = !capsLoaded || !cap ? 'unmeasured'
        : cap?.Status === 'Unsupported' ? 'unsupported'
        : cap?.Status === 'RequiresFlag' ? 'inconclusive'
        : 'pass';
      const badgeText = !capsLoaded ? '检测中' : !cap ? '未检测'
        : cap?.Status === 'Unsupported' ? '不支持'
        : cap?.Status === 'RequiresFlag' ? '需允许操作桌面'
        : '可用';
      const body = document.createElement('div');
      const title = document.createElement('strong'); title.textContent = label; title.title = s.Id;
      const meta = document.createElement('small'); meta.textContent = `${catText} · ${modText}`;
      const stBadge = document.createElement('span'); stBadge.className = 'badge ' + badgeCls; stBadge.textContent = badgeText;
      if (cap?.Reason) stBadge.title = cap.Reason;
      body.append(title, stBadge, meta);
      lbl.append(cb, body);
      box.append(lbl);
    }
  }

  async function loadCapabilities() {
    try {
      const target = $('cfg-target-custom').value.trim() || $('cfg-target-select').value;
      const desktop = $('cfg-desktop').checked;
      const request = ++state.capabilityRequest;
      const caps = await api(`/api/capabilities?desktop=${desktop}` + (target ? `&target=${encodeURIComponent(target)}` : ''));
      if (request !== state.capabilityRequest) return;
      state.capabilities = caps;

      // Populate discovered targets
      const tSel = $('cfg-target-select');
      const prevT = tSel.value;
      tSel.replaceChildren();
      const targets = (caps.DiscoveredTargets || []).filter(t => t.Exists && !t.IsUserProductionPath);
      tSel.append(new Option(targets.length ? '请选择要测试的版本' : '未自动找到程序，请在下方手动填写路径', ''));
      for (const t of targets)
        tSel.append(new Option(`${t.Label} (v${t.Version}, ${t.Edition})`, t.Path));
      if (prevT && targets.some(t => t.Path === prevT)) tSel.value = prevT;
      else if (!target) {
        const preferred = targets.find(t => t.Label === '当前运行版') || (targets.length === 1 ? targets[0] : null);
        if (preferred?.IsSonicRoute && preferred.SupportsNativeControlLikely && preferred.Version)
          tSel.value = preferred.Path;
      }
      // Re-evaluate capability reasons once for the automatically selected target.
      if (!target && tSel.value) {
        updateCliPreview();
        void loadCapabilities();
        return;
      }
      populateBaselineSelect();

      // Environment cards
      const cards = $('env-summary-cards'); cards.replaceChildren();
      const env = caps.Environment || {};
      const ramText = env.TotalPhysicalMemoryMb >= 1024
        ? `${Math.round(env.TotalPhysicalMemoryMb / 1024)} GB 内存`
        : `${env.TotalPhysicalMemoryMb || 0} MB 内存`;
      const summary = [
        ['cpu', env.CpuModel || 'CPU', `${env.LogicalProcessorCount || 0} 线程 · ${ramText}`],
        ['device', `Windows Build ${env.OsBuild || '—'}`, env.SupportsProcessLoopback ? '支持按应用抓取音频' : '系统版本不支持按应用抓取音频'],
        ['wave', `${(caps.AudioEndpoints || []).filter(e => e.Flow === 'Render').length} 个输出 / ${(caps.AudioEndpoints || []).filter(e => e.Flow === 'Capture').length} 个输入`, '可用音频设备'],
        ['shield', `${(caps.Android?.Devices || []).length} 台手机`, caps.Android?.AdbServerReachable ? `ADB 已就绪 (${caps.Android.AdbServerVersion})` : '未检测到运行中的 ADB']
      ];
      for (const [ic, v, sub] of summary) {
        const d = document.createElement('div'); d.className = 'report-fact';
        d.append(I.make(ic, 20));
        const copy = document.createElement('div');
        const st = document.createElement('strong'); st.textContent = v;
        const sp = document.createElement('span'); sp.textContent = sub;
        copy.append(st, sp); d.append(copy); cards.append(d);
      }

      const capBody = $('caps-table-body'); capBody.replaceChildren();
      for (const c of caps.Capabilities || []) {
        const tr = document.createElement('tr');
        const tdSt = document.createElement('td');
        const b = document.createElement('span'); b.className = 'badge ' + (c.Available ? 'pass' : 'unsupported'); b.textContent = c.Available ? '支持' : '暂不支持';
        tdSt.append(b);
        const tdN = document.createElement('td'); tdN.textContent = c.Name;
        const tdD = document.createElement('td'); tdD.textContent = c.Details;
        tr.append(tdN, tdSt, tdD); capBody.append(tr);
      }

      const devBody = $('devices-table-body'); devBody.replaceChildren();
      for (const ep of caps.AudioEndpoints || []) {
        const tr = document.createElement('tr');
        const td1 = document.createElement('td'); td1.textContent = ep.Flow === 'Render' ? '音频输出' : '音频输入';
        const td2 = document.createElement('td'); td2.textContent = ep.Name;
        const td3 = document.createElement('td'); td3.textContent = ep.IsDefaultMultimedia ? '系统默认' : ep.IsVirtualHint ? '虚拟设备' : '可用';
        tr.append(td1, td2, td3); devBody.append(tr);
      }
      for (const d of caps.Android?.Devices || []) {
        const tr = document.createElement('tr');
        const td1 = document.createElement('td'); td1.textContent = `手机 (${d.Transport})`;
        const td2 = document.createElement('td'); td2.textContent = `${d.Model || d.Serial} (${d.Serial})`;
        const td3 = document.createElement('td'); td3.textContent = d.State === 'device' ? '已连接' : d.State;
        tr.append(td1, td2, td3); devBody.append(tr);
      }

      const scBody = $('scenario-caps-body'); scBody.replaceChildren();
      for (const s of caps.Scenarios || []) {
        const tr = document.createElement('tr');
        const td1 = document.createElement('td'); td1.textContent = D.scenarioLabel(s.ScenarioId); td1.title = s.ScenarioId;
        const td2 = document.createElement('td'); td2.textContent = categoryZh(s.Category);
        const td3 = document.createElement('td'); td3.textContent = moduleZh(s.Module);
        const td4 = document.createElement('td');
        const b = document.createElement('span');
        b.className = 'badge ' + (s.Status === 'Supported' ? 'pass' : s.Status === 'RequiresFlag' ? 'inconclusive' : 'unsupported');
        b.textContent = s.Status === 'Supported' ? '可用' : s.Status === 'RequiresFlag' ? '需允许操作桌面' : '不支持';
        td4.append(b);
        const td5 = document.createElement('td'); td5.textContent = s.Reason;
        tr.append(td1, td2, td3, td4, td5); scBody.append(tr);
      }

      renderScenarioPicker();
      updateCliPreview();
    } catch (e) { toast('环境检测失败：' + e.message); }
  }

  async function loadScenarios() {
    state.scenarios = await api('/api/scenarios');
    renderScenarioPicker();
    syncStartButton();
  }

  async function loadJobs() {
    try {
      const jobs = await api('/api/jobs');
      const body = $('jobs-table-body'); body.replaceChildren();
      for (const j of jobs) {
        const stName = jobStateName(j.State);
        const tr = document.createElement('tr');
        const cells = [j.JobId, commandZh(j.Command), jobStateZh(j.State), `${j.ProgressPercent ?? 0}%`, D.filename(j.Target)];
        for (const txt of cells) { const td = document.createElement('td'); td.textContent = String(txt); tr.append(td); }
        const tdAct = document.createElement('td');
        if (j.OutputDirectory && (stName === 'Completed' || stName === 'Partial' || stName === 'Failed')) {
          const btn = document.createElement('button');
          btn.type = 'button';
          btn.className = 'text-button';
          btn.style.marginTop = '0';
          btn.textContent = '查看报告';
          btn.onclick = () => openReportDirectory(j.OutputDirectory);
          tdAct.append(btn);
        }
        tr.append(tdAct); body.append(tr);
      }
      const running = jobs.find(j => j.JobId === state.activeJobId && isActiveState(j.State)) ||
        jobs.find(j => isActiveState(j.State));
      if (running) {
        updateMonitorJob(running);
      } else if (state.activeJobId) {
        const active = jobs.find(j => j.JobId === state.activeJobId);
        if (active) {
          updateMonitorJob(active);
        } else {
          // Keep optimistic running state while a newly accepted job is initializing on disk
          syncStartButton();
        }
      } else {
        state.isJobRunning = false;
        syncStartButton();
      }
    } catch (e) { toast('加载任务列表失败: ' + e.message); }
  }

  function appendLogLine(line) {
    state.logLines.push(String(line ?? ''));
    if (state.logLines.length > MAX_LOG_LINES) {
      state.logLines.splice(0, state.logLines.length - MAX_LOG_LINES);
    }
    const box = $('mon-logs');
    box.textContent = state.logLines.join('\n');
    box.scrollTop = box.scrollHeight;
  }

  function updateMonitorJob(job) {
    const stName = jobStateName(job.State);
    const running = isActiveState(job.State);
    if (state.activeJobId !== job.JobId) {
      resetLiveSeries();
      state.logLines = [];
      $('mon-logs').textContent = '';
      $('mon-result-summary').hidden = true;
    }
    if (running && job.CurrentScenario) {
      const key = JSON.stringify([job.CurrentScenario, job.CurrentSide || '', job.CurrentRound ?? null]);
      if (state.liveKey !== key) resetLiveSeries(key);
    }
    state.activeJobId = job.JobId;
    state.isJobRunning = running;
    syncStartButton();

    $('live-pill').hidden = !running;
    const stepLabel = job.CurrentScenario ? D.scenarioLabel(job.CurrentScenario) : phaseZh(job.CurrentPhase || stName);
    $('mon-title').textContent = `${commandZh(job.Command)} · ${D.filename(job.Target)}（${stepLabel}）`;
    $('mon-job-id').textContent = job.JobId;
    $('mon-state').textContent = stName === 'Completed' ? '已完成' : jobStateZh(stName);
    $('mon-state').className = 'badge ' + (stName === 'Running' ? 'measured' : stName === 'Completed' ? 'measured' : stName === 'Failed' ? 'error' : 'inconclusive');
    const pct = D.num(job.ProgressPercent);
    const bounded = pct === null ? null : Math.min(100, Math.max(0, pct));
    if (bounded === null) $('mon-progress').removeAttribute('aria-valuenow');
    else $('mon-progress').setAttribute('aria-valuenow', String(bounded));
    $('mon-progress-bar').style.width = (bounded ?? 0) + '%';
    const sideText = job.CurrentSide === 'Baseline' ? ' · 旧版 A' : job.CurrentSide === 'Candidate' ? ' · 新版 B' : (job.CurrentSide ? ' · ' + job.CurrentSide : '');
    $('mon-meta').textContent = `已完成 ${job.CompletedSteps ?? 0}/${job.TotalSteps ?? 0} 步（${bounded === null ? '—' : bounded + '%'}） · 第 ${job.CurrentRound ?? 0}/${job.TotalRounds ?? 0} 轮 · ${phaseZh(job.CurrentPhase)}${sideText} · 保存位置：${job.OutputDirectory || '—'}`;

    const verdict = $('mon-verdict');
    verdict.hidden = running;
    verdict.textContent = running ? ''
      : '测试结论：' + verdictZh(job.Verdict) + (job.ExitCode && job.ExitCode !== 0 ? '（状态码 ' + job.ExitCode + '）' : '');
    const errBox = $('mon-error');
    if (job.ErrorMessage) {
      errBox.textContent = '错误信息：' + job.ErrorMessage;
      errBox.hidden = false;
    } else {
      errBox.textContent = '';
      errBox.hidden = true;
    }

    $('btn-cancel-job').hidden = !running;
    $('btn-cancel-job').disabled = !running || state.cancelingJobId === job.JobId;
    const finished = isTerminalState(job.State);
    const canOpenReport = finished && Boolean(job.OutputDirectory) &&
      (Boolean(job.ReportHtmlPath) || stName === 'Completed' || stName === 'Partial');
    $('btn-open-job-report').hidden = !canOpenReport;
    $('btn-open-job-report').disabled = !canOpenReport;
    $('btn-open-job-report').onclick = canOpenReport ? () => openReportDirectory(job.OutputDirectory) : null;
    $('btn-run-again').hidden = !finished;
    if (canOpenReport && state.presentedJobId === job.JobId && state.visibleTab === 'monitor')
      void loadMonitorSummary(job);

    if (Array.isArray(job.RecentLogs) && job.RecentLogs.length) {
      state.logLines = job.RecentLogs.slice(-MAX_LOG_LINES);
      const box = $('mon-logs');
      box.textContent = state.logLines.join('\n');
      box.scrollTop = box.scrollHeight;
    }
  }

  function scheduleLiveCharts() {
    if (state.visibleTab !== 'monitor' || !$('monitor-details').open || document.hidden || state.renderTimer !== null) return;
    state.renderTimer = setTimeout(() => {
      state.renderTimer = null;
      if (state.visibleTab === 'monitor' && $('monitor-details').open && !document.hidden) renderLiveCharts();
    }, 250);
  }

  function resetLiveSeries(key = null) {
    state.liveKey = key;
    state.livePoints = [];
    $('mon-cpu-now').textContent = '—';
    $('mon-mem-now').textContent = '—';
    scheduleLiveCharts();
  }

  function closeSse() {
    if (state.eventSource) {
      try { state.eventSource.close(); } catch {}
      state.eventSource = null;
    }
  }

  function connectSse() {
    closeSse();
    if (state.shuttingDown) return;
    const es = new EventSource(`/api/events?token=${encodeURIComponent(TOKEN)}`);
    state.eventSource = es;

    es.onopen = () => { state.sseErrorCount = 0; };
    es.addEventListener('connected', () => { state.sseErrorCount = 0; });
    es.onerror = () => {
      if (state.shuttingDown) { closeSse(); return; }
      state.sseErrorCount++;
      if (state.sseErrorCount >= MAX_SSE_ERRORS) {
        closeSse();
        toast('实时进度连接已断开，已暂停自动重连；刷新页面可恢复。');
      }
    };

    es.addEventListener('job_status', ev => {
      try {
        const job = JSON.parse(ev.data);
        if (job.JobId === state.activeJobId || (!state.isJobRunning && isActiveState(job.State))) {
          updateMonitorJob(job);
        }
        if (isTerminalState(job.State)) {
          loadJobs();
        }
      } catch {}
    });

    es.addEventListener('job_log', ev => {
      try {
        const entry = JSON.parse(ev.data);
        if (!state.activeJobId || entry.jobId !== state.activeJobId) return;
        appendLogLine(entry.message);
      } catch {}
    });

    es.addEventListener('live_sample', ev => {
      try {
        const data = JSON.parse(ev.data);
        if (!state.isJobRunning || !state.activeJobId || data.jobId !== state.activeJobId) return;
        const scope = state.liveKey ? JSON.parse(state.liveKey) : null;
        if (!scope || (data.scenario && data.scenario !== scope[0]) ||
            (data.side && scope[1] && data.side !== scope[1])) return;
        const m = data.metric;
        if (!m) return;
        state.livePoints.push(m);
        if (state.livePoints.length > 80) state.livePoints.shift();
        const cpu = D.num(m.CpuPercentPerCore);
        const mem = D.num(m.PrivateMb);
        $('mon-cpu-now').textContent = cpu === null ? '—' : `${cpu.toFixed(1)}%`;
        $('mon-mem-now').textContent = mem === null ? '—' : `${mem.toFixed(1)} MB`;
        scheduleLiveCharts();
      } catch {}
    });
  }

  async function loadHistory() {
    try {
      state.history = await api('/api/history');
      renderHistory();
    } catch (e) { toast('加载历史记录失败: ' + e.message); }
  }

  function renderHistory() {
    const q = ($('history-search').value || '').trim().toLowerCase();
    const vf = $('history-verdict-filter').value;
    const kf = $('history-kind-filter').value;
    const body = $('history-table-body'); body.replaceChildren();
    for (const h of state.history) {
      if (vf !== 'all' && h.Verdict !== vf) continue;
      if (kf !== 'all' && h.Kind !== kf) continue;
      if (q && !`${h.Id} ${h.Title} ${h.Target} ${h.Directory}`.toLowerCase().includes(q)) continue;
      const tr = document.createElement('tr');
      const dt = new Date(h.TimestampUtc).toLocaleString('zh-CN', { hour12: false });
      const catNames = (h.Categories || []).map(categoryZh).join('、') || '—';
      const vals = [dt, h.Title || h.Id, h.Kind === 'comparison' ? '版本对比' : '单版本', catNames, `${h.ScenarioCount} 项 / ${h.RunCount} 次`];
      for (const v of vals) { const td = document.createElement('td'); td.textContent = v; tr.append(td); }
      const tdV = document.createElement('td');
      const b = document.createElement('span'); b.className = 'badge ' + h.Verdict; b.textContent = verdictZh(h.Verdict || 'measured');
      tdV.append(b);
      const tdR = document.createElement('td'); tdR.textContent = h.ReviewStatus === 'complete' ? '已生成' : '未生成';
      const tdA = document.createElement('td');
      const btn = document.createElement('button'); btn.type = 'button'; btn.className = 'action-btn'; btn.textContent = '查看报告';
      btn.onclick = () => openReportDirectory(h.Directory);
      tdA.append(btn);
      tr.append(tdV, tdR, tdA); body.append(tr);
    }
    if (!body.children.length) {
      const tr = document.createElement('tr'), td = document.createElement('td'); td.colSpan = 8; td.className = 'muted'; td.textContent = '还没有匹配的测试记录。';
      tr.append(td); body.append(tr);
    }
  }

  function closeBaselineModal() {
    $('baseline-detail-modal').hidden = true;
  }

  async function openBaselineDetail(name) {
    try {
      const detail = await api(`/api/baselines/${encodeURIComponent(name)}`);
      $('baseline-detail-title').textContent = `基线详情 · ${detail.Name || name}`;
      $('baseline-detail-meta').textContent = `程序：${detail.TargetPath || '—'} · 版本：${detail.Version || '—'} · 文件指纹：${(detail.ExeSha256 || '').slice(0, 16) || '—'}`;
      $('baseline-detail-json').textContent = JSON.stringify(detail, null, 2);
      $('baseline-detail-modal').hidden = false;
    } catch (e) { toast('读取基线详情失败：' + e.message); }
  }

  async function loadBaselines() {
    try {
      state.baselines = await api('/api/baselines');
      populateBaselineSelect();
      const body = $('baselines-table-body'); body.replaceChildren();
      for (const b of state.baselines) {
        const tr = document.createElement('tr');
        const vals = [b.Name, `${D.filename(b.TargetPath)} (v${b.Version})`, 'v' + b.SchemaVersion, new Date(b.SavedUtc).toLocaleString('zh-CN', { hour12: false }), Object.keys(b.Scenarios || {}).length];
        for (const v of vals) { const td = document.createElement('td'); td.textContent = String(v); tr.append(td); }
        const tdA = document.createElement('td'); tdA.className = 'export-bar';

        const detailBtn = document.createElement('button'); detailBtn.type = 'button'; detailBtn.className = 'action-btn'; detailBtn.textContent = '查看详情';
        detailBtn.onclick = () => openBaselineDetail(b.Name);

        const useBtn = document.createElement('button'); useBtn.type = 'button'; useBtn.className = 'action-btn primary'; useBtn.textContent = '设为对比基线';
        useBtn.onclick = () => {
          $('cfg-command').value = 'compare';
          $('cfg-baseline-custom').value = b.Name;
          updateCliPreview();
          switchTab('console');
          toast(`已将 "${b.Name}" 设为对比基线，点击「开始测试」即可对比`);
        };

        const delBtn = document.createElement('button'); delBtn.type = 'button'; delBtn.className = 'action-btn danger'; delBtn.textContent = '删除';
        delBtn.onclick = async () => {
          if (!window.confirm(`确认删除基线 "${b.Name}"？删除后无法恢复。`)) return;
          try {
            await api(`/api/baselines/${encodeURIComponent(b.Name)}`, { method: 'DELETE' });
            toast(`已删除基线 "${b.Name}"`);
            loadBaselines();
          } catch (e) { toast('删除基线失败：' + e.message); }
        };
        tdA.append(detailBtn, useBtn, delBtn); tr.append(tdA); body.append(tr);
      }
      if (!body.children.length) {
        const tr = document.createElement('tr'), td = document.createElement('td'); td.colSpan = 6; td.className = 'muted'; td.textContent = '还没有保存过基线。在「开始测试」的高级设置中填写「测完后存为历史基线」，跑完测试就会自动存到这里。';
        tr.append(td); body.append(tr);
      }
    } catch (e) { toast('加载基线失败: ' + e.message); }
  }

  async function loadMonitorSummary(job) {
    const box = $('mon-result-summary');
    if (state.monitorReport?.jobId === job.JobId) {
      box.hidden = false;
      return;
    }
    const pending = { jobId: job.JobId, dir: job.OutputDirectory, model: null };
    state.monitorReport = pending;
    box.hidden = false;
    box.textContent = '正在整理本次结果…';
    try {
      const model = D.normalize(await api(`/api/report?dir=${encodeURIComponent(pending.dir)}`), pending.dir);
      if (state.monitorReport !== pending || state.activeJobId !== job.JobId) return;
      pending.model = model;
      const runs = model.runs.filter(run => run.side === 'Candidate');
      const measured = runs.filter(run => run.status === 'measured');
      const unsupCount = runs.filter(run => run.status === 'unsupported').length;
      const incCount = runs.filter(run => ['inconclusive', 'notrun'].includes(run.status)).length;
      const line = document.createElement('p');
      const summaryParts = [`有效完成 ${measured.length}/${runs.length} 轮`];
      if (unsupCount) summaryParts.push(`不支持 ${unsupCount} 轮`);
      if (incCount) summaryParts.push(`未完成或数据不足 ${incCount} 轮`);
      line.textContent = summaryParts.join(' · ');
      box.replaceChildren(line);
      if (model.demo) return;
      function add(text) {
        const el = document.createElement('p');
        el.textContent = text;
        box.append(el);
      }
      const clock = model.environment?.Calibration;
      add([model.isAaControl ? '同版本重复测试' : model.kind === 'run' ? '单版本测试' : '版本对比',
        clock?.Consistent === false ? '计时校准有偏差' : '',
        model.partial ? '中途已取消' : '', model.status === 'inconclusive' ? '结果待确认' : '',
        model.profile === 'Light' ? '快速摸底' : ''].filter(Boolean).join(' · '));
      for (const sc of model.scenarios) {
        const m = sc.candidate;
        const items = [];
        const lat = sc.candidateLatency;
        const primary = lat?.Series?.find(s => s.Name === lat.PrimaryMetricName);
        if (primary?.ValidSampleCount > 0) {
          const n = primary.ValidSampleCount;
          items.push('中位耗时 ' + primary.P50.toFixed(2) + ' ms',
            '有效 ' + n + '/' + (n + primary.DroppedSampleCount) + ' 次', D.methodLabel(primary.Method));
        }
        if (m?.HasProcessCounters && !sc.unsupported) {
          const cpu = m.RoundDispersion?.CpuMsPerSecond;
          items.push('CPU ' + (cpu?.Mean ?? m.CpuTimePerSecondMs).toFixed(1) + ' ms/s' +
            (cpu ? '（范围 ' + cpu.Min.toFixed(1) + '–' + cpu.Max.toFixed(1) + '）' : ''),
            '独占内存 ' + (m.PrivateBytes.Mean / 1048576).toFixed(1) + ' MB',
            '总内存 ' + (m.WorkingSetBytes.Mean / 1048576).toFixed(1) + ' MB',
            '线程 ' + m.ThreadCount.Mean.toFixed(0), '句柄 ' + m.HandleCount.Mean.toFixed(0));
          if (Object.values(m.RoundDispersion || {}).some(d => d.OutlierFlag)) items.push('个别轮次波动较大');
        }
        const issue = runs.find(run => run.scenarioId === sc.id && run.status !== 'measured');
        if (issue) items.push(issue.error || verdictZh(issue.status));
        if (sc.verdict === 'regression' && !model.isAaControl) items.push('性能变差');
        add([sc.name, ...items].join(' · '));
      }
    } catch {
      if (state.monitorReport === pending && state.activeJobId === job.JobId)
        box.textContent = '摘要加载失败，请点击「查看详细报告」。';
    }
  }

  async function openReportDirectory(dir) {
    try {
      const model = state.monitorReport?.dir === dir && state.monitorReport.model
        ? state.monitorReport.model : D.normalize(await api(`/api/report?dir=${encodeURIComponent(dir)}`), dir);
      if (!state.reportRenderer)
        state.reportRenderer = window.BenchmarkWorkspace.createReportRenderer($('embedded-report-root'));
      state.reportRenderer.setModel(model);
      switchTab('report');
    } catch (e) { toast('加载报告失败: ' + e.message); }
  }

  // Event wiring
  I.set('studio-brand-mark', 'wave', 20);
  initTheme();
  for (const btn of document.querySelectorAll('[data-studio-tab]'))
    btn.onclick = () => switchTab(btn.dataset.studioTab);

  const previewControlIds = [
    'cfg-command', 'cfg-profile', 'cfg-target-select', 'cfg-target-custom',
    'cfg-baseline-select', 'cfg-baseline-custom', 'cfg-module', 'cfg-output',
    'cfg-rounds', 'cfg-duration', 'cfg-warmup', 'cfg-interval', 'cfg-iterations',
    'cfg-concurrency', 'cfg-load-scale', 'cfg-rule-count', 'cfg-args',
    'cfg-device', 'cfg-host', 'cfg-save-baseline', 'cfg-desktop', 'cfg-csv',
    'cfg-threshold-cpu', 'cfg-threshold-mem', 'cfg-threshold-latency',
    'cfg-baseline-max-age-days', 'cfg-timeout', 'cfg-auto-compare'
  ];
  for (const id of previewControlIds) {
    const node = $(id);
    if (!node) continue;
    node.addEventListener('change', updateCliPreview);
    node.addEventListener('input', updateCliPreview);
  }

  // Re-probe capabilities when target or desktop interaction toggle changes
  $('cfg-target-select').addEventListener('change', loadCapabilities);
  $('cfg-command').addEventListener('change', () => {
    if ($('cfg-command').value === 'compare') void loadBaselines();
  });
  $('cfg-desktop').addEventListener('change', loadCapabilities);
  let targetProbeTimer = null;
  $('cfg-target-custom').addEventListener('change', () => {
    clearTimeout(targetProbeTimer);
    targetProbeTimer = setTimeout(loadCapabilities, 250);
  });

  for (const cb of document.querySelectorAll('.cfg-suite')) cb.onchange = updateCliPreview;
  $('scenario-search').oninput = renderScenarioPicker;
  $('btn-clear-scenarios').onclick = () => { state.selectedScenarios.clear(); renderScenarioPicker(); updateCliPreview(); };
  $('btn-copy-cli').onclick = async () => {
    const cmd = $('cli-command-preview').textContent;
    try { await navigator.clipboard.writeText(cmd); toast('已复制命令行'); } catch { toast('请手动复制命令行内容'); }
  };
  $('btn-preview-plan').onclick = async () => {
    try {
      const request = ++state.planRequest;
      const res = await api('/api/plan', { method: 'POST', body: JSON.stringify(buildConfig()) });
      if (request !== state.planRequest) return;
      $('cli-command-preview').textContent = res.cliCommand;
      $('plan-preview-box').hidden = false;
      $('plan-preview-json').textContent = JSON.stringify(res.plan, null, 2);
      const plan = res.plan;
      const pre = Array.isArray(plan.Preconditions) ? plan.Preconditions : [];
      const supported = pre.filter(x => x.Status === 'Supported').length;
      const plannedTime = D.num(plan.PlannedSecondsExcludingStartupReadinessAndWorkloadOverruns);
      $('plan-overview').textContent = [
        '共 ' + (plan.Rounds ?? '—') + ' 轮',
        '可运行 ' + supported + '/' + pre.length + ' 项',
        '预计耗时约 ' + (plannedTime === null ? '—' : plannedTime.toFixed(1) + ' 秒（不含启动时间）')
      ].join(' · ');
      const baseline = res.baselineRecommendation;
      state.recommendedBaseline = baseline || null;
      syncStartButton();
      const fact = $('plan-baseline-guidance');
      const use = $('btn-use-plan-baseline');
      fact.hidden = !res.baselineMessage;
      fact.textContent = res.baselineMessage || '';
      use.hidden = !baseline?.Name;
      use.onclick = baseline?.Name ? () => {
        $('cfg-command').value = 'compare';
        $('cfg-baseline-custom').value = baseline.Name;
        $('cfg-rounds').value = plan.Rounds;
        updateCliPreview();
        toast('已填入推荐基线，点击「开始测试」即可对比。');
      } : null;
      toast('已生成测试计划预览（尚未启动程序）');
    } catch (e) { toast('预览失败：' + e.message); }
  };
  function applyPreset(kind) {
    state.requireScenario = kind === 'custom';
    $('cfg-command').value = 'run';
    $('cfg-profile').value = { quick: 'light', full: 'full', custom: 'custom' }[kind];
    $('cfg-module').value = 'all';
    state.selectedScenarios.clear();
    for (const cb of document.querySelectorAll('.cfg-suite')) cb.checked = kind === 'full' || cb.value === 'performance';
    for (const id of ['cfg-rounds', 'cfg-duration', 'cfg-warmup', 'cfg-interval', 'cfg-iterations',
      'cfg-concurrency', 'cfg-load-scale', 'cfg-rule-count', 'cfg-timeout', 'cfg-save-baseline', 'cfg-output'])
      $(id).value = '';
    if (kind === 'quick') $('cfg-rounds').value = '3';
    const desktopWasEnabled = $('cfg-desktop').checked;
    $('cfg-desktop').checked = false;
    $('preset-guidance').textContent = {
      quick: '快速测试：测 3 轮，包含启动、后台待机和 10 条规则负载，适合快速摸底。',
      full: '完整测试：包含性能、稳定性和延迟测试；缺少设备或权限的项目会自动跳过并注明原因。',
      custom: '专项测试：请在下方勾选需要单独测试的项目。'
    }[kind];
    renderScenarioPicker();
    updateCliPreview();
    $('studio-scenarios').open = kind === 'custom';
    if (kind === 'custom') $('scenario-search').focus();
    if (desktopWasEnabled) loadCapabilities();
  }

  $('btn-preset-quick').onclick = () => applyPreset('quick');
  $('btn-preset-full').onclick = () => applyPreset('full');
  $('btn-preset-custom').onclick = () => applyPreset('custom');
  $('cfg-profile').addEventListener('change', () => {
    if ($('cfg-profile').value !== 'custom') state.requireScenario = false;
    updateCliPreview();
  });
  $('btn-host-smoke').onclick = () => startJob({
    Command: 'run', Profile: 'light', Scenarios: ['tool_self_overhead'], AllowDesktopInteraction: false
  });
  $('btn-start-job').onclick = () => {
    const config = buildConfig();
    if (!startReadiness(config)) void startJob(config, true);
  };
  $('btn-finish-scenarios').onclick = () => $('btn-start-job').disabled
    ? $('cfg-target-select').focus() : $('btn-start-job').focus();
  $('btn-run-again').onclick = () => {
    switchTab('console');
    ($('btn-start-job').disabled ? $('cfg-target-select') : $('btn-start-job')).focus();
  };
  $('monitor-details').addEventListener('toggle', scheduleLiveCharts);

  async function startJob(config, allowRecommendation = false) {
    if (state.isSubmittingJob || state.isJobRunning) return;
    state.isSubmittingJob = true;
    syncStartButton();
    try {
      resetLiveSeries();
      state.logLines = [];
      $('mon-logs').textContent = '';
      $('mon-error').hidden = true;
      $('mon-verdict').hidden = true;
      $('mon-result-summary').hidden = true;
      state.monitorReport = null;
      const signature = state.planConfig;
      if (allowRecommendation && $('cfg-auto-compare').checked && config.Command === 'run'
          && config.Target && !config.SaveBaseline && !config.GenericArgs
          && (config.Rounds === null ? config.Profile !== 'light' : config.Rounds >= 5)) {
        // Refresh on Start rather than executing a preview's potentially expired recommendation.
        const preflight = await api('/api/plan', { method: 'POST', body: JSON.stringify(config) }).catch(() => null);
        if (signature !== state.planConfig)
          throw new Error('开始前配置发生了变化，请再点一次「开始测试」。');
        if (preflight?.baselineRecommendation?.Name && preflight.plan?.Rounds >= 5) {
          const baseline = preflight.baselineRecommendation;
          config = { ...config, Command: 'compare', Target: null, Candidate: config.Target,
            Baseline: baseline.Name, Rounds: preflight.plan.Rounds };
          toast('已自动匹配历史基线：' + baseline.Version);
        }
      }
      const res = await api('/api/jobs/start', { method: 'POST', body: JSON.stringify(config) });
      if (state.activeJobId !== res.jobId) resetLiveSeries();
      state.activeJobId = res.jobId;
      state.presentedJobId = res.jobId;
      state.isJobRunning = true;
      toast('测试已开始');
      switchTab('monitor');
    } catch (e) {
      toast('启动失败：' + e.message);
    } finally {
      state.isSubmittingJob = false;
      syncStartButton();
    }
  }
  $('btn-cancel-job').onclick = async () => {
    if (!state.activeJobId || !state.isJobRunning || $('btn-cancel-job').disabled) return;
    const jobId = state.activeJobId;
    state.cancelingJobId = jobId;
    $('btn-cancel-job').disabled = true;
    try {
      const res = await api(`/api/jobs/${encodeURIComponent(jobId)}/cancel`, { method: 'POST' });
      toast(res.message);
    } catch (e) {
      if (state.cancelingJobId === jobId) state.cancelingJobId = null;
      $('btn-cancel-job').disabled = !state.isJobRunning;
      toast('取消失败: ' + e.message);
    }
  };
  $('btn-refresh-caps').onclick = loadCapabilities;
  $('btn-refresh-history').onclick = loadHistory;
  $('btn-refresh-baselines').onclick = loadBaselines;
  $('history-search').oninput = renderHistory;
  $('history-verdict-filter').onchange = renderHistory;
  $('history-kind-filter').onchange = renderHistory;

  $('btn-close-baseline-modal').onclick = closeBaselineModal;
  $('baseline-detail-modal').addEventListener('click', ev => {
    if (ev.target === $('baseline-detail-modal')) closeBaselineModal();
  });
  document.addEventListener('keydown', ev => {
    if (ev.key === 'Escape' && !$('baseline-detail-modal').hidden) closeBaselineModal();
  });

  $('studio-shutdown').onclick = async () => {
    state.shuttingDown = true;
    closeSse();
    try {
      await api('/api/shutdown', { method: 'POST' });
      toast('已关闭测试工具，现在可以关闭此页面。');
    } catch {}
  };
  window.addEventListener('pagehide', () => { state.shuttingDown = true; closeSse(); });
  window.addEventListener('beforeunload', () => { state.shuttingDown = true; closeSse(); });

  document.addEventListener('visibilitychange', scheduleLiveCharts);
  updateCliPreview();
  connectSse();
  loadScenarios().then(() => Promise.all([loadCapabilities(), loadJobs()]))
    .catch(e => toast('加载场景失败: ' + e.message));
})();
