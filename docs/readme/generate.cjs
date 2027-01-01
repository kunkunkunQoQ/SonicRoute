#!/usr/bin/env node
// Shared evergreen README layout + source-derived README.ai.md generator.
// Single source of truth:
// - build/Version.props -> current source version & channel
// - SonicRoute.Core/Models/AutoRule.cs -> automation trigger & action counts
// - docs/readme/shared.json -> published release baseline, links, locales, wiki pages
// - docs/readme/locales/*.json -> evergreen localized copy (no per-version edits required)
// - docs/readme/ai-knowledge.json -> structured AI facts with {stable}/{source}/{android} tokens
const fs = require('node:fs');
const { isDeepStrictEqual } = require('node:util');
const path = require('node:path');

const root = path.resolve(__dirname, '../..');
const shared = JSON.parse(fs.readFileSync(path.join(__dirname, 'shared.json'), 'utf8'));
const reference = JSON.parse(fs.readFileSync(path.join(__dirname, 'locales/en-US.json'), 'utf8'));
const performance = JSON.parse(fs.readFileSync(path.join(root, 'docs/performance/generated/latest.json'), 'utf8'));
if (!Array.isArray(performance.panelMemoryMb) || performance.panelMemoryMb.length !== 2) {
  throw new Error('Missing measured Full/Lite quick-panel memory');
}

const args = process.argv.slice(2);
if (args.length > 1 || (args.length && args[0] !== '--check')) {
  throw new Error('Usage: node docs/readme/generate.cjs [--check]');
}
const check = args[0] === '--check';

const keys = Object.keys(reference).sort();
const placeholders = text => [...text.matchAll(/\{([a-zA-Z][a-zA-Z0-9]*)\}/g)].map(match => match[1]).sort();
const wiki = name => shared.repository + '/wiki/' + encodeURIComponent(name);
const pages = shared.wikiPages;
const latestReleaseUrl = shared.repository + '/releases/latest';
const allReleasesUrl = shared.repository + '/releases';
const androidReleases = shared.androidRepository + '/releases';
const androidInstall = shared.androidRepository + '/blob/main/README.md#install';
const link = (label, url) => `[${label}](${url})`;
const attr = text => text.replaceAll('&', '&amp;').replaceAll('"', '&quot;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
const tableCell = text => text.replaceAll('|', '\\|');

if (!/^v\d+\.\d+(?:\.\d+)?$/.test(shared.release) || !/^\d{4}-\d{2}-\d{2}$/.test(shared.releaseDate)) {
  throw new Error('Invalid shared published release metadata');
}
if (!/^[a-f0-9]{40}$/.test(shared.releaseCommit)) {
  throw new Error('Invalid shared.releaseCommit (expected 40-char lowercase SHA)');
}
if (!/^v\d+\.\d+(?:\.\d+)?$/.test(shared.androidRelease) || !/^\d{4}-\d{2}-\d{2}$/.test(shared.androidReleaseDate) || !Number.isInteger(shared.androidVersionCode)) {
  throw new Error('Invalid shared Android release metadata');
}
const arm64LastRelease = shared.arm64LastRelease || shared.release;
if (!/^v\d+\.\d+(?:\.\d+)?$/.test(arm64LastRelease)) {
  throw new Error('Invalid arm64LastRelease metadata');
}

const interfaceLocales = fs.readdirSync(path.join(root, 'shared/Localization/Lang'))
  .filter(name => name.endsWith('.json'))
  .map(name => name.slice(0, -5))
  .sort();
if (JSON.stringify(interfaceLocales) !== JSON.stringify(shared.languages.map(language => language.locale).sort())) {
  throw new Error('README languages differ from built-in interface languages');
}
if (new Set(shared.languages.map(language => language.file)).size !== shared.languages.length) {
  throw new Error('Duplicate README output');
}

// Single source of truth for desktop version & channel: build/Version.props
const versionProps = fs.readFileSync(path.join(root, 'build/Version.props'), 'utf8');
const sourceVersion = versionProps.match(/<SonicRouteVersion>(\d+\.\d+(?:\.\d+)?)<\/SonicRouteVersion>/)?.[1];
if (!sourceVersion) throw new Error('Missing source version in build/Version.props');
const sourceChannel = versionProps.match(/<SonicRouteReleaseChannel\b[^>]*>(\w+)<\/SonicRouteReleaseChannel>/)?.[1] || 'Stable';
const sourceTag = 'v' + sourceVersion;
const sourceNotesRel = 'docs/release-' + sourceTag + '.md';
const hasSourceNotes = fs.existsSync(path.join(root, sourceNotesRel));

// Single source of truth for automation trigger/action counts: SonicRoute.Core/Models/AutoRule.cs
function parseAutoRuleCounts() {
  const source = fs.readFileSync(path.join(root, 'SonicRoute.Core/Models/AutoRule.cs'), 'utf8').replace(/\/\/[^\n]*/g, '');
  const countEnum = (name, retired = []) => {
    const body = source.match(new RegExp('enum\\s+' + name + '\\s*\\{([^}]*)\\}'))?.[1] || '';
    const members = body.split(',').map(item => item.trim()).filter(Boolean);
    const ids = new Set();
    for (const member of members) {
      const m = member.match(/^(\w+)\s*=\s*(\d+)$/);
      if (!m) throw new Error('Unexpected AutoRule enum member: ' + member);
      const id = Number(m[2]);
      if (retired.includes(id)) throw new Error('Retired enum ID re-used: ' + id);
      ids.add(id);
    }
    return ids.size;
  };
  const triggerCount = countEnum('AutoRuleTrigger');
  const actionCount = countEnum('AutoRuleAction', [39, 40]);
  if (triggerCount < 1 || actionCount < 1) throw new Error('Failed to parse AutoRule counts');
  return { triggerCount, actionCount };
}
const { triggerCount, actionCount } = parseAutoRuleCounts();

const aiTokens = {
  stable: shared.release,
  stableVersion: shared.release.slice(1),
  stableDate: shared.releaseDate,
  stableCommit: shared.releaseCommit,
  source: sourceTag,
  sourceVersion,
  channel: sourceChannel,
  android: shared.androidRelease,
  androidVersion: shared.androidRelease.slice(1),
  androidDate: shared.androidReleaseDate,
  androidVersionCode: String(shared.androidVersionCode),
  triggerCount: String(triggerCount),
  actionCount: String(actionCount)
};

function expandAiTokens(value) {
  if (typeof value === 'string') {
    return value.replace(/\{([a-zA-Z][a-zA-Z0-9]*)\}/g, (whole, key) => {
      if (key in aiTokens) return aiTokens[key];
      return whole;
    });
  }
  if (Array.isArray(value)) return value.map(expandAiTokens);
  if (value && typeof value === 'object') {
    const out = {};
    for (const [k, v] of Object.entries(value)) out[k] = expandAiTokens(v);
    return out;
  }
  return value;
}

function validate(locale, text) {
  if (JSON.stringify(Object.keys(text).sort()) !== JSON.stringify(keys)) {
    throw new Error(locale + ': translation keys differ');
  }
  for (const key of keys) {
    const values = Array.isArray(reference[key]) ? text[key] : [text[key]];
    const expected = Array.isArray(reference[key]) ? reference[key] : [reference[key]];
    if (!Array.isArray(values) || values.length !== expected.length) {
      throw new Error(locale + ': invalid item count for ' + key);
    }
    values.forEach((value, index) => {
      if (typeof value !== 'string' || (!value.trim() && !(locale === 'zh-CN' && key === 'wikiNote')) || /[\r\n]/.test(value) || /https?:\/\/|<\/?[a-z]/i.test(value)) {
        throw new Error(locale + ': invalid text for ' + key);
      }
      if (JSON.stringify(placeholders(value)) !== JSON.stringify(placeholders(expected[index]))) {
        throw new Error(locale + ': placeholders differ for ' + key);
      }
    });
  }
}

function portableFile(edition, arch, tag) {
  const file = 'SonicRoute-' + tag + '-' + (edition === 'Lite' ? 'Lite-' : '') + arch + '.exe';
  const name = '`' + file + '`';
  return tag === shared.release && (arch === 'x64' || tag === arm64LastRelease)
    ? link(name, shared.repository + '/releases/download/' + tag + '/' + file) : name;
}

function evergreenPortableCell(edition) {
  const prefix = edition === 'Lite' ? 'SonicRoute-v*-Lite-' : 'SonicRoute-v*-';
  return link('x64 / ARM64', latestReleaseUrl) + '<br>`' + prefix + 'x64.exe` · `' + prefix + 'arm64.exe`';
}

function render(language, text) {
  const cjk = ['zh-CN', 'zh-TW', 'ja-JP'].includes(language.locale);
  const colon = cjk ? '：' : language.locale === 'fr-FR' ? '\u00a0: ' : ': ';
  const period = cjk ? '。' : '.';
  const experimentalSuffix = cjk ? '（' + text.experimental + '）' : ' (' + text.experimental + ')';
  const delays = performance.loopback || performance.routePolicy;
  const variables = {
    triggerCount,
    actionCount,
    ruleCommand: 'sr "' + text.ruleExample + '"',
    faq: link(text.faq, wiki(pages.faq)),
    history: link(text.history, wiki(pages.history)),
    latestRelease: link(text.latestRelease, latestReleaseUrl),
    allReleases: link(text.allReleases, allReleasesUrl),
    aiDoc: link('README.ai.md', 'README.ai.md'),
    afdian: link(text.afdian, shared.author.afdian),
    windowsIssues: link('Windows', shared.repository + '/issues'),
    androidIssues: link('Android', shared.androidRepository + '/issues'),
    noticeBoard: link('GitHub Issues (#14)', shared.repository + '/issues/14'),
    licenseLink: link('LICENSE', 'LICENSE'),
    noticesLink: link(text.thirdPartyNotices, 'packaging/AndroidLab/THIRD-PARTY-NOTICES.md'),
    runtime: link('.NET 10 Desktop Runtime', shared.runtime),
    performanceRelease: performance.release,
    fullMemory: performance.panelMemoryMb[0],
    liteMemory: performance.panelMemoryMb[1],
    trayCpu: [...new Set(performance.cpu.map(percent => percent.replace(/\.0+%$/, '%')))].join(' / '),
    audioDelay: delays && [...new Set(delays.map(Number.parseFloat))].sort((a, b) => a - b).join('–'),
    performanceDetails: ' ' + link(text.performanceDetails, 'docs/performance/README.md')
  };
  const fill = value => value.replace(/\{([a-zA-Z][a-zA-Z0-9]*)\}/g, (_, key) => {
    if (!(key in variables)) throw new Error('Unknown shared placeholder: ' + key);
    return variables[key];
  });
  const latency = performance.loopback ? text.performanceLoopback : performance.routePolicy ? text.performanceRoute : '';
  variables.performanceLatency = latency ? (cjk ? '' : ' ') + fill(latency) : '';
  const scenarioIcons = ['🎮 ', '🎵 ', '⚡ ', '🎙️ ', '📹 ', '📱 '];
  const rows = [
    ['⭐ ' + text.editionFull, evergreenPortableCell('Full'), text.fullRequirement],
    ['⚡ ' + text.editionLite, evergreenPortableCell('Lite'), text.liteRequirement],
    ['🔄 **' + text.editionStore + '**', link('Full', shared.store) + ' / ' + link('Lite', shared.storeLite), text.storeRequirement]
  ];
  const navigation = shared.languages.map(item => item.locale === language.locale ? `**${item.name}**` : link(item.name, item.file)).join(' | ') + ' | ' + link('🤖 AI', 'README.ai.md');
  const badge = (alt, imageUrl, target) => link(`![${alt}](${imageUrl})`, target);
  const staticBadge = (label, message, color, target, logo = '') => {
    const query = new URLSearchParams({ label, message, color });
    if (logo) {
      query.set('logo', logo);
      query.set('logoColor', 'white');
    }
    return badge([label, message].filter(Boolean).join(colon), 'https://img.shields.io/static/v1?' + query, target);
  };
  const liveReleaseBadge = badge(
    text.currentRelease,
    `https://img.shields.io/github/v/release/kunkunkunQoQ/SonicRoute?color=34A853&logo=github&logoColor=white&label=${encodeURIComponent(text.currentRelease)}`,
    latestReleaseUrl
  );
  const docGroups = [
    ['guide', 'featuresGuide', 'deviceGuide', 'pluginsGuide'],
    ['hotkeysGuide'],
    ['automationGuide', 'commandGuide'],
    ['faq'],
    ['technical', 'native', 'releaseInfo', 'history']
  ];
  const documentLink = key => key === 'native' ? link('Native AOT', 'Native/Product/README.md') : link(text[key], wiki(key === 'releaseInfo' ? pages.roadmap : pages[key]));
  return [
    '<!-- Generated from docs/readme/shared.json, docs/readme/locales/' + language.locale + '.json, and source metadata. Run node docs/readme/generate.cjs after editing. -->',
    '<!-- AI / LLM Context: ' + wiki(pages.ai) + ' -->',
    '# 🎧 ' + text.title, '', navigation, '',
    [
      liveReleaseBadge,
      staticBadge(text.licenseTitle, 'GPL-3.0-only', 'blue', 'LICENSE'),
      staticBadge(text.platformLabel, 'Windows 10 | 11', 'blue', shared.repository),
      staticBadge(text.architectureLabel, 'x64 | ARM64', 'orange', latestReleaseUrl),
      badge(text.downloadCountLabel, `https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=${encodeURIComponent(text.downloadCountLabel)}`, allReleasesUrl),
      staticBadge('', text.support, '946CE6', shared.author.afdian, 'afdian')
    ].join(' '), '',
    '**' + text.tagline + '**', '', text.intro, '',
    '📥 ' + [
      link(text.download, latestReleaseUrl),
      link(text.editionChoice, '#downloads'),
      link(text.quickStartTitle, '#quick-start'),
      link(text.guideTitle, wiki(pages.guide)),
      link(text.discussions, shared.repository + '/discussions'),
      link(text.sponsorTitle, shared.author.afdian)
    ].join(' · '), '',
    shared.minimumWindows + ' · x64 / ARM64' + experimentalSuffix + ' · ' + text.languages + ' · ' + link(text.license, 'LICENSE'), '',
    '<a name="interface-preview"></a>', '',
    '<table width="100%">',
    '<tr>',
    `<th scope="col" width="50%">${attr(text.quickPanelPreviewTitle)}</th>`,
    `<th scope="col" width="50%">${attr(text.canvasPreviewTitle)}</th>`,
    '</tr>',
    '<tr>',
    `<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="${attr(text.quickPanelPreviewAlt)}"></a></td>`,
    `<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="${attr(text.canvasAlt)}"></a></td>`,
    '</tr>',
    '</table>', '',
    '<a name="downloads"></a>', '',
    '## 🚀 ' + text.downloadTitle, '',
    link(text.latestRelease, latestReleaseUrl) + ' · ' + link(text.allReleases, allReleasesUrl) + ' · ' + link(text.history, wiki(pages.history)), '',
    fill(text.downloadIntro), '',
    '| ' + [text.edition, text.downloadColumn, text.requirements].join(' | ') + ' |', '|---|---|---|',
    ...rows.map(row => '| ' + row.map(tableCell).join(' | ') + ' |'), '',
    '📱 ' + fill(text.androidNote) + ' ' + link(text.androidReleases, androidReleases) + ' · ' + link(text.androidInstall, androidInstall), '',
    '> [!NOTE]',
    '> ' + fill(text.runtimeNote), '',
    '<a name="quick-start"></a>', '',
    '### 🏁 ' + text.quickStartTitle, '',
    ...text.steps.map((step, index) => (index + 1) + '. ' + step), '',
    '## ✨ ' + text.featuresTitle, '',
    ...text.features.map(feature => '- ' + fill(feature)), '',
    '## 🎮 ' + text.useCasesTitle, '',
    text.automationExample + ' ' + link(text.configureAutomation, wiki(pages.automationGuide)), '',
    '| ' + [text.scenario, text.whatYouCanDo].join(' | ') + ' |', '|---|---|',
    ...text.useCaseNames.map((scenario, index) => '| ' + tableCell((scenarioIcons[index] || '') + scenario) + ' | ' + tableCell(fill(text.useCaseActions[index])) + ' |'), '',
    '### ⚡ ' + text.cliTitle, '',
    fill(text.commandNote), '',
    '```powershell',
    '# ' + text.commandSnippetComment,
    'sr "' + text.ruleExample + '"',
    '```', '',
    '## ❓ ' + text.faqQuickTitle, '',
    ...text.faqQuestions.flatMap((question, index) => [
      '**' + question + '**',
      '',
      fill(text.faqAnswers[index]),
      ''
    ]),
    '## 🆕 ' + text.releaseHighlightsTitle, '',
    fill(text.releaseHistoryBody), '',
    ...(text.developmentNotes.length ? [
      '## ' + text.developmentTitle, '',
      ...text.developmentNotes.map(note => '- ' + fill(note)), ''
    ] : []),
    '## 📚 ' + text.docsTitle, '', ...(text.wikiNote ? [text.wikiNote, ''] : []),
    '| ' + [text.docTopic, text.docGuides].join(' | ') + ' |', '|---|---|',
    ...text.docTopics.map((topic, index) => '| ' + tableCell(topic) + ' | ' + docGroups[index].map(documentLink).join(' · ') + ' |'), '',
    '> [!TIP]',
    '> **' + text.aiPromptTitle + '**' + colon + fill(text.aiPromptBody), '',
    '## 📌 ' + text.roadmapTitle, '', ...text.roadmapItems.map(item => '- ' + fill(item)), '',
    link(text.roadmapFeedback, shared.repository + '/issues/new/choose') + ' · ' + link(text.discussions, shared.repository + '/discussions') + period, '',
    '## 💖 ' + text.sponsorTitle, '', fill(text.sponsorIntro), '', fill(text.sponsorNote), '',
    '## 📜 ' + text.licenseTitle, '',
    ...text.licensePoints.map(item => '- ' + fill(item)), '',
    '---', '',
    `<a href="EASTER_EGGS.md" title="${attr(text.footerTitle)}"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="${attr(text.easterEgg)}"></a>`, '',
    text.thanks + ' ' + link(text.footerDocs, shared.repository + '/wiki') + ' · ' + link(text.discussions, shared.repository + '/discussions') + ' · ' + link(text.footerIssues, shared.repository + '/issues') + period, '',
    '**' + text.author + colon + [link(text.bilibili, shared.author.bilibili), link(text.afdian, shared.author.afdian), link('GitHub', shared.author.github)].join(' | ') + '**', '',
    `<div align="right"><sub><a href="${wiki(pages.ai)}">🤖 ${attr(text.aiWikiLabel)}</a></sub></div>`, ''
  ].join('\n');
}

// One knowledge graph, three reading depths. The IDs also serve as stable GitHub anchors.
function renderAI(knowledge, symbols) {
  const { product, statusBoundary: status, modules, cliSpec: cli, buildAndTest: build } = knowledge;
  const { publishedStable: stable, betaAndCommittedMaster: beta, androidCompanion: android } = status;
  const app = product.androidApp;
  const lines = [];
  const add = (...rows) => lines.push(...rows, '');
  const section = name => add('### ' + name);
  const jump = (id, label = id) => link(label, '#' + id.toLowerCase());
  const code = value => '`' + value + '`';
  const prose = text => text.replace(/<(?=[a-zA-Z])/g, '\\<'); // Keep argument placeholders visible.
  const list = items => items.map(item => '- ' + prose(item));
  const group = (name, items) => add('**' + name + '**', '', ...list(items));
  const table = (columns, rows) => {
    const row = cells => '| ' + cells.map(cell => tableCell(String(cell))).join(' | ') + ' |';
    add(row(columns), row(columns.map(() => '---')), ...rows.map(row));
  };
  const androidBlob = shared.androidRepository + '/blob/' + shared.androidRelease + '/';
  const wikiRefs = new Set();
  const ref = file => {
    if (file.startsWith('wiki:')) {
      wikiRefs.add(file);
      return '[' + file + ']';
    }
    if (file.startsWith('SonicRoute-App/')) return link(file, androidBlob + file.slice('SonicRoute-App/'.length));
    return link(file.endsWith('/README.md') ? file : path.posix.basename(file), file);
  };
  const topics = ['STATUS', 'VERIFICATION', 'PERFORMANCE', 'TOPOLOGY', 'HOST', 'NETWORK', 'CLI',
    'AUTOMATION', 'CONFIG', 'TROUBLESHOOTING', 'BUILD', 'HISTORY', 'SUPPORT', 'SOURCE'];

  add('<!-- Generated by docs/readme/generate.cjs from build/Version.props, docs/readme/shared.json, docs/readme/ai-knowledge.json, source and published measurements. -->',
    '# ' + knowledge.specName + ' · schema ' + knowledge.schemaVersion);
  add('## L0', '', product.summary);
  const sourceNotesSegment = hasSourceNotes
    ? ' · ' + link('Notes ' + sourceTag, sourceNotesRel)
    : '';
  add('**Windows** · ' + product.windowsMinBuild + '. ' +
    link('Stable ' + shared.release, shared.repository + '/releases/tag/' + shared.release) + ' (' + shared.releaseDate + ')' +
    sourceNotesSegment + ' · ' +
    link('Source ' + sourceTag + ' (' + sourceChannel + ')', 'build/Version.props') + ' · ' + link('License', 'LICENSE') + '.',
    '', '**Android** · ' + product.androidMinOs + ' ' + link(shared.androidRelease + ' APK', androidReleases + '/tag/' + shared.androidRelease) +
      ' · ' + link('Install', androidBlob + 'README.md#install') + '.');
  add('**Quick start.** Run the self-contained portable EXE or install from Microsoft Store (' + link('Full', shared.store) +
    ' / ' + link('Lite', shared.storeLite) + '). Play audio, open the tray panel and choose an output under the app. ' + product.persistenceScope);
  add('**Check scope first.** A source version is not proof a feature shipped. Check ' + jump('STATUS') +
    ' for Stable vs beta/source vs historical builds, and ' + jump('VERIFICATION') + ' for untested hardware. ' +
    'Use the matching release tag for shipped behavior and the checked-out revision for implementation.');
  add('**Finding evidence.** Start with a known symbol, a module below or a topic in ' + jump('L2') +
    '. Follow related modules across UI, services and devices as needed. For behavior changes, check the caller, ' +
    'edition flags and observable result in the target build.');
  section('KNOWLEDGE_RETRIEVAL_ROUTER');
  add('Choose by task: change the primary device → routing; make simultaneous copies → multi-output; measure delay → performance. ' +
    'For sharing, choose the peer: Windows Link = PC; ADB = Android control/files; SRAP = companion; AirPlay = Apple; A2DP = Bluetooth.');
  add(jump('L1') + ' covers usage, limits and troubleshooting. Evidence links lead to implementation details. ' +
    'In raw Markdown, read from ' + code('### ID') + ' or ' + code('### SRC-ID') + ' to the next level 2 or 3 heading.');
  table(['L1 module', 'Task', 'Search terms / 检索词', 'Earlier IDs'], modules.map(m =>
    [jump(m.id), m.title, m.keywords.join(', '), (m.aliases || []).join(', ')]));
  add(jump('L2') + ' references: ' + topics.map(id => jump(id)).join(' · '));

  add('## L1');
  for (const m of modules) {
    section(m.id);
    add('**' + m.editions.join(', ') + '** · ' + m.status, '', m.intent);
    group('Use', m.usage);
    group('Limits', m.limits);
    group('Configuration', m.config);
    group('Troubleshoot', m.troubleshooting);
    if (m.visual_examples?.length) add('Examples: ' + m.visual_examples.map(ref).join(' · '));
    add(jump('SRC-' + m.id, 'Evidence') + ' · Related: ' + m.related.map(id => jump(id)).join(' · '));
  }

  add('## L2');
  section('STATUS');
  group('Published ' + shared.release + ' · ' + link(shared.releaseCommit, shared.repository + '/commit/' + shared.releaseCommit), stable.scope);
  table(['Stable', 'Portable x64', 'ARM64 (experimental)', 'Store manifest identity (source)'], ['Full', 'Lite'].map(edition => {
    const file = 'packaging/Store/AppxManifest' + (edition === 'Lite' ? '.Lite' : '') + '.xml';
    const identity = fs.readFileSync(path.join(root, file), 'utf8').match(/<Identity\b[^>]*\bName="([^"]+)"/)?.[1];
    if (!identity) throw new Error('Missing Store identity: ' + file);
    return [edition, portableFile(edition, 'x64', shared.release),
      shared.release === arm64LastRelease ? portableFile(edition, 'arm64', shared.release) : 'n/a', link(identity, file)];
  }));
  group('Beta & source channel · ' + sourceTag + ' (' + sourceChannel + ', superseded historical preview ' + link(beta.betaTag, shared.repository + '/tree/' + beta.betaTag) + ')', beta.scope);
  group(link('Android ' + shared.androidRelease, shared.androidRepository + '/tree/' + shared.androidRelease) + ' · ' + shared.androidReleaseDate, android.scope);
  group('Experimental', status.experimental);
  group('Historical / discontinued', status.historicalAndDiscontinued);
  section('VERIFICATION');
  group('Recorded checks (only the stated setup)', knowledge.verificationScope.verifiedHardwareAndSuite);
  group('Not verified', knowledge.verificationScope.unverifiedHardwareAndGaps);
  group('Not implemented / excluded', knowledge.verificationScope.notImplementedOrExcluded);

  section('PERFORMANCE');
  const summary = JSON.parse(fs.readFileSync(path.join(root, 'docs/performance/generated/summary.json'), 'utf8'));
  const p = performance;
  if (!isDeepStrictEqual(p, summary.latest)) throw new Error('Performance latest.json differs from summary.json; run docs/performance/render.cjs.');
  add(p.release + ' · ' + p.architecture + ' · ' + p.date + ' · ' + code(p.protocol) +
    ' · [Methods](docs/performance/README.md) · [Results](docs/performance/generated/comparison.md) · [Data](docs/performance/generated/summary.json)');
  const metricRows = [
    ['Tray private working set', p.memory],
    ['Tray CPU, share of host capacity', p.cpu],
    ['Tray startup median, not disk-cold', p.startup],
    ['Panel private working set', p.panelMemoryMb],
    ['Panel windows', p.panelVisibleViews?.map(views => views.join(' + '))],
    ['Native route policy write/readback, not audio latency', p.routePolicy]
  ];
  table(['Portable process', 'Full', 'Lite'], metricRows.filter(([, values]) => values).map(([name, values]) => [name, ...values]));
  add('A CPU reading of 0.000% means no observable increment at the reported precision, not zero cost. No extrapolation to other machines or devices.');
  add('All published performance measurements above were collected on the published ' + p.release + ' x64 binaries; they are historical evidence and must not be relabeled as ' + sourceTag + ' or any newer release. No ' + sourceTag + ' benchmark suite has been published.');
  if (p.loopbackProtocol) {
    add(code(p.loopbackProtocol) + ' · ' + p.loopbackBoundary + '. Do not mix protocols or subtract the reference chain.');
    const audio = ['Full', 'Lite'].map((edition, i) => {
      const run = summary.audioRuns.findLast(r => r.release === p.release && r.protocol === p.loopbackProtocol && r.edition === edition && r.validPrimary);
      const sample = run?.primary;
      if (!sample || sample.p50 !== p.loopbackExactMs[i] || sample.p95 !== p.loopbackP95Ms[i]) throw new Error('Missing or inconsistent loopback evidence: ' + edition);
      return [edition, sample.method, sample.rounds, sample.valid + '/' + sample.attempted, sample.p50, sample.p95,
        run.stage1To8?.p50 ?? 'n/a', run.syncSkewAbs?.p50 ?? 'n/a'];
    });
    table(['Edition', 'Method', 'Rounds', 'Valid/attempted', 'P50 ms', 'P95 ms', 'Submit→sink P50 ms', 'Absolute dual-sink skew P50 ms'], audio);
  } else add('No paired digital loopback result for this release.');
  add('See ' + jump('PERFORMANCE_AND_BENCHMARKLAB') + ' for reproduction, unavailable scenarios and measurement limits.');

  section('TOPOLOGY');
  table(['Project', 'Target', 'Role', 'Notes'], knowledge.projectTopology.map(p => [ref(p.path), p.target, p.role, prose(p.notes)]));
  add('**Android** ' + code(app.packageId) + ' · versionCode ' + shared.androidVersionCode + ' · min/target/compile SDK ' +
    [app.minSdk, app.targetSdk, app.compileSdk].join('/') + ' · ' + app.license + '. ' + app.stack);
  add('**Windows baselines:** ' + product.wpfBaselineTag + '. Built-in locales: ' +
    shared.languages.map(item => link(item.locale, item.file)).join(' · ') + '.');

  section('HOST');
  add(product.driverIsolation, '', product.routingBackend, '', product.hooksInUse, '', product.processLoopbackMinOs);
  const runtime = JSON.parse(fs.readFileSync(path.join(root, 'SonicRoute.AndroidAudio/AndroidRuntime.files.json'), 'utf8'));
  const jar = runtime.find(file => file.Path === 'sonicroute-catalog.jar');
  add('Current [Android runtime manifest](SonicRoute.AndroidAudio/AndroidRuntime.files.json): ' +
      code(jar.Path) + ' · ' + jar.Bytes + ' bytes · SHA-256 ' + code(jar.SHA256) + '.');
  group('Entry & lifecycle', knowledge.nativeHostPipeline.entryAndHost);
  group('Rendering & windows', knowledge.nativeHostPipeline.renderingAndWindows);
  group('Idle CPU & memory', knowledge.nativeHostPipeline.idleCpuAndMemoryPolicy);
  const hotkeys = fs.readFileSync(path.join(root, 'Native/Product/Automation/HotkeyActions.cs'), 'utf8');
  const all = hotkeys.match(/string\[\] All\s*=\s*\{([^}]+)\}/)?.[1].match(/Act\w+/g);
  const defaults = new Map([...hotkeys.matchAll(/\[(Act\w+)\]\s*=\s*"([^"]+)"/g)].map(m => [m[1], m[2]]));
  if (!all?.length || all.some(key => !defaults.has(key))) throw new Error('Missing source hotkey action or default');
  add('**' + all.length + ' [built-in hotkey actions](Native/Product/Automation/HotkeyActions.cs)** · defaults, not guaranteed registrations.');
  table(['Action', 'Default'], all.map(key => [code(key), code(defaults.get(key))]));

  section('NETWORK');
  table(['Scope', 'Ports / transport', 'Trust', 'Access & limitations'], knowledge.networkProtocols.map(row =>
    [row.subsystem, row.ports.includes('\\') ? code(row.ports) : row.ports, row.crypto, row.firewallAndScope]));
  section('CLI');
  add(code(cli.shortCommand), '', 'Pipe: ' + code(cli.pipeEndpoint) + ' · lookup: ' + cli.pipeLookupOrder.join(' → ') + '. ' + cli.timeouts);
  table(['Switch', 'Behavior'], cli.executableFlags.map(row => [code(row.flag), row.desc]));
  add('**' + code('--control') + ' scope** · The client and host both check ' + code('NativeCliClient.IsPublicSafeVerb') + '.');
  for (const [name, verbs] of Object.entries(cli.controlVerbs)) add(name + ': ' + verbs.map(code).join(' · '));
  table(['Exit', 'Name', 'Meaning'], cli.exitCodes.map(row => [row.code, code(row.name), row.desc]));
  table(['Environment', 'Scope'], cli.envVars.map(row => [code(row.name), prose(row.desc)]));

  section('AUTOMATION');
  add(link('AutoRule.cs', 'SonicRoute.Core/Models/AutoRule.cs') + ' · ' + triggerCount + ' triggers · ' + actionCount + ' active actions (IDs 39 and 40 retired). IDs below are enum values, not execution order.');
  table(['ID', 'Trigger', 'Scope', 'Meaning'], Object.entries(knowledge.automationTriggerDocs).map(([id, r]) => [id, r.name, r.scope, r.desc]));
  table(['ID', 'Action', 'Target', 'Parameters'], Object.entries(knowledge.automationActionDocs).map(([id, r]) => [id, r.name, r.target, r.param]));
  section('CONFIG');
  table(['Key', 'Path / behavior'], Object.entries(knowledge.dataPaths).map(([key, value]) => [key, code(value)]));
  for (const [groupName, value] of Object.entries(knowledge.appConfigDefaults)) add('**' + groupName + '**: ' + code(value));

  section('TROUBLESHOOTING');
  for (const [scenario, checks] of Object.entries(knowledge.troubleshootingMatrix)) {
    group(scenario.replace(/^WHEN user_(?:says|asks)_/, '').replaceAll('_', ' '), Object.values(checks));
  }
  section('BUILD');
  for (const [name, commands] of Object.entries(build)) {
    if (name.endsWith('Commands')) add('**' + name + '**', '', '```powershell', ...commands, '```');
  }
  add('Other suites: ' + build.additionalTestSuites.map(ref).join(' · '));
  group('Development constraints', build.developmentConstraints);
  section('HISTORY');
  for (const entry of knowledge.changelog) add('**' + entry.version + '** · ' + prose(entry.summary));
  section('SUPPORT');
  add(product.license, '', product.licenseTransition, '', 'Notices: ' + knowledge.thirdPartyNotices.map(ref).join(' · '));
  const notice = product.developerNotice;
  if (notice) add(link('Maintainer notice, ' + notice.date, notice.issue) + ': ' + notice.summary);
  add(Object.entries(product.feedbackChannels).map(([name, value]) =>
    value.startsWith('https://') ? link(name, value) : name + ': ' + value).join(' · '));
  add(link('Windows', shared.repository) + ' · ' + link('Android', shared.androidRepository) + ' · ' +
    link('Wiki', shared.repository + '/wiki') + ' · ' + link('Documentation maintenance', 'docs/readme/README.md'));

  section('SOURCE');
  add('Local paths refer to this checkout. ' + link('SonicRoute-App/', shared.androidRepository + '/tree/' + shared.androidRelease) +
    ' denotes the separate Android repository at ' + shared.androidRelease + '. ' +
    'Declaration links use local type/function names, not a compiled call graph. Android symbols are separate lookup keys.');
  for (const m of modules) {
    section('SRC-' + m.id);
    add(jump(m.id) + ' · ' + m.status);
    group('Mechanism', m.mechanism);
    add('**Performance:** ' + prose(m.perf));
    const declarations = [], sources = [];
    for (const file of m.source) {
      const names = file.startsWith('SonicRoute-App/') ? [] : m.symbols.filter(name => symbols(file).has(name));
      if (names.length) declarations.push(link(names.map(code).join(', '), file));
      else if (!m.authorities.includes(file)) sources.push(ref(file));
    }
    if (declarations.length) add('**Declarations:** ' + declarations.join(' · '));
    if (sources.length) add('**Other sources:** ' + sources.join(' · '));
    const companion = m.symbols.filter(name => name.startsWith('SonicRoute-App:'));
    if (companion.length) add('**Android symbols:** ' + companion.map(code).join(', '));
    add('**References:** ' + m.authorities.map(ref).join(' · '));
  }
  for (const key of wikiRefs) lines.push('[' + key + ']: ' + wiki(key.slice(5)));
  return lines.join('\n') + '\n';
}

// Validate and render every locale before writing any output.
const outputs = shared.languages.map(language => {
  if (!/^README(?:\.[a-zA-Z-]+)?\.md$/.test(language.file) || !/^[a-z]{2}-[A-Z]{2}$/.test(language.locale)) {
    throw new Error('Invalid README filename or locale');
  }
  if (!/^mascot-automation(?:-[a-z]{2})?\.png$/.test(language.automationMascot)) {
    throw new Error('Invalid automation mascot filename for ' + language.locale);
  }
  const text = JSON.parse(fs.readFileSync(path.join(__dirname, 'locales', language.locale + '.json'), 'utf8'));
  validate(language.locale, text);
  return { file: language.file, body: render(language, text) };
});

const rawKnowledge = JSON.parse(fs.readFileSync(path.join(__dirname, 'ai-knowledge.json'), 'utf8'));
const knowledge = expandAiTokens(rawKnowledge);
const { validateAI, validateRenderedAI } = require('./validate-ai.cjs');
const { symbols } = validateAI({
  knowledge,
  shared,
  sourceVersion,
  sourceChannel,
  triggerCount,
  actionCount,
  root
});
const markdown = renderAI(knowledge, symbols);
validateRenderedAI({ knowledge, shared, sourceVersion, sourceChannel, markdown });
outputs.push({ file: 'README.ai.md', body: markdown });

const stale = [];
for (const output of outputs) {
  const file = path.join(root, output.file);
  if (fs.existsSync(file) && fs.readFileSync(file, 'utf8').replaceAll('\r\n', '\n') === output.body) continue;
  if (check) stale.push(output.file);
  else fs.writeFileSync(file, output.body);
}
if (stale.length) {
  console.error('README output is out of date: ' + stale.join(', ') + '. Run node docs/readme/generate.cjs.');
  process.exitCode = 1;
} else {
  console.log((check ? 'Checked ' : 'Generated ') + outputs.length + ' README files.');
}
