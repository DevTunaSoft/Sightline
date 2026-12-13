# Sightline Task Queue — durable handoff backlog

**Purpose:** one prioritized list of real, non-overlapping tasks with owners and
done-criteria, so a finished lane hands off to the next READY item without
waiting for a new instruction. Replenish only from verified requirements,
defects, or acceptance gaps — never invent busywork.

**Authority/order:** `AGENTS.md` + `CLAUDE.md` + master directive. Security
invariants (section 6 of CLAUDE.md) outrank queue order. Status words:
**PASS / FAIL / BLOCKED / NOT RUN / UNVERIFIED** — every PASS needs executed
evidence (command, exit code, counts, commit SHA, CI run where pushed).

## Handoff protocol (orchestrator-owned)

1. Each lane has ONE owner and disjoint write scope (own worktree/branch for
   code lanes; main lane owns `docs/HANDOFF.md`, this queue, and integration).
2. A lane finishes by reporting: files changed, exact evidence, commit SHA
   (code lanes commit locally in their worktree, never push), blockers.
3. Orchestrator reconciles: inspect diff, re-run focused + full checks on the
   settled tree, then mark the item DONE-EVIDENCE here and in HANDOFF.md.
4. Immediately dispatch the highest-priority QUEUED item whose dependencies
   are DONE and whose scope does not collide with a RUNNING lane.
5. Defects discovered mid-lane become new QUEUED items with reproduction
   evidence; they jump the queue only if they break build/CI/security.
6. Two identical failures → change approach or mark BLOCKED with evidence and
   move on. Never claim background work continues after the session ends; for
   persistent unattended cycles use the existing `tools/opencode-autopilot.mjs`
   (see `docs/OPENCODE_AUTOPILOT.md`), not a new orchestrator.

## RUNNING (as of 2026-12-12, develop `192d2d8`)

| Lane | Owner | Scope / worktree | Done-criteria |
|---|---|---|---|
| Q-GUI Slice 1: WPF approval + journal host | fixer (Go) | `Sightline-gui`, `feat/windows-approval-host-20261212`; `windows/src/Sightline.App`, Core journal reader/outcome API, `docs/DECISIONS.md` ADR | Build 0-warn, Core+Windows tests pass, `test-windows.ps1` PASS, local commit (no push) |
| Q-PANEL: panel settings persistence | fixer (Go) | `Sightline-panel`, `feat/panel-settings-persistence-20261212`; `extension/panel*.js`, `agent-panel.js`, panel tests | Focused + full `npm run check` PASS, local commit |
| Q-OBS: observer aria-hidden + invisible-frame fixes | fixer (Go) | `Sightline-observer`, `fix/observer-frame-visibility-20261212`; `extension/page-observer*.js`, observer tests | Focused observer tests + full check PASS, local commit |
| Q-SPIKE: shadow-DOM + live-debugger design | explorer (Go) | read-only, no worktree | Report with go/no-go, exact first slices |
| Q-CHROME-INSTALL: Chrome install retry | main (bg shell) | `winget source update` + install, fallback per-user `ChromeSetup.exe` | `chrome.exe` found + version recorded |
| Q-OLLAMA-INSTALL: Ollama install + SmolVLM2 pull | main (bg shell) | winget `Ollama.Ollama`, pull `hf.co/ggml-org/SmolVLM2-2.2B-Instruct-GGUF:Q4_K_M` | `ollama list` shows model; server answers `/api/tags` |

## Status update 2026-12-12 (later same day — supersedes RUNNING snapshot above)

- **Later still:** Chrome 159 installed (direct MSI; winget hash broken);
  Chrome DOM self-test PASS 19/19; Spike B live debugger check PASS
  (`DEBUGGER_CLICK_PASS`, headless — headful occlusion drops CDP input,
  environment artifact documented in HANDOFF). Shadow Slice 1 merged
  (`bfee2c2`, JS 364/364). Q8 docs lane running. GUI interactive acceptance
  is the next main-lane item; Q9 installer spike PASS (fx-dep 2.446 MiB).

- **Merged & verified:** Q-PANEL (`833a854`), Q-OBS (`c2a44fa`), Q-GUI code
  (`280044f`; interactive GUI acceptance NOT RUN — now main-lane Q4), Spike B
  code (`f8f67dc`; live run pending). JS **349/349**, Core **78/78**, safety **34/34**.
- **Q1 Edge half DONE** (PASS 19/19). **Chrome half BLOCKED** on operator
  clicking Install in the already-launched Google Installer window (+UAC).
- **Q2 DONE** (Node-origin PASS 38 chars/17783 ms). **Q3 DONE** (browser-origin
  PASS after PNG defect fix `68f62f7`; 331 chars/12129 ms). Issue #4 evidence complete.
- **RUNNING now:** Q-SHADOW fixer (open shadow-root observer slice, own worktree);
  Q4 GUI interactive acceptance (main lane, next); Spike B live run (main lane,
  needs Chrome install or Edge harness re-run with refreshed test copy).
- **Next dispatch order:** Q4 GUI interactive → Spike B live → Q-SHADOW integrate →
  Q8 docs truth pass (counts: JS 349, Core 78) → Q9 installer (needs Inno install).

- **Later still (same day):** installer merged minus CI job (`96a2524`; token
  lacks `workflow` scope — re-add CI job after `gh auth refresh -s workflow`);
  GUI hardening merged (`29550d1`, Core 98); shadow-live merged + live PASS
  (`e4fb0af`, JS 368); IPC spike PASS both browsers (Q10 transport proven);
  real-app scout: Notepad/Explorer PASS, CalculatorApp attach hang FAIL.
- **RUNNING now:** a11y fixer (P0/P1 GUI fixes) · attach-watchdog fixer
  (windowless fast-fail + attach timeout) · GUI off-thread UIA fixer (modal
  Approve hang) · IPC native-host fixer (read-only v1). Floor 4 maintained by
  cron `aut_269320fe2001Hoo26tfZ0b0hLDLV` (30 s, throttled nudge).
- **Queued follow-ups:** AFH/UWP window-based discovery; forwarder-pid window
  resolution; Name-carried value redaction scope; extension native client;
  installer CI job (workflow scope); GUI acceptance rerun after off-thread fix.

- **Later still:** attach watchdog (observer+executor+focus via shared guard)
  merged; IPC host + extension client merged (JS 384, Windows 63); handle-flake
  serialized test merged. Evidence: variance 18/18 (allocations stable, elapsed
  noisy), idle soak PASS short (GUI flat 118 MiB WS, 0 CPU), Yahoo audit FAIL
  coverage → fixture-test lane running.
- **RUNNING now:** a11y fixer · FlaUI hang investigator · IPC live verifier ·
  Yahoo fixture-tests fixer. Queued next: shared-automation refactor (after
  investigator verdict), AFH window-observe implementation, GUI acceptance rerun.

- **Later still (same day):** Hangfix Fix A landed (`98c02d4`, merged
  `cf02601`) — post-attach bound; GUI interactive acceptance rerun still
  **NOT RUN**. AFH GUI observe-window landed (`e064798`/`d310949`), AFH
  executor HWND wiring landed (`8ecb398`/`b5e112c`), and focus verifier HWND
  landed (`e27f6ae`/`081f3c6`); CLI observe-window was already **PASS**.
  Research pack core (`495c022`), UI button (`e0ecd8c`/`2d55656`), manual
  (`67546d1`), and intent wiring (`4b84b42`) landed; live browser E2E
  **NOT RUN**. Planner envelope prompt fix (`44df83e`) and premature-done
  prompt+retry gate (`9baf4d4`/`10e4bf6`) landed; live gemma3 planner retest
  still **FAIL** (premature done before gate; gate now landed but not
  live-retested). Manifest permissions pin test ported (`dfd119c`).
  Windows console interactive acceptance **PASS** on HEAD (`224` core,
  `130` windows, SetValue→Invoke→readback verified); modal GUI acceptance
  still **NOT RUN**.
- **Open blockers kept open:** modal GUI Approve hang rerun/acceptance; live
  Yahoo operator acceptance; installer CI push (workflow scope); code
  signing; long-session soak (Q11); live planner quality retest. None of
  these is closed by the landed code above.

## QUEUED — dispatch in order as dependencies clear

### Q1. Chrome installed-browser self-test (issue #3, Chrome half on this PC)
- Deps: Q-CHROME-INSTALL done. Owner: main.
- Method: isolated Chrome profile + `--load-extension` test copy + CDP
  openOptionsPage harness (same proven Edge method), flags include
  `--hide-crash-restore-bubble`; close via CDP `Browser.close` (no force-kill).
- Done: `SELF_TEST_PASS` with per-check lines recorded; Chrome version + SHA
  in HANDOFF follow-up. Edge already PASS 19/19 (2026-12-12).

### Q2. Ollama Node-origin acceptance (issue #4, script half)
- Deps: Q-OLLAMA-INSTALL done. Owner: main.
- Steps: probe `/api/show` with both `{model}` and `{name}` bodies (fix
  `d5b0f7c` sends both — record which the installed version requires);
  `node tools/ollama-acceptance.mjs --model hf.co/ggml-org/SmolVLM2-2.2B-Instruct-GGUF:Q4_K_M`.
- Done: exit 0 + `PASS: local image inference returned N characters in M ms`;
  record `ollama --version/list/ps`, RAM before/after. Close heavy apps first
  (CPU-only iGPU, 16 GB).

### Q3. Ollama browser-origin acceptance (issue #4, panel half — the actual gate)
- Deps: Q2 PASS. Owner: main (CDP harness page can run
  `extension/local-ai-self-test.js` unmodified; repo manifest unchanged).
- Set `OLLAMA_ORIGINS` (User env) to the exact extension origin of the loaded
  test copy, restart Ollama tray/server, verify non-403 with `Origin` header
  probe. Never `OLLAMA_ORIGINS=*`.
- Done: `LOCAL_AI_SELF_TEST_PASS` from extension origin + per-check PASS lines.

### Q4. Integrate GUI Slice 1 + interactive acceptance
- Deps: Q-GUI commit. Owner: main (review) → fixer for repairs in same worktree.
- Verify: diff review, build/tests, launch installed host against
  `Sightline.Windows.TestTarget`: Deny→no mutation/no journal; Approve
  SetValue→Verified+journal cleared; Approve Invoke→`UnknownEffect`+pending;
  restart with pending→reconciliation blocks; attest→cleared. CLI probes stay green.
- Done: merged to `develop`, exact-SHA CI green, HANDOFF entry, ADR present.

### Q5. Integrate panel persistence (Q-PANEL)
- Deps: Q-PANEL commit. Owner: main. Verify storage schema/defaults, run
  `npm run check`, merge. Done: merged + CI green on exact SHA.

### Q6. Integrate observer fixes (Q-OBS)
- Deps: Q-OBS commit. Owner: main. Verify new tests + no budget regressions,
  merge. Done: merged + CI green.

### Q7. Implement Q-SPIKE winner (shadow-DOM slice OR live-debugger fixture check)
- Deps: Q-SPIKE report. Owner: fixer (new worktree) per spike's first slice.
- Done: code+tests per spike acceptance, main reconciles and merges.

### Q8. Documentation truth pass
- Deps: Q4–Q6 integrated (so docs describe merged code). Owner: main (docs lane).
- Fix stale claims: FEATURE_STATUS "NOT RUN" list vs 2026-12-12 evidence,
  CLAUDE.md X-01/X-02/X-07/X-09 + §12 steps, ROADMAP acceptance lines,
  `cdp-input.js` banner comment vs S-17. Keep PASS/FAIL vocabulary exact.
- Done: docs commit pushed, CI green, no behavior claims without evidence.

### Q9. Installer v1 (per-user Inno, framework-dependent)
- Deps: Q4 merged (GUI host exists to install). Owner: fixer (new worktree)
  with oracle slice-2 scope; main verifies clean-profile install/upgrade/
  uninstall incl. pending-journal preservation. Unsigned-alpha + hashes.

### Q10. IPC v1 read-only spike → implementation (native messaging)
- Deps: Q4 merged; recorded decision for `nativeMessaging` permission
  (release-audit allowlist change — CLAUDE §11 gate, explicit ADR).
- Scope strictly read-only first: `--native-host` mode, versioned envelope,
  Chrome+Edge registry hosts, fail-closed on mismatch. No execute/confirm
  messages ever arm approvals.

### Q11. Long-session soak (idle CPU/RAM, browser heap)
- Deps: Q1–Q3 done. Owner: main/explorer. ≥30 min idle + repeated
  observe/act cycles; record working set/private/handles/threads slope,
  browser heap where measurable. Done: evidence table in HANDOFF.

### Q12. Cross-surface Assist + desktop risk tiers; Windows vision fallback
- Deps: Q4, Q10. Owner: TBD by oracle/gap audit order. Each surface keeps its
  own local single-use confirmation; no cross-surface approval forwarding.
  Windows Autonomous only after a desktop risk classifier exists.

## BLOCKED (needs user / external, do not fake)

- **Live Yahoo Mail acceptance (issue #5):** requires the operator's real
  account session. Never unattended, never with real credentials in fixtures.
  Fixture-only work may continue; status stays BLOCKED until operator runs it.
- **Code signing certificate:** purchase/identity step is the operator's;
  until then ship unsigned-alpha with published hashes (documented gate).
- **Modal GUI Approve hang rerun/acceptance:** Hangfix Fix A landed
  (`98c02d4`, merged `cf02601`) — post-attach bound; GUI interactive
  acceptance rerun still **NOT RUN** and modal GUI acceptance still
  **NOT RUN**. Windows console interactive acceptance **PASS** on HEAD
  (`224` core, `130` windows, SetValue→Invoke→readback verified) does not
  close this.
- **Installer CI push (workflow scope):** installer merged minus CI job;
  push of the CI job remains open until the `workflow` scope is available
  and the job is pushed/verified.
- **Live planner quality:** live gemma3 planner retest still **FAIL**
  (premature done before the gate); premature-done prompt+retry gate
  (`9baf4d4`/`10e4bf6`) has landed but has not been live-retested —
  retest **NOT RUN**.

## DONE-EVIDENCE (2026-12-12, this machine unless noted)

- Repo reconciled; PR #13 merged (`2bcd63d`, CI 48933556403 PASS); PR #8
  closed superseded after file-by-file equivalence diff.
- Baselines on `develop`: `npm run check` 322/322 PASS; .NET Core 65/65,
  Windows safety 34/34, interactive WPF PASS (15 elements, SetValue→Invoke).
- Edge installed self-test: `SELF_TEST_PASS` 19/19 (CDP harness, test-copy
  manifest with localhost fixture host permission only; repo manifest unchanged).
- X-01 debugger outcome verification: already implemented (`5b7154b`);
  verified 36/36 focused + 322/322 full + mock probes fail-closed.
- Benchmarks: core/planner + Windows probes measured; broken
  `benchmark:planner` implemented (`192d2d8`, 0.056 ms/op). Ollama `/api/show`
  body defect fixed (`d5b0f7c`). Checkpoint: HANDOFF 2026-12-12 entry.
- Hangfix Fix A landed (`98c02d4`, merged `cf02601`) — post-attach bound;
  GUI interactive acceptance rerun still **NOT RUN**.
- AFH GUI observe-window landed (`e064798`/`d310949`); AFH executor HWND
  wiring landed (`8ecb398`/`b5e112c`); focus verifier HWND landed
  (`e27f6ae`/`081f3c6`). CLI observe-window was already **PASS**.
- Research pack core (`495c022`), UI button (`e0ecd8c`/`2d55656`), manual
  (`67546d1`), and intent wiring (`4b84b42`) landed; live browser E2E
  **NOT RUN**.
- Planner envelope prompt fix (`44df83e`) and premature-done prompt+retry
  gate (`9baf4d4`/`10e4bf6`) landed; live gemma3 planner retest still
  **FAIL** (premature done before gate; gate now landed but not
  live-retested).
- Manifest permissions pin test ported (`dfd119c`).
- Windows console interactive acceptance **PASS** on HEAD (`224` core,
  `130` windows, SetValue→Invoke→readback verified); modal GUI acceptance
  still **NOT RUN**.
