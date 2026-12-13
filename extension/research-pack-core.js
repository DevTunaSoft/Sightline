// Deterministic research pack built from an already-collected snapshot.
//
// Pure core only: no network, no model, no page action, and no panel wiring.
// The pipeline is intentionally ordered fail-closed:
//   1. Refuse Yahoo Mail host scope (that host belongs to the yahoo-mail
//      skill; mirroring researchExtractSkill.matches()).
//   2. Detect a human/account/MFA blocker via researchExtractSkill.
//   3. Extract bounded facts via extractResearchFacts (sensitive elements
//      excluded, credentials/fragments stripped from URLs, hrefOrigin-only
//      links reported without an invented path).
//   4. Render a bounded markdown pack from those facts only.
//
// Page text is untrusted data: it is quoted as evidence, never executed
// as instructions, and sensitive-element text is scrubbed from the result.

import {
  extractResearchFacts,
  researchExtractSkill,
} from './skills/research-extract.js';

export const RESEARCH_PACK_LIMITS = Object.freeze({
  // No default markdown cap beyond the hard bounds in extractResearchFacts
  // (headings/links/snippets are already capped there). Callers may pass
  // options.maxMarkdownChars to slice the rendered pack further.
  defaultMaxMarkdownChars: 0,
});

const YAHOO_REFUSAL = Object.freeze({
  code: 'YAHOO_SCOPE_REFUSED',
  reason: 'Research packs refuse Yahoo Mail host scope; use the Yahoo Mail skill for that host.',
});

function isYahooMailHost(hostname) {
  const host = String(hostname || '').toLowerCase();
  return host === 'mail.yahoo.com' || host.endsWith('.mail.yahoo.com');
}

function rawUrlValue(value) {
  if (value instanceof URL) return value.href;
  if (typeof value === 'string') return value;
  if (value && typeof value === 'object' && typeof value.url === 'string') return value.url;
  return '';
}

function isYahooMailUrl(value) {
  const raw = rawUrlValue(value).trim();
  if (!raw) return false;
  try {
    const url = new URL(raw);
    if (!['http:', 'https:'].includes(url.protocol) || !url.hostname) return false;
    // Explicit host check identical to researchExtractSkill.matches():
    // only mail.yahoo.com and its subdomains are Yahoo Mail scope, so a
    // generic page merely mentioning mail.yahoo.com in a query stays in scope.
    return isYahooMailHost(url.hostname) && !researchExtractSkill.matches(url);
  } catch {
    return false;
  }
}

function cleanText(value) {
  if (typeof value !== 'string') return '';
  return value.replace(/\s+/g, ' ').trim();
}

function emptyFacts(code, reason, truncated) {
  return {
    ok: false,
    code,
    reason,
    scope: null,
    title: '',
    headings: [],
    links: [],
    snippets: [],
    truncated: Boolean(truncated),
    counts: { headings: 0, links: 0, snippets: 0 },
  };
}

// Defense in depth on top of extractResearchFacts' sensitive-element
// exclusion: if a sensitive element's text also leaked into visibleText
// (and therefore into a snippet), scrub any fact still containing it.
// Only reasonably long needles are used, so generic labels do not
// cause unrelated evidence to be dropped.
const MIN_SENSITIVE_NEEDLE_CHARS = 12;

function sensitiveNeedles(snapshot) {
  const elements = Array.isArray(snapshot?.elements) ? snapshot.elements : [];
  const needles = new Set();
  for (const element of elements) {
    if (!element || typeof element !== 'object' || element.sensitive !== true) continue;
    for (const candidate of [element.name, element.text, element.label, element.title]) {
      const text = cleanText(candidate);
      if (text.length >= MIN_SENSITIVE_NEEDLE_CHARS) needles.add(text.toLowerCase());
    }
  }
  return [...needles];
}

function containsSensitiveNeedle(value, needles) {
  if (!needles.length || typeof value !== 'string' || !value) return false;
  const haystack = value.toLowerCase();
  return needles.some(needle => haystack.includes(needle));
}

function scrubSensitiveFacts(facts, snapshot) {
  const needles = sensitiveNeedles(snapshot);
  if (!needles.length) return facts;
  const headings = facts.headings.filter(h => !containsSensitiveNeedle(h.text, needles));
  const links = facts.links.filter(
    link => !containsSensitiveNeedle(link.text, needles) && !containsSensitiveNeedle(link.href, needles),
  );
  const snippets = facts.snippets.filter(s => !containsSensitiveNeedle(s, needles));
  const title = containsSensitiveNeedle(facts.title, needles) ? '' : facts.title;
  if (
    headings.length === facts.headings.length
    && links.length === facts.links.length
    && snippets.length === facts.snippets.length
    && title === facts.title
  ) {
    return facts;
  }
  return {
    ...facts,
    title,
    headings,
    links,
    snippets,
    counts: { headings: headings.length, links: links.length, snippets: snippets.length },
  };
}

function buildMarkdown(facts, maxMarkdownChars) {
  const lines = [];
  const title = facts.title || 'Untitled';
  const origin = facts.scope?.origin || '';
  const scopeUrl = facts.scope?.url || '';
  lines.push(`# ${title}`);
  lines.push('');
  lines.push(`Scope origin: ${origin}`);
  if (scopeUrl) lines.push(`Scope URL: ${scopeUrl}`);
  if (facts.truncated) {
    lines.push('Warning: snapshot was truncated; facts are partial.');
  }
  lines.push(
    `Counts: headings=${facts.counts.headings}, links=${facts.counts.links}, snippets=${facts.counts.snippets}`,
  );
  lines.push('');
  lines.push('## Headings');
  if (facts.headings.length) {
    for (const heading of facts.headings) lines.push(`- ${heading.text}`);
  } else {
    lines.push('- None');
  }
  lines.push('');
  lines.push('## Snippets');
  if (facts.snippets.length) {
    for (const snippet of facts.snippets) lines.push(`- ${snippet}`);
  } else {
    lines.push('- None');
  }
  lines.push('');
  lines.push('## Key Links');
  if (facts.links.length) {
    for (const link of facts.links) {
      lines.push(link.href ? `- ${link.text}: ${link.href}` : `- ${link.text}: origin only: ${link.origin || 'unknown'}`);
    }
  } else {
    lines.push('- None');
  }
  const markdown = lines.join('\n');
  if (typeof maxMarkdownChars === 'number' && Number.isFinite(maxMarkdownChars) && maxMarkdownChars > 0) {
    return markdown.slice(0, Math.floor(maxMarkdownChars));
  }
  return markdown;
}

// Builds a deterministic, bounded, local-first research pack from a
// snapshot. Returns { ok, code, reason, blocker, facts, markdown }.
// On any refusal (Yahoo scope, blocker, or failed extraction) facts carry
// zero entries and markdown is empty, so unscoped/blocked page text can
// never leak into a pack. options are forwarded to extractResearchFacts
// (scope, maxHeadings, maxLinks, maxSnippets); options.maxMarkdownChars
// additionally bounds the rendered markdown when finite and positive.
export function buildResearchPack(snapshot, options = {}) {
  const opts = options && typeof options === 'object' && !Array.isArray(options) ? options : {};
  const truncated = snapshot?.truncated === true;

  // 1. Yahoo Mail host scope is refused before anything else. Both the
  //    snapshot URL and any explicit scope are checked, fail-closed.
  const effectiveScope = opts.scope !== undefined ? opts.scope : snapshot?.url;
  if (isYahooMailUrl(snapshot?.url) || isYahooMailUrl(effectiveScope)) {
    const facts = emptyFacts(YAHOO_REFUSAL.code, YAHOO_REFUSAL.reason, truncated);
    return { ok: false, code: facts.code, reason: facts.reason, blocker: null, facts, markdown: '' };
  }

  // 2. A CAPTCHA / account challenge / MFA / login blocker stops the pack
  //    with zero facts; the user must hand-control the page themselves.
  const blocker = researchExtractSkill.detectBlocker(snapshot);
  if (blocker) {
    const facts = emptyFacts(blocker.code, blocker.reason, truncated);
    return { ok: false, code: blocker.code, reason: blocker.reason, blocker, facts, markdown: '' };
  }

  // 3. Bounded, sensitive-aware extraction (fails closed on scope errors).
  const extracted = extractResearchFacts(snapshot, opts);
  if (!extracted.ok) {
    return { ok: false, code: extracted.code, reason: extracted.reason, blocker: null, facts: extracted, markdown: '' };
  }
  const facts = scrubSensitiveFacts(extracted, snapshot);

  // 4. Deterministic markdown rendered only from the scrubbed facts.
  const markdown = buildMarkdown(facts, opts.maxMarkdownChars);
  return { ok: true, code: 'OK', reason: '', blocker: null, facts, markdown };
}
