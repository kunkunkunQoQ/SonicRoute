// Read-only checks shared by generation and --check. No network, Git history or sibling checkout required.
const { createHash } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');

function expect(ok, message) {
  if (!ok) throw new Error('AI knowledge: ' + message);
}

const text = value => typeof value === 'string' && value.trim().length > 0;
const external = file => file.startsWith('SonicRoute-App/');

function validateAI({ knowledge: kb, shared, sourceVersion, sourceChannel, triggerCount, actionCount, root }) {
  expect(kb.schemaVersion === '3.0' && kb.product?.name === 'SonicRoute', 'unexpected schema or product');
  const { publishedStable, androidCompanion, betaAndCommittedMaster } = kb.statusBoundary;
  expect(Array.isArray(publishedStable?.scope) && publishedStable.scope.length && publishedStable.scope.every(text), 'missing publishedStable.scope');
  expect(Array.isArray(androidCompanion?.scope) && androidCompanion.scope.length && androidCompanion.scope.every(text), 'missing androidCompanion.scope');
  expect(text(sourceVersion) && text(sourceChannel) && text(betaAndCommittedMaster?.betaTag), 'missing source or beta metadata');
  for (const key of ['verifiedHardwareAndSuite', 'unverifiedHardwareAndGaps', 'notImplementedOrExcluded']) {
    const items = kb.verificationScope?.[key];
    expect(Array.isArray(items) && items.length && items.every(text), 'missing verification scope: ' + key);
  }
  expect(Array.isArray(kb.modules) && kb.modules.length, 'missing modules');
  const ids = new Set(kb.modules.map(m => m.id));
  const names = new Set();
  const wiki = new Set(Object.values(shared.wikiPages));
  const versions = {
    released: shared.release,
    android_app: shared.androidRelease,
    source_head_and_beta: betaAndCommittedMaster.betaTag,
    beta: 'v' + sourceVersion
  };

  // Check each path with its actual case even on Windows. Never follow references outside the checkout.
  const dirs = new Map();
  const declarations = new Map();
  function evidence(file, allowDirectory = false) {
    expect(text(file) && file.split('/').every(part => /^[\w.-]+$/.test(part) && part !== '.' && part !== '..'), 'invalid path: ' + file);
    if (external(file)) return; // Validated separately against the companion repository, not a local file.
    let dir = root;
    for (const part of file.split('/')) {
      if (!dirs.has(dir)) dirs.set(dir, new Map(fs.readdirSync(dir, { withFileTypes: true }).map(entry => [entry.name, entry])));
      const entry = dirs.get(dir).get(part);
      expect(entry && !entry.isSymbolicLink(), 'missing, wrong case or linked path: ' + file);
      dir = path.join(dir, part);
    }
    expect(allowDirectory || fs.statSync(dir).isFile(), 'expected file: ' + file);
  }
  // Lexical lookup for the type/function names used in this index, not a compiler.
  function symbols(file) {
    if (external(file) || !/\.(?:cs|java|cjs)$/.test(file)) return new Set();
    if (!declarations.has(file)) {
      const source = fs.readFileSync(path.join(root, file), 'utf8');
      const types = /^[\t ]*(?:\w+[\t ]+)*(?:class|struct|enum|record(?:\s+(?:struct|class))?|interface|function)\s+(\w+)/gm;
      declarations.set(file, new Set(Array.from(source.matchAll(types), m => m[1])));
    }
    return declarations.get(file);
  }
  for (const { repo, path: file } of kb.projectTopology) {
    evidence(file, true);
    expect(repo === (external(file) ? 'SonicRoute-App' : 'SonicRoute'), 'topology repository mismatch: ' + file);
  }
  for (const file of kb.thirdPartyNotices) evidence(file);
  for (const file of kb.buildAndTest.additionalTestSuites) evidence(file, true);
  for (const m of kb.modules) {
    expect(m.aliases === undefined || Array.isArray(m.aliases), m.id + ': aliases must be an array');
    for (const id of [m.id, ...(m.aliases ?? [])]) {
      expect(text(id) && /^[A-Z][A-Z0-9_]*$/.test(id) && !names.has(id), 'invalid or duplicate module id/alias: ' + id);
      names.add(id);
    }
    for (const key of ['title', 'intent', 'status', 'perf']) expect(text(m[key]), m.id + ': missing ' + key);
    for (const [, label, version] of m.status.matchAll(/\b(released|android_app|source_head_and_beta|beta):([\w.-]+)/g)) {
      expect(version === versions[label], m.id + ': stale status ' + label + ':' + version);
    }
    for (const key of ['keywords', 'editions', 'usage', 'mechanism', 'limits', 'config', 'source', 'symbols', 'troubleshooting', 'related', 'authorities']) {
      const values = m[key];
      expect(Array.isArray(values) && values.length && values.every(text), m.id + ': incomplete ' + key);
      expect(new Set(values.map(x => x.trim().toLowerCase())).size === values.length, m.id + ': duplicate ' + key);
    }
    expect(m.keywords.some(k => /\p{Script=Han}/u.test(k)) && m.keywords.some(k => /^[A-Za-z]/.test(k)), m.id + ': expected zh/en keywords');
    for (const value of m.editions) {
      if (value.startsWith('AndroidApp(')) expect(value === 'AndroidApp(' + shared.androidRelease + ')', m.id + ': stale edition ' + value);
    }
    for (const id of m.related) expect(id !== m.id && ids.has(id), m.id + ': invalid related module ' + id);
    for (const file of m.authorities) {
      if (file.startsWith('wiki:')) expect(wiki.has(file.slice(5)), m.id + ': unknown ' + file);
      else evidence(file);
    }
    for (const file of m.visual_examples ?? []) evidence(file);
    for (const file of m.source) evidence(file);
    const local = m.source.filter(file => !external(file));
    for (const symbol of m.symbols) {
      const valid = symbol.startsWith('SonicRoute-App:')
        ? /^SonicRoute-App:\w+$/.test(symbol) && m.source.some(external)
        : local.some(file => symbols(file).has(symbol));
      expect(valid, m.id + ': missing type/function in cited sources: ' + symbol);
    }
  }

  const catalogs = JSON.parse(fs.readFileSync(path.join(root, 'SonicRoute.AndroidAudio/AndroidRuntime.files.json'), 'utf8'))
    .filter(item => item.Path === 'sonicroute-catalog.jar');
  const [catalog] = catalogs;
  const jar = fs.readFileSync(path.join(root, 'AndroidRuntime/sonicroute-catalog.jar'));
  expect(catalogs.length === 1 && catalog?.Group === 'audio' && catalog.Bytes === jar.length &&
    catalog.SHA256?.toLowerCase() === createHash('sha256').update(jar).digest('hex'),
    'Android helper differs from AndroidRuntime.files.json');

  // Counts alone cannot catch a swapped action ID or incorrect CLI exit code.
  const rules = fs.readFileSync(path.join(root, 'SonicRoute.Core/Models/AutoRule.cs'), 'utf8').replace(/\/\/[^\n]*/g, '');
  for (const [name, entries, expectedCount, retired] of [['AutoRuleTrigger', kb.automationTriggerDocs, triggerCount, []],
                                                         ['AutoRuleAction', kb.automationActionDocs, actionCount, [39, 40]]]) {
    const body = rules.match(new RegExp('enum\\s+' + name + '\\s*\\{([^}]*)\\}'))?.[1] || '';
    const members = body.split(',').map(item => item.trim()).filter(Boolean);
    const seen = new Set();
    expect(members.length === expectedCount && Object.keys(entries).length === members.length, name + ' count mismatch');
    for (const member of members) {
      const match = member.match(/^(\w+)\s*=\s*(\d+)$/);
      const id = match ? Number(match[2]) : NaN;
      expect(match && !seen.has(id) && !retired.includes(id) && entries[match[2]]?.name === match[1], name + ' mismatch: ' + member);
      seen.add(id);
    }
  }
  // Keep ordinary commands distinct from diagnostics that require an isolated profile.
  const client = fs.readFileSync(path.join(root, 'Native/Product/Protocol/NativeCliClient.cs'), 'utf8');
  const publicList = client.match(/\bPublicSafeVerbs\s*=[^{]+\{([^}]*)\}/)?.[1] || '';
  const publicVerbs = Array.from(publicList.matchAll(/"([a-z-]+)"/g), m => m[1]).sort();
  const documented = kb.cliSpec.controlVerbs['Ordinary and isolated profiles'].map(command => command.split(' ')[0]).sort();
  expect(publicVerbs.length && publicVerbs.join() === documented.join(), 'public control verbs differ from NativeCliClient');
  for (const command of kb.cliSpec.controlVerbs['Isolated diagnostics']) {
    expect(!publicVerbs.includes(command.split(' ')[0]), 'public command listed as isolated: ' + command);
  }
  const protocol = fs.readFileSync(path.join(root, 'docs/automation-command-line.md'), 'utf8');
  const codes = new Map(Array.from(protocol.matchAll(/^\|\s*(\d+)\s*\|\s*(\w+)\s*\|/gm), m => [+m[1], m[2]]));
  const exits = kb.cliSpec.exitCodes;
  expect(codes.size && exits.length === codes.size && new Set(exits.map(e => e.code)).size === codes.size, 'CLI exit code count or duplicates');
  for (const { code, name } of exits) expect(codes.has(code) && codes.get(code) === name, 'CLI exit code mismatch: ' + code);
  return { symbols };
}

function validateRenderedAI({ knowledge: kb, shared, sourceVersion, sourceChannel, markdown }) {
  markdown = markdown.replaceAll('\r\n', '\n');
  expect(!/\[object Object\]|\bundefined\b/.test(markdown), 'unrendered data');
  expect(!/\{(?:stable|stableVersion|stableDate|stableCommit|source|sourceVersion|channel|android|androidVersion|androidDate|androidVersionCode|triggerCount|actionCount)\}/.test(markdown), 'unexpanded AI template token');
  const levels = Array.from(markdown.matchAll(/^## (L[012])\b.*$/gm));
  expect(levels.map(m => m[1]).join() === 'L0,L1,L2', 'missing, duplicated or misordered levels');
  const [l0, l1, l2] = levels.map((m, i) => markdown.slice(m.index, levels[i + 1]?.index));
  for (const label of ['Stable ' + shared.release, 'Source v' + sourceVersion + ' (' + sourceChannel + ')', shared.androidRelease + ' APK']) {
    expect(l0.includes(label), 'L0 missing version label: ' + label);
  }
  const sections = new Map(levels.map(m => [m[0].slice(3).toLowerCase(), m[0]]));
  for (const level of [l0, l1, l2]) {
    for (const part of level.split(/^### /m).slice(1)) {
      const id = part.split('\n', 1)[0].trim().toLowerCase();
      expect(!sections.has(id), 'duplicate heading: ' + id);
      sections.set(id, part);
    }
  }
  for (const [, hash] of markdown.matchAll(/\]\(#([\w-]+)\)/g)) expect(sections.has(hash), 'broken internal link: #' + hash);
  const router = sections.get('knowledge_retrieval_router')?.split('\n') || [];
  for (const m of kb.modules) {
    const hash = m.id.toLowerCase();
    const rows = router.filter(row => row.includes('](#' + hash + ')'));
    expect(rows.length === 1, m.id + ': expected one router row');
    const terms = new Set(rows[0].split(/[|,]/).map(value => value.trim()));
    for (const term of [...m.keywords, ...(m.aliases ?? [])]) expect(terms.has(term), m.id + ': missing router term ' + term);
    const detail = sections.get(hash);
    const code = sections.get('src-' + hash);
    expect(l1.includes('### ' + m.id + '\n') && detail?.includes('](#src-' + hash + ')'), m.id + ': missing L1 or L2 link');
    expect(l2.includes('### SRC-' + m.id + '\n') && code, m.id + ': missing L2 evidence');
    expect(detail.includes(m.status) && detail.includes(m.intent), m.id + ': missing scope or intent');
    for (const file of m.visual_examples ?? []) expect(detail.includes(file), m.id + ': missing visual example ' + file);
    for (const id of m.related) expect(detail.includes('](#' + id.toLowerCase() + ')'), m.id + ': missing related link ' + id);
    for (const value of [...m.source, ...m.symbols, ...m.authorities]) expect(code.includes(value), m.id + ': missing rendered reference ' + value);
  }
}

module.exports = { validateAI, validateRenderedAI };
