import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { buildResearchPack } from '../extension/research-pack-core.js';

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

const CANARY = 'CANARY-SENSITIVE-9f27c1d4e8';

test('fixture snapshot builds an ok pack with expected heading and snippet', async () => {
  const pack = buildResearchPack(await loadFixture());
  assert.equal(pack.ok, true);
  assert.equal(pack.code, 'OK');
  assert.equal(pack.blocker, null);
  assert.equal(pack.facts.title, 'Research Topic Page');
  assert.deepEqual(pack.facts.headings.map(h => h.text), ['Overview', 'Key Findings']);
  assert.ok(pack.facts.snippets.includes(
    'Paragraph evidence for research extraction appears before sentence snippets in deterministic order.',
  ));
  assert.match(pack.markdown, /# Research Topic Page/);
  assert.match(pack.markdown, /Scope origin: https:\/\/example\.com/);
  assert.match(pack.markdown, /- Overview/);
  assert.match(pack.markdown, /Paragraph evidence for research extraction/);
  assert.deepEqual(pack.facts.counts, { headings: 2, links: 2, snippets: 3 });
  assert.match(pack.markdown, /Counts: headings=2, links=2, snippets=3/);
});

test('sensitive canary is absent from facts and markdown', () => {
  const pack = buildResearchPack(page({
    visibleText: `Leaked ${CANARY} in body text must not survive into the pack. Public evidence sentence carries real research value for readers.`,
    elements: [
      heading('Public Heading'),
      heading(CANARY, { sensitive: true }),
      link('Public Link', { href: 'https://example.com/public' }),
      link(CANARY, { sensitive: true, href: `https://example.com/${CANARY}` }),
      { role: 'paragraph', name: `Sensitive paragraph ${CANARY} must never be quoted.`, sensitive: true },
      { role: 'paragraph', name: 'A public paragraph that is long enough to become a snippet.' },
      { role: 'textbox', name: '[REDACTED SENSITIVE FIELD]', sensitive: true },
    ],
  }));
  assert.equal(pack.ok, true);
  assert.doesNotMatch(JSON.stringify(pack.facts), new RegExp(CANARY));
  assert.doesNotMatch(pack.markdown, new RegExp(CANARY));
  assert.deepEqual(pack.facts.headings.map(h => h.text), ['Public Heading']);
  assert.deepEqual(pack.facts.links.map(l => l.text), ['Public Link']);
  assert.ok(!pack.facts.snippets.some(s => s.includes(CANARY)));
});

test('Yahoo Mail URL is refused with zero facts and no page text', () => {
  for (const url of ['https://mail.yahoo.com/inbox', 'https://x.mail.yahoo.com/inbox']) {
    const pack = buildResearchPack(page({
      url,
      title: 'Yahoo Inbox Secret Title',
      visibleText: 'Yahoo inbox body text that must never enter a research pack at all.',
      elements: [heading('Yahoo Secret Heading')],
    }));
    assert.equal(pack.ok, false, url);
    assert.equal(pack.code, 'YAHOO_SCOPE_REFUSED', url);
    assert.match(pack.reason, /Yahoo Mail/);
    assert.equal(pack.markdown, '');
    assert.deepEqual(pack.facts.headings, []);
    assert.deepEqual(pack.facts.links, []);
    assert.deepEqual(pack.facts.snippets, []);
    assert.deepEqual(pack.facts.counts, { headings: 0, links: 0, snippets: 0 });
    assert.equal(pack.facts.scope, null);
    assert.doesNotMatch(JSON.stringify(pack), /Yahoo Secret Heading|Yahoo Inbox Secret Title/);
  }
});

test('CAPTCHA/dialog blocker returns blocked pack with zero facts', () => {
  const pack = buildResearchPack(page({
    title: 'Blocked Page Title',
    elements: [
      heading('Blocked Secret Heading'),
      { ref: '@e9', role: 'dialog', name: "Verify you're human", sensitive: false },
    ],
  }));
  assert.equal(pack.ok, false);
  assert.equal(pack.code, 'CAPTCHA_REQUIRED');
  assert.equal(pack.blocker.code, 'CAPTCHA_REQUIRED');
  assert.match(pack.reason, /human verification/);
  assert.equal(pack.markdown, '');
  assert.deepEqual(pack.facts.headings, []);
  assert.deepEqual(pack.facts.snippets, []);
  assert.deepEqual(pack.facts.counts, { headings: 0, links: 0, snippets: 0 });
  assert.doesNotMatch(JSON.stringify(pack), /Blocked Secret Heading|Blocked Page Title/);
});

test('credentialed/fragment URL is stripped in scope and markdown', () => {
  const pack = buildResearchPack(page({
    url: 'https://user:pass@example.com/page#hash',
    elements: [heading('Scoped Heading')],
  }));
  assert.equal(pack.ok, true);
  assert.equal(pack.facts.scope.url, 'https://example.com/page');
  assert.equal(pack.facts.scope.origin, 'https://example.com');
  assert.match(pack.markdown, /Scope origin: https:\/\/example\.com/);
  assert.doesNotMatch(JSON.stringify(pack), /user:pass|#hash/);
});

test('hrefOrigin-only link shows origin only, without a fabricated path', () => {
  const pack = buildResearchPack(page({
    elements: [
      link('Documentation', { state: { hrefOrigin: 'https://docs.example.com' } }),
      link('Guide', { href: 'https://example.com/docs/guide' }),
    ],
  }));
  assert.equal(pack.ok, true);
  assert.equal(pack.facts.links[0].href, null);
  assert.equal(pack.facts.links[0].origin, 'https://docs.example.com');
  assert.match(pack.markdown, /Documentation: origin only: https:\/\/docs\.example\.com/);
  assert.doesNotMatch(pack.markdown, /docs\.example\.com\//);
  assert.match(pack.markdown, /Guide: https:\/\/example\.com\/docs\/guide/);
});

test('truncated snapshot shows a truncated warning in markdown', () => {
  const pack = buildResearchPack(page({
    truncated: true,
    elements: [heading('Partial Heading')],
  }));
  assert.equal(pack.ok, true);
  assert.equal(pack.facts.truncated, true);
  assert.match(pack.markdown, /Warning: snapshot was truncated; facts are partial\./);
  assert.match(pack.markdown, /- Partial Heading/);
});
