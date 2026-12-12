# Sightline Architecture Decision Register

Use this register for consequential design decisions. Decisions are not implementation proof. Add new entries rather than silently reversing the rationale. Each record should identify context, alternatives, choice, tradeoffs, revisit triggers and affected requirement IDs.

## ADR-001 — Windows-first product with browser companion

**Status:** Accepted product direction; standalone Windows functionality remains under development.

**Decision:** Sightline is a lightweight Windows app, retaining a Chrome/Edge extension for webpage semantics instead of replacing browser profiles with a heavy embedded browser.

**Rationale:** Browser DOM/accessibility access provides precise web interactions while Windows UIA covers desktop software. Separation avoids duplicating browser functionality.

**Tradeoff:** Requires a secure local IPC boundary and two deployment surfaces.

**Revisit if:** Browser integration proves impossible within acceptable permissions or resource budgets.

**Related:** SLP-001, SLP-005, SLP-008, SLP-014.

## ADR-002 — Structured data before visual model calls

**Status:** Accepted principle.

**Decision:** Prefer DOM, accessibility tree, UIA, native interfaces and deterministic rules; use region-of-interest OCR or vision only as a fallback.

**Rationale:** Lower memory, CPU, model tokens and hallucination risk. Better verifiability.

**Tradeoff:** Poorly labeled or graphical applications require fallback handling.

**Revisit if:** Quantitative tests show a particular surface cannot be understood through structured inputs.

**Related:** SLP-001, SLP-002, SLP-005, SLP-009, SLP-012.

## ADR-003 — Local-first and no permanently loaded heavyweight AI

**Status:** Accepted principle; tiny GGUF runtime remains planned.

**Decision:** Deterministic capabilities must work without model inference; optional small local model can assist with routing, and Ollama/local inference can handle harder reasoning/vision when needed.

**Rationale:** Privacy, offline functionality and lower baseline resource footprint.

**Tradeoff:** Model setup and capability discovery need explicit user-facing diagnostics. No assumption that any local model is accurate enough before testing.

**Related:** SLP-002, SLP-009, SLP-012, SLP-016.

## ADR-004 — Safety enforced by trusted code

**Status:** Accepted principle; end-to-end cross-surface gate remains to be verified.

**Decision:** Models propose typed plans; trusted code checks authorization, state and safety before acting and verifies postconditions. High-impact actions require confirmation by default.

**Rationale:** Model responses and webpage content are untrusted and cannot directly execute commands or override user intent.

**Tradeoff:** Some workflows must stop for human involvement.

**Related:** SLP-003, SLP-004, SLP-006, SLP-010, SLP-013.

## ADR-005 — Bounded resources and evidence as release requirements

**Status:** Accepted principle; measurements are incomplete.

**Decision:** Every long-lived cache, model, snapshot, log, queue, timer, retry and background process requires explicit lifetime and caps. Maintain structured verification evidence.

**Rationale:** Small footprint and explainable failure are product requirements, not secondary optimizations.

**Tradeoff:** Bounds may truncate information; truncation must be visible in diagnostics.

**Related:** SLP-011, SLP-012, SLP-013.

## ADR-006 — WPF approval host in Sightline.App; journal completion-with-outcome

**Status:** Accepted for slice 1; interactive GUI acceptance by the main lane pending.

**Decision:** The production Windows approval + journal-reconciliation host lives in the existing `Sightline.App` project as a console-subsystem `Exe` with `UseWPF=true` and a hand-written `Main` that branches before touching WPF: `--resource`, `--resource-session`, `--resource-soak`, `--component-resource`, and `--observe` keep running headless exactly as before, and a no-arguments launch opens the operator approval console. The host constructs one `WindowsAutomationSession` wired to a concrete `OneShotDesktopActionApproval` and `FileDesktopMutationJournal`; the executor sees only interfaces, and the approval dialog's Approve handler is the only call site of `ArmAfterUserConfirmation`. The durable journal uses the fixed per-user path `%LocalAppData%\Sightline\journal\pending-mutation.txt`, provisioned (created and ACL-hardened to the current user only) by trusted App host code. `SIGHTLINE_JOURNAL_DIR` is a test seam only: it must be fully qualified, still gets create+ACL provisioning, and skips fixed-root validation.

**Journal completion semantics:** `TryCompleteWithOutcome` accepts `VerifiedEffect`, `VerifiedNoEffect`, or `DiscardedUnreadable` and clears the pending file. Only trusted host attestation paths may use the latter two: the operator attests from direct inspection of the target application that the effect did or did not happen, or explicitly discards an unreadable record after a scary confirmation. `TryCompleteVerified` delegates to `VerifiedEffect`, preserving the executor's verified path exactly; the executor itself never attests — unverified effects stay preserved as unknown. A bounded reader (`TryReadPending`, 512-byte ceiling, header-validated) reports `None`/`Readable`/`Unreadable` summaries (pid, HWND, record id, kind, timestamp only) and never throws or auto-clears.

**Options rejected:** a separate `Sightline.Host` WPF project (kept only as build fallback; `Exe`+`UseWPF`+custom `Main` built cleanly in App, so no second project was introduced); `WinExe` subsystem (would break headless probe stdout/exit-code contracts); user-editable journal path (the pending record is a trust boundary — a webpage/model-chosen or casual path could bypass reconciliation); ACL/directory provisioning inside Core (Core stays UI/OS-light per architecture tests; `DesktopMutationJournalPaths` is pure path logic).

**Rationale:** Keeps one shipped binary, one trust boundary, and the existing CLI probe surface. The executor consumes approval before its journal check, so the host must never arm on a pending journal; completion-with-outcome gives the operator an honest reconciliation path that neither auto-retries nor silently clears unknown effects.

**Tradeoff:** The console subsystem shows a console window behind the GUI on some launches; slice 1 has no planner, so the operator manually picks window/element/action. Rejected/expired approvals require a fresh observe→approve cycle.

**Revisit if:** Console-subsystem hosting causes visible UX problems in interactive acceptance (then move the GUI to the fallback Host project), or a signed installer wants a `WinExe` frontend with a separate headless probe binary.

**Related:** SLP-003, SLP-004, SLP-010, SLP-013.

## Proposed future decisions — do not presume accepted

- Browser↔Windows IPC transport, authentication, message and permission protocol.
- Small model benchmark candidates, quality thresholds and unload/streaming policy.
- Persistent task journal integrity, replay semantics and crash recovery.
- Screen capture redaction, storage and diagnostic export user controls.
- Installer packaging, update migration and signing requirements.

**Template for new ADR:** ID / Date / Status / Context / Decision / Options rejected / Rationale / Consequences / Revisit trigger / Requirement IDs / Relevant branch, PR and tests.
