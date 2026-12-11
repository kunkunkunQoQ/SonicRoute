(function () {
  'use strict';
  const D = window.BenchmarkData;
  const I = window.BenchmarkIcons;
  const C = window.BenchmarkCharts;
  const MB = 1048576;

  function csvNum(v, digits = 3) {
    return typeof v === 'number' && Number.isFinite(v) ? v.toFixed(digits) : '';
  }

  function csvCell(v, isNumeric = false) {
    if (v === null || v === undefined) return '';
    let s = String(v);
    if (!isNumeric && /^[=+\-@\t\r]/.test(s)) {
      s = "'" + s;
    }
    if (/[",\r\n]/.test(s)) {
      return '"' + s.replace(/"/g, '""') + '"';
    }
    return s;
  }

  function mdCell(v) {
    if (v === null || v === undefined || v === '') return '—';
    return String(v).replace(/\|/g, '\\|').replace(/\r?\n/g, ' ');
  }

  function buildCsvFromModel(model) {
    const header = 'Order,Round,Side,ScenarioId,Category,Module,ExecutionState,Status,DurationSeconds,TotalCpuTimeMs,PrivateMemMB,Samples,ErrorMessage';
    const lines = [header];
    for (const r of model.runs || []) {
      const dur = D.num(D.get(r.metrics, 'DurationSeconds'));
      const cpu = D.num(D.get(r.metrics, 'TotalCpuTimeMs'));
      const priv = D.metric(r.metrics, 'PrivateBytes');
      const samples = D.num(D.get(r.metrics, 'SampleCount'));
      lines.push([
        csvCell(csvNum(r.order, 0), true),
        csvCell(csvNum(r.round, 0), true),
        csvCell(r.side),
        csvCell(r.scenarioId),
        csvCell(r.category),
        csvCell(r.module),
        csvCell(r.executionState),
        csvCell(r.status),
        csvCell(csvNum(dur, 3), true),
        csvCell(csvNum(cpu, 3), true),
        csvCell(csvNum(priv === null ? null : priv / MB, 2), true),
        csvCell(csvNum(samples, 0), true),
        csvCell(r.error || '')
      ].join(','));
    }
    return '\uFEFF' + lines.join('\r\n');
  }

  function buildExportEnvelope(model) {
    return {
      ViewerSchemaVersion: 1,
      Kind: model.kind,
      SourceName: model.sourceName,
      SyntheticExample: model.demo === true ? true : undefined,
      Metadata: model.metadata || null,
      Summary: model.summary || null,
      Review: model.review || null,
      ReviewHistory: model.reviewHistory || [],
      ReportSha256: model.reportHash || '',
      Source: model.source
    };
  }

  function buildMarkdownFromModel(model) {
    const fmt = (v, d = 1) => D.num(v) === null ? '—' : v.toFixed(d);
    const rateOf = s => {
      const dur = D.num(D.get(s, 'DurationSeconds')), cpu = D.num(D.get(s, 'TotalCpuTimeMs'));
      return dur > 0 && cpu !== null ? cpu / dur : null;
    };
    const modeLabel = model.kind === 'comparison'
      ? (D.get(model.source, 'IsAaControl') ? 'A/A Control' : D.get(model.source, 'UsesStoredBaseline') ? 'Historical Baseline Comparison' : 'A/B Comparison')
      : 'Single-Target Run';

    const lines = [
      `# SonicRoute BenchmarkLab Report: ${mdCell(model.title)}`,
      '',
      `- **Status**: ${mdCell(model.status)}`,
      `- **Mode**: ${mdCell(modeLabel)}`,
      `- **Profile**: ${mdCell(model.profile || 'Standard')}`,
      `- **Timestamp**: ${mdCell(model.timestamp || model.sourceName)}`,
      ''
    ];

    lines.push('## Performance Summary', '');
    if (model.kind === 'comparison') {
      lines.push('| Scenario | Category | Status | Baseline CPU ms/s | Candidate CPU ms/s | Baseline Private MB | Candidate Private MB |');
      lines.push('| --- | --- | --- | ---: | ---: | ---: | ---: |');
      for (const s of model.scenarios || []) {
        const aCpu = rateOf(s.baseline), bCpu = rateOf(s.candidate);
        const aPriv = D.metric(s.baseline, 'PrivateBytes'), bPriv = D.metric(s.candidate, 'PrivateBytes');
        lines.push(`| ${mdCell(s.id)} | ${mdCell(s.category)} | ${mdCell(s.verdict)} | ${aCpu === null ? '—' : fmt(aCpu, 2)} | ${bCpu === null ? '—' : fmt(bCpu, 2)} | ${aPriv === null ? '—' : fmt(aPriv / MB, 1)} | ${bPriv === null ? '—' : fmt(bPriv / MB, 1)} |`);
      }
    } else {
      lines.push('| Scenario | Category | Status | CPU ms/s | Private MB | Peak WS MB |');
      lines.push('| --- | --- | --- | ---: | ---: | ---: |');
      for (const s of model.scenarios || []) {
        const bCpu = rateOf(s.candidate);
        const bPriv = D.metric(s.candidate, 'PrivateBytes');
        const bWs = D.num(D.get(s.candidate, 'PeakWorkingSetBytes'));
        lines.push(`| ${mdCell(s.id)} | ${mdCell(s.category)} | ${mdCell(s.verdict)} | ${bCpu === null ? '—' : fmt(bCpu, 2)} | ${bPriv === null ? '—' : fmt(bPriv / MB, 1)} | ${bWs === null ? '—' : fmt(bWs / MB, 1)} |`);
      }
    }

    if (model.kind === 'comparison') {
      const comps = (model.scenarios || []).flatMap(s => (s.comparisons || []).map(c => ({ sc: s.id, ...c })));
      if (comps.length) {
        lines.push('', '## Comparison Deltas', '', '| Scenario | Metric | Baseline A | Candidate B | Delta % | Verdict |', '| --- | --- | ---: | ---: | ---: | --- |');
        for (const c of comps) {
          const unit = c.unit ? ' ' + c.unit : '';
          const pct = c.percent === null ? '—' : (c.percent > 0 ? '+' : '') + fmt(c.percent, 1) + '%';
          lines.push(`| ${mdCell(c.sc)} | ${mdCell(c.name)} | ${c.a === null ? '—' : fmt(c.a, 2) + unit} | ${c.b === null ? '—' : fmt(c.b, 2) + unit} | ${pct} | ${mdCell(c.status)} |`);
        }
      }
    }

    const latRows = [];
    for (const sc of model.scenarios || []) {
      for (const [side, rep] of [['Baseline A', sc.baselineLatency], ['Candidate B', sc.candidateLatency]]) {
        if (!rep) continue;
        if (side === 'Baseline A' && model.kind !== 'comparison') continue;
        for (const s of D.get(rep, 'Series') || []) latRows.push({ sc: sc.id, side: model.kind === 'comparison' ? side : 'Target', s });
      }
    }
    if (latRows.length) {
      lines.push('', '## Latency Percentiles', '', '| Scenario | Side | Series | Method | P50 ms | P95 ms | P99 ms | Jitter ms |', '| --- | --- | --- | --- | ---: | ---: | ---: | ---: |');
      for (const { sc, side, s } of latRows) {
        const ok = (D.num(D.get(s, 'ValidSampleCount')) ?? 0) > 0;
        lines.push(`| ${mdCell(sc)} | ${mdCell(side)} | ${mdCell(D.get(s, 'Name'))} | ${mdCell(D.methodLabel(D.get(s, 'Method')))} | ${ok ? fmt(D.get(s, 'P50'), 2) : '—'} | ${ok ? fmt(D.get(s, 'P95'), 2) : '—'} | ${ok ? fmt(D.get(s, 'P99'), 2) : '—'} | ${ok ? fmt(D.get(s, 'JitterMs'), 2) : '—'} |`);
      }
    }

    const stabRows = [];
    for (const sc of model.scenarios || []) {
      if (model.kind === 'comparison' && sc.baselineStability) stabRows.push({ sc: sc.id, side: 'Baseline A', st: sc.baselineStability });
      if (sc.candidateStability) stabRows.push({ sc: sc.id, side: model.kind === 'comparison' ? 'Candidate B' : 'Target', st: sc.candidateStability });
    }
    if (stabRows.length) {
      lines.push('', '## Stability & Leak Slopes', '', '| Scenario | Side | Ops (Success %) | Crashes / Hangs | Mem Slope MB/min (R²) | Exit COM Check |', '| --- | --- | --- | --- | --- | --- |');
      for (const { sc, side, st } of stabRows) {
        const clean = D.get(st, 'CleanExitVerified');
        const comTxt = clean === null ? '—' : clean ? 'Pass (0/0/0)' : `Leak (COM=${D.get(st, 'LeakedComOwnersAtExit') ?? '?'}, Sub=${D.get(st, 'LeakedSubscriptionsAtExit') ?? '?'}, MTA=${D.get(st, 'LeakedMtaCookiesAtExit') ?? '?'})`;
        lines.push(`| ${mdCell(sc)} | ${mdCell(side)} | ${D.get(st, 'TotalOperations', 0)} (${fmt(D.get(st, 'SuccessRatePercent'), 1)}%) | ${D.get(st, 'CrashCount', 0)} / ${D.get(st, 'HangCount', 0)} | ${fmt(D.get(st, 'PrivateBytesSlopeMbPerMin'), 3)} (R²=${fmt(D.get(st, 'PrivateBytesSlopeR2'), 2)}) | ${mdCell(comTxt)} |`);
      }
    }

    if (model.review) {
      const r = model.review;
      lines.push('', '## AI Review', '', `> Model: \`${r.Author?.Model || 'unknown'}\` | GeneratedUtc: \`${r.GeneratedUtc || ''}\``, '', r.Summary || '');
      if (r.Findings?.length) {
        lines.push('', '### Findings');
        for (const f of r.Findings) lines.push(`- **${mdCell(f.Title)}**: ${mdCell(f.Detail)}`);
      }
      if (r.RootCauses?.length) {
        lines.push('', '### Root Causes');
        for (const x of r.RootCauses) lines.push(`- ${mdCell(x)}`);
      }
      if (r.OptimizationDirections?.length) {
        lines.push('', '### Optimization Directions');
        for (const x of r.OptimizationDirections) lines.push(`- ${mdCell(x)}`);
      }
      if (r.Recommendations?.length) {
        lines.push('', '### Recommendations');
        for (const x of r.Recommendations) lines.push(`- ${mdCell(x)}`);
      }
      if (r.RetestSuggestions?.length) {
        lines.push('', '### Retest Suggestions');
        for (const x of r.RetestSuggestions) lines.push(`- ${mdCell(x)}`);
      }
      if (r.Limitations?.length) {
        lines.push('', '### Limitations');
        for (const x of r.Limitations) lines.push(`- ${mdCell(x)}`);
      }
    }

    return lines.join('\n');
  }

  function createReportRenderer(rootEl) {
    const byId = id => rootEl.querySelector('#' + id) || document.getElementById(id);
    const fmt = (v, d = 1) => D.num(v) === null ? '—' : v.toLocaleString('zh-CN', { minimumFractionDigits: d, maximumFractionDigits: d });
    const el = (tag, cls, txt) => { const n = document.createElement(tag); if (cls) n.className = cls; if (txt !== undefined) n.textContent = txt; return n; };
    const svgEl = (tag, attrs, txt) => { const n = document.createElementNS('http://www.w3.org/2000/svg', tag); for (const [k, v] of Object.entries(attrs || {})) n.setAttribute(k, String(v)); if (txt !== undefined) n.textContent = txt; return n; };
    const cssVar = (name, fallback) => getComputedStyle(document.documentElement).getPropertyValue(name).trim() || fallback;
    const badge = (status, label) => {
      const names = { stable: '稳定', pass: '通过', improved: '变好', regression: '变差', inconclusive: '待确认', error: '出错', measured: '已测', unmeasured: '未测', unsupported: '不支持', notrun: '未运行', partial: '部分结果' };
      return el('span', 'badge ' + status, label || names[status] || status);
    };
    const CATEGORY_ZH = { Performance: '性能', Stability: '稳定性', Latency: '延迟' };
    const MODULE_ZH = {
      All: '全部', General: '基础运行', Automation: '自动化规则', Hotkey: '快捷键', Ui: '界面与托盘',
      Audio: '音频管理', Forwarding: '音频转发', Android: '手机连接', Network: '网络传输', Self: '工具自身',
      Startup: '启动', SelfOverhead: '工具自身'
    };
    const PROFILE_ZH = { Light: '轻量', Standard: '标准', Full: '完整', Custom: '自定义' };
    const EXEC_STATE_ZH = { Completed: '已完成', Failed: '失败', Unsupported: '不支持', NotRun: '未运行', EvidenceInsufficient: '数据不足' };
    const CLOCK_ZH = {
      LocalQpc: '本机高精度计时', QPC: '本机高精度计时', StopwatchQpc: '本机高精度计时',
      CrossDeviceClockSynced: '跨设备同步计时', HostWallClock: '本机系统时间', DeviceWallClock: '设备时间',
      Unmeasured: '未测', NotApplicable: '无'
    };
    const METHOD_HINT = {
      '真实端到端': '从触发操作到确认生效的完整耗时',
      '软件内部时间戳': '程序内部记录的耗时',
      '系统代理指标': '根据 Windows 系统状态推算的近似耗时',
      '跨设备时钟估算': '结合网络往返估算的跨设备耗时',
      '未测量 / 不支持': '当前环境未能测得'
    };
    const METRIC_ZH = {
      'Total CPU Time': 'CPU 总耗时',
      'CPU Cycles': 'CPU 周期数',
      'Private Memory': '独占内存',
      'Peak Working Set': '历史最高内存',
      'Window Max Working Set': '测试期峰值内存',
      'Handle Count': '句柄数',
      'Thread Count': '线程数',
      'Operation Success Rate': '操作成功率',
      'Private Memory Slope': '内存增长速度',
      'Input-idle Proxy Latency': '窗口就绪耗时（系统估算）'
    };
    const SEVERITY_ZH = { critical: '重要', warning: '注意', improvement: '变好', info: '说明' };
    const categoryZh = c => CATEGORY_ZH[c] || String(c || '');
    const moduleZh = m => MODULE_ZH[m] || String(m || '');
    const profileZh = p => PROFILE_ZH[p] || String(p || '标准');
    const execStateZh = s => EXEC_STATE_ZH[s] || String(s || '');
    const clockZh = c => CLOCK_ZH[c] || String(c || '本机高精度计时');
    const metricNameZh = n => METRIC_ZH[n] || String(n || '');

    const state = {
      model: null,
      view: 'overview',
      category: 'all',
      scenario: '',
      round: 'all',
      metric: 'cpu',
      latencyIndex: 0,
      sortKey: 'name',
      sortAsc: true
    };

    function getScenarios() {
      if (!state.model) return [];
      return state.category === 'all' ? state.model.scenarios : state.model.scenarios.filter(s => s.category === state.category);
    }

    function currentScenario() {
      const list = getScenarios();
      if (state.scenario === '__all__') return list[0] || state.model?.scenarios[0];
      return list.find(s => s.id === state.scenario) || list[0] || state.model?.scenarios[0];
    }

    function filteredRuns(scenarioId) {
      if (!state.model) return [];
      const allScenarios = scenarioId === '__all__';
      const sid = allScenarios ? null : (scenarioId || currentScenario()?.id);
      const allowedIds = state.category === 'all' ? null : new Set(getScenarios().map(s => s.id));
      return state.model.runs.filter(r =>
        (!allowedIds || allowedIds.has(r.scenarioId))
        && (!sid || r.scenarioId === sid)
        && (state.round === 'all' || String(r.round) === state.round)
      );
    }

    function cpuRate(s) {
      const dur = D.num(D.get(s, 'DurationSeconds')), cpu = D.num(D.get(s, 'TotalCpuTimeMs'));
      return dur > 0 && cpu !== null ? cpu / dur : null;
    }

    function deltaDisplay(a, b, unit = '', digits = 1, lowerIsBetter = true) {
      const va = D.num(a), vb = D.num(b);
      if (va === null || vb === null) return { text: '—', cls: 'neutral', hasDelta: false };
      if (va === 0) {
        if (vb === 0) return { text: '0.0%', cls: 'neutral', hasDelta: true };
        const diff = vb - va;
        const worse = lowerIsBetter ? diff > 0 : diff < 0;
        return {
          text: (diff > 0 ? '+' : '') + fmt(diff, digits) + (unit ? ' ' + unit : ''),
          cls: worse ? 'worse' : '',
          hasDelta: true
        };
      }
      const pct = (vb / va - 1) * 100;
      if (Math.abs(pct) < 0.05) return { text: '0.0%', cls: 'neutral', hasDelta: true };
      const worse = lowerIsBetter ? pct > 0 : pct < 0;
      return { text: (pct > 0 ? '+' : '') + fmt(pct, 1) + '%', cls: worse ? 'worse' : '', hasDelta: true };
    }

    function comparisonLabel(m) {
      if (m.kind !== 'comparison') return '单版本测试';
      if (D.get(m.source, 'IsAaControl')) return '同版本重复测试';
      if (D.get(m.source, 'UsesStoredBaseline')) return '历史基线对比';
      return '双版本对比';
    }

    function setModel(model) {
      state.model = model;
      state.category = 'all';
      state.scenario = model.scenarios[0]?.id || '';
      state.round = 'all';
      state.latencyIndex = 0;
      state.view = 'overview';
      render();
    }

    function setView(view) {
      state.view = view;
      if (view !== 'evidence' && state.scenario === '__all__') {
        state.scenario = getScenarios()[0]?.id || '';
      }
      render();
    }

    function jumpScenario(id, targetView) {
      state.category = 'all';
      state.scenario = id;
      state.round = 'all';
      const sc = state.model.scenarios.find(s => s.id === id);
      state.view = targetView || (sc?.category === 'Latency' ? 'latency' : sc?.category === 'Stability' ? 'stability' : 'performance');
      render();
    }

    function renderReviewInto(container, stateBadgeEl) {
      const m = state.model, review = m.review;
      if (stateBadgeEl) stateBadgeEl.textContent = review ? '已生成' : '暂未生成';
      container.replaceChildren();
      if (!review) {
        container.append(
          el('p', 'ai-summary-text', m.demo ? '这是示例页面预览；真实测试后可由 AI 阅读原始数据生成解读。' : '测试数据已保存，暂未生成 AI 文字解读。'),
          el('p', 'panel-footnote', '如需补充 AI 解读，可对报告目录运行 `report --finalize` 写入；文字解读不会改动原始测试数据。')
        );
        return;
      }
      container.append(el('p', 'ai-summary-text', review.Summary));
      if (review.Findings?.length) {
        const grid = el('div', 'finding-grid');
        for (const f of review.Findings) {
          const item = el('article', 'finding');
          const head = el('div', 'stage-head');
          head.append(el('h3', '', f.Title));
          if (f.Severity) {
            const sevKey = String(f.Severity).toLowerCase();
            head.append(badge(sevKey === 'critical' ? 'regression' : sevKey === 'warning' ? 'inconclusive' : sevKey === 'improvement' ? 'improved' : 'measured', SEVERITY_ZH[sevKey] || f.Severity));
          }
          item.append(head, el('p', '', f.Detail));
          if (f.EvidenceRef) {
            const ref = el('small', 'muted', '数据来源：' + f.EvidenceRef);
            ref.style.display = 'block';
            ref.style.marginTop = '6px';
            item.append(ref);
          }
          if (f.ScenarioId) {
            const btn = el('button', 'text-button', '查看该项目图表 →');
            btn.type = 'button';
            btn.onclick = () => jumpScenario(f.ScenarioId);
            item.append(btn);
          }
          grid.append(item);
        }
        container.append(grid);
      }
      const noteBuckets = [
        ['可能原因', review.RootCauses || []],
        ['优化方向', review.OptimizationDirections || []],
        ['注意事项与限制', review.Limitations || []],
        ['后续建议', [...(review.Recommendations || []), ...(review.RetestSuggestions || [])]]
      ].filter(([, arr]) => arr.length > 0);
      if (noteBuckets.length) {
        const notes = el('div', 'review-notes');
        for (const [title, items] of noteBuckets) {
          const sec = el('div');
          sec.append(el('h3', '', title));
          const ul = el('ul');
          for (const it of items) ul.append(el('li', '', it));
          sec.append(ul);
          notes.append(sec);
        }
        container.append(notes);
      }
      const dt = new Date(review.GeneratedUtc);
      container.append(el('p', 'panel-footnote', `解读来源：${review.Author.Model} · 生成时间：${Number.isNaN(dt.getTime()) ? review.GeneratedUtc : dt.toLocaleString('zh-CN', { hour12: false })}`));
    }

    function renderOverview() {
      const m = state.model, status = m.status;
      const messages = {
        pass: ['性能稳定，未发现变差', '在本次测试环境和配置下，各项指标均未超过变差阈值；具体波动可点开下方项目查看。', '通过'],
        regression: ['发现性能变差', '多轮测试显示部分资源占用或延迟明显升高，请在「版本对比」查看具体项目。', '有退化'],
        inconclusive: ['暂时无法下结论', '部分项目波动较大、测试轮数不足或当前环境不支持，不能直接判定通过。', '待确认'],
        error: ['测试过程中出错', '部分项目未能正常启动或完成，已保留错误记录，请在「原始数据」中排查。', '出错'],
        partial: ['测试提前中止（已保留部分结果）', '已完成的项目数据仍可参考，但不建议作为最终对比结论。', '部分结果'],
        unsupported: ['所选项目在当前环境暂不支持', '请在「本机环境」查看原因（例如缺少第二个音频设备、未连接手机或未允许操作桌面）。', '不支持'],
        notrun: ['测试尚未运行', '任务在开始前已被取消，没有生成测试数据。', '未运行'],
        measured: ['测试完成', '已记录当前版本的运行数据。如果想看比旧版快了还是慢了，请使用「版本对比」。', '已完成']
      };
      const msg = messages[status] || messages.inconclusive;
      const banner = byId('verdict-banner');
      banner.className = 'verdict-banner' + (status === 'error' || status === 'regression' ? ' error' : status === 'unsupported' || status === 'notrun' ? ' slate' : status === 'inconclusive' || status === 'partial' || status === 'measured' ? ' warn' : '');
      byId('verdict-title').textContent = m.demo ? '示例报告（非真实测试数据）' : D.get(m.source, 'IsAaControl') && status !== 'error' ? '同版本重复测试（仅检查数据稳定性）' : msg[0];
      byId('verdict-description').textContent = m.demo ? '以下数字均为演示数据，仅用于预览页面效果，不代表 SonicRoute 实际表现。' : msg[1];
      byId('verdict-pill').textContent = m.demo ? '示例' : msg[2];
      I.set(byId('verdict-icon'), status === 'error' || status === 'regression' ? 'warning' : status === 'pass' ? 'check' : 'help', 26);

      const completion = byId('report-completion');
      if (completion) {
        completion.textContent = m.demo ? '示例数据 · 非实测' : m.review ? 'AI 解读已生成' : '暂无 AI 解读';
        completion.className = 'completion-label' + (m.review ? ' complete' : '');
      }

      const facts = byId('report-facts');
      facts.replaceChildren();
      const failedCount = m.runs.filter(r => r.status === 'error').length;
      const unsupCount = m.scenarios.filter(s => s.unsupported).length;
      const cats = [...new Set(m.scenarios.map(s => categoryZh(s.category)))];
      const env = m.environment || {};
      const runSub = (failedCount || unsupCount)
        ? `次实测 · 出错 ${failedCount} / 不支持 ${unsupCount}`
        : '次实测 · 全部正常完成';
      const factItems = [
        ['chart', String(m.scenarios.length), `项测试（${cats.join(' / ') || '性能'}）`],
        ['clock', String(m.runs.length), runSub],
        ['cpu', (env.LogicalProcessorCount || '—') + ' 线程', (env.CpuModel || '本机 CPU').slice(0, 34)],
        ['shield', profileZh(m.profile || 'Standard'), comparisonLabel(m)]
      ];
      for (const [ic, v, lbl] of factItems) {
        const card = el('div', 'report-fact');
        card.append(I.make(ic, 22));
        const copy = el('div'); copy.append(el('strong', '', v), el('span', '', lbl));
        card.append(copy); facts.append(card);
      }

      renderReviewInto(byId('ai-content-overview'), byId('ai-state-overview'));
      renderLandscape();
      renderCoverage();
    }

    function renderLandscape() {
      const box = byId('landscape-chart'); box.replaceChildren();
      const kind = byId('landscape-metric').value;
      const val = s => {
        if (!s) return null;
        if (kind === 'cpu') return cpuRate(s);
        const v = D.metric(s, kind === 'memory' ? 'PrivateBytes' : 'WorkingSetBytes');
        return v === null ? null : v / MB;
      };
      const unit = kind === 'cpu' ? 'ms/s' : 'MB';
      const rows = state.model.scenarios.map(s => ({ s, a: val(s.baseline), b: val(s.candidate) }));
      const max = Math.max(0.001, ...rows.flatMap(r => [r.a, r.b]).filter(v => v !== null));
      const isStored = D.get(state.model.source, 'UsesStoredBaseline') === true;

      for (const { s, a, b } of rows) {
        const btn = el('button', 'landscape-row'); btn.type = 'button';
        const name = el('span', 'landscape-name', D.scenarioLabel(s.id));
        name.append(document.createElement('br'), el('span', 'small-tag', categoryZh(s.category)), document.createTextNode(' '), badge(s.verdict));
        const bars = el('span', 'landscape-bars');
        for (const [side, v] of [['A', a], ['B', b]]) {
          if (side === 'A' && state.model.kind === 'run') continue;
          const line = el('span', 'landscape-line'), track = el('span', 'landscape-track'), fill = el('span', 'landscape-fill' + (side === 'A' ? ' a' : ''));
          fill.style.width = v === null || s.unsupported ? '0%' : Math.max(1, Math.min(100, v / max * 100)) + '%';
          track.append(fill);
          line.append(el('span', '', side), track, el('span', 'landscape-number', s.unsupported ? '不支持' : v === null ? '未测' : fmt(v, 2) + ' ' + unit));
          bars.append(line);
        }
        const dInfo = deltaDisplay(a, b, unit, 2, true);
        const chg = el('span', 'landscape-delta' + (s.unsupported ? ' neutral' : dInfo.cls ? ' ' + dInfo.cls : ''), s.unsupported ? 'N/A' : dInfo.text);
        const subText = s.unsupported ? '暂不支持'
          : state.model.kind === 'run' ? '单版本实测'
          : a === null ? '无基线'
          : isStored ? '对比历史基线'
          : '对比基线 A';
        chg.append(el('small', '', subText));
        btn.append(name, bars, chg);
        btn.onclick = () => jumpScenario(s.id);
        box.append(btn);
      }
    }

    function renderCoverage() {
      const m = state.model;
      byId('coverage-count').textContent = `共 ${m.scenarios.length} 项 · ${m.runs.length} 次实测`;
      const counts = { pass: 0, regression: 0, inconclusive: 0, error: 0, unsupported: 0, notrun: 0, measured: 0 };
      for (const s of m.scenarios) {
        const failed = m.runs.some(r => r.scenarioId === s.id && r.status === 'error');
        const st = s.unsupported ? 'unsupported' : failed ? 'error' : s.verdict;
        counts[st in counts ? st : 'inconclusive']++;
      }
      const colors = {
        pass: cssVar('--good', '#2d7a4d'),
        regression: cssVar('--bad', '#b83b32'),
        inconclusive: cssVar('--warn', '#d4942a'),
        error: cssVar('--bad', '#c93c35'),
        unsupported: cssVar('--slate', '#7d8e9a'),
        notrun: cssVar('--slate', '#7d8e9a'),
        measured: cssVar('--accent', '#3f7e60')
      };
      const names = { pass: '通过', regression: '变差', inconclusive: '待确认', error: '出错', unsupported: '不支持', notrun: '未运行', measured: '已测' };
      const box = byId('coverage-visual'); box.replaceChildren();
      const bar = el('div', 'coverage-bar'), legend = el('div', 'coverage-labels');
      for (const [k, n] of Object.entries(counts)) if (n) {
        const seg = el('span'); seg.style.width = (n / Math.max(1, m.scenarios.length) * 100) + '%'; seg.style.background = colors[k];
        bar.append(seg);
        const lbl = el('span'), dot = el('i'); dot.style.background = colors[k];
        lbl.append(dot, document.createTextNode(`${n} 项${names[k]}`));
        legend.append(lbl);
      }
      box.append(bar, legend);

      const grid = byId('scenario-overview'); grid.replaceChildren();
      for (const s of m.scenarios) {
        const card = el('button', 'scene-card' + (s.id === currentScenario()?.id ? ' selected' : '')); card.type = 'button';
        card.append(el('strong', '', D.scenarioLabel(s.id)), el('span', 'small-tag', categoryZh(s.category)), document.createTextNode(' '), badge(s.verdict));
        const primaryName = D.get(s.candidateLatency, 'PrimaryMetricName');
        const matches = (D.get(s.candidateLatency, 'Series') || []).filter(row => primaryName && D.get(row, 'Name') === primaryName);
        const lat = matches.length === 1 ? matches[0] : null;
        const cpu = cpuRate(s.candidate);
        const sub = s.unsupported ? '当前环境不支持'
          : s.executionState === 'NotRun' ? '未运行'
          : lat && (D.num(D.get(lat, 'ValidSampleCount')) ?? 0) > 0 ? `中位 ${fmt(D.get(lat, 'P50'), 2)} ms · P95 ${fmt(D.get(lat, 'P95'), 2)} ms`
          : cpu === null ? 'CPU —' : `CPU ${fmt(cpu, 2)} ms/s`;
        card.append(el('small', '', sub));
        const dispersion = s.candidate?.RoundDispersion;
        const d = lat ? dispersion?.PrimaryP50Ms : dispersion?.CpuMsPerSecond;
        if (d) card.append(el('small', '', `共 ${d.Rounds} 轮 · 范围 ${fmt(d.Min, 2)}–${fmt(d.Max, 2)}${lat ? ' ms' : ' ms/s'}${d.OutlierFlag ? ' · 含波动较大轮次' : ''}`));
        if (lat) card.append(el('small', '', `${D.methodLabel(lat.Method)} · 有效样本 ${lat.ValidSampleCount}/${lat.ValidSampleCount + lat.DroppedSampleCount}`));
        const problem = m.runs.find(r => r.scenarioId === s.id && r.status !== 'measured' && r.error);
        if (problem) card.append(el('small', '', problem.error.slice(0, 160)));
        card.onclick = () => jumpScenario(s.id);
        grid.append(card);
      }

      const strip = byId('protocol-strip'); strip.replaceChildren();
      const p = m.protocol;
      const readiness = D.get(m.source, 'DecisionReadiness');
      const intervalMs = D.num(D.get(p, 'SampleIntervalMs'));
      const chips = [
        ['模式：' + profileZh(m.profile || 'Standard'), false, ''],
        ['记录间隔：' + (intervalMs === null ? '—' : fmt(intervalMs, 0) + ' ms'), false, ''],
        [readiness ? (D.get(readiness, 'RecommendedProtocolMet') ? '达到正式对比标准' : '暂未达到正式对比标准（仅供参考）') : comparisonLabel(m), !!(readiness && !D.get(readiness, 'RecommendedProtocolMet')), '']
      ];
      if (!p) chips.push(['旧版数据格式', true, '缺少完整测试协议信息']);
      const clock = m.environment?.Calibration;
      if (clock) chips.push([
        clock.Consistent ? '计时校准正常' : '计时校准偏差 ' + fmt(clock.WallDisagreementMs, 2) + ' ms',
        !clock.Consistent,
        'QPC 与 UTC 耗时差 ' + fmt(clock.WallDisagreementMs, 2) + ' ms'
      ]);
      const load = m.environment?.HostLoadBeforeRun;
      if (load) chips.push(['测试前电脑 CPU：' + fmt(load.BusyCpuPercent, 1) + '%', load.BusyCpuPercent >= 30, '测试开始前整机 CPU 占用率']);
      for (const [txt, warn, tip] of chips) {
        const chip = el('span', 'protocol-chip' + (warn ? ' warn' : ''), txt);
        if (tip) chip.title = tip;
        strip.append(chip);
      }
      byId('decision-guidance').textContent = m.warnings.slice(0, 3).join(' · ') || '点击任意卡片可查看该项目的详细曲线和数据。';
    }

    function renderFilters() {
      const catSel = byId('category-select');
      catSel.value = state.category;
      const scSel = byId('scenario-select'); scSel.replaceChildren();
      const list = getScenarios();
      if (state.view === 'evidence') {
        const allSc = document.createElement('option');
        allSc.value = '__all__';
        allSc.textContent = '全部测试项';
        scSel.append(allSc);
      }
      for (const s of list) {
        const o = document.createElement('option'); o.value = s.id; o.textContent = `[${categoryZh(s.category)}] ${D.scenarioLabel(s.id)}`;
        scSel.append(o);
      }
      if (state.view === 'evidence') {
        if (state.scenario !== '__all__' && !list.some(s => s.id === state.scenario)) state.scenario = '__all__';
      } else {
        if (!list.some(s => s.id === state.scenario)) state.scenario = list[0]?.id || '';
      }
      scSel.value = state.scenario;

      const rSel = byId('round-select'); rSel.replaceChildren();
      const allOpt = document.createElement('option'); allOpt.value = 'all'; allOpt.textContent = '全部轮数'; rSel.append(allOpt);
      const roundSource = state.scenario === '__all__'
        ? state.model.runs.filter(r => state.category === 'all' || r.category === state.category)
        : state.model.runs.filter(r => r.scenarioId === state.scenario);
      const rounds = [...new Set(roundSource.map(r => r.round).filter(r => r !== null))].sort((a, b) => a - b);
      for (const r of rounds) { const o = document.createElement('option'); o.value = String(r); o.textContent = `第 ${r} 轮`; rSel.append(o); }
      if (!rounds.some(r => String(r) === state.round)) state.round = 'all';
      rSel.value = state.round;
    }

    function renderPerformance() {
      const sc = currentScenario();
      if (!sc) return;
      const runs = filteredRuns(sc.id);
      const isComparison = state.model.kind === 'comparison';
      const isStored = D.get(state.model.source, 'UsesStoredBaseline') === true;

      let a = state.round === 'all' ? sc.baseline : D.combineMetrics(runs.filter(r => r.side === 'Baseline'));
      let baseNoteFallback = false;
      if (isComparison && state.round !== 'all' && !a && isStored) {
        const hist = D.get(D.get(state.model.source, 'BaselineRounds'), sc.id);
        const rIdx = Number(state.round) - 1;
        if (Array.isArray(hist) && hist[rIdx]) a = hist[rIdx];
        else { a = sc.baseline; baseNoteFallback = true; }
      }
      const b = state.round === 'all' ? sc.candidate : D.combineMetrics(runs.filter(r => r.side !== 'Baseline'));

      const box = byId('metric-grid'); box.replaceChildren();
      const cards = [
        { label: 'CPU 消耗', val: cpuRate, unit: 'ms/s', icon: 'cpu', d: 2 },
        { label: '独占内存（均值）', val: s => { const v = D.metric(s, 'PrivateBytes'); return v === null ? null : v / MB; }, unit: 'MB', icon: 'memory', d: 1 },
        { label: '测试期峰值内存', val: s => { const v = D.num(D.get(s, 'WindowMaxWorkingSetBytes')); return v === null ? null : v / MB; }, unit: 'MB', icon: 'layers', d: 1 },
        { label: '程序历史最高内存', val: s => { const v = D.num(D.get(s, 'PeakWorkingSetBytes')); return v === null ? null : v / MB; }, unit: 'MB', icon: 'layers', d: 1 },
        { label: '句柄 / 线程数', val: s => D.metric(s, 'HandleCount'), extraVal: s => D.metric(s, 'ThreadCount'), unit: '句柄', extraUnit: '线程', icon: 'handles', d: 0 }
      ];
      for (const c of cards) {
        const va = c.val(a), vb = c.val(b);
        const dInfo = deltaDisplay(va, vb, c.unit, c.d, true);
        const card = el('article', 'metric-card');
        const head = el('div', 'metric-title', c.label); head.append(I.make(c.icon, 18));
        const val = el('div', 'metric-value');
        if (c.extraVal) {
          const eb = c.extraVal(b);
          val.append(document.createTextNode(`${fmt(vb, 0)} / ${fmt(eb, 0)}`), el('small', '', `${c.unit} · ${c.extraUnit}`));
        } else {
          val.append(document.createTextNode(fmt(vb, c.d)), el('small', '', vb === null ? '' : c.unit));
        }
        const detail = el('div', 'metric-detail');
        if (isComparison && dInfo.hasDelta) {
          detail.append(el('span', 'metric-delta' + (dInfo.cls ? ' ' + dInfo.cls : ''), dInfo.text));
        }
        if (isComparison) {
          if (a) {
            const prefix = baseNoteFallback ? '历史基线均值 ' : isStored ? '历史基线 ' : '基线 ';
            const baseText = c.extraVal
              ? `${prefix}${fmt(va, 0)} / ${fmt(c.extraVal(a), 0)}`
              : `${prefix}${va === null ? '—' : fmt(va, c.d) + ' ' + c.unit}`;
            detail.append(document.createTextNode(baseText));
          } else {
            detail.append(document.createTextNode('当前筛选无基线数据'));
          }
        } else {
          detail.append(document.createTextNode(c.unit === 'ms/s' && vb !== null ? `约合 ${fmt(vb / 10, 2)}% 单核` : '单版本实测'));
        }
        card.append(head, val, detail);
        box.append(card);
      }

      renderTimelineChart(sc, runs);
      renderRoundChart(sc);
      renderQuality(sc, runs);
      renderPerfSummaryTable();
    }

    function renderTimelineChart(sc, runs) {
      const container = byId('chart'); container.replaceChildren();
      const keyMap = { cpu: ['InstantCpuPercentPerCore', '% 单核'], memory: ['PrivateBytes', 'MB'], working: ['WorkingSetBytes', 'MB'], handles: ['HandleCount', '个'], threads: ['ThreadCount', '个'] };
      const [field, unit] = keyMap[state.metric] || keyMap.cpu;
      const isMem = state.metric === 'memory' || state.metric === 'working';
      const series = runs.map(r => ({
        run: r,
        points: r.samples.slice(state.metric === 'cpu' ? 1 : 0).map(s => ({ x: D.num(D.get(s, 'ElapsedMs')), y: D.num(D.get(s, field)) }))
          .filter(p => p.x !== null && p.y !== null).map(p => ({ x: p.x / 1000, y: isMem ? p.y / MB : p.y }))
      })).filter(s => s.points.length > 1);

      byId('chart-subtitle').textContent = `${D.scenarioLabel(sc.id)} · ${state.round === 'all' ? '全部轮数' : '第 ' + state.round + ' 轮'} · ${unit}`;
      byId('chart-note').textContent = state.metric === 'cpu' ? '曲线显示实时 CPU 占用（单核百分比）；上方卡片显示整段测试的平均消耗。' : '多轮测试按各自开始时间对齐叠加显示，方便对比走势。';
      if (!series.length) { container.append(el('div', 'chart-empty', '当前项目没有记录资源变化曲线。')); return; }

      let maxX = 1, maxY = 0;
      for (const s of series) for (const p of s.points) { maxX = Math.max(maxX, p.x); maxY = Math.max(maxY, p.y); }
      maxY = Math.max(maxY * 1.15, state.metric === 'cpu' ? 1 : 5);
      const W = Math.max(360, container.clientWidth || 720), H = 250, L = 46, R = 16, T = 14, B = 26, w = W - L - R, h = H - T - B;
      const gridColor = cssVar('--line-soft', '#ecf0e8');
      const textColor = cssVar('--muted', '#607065');
      const colorA = cssVar('--accent-a', '#98ad96');
      const colorB = cssVar('--accent-b', '#2f6b4f');

      const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}` });
      for (let i = 0; i <= 4; i++) {
        const y = T + i / 4 * h;
        svg.append(svgEl('line', { x1: L, x2: W - R, y1: y, y2: y, stroke: gridColor, 'stroke-dasharray': '3 4' }));
        svg.append(svgEl('text', { x: L - 8, y: y + 3, fill: textColor, 'font-size': 9, 'text-anchor': 'end' }, fmt(maxY * (1 - i / 4), maxY < 10 ? 1 : 0)));
      }
      for (let i = 0; i <= 5; i++)
        svg.append(svgEl('text', { x: L + w * i / 5, y: H - 6, fill: textColor, 'font-size': 10, 'text-anchor': 'middle' }, fmt(maxX * i / 5, maxX < 5 ? 1 : 0) + 's'));

      const clampY = yVal => Math.max(T, Math.min(T + h, T + h - (yVal / maxY) * h));
      for (const s of series) {
        const pts = s.points.map(p => `${L + Math.max(0, Math.min(1, p.x / maxX)) * w},${clampY(p.y)}`).join(' ');
        const poly = svgEl('polyline', { points: pts, fill: 'none', stroke: s.run.side === 'Baseline' ? colorA : colorB, 'stroke-width': s.run.side === 'Baseline' ? 1.4 : 2, opacity: series.length > 2 ? 0.72 : 1 });
        poly.append(svgEl('title', {}, `${s.run.side === 'Baseline' ? '基线 A' : '待测 B'} 第${s.run.round}轮`));
        svg.append(poly);
      }
      const cursor = svgEl('line', { y1: T, y2: T + h, stroke: textColor, 'stroke-dasharray': '3 3', visibility: 'hidden' }); svg.append(cursor);
      const tip = el('div', 'tooltip'); tip.hidden = true;
      container.append(svg, tip);
      svg.addEventListener('pointermove', ev => {
        const rect = svg.getBoundingClientRect();
        if (!rect.width || rect.width <= 0) return;
        const px = (ev.clientX - rect.left) / rect.width * W;
        const t = Math.max(0, Math.min(maxX, (px - L) / w * maxX));
        cursor.setAttribute('x1', L + t / maxX * w); cursor.setAttribute('x2', L + t / maxX * w); cursor.setAttribute('visibility', 'visible');
        const lines = [fmt(t, 2) + ' s'];
        for (const s of series.slice(0, 10)) {
          let lo = 0, hi = s.points.length - 1;
          while (lo < hi) { const mid = (lo + hi) >> 1; if (s.points[mid].x < t) lo = mid + 1; else hi = mid; }
          if (lo > 0 && Math.abs(s.points[lo - 1].x - t) < Math.abs(s.points[lo].x - t)) lo = lo - 1;
          const p = s.points[lo];
          lines.push(`${s.run.side === 'Baseline' ? 'A' : 'B'} R${s.run.round}: ${fmt(p.y, 2)} ${unit}`);
        }
        tip.textContent = lines.join('\n'); tip.hidden = false;
        tip.style.left = Math.max(0, Math.min(rect.width - 190, ev.clientX - rect.left + 12)) + 'px'; tip.style.top = '8px';
      });
      svg.addEventListener('pointerleave', () => { tip.hidden = true; cursor.setAttribute('visibility', 'hidden'); });
    }

    function renderRoundChart(sc) {
      const box = byId('round-chart'); box.replaceChildren();
      const runs = state.model.runs.filter(r => r.scenarioId === sc.id);
      const pts = runs.map(r => ({ round: r.round, side: r.side, value: cpuRate(r.metrics), success: r.success })).filter(p => p.value !== null);

      // Fallback to stored baseline rounds when UsesStoredBaseline is true
      if (D.get(state.model.source, 'UsesStoredBaseline') === true && !pts.some(p => p.side === 'Baseline')) {
        const histRounds = D.get(D.get(state.model.source, 'BaselineRounds'), sc.id);
        if (Array.isArray(histRounds)) {
          histRounds.forEach((m, idx) => {
            const v = cpuRate(m);
            if (v !== null) {
              pts.push({ round: idx + 1, side: 'Baseline', value: v, success: D.get(m, 'MeasurementValid') !== false });
            }
          });
        }
      }

      if (!pts.length) { box.append(el('div', 'chart-empty', '无逐轮 CPU 数据。')); byId('round-statistics').textContent = ''; return; }
      const W = Math.max(300, box.clientWidth || 420), H = 195, L = 42, R = 14, T = 16, B = 30, w = W - L - R, h = H - T - B;
      const max = Math.max(1, ...pts.map(p => p.value)) * 1.15;
      const rounds = [...new Set(pts.map(p => p.round))].sort((a, b) => a - b);
      const colorA = cssVar('--accent-a', '#98ad96');
      const colorB = cssVar('--accent-b', '#2f6b4f');
      const badColor = cssVar('--bad', '#b83b32');
      const textColor = cssVar('--muted', '#607065');
      const gridColor = cssVar('--line-soft', '#ecf0e8');

      const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}` });
      for (let i = 0; i < 4; i++) {
        const y = T + i * h / 3;
        svg.append(svgEl('line', { x1: L, x2: W - R, y1: y, y2: y, stroke: gridColor, 'stroke-dasharray': '3 4' }));
        svg.append(svgEl('text', { x: L - 6, y: y + 3, 'font-size': 9, 'text-anchor': 'end', fill: textColor }, fmt(max * (1 - i / 3), 1)));
      }
      const pos = rounds.map((_, i) => L + (i + 0.5) * w / rounds.length);
      rounds.forEach((r, i) => svg.append(svgEl('text', { x: pos[i], y: H - 8, 'text-anchor': 'middle', 'font-size': 10, fill: textColor }, 'R' + r)));
      for (const side of ['Baseline', 'Candidate']) {
        const cur = pts.filter(p => p.side === side).sort((a, b) => a.round - b.round);
        const col = side === 'Baseline' ? colorA : colorB;
        if (!cur.length) continue;
        const offset = state.model.kind === 'comparison' ? (side === 'Baseline' ? -4 : 4) : 0;
        if (cur.length > 1) {
          const line = cur.map(p => `${pos[rounds.indexOf(p.round)] + offset},${T + h - p.value / max * h}`).join(' ');
          svg.append(svgEl('polyline', { points: line, fill: 'none', stroke: col, 'stroke-width': 1.5, opacity: 0.7 }));
        }
        for (const p of cur) {
          const c = svgEl('circle', { cx: pos[rounds.indexOf(p.round)] + offset, cy: T + h - p.value / max * h, r: 4.5, fill: p.success ? col : badColor });
          c.append(svgEl('title', {}, `${side === 'Baseline' ? '基线 A' : '待测 B'} R${p.round}: ${fmt(p.value, 3)} ms/s`));
          svg.append(c);
        }
      }
      box.append(svg);
      const statsA = D.distribution(pts.filter(p => p.side === 'Baseline').map(p => p.value));
      const statsB = D.distribution(pts.filter(p => p.side === 'Candidate').map(p => p.value));
      const parts = [];
      if (statsA.count) parts.push(`基线 A 中位数 ${fmt(statsA.median, 2)} ms/s（范围 ${fmt(statsA.min, 2)}–${fmt(statsA.max, 2)}）`);
      if (statsB.count) parts.push(`待测 B 中位数 ${fmt(statsB.median, 2)} ms/s · 范围 ${fmt(statsB.min, 2)}–${fmt(statsB.max, 2)} · 波动 ${statsB.cv === null ? '—' : fmt(statsB.cv * 100) + '%'}`);
      byId('round-statistics').textContent = parts.join(' | ');
    }

    function renderQuality(sc, runs) {
      const box = byId('quality-list'); box.replaceChildren();
      const cand = sc.candidate || {};
      const gc = D.get(cand, 'GcTelemetry');
      const selfCpu = D.num(D.get(cand, 'MonitorSelfCpuTimeMs'));
      const readOh = D.num(D.get(cand, 'SamplerReadOverheadMeanMs'));
      const ioR = D.num(D.get(cand, 'IoReadBytesTotal'));
      const ioW = D.num(D.get(cand, 'IoWriteBytesTotal'));
      const gdi = D.metric(cand, 'GdiObjectCount');
      const usr = D.metric(cand, 'UserObjectCount');

      const selfCpuText = selfCpu === null ? '—' : `${fmt(selfCpu, 2)} ms` + (readOh === null ? '' : `（每次记录耗时 ${fmt(readOh, 3)} ms）`);
      const ioText = `${ioR === null ? '—' : fmt(ioR / 1024, 1) + ' KB'} / ${ioW === null ? '—' : fmt(ioW / 1024, 1) + ' KB'}`;
      const gdiText = `${gdi === null ? '—' : fmt(gdi, 0)} / ${usr === null ? '—' : fmt(usr, 0)}`;
      const gcAlloc = gc && D.get(gc, 'Available') ? D.num(D.get(gc, 'AllocatedBytesPerSecond')) : null;
      const gcText = gc && D.get(gc, 'Available')
        ? `每秒 ${gcAlloc === null ? '—' : fmt(gcAlloc / 1024, 1) + ' KB'} · 回收 0/1/2代=${D.get(gc, 'Gen0CollectionsDelta', 0)}/${D.get(gc, 'Gen1CollectionsDelta', 0)}/${D.get(gc, 'Gen2CollectionsDelta', 0)}`
        : '未采集';

      const items = [
        ['有效轮数', `${runs.filter(r => r.success).length} / ${runs.length}（${execStateZh(sc.executionState)}）`],
        ['测试工具自身耗用 CPU', selfCpuText],
        ['磁盘读写（读 / 写）', ioText],
        ['界面对象数 (GDI / USER)', gdiText],
        ['内存分配与回收 (GC)', gcText]
      ];
      for (const [k, v] of items) { const row = el('div', 'quality-item'); row.append(el('span', '', k), el('strong', '', v)); box.append(row); }
      byId('quality-note').textContent = D.get(cand, 'ManagedMemoryNotes') || '以上均值为整段测试期间的时间加权平均。';
    }

    function renderPerfSummaryTable() {
      const table = byId('perf-summary-table');
      if (table) {
        for (const th of table.querySelectorAll('th.sortable')) {
          const active = th.dataset.sort === state.sortKey;
          th.setAttribute('aria-sort', active ? (state.sortAsc ? 'ascending' : 'descending') : 'none');
          if (!th.dataset.baseLabel) th.dataset.baseLabel = th.textContent.trim();
          th.textContent = th.dataset.baseLabel + (active ? (state.sortAsc ? ' ▲' : ' ▼') : '');
        }
      }

      const body = byId('perf-summary-body'); body.replaceChildren();
      const rows = [...getScenarios()].map(s => {
        const c = s.candidate || {};
        const gc = D.get(c, 'GcTelemetry');
        const priv = D.metric(c, 'PrivateBytes');
        const ws = D.num(D.get(c, 'PeakWorkingSetBytes'));
        const alloc = gc && D.get(gc, 'Available') ? D.num(D.get(gc, 'AllocatedBytesPerSecond')) : null;
        return {
          s, name: D.scenarioLabel(s.id), category: s.category,
          cpu: cpuRate(c),
          priv: priv === null ? null : priv / MB,
          ws: ws === null ? null : ws / MB,
          handles: D.metric(c, 'HandleCount'),
          threads: D.metric(c, 'ThreadCount'),
          gcText: alloc !== null ? fmt(alloc / 1024, 1) + ' KB/s' : '—'
        };
      });
      rows.sort((x, y) => {
        const a = x[state.sortKey], b = y[state.sortKey];
        const aMiss = a === null || a === undefined || (typeof a === 'number' && !Number.isFinite(a));
        const bMiss = b === null || b === undefined || (typeof b === 'number' && !Number.isFinite(b));
        if (aMiss && bMiss) return 0;
        if (aMiss) return 1;
        if (bMiss) return -1;
        const cmp = typeof a === 'string' ? a.localeCompare(b, 'zh-CN') : (a - b);
        return state.sortAsc ? cmp : -cmp;
      });
      for (const r of rows) {
        const tr = el('tr');
        const link = el('button', 'text-button', r.name); link.type = 'button'; link.style.marginTop = '0';
        link.onclick = () => { state.scenario = r.s.id; render(); };
        const tdName = el('td'); tdName.append(link);
        tr.append(tdName, el('td', '', categoryZh(r.category)),
          el('td', '', r.cpu === null ? '—' : fmt(r.cpu, 2)),
          el('td', '', r.priv === null ? '—' : fmt(r.priv, 1)),
          el('td', '', r.ws === null ? '—' : fmt(r.ws, 1)),
          el('td', '', r.handles === null ? '—' : fmt(r.handles, 0)),
          el('td', '', r.threads === null ? '—' : fmt(r.threads, 0)),
          el('td', '', r.gcText));
        const tdSt = el('td'); tdSt.append(badge(r.s.verdict)); tr.append(tdSt);
        body.append(tr);
      }
    }

    function aggregateStability(reports) {
      let totalOps = 0, okOps = 0, canceled = 0, crashes = 0, hangs = 0, recOk = 0, recAll = 0;
      const cleanChecks = [];
      for (const st of reports) {
        if (!st) continue;
        totalOps += D.num(D.get(st, 'TotalOperations')) || 0;
        okOps += D.num(D.get(st, 'SucceededOperations')) || 0;
        canceled += D.num(D.get(st, 'CanceledOperations')) || 0;
        crashes += D.num(D.get(st, 'CrashCount')) || 0;
        hangs += D.num(D.get(st, 'HangCount')) || 0;
        recOk += D.num(D.get(st, 'RecoverySuccesses')) || 0;
        recAll += D.num(D.get(st, 'RecoveryAttempts')) || 0;
        const ce = D.get(st, 'CleanExitVerified');
        if (ce !== null && ce !== undefined) cleanChecks.push(Boolean(ce));
      }
      return { totalOps, okOps, canceled, crashes, hangs, recOk, recAll, cleanChecks, count: reports.length };
    }

    function renderStability() {
      const isComparison = state.model.kind === 'comparison';
      const stabScenarios = state.model.scenarios.filter(s => s.category === 'Stability' || s.candidateStability || s.baselineStability);
      const candStabRuns = state.model.runs.filter(r => r.side !== 'Baseline' && r.stability).map(r => r.stability);
      const baseStabRuns = state.model.runs.filter(r => r.side === 'Baseline' && r.stability).map(r => r.stability);
      const candReports = candStabRuns.length ? candStabRuns : stabScenarios.map(s => s.candidateStability).filter(Boolean);
      const baseReports = baseStabRuns.length ? baseStabRuns : stabScenarios.map(s => s.baselineStability).filter(Boolean);

      const cAgg = aggregateStability(candReports);
      const bAgg = isComparison && baseReports.length ? aggregateStability(baseReports) : null;

      const kpis = byId('stability-kpis'); kpis.replaceChildren();
      const cards = [
        [
          isComparison ? '待测 B 操作成功率' : '操作成功率',
          cAgg.totalOps > 0 ? fmt(cAgg.okOps / cAgg.totalOps * 100, 1) + '%' : '—',
          `${cAgg.okOps} / ${cAgg.totalOps} 次操作 · 取消 ${cAgg.canceled} 次` + (bAgg && bAgg.totalOps > 0 ? ` · 基线 A ${fmt(bAgg.okOps / bAgg.totalOps * 100, 1)}% (${bAgg.okOps}/${bAgg.totalOps})` : '')
        ],
        [
          isComparison ? '待测 B 崩溃 / 卡死' : '崩溃 / 卡死',
          cAgg.count ? `${cAgg.crashes} / ${cAgg.hangs}` : '—',
          !cAgg.count ? '暂无稳定性数据' : (cAgg.crashes + cAgg.hangs === 0 ? '测试期间未发生崩溃或卡死' : '测试期间发生了崩溃或卡死') + (bAgg ? ` · 基线 A ${bAgg.crashes} / ${bAgg.hangs}` : '')
        ],
        [
          isComparison ? '待测 B 自动恢复' : '自动恢复',
          cAgg.recAll > 0 ? `${cAgg.recOk} / ${cAgg.recAll}` : '—',
          '异常后自动恢复次数' + (bAgg && bAgg.recAll > 0 ? ` · 基线 A ${bAgg.recOk} / ${bAgg.recAll}` : '')
        ],
        [
          '退出清理检查',
          cAgg.cleanChecks.includes(false) ? '有未释放资源' : cAgg.count && cAgg.cleanChecks.length === cAgg.count ? '清理干净' : '未记录',
          '检查退出时是否有对象或监听残留' + (bAgg && bAgg.cleanChecks.length ? ` · 基线 A ${bAgg.cleanChecks.every(Boolean) ? '清理干净' : '有残留'}` : '')
        ]
      ];
      for (const [title, val, sub] of cards) {
        const card = el('article', 'metric-card');
        card.append(el('div', 'metric-title', title), el('div', 'metric-value', val), el('div', 'metric-detail', sub));
        kpis.append(card);
      }

      const body = byId('stability-body'); body.replaceChildren();
      const events = [];

      const appendStabRow = (sc, sideLabel, isBase, st) => {
        const tr = el('tr');
        const tdName = el('td');
        if (sideLabel) {
          tdName.append(el('span', 'side-dot' + (isBase ? ' a' : '')), document.createTextNode(`${D.scenarioLabel(sc.id)} (${sideLabel})`));
        } else {
          tdName.textContent = D.scenarioLabel(sc.id);
        }
        const tdSt = el('td');
        tdSt.append(isBase ? badge('measured', '基线') : badge(sc.verdict));
        if (st && D.get(st, 'ShortWindowUnreliable') === true) {
          const sw = badge('inconclusive', '短窗不可靠');
          sw.title = '测试时间较短，增长趋势可能不准，仅供参考';
          tdSt.append(document.createTextNode(' '), sw);
        }

        if (!st) {
          tr.append(tdName, el('td', '', sc.unsupported ? '暂不支持' : '—'), el('td', '', '—'), el('td', '', '—'), el('td', '', '—'), el('td', '', '—'), el('td', '', '—'), el('td', '', '—'), tdSt);
          body.append(tr);
          return;
        }

        const cleanExit = D.get(st, 'CleanExitVerified');
        const comOwners = D.get(st, 'LeakedComOwnersAtExit');
        const subs = D.get(st, 'LeakedSubscriptionsAtExit');
        const mta = D.get(st, 'LeakedMtaCookiesAtExit');
        const comTxt = cleanExit === null ? '未记录'
          : cleanExit ? '清理干净 (0 残留)'
          : `有残留 (COM=${comOwners ?? '?'}, 订阅=${subs ?? '?'}, MTA=${mta ?? '?'})`;

        const tdSlope = el('td', '', `${fmt(D.get(st, 'PrivateBytesSlopeMbPerMin'), 3)} (R²=${fmt(D.get(st, 'PrivateBytesSlopeR2'), 2)})`);
        tr.append(
          tdName,
          el('td', '', `${D.get(st, 'TotalOperations', 0)} (${fmt(D.get(st, 'SuccessRatePercent'), 1)}%) · 取消 ${D.get(st, 'CanceledOperations', 0)}`),
          el('td', '', `${D.get(st, 'CrashCount', 0)} / ${D.get(st, 'HangCount', 0)}`),
          el('td', '', `${D.get(st, 'RecoverySuccesses', 0)} / ${D.get(st, 'RecoveryAttempts', 0)}`),
          tdSlope,
          el('td', '', `${fmt(D.get(st, 'HandleSlopePerMin'), 1)} / ${fmt(D.get(st, 'ThreadSlopePerMin'), 1)} / ${fmt(D.get(st, 'GdiSlopePerMin'), 1)}`),
          el('td', '', `断续 ${D.get(st, 'AudioDiscontinuities') ?? '—'} · 溢出 ${D.get(st, 'AudioOverflowFrames') ?? '—'} · 欠载 ${D.get(st, 'AudioUnderrunCount') ?? '—'}`),
          el('td', '', comTxt),
          tdSt
        );
        body.append(tr);
        for (const ev of D.get(st, 'Timeline') || []) {
          events.push({ sc: sideLabel ? `${D.scenarioLabel(sc.id)} [${sideLabel}]` : D.scenarioLabel(sc.id), ...ev });
        }
      };

      for (const sc of stabScenarios) {
        if (isComparison) {
          if (sc.baselineStability) appendStabRow(sc, '基线 A', true, sc.baselineStability);
          appendStabRow(sc, '待测 B', false, sc.candidateStability);
        } else {
          appendStabRow(sc, null, false, sc.candidateStability);
        }
      }
      if (!body.children.length) {
        const tr = el('tr'), td = el('td', 'muted', '本次测试未包含稳定性项目。'); td.colSpan = 9; tr.append(td); body.append(tr);
      }

      const tl = byId('stability-timeline'); tl.replaceChildren();
      byId('stability-event-count').textContent = `${events.length} 条记录`;
      if (!events.length) { tl.append(el('p', 'muted', '测试期间没有发生异常或恢复事件。')); return; }
      for (const ev of events) {
        const row = el('div', 'timeline-item');
        const sev = String(D.get(ev, 'Severity', 'Info')).toLowerCase();
        const elapsed = D.num(D.get(ev, 'ElapsedSeconds'));
        row.append(
          el('span', 'timeline-time', elapsed === null ? '—' : fmt(elapsed, 1) + 's'),
          badge(sev === 'error' ? 'error' : sev === 'warning' ? 'inconclusive' : sev === 'recovery' ? 'improved' : 'measured', D.get(ev, 'Kind', sev)),
          el('strong', '', ev.sc),
          el('span', '', D.get(ev, 'Message', ''))
        );
        tl.append(row);
      }
    }

    function renderLatency() {
      const isComparison = state.model.kind === 'comparison';
      const allEntries = [];
      const allUnmeasured = [];
      for (const sc of state.model.scenarios) {
        const cRep = sc.candidateLatency;
        const bRep = isComparison ? sc.baselineLatency : null;
        const cList = D.get(cRep, 'Series') || [];
        const bList = D.get(bRep, 'Series') || [];

        const matchedBaseNames = new Set();
        if (cList.length) {
          cList.forEach(s => {
            const name = D.get(s, 'Name');
            const matchedBase = bList.find(bs => D.get(bs, 'Name') === name) || null;
            if (matchedBase) matchedBaseNames.add(name);
            allEntries.push({ scenario: sc, report: cRep, baseReport: bRep, series: s, baseSeries: matchedBase });
          });
        }
        for (const bs of bList) {
          const bName = D.get(bs, 'Name');
          if (!matchedBaseNames.has(bName)) {
            allEntries.push({ scenario: sc, report: bRep, baseReport: bRep, series: bs, baseSeries: null, baselineOnly: true });
          }
        }

        for (const u of D.get(cRep, 'UnmeasuredSegments') || []) allUnmeasured.push(`[${D.scenarioLabel(sc.id)}] ${u}`);
      }

      const sel = byId('latency-series-select'); sel.replaceChildren();
      allEntries.forEach((entry, idx) => {
        const o = document.createElement('option');
        o.value = String(idx);
        o.textContent = `${D.scenarioLabel(entry.scenario.id)} · ${D.get(entry.series, 'Name')}` + (entry.baselineOnly ? ' (仅基线)' : '');
        sel.append(o);
      });
      if (state.latencyIndex >= allEntries.length) state.latencyIndex = 0;
      sel.value = String(state.latencyIndex);

      const kpis = byId('latency-kpis'); kpis.replaceChildren();
      const activeEntry = allEntries[state.latencyIndex];
      if (activeEntry) {
        const s = activeEntry.series;
        const bs = activeEntry.baseSeries;
        const valid = (D.num(D.get(s, 'ValidSampleCount')) ?? 0) > 0;
        const baseValid = bs && (D.num(D.get(bs, 'ValidSampleCount')) ?? 0) > 0;
        const p50Delta = valid && baseValid ? deltaDisplay(D.get(bs, 'P50'), D.get(s, 'P50'), 'ms', 2, true) : null;
        const p95Delta = valid && baseValid ? deltaDisplay(D.get(bs, 'P95'), D.get(s, 'P95'), 'ms', 2, true) : null;
        const jitDelta = valid && baseValid ? deltaDisplay(D.get(bs, 'JitterMs'), D.get(s, 'JitterMs'), 'ms', 2, true) : null;

        const latCards = [
          { title: '常见耗时（中位 P50）', val: valid ? fmt(D.get(s, 'P50'), 2) + ' ms' : '未测得', delta: p50Delta, sub: baseValid ? `基线 A ${fmt(D.get(bs, 'P50'), 2)} ms · ${D.methodLabel(D.get(s, 'Method'))}` : D.methodLabel(D.get(s, 'Method')) },
          { title: '较慢情况（P95 / P99）', val: valid ? `${fmt(D.get(s, 'P95'), 2)} / ${fmt(D.get(s, 'P99'), 2)} ms` : '未测得', delta: p95Delta, sub: baseValid ? `基线 A ${fmt(D.get(bs, 'P95'), 2)} / ${fmt(D.get(bs, 'P99'), 2)} ms` : `最大 ${valid ? fmt(D.get(s, 'Max'), 2) + ' ms' : '—'}` },
          { title: '耗时波动（抖动）', val: valid ? fmt(D.get(s, 'JitterMs'), 2) + ' ms' : '—', delta: jitDelta, sub: baseValid ? `基线 A ${fmt(D.get(bs, 'JitterMs'), 2)} ms · 标准差 ${fmt(D.get(s, 'StdDev'), 2)} ms` : `标准差 ${valid ? fmt(D.get(s, 'StdDev'), 2) + ' ms' : '—'}` },
          { title: '有效样本 / 丢弃', val: `${D.get(s, 'ValidSampleCount', 0)} / ${D.get(s, 'DroppedSampleCount', 0)}`, delta: null, sub: `计时来源：${clockZh(D.get(s, 'ClockDomain', 'LocalQpc'))}` + (baseValid ? ` · 基线 ${D.get(bs, 'ValidSampleCount', 0)}/${D.get(bs, 'DroppedSampleCount', 0)}` : '') }
        ];
        for (const c of latCards) {
          const card = el('article', 'metric-card');
          const detail = el('div', 'metric-detail');
          if (c.delta && c.delta.hasDelta) detail.append(el('span', 'metric-delta' + (c.delta.cls ? ' ' + c.delta.cls : ''), c.delta.text));
          detail.append(document.createTextNode(c.sub));
          card.append(el('div', 'metric-title', c.title), el('div', 'metric-value', c.val), detail);
          kpis.append(card);
        }
        C.renderHistogram(byId('latency-histogram'), s);
        C.renderStageWaterfall(byId('latency-stages'), D.get(activeEntry.report, 'Stages') || [], D.get(activeEntry.baseReport, 'Stages') || []);
        const notes = [
          D.get(activeEntry.report, 'BottleneckSummary'),
          D.get(activeEntry.report, 'ConfidenceNote'),
          D.get(s, 'ConfidenceNote'),
          D.get(s, 'Notes')
        ].filter(Boolean);
        byId('latency-bottleneck').textContent = notes.join(' · ');
      } else {
        byId('latency-histogram').replaceChildren(el('div', 'chart-empty', '本次测试未包含延迟项目。'));
        byId('latency-stages').replaceChildren(el('div', 'chart-empty', '暂无分环节耗时数据。'));
        byId('latency-bottleneck').textContent = '勾选「延迟」测试后，即可查看启动、音量、音频转发和网络等耗时分布。';
      }

      const tbody = byId('latency-table-body'); tbody.replaceChildren();
      const addLatencyRow = (scenario, sideLabel, isBase, s, deltaNote) => {
        const valid = (D.num(D.get(s, 'ValidSampleCount')) ?? 0) > 0;
        const tr = el('tr');
        const tdSc = el('td');
        if (sideLabel) tdSc.append(el('span', 'side-dot' + (isBase ? ' a' : '')), document.createTextNode(`${D.scenarioLabel(scenario.id)} (${sideLabel})`));
        else tdSc.textContent = D.scenarioLabel(scenario.id);

        const tdName = el('td');
        tdName.append(document.createTextNode(D.get(s, 'Name', '')));
        if (deltaNote) tdName.append(el('span', 'confidence', deltaNote));
        const conf = D.get(s, 'ConfidenceNote');
        if (conf) tdName.append(el('span', 'confidence', conf));

        const mText = D.methodLabel(D.get(s, 'Method'));
        const mTag = el('span', 'method-tag', mText);
        if (METHOD_HINT[mText]) mTag.title = METHOD_HINT[mText];
        const tdMeth = el('td'); tdMeth.append(mTag);
        const rawClock = D.get(s, 'ClockDomain', 'LocalQpc');
        const tdClock = el('td', '', clockZh(rawClock));
        tdClock.title = String(rawClock || '');
        tr.append(
          tdSc,
          tdName,
          tdMeth,
          tdClock,
          el('td', '', `${D.get(s, 'ValidSampleCount', 0)} / ${D.get(s, 'DroppedSampleCount', 0)}`),
          el('td', '', valid ? fmt(D.get(s, 'P50'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'P90'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'P95'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'P99'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'Mean'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'Max'), 2) + ' ms' : '—'),
          el('td', '', valid ? fmt(D.get(s, 'JitterMs'), 2) + ' ms' : '—')
        );
        tbody.append(tr);
      };

      for (const entry of allEntries) {
        if (isComparison) {
          if (entry.baseSeries) addLatencyRow(entry.scenario, '基线 A', true, entry.baseSeries, null);
          let deltaNote = null;
          if (entry.baseSeries && (D.num(D.get(entry.baseSeries, 'ValidSampleCount')) ?? 0) > 0 && (D.num(D.get(entry.series, 'ValidSampleCount')) ?? 0) > 0) {
            const d50 = deltaDisplay(D.get(entry.baseSeries, 'P50'), D.get(entry.series, 'P50'), 'ms', 2, true);
            const d95 = deltaDisplay(D.get(entry.baseSeries, 'P95'), D.get(entry.series, 'P95'), 'ms', 2, true);
            deltaNote = `相对基线 A: P50 ${d50.text} · P95 ${d95.text}`;
          }
          addLatencyRow(entry.scenario, entry.baselineOnly ? '基线 A' : '待测 B', !!entry.baselineOnly, entry.series, deltaNote);
        } else {
          addLatencyRow(entry.scenario, null, false, entry.series, null);
        }
      }
      if (!tbody.children.length) {
        const tr = el('tr'), td = el('td', 'muted', '暂无延迟数据。'); td.colSpan = 12; tr.append(td); tbody.append(tr);
      }
      byId('latency-unmeasured').textContent = allUnmeasured.length ? '以下环节本次未测到（不含在数字内）：' + allUnmeasured.join(' | ') : '以上延迟均已标明实际测量方式。';
    }

    function renderComparison() {
      const sc = currentScenario();
      const body = byId('comparison-body'); body.replaceChildren();
      const box = byId('interval-chart'); box.replaceChildren();

      if (sc && sc.comparisons.length) {
        for (const m of sc.comparisons) {
          const tr = el('tr');
          const unit = m.unit ? ' ' + m.unit : '';
          const tdMetric = el('td', '', metricNameZh(m.name));
          tdMetric.title = m.name;
          tr.append(
            tdMetric,
            el('td', '', m.a === null ? '—' : fmt(m.a, 2) + unit),
            el('td', '', m.b === null ? '—' : fmt(m.b, 2) + unit)
          );
          const td = el('td');
          const d = m.percent === null
            ? (m.delta !== null ? ((m.delta > 0 ? '+' : '') + fmt(m.delta, 2) + unit) : '—')
            : (m.percent > 0 ? '+' : '') + fmt(m.percent) + '%';
          td.append(el('span', '', d + ' '), badge(m.status));
          if (m.interval) {
            const lo = D.num(D.get(m.interval, 'Lower95')), hi = D.num(D.get(m.interval, 'Upper95'));
            if (lo !== null && hi !== null) {
              td.append(el('span', 'confidence', `常见波动区间 [${fmt(lo, 2)}, ${fmt(hi, 2)}]${unit}`));
            }
          }
          tr.append(td); body.append(tr);
        }

        const ciRows = sc.comparisons.filter(m =>
          m.interval
          && D.num(D.get(m.interval, 'DecisionLimit')) > 0
          && D.num(D.get(m.interval, 'Lower95')) !== null
          && D.num(D.get(m.interval, 'Upper95')) !== null
          && D.num(D.get(m.interval, 'MeanDifference')) !== null
        );
        if (ciRows.length && state.round === 'all') {
          const W = Math.max(300, box.clientWidth || 420), H = Math.max(170, ciRows.length * 38 + 42), L = 128, R = 20, w = W - L - R;
          box.style.height = H + 'px';
          const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': '变化幅度与允许范围图' });
          const x = v => L + (Math.max(-3, Math.min(3, v)) + 3) / 6 * w;
          const bandColor = cssVar('--accent-soft', '#e6f1eb');
          const textColor = cssVar('--muted', '#607065');
          const badColor = cssVar('--bad', '#b83b32');
          const goodColor = cssVar('--good', '#2d7a4d');
          const warnColor = cssVar('--warn', '#c68a24');
          const slateColor = cssVar('--slate', '#52626d');

          svg.append(svgEl('rect', { x: x(-1), y: 10, width: x(1) - x(-1), height: H - 36, fill: bandColor }));
          svg.append(svgEl('line', { x1: x(0), x2: x(0), y1: 10, y2: H - 26, stroke: textColor, 'stroke-dasharray': '3 3' }));
          ciRows.forEach((m, i) => {
            const e = m.interval;
            const lim = D.num(D.get(e, 'DecisionLimit'));
            const lo = D.num(D.get(e, 'Lower95'));
            const hi = D.num(D.get(e, 'Upper95'));
            const mean = D.num(D.get(e, 'MeanDifference'));
            const loN = lo / lim, hiN = hi / lim, meanN = mean / lim;
            const y = 26 + i * 38;
            const col = m.status === 'regression' ? badColor
              : (m.status === 'improved' || m.status === 'stable') ? goodColor
              : m.status === 'unmeasured' ? slateColor
              : warnColor;
            const unit = m.unit ? ' ' + m.unit : '';

            const g = svgEl('g');
            const label = metricNameZh(m.name);
            g.append(svgEl('title', {}, `${label}: 平均变化 ${fmt(mean, 2)}${unit} · 常见波动区间 [${fmt(lo, 2)}, ${fmt(hi, 2)}]${unit} · 允许范围 ±${fmt(lim, 2)}${unit}`));
            g.append(svgEl('text', { x: 0, y: y + 3, fill: textColor, 'font-size': 10 }, label.slice(0, 14)));
            g.append(svgEl('line', { x1: x(loN), x2: x(hiN), y1: y, y2: y, stroke: col, 'stroke-width': 3, 'stroke-linecap': 'round' }));
            g.append(svgEl('circle', { cx: x(meanN), cy: y, r: 4, fill: col }));

            if (loN < -3) {
              const lx = x(-3);
              const arrowL = svgEl('polygon', { points: `${lx - 6},${y} ${lx + 1},${y - 4} ${lx + 1},${y + 4}`, fill: col });
              arrowL.append(svgEl('title', {}, `下界超出 -3 倍允许范围 (${fmt(loN, 1)}×)`));
              g.append(arrowL);
            }
            if (hiN > 3) {
              const rx = x(3);
              const arrowR = svgEl('polygon', { points: `${rx + 6},${y} ${rx - 1},${y - 4} ${rx - 1},${y + 4}`, fill: col });
              arrowR.append(svgEl('title', {}, `上界超出 +3 倍允许范围 (${fmt(hiN, 1)}×)`));
              g.append(arrowR);
            }
            svg.append(g);
          });
          for (const v of [-3, -1, 0, 1, 3]) {
            svg.append(svgEl('text', { x: x(v), y: H - 8, 'text-anchor': 'middle', fill: textColor, 'font-size': 9 }, v === 0 ? '0' : `${v > 0 ? '+' : ''}${v}×`));
          }
          box.append(svg);
        } else {
          box.style.height = '';
          box.append(el('div', 'chart-empty', state.round !== 'all' ? '查看单轮数据时不显示多轮波动区间，请切回「全部轮数」。' : '至少对比 3 轮以上才会显示波动区间图。'));
        }
      } else {
        const tr = el('tr'), td = el('td', 'muted', state.model.kind === 'run' ? '本次是单版本测试，没有对比数据；如需对比，请在「开始测试」的高级设置中选择「双版本对比」。' : '该项目暂无对比指标。');
        td.colSpan = 4; tr.append(td); body.append(tr);
        box.style.height = '';
        box.append(el('div', 'chart-empty', '单版本测试没有对比图。'));
      }

      const buckets = byId('comparison-buckets'); buckets.replaceChildren();
      const regs = D.get(state.model.source, 'RegressionsSummary') || [];
      const imps = D.get(state.model.source, 'ImprovementsSummary') || [];
      const lims = state.model.warnings || [];
      for (const [title, items] of [['变差的项目', regs], ['变好的项目', imps], ['注意事项与限制', lims]]) {
        const card = el('div', 'finding');
        card.append(el('h3', '', title + ` (${items.length})`));
        if (!items.length) card.append(el('p', 'muted', '无'));
        else { const ul = el('ul'); for (const it of items.slice(0, 12)) ul.append(el('li', '', String(it))); card.append(ul); }
        buckets.append(card);
      }
    }

    function renderAiTab() {
      renderReviewInto(byId('ai-content'), byId('ai-state'));
      const box = byId('review-log'); box.replaceChildren();
      const revs = state.model.reviewHistory || [];
      byId('review-revision-count').textContent = `${revs.length} 条记录`;
      if (!revs.length) { box.append(el('p', 'muted', '暂无历史版本记录。')); return; }
      for (const entry of [...revs].reverse()) {
        const det = el('details');
        det.append(el('summary', '', `第 ${entry.Number} 版 · ${entry.Review.Author.Model} · ${entry.Review.GeneratedUtc}`));
        const div = el('div');
        div.append(el('p', '', entry.Review.Summary));
        for (const f of entry.Review.Findings) div.append(el('p', 'muted', `• ${f.Title}: ${f.Detail}`));
        det.append(div);
        box.append(det);
      }
    }

    function renderEvidence() {
      const runs = filteredRuns(state.scenario === '__all__' || !state.scenario ? '__all__' : state.scenario);
      const body = byId('runs-body'); body.replaceChildren();
      byId('run-count').textContent = `${runs.length} 条记录`;
      for (const run of runs) {
        const tr = el('tr');
        const tdSide = el('td'); tdSide.append(el('span', 'side-dot' + (run.side === 'Baseline' ? ' a' : '')), document.createTextNode(run.side === 'Baseline' ? '基线 A' : '待测 B'));
        const tdSt = el('td'); tdSt.append(badge(run.status)); tdSt.title = run.error;

        const hasDetails = Boolean(run.error) || (run.observations && Object.keys(run.observations).length > 0) || Boolean(run.quality);
        const toggleBtn = el('button', 'text-button run-expand-btn', '详情');
        toggleBtn.type = 'button';
        toggleBtn.style.marginTop = '0';
        toggleBtn.style.marginLeft = '6px';
        toggleBtn.setAttribute('aria-expanded', 'false');
        if (hasDetails) tdSt.append(toggleBtn);

        const dur = D.num(D.get(run.metrics, 'DurationSeconds'));
        const cpu = D.num(D.get(run.metrics, 'TotalCpuTimeMs'));
        const priv = D.metric(run.metrics, 'PrivateBytes');
        const scCnt = D.num(D.get(run.metrics, 'SampleCount'));

        tr.append(
          el('td', '', `#${run.order} · 第 ${run.round ?? '—'} 轮`),
          el('td', '', D.scenarioLabel(run.scenarioId)),
          el('td', '', categoryZh(run.category)),
          tdSide,
          el('td', '', dur === null ? '—' : fmt(dur, 2) + ' 秒'),
          el('td', '', cpu === null ? '—' : fmt(cpu, 2) + ' ms'),
          el('td', '', priv === null ? '—' : fmt(priv / MB, 1) + ' MB'),
          el('td', '', scCnt === null ? '—' : fmt(scCnt, 0)),
          tdSt
        );
        body.append(tr);

        if (hasDetails) {
          const detailTr = el('tr', 'run-detail-row');
          detailTr.hidden = true;
          const detailTd = el('td'); detailTd.colSpan = 9;
          if (run.error) {
            const errP = el('p', 'run-error-line', '错误原因：' + run.error);
            detailTd.append(errP);
          }
          const metaLine = el('p', 'muted', `执行状态：${execStateZh(run.executionState)} · 功能分类：${moduleZh(run.module)}`);
          detailTd.append(metaLine);
          const obsPre = el('pre', 'run-obs-pre', JSON.stringify({ Observations: run.observations || {}, SamplingQuality: run.quality || null }, null, 2));
          detailTd.append(obsPre);
          detailTr.append(detailTd);
          body.append(detailTr);

          toggleBtn.onclick = () => {
            const open = detailTr.hidden;
            detailTr.hidden = !open;
            toggleBtn.textContent = open ? '收起' : '详情';
            toggleBtn.setAttribute('aria-expanded', String(open));
          };
        }
      }
      if (!runs.length) { const tr = el('tr'), td = el('td', 'muted', '无匹配测量记录。'); td.colSpan = 9; tr.append(td); body.append(tr); }

      const details = byId('details-panel');
      const rawPre = byId('raw-evidence');
      rawPre.textContent = '';
      details.ontoggle = () => {
        if (details.open) {
          rawPre.textContent = JSON.stringify({
            Protocol: state.model.protocol,
            Environment: state.model.environment,
            Limitations: state.model.warnings,
            Runs: runs.map(r => ({ Order: r.order, Round: r.round, Side: r.side, Scenario: r.scenarioId, Module: r.module, State: r.executionState, Error: r.error, SamplingQuality: r.quality, Latency: r.latency, Stability: r.stability, Observations: r.observations }))
          }, null, 2);
        }
      };
      if (details.open) details.ontoggle();
    }

    function exportFile(filename, content, mime) {
      const blob = new Blob([content], { type: mime });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a'); a.href = url; a.download = filename; a.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    }

    function wireControls() {
      for (const btn of rootEl.querySelectorAll('.view-tabs [data-view]')) {
        btn.onclick = () => setView(btn.dataset.view);
      }
      const lm = byId('landscape-metric'); if (lm) lm.onchange = renderLandscape;
      const cs = byId('category-select'); if (cs) cs.onchange = e => { state.category = e.target.value; state.scenario = state.view === 'evidence' ? '__all__' : ''; render(); };
      const ss = byId('scenario-select'); if (ss) ss.onchange = e => { state.scenario = e.target.value; state.round = 'all'; render(); };
      const rs = byId('round-select'); if (rs) rs.onchange = e => { state.round = e.target.value; render(); };
      const ls = byId('latency-series-select'); if (ls) ls.onchange = e => { state.latencyIndex = Number(e.target.value) || 0; renderLatency(); };
      for (const btn of rootEl.querySelectorAll('[data-metric]')) {
        btn.onclick = () => { state.metric = btn.dataset.metric; renderPerformance(); };
      }
      for (const th of rootEl.querySelectorAll('#perf-summary-table th.sortable')) {
        th.onclick = () => {
          const k = th.dataset.sort;
          if (state.sortKey === k) state.sortAsc = !state.sortAsc; else { state.sortKey = k; state.sortAsc = true; }
          renderPerfSummaryTable();
        };
      }
      const ej = byId('export-json'); if (ej) ej.onclick = () => { if (!state.model) return; exportFile('benchmark-report.json', JSON.stringify(buildExportEnvelope(state.model), null, 2), 'application/json;charset=utf-8'); };
      const em = byId('export-md'); if (em) em.onclick = () => { if (!state.model) return; exportFile('benchmark-report.md', buildMarkdownFromModel(state.model), 'text/markdown;charset=utf-8'); };
      const ec = byId('export-csv'); if (ec) ec.onclick = () => { if (!state.model) return; exportFile('benchmark-runs.csv', buildCsvFromModel(state.model), 'text/csv;charset=utf-8'); };

      // Debounced ResizeObserver to redraw SVG charts cleanly on viewport resize (zero idle polling)
      let resizeTimer = null;
      let lastWidth = rootEl.clientWidth;
      const scheduleRedraw = () => {
        if (!state.model || rootEl.offsetParent === null) return;
        const w = rootEl.clientWidth;
        if (w <= 0 || w === lastWidth) return;
        lastWidth = w;
        clearTimeout(resizeTimer);
        resizeTimer = setTimeout(() => {
          if (!state.model || rootEl.offsetParent === null) return;
          if (state.view === 'performance') renderPerformance();
          else if (state.view === 'latency') renderLatency();
          else if (state.view === 'comparison') renderComparison();
        }, 120);
      };
      if (typeof ResizeObserver === 'function') {
        const ro = new ResizeObserver(scheduleRedraw);
        ro.observe(rootEl);
      } else {
        window.addEventListener('resize', scheduleRedraw);
      }
    }

    function render() {
      if (!state.model) return;
      const m = state.model;
      byId('dataset-title').textContent = m.title;
      const tag = byId('data-tag');
      tag.textContent = m.demo ? '示例数据' : m.kind === 'comparison' ? (D.get(m.source, 'UsesStoredBaseline') ? '历史基线对比' : '版本对比') : '单版本测试';
      tag.className = 'dataset-tag' + (!m.demo ? ' real' : '');
      const pTag = byId('profile-tag'); if (pTag) pTag.textContent = '模式：' + profileZh(m.profile || 'Standard');
      const dt = new Date(m.timestamp);
      byId('dataset-date').textContent = !m.timestamp || Number.isNaN(dt.getTime()) ? m.sourceName : dt.toLocaleString('zh-CN', { hour12: false });
      const binding = byId('report-binding'); if (binding) binding.textContent = m.reportHash ? '校验码 ' + m.reportHash.slice(0, 12) : '本地离线报告';

      for (const lg of rootEl.querySelectorAll('.legend, .landscape-legend')) {
        lg.hidden = m.kind !== 'comparison';
      }
      for (const sec of rootEl.querySelectorAll('[data-view-section]'))
        sec.hidden = !sec.dataset.viewSection.split(' ').includes(state.view);
      for (const btn of rootEl.querySelectorAll('.view-tabs [data-view]')) {
        const sel = btn.dataset.view === state.view;
        btn.classList.toggle('selected', sel);
        btn.setAttribute('aria-pressed', String(sel));
      }
      for (const btn of rootEl.querySelectorAll('[data-metric]')) {
        const sel = btn.dataset.metric === state.metric;
        btn.classList.toggle('selected', sel);
        btn.setAttribute('aria-pressed', String(sel));
      }

      if (state.view === 'overview') renderOverview();
      else if (state.view === 'performance') { renderFilters(); renderPerformance(); }
      else if (state.view === 'stability') renderStability();
      else if (state.view === 'latency') renderLatency();
      else if (state.view === 'comparison') { renderFilters(); renderComparison(); }
      else if (state.view === 'ai') renderAiTab();
      else if (state.view === 'evidence') { renderFilters(); renderEvidence(); }
    }

    wireControls();
    return {
      setModel, setView, render, jumpScenario,
      getCsv: () => state.model ? buildCsvFromModel(state.model) : '',
      getMarkdown: () => state.model ? buildMarkdownFromModel(state.model) : '',
      getExportEnvelope: () => state.model ? buildExportEnvelope(state.model) : null
    };
  }

  window.BenchmarkWorkspace = { createReportRenderer, csvNum, csvCell, buildCsvFromModel, buildMarkdownFromModel, buildExportEnvelope };
})();
