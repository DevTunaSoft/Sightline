import test from 'node:test';
import assert from 'node:assert/strict';
import {
  PANEL_SETTINGS_KEY, DEFAULT_PANEL_SETTINGS, sanitizePanelSettings,
  loadPanelSettings, savePanelSettings,
} from '../extension/panel-settings.js';
import { DEFAULT_MODEL } from '../extension/vision-core.js';

function fakeChrome(seed = {}) {
  const data = { ...seed };
  return {
    data,
    storage: { local: {
      async set(values) { Object.assign(data, values); },
      async get(key) { return { [key]: data[key] }; },
    } },
  };
}

test('panel settings defaults match today panel defaults exactly', async () => {
  assert.deepEqual({ ...DEFAULT_PANEL_SETTINGS }, {
    version: 1, mode: 'assist', model: DEFAULT_MODEL, useDebuggerClicks: false,
  });
  // Empty storage restores those defaults (mode 'assist' is the selected
  // option in panel.html, model is panel.js initial state.model, debugger off).
  assert.deepEqual(await loadPanelSettings(fakeChrome()), { ...DEFAULT_PANEL_SETTINGS });
});

test('panel settings round-trip restore through fake chrome.storage.local', async () => {
  const chromeApi = fakeChrome();
  const saved = await savePanelSettings(
    { mode: 'autonomous', model: 'qwen3-vl:2b-instruct', useDebuggerClicks: true }, chromeApi);
  const expected = { version: 1, mode: 'autonomous', model: 'qwen3-vl:2b-instruct', useDebuggerClicks: true };
  assert.deepEqual(saved, expected);
  assert.deepEqual(chromeApi.data[PANEL_SETTINGS_KEY], expected);
  assert.deepEqual(await loadPanelSettings(chromeApi), expected);
});

test('namespaced vision/planner model name from panel.html default round-trips', async () => {
  const chromeApi = fakeChrome();
  const model = 'hf.co/ggml-org/SmolVLM2-2.2B-Instruct-GGUF:Q4_K_M';
  await savePanelSettings({ model }, chromeApi);
  assert.equal((await loadPanelSettings(chromeApi)).model, model);
});

test('partial saves merge instead of clobbering fields owned by the other panel script', async () => {
  const chromeApi = fakeChrome();
  await savePanelSettings({ mode: 'observe' }, chromeApi);
  await savePanelSettings({ useDebuggerClicks: true }, chromeApi);
  await savePanelSettings({ model: 'gemma3:12b' }, chromeApi);
  assert.deepEqual(await loadPanelSettings(chromeApi), {
    version: 1, mode: 'observe', model: 'gemma3:12b', useDebuggerClicks: true,
  });
});

test('concurrent partial saves are serialized and both fields survive', async () => {
  const chromeApi = fakeChrome();
  await Promise.all([
    savePanelSettings({ mode: 'autonomous' }, chromeApi),
    savePanelSettings({ useDebuggerClicks: true }, chromeApi),
  ]);
  const loaded = await loadPanelSettings(chromeApi);
  assert.equal(loaded.mode, 'autonomous');
  assert.equal(loaded.useDebuggerClicks, true);
});

test('invalid stored values fall back per-field to defaults', async () => {
  const loaded = await loadPanelSettings(fakeChrome({
    [PANEL_SETTINGS_KEY]: { version: 1, mode: 'autonomous', model: 'gemma3:12b', useDebuggerClicks: true },
  }));
  assert.deepEqual(loaded, { version: 1, mode: 'autonomous', model: 'gemma3:12b', useDebuggerClicks: true });

  for (const badMode of ['bogus', '', 'OBSERVE', 42, null, undefined, ['assist']]) {
    const settings = sanitizePanelSettings({ version: 1, mode: badMode, model: 'gemma3:12b', useDebuggerClicks: true });
    assert.equal(settings.mode, 'assist', `mode ${String(badMode)}`);
    assert.equal(settings.model, 'gemma3:12b');
    assert.equal(settings.useDebuggerClicks, true);
  }
  for (const goodMode of ['observe', 'assist', 'autonomous']) {
    assert.equal(sanitizePanelSettings({ version: 1, mode: goodMode }).mode, goodMode);
  }
});

test('invalid model names fall back to the default model', async () => {
  const badModels = [
    42, null, undefined, {}, '', '   ', 'has space', 'bad\nmodel', 'bad\tmodel',
    'model!', 'model?', 'a'.repeat(200), 'qwen3-vl:235b-cloud', 'llama-cloud:3b',
  ];
  for (const bad of badModels) {
    const settings = sanitizePanelSettings({ version: 1, mode: 'observe', model: bad });
    assert.equal(settings.model, DEFAULT_MODEL, `model ${JSON.stringify(bad)}`);
    assert.equal(settings.mode, 'observe');
  }
});

test('debugger clicks can only become true from a stored boolean true', async () => {
  for (const truthy of ['true', 'yes', 1, {}, [], ['x']]) {
    const settings = sanitizePanelSettings({ version: 1, useDebuggerClicks: truthy });
    assert.equal(settings.useDebuggerClicks, false, `stored ${JSON.stringify(truthy)}`);
  }
  assert.equal(sanitizePanelSettings({ version: 1, useDebuggerClicks: true }).useDebuggerClicks, true);
  assert.equal(sanitizePanelSettings({ version: 1, useDebuggerClicks: false }).useDebuggerClicks, false);
  // And through storage: a tampered truthy value never enables it on load.
  const chromeApi = fakeChrome({
    [PANEL_SETTINGS_KEY]: { version: 1, mode: 'assist', model: 'gemma3:4b', useDebuggerClicks: 'true' },
  });
  assert.equal((await loadPanelSettings(chromeApi)).useDebuggerClicks, false);
});

test('non-object or unknown-version stored values yield all defaults', async () => {
  for (const raw of [undefined, null, 'junk', 42, [], { version: 99, mode: 'autonomous', useDebuggerClicks: true }, { mode: 'autonomous' }]) {
    assert.deepEqual(sanitizePanelSettings(raw), { ...DEFAULT_PANEL_SETTINGS }, `raw ${JSON.stringify(raw)}`);
    const chromeApi = fakeChrome({ [PANEL_SETTINGS_KEY]: raw });
    assert.deepEqual(await loadPanelSettings(chromeApi), { ...DEFAULT_PANEL_SETTINGS });
  }
});

test('storage read failure does not break startup: load resolves to defaults', async () => {
  const chromeApi = { storage: { local: {
    async get() { throw new Error('storage unavailable'); },
    async set() { throw new Error('storage unavailable'); },
  } } };
  assert.deepEqual(await loadPanelSettings(chromeApi), { ...DEFAULT_PANEL_SETTINGS });
});

test('storage write failure does not break the panel: save resolves null without throwing', async () => {
  const chromeApi = { storage: { local: {
    async get() { return {}; },
    async set() { throw new Error('quota exceeded'); },
  } } };
  assert.equal(await savePanelSettings({ mode: 'autonomous', useDebuggerClicks: true }, chromeApi), null);
  // Panel keeps running on in-memory/default state.
  assert.deepEqual(await loadPanelSettings(chromeApi), { ...DEFAULT_PANEL_SETTINGS });
});

test('unavailable storage shapes resolve to defaults / null without throwing', async () => {
  for (const chromeApi of [null, {}, { storage: {} }, { storage: { local: {} } }, { storage: { local: { get: async () => ({}) } } }]) {
    assert.deepEqual(await loadPanelSettings(chromeApi), { ...DEFAULT_PANEL_SETTINGS });
    assert.equal(await savePanelSettings({ mode: 'observe' }, chromeApi), null);
  }
});

test('save sanitizes invalid patch values instead of persisting them', async () => {
  const chromeApi = fakeChrome();
  const saved = await savePanelSettings({ mode: 'bogus', model: 42, useDebuggerClicks: 'yes' }, chromeApi);
  assert.deepEqual(saved, { ...DEFAULT_PANEL_SETTINGS });
  assert.deepEqual(chromeApi.data[PANEL_SETTINGS_KEY], { ...DEFAULT_PANEL_SETTINGS });
});

test('only the bounded settings schema is stored: no goals, text, URLs, or secrets', async () => {
  const chromeApi = fakeChrome();
  await savePanelSettings({
    mode: 'observe', model: 'gemma3:4b', useDebuggerClicks: false,
    goal: 'secret goal text', text: 'typed secret', url: 'https://example.com/?token=secret',
    snapshot: 'base64data', apiKey: 'secret',
  }, chromeApi);
  const stored = chromeApi.data[PANEL_SETTINGS_KEY];
  assert.deepEqual(Object.keys(stored).sort(), ['mode', 'model', 'useDebuggerClicks', 'version']);
  assert.doesNotMatch(JSON.stringify(stored), /secret goal|typed secret|token=secret|base64data/);
});
