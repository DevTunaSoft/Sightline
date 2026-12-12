import test from 'node:test';
import assert from 'node:assert/strict';
import {
  buildPageSnapshot, visitInteractiveNodes, collectFrameContexts,
} from '../extension/page-observer.js';
import {
  PAGE_OBSERVER_LIMITS, normalizeObservationLimits, incompleteShadowInventory,
  hasSensitiveAssociatedLabel,
} from '../extension/page-observer-core.js';
import { RefRegistry } from '../extension/ref-registry.js';
import { createDomActionAdapter } from '../extension/dom-action-adapter.js';

// Root-aware fake DOM: createTreeWalker dispatches on root identity and on
// the SHOW_ELEMENT/SHOW_TEXT filter, mirroring real TreeWalker semantics
// (nextNode() yields descendants of the root; the production element walker
// visits the light documentElement itself before the first nextNode()).
const INTERACTIVE_TAGS = new Set([
  'A', 'BUTTON', 'INPUT', 'SELECT', 'TEXTAREA',
  'a', 'button', 'input', 'select', 'textarea',
]);

function makeElement(doc, tagName, attrs = {}, opts = {}) {
  const element = {
    tagName,
    nodeType: 1,
    ownerDocument: doc,
    parentElement: opts.parentElement || null,
    attrs,
    textContent: opts.textContent || '',
    innerText: opts.innerText ?? opts.textContent ?? '',
    _rootNode: opts.rootNode || null,
    _rect: opts.rect || { x: 0, y: 0, width: 80, height: 24 },
    hasAttribute(name) { return Object.prototype.hasOwnProperty.call(this.attrs, name); },
    getAttribute(name) {
      return Object.prototype.hasOwnProperty.call(this.attrs, name) ? this.attrs[name] : null;
    },
    matches(selector) {
      const interactive = INTERACTIVE_TAGS.has(this.tagName) ||
        this.hasAttribute('role') || this.hasAttribute('tabindex');
      if (!interactive) return false;
      if (typeof selector === 'string' && selector.trim().toLowerCase() === this.tagName.toLowerCase())
        return true;
      return true;
    },
    getBoundingClientRect() { return this._rect; },
    getClientRects() { return this._rect.width > 0 && this._rect.height > 0 ? [this._rect] : []; },
    closest(selector) {
      let current = this;
      while (current) {
        const hidden = selector.includes('[hidden]') && current.hasAttribute?.('hidden');
        const aria = selector.includes('aria-hidden') && current.getAttribute?.('aria-hidden') === 'true';
        if (hidden || aria) return current;
        current = current.parentElement || null;
      }
      return null;
    },
    getRootNode() { return this._rootNode || this.ownerDocument; },
  };
  if (opts.value !== undefined) element.value = opts.value;
  if (opts.labels) element.labels = opts.labels;
  if (opts.contentDocument) element.contentDocument = opts.contentDocument;
  return element;
}

function makeText(value, parentElement) {
  return { nodeType: 3, nodeValue: value, parentElement };
}

function makeShadowRoot(host, byId = new Map()) {
  return {
    host,
    nodeType: 11,
    _byId: byId,
    getElementById(id) { return this._byId.get(id) || null; },
  };
}

function makeDoc(url = 'https://example.com/') {
  const doc = {
    location: { href: url },
    title: 'Shadow Fixture',
    _byId: new Map(),
    _elementsByRoot: new Map(),
    _textsByRoot: new Map(),
    defaultView: {
      NodeFilter: { SHOW_ELEMENT: 1, SHOW_TEXT: 4 },
      getComputedStyle: () => ({ display: 'block', visibility: 'visible', opacity: '1' }),
    },
    querySelectorAll() { throw new Error('unbounded selector collection'); },
    getElementById(id) { return this._byId.get(id) || null; },
    createTreeWalker(root, show) {
      const list = show === 1 ? (this._elementsByRoot.get(root) || []) : (this._textsByRoot.get(root) || []);
      let offset = 0;
      return { nextNode: () => list[offset++] || null };
    },
  };
  const html = makeElement(doc, 'HTML');
  doc.documentElement = html;
  doc.body = html;
  return doc;
}

function register(doc, root, elements, texts = []) {
  doc._elementsByRoot.set(root, elements);
  doc._textsByRoot.set(root, texts);
}

function withPage(doc, run) {
  const names = ['document', 'location', 'innerWidth', 'innerHeight'];
  const previous = names.map(name => Object.getOwnPropertyDescriptor(globalThis, name));
  const values = [doc, doc.location, 1024, 768];
  for (let i = 0; i < names.length; i += 1) {
    Object.defineProperty(globalThis, names[i], {
      value: values[i], configurable: true, writable: true,
    });
  }
  try { return run(); }
  finally {
    for (let i = 0; i < names.length; i += 1) {
      if (previous[i]) Object.defineProperty(globalThis, names[i], previous[i]);
      else delete globalThis[names[i]];
    }
  }
}

test('open shadow button is found with s1 identity and a live registry ref', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV', { id: 'host' });
  const shadowRoot = makeShadowRoot(host);
  const button = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Shadow Apply', rootNode: shadowRoot,
  });
  host.shadowRoot = shadowRoot;
  register(doc, doc.documentElement, [host], [makeText('Light hello', host)]);
  register(doc, shadowRoot, [button], [makeText('Shadow hello', button)]);

  const registry = new RefRegistry();
  const snapshot = withPage(doc, () => buildPageSnapshot({ registry }));
  assert.equal(snapshot.truncated, false);
  assert.deepEqual(snapshot.shadow, { total: 1, open: 1, skippedDepth: 0, truncated: false });
  assert.equal(incompleteShadowInventory(snapshot.shadow), false);
  assert.equal(snapshot.elements.length, 1);
  assert.equal(snapshot.elements[0].name, 'Shadow Apply');
  assert.deepEqual(snapshot.elements[0].shadow, { path: 's1', depth: 1 });
  assert.equal('frame' in snapshot.elements[0], false);
  assert.equal(registry.resolve(snapshot.elements[0].ref, snapshot.snapshotId), button);
  assert.match(snapshot.visibleText, /Light hello/);
  assert.match(snapshot.visibleText, /Shadow hello/);
});

test('nested open shadow uses s1/s2 path at depth 2', () => {
  const doc = makeDoc();
  const host1 = makeElement(doc, 'DIV');
  const shadow1 = makeShadowRoot(host1);
  const decoyHost = makeElement(doc, 'DIV', {}, { rootNode: shadow1 });
  const decoyShadow = makeShadowRoot(decoyHost);
  decoyHost.shadowRoot = decoyShadow;
  const nestedHost = makeElement(doc, 'DIV', {}, { rootNode: shadow1 });
  const shadow2 = makeShadowRoot(nestedHost);
  nestedHost.shadowRoot = shadow2;
  host1.shadowRoot = shadow1;
  const deepButton = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Deep nested', rootNode: shadow2,
  });
  register(doc, doc.documentElement, [host1]);
  register(doc, shadow1, [decoyHost, nestedHost]);
  register(doc, decoyShadow, []);
  register(doc, shadow2, [deepButton]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, false);
  assert.equal(snapshot.elements.length, 1);
  assert.deepEqual(snapshot.elements[0].shadow, { path: 's1/s2', depth: 2 });
  assert.deepEqual(snapshot.shadow, { total: 3, open: 3, skippedDepth: 0, truncated: false });
});

test('shadow depth beyond the cap is skipped and truncates coverage', () => {
  const doc = makeDoc();
  const hostA = makeElement(doc, 'DIV');
  const shadowA = makeShadowRoot(hostA);
  hostA.shadowRoot = shadowA;
  const hostB = makeElement(doc, 'DIV', {}, { rootNode: shadowA });
  const shadowB = makeShadowRoot(hostB);
  hostB.shadowRoot = shadowB;
  const hostC = makeElement(doc, 'DIV', {}, { rootNode: shadowB });
  const shadowC = makeShadowRoot(hostC);
  hostC.shadowRoot = shadowC;
  const hostD = makeElement(doc, 'DIV', {}, { rootNode: shadowC });
  const shadowD = makeShadowRoot(hostD);
  hostD.shadowRoot = shadowD;
  const deepButton = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Too deep', rootNode: shadowD,
  });
  register(doc, doc.documentElement, [hostA]);
  register(doc, shadowA, [hostB]);
  register(doc, shadowB, [hostC]);
  register(doc, shadowC, [hostD]);
  register(doc, shadowD, [deepButton]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, true);
  assert.equal(snapshot.elements.length, 0);
  assert.equal(snapshot.shadow.skippedDepth, 1);
  assert.deepEqual(snapshot.shadow, { total: 4, open: 3, skippedDepth: 1, truncated: true });
  assert.equal(incompleteShadowInventory(snapshot.shadow), true);

  const found = [];
  const walk = visitInteractiveNodes(doc, 'button', 100, node => { found.push(node); return true; });
  assert.equal(walk.truncated, true);
  assert.ok(walk.shadow.skippedDepth >= 1);
  assert.equal(found.includes(deepButton), false);
});

test('tiny DOM budget truncates inside a shadow tree without exceeding the budget', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV');
  const shadowRoot = makeShadowRoot(host);
  const buttons = ['One', 'Two', 'Three'].map(name =>
    makeElement(doc, 'BUTTON', {}, { textContent: name, rootNode: shadowRoot }));
  host.shadowRoot = shadowRoot;
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, buttons);

  const found = [];
  const walk = visitInteractiveNodes(doc, 'button', 2, node => { found.push(node); return true; });
  assert.ok(walk.visited <= 2);
  assert.equal(walk.truncated, true);
  assert.equal(found.length, 0);
  assert.equal(walk.shadow.truncated, true);

  const snapshot = withPage(doc, () => buildPageSnapshot({ maxDomNodesVisited: 2 }));
  assert.equal(snapshot.truncated, true);
});

test('shadow text exhaustion truncates the snapshot', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV');
  const shadowRoot = makeShadowRoot(host);
  host.shadowRoot = shadowRoot;
  const container = makeElement(doc, 'DIV', {}, { rootNode: shadowRoot });
  const button = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Shadow button', rootNode: shadowRoot, parentElement: container,
  });
  container.parentElement = null;
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [container, button], [
    makeText('one', container), makeText('two', container), makeText('three', container),
  ]);

  // Budget: light root/host discovery charged 2, first shadow text charged 1.
  const snapshot = withPage(doc, () => buildPageSnapshot({ maxTextNodesVisited: 3 }));
  assert.equal(snapshot.truncated, true);
  assert.equal(snapshot.visibleText, 'one');
  assert.equal(snapshot.elements.length, 1);
  assert.deepEqual(snapshot.elements[0].shadow, { path: 's1', depth: 1 });
});

test('sensitive shadow fields are redacted by id and by same-shadow labelledby', async () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV');
  const byId = new Map();
  const shadowRoot = makeShadowRoot(host, byId);
  host.shadowRoot = shadowRoot;
  const passwordLabel = makeElement(doc, 'SPAN', { id: 'pwLabel' }, {
    textContent: 'Enter password', rootNode: shadowRoot,
  });
  const notesLabel = makeElement(doc, 'SPAN', { id: 'notesLabel' }, {
    textContent: 'Notes', rootNode: shadowRoot,
  });
  byId.set('pwLabel', passwordLabel);
  byId.set('notesLabel', notesLabel);
  const byIdInput = makeElement(doc, 'INPUT', {
    type: 'text', name: 'notes', id: 'account_password', 'aria-labelledby': 'notesLabel',
  }, { value: 'synthetic-secret-shadow-A', rootNode: shadowRoot });
  const labelledInput = makeElement(doc, 'INPUT', {
    type: 'text', 'aria-labelledby': 'pwLabel',
  }, { value: 'synthetic-secret-shadow-B', rootNode: shadowRoot });
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [passwordLabel, notesLabel, byIdInput, labelledInput]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.elements.length, 2);
  for (const element of snapshot.elements) {
    assert.equal(element.sensitive, true);
    assert.equal(element.name, '[REDACTED SENSITIVE FIELD]');
    assert.equal(Object.hasOwn(element.state, 'valueLength'), false);
    assert.deepEqual(element.shadow, { path: 's1', depth: 1 });
  }
  assert.doesNotMatch(JSON.stringify(snapshot), /synthetic-secret-shadow-A/);
  assert.doesNotMatch(JSON.stringify(snapshot), /synthetic-secret-shadow-B/);

  // The same root-scoped resolution protects the field at action time.
  assert.equal(hasSensitiveAssociatedLabel(labelledInput), true);
  const registry = new RefRegistry();
  registry.replace('snap', [{ ref: '@e1', value: labelledInput }]);
  const adapter = createDomActionAdapter({
    registry, snapshotId: 'snap',
    windowObject: { Event: globalThis.Event },
    documentObject: { body: labelledInput, activeElement: labelledInput },
  });
  const result = await adapter.type({ action: 'type', ref: '@e1', text: 'x' });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'SENSITIVE_FIELD');
  assert.equal(labelledInput.value, 'synthetic-secret-shadow-B');
});

test('same-shadow labelledby resolves a non-secret accessible name', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV');
  const byId = new Map();
  const shadowRoot = makeShadowRoot(host, byId);
  host.shadowRoot = shadowRoot;
  const label = makeElement(doc, 'SPAN', { id: 'saveLabel' }, {
    textContent: 'Save draft', rootNode: shadowRoot,
  });
  byId.set('saveLabel', label);
  const button = makeElement(doc, 'BUTTON', { 'aria-labelledby': 'saveLabel' }, {
    textContent: '', rootNode: shadowRoot,
  });
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [label, button]);
  assert.equal(doc.getElementById('saveLabel'), null);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, false);
  assert.equal(snapshot.elements.length, 1);
  assert.equal(snapshot.elements[0].name, 'Save draft');
  assert.equal(snapshot.elements[0].sensitive, false);
  assert.deepEqual(snapshot.elements[0].shadow, { path: 's1', depth: 1 });
});

test('iframe inside a shadow tree is found by collectFrameContexts', () => {
  const doc = makeDoc('https://example.com/');
  const host = makeElement(doc, 'DIV');
  const shadowRoot = makeShadowRoot(host);
  host.shadowRoot = shadowRoot;
  const innerDoc = makeDoc('https://example.com/inner');
  const innerButton = makeElement(innerDoc, 'BUTTON', {}, { textContent: 'Inner action' });
  register(innerDoc, innerDoc.documentElement, [innerButton]);
  const iframe = makeElement(doc, 'IFRAME', { src: '/inner' }, {
    rootNode: shadowRoot, contentDocument: innerDoc,
  });
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [iframe]);

  const result = withPage(doc, () => collectFrameContexts(doc, 20, 3, 6000));
  assert.equal(result.contexts.length, 2);
  assert.equal(result.contexts[1].path, 'top/f1');
  assert.equal(result.inventory.total, 1);
  assert.equal(result.inventory.sameOrigin, 1);
  assert.deepEqual(result.shadow, { total: 1, open: 1, skippedDepth: 0, truncated: false });
});

test('shadow depth limit is a hard cap and incomplete inventory fails closed', () => {
  assert.equal(PAGE_OBSERVER_LIMITS.maxShadowDepth, 3);
  assert.equal(normalizeObservationLimits({ maxShadowDepth: 99 }).maxShadowDepth, 3);
  assert.equal(normalizeObservationLimits({ maxShadowDepth: 1 }).maxShadowDepth, 1);
  assert.equal(incompleteShadowInventory({ truncated: false, skippedDepth: 0 }), false);
  assert.equal(incompleteShadowInventory({ truncated: false, skippedDepth: 1 }), true);
  assert.equal(incompleteShadowInventory({ truncated: true, skippedDepth: 0 }), true);
  assert.equal(incompleteShadowInventory(null), false);
});

test('closed shadow roots (null) do not truncate an ordinary snapshot', () => {
  const doc = makeDoc();
  const closedHost = makeElement(doc, 'DIV');
  closedHost.shadowRoot = null;
  const lightButton = makeElement(doc, 'BUTTON', {}, { textContent: 'Light action' });
  register(doc, doc.documentElement, [closedHost, lightButton]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, false);
  assert.deepEqual(snapshot.shadow, { total: 0, open: 0, skippedDepth: 0, truncated: false });
  assert.equal(snapshot.elements.length, 1);
  assert.equal(snapshot.elements[0].name, 'Light action');
  assert.equal('shadow' in snapshot.elements[0], false);
});

test('throwing shadowRoot getter truncates coverage without crashing', () => {
  const doc = makeDoc();
  const throwingHost = makeElement(doc, 'DIV');
  Object.defineProperty(throwingHost, 'shadowRoot', {
    get() { throw new Error('shadowRoot unavailable'); },
  });
  const lightButton = makeElement(doc, 'BUTTON', {}, { textContent: 'Still found' });
  register(doc, doc.documentElement, [throwingHost, lightButton]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, true);
  assert.equal(snapshot.shadow.truncated, true);
  assert.equal(snapshot.shadow.open, 0);
  assert.equal(snapshot.elements.length, 1);
  assert.equal(snapshot.elements[0].name, 'Still found');
});

test('slot fallback content inside shadow is visited but filtered by zero rects', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV');
  const shadowRoot = makeShadowRoot(host);
  host.shadowRoot = shadowRoot;
  const slot = makeElement(doc, 'SLOT', {}, { rootNode: shadowRoot });
  const fallbackButton = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Fallback action', rootNode: shadowRoot, parentElement: slot,
    rect: { x: 0, y: 0, width: 0, height: 0 },
  });
  const realButton = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Real shadow action', rootNode: shadowRoot,
  });
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [slot, fallbackButton, realButton], [
    makeText('Fallback text', fallbackButton),
    makeText('Real shadow text', realButton),
  ]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, false);
  assert.equal(snapshot.elements.length, 1);
  assert.equal(snapshot.elements[0].name, 'Real shadow action');
  assert.match(snapshot.visibleText, /Real shadow text/);
  assert.doesNotMatch(snapshot.visibleText, /Fallback text/);
});

test('shadow host on the root element contributes controls and text', () => {
  const doc = makeDoc();
  const shadowRoot = makeShadowRoot(doc.documentElement);
  doc.documentElement.shadowRoot = shadowRoot;
  const button = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Root shadow action', rootNode: shadowRoot,
  });
  register(doc, doc.documentElement, [], [makeText('Root light text', doc.documentElement)]);
  register(doc, shadowRoot, [button], [makeText('Root shadow text', button)]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.truncated, false);
  assert.equal(snapshot.elements.length, 1);
  assert.deepEqual(snapshot.elements[0].shadow, { path: 's1', depth: 1 });
  assert.match(snapshot.visibleText, /Root light text/);
  assert.match(snapshot.visibleText, /Root shadow text/);
});

test('aria-hidden host hides shadow controls and shadow text', () => {
  const doc = makeDoc();
  const host = makeElement(doc, 'DIV', { 'aria-hidden': 'true' });
  const shadowRoot = makeShadowRoot(host);
  host.shadowRoot = shadowRoot;
  const button = makeElement(doc, 'BUTTON', {}, {
    textContent: 'Hidden shadow action', rootNode: shadowRoot,
  });
  register(doc, doc.documentElement, [host]);
  register(doc, shadowRoot, [button], [makeText('Hidden shadow text', button)]);

  const snapshot = withPage(doc, () => buildPageSnapshot());
  assert.equal(snapshot.elements.length, 0);
  assert.doesNotMatch(snapshot.visibleText, /Hidden shadow text/);
  assert.deepEqual(snapshot.shadow, { total: 1, open: 1, skippedDepth: 0, truncated: false });
});
