// Live research-pack verification driver (verification tooling only).
//
// Deterministic local E2E harness, modeled on verify-shadow-live.mjs:
// copies extension/ to a temp dir, patches ONLY the copy's manifest
// (fixture host permission + options_page harness), serves an inline
// local fixture page on 127.0.0.1, launches the installed browser
// headless, loads the test copy, opens the harness options page, and
// polls for the harness JSON report. The repository manifest and the
// extension runtime code are never written.
//
// The harness activates the fixture tab, runs the unmodified
// browser-bridge observation (observeActiveTab) and feeds that snapshot
// to buildResearchPack() from research-pack-core.js -- the same path the
// panel's "Extract research pack" button uses. It asserts the pack is
// ok, carries the fixture title/headings/snippets/links, drops the
// synthetic sensitive canary from facts and markdown, and is not
// refused as Yahoo Mail scope. No Yahoo host, no real accounts, and no
// external network are involved: the fixture page is served by this
// script on loopback and all link hrefs stay on the fixture origin.
//
// Fixture note: the page observer only collects interactive elements,
// so fixture headings/paragraphs carry explicit roles plus tabindex="-1"
// to be observed as heading/paragraph elements. The canary lives only
// as the value of a type=password field, which the observer redacts.
//
// Chrome mode (default): --headless=new + CDP Extensions.loadUnpacked
// (Chrome 159 ignores the --load-extension flag).
// Edge mode (--edge): Edge exe + --load-extension=<temp copy>.
// Usage: node tools/verify-research-live.mjs [--chrome=<path>] [--edge]
//        [--fixture-port=8768] [--cdp-port=9225] [--keep-temp]

import { spawn, spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { cp, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = fileURLToPath(new URL('../', import.meta.url));
const extensionSrc = join(repoRoot, 'extension');

const sleep = (ms) => new Promise(resolve => setTimeout(resolve, ms));

const FIXTURE_PATH = '/research-fixture.html';
// Synthetic canary: only ever a password-field value in the fixture and
// a comparison string in the harness. It must never appear in a report.
const CANARY = 'synthetic-secret-research-live';

function parseArgs(argv) {
  const opts = {
    chromeExe: '',
    useEdge: false,
    keepTemp: false,
    fixturePort: 8768,
    cdpPort: 9225,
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

// Inline local fixture page. Served only on loopback by this driver;
// the two links stay on the fixture origin and are never clicked.
// __CANARY__ is replaced with CANARY when the fixture is served.
const FIXTURE_HTML = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>Sightline Research Fixture</title>
  <style>
    body { font-family: sans-serif; margin: 1rem; }
    .row { margin: 0.5rem 0; }
    input { min-height: 1.75rem; }
  </style>
</head>
<body>
  <h1 role="heading" tabindex="-1">Research Overview</h1>
  <p role="paragraph" tabindex="-1">Deterministic research pack extraction turns a local page snapshot into bounded, structured facts without changing the page.</p>
  <h2 role="heading" tabindex="-1">Key Findings</h2>
  <p role="paragraph" tabindex="-1">Headings, snippets and links are reported from observed elements while sensitive field values stay out of the pack.</p>
  <p>A second plain paragraph confirms sentence snippets still come from visible page text in the local fixture.</p>
  <div class="row">
    <a href="/research-fixture.html">Local documentation</a>
  </div>
  <div class="row">
    <a href="/research-fixture.html#findings">Fixture findings page</a>
  </div>
  <div class="row">
    <label for="research-secret">Vault note</label>
    <input id="research-secret" name="research-secret" type="password" value="__CANARY__">
  </div>
</body>
</html>
`;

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

// __FIXTURE_PORT__ and __CANARY__ are replaced when this harness is
// written to the temp copy. Check details never echo the canary value,
// snapshot JSON, or markdown wholesale.
const HARNESS_JS = `// Test-copy-only harness: activates the research fixture tab, runs the
// unmodified browser-bridge observation plus buildResearchPack(), and
// reports per-check results.
import { observeActiveTab } from './browser-bridge.js';
import { buildResearchPack } from './research-pack-core.js';

const CANARY = '__CANARY__';
const FIXTURE_PORT = __FIXTURE_PORT__;
const FIXTURE_ORIGIN = 'http://127.0.0.1:' + FIXTURE_PORT;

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

async function main() {
  const checks = [];
  let tabs = await chrome.tabs.query({ url: ['http://127.0.0.1:' + FIXTURE_PORT + '/*'] });
  if (!tabs.length) tabs = await chrome.tabs.query({});
  const fixture = tabs.find(function (t) { return String(t.url || '').includes('/research-fixture.html'); }) ||
    tabs.find(function (t) { return t.active; }) || tabs[0];
  if (!fixture) throw new Error('fixture tab not found');
  await chrome.tabs.update(fixture.id, { active: true });
  try { if (fixture.windowId) await chrome.windows.update(fixture.windowId, { focused: true }); } catch {}
  await new Promise(function (resolve) { setTimeout(resolve, 500); });

  const observed = await observeActiveTab(chrome);
  const snapshot = observed.snapshot || {};
  const pack = buildResearchPack(snapshot);
  const facts = pack.facts || {};
  const headings = Array.isArray(facts.headings) ? facts.headings.map(function (h) { return h.text; }) : [];
  const links = Array.isArray(facts.links) ? facts.links : [];
  const snippets = Array.isArray(facts.snippets) ? facts.snippets : [];
  const markdown = typeof pack.markdown === 'string' ? pack.markdown : '';

  checks.push(check('Research pack ok',
    pack.ok === true && pack.code === 'OK',
    'code=' + String(pack.code || '') + ' ok=' + String(pack.ok === true)));

  checks.push(check('Fixture title present',
    facts.title === 'Sightline Research Fixture' && snapshot.title === 'Sightline Research Fixture',
    'title=' + String(facts.title || '')));

  checks.push(check('Headings present',
    headings.includes('Research Overview') && headings.includes('Key Findings'),
    'headings=' + JSON.stringify(headings)));

  checks.push(check('Snippets present',
    snippets.length >= 1 && snippets.some(function (s) { return String(s).includes('Deterministic research pack extraction'); }),
    'snippets=' + snippets.length));

  checks.push(check('Links present',
    links.some(function (l) { return l.text === 'Local documentation' && l.origin === FIXTURE_ORIGIN; }) &&
    links.some(function (l) { return l.text === 'Fixture findings page'; }),
    'links=' + JSON.stringify(links.map(function (l) { return l.text; })));

  const sensitiveField = (Array.isArray(snapshot.elements) ? snapshot.elements : []).find(function (e) {
    return e.sensitive === true;
  }) || null;
  checks.push(check('Sensitive field observed and redacted',
    Boolean(sensitiveField && sensitiveField.name === '[REDACTED SENSITIVE FIELD]' &&
      !Object.prototype.hasOwnProperty.call(sensitiveField.state || {}, 'valueLength')),
    'sensitive=' + String(sensitiveField !== null)));

  checks.push(check('Canary absent from facts and markdown',
    !JSON.stringify(facts).includes(CANARY) && !markdown.includes(CANARY) && !JSON.stringify(pack).includes(CANARY),
    'facts and markdown checked; canary value is never echoed'));

  checks.push(check('Canary absent from snapshot',
    !JSON.stringify(snapshot).includes(CANARY),
    'snapshot JSON checked; canary value is never echoed'));

  checks.push(check('No Yahoo scope refusal',
    pack.code !== 'YAHOO_SCOPE_REFUSED' && !/yahoo/i.test(String(pack.code || '') + ' ' + String(pack.reason || '')) &&
      String(snapshot.url || '').startsWith(FIXTURE_ORIGIN),
    'code=' + String(pack.code || '')));

  checks.push(check('Markdown rendered from facts',
    markdown.includes('# Sightline Research Fixture') && markdown.includes('## Headings') &&
      markdown.includes('Research Overview'),
    'markdown chars=' + markdown.length));

  const ok = checks.every(function (c) { return c.ok; });
  out({ ok: ok, code: ok ? 'RESEARCH_LIVE_OK' : 'RESEARCH_LIVE_CHECKS_FAILED', checks: checks });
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
  const fixtureUrl = 'http://127.0.0.1:' + fixturePort + FIXTURE_PATH;
  const browserExe = opts.useEdge ? defaultEdgeExe() : (opts.chromeExe || defaultChromeExe());

  let tempDir = '';
  let fixtureServer = null;
  let browserChild = null;
  let report = null;
  let browserLabel = '';
  let failed = false;

  async function cleanup(success) {
    if (browserChild && Number.isInteger(browserChild.pid)) {
      // Kill only the process tree this driver launched, addressed by its pid.
      if (process.platform === 'win32') {
        spawnSync('taskkill', ['/PID', String(browserChild.pid), '/T', '/F'], { stdio: 'ignore' });
      }
      try { browserChild.kill('SIGKILL'); } catch {}
    }
    if (fixtureServer) {
      await new Promise(resolve => fixtureServer.close(() => resolve()));
      fixtureServer = null;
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
    console.log('Sightline research pack live verification');
    console.log('Fixture: ' + fixtureUrl);
    console.log('Browser exe: ' + browserExe);
    console.log('Mode: ' + (opts.useEdge ? 'edge --load-extension' : 'chrome Extensions.loadUnpacked'));
    if (!existsSync(browserExe)) throw new Error('Browser executable not found: ' + browserExe);

    // 1. Temp test copy of the extension; patch ONLY the copy's manifest.
    tempDir = await mkdtemp(join(tmpdir(), 'sightline-research-live-'));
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
      HARNESS_JS.replace('__FIXTURE_PORT__', String(fixturePort)).replaceAll('__CANARY__', CANARY), 'utf8');
    console.log('Temp extension copy: ' + tempExt);

    // 2. Inline fixture server on loopback (this driver only, no files).
    const fixtureBody = FIXTURE_HTML.replace('__CANARY__', CANARY);
    fixtureServer = createServer((request, response) => {
      const pathname = String(request.url || '').split('?')[0];
      if (pathname === FIXTURE_PATH) {
        response.writeHead(200, {
          'Content-Type': 'text/html; charset=utf-8',
          'Cache-Control': 'no-store',
        });
        response.end(fixtureBody);
      } else {
        response.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' }).end('Not found');
      }
    });
    await new Promise((resolve, reject) => {
      fixtureServer.once('error', reject);
      fixtureServer.listen(fixturePort, '127.0.0.1', resolve);
    });
    let fixtureReady = false;
    for (let i = 0; i < 60 && !fixtureReady; i += 1) {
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
      code: 'RESEARCH_LIVE_DRIVER_ERROR',
      checks: [{ name: 'Driver run', ok: false, detail: String((error && error.message) || error).slice(0, 300) }],
    };
  }

  const checks = Array.isArray(report?.checks) ? report.checks : [];
  for (const c of checks) {
    console.log((c.ok ? 'PASS' : 'FAIL') + ' - ' + c.name + (c.detail ? ' - ' + c.detail : ''));
  }
  const allPass = !failed && report?.ok === true && checks.length > 0 && checks.every(c => c.ok);
  console.log(allPass ? 'RESEARCH_LIVE_PASS' : 'RESEARCH_LIVE_FAIL');
  if (browserLabel) console.log('Browser: ' + browserLabel);
  await cleanup(allPass);
  process.exitCode = allPass ? 0 : 1;
}

await main();
