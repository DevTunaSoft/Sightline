// Live shadow-DOM verification driver (verification tooling only).
//
// Copies extension/ to a temp dir, patches ONLY the copy's manifest
// (fixture host permission + options_page harness), serves the shadow
// fixture on port 8767, launches the installed browser headless, loads
// the test copy, opens the harness options page, and polls for the
// harness JSON report. The repository manifest is never written.
//
// Chrome mode (default): --headless=new + CDP Extensions.loadUnpacked
// (Chrome 159 ignores the --load-extension flag).
// Edge mode (--edge): Edge exe + --load-extension=<temp copy>.
// Usage: node tools/verify-shadow-live.mjs [--chrome=<path>] [--edge]
//        [--fixture-port=8767] [--cdp-port=9224] [--keep-temp]

import { spawn, spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { cp, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = fileURLToPath(new URL('../', import.meta.url));
const extensionSrc = join(repoRoot, 'extension');

const sleep = (ms) => new Promise(resolve => setTimeout(resolve, ms));

function parseArgs(argv) {
  const opts = {
    chromeExe: '',
    useEdge: false,
    keepTemp: false,
    fixturePort: 8767,
    cdpPort: 9224,
  };
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (arg === '--edge') opts.useEdge = true;
    else if (arg === '--keep-temp') opts.keepTemp = true;
    else if (arg.startsWith('--chrome=')) opts.chromeExe = arg.slice('--chrome='.length);
    else if (arg === '--chrome') opts.chromeExe = argv[++i] || '';
    else if (arg.startsWith('--fixture-port=')) opts.fixturePort = Number(arg.slice('--fixture-port='.length)) || opts.fixturePort;
    else if (arg.startsWith('--cdp-port=')) opts.cdpPort = Number(arg.slice('--cdp-port='.length)) || opts.cdpPort;
  }
  return opts;
}

function defaultChromeExe() {
  const candidates = [
    join(process.env.ProgramFiles || 'C:\\Program Files', 'Google', 'Chrome', 'Application', 'chrome.exe'),
    join(process.env['ProgramFiles(x86)'] || 'C:\\Program Files (x86)', 'Google', 'Chrome', 'Application', 'chrome.exe'),
  ];
  return candidates.find(candidate => existsSync(candidate)) || candidates[0];
}

function defaultEdgeExe() {
  const candidates = [
    join(process.env.ProgramFiles || 'C:\\Program Files', 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
    join(process.env['ProgramFiles(x86)'] || 'C:\\Program Files (x86)', 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
    join(process.env.LOCALAPPDATA || '', 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
  ];
  return candidates.find(candidate => existsSync(candidate)) || candidates[1];
}

// Canonical test-copy harness boot trap (proven main-lane pattern):
// guarantees a JSON result is written even if the module below fails.
const HARNESS_BOOT_JS = `// Test-copy-only boot trap: guarantees a result is written even if the
// module below fails to load or throws asynchronously.
function bootOut(value) {
  document.title = 'SELFTEST_RESULT';
  if (document.getElementById('result')) return;
  const pre = document.createElement('pre');
  pre.id = 'result';
  pre.textContent = value;
  document.body.appendChild(pre);
}
window.addEventListener('error', (e) => {
  bootOut(JSON.stringify({ ok: false, code: 'HARNESS_LOAD_ERROR', checks: [{ name: 'harness-load', ok: false, detail: String(e.message || e.filename || 'script error') }] }));
});
window.addEventListener('unhandledrejection', (e) => {
  bootOut(JSON.stringify({ ok: false, code: 'HARNESS_REJECTION', checks: [{ name: 'harness-rejection', ok: false, detail: String(e.reason?.message || e.reason) }] }));
});
`;

const HARNESS_HTML = `<!doctype html><html><head><title>SIGHTLINE_HARNESS</title></head><body><script src="harness-boot.js"></script><script type="module" src="harness.js"></script></body></html>
`;

// __FIXTURE_PORT__ is replaced when this harness is written to the temp copy.
const HARNESS_JS = `// Test-copy-only harness: activates the shadow fixture tab, runs the
// unmodified browser-bridge observation, and reports per-check results.
import { observeActiveTab } from './browser-bridge.js';

const CANARY = 'synthetic-secret-shadow-live';
const FIXTURE_PORT = __FIXTURE_PORT__;

function out(report) {
  document.title = 'SELFTEST_RESULT';
  if (document.getElementById('result')) return;
  const pre = document.createElement('pre');
  pre.id = 'result';
  pre.textContent = JSON.stringify(report);
  document.body.appendChild(pre);
}

function check(name, ok, detail) {
  return { name: name, ok: ok === true, detail: String(detail || '').slice(0, 300) };
}

function describe(el) {
  if (!el) return 'not found';
  return el.role + ' name=' + JSON.stringify(el.name) + ' ref=' + el.ref +
    ' shadow=' + JSON.stringify(el.shadow || null) +
    ' sensitive=' + String(el.sensitive === true);
}

async function main() {
  const checks = [];
  let tabs = await chrome.tabs.query({ url: ['http://127.0.0.1:' + FIXTURE_PORT + '/*'] });
  if (!tabs.length) tabs = await chrome.tabs.query({});
  const fixture = tabs.find(function (t) { return String(t.url || '').includes('/shadow-host.html'); }) ||
    tabs.find(function (t) { return t.active; }) || tabs[0];
  if (!fixture) throw new Error('fixture tab not found');
  await chrome.tabs.update(fixture.id, { active: true });
  try { if (fixture.windowId) await chrome.windows.update(fixture.windowId, { focused: true }); } catch {}
  await new Promise(function (resolve) { setTimeout(resolve, 500); });

  const observed = await observeActiveTab(chrome);
  const snapshot = observed.snapshot || {};
  const elements = Array.isArray(snapshot.elements) ? snapshot.elements : [];

  function findButton(name) {
    return elements.find(function (e) { return e.role === 'button' && String(e.name || '') === name; }) || null;
  }

  checks.push(check('Dedicated shadow fixture page',
    snapshot.title === 'Sightline Shadow Fixture',
    'title=' + String(snapshot.title || '')));

  const lightButton = findButton('Light action');
  const lightSearch = elements.find(function (e) {
    return e.role === 'textbox' && /search/i.test(String(e.name || '')) && !e.shadow;
  }) || null;
  checks.push(check('Light controls found',
    Boolean(lightButton && lightSearch && !lightButton.shadow && !lightSearch.shadow),
    'button: ' + describe(lightButton) + '; search: ' + describe(lightSearch)));

  const shadowButton = findButton('Shadow action');
  checks.push(check('Shadow button found at s1 depth 1',
    Boolean(shadowButton && shadowButton.shadow && shadowButton.shadow.path === 's1' && shadowButton.shadow.depth === 1),
    describe(shadowButton)));

  const nestedButton = findButton('Nested shadow action');
  checks.push(check('Nested shadow button found at s1/s2 depth 2',
    Boolean(nestedButton && nestedButton.shadow && nestedButton.shadow.path === 's1/s2' && nestedButton.shadow.depth === 2),
    describe(nestedButton)));

  const sensitiveField = elements.find(function (e) {
    return e.sensitive === true && e.shadow && e.shadow.path === 's1';
  }) || null;
  checks.push(check('Sensitive shadow field redacted',
    Boolean(sensitiveField && sensitiveField.role === 'textbox' &&
      !Object.prototype.hasOwnProperty.call(sensitiveField.state || {}, 'valueLength')),
    describe(sensitiveField)));

  checks.push(check('Canary absent from snapshot JSON',
    !JSON.stringify(snapshot).includes(CANARY),
    'snapshot JSON checked; canary value is never echoed'));

  checks.push(check('Shadow inventory present',
    Boolean(snapshot.shadow && Number(snapshot.shadow.total) >= 2),
    'shadow=' + JSON.stringify(snapshot.shadow || null)));

  checks.push(check('Snapshot not truncated',
    snapshot.truncated === false,
    'truncated=' + String(snapshot.truncated)));

  const ok = checks.every(function (c) { return c.ok; });
  out({ ok: ok, code: ok ? 'SHADOW_LIVE_OK' : 'SHADOW_LIVE_CHECKS_FAILED', checks: checks });
}

main().catch(function (error) {
  out({ ok: false, code: 'HARNESS_ERROR', checks: [{ name: 'harness', ok: false, detail: String((error && error.message) || error).slice(0, 300) }] });
});
`;

function connect(wsUrl) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(wsUrl);
    let nextId = 1;
    const pending = new Map();
    ws.onmessage = (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && pending.has(msg.id)) { pending.get(msg.id)(msg); pending.delete(msg.id); }
    };
    ws.onopen = () => resolve({
      send(method, params = {}) {
        const id = nextId++;
        return new Promise(r => { pending.set(id, r); ws.send(JSON.stringify({ id, method, params })); });
      },
      close() { try { ws.close(); } catch {} },
    });
    ws.onerror = reject;
  });
}

async function evalExpr(client, expression) {
  const res = await client.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
  const r = res.result;
  if (r?.exceptionDetails) throw new Error('eval exception: ' + JSON.stringify(r.exceptionDetails).slice(0, 800));
  return r?.result?.value;
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  const fixturePort = opts.fixturePort;
  const cdpPort = opts.cdpPort;
  const fixtureUrl = 'http://127.0.0.1:' + fixturePort + '/shadow-host.html';
  const browserExe = opts.useEdge ? defaultEdgeExe() : (opts.chromeExe || defaultChromeExe());

  let tempDir = '';
  let serverChild = null;
  let browserChild = null;
  let report = null;
  let browserLabel = '';
  let failed = false;

  async function cleanup(success) {
    if (serverChild && serverChild.exitCode === null) {
      try { serverChild.kill(); } catch {}
    }
    if (browserChild && Number.isInteger(browserChild.pid)) {
      // Kill only the process tree this driver launched, addressed by its pid.
      if (process.platform === 'win32') {
        spawnSync('taskkill', ['/PID', String(browserChild.pid), '/T', '/F'], { stdio: 'ignore' });
      }
      try { browserChild.kill('SIGKILL'); } catch {}
    }
    if (tempDir) {
      if (success && !opts.keepTemp) {
        await sleep(500);
        try { await rm(tempDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 250 }); }
        catch { console.log('TEMP_COPY_KEPT: ' + tempDir + ' (removal failed)'); }
      } else {
        console.log('TEMP_COPY_KEPT: ' + tempDir);
      }
    }
  }

  try {
    console.log('Sightline shadow live verification');
    console.log('Fixture: ' + fixtureUrl);
    console.log('Browser exe: ' + browserExe);
    console.log('Mode: ' + (opts.useEdge ? 'edge --load-extension' : 'chrome Extensions.loadUnpacked'));
    if (!existsSync(browserExe)) throw new Error('Browser executable not found: ' + browserExe);

    // 1. Temp test copy of the extension; patch ONLY the copy's manifest.
    tempDir = await mkdtemp(join(tmpdir(), 'sightline-shadow-live-'));
    const tempExt = join(tempDir, 'extension');
    const profileDir = join(tempDir, 'profile');
    await cp(extensionSrc, tempExt, { recursive: true });
    const manifestPath = join(tempExt, 'manifest.json');
    const manifest = JSON.parse(await readFile(manifestPath, 'utf8'));
    manifest.host_permissions = [...new Set([
      ...(manifest.host_permissions || []),
      'http://127.0.0.1:' + fixturePort + '/*',
    ])];
    manifest.options_page = 'harness.html';
    await writeFile(manifestPath, JSON.stringify(manifest, null, 2) + '\n', 'utf8');
    await writeFile(join(tempExt, 'harness.html'), HARNESS_HTML, 'utf8');
    await writeFile(join(tempExt, 'harness-boot.js'), HARNESS_BOOT_JS, 'utf8');
    await writeFile(join(tempExt, 'harness.js'),
      HARNESS_JS.replace('__FIXTURE_PORT__', String(fixturePort)), 'utf8');
    console.log('Temp extension copy: ' + tempExt);

    // 2. Fixture server on the dedicated port (8767 by default).
    const serverScript = join(repoRoot, 'tools', 'serve-acceptance.mjs');
    serverChild = spawn(process.execPath, [serverScript], {
      env: { ...process.env, SIGHTLINE_ACCEPTANCE_PORT: String(fixturePort) },
      stdio: 'ignore',
      windowsHide: true,
    });
    let fixtureReady = false;
    for (let i = 0; i < 60 && !fixtureReady; i += 1) {
      if (serverChild.exitCode !== null) throw new Error('Fixture server exited early with code ' + serverChild.exitCode);
      try {
        const res = await fetch(fixtureUrl);
        fixtureReady = res.ok;
        if (res.ok) await res.text();
      } catch {}
      if (!fixtureReady) await sleep(250);
    }
    if (!fixtureReady) throw new Error('Fixture server did not become ready at ' + fixtureUrl);

    // 3. Launch the browser headless with remote debugging.
    // --headless=new is required for deterministic visibilityState here;
    // headful occluded windows report visibilityState=hidden.
    const browserArgs = [
      '--headless=new',
      '--remote-debugging-port=' + cdpPort,
      '--remote-debugging-address=127.0.0.1',
      '--remote-allow-origins=*',
      '--user-data-dir=' + profileDir,
      '--no-first-run',
      '--no-default-browser-check',
      '--window-size=1280,900',
    ];
    if (opts.useEdge) browserArgs.push('--load-extension=' + tempExt);
    browserArgs.push(fixtureUrl);
    browserChild = spawn(browserExe, browserArgs, { stdio: 'ignore', windowsHide: true });

    async function listTargets() {
      const res = await fetch('http://127.0.0.1:' + cdpPort + '/json/list');
      if (!res.ok) throw new Error('CDP list HTTP ' + res.status);
      return res.json();
    }

    async function waitForCdp() {
      for (let i = 0; i < 120; i += 1) {
        if (browserChild.exitCode !== null) throw new Error('Browser exited early with code ' + browserChild.exitCode);
        try {
          const res = await fetch('http://127.0.0.1:' + cdpPort + '/json/version');
          if (res.ok) return res.json();
        } catch {}
        await sleep(250);
      }
      throw new Error('CDP endpoint did not become ready on port ' + cdpPort);
    }

    const version = await waitForCdp();
    browserLabel = String(version.Browser || 'unknown');
    console.log('BROWSER: ' + browserLabel + ' (' + (opts.useEdge ? 'Edge' : 'Chrome') + ')');

    // 4. Chrome path: load the temp copy via CDP Extensions.loadUnpacked.
    // Edge path already received the copy via --load-extension above.
    if (!opts.useEdge) {
      const browserClient = await connect(version.webSocketDebuggerUrl);
      try {
        await browserClient.send('Extensions.enable');
        const loaded = await browserClient.send('Extensions.loadUnpacked', { path: tempExt });
        const loadError = loaded.result?.error || loaded.error;
        console.log('LOAD_UNPACKED: ' + JSON.stringify(loaded.result).slice(0, 300));
        if (loadError) throw new Error('Extensions.loadUnpacked failed: ' + JSON.stringify(loadError).slice(0, 500));
      } finally {
        browserClient.close();
      }
    }

    // 5. Catch the MV3 service worker in its startup window by probing
    // the manifest name, then open the harness options page.
    let opened = false;
    for (let i = 0; i < 120 && !opened; i += 1) {
      let targets = [];
      try { targets = await listTargets(); } catch {}
      for (const target of targets.filter(t => t.type === 'service_worker' && /background\.js/.test(t.url))) {
        try {
          const client = await connect(target.webSocketDebuggerUrl);
          await client.send('Runtime.enable');
          const name = await evalExpr(client, 'chrome.runtime.getManifest().name');
          const id = await evalExpr(client, 'chrome.runtime.id');
          if (name === 'Sightline') {
            console.log('SIGHTLINE_WORKER ' + target.url + ' id=' + id);
            await evalExpr(client, '(async () => { await chrome.runtime.openOptionsPage(); return \'options opened\'; })()');
            console.log('OPEN_OPTIONS: options opened');
            opened = true;
          }
          client.close();
          if (opened) break;
        } catch {}
      }
      if (!opened) await sleep(300);
    }
    if (!opened) throw new Error('Sightline worker not found in startup window');

    // 6. Poll /json/list for the harness result for up to 120 seconds.
    const deadline = Date.now() + 120000;
    while (!report && Date.now() < deadline) {
      let targets = [];
      try { targets = await listTargets(); } catch {}
      const harness = targets.find(t => t.type === 'page' && t.title === 'SELFTEST_RESULT');
      if (harness) {
        try {
          const client = await connect(harness.webSocketDebuggerUrl);
          await client.send('Runtime.enable');
          const text = await evalExpr(client, "document.getElementById('result')?.textContent");
          client.close();
          if (text) report = JSON.parse(text);
        } catch {}
      }
      if (!report) await sleep(500);
    }
    if (!report) {
      report = {
        ok: false,
        code: 'HARNESS_TIMEOUT',
        checks: [{ name: 'Harness result', ok: false, detail: 'timed out after 120s waiting for SELFTEST_RESULT' }],
      };
    }
  } catch (error) {
    failed = true;
    report = {
      ok: false,
      code: 'SHADOW_LIVE_DRIVER_ERROR',
      checks: [{ name: 'Driver run', ok: false, detail: String((error && error.message) || error).slice(0, 300) }],
    };
  }

  const checks = Array.isArray(report?.checks) ? report.checks : [];
  for (const c of checks) {
    console.log((c.ok ? 'PASS' : 'FAIL') + ' - ' + c.name + (c.detail ? ' — ' + c.detail : ''));
  }
  const allPass = !failed && report?.ok === true && checks.length > 0 && checks.every(c => c.ok);
  console.log(allPass ? 'SHADOW_LIVE_PASS' : 'SHADOW_LIVE_FAIL');
  if (browserLabel) console.log('Browser: ' + browserLabel);
  await cleanup(allPass);
  process.exitCode = allPass ? 0 : 1;
}

await main();
