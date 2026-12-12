// Native-messaging client for the Sightline Windows companion host.
//
// Wire protocol (proven by spike in both browsers): a 4-byte little-endian
// length-prefixed JSON envelope on stdio,
//   { protocolVersion: 1, messageId, type, payload }
// with types hello/ping/status/observeDesktop. This module only sends a
// single 'ping' and accepts a correlated 'pong'/'status' reply. The host
// framing itself is handled by the browser's native-messaging runtime; the
// extension side only ever sees parsed envelope objects on the port.
//
// The host name below MUST match the name the host lane registers with the
// installer/browser manifest ('sightline.spike' was spike-only). The host
// lane owns that registration and the nativeMessaging permission; this
// client feature-detects their absence so the panel works before and after
// the host lands. One connect per call, no retries/polling: the caller is
// user-triggered (model/status refresh in the panel).
//
// Spike-proven nuance: calling port.disconnect() ourselves does NOT fire
// onDisconnect on the initiating side, so cleanup cannot rely on it; the
// port is disconnected here in a finally-style settle path exactly once,
// and a host-initiated disconnect (host exit) arrives via onDisconnect.

export const NATIVE_HOST_NAME = 'sightline.windows';
export const NATIVE_PROTOCOL_VERSION = 1;

// 8s default: a cold first launch of the built .NET host (process spawn +
// runtime init) exceeded 3s once under heavy machine load in live panel
// verification; warm pings answer in ~270ms. Explicit timeoutMs still wins.
const DEFAULT_TIMEOUT_MS = 8000;
const MAX_TIMEOUT_MS = 30000;
const MAX_REPLY_CHARS = 65536;
const MAX_CAPABILITIES = 32;
const MAX_CAPABILITY_CHARS = 64;

let messageCounter = 0;

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isChromeApiLike(value) {
  return value !== null
    && (typeof value === 'object' || typeof value === 'function')
    && ('runtime' in value || typeof value.connectNative === 'function');
}

function sanitizeTimeoutMs(value) {
  if (!Number.isFinite(value) || value <= 0) return DEFAULT_TIMEOUT_MS;
  return Math.max(1, Math.min(MAX_TIMEOUT_MS, Math.floor(value)));
}

// messageId is a correlation token only (not a security credential), but
// prefer crypto.getRandomValues; fall back to a counter plus timestamp.
function nextMessageId() {
  messageCounter += 1;
  try {
    const bytes = new Uint8Array(16);
    globalThis.crypto?.getRandomValues?.(bytes);
    if (bytes.some(byte => byte !== 0)) {
      return [...bytes].map(byte => byte.toString(16).padStart(2, '0')).join('');
    }
  } catch { /* fall through to the counter/timestamp id */ }
  return `${Date.now().toString(36)}-${messageCounter.toString(36)}`;
}

// Only a bounded list of short strings survives; anything else is dropped.
function sanitizeCapabilities(value) {
  if (!Array.isArray(value)) return undefined;
  const capabilities = [];
  for (const item of value) {
    if (capabilities.length >= MAX_CAPABILITIES) break;
    if (typeof item !== 'string' || !item) continue;
    capabilities.push(item.slice(0, MAX_CAPABILITY_CHARS));
  }
  return capabilities;
}

function unavailable(reason) {
  return { available: false, reason };
}

/**
 * Ping the Windows companion once. Never throws/rejects to the caller.
 *
 * Primary signature: pingNativeCompanion({ timeoutMs = 8000 } = {}, chromeApi)
 * where chromeApi defaults to the global extension API (chrome, then
 * browser). For injection-style callers in the shapes used by the other
 * extension modules, a chromeApi passed as the first argument, inside the
 * options object as { chromeApi }, or a numeric timeout as either argument
 * are also accepted.
 *
 * Resolves { available: true, protocolVersion: 1, capabilities? } only for
 * a pong/status reply whose messageId matches this call and whose
 * protocolVersion is exactly 1. Resolves { available: false, reason } for
 * missing/throwing connectNative (permission/host not landed yet), port
 * disconnect/error before a reply, timeout, or a malformed, oversized, or
 * wrong-version reply carrying the matching messageId. Messages with a
 * different messageId are ignored until the timeout. Reply fields other
 * than protocolVersion/type/capabilities are never propagated.
 */
export async function pingNativeCompanion(options = {}, chromeApiArg) {
  try {
    let timeoutMs = DEFAULT_TIMEOUT_MS;
    let chromeApi = chromeApiArg;

    if (typeof options === 'number') {
      timeoutMs = options;
    } else if (isChromeApiLike(options)) {
      chromeApi = options;
    } else if (isPlainObject(options)) {
      if (options.timeoutMs !== undefined) timeoutMs = options.timeoutMs;
      if (!chromeApi && options.chromeApi !== undefined) chromeApi = options.chromeApi;
    }
    if (typeof chromeApiArg === 'number') timeoutMs = chromeApiArg;
    else if (isChromeApiLike(chromeApiArg)) chromeApi = chromeApiArg;

    timeoutMs = sanitizeTimeoutMs(timeoutMs);
    if (!chromeApi) chromeApi = globalThis.chrome ?? globalThis.browser;

    let connectNative;
    try {
      connectNative = chromeApi?.runtime?.connectNative;
    } catch {
      return unavailable('connect-native-unavailable');
    }
    if (typeof connectNative !== 'function') return unavailable('connect-native-unavailable');

    const messageId = nextMessageId();

    return await new Promise(resolve => {
      let port = null;
      let settled = false;
      let disconnectAttempted = false;
      let timer = null;

      const finish = result => {
        if (settled) return;
        settled = true;
        if (timer !== null) clearTimeout(timer);
        try { port?.onMessage?.removeListener?.(onMessage); } catch { /* best effort */ }
        try { port?.onDisconnect?.removeListener?.(onDisconnect); } catch { /* best effort */ }
        try {
          if (port && !disconnectAttempted && typeof port.disconnect === 'function') {
            disconnectAttempted = true;
            port.disconnect();
          }
        } catch { /* disconnect is best effort; the result is already settled */ }
        resolve(result);
      };

      const onMessage = message => {
        try {
          if (settled) return;
          if (!isPlainObject(message)) {
            finish(unavailable('malformed-response'));
            return;
          }
          // Correlation first: stray/non-matching messages are ignored and
          // the bounded wait continues until a matching reply or timeout.
          if (message.messageId !== messageId) return;

          let serialized;
          try { serialized = JSON.stringify(message); } catch { serialized = null; }
          if (typeof serialized !== 'string') {
            finish(unavailable('malformed-response'));
            return;
          }
          if (serialized.length > MAX_REPLY_CHARS) {
            finish(unavailable('oversized-response'));
            return;
          }

          const payload = isPlainObject(message.payload) ? message.payload : null;
          const protocolVersion = message.protocolVersion !== undefined
            ? message.protocolVersion
            : payload?.protocolVersion;
          if (protocolVersion !== NATIVE_PROTOCOL_VERSION) {
            finish(unavailable('unsupported-protocol-version'));
            return;
          }
          if (message.type !== 'pong' && message.type !== 'status') {
            finish(unavailable('malformed-response'));
            return;
          }

          const capabilities = sanitizeCapabilities(payload?.capabilities)
            ?? sanitizeCapabilities(message.capabilities);
          finish(capabilities
            ? { available: true, protocolVersion: NATIVE_PROTOCOL_VERSION, capabilities }
            : { available: true, protocolVersion: NATIVE_PROTOCOL_VERSION });
        } catch {
          finish(unavailable('malformed-response'));
        }
      };

      const onDisconnect = () => {
        finish(unavailable('port-disconnected'));
      };

      try {
        try {
          port = connectNative.call(chromeApi.runtime, NATIVE_HOST_NAME);
        } catch {
          finish(unavailable('connect-native-unavailable'));
          return;
        }
        if (!port || typeof port !== 'object' || typeof port.postMessage !== 'function'
          || typeof port.onMessage?.addListener !== 'function') {
          finish(unavailable('connect-native-unavailable'));
          return;
        }

        port.onMessage.addListener(onMessage);
        if (typeof port.onDisconnect?.addListener === 'function') {
          port.onDisconnect.addListener(onDisconnect);
        }

        timer = setTimeout(() => finish(unavailable('timeout')), timeoutMs);

        try {
          port.postMessage({
            protocolVersion: NATIVE_PROTOCOL_VERSION,
            messageId,
            type: 'ping',
            payload: {},
          });
        } catch {
          finish(unavailable('send-failed'));
        }
      } catch {
        finish(unavailable('connect-native-unavailable'));
      }
    });
  } catch {
    return unavailable('connect-native-unavailable');
  }
}
