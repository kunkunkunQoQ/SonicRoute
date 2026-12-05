(function () {
  'use strict';
  const D = window.BenchmarkData;
  const I = window.BenchmarkIcons;
  const $ = id => document.getElementById(id);

  function initTheme() {
    const saved = (() => { try { return localStorage.getItem('benchmarklab-theme'); } catch { return null; } })();
    const prefersDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches;
    const apply = theme => {
      document.documentElement.setAttribute('data-theme', theme);
      const btn = $('theme-toggle');
      if (btn) {
        btn.setAttribute('aria-pressed', String(theme === 'dark'));
        btn.replaceChildren(I.make(theme === 'dark' ? 'sun' : 'moon', 15), document.createTextNode(theme === 'dark' ? '浅色模式' : '深色模式'));
      }
      try { localStorage.setItem('benchmarklab-theme', theme); } catch {}
    };
    apply(saved || (prefersDark ? 'dark' : 'light'));
    const btn = $('theme-toggle');
    if (btn) btn.onclick = () => {
      const cur = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
      apply(cur);
      if (renderer) renderer.render();
    };
  }

  I.set(document.querySelector('.brand-mark'), 'wave', 20);
  I.set(document.querySelector('.footer-mark'), 'wave', 15);
  initTheme();

  let renderer = null;
  try {
    const embedded = JSON.parse($('report-data').textContent);
    const model = embedded ? D.normalize(embedded, 'report.json') : D.demo();
    renderer = window.BenchmarkWorkspace.createReportRenderer(document.getElementById('overview'));
    renderer.setModel(model);
    window.__benchmarkRenderer = renderer;
  } catch (error) {
    const err = $('report-error');
    err.hidden = false;
    err.textContent = '报告读取失败：' + error.message + '。请检查原始报告或重新生成；不使用示例替代。';
  }
})();
