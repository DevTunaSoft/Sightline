import {
  PAGE_OBSERVER_LIMITS,
  cleanPageText,
  inferElementRole,
  isSensitiveField,
  boundSnapshot,
  createBoundedTextCollector,
  safeOrigin,
  mayUseValueAsAccessibleName,
  normalizeObservationLimits,
  incompleteFrameInventory,
  incompleteShadowInventory,
} from './page-observer-core.js';

const INTERACTIVE_SELECTOR = [
  'a[href]', 'button', 'input', 'select', 'textarea',
  '[role="button"]', '[role="link"]', '[role="checkbox"]', '[role="radio"]',
  '[role="textbox"]', '[role="combobox"]', '[role="menuitem"]', '[tabindex]',
].join(',');

// aria-hidden subtrees are excluded from the accessible observation (as from
// page text), but the ancestor check must stay bounded: inspect at most this
// many elements (self + ancestors) per candidate and fail closed instead of
// walking an arbitrarily deep DOM. Candidates are already limited by the
// lazy TreeWalker node budgets, so total ancestor work stays bounded too.
const MAX_ARIA_HIDDEN_ANCESTORS_CHECKED = 128;

function isAriaHiddenElement(element) {
  if (!element || (typeof element !== 'object' && typeof element !== 'function')) return false;
  if (element.ariaHidden === true || element.ariaHidden === 'true') return true;
  if (typeof element.getAttribute !== 'function') return false;
  const value = element.getAttribute('aria-hidden');
  return typeof value === 'string' && value.trim().toLowerCase() === 'true';
}

// Returns 'hidden', 'clear', or 'incomplete' when the bounded check cannot be
// completed. The primary path walks parentElement/parentNode pointers; real
// Elements always expose those. closest() is only a fallback for element-like
// objects exposing no parent pointers to walk, never to bypass the depth cap
// on a real ancestor chain.
function ariaHiddenState(element) {
  if (!element || (typeof element !== 'object' && typeof element !== 'function'))
    return 'clear';
  let current = element;
  let parentInfoMissing = false;
  for (let checked = 0; current; checked += 1) {
    if (checked >= MAX_ARIA_HIDDEN_ANCESTORS_CHECKED) return 'incomplete';
    let hidden;
    try { hidden = isAriaHiddenElement(current); } catch { return 'incomplete'; }
    if (hidden) return 'hidden';
    let parent = null;
    try {
      const hasParentElement = 'parentElement' in current;
      const hasParentNode = 'parentNode' in current;
      if (!hasParentElement && !hasParentNode) parentInfoMissing = true;
      parent = hasParentElement ? current.parentElement : null;
      if (!parent && hasParentNode) {
        const parentNode = current.parentNode;
        parent = parentNode && (parentNode.nodeType === 1 || parentNode.nodeType === undefined)
          ? parentNode : null;
      }
    } catch { return 'incomplete'; }
    if (!parent) {
      // parentElement chains stop at a shadow root. Cross the host boundary
      // explicitly (still under the same checked cap) so aria-hidden on a
      // host or a light-DOM ancestor hides shadow controls too.
      try {
        const rootNode = typeof current?.getRootNode === 'function'
          ? current.getRootNode() : null;
        const host = rootNode?.host;
        if (host && host !== current &&
            (typeof host === 'object' || typeof host === 'function')) parent = host;
      } catch { return 'incomplete'; }
    }
    current = parent && (typeof parent === 'object' || typeof parent === 'function') ? parent : null;
  }
  if (parentInfoMissing) {
    try {
      if (typeof element.closest === 'function')
        return element.closest('[aria-hidden="true"]') ? 'hidden' : 'clear';
    } catch { return 'incomplete'; }
  }
  return 'clear';
}

export function isVisible(element) {
  if (!element || element.nodeType !== 1) return false;
  // aria-hidden on the element or an ancestor is not an observable/actionable
  // control; an ancestor check that cannot complete in bounds also fails closed.
  if (ariaHiddenState(element) !== 'clear') return false;
  const view = element.ownerDocument?.defaultView;
  const style = view?.getComputedStyle?.(element);
  if (style) {
    if (style.display === 'none' || style.visibility === 'hidden') return false;
    // Empty or unavailable opacity is not zero. Never hide otherwise visible elements.
    const opacity = String(style.opacity ?? '').trim();
    if (opacity !== '' && Number(opacity) === 0) return false;
  }
  const rect = element.getBoundingClientRect?.();
  return Boolean(rect && rect.width > 0 && rect.height > 0);
}

const SKIPPED_TEXT_TAGS = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE']);
const INTERACTIVE_TAGS = new Set([
  'A', 'BUTTON', 'INPUT', 'SELECT', 'TEXTAREA',
  'a', 'button', 'input', 'select', 'textarea',
]);

// Sentinel for a segment whose next node has not been fetched yet. A shadow
// segment starts unfetched (its fragment root is not a visited element);
// the light segment starts with the documentElement as its pending node,
// preserving the historical root-first counting exactly.
const SEGMENT_FETCH = {};

function normalizeMaxShadowDepth(value) {
  let requested = value;
  if (value && typeof value === 'object') requested = value.maxShadowDepth;
  if (!Number.isFinite(requested)) return PAGE_OBSERVER_LIMITS.maxShadowDepth;
  return Math.max(0, Math.min(PAGE_OBSERVER_LIMITS.maxShadowDepth, Math.floor(requested)));
}

function emptyShadowInventory(truncated = false) {
  return { total: 0, open: 0, skippedDepth: 0, truncated };
}

// True when element or a same-tree ancestor is hidden / aria-hidden. This
// deliberately does NOT cross a shadow boundary: parentElement and closest()
// stop at the shadow root, so host-chain ancestry is carried separately by
// the segment that owns the text. Fail closed (hidden) on any throw or on
// exhausting the bounded ancestor walk.
function isTextHiddenWithinSegment(element) {
  if (!element || (typeof element !== 'object' && typeof element !== 'function')) return false;
  try {
    if (typeof element.closest === 'function')
      return Boolean(element.closest('[hidden],[aria-hidden="true"]'));
  } catch { return true; }
  let current = element;
  for (let checked = 0; current && checked < MAX_ARIA_HIDDEN_ANCESTORS_CHECKED; checked += 1) {
    try {
      if (typeof current.hasAttribute === 'function' && current.hasAttribute('hidden')) return true;
      const aria = typeof current.getAttribute === 'function'
        ? current.getAttribute('aria-hidden') : null;
      if (typeof aria === 'string' && aria.trim().toLowerCase() === 'true') return true;
    } catch { return true; }
    current = current.parentElement &&
      (typeof current.parentElement === 'object' || typeof current.parentElement === 'function')
      ? current.parentElement : null;
  }
  return Boolean(current);
}

function appendBoundedPageText(root, collector, maxVisited, shadowOptions) {
  if (!root) return { visited: 0, truncated: false, shadow: emptyShadowInventory() };
  if (collector.full || collector.exhausted)
    return { visited: 0, truncated: true, shadow: emptyShadowInventory() };
  const doc = root.ownerDocument || document;
  const nodeFilter = doc.defaultView?.NodeFilter || globalThis.NodeFilter;
  if (!doc.createTreeWalker || !nodeFilter)
    return { visited: 0, truncated: true, shadow: emptyShadowInventory(true) };
  const maxShadowDepth = normalizeMaxShadowDepth(shadowOptions);
  const textBudget = Number.isFinite(maxVisited)
    ? Math.max(0, Math.floor(maxVisited)) : PAGE_OBSERVER_LIMITS.maxTextNodesVisited;
  const shadowInv = emptyShadowInventory();
  let visited = 0;
  let textLimitReached = false;
  let truncated = false;
  // BFS over segment roots: light tree first, then each discovered shadow
  // tree in encounter order, then nested shadows behind them. Text of a
  // segment is collected before its hosts are discovered, so the historical
  // light-tree text priority and budget counting are preserved; every node
  // either walker returns is charged to the same maxTextNodesVisited budget.
  const queue = [{ root, depth: 0, path: '', ancestryHidden: false, childCount: 0 }];
  // Probe one candidate element for an open shadow root, charging the node
  // to the shared text budget and queueing its segment (BFS) when allowed.
  const probeHost = (segment, hostNode) => {
    visited += 1;
    let shadowRoot = null;
    let threw = false;
    try { shadowRoot = hostNode.shadowRoot; } catch { threw = true; }
    if (threw) {
      segment.childCount += 1;
      shadowInv.total += 1;
      shadowInv.truncated = true;
      truncated = true;
    } else if (shadowRoot) {
      segment.childCount += 1;
      shadowInv.total += 1;
      if (segment.depth >= maxShadowDepth) {
        shadowInv.skippedDepth += 1;
        shadowInv.truncated = true;
        truncated = true;
      } else {
        shadowInv.open += 1;
        queue.push({
          root: shadowRoot,
          depth: segment.depth + 1,
          path: segment.path ? `${segment.path}/s${segment.childCount}` : `s${segment.childCount}`,
          // parent.closest() cannot cross the host boundary, so carry the
          // host's own within-segment hidden state into the child segment.
          ancestryHidden: segment.ancestryHidden || isTextHiddenWithinSegment(hostNode),
          childCount: 0,
        });
      }
    }
  };
  for (let queueIndex = 0; queueIndex < queue.length; queueIndex += 1) {
    const segment = queue[queueIndex];
    if (collector.full || collector.exhausted || visited >= textBudget) {
      truncated = true;
      break;
    }
    // --- Text phase for this segment ---
    let node = null;
    let textWalker = null;
    let walkerFailed = false;
    try {
      textWalker = doc.createTreeWalker(segment.root, nodeFilter.SHOW_TEXT);
      node = textWalker.nextNode();
    } catch {
      walkerFailed = true;
      truncated = true;
      if (segment.depth > 0) shadowInv.truncated = true;
    }
    while (!walkerFailed && node && !collector.full && !collector.exhausted && visited < textBudget) {
      visited += 1;
      const parent = node.parentElement;
      const hidden = segment.ancestryHidden ||
        (parent ? isTextHiddenWithinSegment(parent) : false);
      if (parent && !SKIPPED_TEXT_TAGS.has(parent.tagName) && !hidden) {
        let rects = null;
        try {
          rects = typeof parent.getClientRects === 'function' ? parent.getClientRects() : null;
        } catch { rects = []; }
        if ((!rects || rects.length > 0) && !collector.push(node.nodeValue))
          textLimitReached = true;
      }
      try { node = textWalker.nextNode(); }
      catch { walkerFailed = true; node = null; truncated = true; break; }
    }
    if (walkerFailed) truncated = true;
    if (node) truncated = true;
    if (textLimitReached) truncated = true;
    if (walkerFailed || node || collector.full || collector.exhausted) {
      if (queueIndex + 1 < queue.length) truncated = true;
      continue;
    }
    // --- Host discovery phase for this segment (charged to same budget) ---
    // Closed roots (shadowRoot === null) are indistinguishable from no
    // shadow tree, so they are neither counted nor truncation: this is the
    // accepted open-only limitation, mirroring cross-origin frame contents.
    let hostNode = null;
    let hostWalker = null;
    let hostFailed = false;
    // A TreeWalker rooted at an element does not yield that element, so
    // probe an element segment root explicitly (e.g. a host on <body>,
    // which is the light text root). Fragment roots need no probe. Charge
    // it like every other discovery node.
    const rootIsElement = segment.root && segment.root.nodeType === 1;
    let rootProbed = false;
    if (rootIsElement && visited < textBudget) {
      probeHost(segment, segment.root);
      rootProbed = true;
    }
    try {
      hostWalker = doc.createTreeWalker(segment.root, nodeFilter.SHOW_ELEMENT);
      hostNode = hostWalker.nextNode();
    } catch {
      hostFailed = true;
      truncated = true;
      shadowInv.truncated = true;
    }
    while (!hostFailed && hostNode && visited < textBudget) {
      if (!(rootProbed && hostNode === segment.root)) probeHost(segment, hostNode);
      try { hostNode = hostWalker.nextNode(); }
      catch {
        hostFailed = true;
        truncated = true;
        shadowInv.truncated = true;
        hostNode = null;
        break;
      }
    }
    if (hostNode) truncated = true;
    if (rootIsElement && !rootProbed && !hostFailed) truncated = true;
  }
  if (shadowInv.skippedDepth > 0 || shadowInv.truncated) truncated = true;
  // A full text budget, unvisited nodes, queued-but-unread segments, or a
  // skipped/throwing shadow root all mean incomplete page context. The
  // collector itself still enforces the 65,536-char scan / 8,000-char caps.
  return { visited, truncated: truncated || textLimitReached, shadow: shadowInv };
}

// Shared bounded walker: neither frame discovery nor interactive discovery
// materializes a potentially huge querySelectorAll result collection.
//
// Segment-stack walker (open shadow roots only): a stack of per-tree
// SHOW_ELEMENT TreeWalkers traversed in DFS composed order. One shared
// visited counter is the caller's budget for the whole composed tree.
// Segment 0 is the light tree and preserves the historical root semantics:
// documentElement is visited first (not via nextNode()), then nextNode().
// After a node is visited, an open shadowRoot pushes a new segment rooted
// at the ShadowRoot fragment (starting at nextNode(); the fragment itself
// is never counted). The parent segment resumes only after the shadow
// segment is exhausted, so shadow content precedes the host's later light
// siblings. Slot-assigned light nodes are visited once, by the light
// segment; slot fallback children live in the shadow tree and are visited
// by the shadow walker, but callers filter them by zero rects
// (isVisible / getClientRects) -- their budget is still consumed, which is
// accepted bounded degradation and surfaces as truncation if it starves
// the budget. visit(node, shadowCtx) receives {path, depth} for the node's
// segment ('s1', 's1/s2', ... at depth >= 1; '' at depth 0).
function walkDocumentElements(doc, budget, visit, shadowOptions) {
  const root = doc?.documentElement;
  const nodeFilter = doc?.defaultView?.NodeFilter || globalThis.NodeFilter;
  if (!root || !nodeFilter || typeof doc.createTreeWalker !== 'function')
    return { visited: 0, truncated: true, shadow: emptyShadowInventory(true) };
  const maxShadowDepth = normalizeMaxShadowDepth(shadowOptions);
  const shadowInv = emptyShadowInventory();
  let lightWalker = null;
  try {
    lightWalker = doc.createTreeWalker(root, nodeFilter.SHOW_ELEMENT);
  } catch {
    return { visited: 0, truncated: true, shadow: emptyShadowInventory(true) };
  }
  const stack = [{
    walker: lightWalker, pending: root,
    ctx: { path: '', depth: 0 }, childCount: 0,
  }];
  let visited = 0;
  let shadowIncomplete = false;
  while (stack.length && visited < budget) {
    const segment = stack[stack.length - 1];
    if (segment.pending === SEGMENT_FETCH) {
      let fetched = null;
      try { fetched = segment.walker.nextNode(); }
      catch {
        stack.pop();
        shadowIncomplete = true;
        if (segment.ctx.depth > 0) shadowInv.truncated = true;
        continue;
      }
      if (fetched === null || fetched === undefined) { stack.pop(); continue; }
      segment.pending = fetched;
    }
    const node = segment.pending;
    segment.pending = SEGMENT_FETCH;
    visited += 1;
    if (visit(node, segment.ctx) === false) {
      if (segment.ctx.depth > 0) shadowInv.truncated = true;
      return { visited, truncated: true, shadow: shadowInv };
    }
    // Probe for an open shadow root. A throwing getter is truncated
    // coverage, never a crash. A null/undefined shadowRoot is closed or
    // absent and indistinguishable, so it is neither counted nor truncated
    // (accepted open-only limitation; see incompleteShadowInventory).
    let shadowRoot = null;
    let threw = false;
    try { shadowRoot = node.shadowRoot; } catch { threw = true; }
    if (threw) {
      segment.childCount += 1;
      shadowInv.total += 1;
      shadowInv.truncated = true;
      shadowIncomplete = true;
      continue;
    }
    if (!shadowRoot) continue;
    segment.childCount += 1;
    shadowInv.total += 1;
    const childDepth = segment.ctx.depth + 1;
    if (segment.ctx.depth >= maxShadowDepth) {
      shadowInv.skippedDepth += 1;
      shadowInv.truncated = true;
      shadowIncomplete = true;
      continue;
    }
    const childPath = segment.ctx.path
      ? `${segment.ctx.path}/s${segment.childCount}` : `s${segment.childCount}`;
    let childWalker = null;
    try {
      childWalker = doc.createTreeWalker(shadowRoot, nodeFilter.SHOW_ELEMENT);
      if (!childWalker || typeof childWalker.nextNode !== 'function') childWalker = null;
    } catch { childWalker = null; }
    if (!childWalker) {
      shadowInv.truncated = true;
      shadowIncomplete = true;
      continue;
    }
    shadowInv.open += 1;
    stack.push({
      walker: childWalker, pending: SEGMENT_FETCH,
      ctx: { path: childPath, depth: childDepth }, childCount: 0,
    });
  }
  if (!stack.length)
    return { visited, truncated: shadowIncomplete || shadowInv.truncated, shadow: shadowInv };
  // Budget exhausted with segments still on the stack: peek (one nextNode
  // per segment, as the historical single walker peeked once) to learn
  // whether any composed node remains unvisited.
  let remainingInShadow = false;
  let remaining = false;
  while (stack.length) {
    const segment = stack[stack.length - 1];
    if (segment.pending !== SEGMENT_FETCH) {
      remaining = true;
      remainingInShadow = segment.ctx.depth > 0;
      break;
    }
    let fetched = null;
    try { fetched = segment.walker.nextNode(); }
    catch {
      remaining = true;
      remainingInShadow = segment.ctx.depth > 0;
      break;
    }
    if (fetched === null || fetched === undefined) { stack.pop(); continue; }
    segment.pending = fetched;
    remaining = true;
    remainingInShadow = segment.ctx.depth > 0;
    break;
  }
  if (remainingInShadow) shadowInv.truncated = true;
  if (shadowIncomplete) shadowInv.truncated = true;
  return {
    visited,
    truncated: remaining || shadowIncomplete || shadowInv.truncated,
    shadow: shadowInv,
  };
}

/** Lazy, bounded interactive scan; ordinary layout nodes skip CSS matching. */
export function visitInteractiveNodes(doc, selector, budget, visit, shadowOptions) {
  return walkDocumentElements(doc, budget, (node, shadowCtx) => {
    const possiblyInteractive = INTERACTIVE_TAGS.has(node.tagName) ||
      node.hasAttribute?.('role') || node.hasAttribute?.('tabindex');
    if (possiblyInteractive && node.matches?.(selector)) {
      const ariaState = ariaHiddenState(node);
      // Incomplete ancestor check: return false so the shared walker reports
      // truncation and the snapshot fails closed. Hidden: skip only this node.
      if (ariaState === 'incomplete') return false;
      if (ariaState === 'hidden') return true;
      return visit(node, shadowCtx);
    }
    return true;
  }, shadowOptions);
}

export function collectFrameContexts(
  rootDocument, maxFrames = 20, maxDepth = 3,
  maxVisitedNodes = PAGE_OBSERVER_LIMITS.maxFrameNodesVisited, shadowOptions) {
  const maxShadowDepth = normalizeMaxShadowDepth(shadowOptions);
  const contexts = [{
    doc: rootDocument, path: 'top', depth: 0,
    origin: safeOrigin(rootDocument.location?.href || location.href),
  }];
  const inventory = { total: 0, sameOrigin: 0, opaque: 0, skippedDepth: 0, skippedInvisible: 0, origins: [] };
  // Shadow inventory aggregated over exactly one frame-discovery walk per
  // document context. buildPageSnapshot reports this aggregate as
  // snapshot.shadow (beside frames) so totals are not double-counted by the
  // later text/interactive walks over the same trees.
  const shadow = emptyShadowInventory();
  const originSet = new Set();
  const frameLimit = Number.isFinite(maxFrames)
    ? Math.max(0, Math.min(20, Math.floor(maxFrames))) : 20;
  const depthLimit = Number.isFinite(maxDepth)
    ? Math.max(0, Math.min(3, Math.floor(maxDepth))) : 3;
  let inspected = 0;
  let remaining = Number.isFinite(maxVisitedNodes)
    ? Math.max(0, Math.min(PAGE_OBSERVER_LIMITS.maxFrameNodesVisited, Math.floor(maxVisitedNodes)))
    : PAGE_OBSERVER_LIMITS.maxFrameNodesVisited;

  for (let contextIndex = 0; contextIndex < contexts.length; contextIndex += 1) {
    const context = contexts[contextIndex];
    let frameIndex = 0;
    // The segment walker inherits iframes inside open shadow trees here;
    // their discovery nodes are charged to the same frame-node budget, and
    // budget starvation follows the existing truncated path below.
    const scan = walkDocumentElements(context.doc, remaining, node => {
      const tag = node.tagName;
      if (tag !== 'IFRAME' && tag !== 'FRAME' &&
          tag !== 'iframe' && tag !== 'frame') return true;
      if (inspected >= frameLimit) return false;
      inspected += 1;
      frameIndex += 1;
      inventory.total += 1;
      const origin = safeOrigin(
        node.getAttribute?.('src') || '', context.doc.location?.href || location.href);
      if (origin && origin !== 'null' && !originSet.has(origin) && originSet.size < 10) {
        originSet.add(origin);
        inventory.origins.push(origin);
      }

      let childDocument = null;
      try { childDocument = node.contentDocument || null; } catch {}
      if (!childDocument?.documentElement) {
        inventory.opaque += 1;
        return true;
      }
      inventory.sameOrigin += 1;
      // A skipped same-origin frame is unobserved coverage: depth skips and
      // invisibility skips alike mark the inventory incomplete (via
      // incompleteFrameInventory -> snapshot.truncated) so consequential
      // actions fail closed, while scanning of sibling frames continues.
      const depthExceeded = context.depth >= depthLimit;
      const frameVisible = isVisible(node);
      if (depthExceeded || !frameVisible) {
        if (depthExceeded) inventory.skippedDepth += 1;
        if (!frameVisible) inventory.skippedInvisible += 1;
        return true;
      }
      contexts.push({
        doc: childDocument,
        path: `${context.path}/f${frameIndex}`,
        depth: context.depth + 1,
        origin: safeOrigin(
          childDocument.location?.href || origin || '',
          context.doc.location?.href || location.href),
      });
      return true;
    }, { maxShadowDepth });
    remaining -= scan.visited;
    if (scan.shadow) {
      shadow.total += scan.shadow.total || 0;
      shadow.open += scan.shadow.open || 0;
      shadow.skippedDepth += scan.shadow.skippedDepth || 0;
      if (scan.shadow.truncated) shadow.truncated = true;
    }
    if (scan.truncated) {
      inventory.truncated = true;
      break;
    }
  }

  return { contexts, inventory, shadow };
}

// Accessible names are untrusted DOM data. Inspect at most 16 references and
// 2,048 attribute code units; do not allocate split/map/join arrays or concatenate
// arbitrarily long label text before normalizing it.
const MAX_LABEL_REFERENCES = 16;
const MAX_LABEL_ID_CHARS = 2048;
const MAX_LABEL_TEXT_SCAN = 4096;

function accessibleName(element, maxLength, allowValueLabel = false) {
  const doc = element.ownerDocument || document;
  const labelledBy = element.getAttribute('aria-labelledby');
  if (labelledBy) {
    const collector = createBoundedTextCollector(maxLength, MAX_LABEL_TEXT_SCAN);
    const ids = String(labelledBy);
    const matcher = /\S+/g;
    const boundedIds = ids.slice(0, MAX_LABEL_ID_CHARS);
    let matched;
    let count = 0;
    let incomplete = ids.length > MAX_LABEL_ID_CHARS;
    // IDREFs resolve in the element's own tree scope: a shadow-root scope
    // via getRootNode() when available, else the owner document. Bounds
    // here (16 refs / 2048 chars / 4096 scan) are unchanged.
    let rootNode = null;
    try {
      rootNode = typeof element.getRootNode === 'function' ? element.getRootNode() : null;
    } catch { rootNode = null; }
    while ((matched = matcher.exec(boundedIds)) !== null) {
      if (++count > MAX_LABEL_REFERENCES) { incomplete = true; break; }
      let label = null;
      try {
        label = rootNode && typeof rootNode.getElementById === 'function'
          ? rootNode.getElementById(matched[0])
          : doc.getElementById?.(matched[0]) ?? null;
      } catch { label = null; }
      if (label && !collector.push(label.textContent || '')) {
        incomplete = true;
        break;
      }
    }
    if (collector.value() || incomplete)
      return { text: collector.value(), incomplete };
  }
  const aria = element.getAttribute('aria-label');
  if (aria) return { text: cleanPageText(aria, maxLength),
    incomplete: aria.length > maxLength };
  const labels = element.labels;
  if (labels?.length) {
    const collector = createBoundedTextCollector(maxLength, MAX_LABEL_TEXT_SCAN);
    const count = Math.min(labels.length, MAX_LABEL_REFERENCES);
    let incomplete = labels.length > MAX_LABEL_REFERENCES;
    for (let index = 0; index < count; index += 1) {
      if (!collector.push(labels[index]?.textContent || '')) {
        incomplete = true;
        break;
      }
    }
    return { text: collector.value(), incomplete };
  }
  const placeholder = element.getAttribute('placeholder');
  if (placeholder) return { text: cleanPageText(placeholder, maxLength),
    incomplete: placeholder.length > maxLength };
  const title = element.getAttribute('title');
  if (title) return { text: cleanPageText(title, maxLength),
    incomplete: title.length > maxLength };
  const raw = element.innerText || element.textContent ||
    (allowValueLabel ? element.getAttribute('value') : '') || '';
  return { text: cleanPageText(raw, maxLength),
    incomplete: raw.length > maxLength };
}

function describeElement(element, index, limits, frameContext, labelStatus, shadowCtx) {
  const role = inferElementRole(element.tagName, element.getAttribute('role') || '', element.getAttribute('type') || '');
  const field = {
    type: element.getAttribute('type'),
    autocomplete: element.getAttribute('autocomplete'),
    name: element.getAttribute('name') || element.name,
    id: element.getAttribute('id') || element.id,
    ariaLabel: element.getAttribute('aria-label'),
    placeholder: element.getAttribute('placeholder'),
    tagName: element.tagName,
    role,
    isContentEditable: element.isContentEditable === true,
  };
  let sensitive = isSensitiveField(field);
  // Use the accessible name already collected for presentation to recognize
  // fields labelled through <label> or aria-labelledby, with no second DOM walk.
  const label = sensitive
    ? { text: '[REDACTED SENSITIVE FIELD]', incomplete: false }
    : accessibleName(element, limits.maxTextPerElement,
      mayUseValueAsAccessibleName(element.tagName, role, element.getAttribute('type') || ''));
  if (!sensitive && label.text) {
    field.ariaLabel = label.text;
    sensitive = isSensitiveField(field);
  }
  if (label.incomplete) labelStatus.incomplete = true;
  const rect = element.getBoundingClientRect();
  const state = {};
  if ('disabled' in element) state.disabled = Boolean(element.disabled);
  if ('checked' in element && ['checkbox', 'radio'].includes(role)) state.checked = Boolean(element.checked);
  if ('readOnly' in element && element.readOnly) state.readOnly = true;
  if (role === 'link' && element.href) {
    try { state.hrefOrigin = new URL(element.href, location.href).origin; } catch {}
  }
  if (!sensitive && ['textbox', 'combobox'].includes(role) && typeof element.value === 'string') state.valueLength = Math.min(4000, element.value.length);
  if (!sensitive && element.tagName?.toLowerCase() === 'select' && Number.isInteger(element.selectedIndex)) state.selectedIndex = element.selectedIndex;
  if (element.getAttribute('aria-expanded') !== null) state.expanded = element.getAttribute('aria-expanded') === 'true';
  const frame = frameContext?.depth > 0
    ? { path: frameContext.path, depth: frameContext.depth, origin: frameContext.origin || null }
    : undefined;
  // Mirror the frame convention: shadow identity is omitted at depth 0 and
  // frame.path stays frame-only (never concatenated with shadow segments).
  const shadow = shadowCtx && shadowCtx.depth > 0
    ? { path: shadowCtx.path, depth: shadowCtx.depth }
    : undefined;
  return {
    ref: `@e${index + 1}`,
    role,
    name: sensitive ? '[REDACTED SENSITIVE FIELD]' : label.text,
    sensitive,
    state,
    ...(frame ? { frame } : {}),
    ...(shadow ? { shadow } : {}),
    rect: {
      x: Math.round(rect.x), y: Math.round(rect.y),
      width: Math.round(rect.width), height: Math.round(rect.height),
    },
  };
}

export function buildPageSnapshot(options = {}) {
  const { registry = null, ...limitOverrides } = options;
  const limits = normalizeObservationLimits(limitOverrides);
  const elements = [];
  const registryEntries = [];
  const { contexts, inventory, shadow: frameShadow } = collectFrameContexts(
    document, 20, 3, limits.maxFrameNodesVisited, limits.maxShadowDepth);
  // snapshot.shadow totals come from the single frame-discovery traversal
  // per document (see collectFrameContexts); later text/interactive walks
  // only fold their incompleteness into shadow.truncated, never re-count.
  const shadow = {
    total: frameShadow?.total || 0,
    open: frameShadow?.open || 0,
    skippedDepth: frameShadow?.skippedDepth || 0,
    truncated: Boolean(frameShadow?.truncated),
  };
  const textCollector = createBoundedTextCollector(
    limits.maxVisibleTextChars, limits.maxTextCharsInspected);
  let truncated = false;
  let textVisitsRemaining = limits.maxTextNodesVisited;
  let domVisitsRemaining = limits.maxDomNodesVisited;
  const labelStatus = { incomplete: false };

  for (const frameContext of contexts) {
    const textScan = appendBoundedPageText(
      frameContext.doc.body, textCollector, textVisitsRemaining, limits.maxShadowDepth);
    textVisitsRemaining -= textScan.visited;
    if (textScan.truncated) truncated = true;
    if (incompleteShadowInventory(textScan.shadow)) shadow.truncated = true;

    const domScan = visitInteractiveNodes(
      frameContext.doc, INTERACTIVE_SELECTOR, domVisitsRemaining, (candidate, shadowCtx) => {
        if (!isVisible(candidate)) return true;
        if (elements.length >= limits.maxElements) return false;
        const description = describeElement(
          candidate, elements.length, limits, frameContext, labelStatus, shadowCtx);
        elements.push(description);
        registryEntries.push({ ref: description.ref, value: candidate });
        if (labelStatus.incomplete) { truncated = true; return false; }
        return true;
      }, limits.maxShadowDepth);
    domVisitsRemaining -= domScan.visited;
    if (domScan.truncated) truncated = true;
    if (incompleteShadowInventory(domScan.shadow)) shadow.truncated = true;
    if (truncated) break;
  }

  const snapshot = boundSnapshot({
    version: 1,
    url: location.href,
    title: cleanPageText(document.title, 300),
    visibleText: textCollector.value(),
    frames: inventory,
    shadow,
    viewport: { width: innerWidth, height: innerHeight },
    // Frame enumeration/depth budgets are part of observation coverage too.
    // An unobserved same-origin frame must not appear as a complete snapshot.
    // Open shadow roots beyond depth/budget are likewise never silent.
    truncated: truncated || incompleteFrameInventory(inventory) ||
      incompleteShadowInventory(shadow),
    elements,
  }, limits.maxSnapshotChars);
  if (registry?.replace) registry.replace(snapshot.snapshotId, registryEntries.slice(0, snapshot.elements.length));
  return snapshot;
}
