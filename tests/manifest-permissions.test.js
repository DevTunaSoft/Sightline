import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const manifestUrl = new URL('../extension/manifest.json', import.meta.url);
const extensionDirUrl = new URL('../extension/', import.meta.url);
const pageAgentUrl = new URL('../extension/page-agent.js', import.meta.url);

// Pinned per audit: any change here is a deliberate permission review,
// not an incidental manifest edit.
const EXPECTED_PERMISSIONS = [
  'sidePanel',
  'activeTab',
  'debugger',
  'scripting',
  'storage',
  'nativeMessaging',
];

// Extension code reaches Ollama only via LOCAL_API (http://127.0.0.1:11434
// in extension/vision-core.js); the unused localhost entry removed on
// develop must not return.
const EXPECTED_HOST_PERMISSIONS = [
  'http://127.0.0.1:11434/*',
];

// page-agent.js plus its transitive relative-import closure.
const EXPECTED_WEB_ACCESSIBLE_RESOURCES = [
  'page-agent.js',
  'page-observer.js',
  'page-observer-core.js',
  'ref-registry.js',
  'dom-action-adapter.js',
  'action-protocol.js',
  'action-executor-core.js',
  'safety-gate.js',
];

async function readManifest() {
  return JSON.parse(await readFile(manifestUrl, 'utf8'));
}

// Deterministic BFS over relative static imports, relative to extension/.
async function importClosure(startUrl) {
  const visited = new Set();
  const queue = [startUrl];
  while (queue.length > 0) {
    const url = queue.shift();
    if (visited.has(url.href)) continue;
    visited.add(url.href);
    const source = await readFile(fileURLToPath(url), 'utf8');
    const pattern = /\bimport\s+(?:[^'"]*?\s+from\s+)?['"]([^'"]+)['"]/g;
    for (const match of source.matchAll(pattern)) {
      const specifier = match[1];
      if (!(specifier.startsWith('./') || specifier.startsWith('../'))) continue;
      if (!specifier.endsWith('.js')) continue;
      const imported = new URL(specifier, url);
      if (!visited.has(imported.href) && !queue.some((queued) => queued.href === imported.href)) {
        queue.push(imported);
      }
    }
  }
  const prefix = extensionDirUrl.href;
  return [...visited]
    .map((href) => decodeURIComponent(href.slice(prefix.length)))
    .sort();
}

test('manifest permissions are exactly the pinned set', async () => {
  const manifest = await readManifest();
  assert.deepEqual(manifest.permissions, EXPECTED_PERMISSIONS);
});

test('manifest host_permissions are exactly the 127.0.0.1 Ollama endpoint', async () => {
  const manifest = await readManifest();
  assert.deepEqual(manifest.host_permissions, EXPECTED_HOST_PERMISSIONS);
});

test('manifest grants no <all_urls> via permissions or host_permissions', async () => {
  const manifest = await readManifest();
  const declared = [
    ...(manifest.permissions || []),
    ...(manifest.host_permissions || []),
  ];
  assert.equal(declared.includes('<all_urls>'), false);
  assert.doesNotMatch(JSON.stringify(declared), /<all_urls>/);
});

test('web_accessible_resources match the page-agent.js import closure, http/https only', async () => {
  const manifest = await readManifest();
  const entries = manifest.web_accessible_resources || [];
  assert.equal(entries.length, 1);

  // Exact declared list, then equality with the computed import closure
  // (sorted, so declaration order does not drive the closure check).
  assert.deepEqual(entries[0].resources, EXPECTED_WEB_ACCESSIBLE_RESOURCES);
  assert.deepEqual([...entries[0].resources].sort(), await importClosure(pageAgentUrl));
  assert.deepEqual(
    [...EXPECTED_WEB_ACCESSIBLE_RESOURCES].sort(),
    await importClosure(pageAgentUrl),
  );

  assert.deepEqual(entries[0].matches, ['http://*/*', 'https://*/*']);
  for (const matchPattern of entries[0].matches) {
    assert.match(matchPattern, /^https?:\/\//);
    assert.doesNotMatch(matchPattern, /<all_urls>/);
  }
});

test("CSP extension_pages includes script-src 'self'", async () => {
  const manifest = await readManifest();
  const csp = manifest.content_security_policy?.extension_pages || '';
  assert.match(csp, /script-src\s+'self'/);
});
