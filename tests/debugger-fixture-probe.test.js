import test from 'node:test';
import assert from 'node:assert/strict';
import { runDebuggerClickFixtureCheck } from '../extension/browser-self-test.js';

const FIXTURE_URL = 'http://127.0.0.1:8765/';
const PROBE_NAME = 'Remove synthetic probe item';

function probeElement() {
  return { ref: '@e9', role: 'button', name: PROBE_NAME, sensitive: false, state: {} };
}

function fixtureSnapshot(id, { withProbe = true } = {}) {
  const elements = [
    { ref: '@e1', role: 'textbox', name: 'Search', sensitive: false, state: { valueLength: 0 } },
    { ref: '@e2', role: 'button', name: 'Search', sensitive: false, state: {} },
  ];
  if (withProbe) elements.push(probeElement());
  return {
    snapshotId: id,
    url: FIXTURE_URL,
    title: 'Sightline Browser Agent Fixture',
    visibleText: withProbe ? 'Ready. 3 synthetic messages.' : 'Synthetic probe item removed.',
    frames: { total: 2, sameOrigin: 1, opaque: 1 },
    elements,
  };
}

// Fake installed-browser harness mirroring tests/browser-self-test.test.js and
// tests/debugger-click-runner.test.js shapes. The CDP mouse release is the
// causal click: with effect enabled it flips the observed snapshot to the
// probe-removed state, exactly as the fixture handler does in a real page.
function setup({ effect = true, wrongPage = false } = {}) {
  const commands = [];
  const messages = [];
  const counters = { execute: 0, confirmedConsume: 0, locate: 0, attach: 0 };
  let clicked = false;

  const beforeSnapshot = fixtureSnapshot('p-before');
  const afterSnapshot = fixtureSnapshot('p-after', { withProbe: false });
  const wrongSnapshot = {
    snapshotId: 'x',
    url: 'https://example.com/',
    title: 'Example',
    visibleText: 'Example',
    elements: [],
  };
  const currentSnapshot = () => (wrongPage ? wrongSnapshot : (clicked ? afterSnapshot : beforeSnapshot));

  const chromeApi = {
    tabs: {
      query: async () => [{ id: 7, url: wrongPage ? 'https://example.com/' : FIXTURE_URL, active: true, windowId: 1 }],
      get: async () => ({ id: 7, url: wrongPage ? 'https://example.com/' : FIXTURE_URL, active: true, windowId: 1 }),
      sendMessage: async (_id, msg) => {
        messages.push(msg.type);
        if (msg.type === 'SIGHTLINE_PING') return { ok: true };
        if (msg.type === 'SIGHTLINE_OBSERVE') return { ok: true, snapshot: currentSnapshot() };
        if (msg.type === 'SIGHTLINE_LOCATE') {
          counters.locate += 1;
          return {
            ok: true,
            snapshotId: currentSnapshot().snapshotId,
            sensitive: false,
            inFrame: false,
            rect: { x: 100, y: 50, width: 200, height: 48 },
            viewport: { width: 1000, height: 800 },
          };
        }
        if (msg.type === 'SIGHTLINE_EXECUTE') {
          counters.execute += 1;
          if (msg.confirmed === true) {
            if (msg.consumeConfirmation === true) counters.confirmedConsume += 1;
            return { ok: true, code: 'CONFIRMATION_CONSUMED', snapshot: beforeSnapshot };
          }
          return {
            ok: false,
            code: 'CONFIRMATION_REQUIRED',
            target: probeElement(),
            risk: { level: 'high' },
            confirmationKey: 'k-probe',
          };
        }
        throw new Error(`unexpected ${msg.type}`);
      },
    },
    scripting: { executeScript: async () => {} },
    debugger: {
      attach: async () => { counters.attach += 1; commands.push('attach'); },
      sendCommand: async (_target, method, params) => {
        commands.push(params?.type || method);
        if (effect && params?.type === 'mouseReleased') clicked = true;
        return {};
      },
      detach: async () => { commands.push('detach'); },
    },
  };
  return { chromeApi, commands, messages, counters, wasClicked: () => clicked };
}

test('debugger fixture probe refuses a wrong page with zero actions', async () => {
  const env = setup({ wrongPage: true });
  const report = await runDebuggerClickFixtureCheck(env.chromeApi);
  assert.equal(report.ok, false);
  assert.equal(report.code, 'SELF_TEST_WRONG_PAGE');
  assert.equal(report.checks[0].name, 'Dedicated localhost fixture');
  assert.equal(report.checks[0].ok, false);
  assert.equal(env.counters.execute, 0, 'no act calls on a wrong page');
  assert.equal(env.counters.attach, 0, 'no debugger attach on a wrong page');
  assert.equal(env.messages.filter(m => m === 'SIGHTLINE_LOCATE').length, 0);
});

test('debugger fixture probe passes through the production runner on the happy path', async () => {
  const env = setup({ effect: true });
  const report = await runDebuggerClickFixtureCheck(env.chromeApi);
  assert.equal(report.ok, true, JSON.stringify(report.checks));
  assert.equal(report.code, 'DEBUGGER_CLICK_PASS');
  assert.deepEqual(report.checks.map(check => check.name), [
    'Dedicated localhost fixture',
    'Debugger probe found',
    'Debugger probe requires confirmation',
    'Debugger confirmation consulted',
    'Debugger input sequence',
    'Structural effect',
    'Receipt fields',
  ]);
  assert.ok(report.checks.every(check => check.ok), JSON.stringify(report.checks));

  const consulted = report.checks.find(check => check.name === 'Debugger confirmation consulted');
  assert.match(consulted.detail, /Remove synthetic probe item/);

  const sequence = report.checks.find(check => check.name === 'Debugger input sequence');
  assert.equal(sequence.detail, 'attach>mousePressed>mouseReleased>detach');
  assert.deepEqual(env.commands, ['attach', 'mousePressed', 'mouseReleased', 'detach']);
  assert.deepEqual(report.debuggerEvents, ['attach', 'mousePressed', 'mouseReleased', 'detach']);

  assert.equal(report.receipt.ok, true);
  assert.equal(report.receipt.changed, true);
  assert.equal(report.receipt.method, 'debugger-click');

  // Production path evidence: confirmation required twice (probe severity
  // check + runner), token consumed once, three agreeing locates, one attach.
  assert.equal(env.counters.confirmedConsume, 1);
  assert.equal(env.counters.locate, 3);
  assert.equal(env.counters.attach, 1);
  assert.equal(env.wasClicked(), true);
});

test('debugger fixture probe reports NO_VERIFIED_EFFECT without retrying when the click changes nothing', async () => {
  const env = setup({ effect: false });
  const report = await runDebuggerClickFixtureCheck(env.chromeApi);
  assert.equal(report.ok, false);
  assert.equal(report.code, 'NO_VERIFIED_EFFECT');
  const structural = report.checks.find(check => check.name === 'Structural effect');
  assert.equal(structural.ok, false);
  assert.match(structural.detail, /code=NO_VERIFIED_EFFECT/);
  // No auto-retry: exactly one planner click and one debugger attach, even
  // though the press/release sequence itself was correctly dispatched.
  assert.equal(env.counters.attach, 1);
  const sequence = report.checks.find(check => check.name === 'Debugger input sequence');
  assert.equal(sequence.ok, true);
  assert.equal(sequence.detail, 'attach>mousePressed>mouseReleased>detach');
});
