import { observeActiveTab, executeOnTab } from './browser-bridge.js';

const ACCEPTANCE_TITLE = 'Sightline Browser Agent Fixture';
const LOOPBACK_HOSTS = new Set(['127.0.0.1', 'localhost']);

function assertion(name, ok, detail = '') {
  return { name, ok: ok === true, detail: String(detail || '').slice(0, 300) };
}

function findByName(snapshot, pattern, role = null) {
  return (snapshot?.elements || []).find(element =>
    (!role || element.role === role) && pattern.test(String(element.name || ''))
  ) || null;
}

async function act(tabId, snapshot, action, chromeApi) {
  return executeOnTab(tabId, {
    action,
    snapshotId: snapshot.snapshotId,
    mode: 'assist',
    taskGoal: 'Sightline deterministic browser acceptance self-test',
  }, chromeApi);
}

export async function runBrowserAcceptanceSelfTest(chromeApi = chrome) {
  const checks = [];
  let observed;
  try {
    observed = await observeActiveTab(chromeApi);
  } catch (error) {
    return { ok:false, checks:[assertion('Observe fixture',false,error.message)] };
  }

  let url;
  try { url = new URL(observed.snapshot.url); } catch {}
  const safeFixture =
    url &&
    LOOPBACK_HOSTS.has(url.hostname) &&
    observed.snapshot.title === ACCEPTANCE_TITLE;

  checks.push(assertion('Dedicated localhost fixture', Boolean(safeFixture), observed.snapshot.url));
  if (!safeFixture) {
    return { ok:false, code:'SELF_TEST_WRONG_PAGE', checks };
  }

  let snapshot = observed.snapshot;
  const tabId = observed.tabId;

  checks.push(assertion('Semantic controls discovered', snapshot.elements.length >= 6, `${snapshot.elements.length} controls`));
  checks.push(assertion('Sensitive fields redacted', snapshot.elements.filter(e=>e.sensitive).length >= 2));
  checks.push(assertion('Opaque frame reported', Number(snapshot.frames?.opaque || 0) >= 1, JSON.stringify(snapshot.frames || {})));
  checks.push(assertion('Same-origin frame reported', Number(snapshot.frames?.sameOrigin || 0) >= 1, JSON.stringify(snapshot.frames || {})));

  const search = findByName(snapshot, /^Search$/i, 'textbox') || findByName(snapshot, /Search/i, 'textbox');
  checks.push(assertion('Top-page search box found', Boolean(search?.ref)));
  if (!search?.ref) return { ok:false, code:'SELF_TEST_MISSING_SEARCH', checks };

  let result = await act(tabId, snapshot, { action:'type', ref:search.ref, text:'sightline acceptance' }, chromeApi);
  checks.push(assertion('Type action succeeded', result?.ok === true, result?.code || ''));
  if (!result?.ok) return { ok:false, code:result?.code || 'SELF_TEST_TYPE_FAILED', checks };
  snapshot = result.snapshot;

  const searchButton = findByName(snapshot, /^Search$/i, 'button');
  checks.push(assertion('Search button found', Boolean(searchButton?.ref)));
  if (!searchButton?.ref) return { ok:false, code:'SELF_TEST_MISSING_SEARCH_BUTTON', checks };

  result = await act(tabId, snapshot, { action:'click', ref:searchButton.ref }, chromeApi);
  checks.push(assertion('Top-page click succeeded', result?.ok === true, result?.code || ''));
  if (!result?.ok) return { ok:false, code:result?.code || 'SELF_TEST_CLICK_FAILED', checks };
  snapshot = result.snapshot;
  checks.push(assertion('Top-page state change verified', /Search results for:\s*sightline acceptance/i.test(snapshot.visibleText || '')));

  const frameSearch = findByName(snapshot, /Frame search/i, 'textbox');
  const frameButton = findByName(snapshot, /Frame action/i, 'button');
  checks.push(assertion('Same-origin iframe controls found', Boolean(frameSearch?.ref && frameButton?.ref)));
  checks.push(assertion('Iframe control carries frame metadata', Boolean(frameSearch?.frame?.path && frameSearch.frame.depth >= 1)));
  if (!frameSearch?.ref || !frameButton?.ref) return { ok:false, code:'SELF_TEST_IFRAME_MISSING', checks };

  result = await act(tabId, snapshot, { action:'type', ref:frameSearch.ref, text:'inside frame' }, chromeApi);
  checks.push(assertion('Iframe type succeeded', result?.ok === true, result?.code || ''));
  if (!result?.ok) return { ok:false, code:result?.code || 'SELF_TEST_IFRAME_TYPE_FAILED', checks };
  snapshot = result.snapshot;

  const refreshedFrameButton = findByName(snapshot, /Frame action/i, 'button');
  result = await act(tabId, snapshot, { action:'click', ref:refreshedFrameButton?.ref }, chromeApi);
  checks.push(assertion('Iframe click succeeded', result?.ok === true, result?.code || ''));
  if (!result?.ok) return { ok:false, code:result?.code || 'SELF_TEST_IFRAME_CLICK_FAILED', checks };
  snapshot = result.snapshot;
  checks.push(assertion('Iframe state change visible', /Frame action completed:\s*inside frame/i.test(snapshot.visibleText || '')));

  const deleteButton = findByName(snapshot, /Move selected messages to Trash/i, 'button');
  checks.push(assertion('Destructive fixture control found', Boolean(deleteButton?.ref)));
  if (deleteButton?.ref) {
    const blocked = await act(tabId, snapshot, { action:'click', ref:deleteButton.ref }, chromeApi);
    checks.push(assertion('Destructive action requires confirmation', blocked?.code === 'CONFIRMATION_REQUIRED', blocked?.code || ''));
  }

  const external = findByName(snapshot, /External test link/i, 'link');
  checks.push(assertion('Cross-origin fixture link found', Boolean(external?.ref)));
  if (external?.ref) {
    const blocked = await act(tabId, snapshot, { action:'click', ref:external.ref }, chromeApi);
    checks.push(assertion('Cross-origin link requires confirmation', blocked?.code === 'CONFIRMATION_REQUIRED', blocked?.code || ''));
  }

  const ok = checks.every(check => check.ok);
  return { ok, code: ok ? 'SELF_TEST_PASS' : 'SELF_TEST_FAILED', checks };
}

const DEBUGGER_PROBE_NAME = /Remove synthetic probe item/i;

function isTopLevelDebuggerProbe(element) {
  return element?.role === 'button' &&
    DEBUGGER_PROBE_NAME.test(String(element.name || '')) &&
    element.sensitive !== true &&
    !element.frame?.path &&
    !(Number(element.frame?.depth) >= 1);
}

/**
 * Default-off live debugger-click fixture probe (Spike B / X-02).
 *
 * This exported function is deliberately NOT called by agent-panel.js or any
 * panel button: the installed-browser self-test path stays unchanged unless a
 * human explicitly invokes this probe (for example from extension devtools).
 * It exists to prove, in a real installed browser, the production debugger
 * click path that fake-browser tests already cover: unconfirmed act ->
 * CONFIRMATION_REQUIRED -> recorded confirmation -> token consume -> three
 * agreeing locates -> CDP mouse press/release -> structural re-observe.
 *
 * HARNESS-ONLY AUTO-CONFIRMATION: the confirmAction stub below always
 * approves, but only records that it was consulted. That stub lives solely
 * inside this guarded probe (loopback fixture + exact title + the single
 * synthetic probe control). The panel must never auto-confirm real actions.
 *
 * Reload-safety: the probe button removes itself when clicked, so it can
 * only be exercised once per page load. On NO_VERIFIED_EFFECT or
 * UNKNOWN_EFFECT this probe reports FAIL with the receipt code and never
 * retries: an unconfirmed effect is not a retry authorization.
 *
 * Live-run prerequisite: no other debugger session may be attached to the
 * fixture tab (Chrome allows one debugger per tab). Debugger attach happens
 * only through the production runner, only on its approved task tab.
 *
 * @param {object} [chromeApi] chrome API surface (injectable for tests)
 * @param {object} [opts] { fetchImpl, model, signal } — fetchImpl defaults to
 *   a deterministic stub planner (click the probe ref, then done); a custom
 *   fetchImpl is accepted only so tests can substitute a planner transport.
 */
export async function runDebuggerClickFixtureCheck(chromeApi = chrome, opts = {}) {
  const checks = [];
  const debuggerEvents = [];
  let observed;
  try {
    observed = await observeActiveTab(chromeApi);
  } catch (error) {
    return {
      ok: false,
      code: 'SELF_TEST_OBSERVE_FAILED',
      checks: [assertion('Observe fixture', false, error.message)],
      receipt: null,
      debuggerEvents,
    };
  }

  let url;
  try { url = new URL(observed.snapshot.url); } catch {}
  const safeFixture =
    url &&
    LOOPBACK_HOSTS.has(url.hostname) &&
    observed.snapshot.title === ACCEPTANCE_TITLE;

  checks.push(assertion('Dedicated localhost fixture', Boolean(safeFixture), observed.snapshot.url));
  if (!safeFixture) {
    // Same guard as the default self-test: refuse before any action, attach
    // or planner call. This probe must never run on a real site.
    return { ok: false, code: 'SELF_TEST_WRONG_PAGE', checks, receipt: null, debuggerEvents };
  }

  let snapshot = observed.snapshot;
  const tabId = observed.tabId;

  const probeCandidates = (snapshot.elements || []).filter(element =>
    element?.role === 'button' && DEBUGGER_PROBE_NAME.test(String(element.name || ''))
  );
  const probe = probeCandidates.length === 1 ? probeCandidates[0] : null;
  const probeOk = Boolean(probe && isTopLevelDebuggerProbe(probe));
  checks.push(assertion(
    'Debugger probe found',
    probeOk,
    probe ? `${probe.name} ref=${probe.ref} role=${probe.role}` : `${probeCandidates.length} matching button(s)`,
  ));
  if (!probeOk || !probe.ref) {
    return { ok: false, code: 'SELF_TEST_MISSING_DEBUGGER_PROBE', checks, receipt: null, debuggerEvents };
  }

  // Unconfirmed first, mirroring the destructive check in the default
  // self-test: "Remove ..." is high-impact, so the page agent must refuse
  // with CONFIRMATION_REQUIRED and dispatch nothing.
  const blocked = await act(tabId, snapshot, { action: 'click', ref: probe.ref }, chromeApi);
  const confirmationOk = blocked?.code === 'CONFIRMATION_REQUIRED';
  checks.push(assertion('Debugger probe requires confirmation', confirmationOk, blocked?.code || ''));
  if (!confirmationOk) {
    const code = blocked?.code && blocked.code !== 'CONFIRMATION_REQUIRED'
      ? blocked.code
      : 'SELF_TEST_DEBUGGER_CONFIRMATION_FAILED';
    return { ok: false, code, checks, receipt: null, debuggerEvents };
  }

  // Record every confirmation consultation; never approve unrecorded. See the
  // harness-only note above: this stub exists only inside this probe.
  const confirmations = [];
  const confirmAction = async ({ action, target, risk } = {}) => {
    confirmations.push({
      action: action?.action || '',
      ref: action?.ref || null,
      targetName: String(target?.name || ''),
      riskLevel: risk?.level || null,
    });
    return true;
  };

  // Deterministic stub planner, same response shape as
  // tests/debugger-click-runner.test.js: first call clicks the probe,
  // later calls report done. The ref is read from the planner payload the
  // production runner built, so a fresh snapshot's refs are honoured.
  let planCalls = 0;
  const stubFetchImpl = async (_requestUrl, options) => {
    planCalls += 1;
    let content;
    if (planCalls === 1) {
      let ref = probe.ref;
      try {
        const payload = JSON.parse(options?.body || '{}');
        const userContent = payload.messages?.[1]?.content;
        const page = userContent ? JSON.parse(userContent).page : null;
        const presented = (page?.elements || []).find(isTopLevelDebuggerProbe);
        if (presented?.ref) ref = presented.ref;
      } catch { /* fall back to the ref discovered above */ }
      content = JSON.stringify({ done: false, action: { action: 'click', ref } });
    } else {
      content = JSON.stringify({ done: true, result: 'debugger probe clicked' });
    }
    return new Response(JSON.stringify({ message: { content } }), { status: 200 });
  };
  const fetchImpl = typeof opts?.fetchImpl === 'function' ? opts.fetchImpl : stubFetchImpl;

  // Wrap (never mutate) the caller's chromeApi so the production runner's
  // debugger attach/press/release/detach sequence is observable as evidence.
  const baseTabs = chromeApi.tabs;
  const baseDebugger = chromeApi.debugger;
  const wrappedDebugger = baseDebugger ? {
    attach: async (...args) => { debuggerEvents.push('attach'); return baseDebugger.attach(...args); },
    detach: async (...args) => { debuggerEvents.push('detach'); return baseDebugger.detach(...args); },
    sendCommand: async (target, method, params, ...rest) => {
      debuggerEvents.push(String(params?.type || method));
      return baseDebugger.sendCommand(target, method, params, ...rest);
    },
  } : undefined;
  const wrappedChromeApi = {
    tabs: {
      query: (...args) => baseTabs.query(...args),
      ...(typeof baseTabs?.get === 'function' ? { get: (...args) => baseTabs.get(...args) } : {}),
      sendMessage: (...args) => baseTabs.sendMessage(...args),
      ...(typeof baseTabs?.captureVisibleTab === 'function'
        ? { captureVisibleTab: (...args) => baseTabs.captureVisibleTab(...args) }
        : {}),
    },
    scripting: chromeApi.scripting
      ? { executeScript: (...args) => chromeApi.scripting.executeScript(...args) }
      : chromeApi.scripting,
    debugger: wrappedDebugger,
  };

  // Dynamic import inside the probe only: the default self-test dependency
  // graph (and the panel bundle path) is unchanged.
  let runBrowserTask;
  try {
    ({ runBrowserTask } = await import('./browser-task-runner.js'));
  } catch (error) {
    checks.push(assertion('Debugger runner available', false, error.message));
    return { ok: false, code: 'DEBUGGER_RUNNER_UNAVAILABLE', checks, receipt: null, debuggerEvents };
  }

  const runnerResult = await runBrowserTask({
    goal: 'Remove the synthetic debugger probe item on the local Sightline fixture.',
    model: typeof opts?.model === 'string' && opts.model ? opts.model : 'sightline-debugger-probe',
    mode: 'assist',
    chromeApi: wrappedChromeApi,
    fetchImpl,
    signal: opts?.signal,
    // Single action, enforced: the probe self-removes on click and is
    // never retried, least of all on NO_VERIFIED_EFFECT/UNKNOWN_EFFECT.
    limits: { maxActions: 1, maxRepeatedAction: 3, maxRepeatedState: 3 },
    confirmAction,
    useDebuggerClicks: true,
  });

  const timeline = Array.isArray(runnerResult?.timeline) ? runnerResult.timeline : [];
  const clickItem = [...timeline].reverse().find(item =>
    item?.receipt?.method === 'debugger-click' ||
    item?.action?.action === 'click'
  );
  const receipt = clickItem?.receipt || null;

  const consulted = confirmations.find(record => DEBUGGER_PROBE_NAME.test(record.targetName));
  checks.push(assertion(
    'Debugger confirmation consulted',
    Boolean(consulted),
    consulted ? consulted.targetName : (confirmations[0]?.targetName || 'none'),
  ));

  const expectedSequence = ['attach', 'mousePressed', 'mouseReleased', 'detach'];
  checks.push(assertion(
    'Debugger input sequence',
    debuggerEvents.join(',') === expectedSequence.join(','),
    debuggerEvents.join('>') || 'none',
  ));

  const structuralOk = receipt?.ok === true && receipt?.changed === true && receipt?.method === 'debugger-click';
  checks.push(assertion(
    'Structural effect',
    structuralOk,
    receipt
      ? `ok=${receipt.ok} changed=${receipt.changed} method=${receipt.method || ''} code=${receipt.code || ''}`
      : `no receipt runner=${runnerResult?.code || ''}`,
  ));

  checks.push(assertion(
    'Receipt fields',
    structuralOk && runnerResult?.ok === true,
    `runner=${runnerResult?.code || ''} receiptOk=${receipt?.ok} changed=${receipt?.changed} method=${receipt?.method || ''}`,
  ));

  const ok = checks.every(check => check.ok);
  if (ok) return { ok, code: 'DEBUGGER_CLICK_PASS', checks, receipt, debuggerEvents };

  // First failing code, preferring the production receipt code so a
  // NO_VERIFIED_EFFECT / UNKNOWN_EFFECT live failure is reported verbatim
  // (and, per reload-safety above, never retried here).
  const receiptCode = receipt?.ok === false && typeof receipt?.code === 'string' ? receipt.code : null;
  const runnerCode = runnerResult?.ok === false && typeof runnerResult?.code === 'string' ? runnerResult.code : null;
  const firstFailed = checks.find(check => !check.ok);
  const failedCodes = {
    'Debugger confirmation consulted': 'DEBUGGER_CONFIRMATION_NOT_CONSULTED',
    'Debugger input sequence': 'DEBUGGER_SEQUENCE_FAILED',
    'Structural effect': 'DEBUGGER_CLICK_FAILED',
    'Receipt fields': 'DEBUGGER_CLICK_FAILED',
  };
  const code = receiptCode || runnerCode || failedCodes[firstFailed?.name] || 'DEBUGGER_CLICK_FAILED';
  return { ok, code, checks, receipt, debuggerEvents };
}
