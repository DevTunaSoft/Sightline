import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const fixtureUrl = new URL('./fixtures/shadow-host.html', import.meta.url);
const toolUrl = new URL('../tools/verify-shadow-live.mjs', import.meta.url);
const repoManifestUrl = new URL('../extension/manifest.json', import.meta.url);

test('shadow fixture has light controls, open hosts, sensitive canary field, and no external URLs', async () => {
  const html = await readFile(fixtureUrl, 'utf8');
  assert.match(html, /<title>Sightline Shadow Fixture<\/title>/);
  // Open shadow hosts: outer host plus the nested host inside it.
  assert.ok((html.match(/attachShadow\(\{\s*mode:\s*'open'\s*\}\)/g) || []).length >= 2);
  assert.match(html, /id="shadow-host"/);
  assert.match(html, /id="nested-host"/);
  // Preceding sibling host makes the nested host the second host in s1,
  // so nested contents report the s1/s2 path the live tool asserts.
  assert.match(html, /id="shadow-badge-host"/);
  assert.match(html, /<button[^>]*>Shadow action<\/button>/);
  assert.match(html, /<button[^>]*>Nested shadow action<\/button>/);
  // Light-DOM controls remain present beside the shadow host.
  assert.match(html, /<button[^>]*>Light action<\/button>/);
  assert.match(html, /<label[^>]*for="light-search"[^>]*>Search<\/label>/);
  assert.match(html, /<input[^>]*id="light-search"[^>]*type="search"/);
  // Sensitive shadow textbox: same-shadow label, password-bearing id, canary value.
  assert.match(html, /<label[^>]*for="[^"]*password[^"]*"[^>]*>Enter password<\/label>/);
  assert.match(html, /<input[^>]*id="[^"]*password[^"]*"[^>]*value="synthetic-secret-shadow-live"/);
  // Inline script only: no external resources of any kind.
  assert.doesNotMatch(html, /https?:\/\//);
  assert.doesNotMatch(html, /<script[^>]+src=/i);
  assert.doesNotMatch(html, /<link\b/i);
  assert.doesNotMatch(html, /<iframe\b/i);
});

test('shadow live tool uses headless CDP loadUnpacked and patches only the temp copy manifest', async () => {
  const tool = await readFile(toolUrl, 'utf8');
  // Dedicated ports must not clash with the main lane fixture server (8765).
  assert.match(tool, /8767/);
  assert.match(tool, /9224/);
  // Headless handling and the Chrome loadUnpacked path are present.
  assert.match(tool, /--headless=new/);
  assert.match(tool, /Extensions\.loadUnpacked/);
  assert.match(tool, /loadUnpacked/);
  // Edge alternative still loads the temp copy without loadUnpacked.
  assert.match(tool, /--edge/);
  assert.match(tool, /--load-extension=/);
  // Proven harness flow: options page, fixture activation, bridge observe, result title.
  assert.match(tool, /openOptionsPage/);
  assert.match(tool, /observeActiveTab/);
  assert.match(tool, /SELFTEST_RESULT/);
  assert.match(tool, /unhandledrejection/);
  assert.match(tool, /shadow-host\.html/);
  assert.match(tool, /SHADOW_LIVE_PASS/);
  assert.match(tool, /SHADOW_LIVE_FAIL/);
  // The copy is made from the repo extension dir into a temp dir...
  assert.match(tool, /cp\(extensionSrc,\s*tempExt/);
  // ...and the manifest that gets patched is addressed inside that temp copy,
  // never by joining the repo extension path with the manifest filename.
  assert.match(tool, /join\(tempExt,\s*'manifest\.json'\)/);
  assert.doesNotMatch(tool, /writeFile\(\s*join\(extensionSrc/);
  assert.doesNotMatch(tool, /join\(repoRoot,\s*'extension',\s*'manifest\.json'\)/);
  assert.doesNotMatch(tool, /join\(extensionSrc,\s*'manifest\.json'\)/);
});

test('repository manifest stays free of harness and fixture-port patching', async () => {
  const manifest = JSON.parse(await readFile(repoManifestUrl, 'utf8'));
  assert.equal(manifest.options_page, undefined);
  assert.doesNotMatch(JSON.stringify(manifest.host_permissions || []), /8767/);
  assert.doesNotMatch(JSON.stringify(manifest), /harness\.html/);
});
