import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

// keep in sync with agent-panel.js ui object / panel.js mandatory list
//
// agent-panel.js throws at startup when a mandatory ui element is absent,
// before any listener is registered, so every id below must exist in
// panel.html exactly once. The regression this guards: localAiSelfTestBtn
// (ui.aiTest) was missing from the actions row and silently killed the
// whole agent panel in the real side panel.
const AGENT_PANEL_MANDATORY_IDS = [
  'agentTag', 'agentMode', 'agentGoal', 'localAiSelfTestBtn',
  'observePageBtn', 'browserSelfTestBtn', 'yahooReadinessBtn',
  'runTaskBtn', 'stopTaskBtn', 'cancelTaskBtn',
  'agentProgress', 'exportAgentReportBtn', 'confirmCard', 'confirmText',
  'confirmActionBtn', 'cancelActionBtn', 'modelSelect', 'agentDebuggerClicks',
];

// Excluded from the agent-panel startup guard, but panel.html ships them
// and the native-companion Refresh wiring depends on both.
const AGENT_PANEL_OPTIONAL_IDS = ['native-status', 'refreshModels'];

const PANEL_JS_MANDATORY_IDS = [
  'connection', 'sourceTag', 'monitorTag', 'tabBtn', 'shareBtn', 'fileBtn',
  'fileInput', 'preview', 'previewEmpty', 'videoSource', 'liveFlag',
  'snapshotBtn', 'stopBtn', 'captureStatus', 'autoToggle', 'cadence',
  'conversation', 'questionForm', 'question', 'askBtn', 'clearBtn',
  'exportBtn', 'exportJsonBtn', 'modelSelect', 'refreshModels',
];

const panelHtml = readFileSync(new URL('../extension/panel.html', import.meta.url), 'utf8');

function idCount(id) {
  const escaped = id.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  return (panelHtml.match(new RegExp(`id="${escaped}"`, 'g')) || []).length;
}

function assertExactlyOneEach(ids, label) {
  assert.equal(new Set(ids).size, ids.length, `${label} list itself has duplicate ids`);
  for (const id of ids) {
    assert.equal(idCount(id), 1, `${label}: #${id} must appear exactly once in panel.html`);
  }
}

test('panel.html contains every mandatory agent-panel ui id exactly once', () => {
  assertExactlyOneEach(AGENT_PANEL_MANDATORY_IDS, 'agent-panel mandatory');
});

test('panel.html ships the optional nativeStatus/refreshModels ids exactly once', () => {
  assertExactlyOneEach(AGENT_PANEL_OPTIONAL_IDS, 'agent-panel optional');
});

test('panel.html contains every panel.js mandatory id exactly once', () => {
  assertExactlyOneEach(PANEL_JS_MANDATORY_IDS, 'panel.js mandatory');
});
