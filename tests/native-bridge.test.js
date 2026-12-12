import test from 'node:test';
import assert from 'node:assert/strict';
import {
  NATIVE_HOST_NAME, NATIVE_PROTOCOL_VERSION, pingNativeCompanion,
} from '../extension/native-bridge.js';

// Fake chrome.runtime.Port. `onPost(sent, port)` runs synchronously inside
// postMessage (listeners are already registered by then) so tests can emit
// a correlated reply, a stray reply, a disconnect, or stay silent.
function fakePort({ onPost, fireDisconnectOnDisconnect = false, throwOnPost = false } = {}) {
  const messageListeners = new Set();
  const disconnectListeners = new Set();
  const port = {
    sent: [],
    disconnectCalls: 0,
    postMessage(message) {
      if (throwOnPost) throw new Error('port closed');
      port.sent.push(message);
      onPost?.(message, port);
    },
    onMessage: {
      addListener(listener) { messageListeners.add(listener); },
      removeListener(listener) { messageListeners.delete(listener); },
    },
    onDisconnect: {
      addListener(listener) { disconnectListeners.add(listener); },
      removeListener(listener) { disconnectListeners.delete(listener); },
    },
    disconnect() {
      port.disconnectCalls += 1;
      // The real initiating side does not fire onDisconnect on its own
      // disconnect(); opt-in here only to prove the settle guard holds.
      if (fireDisconnectOnDisconnect) port.emitDisconnect();
    },
    emitMessage(message) {
      for (const listener of [...messageListeners]) listener(message);
    },
    emitDisconnect() {
      for (const listener of [...disconnectListeners]) listener();
    },
    messageListenerCount() { return messageListeners.size; },
  };
  return port;
}

function fakeChrome(port) {
  const calls = [];
  return {
    calls,
    runtime: {
      connectNative(name) {
        calls.push(name);
        return port;
      },
    },
  };
}

function pongFor(sent, overrides = {}) {
  return {
    protocolVersion: 1,
    messageId: sent.messageId,
    type: 'pong',
    payload: {},
    ...overrides,
  };
}

test('native bridge exports the production host name and protocol version', () => {
  assert.equal(NATIVE_HOST_NAME, 'sightline.windows');
  assert.equal(NATIVE_PROTOCOL_VERSION, 1);
});

test('pong happy path: one connect, ping envelope, sanitized capabilities, disconnect in finally', async () => {
  const port = fakePort({
    onPost(sent, p) {
      p.emitMessage(pongFor(sent, {
        payload: {
          capabilities: ['observeDesktop', 42, null, '', 'ping', 'x'.repeat(100)],
          secret: 'must-not-propagate',
          nested: { token: 'must-not-propagate' },
        },
        unexpectedTopLevel: 'must-not-propagate',
      }));
    },
  });
  const chromeApi = fakeChrome(port);

  const result = await pingNativeCompanion({ timeoutMs: 200 }, chromeApi);

  assert.deepEqual(chromeApi.calls, ['sightline.windows']);
  assert.equal(port.sent.length, 1);
  assert.equal(port.sent[0].protocolVersion, 1);
  assert.equal(port.sent[0].type, 'ping');
  assert.deepEqual(port.sent[0].payload, {});
  assert.equal(typeof port.sent[0].messageId, 'string');
  assert.ok(port.sent[0].messageId.length > 0);
  assert.deepEqual(result, {
    available: true,
    protocolVersion: 1,
    capabilities: ['observeDesktop', 'ping', 'x'.repeat(64)],
  });
  assert.equal(port.disconnectCalls, 1);
  assert.equal(port.messageListenerCount(), 0);
});

test('status reply with matching id/version is accepted without capabilities', async () => {
  const port = fakePort({
    onPost(sent, p) { p.emitMessage(pongFor(sent, { type: 'status' })); },
  });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.deepEqual(result, { available: true, protocolVersion: 1 });
  assert.equal(port.disconnectCalls, 1);
});

test('capabilities may arrive at the top level and are still sanitized/bounded', async () => {
  const many = Array.from({ length: 40 }, (_, index) => `cap-${index}`);
  const port = fakePort({
    onPost(sent, p) { p.emitMessage(pongFor(sent, { capabilities: many })); },
  });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.equal(result.available, true);
  assert.deepEqual(result.capabilities, many.slice(0, 32));
});

test('wrong protocol version with matching id resolves unavailable', async () => {
  for (const protocolVersion of [2, 0, '1', null]) {
    const port = fakePort({
      onPost(sent, p) { p.emitMessage(pongFor(sent, { protocolVersion })); },
    });
    const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
    assert.deepEqual(result, { available: false, reason: 'unsupported-protocol-version' }, `version ${String(protocolVersion)}`);
    assert.equal(port.disconnectCalls, 1);
  }
});

test('wrong messageId is ignored and the call times out unavailable', async () => {
  const port = fakePort({
    onPost(sent, p) { p.emitMessage(pongFor(sent, { messageId: `${sent.messageId}-other` })); },
  });
  const chromeApi = fakeChrome(port);
  const result = await pingNativeCompanion({ timeoutMs: 30 }, chromeApi);
  assert.deepEqual(result, { available: false, reason: 'timeout' });
  assert.deepEqual(chromeApi.calls, ['sightline.windows']);
  assert.equal(port.disconnectCalls, 1);
});

test('disconnect before reply resolves unavailable and still disconnects in finally', async () => {
  const port = fakePort({ onPost(_sent, p) { p.emitDisconnect(); } });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.deepEqual(result, { available: false, reason: 'port-disconnected' });
  assert.equal(port.disconnectCalls, 1);
});

test('connectNative missing or throwing (no permission/host yet) resolves unavailable', async () => {
  for (const chromeApi of [null, {}, { runtime: {} }, { runtime: { connectNative: 'nope' } }]) {
    assert.deepEqual(
      await pingNativeCompanion({ timeoutMs: 50 }, chromeApi),
      { available: false, reason: 'connect-native-unavailable' });
  }
  const throwing = { runtime: { connectNative() { throw new Error('Specified native messaging host not found'); } } };
  assert.deepEqual(
    await pingNativeCompanion({ timeoutMs: 50 }, throwing),
    { available: false, reason: 'connect-native-unavailable' });
  const nullPort = { runtime: { connectNative() { return null; } } };
  assert.deepEqual(
    await pingNativeCompanion({ timeoutMs: 50 }, nullPort),
    { available: false, reason: 'connect-native-unavailable' });
});

test('timeout path resolves unavailable with exactly one connect (no retries)', async () => {
  const port = fakePort();
  const chromeApi = fakeChrome(port);
  const result = await pingNativeCompanion({ timeoutMs: 30 }, chromeApi);
  assert.deepEqual(result, { available: false, reason: 'timeout' });
  assert.deepEqual(chromeApi.calls, ['sightline.windows']);
  assert.equal(port.sent.length, 1);
  assert.equal(port.disconnectCalls, 1);
});

test('malformed reply shapes carrying the matching id are rejected unavailable', async () => {
  const malformedReplies = [
    sent => null,
    sent => 'junk',
    sent => 42,
    sent => [],
    sent => ({ protocolVersion: 1, messageId: sent.messageId }),
    sent => ({ protocolVersion: 1, messageId: sent.messageId, type: 42 }),
    sent => ({ protocolVersion: 1, messageId: sent.messageId, type: 'hello' }),
    sent => ({ protocolVersion: '1', messageId: sent.messageId, type: 'pong' }),
  ];
  for (const makeReply of malformedReplies) {
    const port = fakePort({ onPost(sent, p) { p.emitMessage(makeReply(sent)); } });
    const result = await pingNativeCompanion({ timeoutMs: 50 }, fakeChrome(port));
    assert.equal(result.available, false);
    assert.equal(typeof result.reason, 'string');
    assert.ok(result.reason.length > 0);
    assert.equal(port.disconnectCalls, 1);
  }
});

test('oversized reply with matching id resolves unavailable', async () => {
  const port = fakePort({
    onPost(sent, p) {
      p.emitMessage(pongFor(sent, { payload: { blob: 'x'.repeat(70000) } }));
    },
  });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.deepEqual(result, { available: false, reason: 'oversized-response' });
  assert.equal(port.disconnectCalls, 1);
});

test('postMessage throwing resolves unavailable and disconnect is attempted', async () => {
  const port = fakePort({ throwOnPost: true });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.deepEqual(result, { available: false, reason: 'send-failed' });
  assert.equal(port.disconnectCalls, 1);
});

test('a disconnect fired by our own disconnect() cannot unsettle a settled pong', async () => {
  const port = fakePort({
    fireDisconnectOnDisconnect: true,
    onPost(sent, p) { p.emitMessage(pongFor(sent)); },
  });
  const result = await pingNativeCompanion({ timeoutMs: 200 }, fakeChrome(port));
  assert.deepEqual(result, { available: true, protocolVersion: 1 });
  assert.equal(port.disconnectCalls, 1);
});

test('chromeApi injection shapes used across the extension all work', async () => {
  const makeChrome = () => fakeChrome(fakePort({
    onPost(sent, p) { p.emitMessage(pongFor(sent)); },
  }));
  assert.equal((await pingNativeCompanion({ timeoutMs: 100 }, makeChrome())).available, true);
  assert.equal((await pingNativeCompanion(makeChrome())).available, true);
  assert.equal((await pingNativeCompanion({ timeoutMs: 100, chromeApi: makeChrome() })).available, true);
});

test('message ids are unique per call and each call connects once', async () => {
  const ports = [];
  const chromeApi = {
    runtime: {
      connectNative() {
        const port = fakePort({ onPost(sent, p) { p.emitMessage(pongFor(sent)); } });
        ports.push(port);
        return port;
      },
    },
  };
  await pingNativeCompanion({ timeoutMs: 100 }, chromeApi);
  await pingNativeCompanion({ timeoutMs: 100 }, chromeApi);
  assert.equal(ports.length, 2);
  assert.notEqual(ports[0].sent[0].messageId, ports[1].sent[0].messageId);
  assert.equal(ports[0].disconnectCalls, 1);
  assert.equal(ports[1].disconnectCalls, 1);
});

test('never throws to the caller for hostile chromeApi/port shapes', async () => {
  const hostile = [
    undefined,
    null,
    42,
    'chrome',
    {},
    { runtime: null },
    { get runtime() { throw new Error('hostile getter'); } },
    { runtime: { connectNative() { return {}; } } },
    { runtime: { connectNative() { return { postMessage() {} }; } } },
    { runtime: { connectNative() { return { postMessage() {}, onMessage: { addListener() { throw new Error('hostile'); } } }; } } },
    { runtime: { connectNative() {
      return {
        postMessage() { throw new Error('hostile post'); },
        onMessage: { addListener() {} },
        onDisconnect: { addListener() {} },
        disconnect() { throw new Error('hostile disconnect'); },
      };
    } } },
  ];
  for (const chromeApi of hostile) {
    const result = await pingNativeCompanion({ timeoutMs: 20 }, chromeApi);
    assert.equal(result.available, false, `chromeApi shape: ${String(chromeApi)}`);
    assert.equal(typeof result.reason, 'string');
  }
  // No chromeApi at all in Node: global chrome/browser are absent here.
  assert.equal((await pingNativeCompanion({ timeoutMs: 20 })).available, false);
  assert.equal((await pingNativeCompanion()).available, false);
  assert.equal((await pingNativeCompanion(null, null)).available, false);
});
