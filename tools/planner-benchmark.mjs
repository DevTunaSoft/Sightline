// Local planner-prompt benchmark (synthetic fixture only; no network, no model).
// Measures planner-core payload construction cost so prompt-budget changes can
// be compared on the same machine. Fixture is synthetic — not a captured page.
import { readFile } from 'node:fs/promises';
import { performance } from 'node:perf_hooks';
import {
  compactPlannerSnapshot,
  estimatePlannerTokens,
  makePlannerPayload,
} from '../extension/planner-core.js';

const snapshotPath = process.argv[2] || 'tests/fixtures/planner-snapshot.sample.json';
const iterations = Number(process.env.SIGHTLINE_PLANNER_BENCH_ITERATIONS || process.argv[3] || 200);
if (!Number.isInteger(iterations) || iterations < 1 || iterations > 100000) {
  console.error('FAIL: iterations must be an integer between 1 and 100000.');
  process.exit(2);
}

let snapshot;
try {
  snapshot = JSON.parse(await readFile(snapshotPath, 'utf8'));
} catch (error) {
  console.error(`FAIL: cannot load snapshot fixture ${snapshotPath}: ${error.message}`);
  process.exit(2);
}
if (!snapshot || !Array.isArray(snapshot.elements)) {
  console.error('FAIL: snapshot fixture must contain an elements array.');
  process.exit(2);
}

const MODEL = 'gemma3:4b';
const GOAL = 'Synthetic benchmark: locate the search box and describe the first result.';
const payloadArgs = { model: MODEL, goal: GOAL, snapshot, timeline: [], mode: 'assist' };

try {
  for (let i = 0; i < 20; i += 1) makePlannerPayload(payloadArgs);
} catch (error) {
  console.error(`FAIL: planner payload construction rejected the fixture: ${error.message}`);
  process.exit(3);
}

const heapBefore = process.memoryUsage().heapUsed;
let checksum = 0;

let start = performance.now();
for (let i = 0; i < iterations; i += 1) {
  const compact = compactPlannerSnapshot(snapshot);
  checksum += compact.elements.length;
}
const compactMs = performance.now() - start;

start = performance.now();
let payload = null;
let messageChars = 0;
let estimatedTokens = 0;
for (let i = 0; i < iterations; i += 1) {
  payload = makePlannerPayload(payloadArgs);
  messageChars = payload.messages.reduce((sum, m) => sum + m.content.length, 0);
  checksum += messageChars;
}
const payloadMs = performance.now() - start;
estimatedTokens = estimatePlannerTokens(payload.messages);
const heapDeltaBytes = process.memoryUsage().heapUsed - heapBefore;

const result = {
  tool: 'planner-benchmark',
  fixture: snapshotPath,
  synthetic: true,
  model: MODEL,
  iterations,
  elements: snapshot.elements.length,
  compactSnapshotMs: Number(compactMs.toFixed(2)),
  compactSnapshotMsPerOp: Number((compactMs / iterations).toFixed(3)),
  makePayloadMs: Number(payloadMs.toFixed(2)),
  makePayloadMsPerOp: Number((payloadMs / iterations).toFixed(3)),
  messageChars,
  estimatedTokens,
  heapDeltaBytes,
  checksum,
};
console.log(JSON.stringify(result, null, 2));
console.log(`compactPlannerSnapshot: ${result.compactSnapshotMsPerOp} ms/op (${iterations} ops)`);
console.log(`makePlannerPayload: ${result.makePayloadMsPerOp} ms/op (${iterations} ops), ${messageChars} message chars, ~${estimatedTokens} estimated tokens, heap delta ${heapDeltaBytes} B`);
