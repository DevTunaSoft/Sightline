import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const manifestUrl = new URL('../extension/manifest.json', import.meta.url);

test('manifest declares only the 127.0.0.1 Ollama host permission', async () => {
  const manifest = JSON.parse(await readFile(manifestUrl, 'utf8'));
  // Extension code reaches Ollama only via LOCAL_API (http://127.0.0.1:11434
  // in extension/vision-core.js); the unused localhost entry must not return.
  assert.deepEqual(manifest.host_permissions, ['http://127.0.0.1:11434/*']);
});
