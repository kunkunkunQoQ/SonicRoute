(function () {
  'use strict';
  const TOKEN = window.__BENCHMARKLAB_TOKEN__ || '';
  const D = window.BenchmarkData;
  const I = window.BenchmarkIcons;
  const C = window.BenchmarkCharts;
  const $ = id => document.getElementById(id);

  const JOB_STATES = ['Pending', 'Running', 'Completed', 'Failed', 'Canceled', 'Partial'];
  const MAX_LOG_LINES = 500;
  const MAX_SSE_ERRORS = 5;

  function jobStateName(val) {
    if (typeof val === 'number') return JOB_STATES[val] || 'Failed';
    return String(val || 'Pending');
  }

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
    logLines: [],
    history: [],
    baselines: [],
    reportRenderer: null,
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

  function syncStartButton() {
    const btn = $('btn-start-job');
    if (!btn) return;
    btn.disabled = state.isSubmittingJob || state.isJobRunning;
    btn.textContent = state.isSubmittingJob ? '正在提交...'
      : state.isJobRunning ? '任务执行中...'
      : '开始执行测试';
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
    if (tab === 'history') loadHistory();
    if (tab === 'compare') loadBaselines();
    if (tab === 'monitor') {
      loadJobs();
      renderLiveCharts();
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
    const mode = $('cfg-command').value;
    $('lbl-baseline').hidden = mode !== 'compare';
    const isRun = mode === 'run';
    $('lbl-save-baseline').hidden = !isRun;
    $('cfg-save-baseline').disabled = !isRun;
    $('cli-command-preview').textContent = formatCliFromConfig(buildConfig());
  }

  function populateBaselineSelect() {
    const bSel = $('cfg-baseline-select');
    if (!bSel) return;
    const prev = bSel.value;
    bSel.replaceChildren();

    const saved = state.baselines || [];
    const discovered = state.capabilities?.DiscoveredTargets || [];

    if (!saved.length && !discovered.length) {
      const emptyOpt = new Option('（暂无可用基线，请在下方输入路径或名称）', '');
      emptyOpt.disabled = true;
      emptyOpt.selected = true;
      bSel.append(emptyOpt);
      return;
    }

    if (saved.length) {
      const grpSaved = document.createElement('optgroup');
      grpSaved.label = '已保存的历史基线 (BaselineStore)';
      for (const b of saved) {
        grpSaved.append(new Option(`${b.Name} · ${D.filename(b.TargetPath)} (v${b.Version})`, b.Name));
      }
      bSel.append(grpSaved);
    }

    if (discovered.length) {
      const grpExe = document.createElement('optgroup');
      grpExe.label = '工作区发现的可执行文件';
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
      const hay = `${s.Id} ${s.Name} ${s.Category} ${s.Module}`.toLowerCase();
      if (filter && !hay.includes(filter)) continue;
      const lbl = document.createElement('label'); lbl.className = 'scenario-pick-item';
      const cb = document.createElement('input'); cb.type = 'checkbox'; cb.checked = state.selectedScenarios.has(s.Id);
      cb.onchange = () => {
        if (cb.checked) state.selectedScenarios.add(s.Id);
        else state.selectedScenarios.delete(s.Id);
        updateCliPreview();
      };
      const cap = capMap.get(s.Id);
      const badgeCls = !capsLoaded ? 'unmeasured'
        : cap?.Status === 'Unsupported' ? 'unsupported'
        : cap?.Status === 'RequiresFlag' ? 'inconclusive'
        : 'pass';
      const badgeText = !capsLoaded ? '检测中'
        : cap?.Status === 'Unsupported' ? '不支持'
        : cap?.Status === 'RequiresFlag' ? '需桌面权限'
        : '支持';
      const body = document.createElement('div');
      const title = document.createElement('strong'); title.textContent = D.scenarioLabel(s.Id);
      const meta = document.createElement('small'); meta.textContent = `${s.Id} · ${s.Category} · ${s.Module}`;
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
      const caps = await api(`/api/capabilities?desktop=${desktop}` + (target ? `&target=${encodeURIComponent(target)}` : ''));
      state.capabilities = caps;

      // Populate discovered targets
      const tSel = $('cfg-target-select');
      const prevT = tSel.value;
      tSel.replaceChildren();
      const targets = caps.DiscoveredTargets || [];
      if (!targets.length) {
        const opt = new Option('（未自动发现可执行文件，请在下方输入路径）', '');
        opt.disabled = true;
        opt.selected = true;
        tSel.append(opt);
      } else {
        for (const t of targets) {
          tSel.append(new Option(`${t.Label} (v${t.Version}, ${t.Edition})`, t.Path));
        }
        if (prevT && [...tSel.options].some(o => o.value === prevT)) tSel.value = prevT;
      }
      populateBaselineSelect();

      // Environment cards
      const cards = $('env-summary-cards'); cards.replaceChildren();
      const env = caps.Environment || {};
      const summary = [
        ['cpu', env.CpuModel || 'CPU', `${env.LogicalProcessorCount || 0} 逻辑核 · ${env.TotalPhysicalMemoryMb || 0} MB RAM`],
        ['device', `Build ${env.OsBuild || '—'}`, env.SupportsProcessLoopback ? '支持 Process_Loopback' : '不支持 Process_Loopback'],
        ['wave', `${(caps.AudioEndpoints || []).filter(e => e.Flow === 'Render').length} 播放 / ${(caps.AudioEndpoints || []).filter(e => e.Flow === 'Capture').length} 采集`, 'Windows 活动音频端点'],
        ['shield', `${(caps.Android?.Devices || []).length} 台 ADB 设备`, caps.Android?.AdbServerReachable ? `ADB ${caps.Android.AdbServerVersion}` : 'ADB 未运行 (只读)']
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
        const b = document.createElement('span'); b.className = 'badge ' + (c.Available ? 'pass' : 'unsupported'); b.textContent = c.Available ? '支持' : '未满足';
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
        const td3 = document.createElement('td'); td3.textContent = ep.IsDefaultMultimedia ? '系统默认' : ep.IsVirtualHint ? '虚拟/辅助端点' : '活动';
        tr.append(td1, td2, td3); devBody.append(tr);
      }
      for (const d of caps.Android?.Devices || []) {
        const tr = document.createElement('tr');
        const td1 = document.createElement('td'); td1.textContent = `Android (${d.Transport})`;
        const td2 = document.createElement('td'); td2.textContent = `${d.Serial} ${d.Model}`;
        const td3 = document.createElement('td'); td3.textContent = d.State;
        tr.append(td1, td2, td3); devBody.append(tr);
      }

      const scBody = $('scenario-caps-body'); scBody.replaceChildren();
      for (const s of caps.Scenarios || []) {
        const tr = document.createElement('tr');
        const td1 = document.createElement('td'); td1.textContent = s.ScenarioId;
        const td2 = document.createElement('td'); td2.textContent = s.Category;
        const td3 = document.createElement('td'); td3.textContent = s.Module;
        const td4 = document.createElement('td');
        const b = document.createElement('span'); b.className = 'badge ' + (s.Status === 'Supported' ? 'pass' : s.Status === 'RequiresFlag' ? 'inconclusive' : 'unsupported'); b.textContent = s.Status;
        td4.append(b);
        const td5 = document.createElement('td'); td5.textContent = s.Reason;
        tr.append(td1, td2, td3, td4, td5); scBody.append(tr);
      }

      renderScenarioPicker();
      updateCliPreview();
    } catch (e) { toast('能力检测失败: ' + e.message); }
  }

  async function loadScenarios() {
    state.scenarios = await api('/api/scenarios');
    renderScenarioPicker();
  }

  async function loadJobs() {
    try {
      const jobs = await api('/api/jobs');
      const body = $('jobs-table-body'); body.replaceChildren();
      for (const j of jobs) {
        const stName = jobStateName(j.State);
        const tr = document.createElement('tr');
        const cells = [j.JobId, j.Command, stName, `${j.ProgressPercent ?? 0}%`, D.filename(j.Target)];
        for (const txt of cells) { const td = document.createElement('td'); td.textContent = String(txt); tr.append(td); }
        const tdAct = document.createElement('td');
        if (j.OutputDirectory && (stName === 'Completed' || stName === 'Partial' || stName === 'Failed')) {
          const btn = document.createElement('button');
          btn.type = 'button';
          btn.className = 'text-button';
          btn.style.marginTop = '0';
          btn.textContent = '打开报告';
          btn.onclick = () => openReportDirectory(j.OutputDirectory);
          tdAct.append(btn);
        }
        tr.append(tdAct); body.append(tr);
      }
      const running = jobs.find(j => isActiveState(j.State));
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
    state.activeJobId = job.JobId;
    state.isJobRunning = running;
    syncStartButton();

    $('live-pill').hidden = !running;
    $('mon-title').textContent = `${String(job.Command || 'run').toUpperCase()} · ${D.filename(job.Target)} (${job.CurrentScenario || job.CurrentPhase || stName})`;
    $('mon-job-id').textContent = job.JobId;
    $('mon-state').textContent = stName;
    $('mon-state').className = 'badge ' + (stName === 'Running' ? 'measured' : stName === 'Completed' ? 'pass' : stName === 'Failed' ? 'error' : 'inconclusive');
    $('mon-progress-bar').style.width = (D.num(job.ProgressPercent) ?? 0) + '%';
    $('mon-meta').textContent = `进度 ${job.CompletedSteps ?? 0}/${job.TotalSteps ?? 0} (${job.ProgressPercent ?? 0}%) · 轮次 ${job.CurrentRound ?? 0}/${job.TotalRounds ?? 0} · 阶段 ${job.CurrentPhase || '—'} · 输出 ${job.OutputDirectory || '—'}`;

    const errBox = $('mon-error');
    if (job.ErrorMessage) {
      errBox.textContent = '执行错误: ' + job.ErrorMessage;
      errBox.hidden = false;
    } else {
      errBox.textContent = '';
      errBox.hidden = true;
    }

    $('btn-cancel-job').disabled = !running;
    const canOpenReport = !running && Boolean(job.OutputDirectory) && stName !== 'Canceled';
    $('btn-open-job-report').disabled = !canOpenReport;
    $('btn-open-job-report').onclick = canOpenReport ? () => openReportDirectory(job.OutputDirectory) : null;

    if (Array.isArray(job.RecentLogs) && job.RecentLogs.length) {
      state.logLines = job.RecentLogs.slice(-MAX_LOG_LINES);
      const box = $('mon-logs');
      box.textContent = state.logLines.join('\n');
      box.scrollTop = box.scrollHeight;
    }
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
        toast('实时事件流已连续断开，已停止自动重连以节省资源。');
      }
    };

    es.addEventListener('job_status', ev => {
      try {
        const job = JSON.parse(ev.data);
        if (!state.activeJobId || job.JobId === state.activeJobId || isActiveState(job.State)) {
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
        if (state.activeJobId && entry.jobId && entry.jobId !== state.activeJobId) return;
        appendLogLine(entry.message);
      } catch {}
    });

    es.addEventListener('live_sample', ev => {
      try {
        const data = JSON.parse(ev.data);
        if (state.activeJobId && data.jobId && data.jobId !== state.activeJobId) return;
        const m = data.metric;
        if (!m) return;
        state.livePoints.push(m);
        if (state.livePoints.length > 80) state.livePoints.shift();
        const cpu = D.num(m.CpuPercentPerCore);
        const mem = D.num(m.PrivateMb);
        $('mon-cpu-now').textContent = cpu === null ? '—' : `${cpu.toFixed(1)}%`;
        $('mon-mem-now').textContent = mem === null ? '—' : `${mem.toFixed(1)} MB`;
        renderLiveCharts();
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
      const vals = [dt, h.Title || h.Id, h.Kind === 'comparison' ? '版本对比' : '单目标', (h.Categories || []).join(', '), `${h.ScenarioCount} / ${h.RunCount}`];
      for (const v of vals) { const td = document.createElement('td'); td.textContent = v; tr.append(td); }
      const tdV = document.createElement('td');
      const b = document.createElement('span'); b.className = 'badge ' + h.Verdict; b.textContent = String(h.Verdict || 'measured').toUpperCase();
      tdV.append(b);
      const tdR = document.createElement('td'); tdR.textContent = h.ReviewStatus === 'complete' ? '已完成' : '待填写';
      const tdA = document.createElement('td');
      const btn = document.createElement('button'); btn.type = 'button'; btn.className = 'action-btn'; btn.textContent = '查看报告';
      btn.onclick = () => openReportDirectory(h.Directory);
      tdA.append(btn);
      tr.append(tdV, tdR, tdA); body.append(tr);
    }
    if (!body.children.length) {
      const tr = document.createElement('tr'), td = document.createElement('td'); td.colSpan = 8; td.className = 'muted'; td.textContent = '未找到匹配的历史测试报告。';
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
      $('baseline-detail-meta').textContent = `目标: ${detail.TargetPath || '—'} · 版本: ${detail.Version || '—'} · Schema v${detail.SchemaVersion ?? '—'} · SHA256: ${(detail.ExeSha256 || '').slice(0, 16) || '—'}`;
      $('baseline-detail-json').textContent = JSON.stringify(detail, null, 2);
      $('baseline-detail-modal').hidden = false;
    } catch (e) { toast('读取基线详情失败: ' + e.message); }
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
          toast(`已选择基线 "${b.Name}" 用于 A/B 对比`);
        };

        const delBtn = document.createElement('button'); delBtn.type = 'button'; delBtn.className = 'action-btn danger'; delBtn.textContent = '删除';
        delBtn.onclick = async () => {
          if (!window.confirm(`确认删除历史基线 "${b.Name}"？该操作不可恢复。`)) return;
          try {
            await api(`/api/baselines/${encodeURIComponent(b.Name)}`, { method: 'DELETE' });
            toast(`已删除基线 "${b.Name}"`);
            loadBaselines();
          } catch (e) { toast('删除基线失败: ' + e.message); }
        };
        tdA.append(detailBtn, useBtn, delBtn); tr.append(tdA); body.append(tr);
      }
      if (!body.children.length) {
        const tr = document.createElement('tr'), td = document.createElement('td'); td.colSpan = 6; td.className = 'muted'; td.textContent = '暂无已保存基线。在控制台运行单目标测试并填写「保存为历史基线名称」即可创建。';
        tr.append(td); body.append(tr);
      }
    } catch (e) { toast('加载基线失败: ' + e.message); }
  }

  async function openReportDirectory(dir) {
    try {
      const raw = await api(`/api/report?dir=${encodeURIComponent(dir)}`);
      const model = D.normalize(raw, dir);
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
    'cfg-baseline-max-age-days', 'cfg-timeout'
  ];
  for (const id of previewControlIds) {
    const node = $(id);
    if (!node) continue;
    node.addEventListener('change', updateCliPreview);
    node.addEventListener('input', updateCliPreview);
  }

  // Re-probe capabilities when target or desktop interaction toggle changes
  $('cfg-target-select').addEventListener('change', loadCapabilities);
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
    try { await navigator.clipboard.writeText(cmd); toast('已复制 CLI 命令到剪贴板'); } catch { toast('请手动复制命令栏内容'); }
  };
  $('btn-preview-plan').onclick = async () => {
    try {
      const res = await api('/api/plan', { method: 'POST', body: JSON.stringify(buildConfig()) });
      $('cli-command-preview').textContent = res.cliCommand;
      $('plan-preview-box').hidden = false;
      $('plan-preview-json').textContent = JSON.stringify(res.plan, null, 2);
      toast('计划预览已生成（未启动目标）');
    } catch (e) { toast('预览失败: ' + e.message); }
  };
  $('btn-start-job').onclick = async () => {
    if (state.isSubmittingJob || state.isJobRunning) return;
    state.isSubmittingJob = true;
    syncStartButton();
    try {
      state.livePoints = [];
      state.logLines = [];
      $('mon-logs').textContent = '';
      $('mon-error').hidden = true;
      const res = await api('/api/jobs/start', { method: 'POST', body: JSON.stringify(buildConfig()) });
      state.activeJobId = res.jobId;
      state.isJobRunning = true;
      toast('测试任务已启动: ' + res.jobId);
      switchTab('monitor');
    } catch (e) {
      toast('启动失败: ' + e.message);
    } finally {
      state.isSubmittingJob = false;
      syncStartButton();
    }
  };
  $('btn-cancel-job').onclick = async () => {
    if (!state.activeJobId) return;
    try {
      const res = await api(`/api/jobs/${encodeURIComponent(state.activeJobId)}/cancel`, { method: 'POST' });
      toast(res.message);
    } catch (e) { toast('取消失败: ' + e.message); }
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
      toast('控制台服务已安全停止，可关闭页面。');
    } catch {}
  };
  window.addEventListener('pagehide', () => { state.shuttingDown = true; closeSse(); });
  window.addEventListener('beforeunload', () => { state.shuttingDown = true; closeSse(); });

  connectSse();
  loadScenarios().then(() => Promise.all([loadBaselines(), loadCapabilities()]));
})();
