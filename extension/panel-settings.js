import { DEFAULT_MODEL, assertModelName } from './vision-core.js';

// Durable panel preferences in chrome.storage.local (single versioned key).
//
// This stores ONLY: operating mode, model name, and the debugger-clicks
// toggle. No typed text, goals, URLs, snapshots, or secrets ever pass
// through here. The panel has one model select, shared by vision analysis
// (panel.js) and the browser-task planner (agent-panel.js), so a single
// `model` field serves both; there is no separate planner/vision model.
//
// Unlike task checkpoints (fail-closed because they guard resumable
// actions), settings are fail-soft: load/save never throw. Any storage
// problem yields today's defaults on load / null on save, so panel
// startup and task runs proceed exactly as before this persistence
// existed. Defaults preserve current behavior exactly: mode 'assist'
// (the selected option in panel.html), model DEFAULT_MODEL (panel.js
// initial state.model), and debugger clicks off unless stored === true.

export const PANEL_SETTINGS_KEY = 'sightline.panelSettings.v1';
export const PANEL_SETTINGS_MODES = Object.freeze(['observe', 'assist', 'autonomous']);
export const DEFAULT_PANEL_SETTINGS = Object.freeze({
  version: 1,
  mode: 'assist',
  model: DEFAULT_MODEL,
  useDebuggerClicks: false,
});

let settingsQueue = Promise.resolve();

function enqueueSettingsOperation(operation) {
  const next = settingsQueue.catch(() => {}).then(operation);
  settingsQueue = next.then(() => undefined, () => undefined);
  return next;
}

function validModel(value) {
  try { return assertModelName(value); } catch { return DEFAULT_MODEL; }
}

// Per-field sanitization: an invalid field falls back to its default
// without discarding valid sibling fields. A missing/non-object value
// or an unknown schema version yields all defaults.
export function sanitizePanelSettings(value) {
  if (!value || typeof value !== 'object' || value.version !== 1) return { ...DEFAULT_PANEL_SETTINGS };
  return {
    version: 1,
    mode: PANEL_SETTINGS_MODES.includes(value.mode) ? value.mode : DEFAULT_PANEL_SETTINGS.mode,
    model: validModel(value.model),
    useDebuggerClicks: value.useDebuggerClicks === true,
  };
}

function localStore(chromeApi) {
  const store = chromeApi?.storage?.local;
  return store?.get && store?.set ? store : null;
}

export async function loadPanelSettings(chromeApi = chrome) {
  try {
    await settingsQueue.catch(() => {});
    const store = localStore(chromeApi);
    if (!store) return { ...DEFAULT_PANEL_SETTINGS };
    const result = await store.get(PANEL_SETTINGS_KEY);
    return sanitizePanelSettings(result?.[PANEL_SETTINGS_KEY]);
  } catch {
    return { ...DEFAULT_PANEL_SETTINGS };
  }
}

// Partial update: `patch` may carry any subset of mode/model/
// useDebuggerClicks. The stored value is re-read and merged first, so
// the two panel scripts (model in panel.js, mode/debugger in
// agent-panel.js) cannot clobber each other's fields, and queued
// saves serialize. Resolves to the sanitized stored settings, or null
// when storage is unavailable or the write fails. Never rejects.
export function savePanelSettings(patch = {}, chromeApi = chrome) {
  return enqueueSettingsOperation(async () => {
    try {
      const store = localStore(chromeApi);
      if (!store) return null;
      const result = await store.get(PANEL_SETTINGS_KEY);
      const current = sanitizePanelSettings(result?.[PANEL_SETTINGS_KEY]);
      const overlay = patch && typeof patch === 'object' ? patch : {};
      const next = sanitizePanelSettings({
        mode: current.mode,
        model: current.model,
        useDebuggerClicks: current.useDebuggerClicks,
        ...overlay,
        version: 1,
      });
      await store.set({ [PANEL_SETTINGS_KEY]: next });
      return next;
    } catch {
      return null;
    }
  });
}
