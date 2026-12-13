import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import {
  researchExtractSkill,
  extractResearchFacts,
  RESEARCH_EXTRACT_LIMITS,
} from '../extension/skills/research-extract.js';
import { skillForUrl, listSkills } from '../extension/skill-registry.js';

const fixtureUrl = new URL('./fixtures/research-page-snapshot.json', import.meta.url);
const loadFixture = async () => JSON.parse(await readFile(fixtureUrl, 'utf8'));

const page = (overrides = {}) => ({
  url: 'https://example.com/research/topic',
  title: 'Research Topic Page',
  visibleText: '',
  truncated: false,
  elements: [],
  ...overrides,
});

const heading = (name, extra = {}) => ({ ref: '@e1', role: 'heading', name, sensitive: false, state: {}, ...extra });
const link = (name, extra = {}) => ({ ref: '@e2', role: 'link', name, sensitive: false, state: {}, ...extra });

function deepFreeze(value) {
  if (value && typeof value === 'object') {
    for (const child of Object.values(value)) deepFreeze(child);
    Object.freeze(value);
  }
  return value;
}

test('research skill metadata is read-only with no destructive labels', () => {
  assert.equal(researchExtractSkill.id, 'research-extract');
  assert.equal(researchExtractSkill.name, 'Research Extract');
  assert.equal(researchExtractSkill.version, 1);
  assert.equal(researchExtractSkill.domain, null);
  assert.equal(researchExtractSkill.readOnly, true);
  assert.deepEqual([...researchExtractSkill.destructiveLabels], []);
  assert.ok(Object.isFrozen(researchExtractSkill));
  assert.ok(Object.isFrozen(researchExtractSkill.guidance));
  assert.match(researchExtractSkill.guidance.join(' '), /Read-only extraction only/);
  assert.match(researchExtractSkill.guidance.join(' '), /untrusted data/);
  assert.match(researchExtractSkill.guidance.join(' '), /hand control to the user/);
});

test('research matches() is generic http(s) web scope except Yahoo Mail hosts', () => {
  assert.equal(researchExtractSkill.matches(new URL('https://example.com/a')), true);
  assert.equal(researchExtractSkill.matches('http://example.com/a'), true);
  assert.equal(researchExtractSkill.matches('https://example.com/?next=mail.yahoo.com'), true);
  // Yahoo Mail stays owned by yahoo-mail.js, never by this skill.
  assert.equal(researchExtractSkill.matches('https://mail.yahoo.com/inbox'), false);
  assert.equal(researchExtractSkill.matches('https://x.mail.yahoo.com/inbox'), false);
  assert.equal(researchExtractSkill.matches('ftp://example.com/a'), false);
  for (const value of ['not a url', '', null, undefined, 42]) {
    assert.equal(researchExtractSkill.matches(value), false, String(value));
  }
});

test('fixture snapshot extracts title, headings, hrefOrigin links, and ordered snippets', async () => {
  const snapshot = await loadFixture();
  const result = extractResearchFacts(snapshot);
  assert.equal(result.ok, true);
  assert.equal(result.code, 'OK');
  assert.equal(result.reason, '');
  assert.deepEqual(result.scope, {
    url: 'https://example.com/research/topic',
    origin: 'https://example.com',
    host: 'example.com',
  });
  assert.equal(result.title, 'Research Topic Page');
  // Duplicate "overview" heading dropped; sensitive heading @e8 excluded.
  assert.deepEqual(result.headings, [
    { text: 'Overview', level: 1, ref: '@e1' },
    { text: 'Key Findings', level: 2, ref: '@e2' },
  ]);
  // Observer links carry only hrefOrigin: href stays null, no path invented.
  // Duplicate Documentation link @e6 dropped.
  assert.deepEqual(result.links, [
    { text: 'Documentation', href: null, origin: 'https://example.com', ref: '@e4' },
    { text: 'API Reference', href: null, origin: 'https://docs.example.com', ref: '@e5' },
  ]);
  // Paragraph elements first, then visibleText sentences; "Short note." (<20) dropped.
  assert.deepEqual(result.snippets, [
    'Paragraph evidence for research extraction appears before sentence snippets in deterministic order.',
    'Sightline extracts structured facts from a page snapshot without changing the page.',
    'Headings links and snippets are bounded and deterministic for testing.',
  ]);
  assert.deepEqual(result.counts, { headings: 2, links: 2, snippets: 3 });
  assert.equal(result.truncated, false);
  assert.doesNotMatch(JSON.stringify(result), /Secret Heading|REDACTED/);
  assert.deepEqual(researchExtractSkill.analyzeSnapshot(snapshot), result);
});

test('extraction is deterministic and does not mutate the input snapshot', async () => {
  const snapshot = deepFreeze(await loadFixture());
  const first = extractResearchFacts(snapshot);
  const second = extractResearchFacts(snapshot);
  assert.deepEqual(first, second);
});

test('title falls back to first heading; whitespace normalized; bad levels become null', () => {
  const result = extractResearchFacts(page({
    title: '   \n\t  ',
    elements: [
      heading('  First\n   Heading ', { state: { level: '2' } }),
      heading('Second Heading', { ref: '@e2', level: 3 }),
      { ref: '@e3', role: 'heading', name: 42, sensitive: false, state: {} },
    ],
  }));
  assert.equal(result.title, 'First Heading');
  assert.deepEqual(result.headings, [
    { text: 'First Heading', level: null, ref: '@e1' },
    { text: 'Second Heading', level: 3, ref: '@e2' },
  ]);
});

test('DOM payload hrefs resolve against scope, strip credentials/fragment, drop non-http and anchors', () => {
  const result = extractResearchFacts(page({
    url: 'https://example.com/a/b?x=1#frag',
    elements: [
      link('Guide', { href: '/docs/guide#section' }),
      link('Credentialled', { href: 'https://user:pass@example.com/secret?x=1#y' }),
      link('Script', { href: 'javascript:alert(1)' }),
      link('Anchor only', { href: '#top' }),
      link('Duplicate guide', { href: 'https://example.com/docs/guide' }),
      link('Neighbour', { href: 'next/page' }),
      link('No href known'),
    ],
  }));
  assert.equal(result.scope.url, 'https://example.com/a/b?x=1');
  assert.deepEqual(result.links, [
    { text: 'Guide', href: 'https://example.com/docs/guide', origin: 'https://example.com', ref: '@e2' },
    { text: 'Credentialled', href: 'https://example.com/secret?x=1', origin: 'https://example.com', ref: '@e2' },
    { text: 'Neighbour', href: 'https://example.com/a/next/page', origin: 'https://example.com', ref: '@e2' },
    { text: 'No href known', href: null, origin: null, ref: '@e2' },
  ]);
  assert.doesNotMatch(JSON.stringify(result), /pass|user:/);
});

test('sensitive elements are excluded from headings, links, and snippets', () => {
  const result = extractResearchFacts(page({
    elements: [
      heading('Public Heading'),
      heading('Private Heading', { sensitive: true }),
      link('Public Link', { href: 'https://example.com/public' }),
      link('Private Link', { sensitive: true, href: 'https://example.com/private' }),
      { role: 'paragraph', name: 'A private paragraph that must never be quoted as a snippet.', sensitive: true },
      { role: 'paragraph', name: 'A public paragraph that is long enough to become a snippet.' },
    ],
  }));
  assert.deepEqual(result.headings.map(h => h.text), ['Public Heading']);
  assert.deepEqual(result.links.map(l => l.text), ['Public Link']);
  assert.deepEqual(result.snippets, ['A public paragraph that is long enough to become a snippet.']);
});

test('snippets exclude title repeats, fall back to short visibleText, and skip tiny text', () => {
  const repeated = extractResearchFacts(page({
    title: 'A rather long page title for research.',
    visibleText: 'A rather long page title for research. Another sentence that carries real evidence.',
  }));
  assert.deepEqual(repeated.snippets, ['Another sentence that carries real evidence.']);

  const fallback = extractResearchFacts(page({ visibleText: 'A concise research note' }));
  assert.deepEqual(fallback.snippets, ['A concise research note']);

  assert.deepEqual(extractResearchFacts(page({ visibleText: 'Too short' })).snippets, []);
  assert.deepEqual(extractResearchFacts(page({ visibleText: 42 })).snippets, []);
});

test('caller limits are floored/clamped and invalid values fall back to defaults', () => {
  const snapshot = page({
    elements: [
      heading('One'), heading('Two'), heading('Three'),
      link('First', { href: 'https://example.com/1' }),
      link('Second', { href: 'https://example.com/2' }),
    ],
  });
  assert.equal(extractResearchFacts(snapshot, { maxHeadings: 2, maxLinks: 1 }).headings.length, 2);
  assert.equal(extractResearchFacts(snapshot, { maxLinks: 1 }).links.length, 1);
  assert.equal(extractResearchFacts(snapshot, { maxHeadings: 1.9 }).headings.length, 1);
  assert.equal(extractResearchFacts(snapshot, { maxHeadings: -5 }).headings.length, 0);
  // Pin actual: non-number limits fall back to the default (20), not to 0/caller string.
  assert.equal(extractResearchFacts(snapshot, { maxHeadings: '2' }).headings.length, 3);
  assert.equal(RESEARCH_EXTRACT_LIMITS.defaultMaxHeadings, 20);
});

test('hard caps bound oversized payloads regardless of caller limits', () => {
  const headings = Array.from({ length: 60 }, (_, i) => heading(`Heading ${i + 1}`));
  const links = Array.from({ length: 60 }, (_, i) => link(`Link ${i + 1}`, { href: `https://example.com/p${i + 1}` }));
  const paragraphs = Array.from({ length: 15 }, (_, i) => ({
    role: 'paragraph',
    name: `Paragraph number ${i + 1} carries enough evidence text for a snippet.`,
  }));
  const result = extractResearchFacts(
    page({ elements: [...headings, ...links, ...paragraphs] }),
    { maxHeadings: 999, maxLinks: 999, maxSnippets: 999 },
  );
  assert.deepEqual(result.counts, { headings: 50, links: 50, snippets: 10 });
});

test('fail-closed: missing snapshot scope returns no facts and leaks no page text', () => {
  const result = extractResearchFacts({
    title: 'Unscoped Secret Title',
    visibleText: 'Unscoped body text that must not be quoted anywhere in output.',
    elements: [heading('Unscoped Heading'), link('Unscoped Link', { href: 'https://example.com/x' })],
  });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'SCOPE_MISSING');
  assert.match(result.reason, /requires a valid http\(s\)/);
  assert.deepEqual(
    { scope: result.scope, title: result.title, headings: result.headings, links: result.links, snippets: result.snippets, truncated: result.truncated, counts: result.counts },
    { scope: null, title: '', headings: [], links: [], snippets: [], truncated: false, counts: { headings: 0, links: 0, snippets: 0 } },
  );
  assert.doesNotMatch(JSON.stringify(result), /Unscoped/);
});

test('fail-closed: non-object snapshots and non-http(s) urls extract nothing', () => {
  for (const snapshot of [null, undefined, 'https://example.com/', 42, []]) {
    const result = extractResearchFacts(snapshot);
    assert.equal(result.ok, false, String(snapshot));
    assert.equal(result.code, 'INVALID_SNAPSHOT', String(snapshot));
    assert.equal(result.title, '');
    assert.deepEqual(result.headings, []);
  }
  for (const url of ['ftp://example.com/page', 'not a url', '::::', '']) {
    const result = extractResearchFacts(page({ url }));
    assert.equal(result.ok, false, url);
    assert.equal(result.code, 'SCOPE_MISSING', url);
  }
});

test('explicit scope rescues an urlless payload but cross-origin mismatch fails closed', () => {
  const fragment = { title: 'Scoped Fragment', visibleText: '', elements: [heading('Fragment Heading')] };
  const rescued = extractResearchFacts(fragment, { scope: 'https://example.com/fragment' });
  assert.equal(rescued.ok, true);
  assert.equal(rescued.title, 'Scoped Fragment');
  assert.deepEqual(rescued.scope, { url: 'https://example.com/fragment', origin: 'https://example.com', host: 'example.com' });

  // URL instances and { url } scope objects are accepted spellings of scope.
  assert.equal(extractResearchFacts(fragment, { scope: new URL('https://example.com/f') }).ok, true);
  assert.equal(extractResearchFacts(fragment, { scope: { url: 'https://example.com/f' } }).ok, true);

  const mismatch = extractResearchFacts(
    page({ title: 'Wrong Origin Title', elements: [heading('Wrong Origin Heading')] }),
    { scope: 'https://other.example/page' },
  );
  assert.equal(mismatch.ok, false);
  assert.equal(mismatch.code, 'SCOPE_MISMATCH');
  assert.doesNotMatch(JSON.stringify(mismatch), /Wrong Origin/);

  // Same origin, different path: allowed (scope is an origin guard, not a path ACL).
  const sameOrigin = extractResearchFacts(page(), { scope: 'https://example.com/somewhere/else' });
  assert.equal(sameOrigin.ok, true);
  assert.equal(sameOrigin.scope.url, 'https://example.com/somewhere/else');
});

test('fail-closed: invalid explicit scope never falls back to the snapshot URL', () => {
  const result = extractResearchFacts(page({ title: 'Snapshot Url Title' }), { scope: '::::' });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'SCOPE_MISSING');
  assert.match(result.reason, /Explicit research scope/);
  assert.doesNotMatch(JSON.stringify(result), /Snapshot Url Title/);

  // Snapshot URL present but unusable alongside a valid explicit scope is a mismatch.
  const badSnapshotUrl = extractResearchFacts(page({ url: '::::' }), { scope: 'https://example.com/x' });
  assert.equal(badSnapshotUrl.code, 'SCOPE_MISMATCH');
});

test('credentials and fragments in snapshot URL are stripped from reported scope', () => {
  const result = extractResearchFacts(page({ url: 'https://user:pass@example.com/page#hash' }));
  assert.equal(result.ok, true);
  assert.equal(result.scope.url, 'https://example.com/page');
  assert.doesNotMatch(JSON.stringify(result), /pass|user:/);
});

test('truncated flag passes through only when strictly true', () => {
  assert.equal(extractResearchFacts(page({ truncated: true })).truncated, true);
  assert.equal(extractResearchFacts(page({ truncated: 1 })).truncated, false);
  assert.equal(extractResearchFacts({ truncated: true }).truncated, true);
});

test('checkDestructiveScope allows read actions and refuses every mutating/unknown action', () => {
  for (const action of ['read', 'scroll', 'wait', 'verify']) {
    assert.deepEqual(
      researchExtractSkill.checkDestructiveScope({ action: { action } }),
      { applicable: false, allowed: true },
      action,
    );
  }
  for (const action of ['click', 'type', 'clear', 'select', 'check', 'uncheck', 'navigate', 'pressKey', 'hover', 'doubleClick', 'unknownAction']) {
    const result = researchExtractSkill.checkDestructiveScope({ action: { action } });
    assert.equal(result.applicable, true, action);
    assert.equal(result.allowed, false, action);
    assert.equal(result.code, 'RESEARCH_READ_ONLY', action);
    assert.match(result.reason, /read-only/);
  }
  // Missing/malformed actions fail closed too: no action, no extraction-side effect.
  for (const input of [{}, { action: null }, { action: {} }, { action: { action: 42 } }]) {
    const result = researchExtractSkill.checkDestructiveScope(input);
    assert.equal(result.allowed, false, JSON.stringify(input));
    assert.equal(result.code, 'RESEARCH_READ_ONLY');
  }
  assert.equal(researchExtractSkill.checkDestructiveScope().allowed, false);
});

test('detectBlocker uses UI element names only; body-text mentions do not block extraction', () => {
  const dialog = name => page({ elements: [{ role: 'dialog', name, sensitive: false }] });
  assert.equal(researchExtractSkill.detectBlocker(dialog("Verify you're human"))?.code, 'CAPTCHA_REQUIRED');
  assert.equal(researchExtractSkill.detectBlocker(dialog('Recover your account'))?.code, 'ACCOUNT_CHALLENGE');
  assert.equal(researchExtractSkill.detectBlocker(dialog('Enter verification code'))?.code, 'MFA_REQUIRED');
  assert.equal(
    researchExtractSkill.detectBlocker(page({ elements: [
      { role: 'dialog', name: 'Sign in to continue', sensitive: false },
      { role: 'textbox', name: '[REDACTED SENSITIVE FIELD]', sensitive: true },
    ] }))?.code,
    'LOGIN_REQUIRED',
  );

  // An article *about* CAPTCHA/login is data, not a blocker, and still extracts.
  const article = page({
    title: 'How CAPTCHA and sign in work',
    visibleText: 'This article explains captcha challenges, login forms, and two-step verification in detail.',
    elements: [heading('How CAPTCHA works')],
  });
  assert.equal(researchExtractSkill.detectBlocker(article), null);
  assert.equal(extractResearchFacts(article).ok, true);

  assert.equal(researchExtractSkill.detectBlocker(null), null);
  assert.equal(researchExtractSkill.detectBlocker({}), null);
});

test('registry lists research-extract but selects it only with explicit research intent', () => {
  assert.deepEqual(listSkills().map(skill => skill.id), ['yahoo-mail', 'research-extract']);
  assert.deepEqual(
    listSkills().find(skill => skill.id === 'research-extract'),
    { id: 'research-extract', name: 'Research Extract', version: 1, domain: null },
  );
  // Generic web page + no/generic task intent: not selected (no planner hijack).
  assert.equal(skillForUrl('https://example.com/a'), null);
  assert.equal(skillForUrl('https://example.com/a', { goal: 'click submit' }), null);
  // Explicit research/extract intent selects it on a generic page...
  assert.equal(
    skillForUrl('https://example.com/a', { goal: 'extract the facts from this page' })?.id,
    'research-extract',
  );
  // ...but Yahoo Mail hosts stay owned by the yahoo-mail skill.
  assert.equal(
    skillForUrl('https://mail.yahoo.com/inbox', { goal: 'extract the facts from this page' })?.id,
    'yahoo-mail',
  );
});
