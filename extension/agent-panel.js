import { observeActiveTab, PAGE_AGENT_RETRY_GUIDANCE } from './browser-bridge.js';
import { runBrowserTask } from './browser-task-runner.js';
import { runBrowserAcceptanceSelfTest } from './browser-self-test.js';
import { runLocalAIBrowserSelfTest } from './local-ai-self-test.js';
import { runYahooReadinessCheck } from './yahoo-readiness.js';
import { buildResearchPack } from './research-pack-core.js';
import { saveTaskCheckpoint, loadTaskCheckpoint, clearTaskCheckpoint } from './task-checkpoint.js';
import { loadPanelSettings, savePanelSettings } from './panel-settings.js';
import { createIpCollector } from './collect-core.js';
import { pingNativeCompanion } from './native-bridge.js';

const byId = id => document.getElementById(id);
const ui = {
  tag: byId('agentTag'), mode: byId('agentMode'), goal: byId('agentGoal'), aiTest: byId('localAiSelfTestBtn'),
  observe: byId('observePageBtn'), selfTest: byId('browserSelfTestBtn'), yahooReadiness: byId('yahooReadinessBtn'), researchPack: byId('researchPackBtn'), run: byId('runTaskBtn'), stop: byId('stopTaskBtn'), taskCancel: byId('cancelTaskBtn'),
  progress: byId('agentProgress'), report: byId('exportAgentReportBtn'), card: byId('confirmCard'), text: byId('confirmText'),
  confirm: byId('confirmActionBtn'), cancel: byId('cancelActionBtn'), model: byId('modelSelect'), debuggerClicks: byId('agentDebuggerClicks'),
  // Optional planner model input: absent in older cached panel markup, and
  // its absence must never break panel startup (see UI guard below); the
  // planner then falls back to the vision model, as before plannerModel.
  plannerModel: byId('plannerModelInput'),
  // Optional companion status: absent in older cached panel markup, and
  // its absence must never break panel startup (see UI guard below).
  nativeStatus: byId('native-status'), refreshModels: byId('refreshModels'),
};

const state = { running: false, controller: null, pendingConfirmation: null, resume: null, checkpoint: null, taskId: null, stopIntent: null, lastReport: null, nativeStatusSeq: 0 };

function sync() {
  ui.run.disabled = state.running;
  ui.observe.disabled = state.running;
  ui.selfTest.disabled = state.running;
  ui.yahooReadiness.disabled = state.running;
  if (ui.researchPack) ui.researchPack.disabled = state.running;
  ui.aiTest.disabled = state.running;
  // Pause/Cancel only abort a running browser task (state.controller).
  // Read-only local operations such as research-pack extraction run
  // without a controller, so there is nothing for them to abort.
  ui.stop.disabled = !state.running || !state.controller;
  ui.taskCancel.disabled = !state.running || !state.controller;
  ui.report.disabled = state.running || !state.lastReport;
  ui.mode.disabled = state.running;
  ui.goal.disabled = state.running;
  if (ui.debuggerClicks) ui.debuggerClicks.disabled = state.running;
  if (ui.plannerModel) ui.plannerModel.disabled = state.running;
  ui.tag.textContent = state.running ? 'RUNNING' : state.resume ? 'RESUME READY' : 'READY';
}

function clearProgress(message = 'No browser task is running.') {
  ui.progress.replaceChildren();
  const item = document.createElement('div');
  item.className = 'placeholder compact';
  item.textContent = message;
  ui.progress.appendChild(item);
}

function addProgress(label, detail = '') {
  ui.progress.querySelector('.placeholder')?.remove();
  const line = document.createElement('div');
  line.className = 'progress-line';
  const strong = document.createElement('strong');
  strong.textContent = label;
  line.append(strong, document.createTextNode(detail ? ` — ${detail}` : ''));
  ui.progress.appendChild(line);
  while (ui.progress.children.length > 40) ui.progress.firstChild.remove();
  ui.progress.scrollTop = ui.progress.scrollHeight;
}

function describeProgress(event) {
  if (event?.type === 'observed') return ['Observed', `${event.elementCount} controls · ${event.snapshotId}`];
  if (event?.type === 'planned') {
    const decision = event.decision;
    if (decision?.done) return ['Planner', `Complete: ${decision.result || 'task complete'}`];
    return ['Planner', `${decision?.action?.action || 'action'}${decision?.action?.ref ? ` ${decision.action.ref}` : ''}`];
  }
  if (event?.type === 'executed') return ['Executed', `${event.action?.action || 'action'} · ${event.result?.ok ? 'OK' : event.result?.code || 'failed'}`];
  if (event?.type === 'recovered') return ['Recovered', `${event.code} · re-observed and re-planning`];
  if (event?.type === 'vision-started') return ['Vision fallback', event.reason || 'Semantic page data was insufficient'];
  if (event?.type === 'vision-complete') return ['Vision complete', `${event.chars || 0} characters of bounded visual context`];
  if (event?.type === 'site-verified') return ['Verified', (event.verification?.evidence || []).join(' · ') || 'Site-specific evidence recorded'];
  return ['Progress', String(event?.type || 'update')];
}

// Page-agent access failures (activeTab revoked by a tab switch,
// navigation, or cross-origin change) already carry this guidance from
// browser-bridge.js; append it here too so any other surface showing the
// raw error stays actionable, without duplicating it when present.
function withPageAccessGuidance(error) {
  const message = String(error?.message || error || 'Page observation failed.');
  const isAccessFailure = ['PAGE_AGENT_NOT_READY', 'PAGE_AGENT_INJECTION_FAILED'].includes(error?.code)
    || /executeScript|Cannot access|cannot be scripted|No tab with id/i.test(message);
  return isAccessFailure && !message.includes(PAGE_AGENT_RETRY_GUIDANCE)
    ? `${message} ${PAGE_AGENT_RETRY_GUIDANCE}`
    : message;
}

function buildSafeReport(result) {
  return {
    version: 1,
    generatedAt: new Date().toISOString(),
    outcome: {
      ok: result?.ok === true,
      code: result?.code || null,
      actions: Array.isArray(result?.timeline) ? result.timeline.length : 0,
    },
    diagnostics: result?.diagnostics || { version: 1, events: [] },
    performance: result?.performance || {},
  };
}

function exportAgentReport() {
  if (!state.lastReport) return;
  const blob = new Blob([JSON.stringify(state.lastReport, null, 2)], { type: 'application/json' });
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = `sightline-agent-report-${new Date().toISOString().replace(/[:.]/g, '-')}.json`;
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

function resolveConfirmation(value) {
  const pending = state.pendingConfirmation;
  state.pendingConfirmation = null;
  ui.card.hidden = true;
  if (pending) pending(Boolean(value));
}

async function markCheckpointForReview() {
  if (!state.checkpoint) throw new Error('No durable checkpoint exists for this action.');
  state.checkpoint = await saveTaskCheckpoint({
    ...state.checkpoint, requiresReview: true, status: 'interrupted',
  }, chrome);
}

function needsActionReview(timeline = []) {
  return timeline.some(item =>
    ['UNKNOWN_EFFECT', 'ACTION_IN_FLIGHT', 'NO_VERIFIED_EFFECT'].includes(item?.receipt?.code));
}

async function requestConfirmation({ action, target, risk, skill, preview }) {
  if (state.pendingConfirmation) resolveConfirmation(false);
  // Do not display an approval card until the replay-protection record is saved.
  await markCheckpointForReview();
  return new Promise(resolve => {
    state.pendingConfirmation = resolve;
    const targetName = target?.name || target?.role || action?.ref || 'this control';
    const parts = [
      risk?.reason || 'This action may have an external effect.',
      `Requested: ${action?.action || 'action'} on “${targetName}”.`,
    ];
    if (skill?.name && preview) {
      if (Number.isFinite(preview.visibleCount)) parts.push(`${skill.name} currently shows ${preview.visibleCount} matching messages/results.`);
      if (Array.isArray(preview.messageSamples) && preview.messageSamples.length) {
        parts.push(`Sample: ${preview.messageSamples.slice(0, 3).map(item => item.name).join(' | ')}`);
      }
    }
    ui.text.textContent = parts.join(' ');
    ui.card.hidden = false;
  });
}

async function observePage() {
  try {
    ui.tag.textContent = 'OBSERVING';
    const result = await observeActiveTab(chrome);
    clearProgress('');
    addProgress('Page ready', `${result.snapshot.elements.length} interactive controls found`);
    const sample = result.snapshot.elements.slice(0, 12)
      .map(element => `${element.ref} ${element.role} “${element.name || '(unnamed)'}”`).join('\n');
    if (sample) {
      const summary = document.createElement('div');
      summary.className = 'agent-summary';
      summary.textContent = sample;
      ui.progress.appendChild(summary);
    }
  } catch (error) {
    clearProgress(`Page observation failed: ${withPageAccessGuidance(error)}`);
    ui.tag.textContent = 'ERROR';
  } finally {
    if (!state.running && ui.tag.textContent !== 'ERROR') ui.tag.textContent = 'READY';
  }
}

async function extractResearchPack() {
  if (state.running) return;
  state.stopIntent = null;
  state.controller = null;
  state.running = true;
  clearProgress('Extracting research pack from the active tab…');
  sync();
  try {
    const result = await observeActiveTab(chrome);
    const pack = buildResearchPack(result?.snapshot);
    const counts = pack?.facts?.counts || { headings: 0, links: 0, snippets: 0 };
    if (!pack?.ok) {
      const blocker = pack?.blocker || null;
      const detail = blocker?.reason || pack?.reason || pack?.code || 'Research pack extraction failed.';
      const code = blocker?.code || pack?.code || '';
      addProgress('Research pack stopped', `${code ? `${code} — ` : ''}${detail} — headings=${counts.headings}, links=${counts.links}, snippets=${counts.snippets}`);
      return;
    }
    const blob = new Blob([pack.markdown], { type: 'text/markdown;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `sightline-research-${new Date().toISOString().replace(/[:.]/g, '-')}.md`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
    addProgress('Research pack extracted', `${pack.facts?.title || 'Untitled'} — headings=${counts.headings}, links=${counts.links}, snippets=${counts.snippets}`);
  } catch (error) {
    addProgress('Research pack failed', withPageAccessGuidance(error));
  } finally {
    state.running = false;
    state.stopIntent = null;
    sync();
  }
}

function persistPanelSettings(patch) {
  // savePanelSettings never rejects (resolves null when the write
  // fails); a failed preference write must never break the panel
  // or a task run, so it is only noted in the progress log.
  void savePanelSettings(patch, chrome).then(saved => {
    if (!saved) addProgress('Settings', 'Panel settings could not be saved in this browser.');
  });
}

async function restorePanelSettings() {
  const settings = await loadPanelSettings(chrome);
  ui.mode.value = settings.mode;
  if (ui.debuggerClicks) ui.debuggerClicks.checked = settings.useDebuggerClicks === true;
  if ([...ui.model.options].some(option => option.value === settings.model)) ui.model.value = settings.model;
  if (ui.plannerModel) ui.plannerModel.value = settings.plannerModel || '';
}

// Additional, non-blocking companion check alongside the existing model
// refresh (panel.js owns that flow and its click handler; this listener
// runs in parallel and is never awaited by it). One user-triggered ping
// per Refresh click, no retries/polling, and no settings persistence:
// companion state is session-only display text. pingNativeCompanion never
// rejects, but the catch-all maps any surprise to 'unavailable' so this
// can never break panel startup or a task run. The sequence guard keeps a
// slower earlier ping from overwriting a newer Refresh result.
async function refreshNativeCompanionStatus() {
  const check = ++state.nativeStatusSeq;
  if (ui.nativeStatus) ui.nativeStatus.textContent = 'Windows companion: checking';
  try {
    const result = await pingNativeCompanion({ timeoutMs: 3000 }, chrome);
    if (check !== state.nativeStatusSeq || !ui.nativeStatus) return;
    // 'connect-native-unavailable' covers both a missing nativeMessaging
    // grant and a missing/unregistered host (see native-bridge.js), so it
    // cannot honestly be labeled "not installed"; keep it factual.
    ui.nativeStatus.textContent = result.available
      ? 'Windows companion: connected'
      : result.reason === 'connect-native-unavailable'
        ? 'Windows companion: unavailable (native host not found or not permitted)'
        : 'Windows companion: unavailable';
  } catch {
    if (check === state.nativeStatusSeq && ui.nativeStatus) {
      ui.nativeStatus.textContent = 'Windows companion: unavailable';
    }
  }
}

async function restoreInterruptedTask() {
  try {
    const checkpoint = await loadTaskCheckpoint(chrome);
    if (!checkpoint || !['running', 'interrupted', 'failed'].includes(checkpoint.status)) return;
    state.resume = { timeline: checkpoint.timeline, actionsUsed: checkpoint.actionsUsed, visionFallbacksUsed: checkpoint.visionFallbacksUsed, tabId: checkpoint.tabId, taskOrigin: checkpoint.taskOrigin };
    state.checkpoint = checkpoint;
    state.taskId = checkpoint.taskId;
    ui.goal.value = checkpoint.goal;
    ui.mode.value = checkpoint.mode;
    if ([...ui.model.options].some(option => option.value === checkpoint.model)) ui.model.value = checkpoint.model;
    clearProgress(checkpoint.requiresReview
      ? 'Interrupted task restored. A prior consequential action was awaiting review; it will require fresh confirmation.'
      : `Interrupted task restored with ${checkpoint.actionsUsed} action(s) already counted. Click Run task to resume.`);
    sync();
  } catch (error) {
    addProgress('Checkpoint', `Could not restore prior task: ${error.message}`);
  }
}

async function runYahooReadiness() {
  if (state.running) return;
  state.running = true;
  state.lastReport = null;
  clearProgress('Inspecting Yahoo Mail readiness without taking any actions…');
  sync();
  try {
    const report = await runYahooReadinessCheck(chrome);
    state.lastReport = {
      version: 1,
      type: 'yahoo-readiness',
      generatedAt: new Date().toISOString(),
      outcome: { ok: report.ok === true, code: report.code || null },
      summary: report.summary || {},
      checks: (report.checks || []).map(check => ({
        name: String(check.name || '').slice(0, 120),
        ok: check.ok === true,
        required: check.required === true,
        detail: String(check.detail || '').slice(0, 300),
      })),
    };
    for (const check of report.checks || []) {
      addProgress(check.ok ? 'PASS' : (check.required ? 'FAIL' : 'INFO'), `${check.name}${check.detail ? ` — ${check.detail}` : ''}`);
    }
    addProgress(report.ok ? 'Yahoo ready' : 'Yahoo readiness stopped', report.code || (report.ok ? 'PASS' : 'FAIL'));
  } catch (error) {
    addProgress('Yahoo readiness error', error.message);
  } finally {
    state.running = false;
    sync();
  }
}

async function runLocalAISelfTest() {
  if (state.running) return;
  state.running = true;
  state.lastReport = null;
  clearProgress('Testing extension-to-Ollama connection and local vision inference…');
  sync();
  try {
    const report = await runLocalAIBrowserSelfTest({ model: ui.model.value }, fetch);
    state.lastReport = {
      version: 1,
      type: 'local-ai-self-test',
      generatedAt: new Date().toISOString(),
      outcome: { ok: report.ok === true, code: report.code || null },
      model: report.model || null,
      inferenceMs: Number.isFinite(report.inferenceMs) ? report.inferenceMs : null,
      responseChars: Number.isFinite(report.responseChars) ? report.responseChars : null,
      checks: (report.checks || []).map(check => ({
        name: String(check.name || '').slice(0, 120),
        ok: check.ok === true,
        detail: String(check.detail || '').slice(0, 300),
      })),
    };
    for (const check of report.checks || []) {
      addProgress(check.ok ? 'PASS' : 'FAIL', `${check.name}${check.detail ? ` — ${check.detail}` : ''}`);
    }
    addProgress(report.ok ? 'Local AI ready' : 'Local AI test stopped', report.code || (report.ok ? 'PASS' : 'FAIL'));
  } catch (error) {
    addProgress('Local AI test error', error.message);
  } finally {
    state.running = false;
    sync();
  }
}

async function runBrowserSelfTest() {
  if (state.running) return;
  state.running = true;
  state.lastReport = null;
  clearProgress('Running deterministic installed-browser self-test…');
  sync();
  try {
    const report = await runBrowserAcceptanceSelfTest(chrome);
    state.lastReport = {
      version: 1,
      type: 'browser-self-test',
      generatedAt: new Date().toISOString(),
      outcome: { ok: report.ok === true, code: report.code || null },
      checks: (report.checks || []).map(check => ({
        name: String(check.name || '').slice(0, 120),
        ok: check.ok === true,
        detail: String(check.detail || '').slice(0, 300),
      })),
    };
    for (const check of report.checks || []) {
      addProgress(check.ok ? 'PASS' : 'FAIL', `${check.name}${check.detail ? ` — ${check.detail}` : ''}`);
    }
    addProgress(report.ok ? 'Self-test complete' : 'Self-test stopped', report.code || (report.ok ? 'PASS' : 'FAIL'));
  } catch (error) {
    addProgress('Self-test error', error.message);
  } finally {
    state.running = false;
    sync();
  }
}

async function runTask() {
  const goal = ui.goal.value.trim();
  if (!goal) { clearProgress('Enter a browser task first.'); return; }
  if (state.running) return;
  state.controller = new AbortController();
  state.running = true;
  state.lastReport = null;
  state.taskId = state.taskId || (globalThis.crypto?.randomUUID?.() || `task-${Date.now()}`);
  try {
    try {
      state.checkpoint = await saveTaskCheckpoint({
        taskId: state.taskId, goal, mode: ui.mode.value, model: ui.model.value, status: 'running',
        timeline: state.resume?.timeline || [], actionsUsed: state.resume?.actionsUsed || 0, visionFallbacksUsed: state.resume?.visionFallbacksUsed || 0,
        requiresReview: needsActionReview(state.resume?.timeline || []),
      }, chrome);
    } catch (checkpointError) {
      addProgress('Checkpoint', `Task blocked because its recovery record could not be saved: ${checkpointError.message}`);
      return;
    }
    clearProgress(state.resume ? 'Resuming browser task…' : 'Starting browser task…');
    sync();
    const collector = createIpCollector();
    const result = await runBrowserTask({
      goal,
      model: ui.model.value,
      // Blank/absent planner input falls back to the vision model in the
      // runner (pre-plannerModel behavior); vision keeps `model` above.
      plannerModel: ui.plannerModel?.value?.trim() || ui.model.value,
      mode: ui.mode.value,
      chromeApi: chrome,
      fetchImpl: fetch,
      signal: state.controller.signal,
      limits: { maxActions: 40, maxDurationMs: 120000, maxRepeatedState: 3, maxRepeatedAction: 3 },
      onProgress(event) { const [label, detail] = describeProgress(event); addProgress(label, detail); },
      confirmAction: requestConfirmation,
      collector,
      resume: state.resume,
      useDebuggerClicks: ui.debuggerClicks?.checked === true,
      onCheckpoint: async checkpointState => {
        try {
          state.checkpoint = await saveTaskCheckpoint({
            taskId: state.taskId, goal, mode: ui.mode.value, model: ui.model.value, status: 'running',
            timeline: checkpointState.timeline, actionsUsed: checkpointState.actionsUsed, visionFallbacksUsed: checkpointState.visionFallbacksUsed, tabId: checkpointState.tabId, taskOrigin: checkpointState.taskOrigin,
            lastSnapshotId: checkpointState.snapshotId,
            requiresReview: needsActionReview(checkpointState.timeline),
          }, chrome);
        } catch (checkpointError) {
          addProgress('Checkpoint', `Recovery save failed; stopping before further actions: ${checkpointError.message}`);
          throw checkpointError;
        }
      },
    });
    state.lastReport = buildSafeReport(result);
    const collectedAddresses = result.collection?.addresses || [];
    if (collectedAddresses.length) {
      try {
        const bytes = collector.toWorkbookBytes();
        const blob = new Blob([bytes], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = `sightline-ip-addresses-${new Date().toISOString().replace(/[:.]/g, '-')}.xlsx`;
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 10_000);
        addProgress('Exported', `${collectedAddresses.length} IP address(es) to workbook`);
      } catch (error) {
        addProgress('Export failed', error.message);
      }
    }
    if (result.ok) {
      addProgress('Complete', result.result || `Finished in ${result.timeline.length} action(s)`);
      try { await clearTaskCheckpoint(chrome); } catch {}
      state.resume = null; state.checkpoint = null; state.taskId = null;
    } else {
      const cancelledTask = result.code === 'TASK_CANCELLED';
      if (result.code === 'USER_DECLINED_ACTION') {
        addProgress('Stopped', 'You declined the requested consequential action. This task is closed.');
        try { await clearTaskCheckpoint(chrome); } catch {}
        state.resume = null; state.checkpoint = null; state.taskId = null;
      } else if (cancelledTask && state.stopIntent === 'cancel') {
        addProgress('Cancelled', 'Task checkpoint cleared.');
        try { await clearTaskCheckpoint(chrome); } catch {}
        state.resume = null; state.checkpoint = null; state.taskId = null;
      } else if (cancelledTask && state.stopIntent === 'pause') {
        addProgress('Paused', 'Task can be resumed from its latest sanitized checkpoint.');
        if (state.checkpoint) {
          try {
            state.checkpoint = await saveTaskCheckpoint({ ...state.checkpoint, status: 'interrupted', requiresReview: state.checkpoint.requiresReview === true }, chrome);
            state.resume = {
              timeline: state.checkpoint.timeline,
              actionsUsed: state.checkpoint.actionsUsed,
              visionFallbacksUsed: state.checkpoint.visionFallbacksUsed,
              tabId: state.checkpoint.tabId,
              taskOrigin: state.checkpoint.taskOrigin
            };
          } catch {}
        }
      } else {
      const deadTaskTab = ['TASK_TAB_UNAVAILABLE', 'UNSUPPORTED_TASK_TAB'].includes(result.code);
      if (deadTaskTab) {
        addProgress('Resume cleared', `${result.error || 'The original task tab is unavailable.'} Run again to start fresh on the current tab.`);
        try { await clearTaskCheckpoint(chrome); } catch {}
        state.resume = null; state.checkpoint = null; state.taskId = null;
      } else {
        addProgress('Stopped', `${result.code || 'Task did not complete'}${result.error ? `: ${withPageAccessGuidance({ code: result.code, message: result.error })}` : ''}`);
        if (state.checkpoint) {
          try {
            state.checkpoint = await saveTaskCheckpoint({ ...state.checkpoint, status: 'interrupted', requiresReview: state.checkpoint.requiresReview === true }, chrome);
            state.resume = { timeline: state.checkpoint.timeline, actionsUsed: state.checkpoint.actionsUsed, visionFallbacksUsed: state.checkpoint.visionFallbacksUsed, tabId: state.checkpoint.tabId, taskOrigin: state.checkpoint.taskOrigin };
          } catch {}
        }
      }
      }
    }
  } catch (error) {
    addProgress('Error', error.name === 'AbortError' ? 'Task cancelled' : withPageAccessGuidance(error));
  } finally {
    if (state.pendingConfirmation) resolveConfirmation(false);
    state.controller = null;
    state.running = false;
    state.stopIntent = null;
    sync();
  }
}

function pauseTask() {
  // No abortable task (idle, extracting a research pack, or another
  // read-only local operation): do not record a stop intent or claim
  // progress that cannot happen, and never leak a stale intent into
  // the next task.
  if (!state.controller) return;
  state.stopIntent = 'pause';
  state.controller?.abort();
  if (state.pendingConfirmation) resolveConfirmation(false);
  addProgress('Pausing', 'Execution cancellation requested; checkpoint will be retained.');
}

function cancelTask() {
  if (!state.controller) return;
  state.stopIntent = 'cancel';
  state.controller?.abort();
  if (state.pendingConfirmation) resolveConfirmation(false);
  addProgress('Cancelling', 'Execution cancellation requested; checkpoint will be cleared.');
}

// The companion status span/Refresh hookup and the planner model input
// are optional (older cached markup may lack them); every core control
// above remains mandatory.
if (Object.entries(ui).some(([key, value]) => key !== 'nativeStatus' && key !== 'refreshModels' && key !== 'plannerModel' && !value)) throw new Error('Sightline browser-agent UI is incomplete.');
ui.observe.addEventListener('click', () => void observePage());
ui.researchPack.addEventListener('click', () => void extractResearchPack());
ui.selfTest.addEventListener('click', () => void runBrowserSelfTest());
ui.yahooReadiness.addEventListener('click', () => void runYahooReadiness());
ui.aiTest.addEventListener('click', () => void runLocalAISelfTest());
ui.run.addEventListener('click', () => void runTask());
ui.stop.addEventListener('click', pauseTask);
ui.taskCancel.addEventListener('click', cancelTask);
ui.report.addEventListener('click', exportAgentReport);
ui.confirm.addEventListener('click', () => resolveConfirmation(true));
ui.cancel.addEventListener('click', () => resolveConfirmation(false));
ui.mode.addEventListener('change', () => persistPanelSettings({ mode: ui.mode.value }));
if (ui.refreshModels) ui.refreshModels.addEventListener('click', () => void refreshNativeCompanionStatus());
if (ui.debuggerClicks) ui.debuggerClicks.addEventListener('change', () => persistPanelSettings({ useDebuggerClicks: ui.debuggerClicks.checked === true }));
if (ui.plannerModel) ui.plannerModel.addEventListener('change', () => {
  // Blank resets the planner to the current vision model. The saved
  // (sanitized) value is written back so an invalid entry is normalized
  // instead of silently driving the next task; a failed write is only
  // noted in the progress log, as with the other persisted preferences.
  const value = ui.plannerModel.value.trim() || ui.model.value;
  void savePanelSettings({ plannerModel: value }, chrome).then(saved => {
    if (!saved) addProgress('Settings', 'Panel settings could not be saved in this browser.');
    else ui.plannerModel.value = saved.plannerModel;
  });
});
window.addEventListener('pagehide', pauseTask);
sync();
// Panel preferences restore first; an interrupted-task checkpoint
// applied afterwards still wins for this session (programmatic value
// sets fire no change event, so the stored preference is untouched).
// Settings load never throws, but finally keeps checkpoint restore
// unconditional.
void (async () => {
  try { await restorePanelSettings(); } finally { await restoreInterruptedTask(); }
})();
