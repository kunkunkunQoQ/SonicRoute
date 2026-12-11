(function () {
  'use strict';
  const D = window.BenchmarkData;
  const fmt = (v, digits = 1) => D.num(v) === null ? '—' : v.toLocaleString('zh-CN', { minimumFractionDigits: digits, maximumFractionDigits: digits });
  const svgEl = (tag, attrs, text) => {
    const e = document.createElementNS('http://www.w3.org/2000/svg', tag);
    for (const [k, v] of Object.entries(attrs || {})) e.setAttribute(k, String(v));
    if (text !== undefined) e.textContent = text;
    return e;
  };

  function cssVar(name, fallback) {
    return getComputedStyle(document.documentElement).getPropertyValue(name).trim() || fallback;
  }

  function resolveColor(color, fallbackVar, fallbackHex) {
    if (typeof color === 'string' && color.startsWith('--')) return cssVar(color, fallbackHex);
    return color || cssVar(fallbackVar, fallbackHex);
  }

  function renderHistogram(container, series) {
    container.replaceChildren();
    const rawBins = D.get(series, 'Histogram') || [];
    const bins = rawBins
      .map(b => ({
        lower: D.num(D.get(b, 'LowerMs')),
        upper: D.num(D.get(b, 'UpperMs')),
        count: Math.max(0, D.num(D.get(b, 'Count')) ?? 0)
      }))
      .filter(b => b.lower !== null || b.upper !== null || b.count > 0);

    if (!bins.length) {
      const empty = document.createElement('div');
      empty.className = 'chart-empty';
      empty.textContent = '暂无分布数据。';
      container.append(empty);
      return;
    }

    const W = Math.max(320, container.clientWidth || 440), H = 200, L = 40, R = 16, T = 18, B = 32;
    const w = W - L - R, h = H - T - B;
    const maxCount = Math.max(1, ...bins.map(b => b.count));
    const gridColor = cssVar('--line', '#e0e6db');
    const textColor = cssVar('--muted', '#738273');
    const barColor = cssVar('--accent', '#3d6b52');
    const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': '延迟样本分布直方图' });

    for (let i = 0; i <= 3; i++) {
      const y = T + i * h / 3;
      svg.append(svgEl('line', { x1: L, x2: W - R, y1: y, y2: y, stroke: gridColor, 'stroke-dasharray': '3 4' }));
      svg.append(svgEl('text', { x: L - 6, y: y + 3, 'font-size': 9, 'text-anchor': 'end', fill: textColor }, fmt(maxCount * (1 - i / 3), 0)));
    }

    const slotW = w / bins.length;
    const gap = slotW > 6 ? 3 : slotW > 3 ? 1 : 0;
    const barW = Math.max(1, slotW - gap);
    bins.forEach((b, i) => {
      const bh = Math.max(0, Math.min(h, (b.count / maxCount) * h));
      const x = L + i * slotW + gap / 2;
      const rect = svgEl('rect', {
        x, y: T + h - Math.max(b.count > 0 ? 1 : 0, bh),
        width: barW, height: b.count > 0 ? Math.max(1, bh) : 0,
        rx: barW >= 4 ? 3 : 1, fill: barColor, opacity: 0.84
      });
      rect.append(svgEl('title', {}, `${fmt(b.lower, 2)}–${fmt(b.upper, 2)} ms: ${b.count} 样本`));
      svg.append(rect);
      if (i === 0 || i === bins.length - 1 || i === Math.floor(bins.length / 2)) {
        const lbl = b.lower === null ? '—' : fmt(b.lower, 1) + 'ms';
        svg.append(svgEl('text', { x: x + barW / 2, y: H - 10, 'font-size': 9, 'text-anchor': 'middle', fill: textColor }, lbl));
      }
    });
    container.append(svg);
  }

  function renderStageWaterfall(container, stages, baselineStages) {
    container.replaceChildren();
    const valid = (stages || []).filter(s => D.num(D.get(s, 'MedianMs')) !== null || D.num(D.get(s, 'MeanMs')) !== null);
    if (!valid.length) {
      const empty = document.createElement('div');
      empty.className = 'chart-empty';
      empty.textContent = '该项目暂无分环节耗时数据。';
      container.append(empty);
      return;
    }

    const baseMap = new Map();
    for (const bs of baselineStages || []) {
      const name = D.get(bs, 'StageName');
      if (name) baseMap.set(name, bs);
    }

    const maxVal = Math.max(0.1, ...valid.map(s => {
      const bs = baseMap.get(D.get(s, 'StageName'));
      return Math.max(
        D.num(D.get(s, 'P99Ms')) || 0,
        D.num(D.get(s, 'P95Ms')) || 0,
        D.num(D.get(s, 'MedianMs')) || 0,
        D.num(D.get(s, 'MeanMs')) || 0,
        D.num(D.get(bs, 'P95Ms')) || 0,
        D.num(D.get(bs, 'MedianMs')) || 0
      );
    }));

    for (const s of valid) {
      const row = document.createElement('div');
      row.className = 'stage-row';
      const stageName = D.get(s, 'StageName', '');
      const bs = baseMap.get(stageName);
      const p50 = D.num(D.get(s, 'MedianMs')) ?? D.num(D.get(s, 'MeanMs')) ?? 0;
      const p95 = D.num(D.get(s, 'P95Ms'));
      const p99 = D.num(D.get(s, 'P99Ms'));
      const baseP50 = bs ? (D.num(D.get(bs, 'MedianMs')) ?? D.num(D.get(bs, 'MeanMs'))) : null;
      const method = D.methodLabel(D.get(s, 'Method'));

      const head = document.createElement('div');
      head.className = 'stage-head';
      const title = document.createElement('strong');
      title.textContent = stageName;
      const tag = document.createElement('span');
      tag.className = 'method-tag';
      tag.textContent = method;
      const val = document.createElement('span');
      val.className = 'stage-val';
      const parts = [`P50 ${fmt(p50, 2)} ms`];
      if (p95 !== null) parts.push(`P95 ${fmt(p95, 2)} ms`);
      if (p99 !== null) parts.push(`P99 ${fmt(p99, 2)} ms`);
      if (baseP50 !== null) parts.push(`基线 A ${fmt(baseP50, 2)} ms`);
      val.textContent = parts.join(' · ');
      head.append(title, tag, val);

      const track = document.createElement('div');
      track.className = 'stage-track';
      if (p99 !== null && p99 > (p95 ?? p50)) {
        const tail99 = document.createElement('span');
        tail99.className = 'stage-bar p99';
        tail99.style.width = Math.min(100, (p99 / maxVal) * 100) + '%';
        track.append(tail99);
      }
      if (p95 !== null && p95 > p50) {
        const tail = document.createElement('span');
        tail.className = 'stage-bar p95';
        tail.style.width = Math.min(100, (p95 / maxVal) * 100) + '%';
        track.append(tail);
      }
      const bar = document.createElement('span');
      bar.className = 'stage-bar p50';
      bar.style.width = Math.max(2, Math.min(100, (p50 / maxVal) * 100)) + '%';
      track.append(bar);

      row.append(head, track);
      const noteText = [D.get(s, 'Notes'), D.get(s, 'ConfidenceNote')].filter(Boolean).join(' · ');
      if (noteText) {
        const note = document.createElement('small');
        note.className = 'muted';
        note.textContent = noteText;
        row.append(note);
      }
      container.append(row);
    }
  }

  function renderLiveSparkline(container, points, key, unit, color) {
    container.replaceChildren();
    const timeline = (points || []).map(p => D.num(p?.[key]));
    const vals = timeline.filter(v => v !== null);
    if (!vals.length) {
      const empty = document.createElement('div');
      empty.className = 'chart-empty';
      empty.textContent = '等待实时数据…';
      container.append(empty);
      return;
    }

    const W = Math.max(260, container.clientWidth || 320), H = 120, L = 40, R = 10, T = 10, B = 20;
    const w = W - L - R, h = H - T - B;
    const maxY = Math.max(1, ...vals) * 1.15;
    const textColor = cssVar('--muted', '#738273');
    const gridColor = cssVar('--line', '#e0e6db');
    const strokeColor = resolveColor(color, '--accent', '#2f6b4f');
    const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': `实时 ${key} 走势` });

    svg.append(svgEl('line', { x1: L, x2: W - R, y1: T, y2: T, stroke: gridColor, 'stroke-dasharray': '3 3' }));
    svg.append(svgEl('line', { x1: L, x2: W - R, y1: T + h, y2: T + h, stroke: gridColor }));
    svg.append(svgEl('text', { x: L - 5, y: T + 4, 'font-size': 9, 'text-anchor': 'end', fill: textColor }, fmt(maxY, 1) + unit));
    svg.append(svgEl('text', { x: L - 5, y: T + h, 'font-size': 9, 'text-anchor': 'end', fill: textColor }, '0'));

    const clampY = v => Math.max(T, Math.min(T + h, T + h - (v / maxY) * h));
    let segment = [];
    function flushSegment() {
      if (!segment.length) return;
      if (segment.length > 1) {
        const poly = segment.map(([x, y]) => `${x},${y}`).join(' ');
        svg.append(svgEl('polyline', { points: poly, fill: 'none', stroke: strokeColor, 'stroke-width': 2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round' }));
      }
      const [x, y, v] = segment[segment.length - 1];
      const dot = svgEl('circle', { cx: x, cy: y, r: 3, fill: strokeColor });
      dot.append(svgEl('title', {}, `${fmt(v, 2)} ${unit}`));
      svg.append(dot);
      segment = [];
    }
    timeline.forEach((v, i) => {
      if (v === null) flushSegment();
      else segment.push([L + (timeline.length === 1 ? 0.5 : i / (timeline.length - 1)) * w, clampY(v), v]);
    });
    flushSegment();
    container.append(svg);
  }

  window.BenchmarkCharts = { renderHistogram, renderStageWaterfall, renderLiveSparkline };
})();
