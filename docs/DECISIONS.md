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

## ADR-007 — Per-user Inno Setup installer for v1

**Date:** 2026-12-12

**Status:** Accepted for v1 (unsigned alpha); CI compile is the main lane's exact-SHA verification, and a clean-profile install test remains pending.

**Context:** The framework-dependent win-x64 publish is small (spike-verified at 2,565,313 bytes / 17 files) but requires the Microsoft .NET Desktop Runtime 8.0 (x64) on the target machine; the self-contained single-file publish ballooned to 155 MiB and was rejected. The durable mutation journal (`%LocalAppData%\Sightline\journal\pending-mutation.txt`, ADR-006) records actions whose effects could not be verified — losing it on install/upgrade/uninstall would silently discard an unknown-effect record the operator must reconcile. No native messaging host or browser↔Windows IPC surface exists yet, so there is nothing legitimate to register in the browser vendors' native-hosting registry keys in v1.

**Decision:** Ship a per-user Inno Setup installer (`windows/installer/Sightline.iss`): `PrivilegesRequired=lowest`, `DefaultDirName={localappdata}\Programs\Sightline`, a frozen `AppId` GUID (`{CE45A9A1-B8C2-41B5-BAA5-1188421B14BF}`, never regenerated), framework-dependent publish payload with `*.pdb` excluded into `{app}`, a staged extension copy at `{localappdata}\Sightline\extension`, and per-user Start Menu/desktop shortcuts only (desktop icon behind an unchecked-by-default task). The journal directory is created if missing by installer Pascal code and is deliberately absent from `[Files]` and `[UninstallDelete]` (and from any tracked `[Dirs]` entry), so install, upgrade, and uninstall preserve it untouched; both install and uninstall warn via `HasPendingJournal` when a pending record exists. `CloseApplications` uses `AppMutex=Sightline.App`, matching the GUI single-instance mutex acquired only on the `Sightline.App` no-arguments path (`ApprovalHost.Run()` on its STA thread): a second GUI launch exits 0 with an "already running" message on stderr, while every CLI flag path stays mutex-free. The installer fail-fast checks for the .NET Desktop Runtime 8.0 (x64) by enumerating `8.0.*` registry values in both registry views plus the shared-framework folder, and aborts with download instructions if absent. The numeric Inno version is derived by `tools/build-installer.ps1` from the single source in `package.json` (`0.2.0-alpha.0` → `0.2.0.0`) and passed to ISCC; the `.iss` file refuses to compile without that derive step. Native-host registry registration is documented in the `.iss` as future work and writes no keys in v1.

**Options rejected:** per-machine install (forces elevation for a per-user product and splits the extension/journal paths from the user context that owns them); self-contained single-file publish (155 MiB violates the bounded-footprint requirement of ADR-005); bundle/deploy the .NET runtime in v1 (installer size and servicing burden; revisit if clean-profile testing shows the prerequisite is an unacceptable friction); delete the journal directory on uninstall (data loss for an unreconciled unknown-effect record — preservation is the safe default even though it leaves files behind); write native-host registry keys now (no host binary, manifest, or IPC exists to register — dead keys would be misleading); `[Dirs]` entry for the journal (tracked directories may be removed on uninstall when empty; untracked Pascal creation guarantees preservation).

**Rationale:** Per-user install matches where the journal, the extension copy, and the user's browser profiles already live, needs no elevation, and keeps the upgrade identity stable via the frozen AppId. Preserving the journal across every installer lifecycle event maintains ADR-006's reconciliation contract: an unverified effect stays visible until the operator resolves it, and the installer never becomes a silent way to discard it.

**Tradeoff:** A target machine without the .NET Desktop Runtime 8.0 (x64) cannot install until the user fetches it (the installer says so and links the download). Per-user shortcuts only means one user profile per machine per install. Uninstall intentionally leaves the journal directory (and a copied extension folder is removed, but the journal is not) — documented in the post-install notes. The GUI remains console-subsystem (ADR-006), so a console window may appear behind it.

**Revisit if:** clean-profile install testing shows the runtime prerequisite blocks adoption (then consider a bootstrapper or bundled runtime); the native messaging host ships (add per-user HKCU native-host keys with matching uninstall cleanup as one designed change); a signed production installer replaces the unsigned alpha (see ADR-008); or per-machine/multi-user deployment is requested.

**Related:** SLP-001, SLP-003, SLP-005, SLP-008, SLP-013.

## ADR-008 — Unsigned alpha installer with published SHA-256 hashes for v1

**Date:** 2026-12-12

**Status:** Accepted for v1 alpha only; production signing is required before any stable/public release.

**Context:** v1 has no code-signing certificate. Shipping an unsigned installer triggers Windows SmartScreen warnings, which can either block a legitimate alpha test or train users to ignore warnings. Hashes published alongside the artifact give integrity verification (detecting corruption or substitution in transit/storage) but not publisher authentication.

**Decision:** Ship the v1 installer unsigned, always accompanied by `SHA256SUMS.txt` (generated by `tools/build-installer.ps1` next to the installer and uploaded with it as a CI artifact). Documentation and post-install notes state plainly that the build is unsigned alpha, instruct verifying the SHA-256 before running, and never imply publisher identity is verified by the hash alone. Production/stable releases must be code-signed (installer and executable, with timestamping) before they are published as anything other than clearly-labeled unsigned alpha artifacts.

**Options rejected:** delay the installer until signing is available (blocks clean-profile installation testing, which is the main remaining v1 verification); ship a self-signed certificate (no trust-chain benefit, adds a false sense of publisher verification); omit hashes (removes the only integrity check available in v1).

**Rationale:** For an alpha whose purpose is install-path verification, integrity-plus-honest-labeling is proportionate: the hash catches accidental corruption/substitution, the explicit unsigned-alpha labeling keeps the SmartScreen moment honest, and the signing gate before stable prevents the alpha posture from becoming the production posture by inertia.

**Tradeoff:** SmartScreen friction on first run; hash trust is only as strong as the channel publishing `SHA256SUMS.txt` alongside the installer. Users must be told to verify rather than click through reflexively.

**Revisit if:** any non-alpha release is planned; signing becomes available for CI (then sign in the installer job and publish the signature state in release notes); or clean-profile testing shows SmartScreen blocking is severe enough to gate the alpha audience.

**Related:** SLP-003, SLP-008, SLP-013.

## ADR-009 — Chrome/Edge native messaging IPC v1: read-only host, `nativeMessaging` permission

**Date:** 2026-12-12

**Status:** Accepted for v1 (host + protocol + tests + manifest/audit + installer registration). The extension client (`connectNative`) is a follow-up lane and is intentionally not wired in this change; installer compile on a machine with Inno Setup and the post-install pairing step remain to be verified by the main lane.

**Context:** The browser planning surface and the Windows desktop surface had no IPC boundary: the extension cannot ask the Windows side anything, and the Windows side cannot report desktop state to the browser. A spike (2026-12-12) proved MV3 `chrome.runtime.connectNative` → a `.cmd`-shimmed Node host (length-prefixed stdio JSON, ping→pong, Chrome killing the host on disconnect) in both Chrome and Edge. ADR-006 already requires the GUI host to construct its automation session with concrete approval/journal primitives; anything reachable from browser-supplied input must not inherit that authority. The extension manifest had no `nativeMessaging` permission, and the release audit's permission allowlist did not permit one. The installer (ADR-007) documented native-host registry registration as future work with no keys written.

**Decision:** Browser↔Windows IPC v1 is Chrome/Edge native messaging with a **read-only** host surface:

- **Same binary, separate mode.** `Sightline.App --native-host` is handled in `Program.Main` before the GUI mutex/STA path (it never acquires the `Sightline.App` GUI mutex; multiple short-lived hosts are expected, one per browser connection). Browsers launch the exe without that flag (live-captured argv: extension origin plus `--parent-window=<hwnd>`, piped stdin), so `Program.IsNativeHostMode` also enters host mode on redirected stdin with no args or a browser-origin first arg — while CLI probe flags never do; the exe-only manifest `path` below is therefore sufficient with no shim. It owns its own `WindowsAutomationSession` constructed with no approval and no mutation journal, and the host holds only its `IDesktopObserver` — the action executor is unreachable from IPC, and no journal is created, read, or cleared by this mode. Exit 0 on stdin EOF; exit 2 after a best-effort error reply on protocol-fatal framing errors.
- **Transport.** 4-byte little-endian length prefix + UTF-8 JSON on stdin/stdout (the native-messaging framing the spike proved in both browsers), processed by a single sequential message loop fed by a bounded reader pump. Hard caps: 64 KiB inbound, 256 KiB outbound, enforced before allocation from an untrusted length prefix. stdout is protocol-only; diagnostics go to stderr with type names and outcome codes only — never payloads, message ids, or exception messages.
- **Envelope and allowlist.** Every message is `{protocolVersion, messageId, type, payload}` with `protocolVersion` exactly `1`. The only inbound types are `hello`, `ping`, `status`, and `observeDesktop` (replies: `hello`, `pong`, `status`, `observeDesktop`, `error`). There are **no** execute/confirm/arm messages in v1 — those names, and every other type, are rejected as unknown. Wrong version, unknown type, malformed JSON, and invalid payloads fail closed to a bounded error reply (`{code, message}` with a static message; peer input is never echoed) and framing continues; only framing itself breaking (partial frame, zero/oversized length, stdin I/O error) is fatal.
- **`observeDesktop` is deliberately emaciated.** It accepts exactly one field — integer `processId` > 0 — and rejects any other payload key, so raw desktop refs, window handles, or snapshot ids supplied over IPC never reach the observer. The reply is a bounded summary only: `{processId, windowHandle, capturedAt, elementCount, truncated}`. Element names, values, automation ids, and refs are never sent in v1. A disconnect (stdin EOF) cancels an in-flight observation via a token linked to stdin close; observer failures become `observe_failed` error replies with no exception text.
- **Permission and registration.** `extension/manifest.json` gains the `nativeMessaging` permission (and only that), and `tools/release-audit.mjs` admits exactly that addition. The installer ships `windows/installer/native-host-manifest.json` (host name `sightline.windows`, `type: stdio`) into `{app}` and writes per-user HKCU `NativeMessagingHosts\sightline.windows` keys for Chrome and Edge pointing at it (`uninsdeletekey` cleanup included). The manifest is a **template**: `path` must be set to the installed `Sightline.App.exe` and `allowed_origins` to `chrome-extension://<installed extension ID>/` as a manual post-install pairing step. An unpacked extension's ID is derived from its staged path (`{localappdata}\Sightline\extension`) and is only known post-install; v1 does **not** invent a silent CRX install. Until pairing is done, Chrome/Edge refuse the connection — fail closed, by design.

**Options rejected:** a separate host binary/project (one shipped binary keeps one trust boundary, per ADR-006; the spike's `.cmd` shim was a spike expedient for launching Node, not the product shape); a local HTTP/WebSocket endpoint (the browser already provides a per-connection, origin-gated stdio channel via native messaging, with the browser killing the host on disconnect — no listening socket, no port, no extra attack surface); returning element-level detail from `observeDesktop` in v1 (names/values are exactly the untrusted-data leak this surface must not create before a redaction/approval design exists); accepting desktop refs over IPC (refs are host-minted leases tied to a snapshot the peer cannot be trusted to name); writing a "ready" manifest with a guessed extension ID or `allowed_origins` wildcard (would silently widen who may spawn the host; a placeholder that refuses to connect is safer); silent CRX installation to fix the extension ID (out of scope and a different trust decision).

**Rationale:** Native messaging gives per-connection process lifetime, browser-enforced origin gating (`allowed_origins`), and no network surface for free. Making the v1 surface read-only lets the browser↔Windows boundary exist and be tested end-to-end (framing, versioning, caps, disconnect semantics) before any action-bearing message is even designed, and keeps the ADR-006 approval/journal authority reachable only from the local GUI operator. The emaciated `observeDesktop` summary proves the observe path (including disconnect-cancellation) without disclosing desktop content to webpage-adjacent code.

**Tradeoff:** The extension cannot yet do anything useful with the summary beyond liveness/capability discovery, so IPC v1 alone changes no user-visible behavior — the `connectNative` client, a richer observe contract, and any action messages are follow-ups that each need their own safety design. Pairing is manual: a user who skips it gets a refused connection, not a working host, and the installer cannot verify they did it. Observation still inherits the FlaUI observer's attach behavior — a hung `Application.Attach` is bounded only by the disconnect token where the observer honors it, so an attach watchdog remains a separate concern (see residuals in the implementing change). Chrome may leak a console window behind the console-subsystem host on some launches (same ADR-006 tradeoff).

**Revisit if:** the extension client needs element-level desktop detail (then design a redacted, approval-gated observe contract first); an action-bearing IPC message is proposed (then it needs the ADR-006 approval/journal wiring and its own ADR — never a silent allowlist addition); Chrome/Edge change native-messaging framing or origin rules; stable-path/CRX distribution fixes the extension ID at build time (then the installer can generate a paired manifest instead of shipping a template); or attach-hang field reports appear (then add the observer watchdog before widening the surface).

**Related:** SLP-001, SLP-003, SLP-005, SLP-008, SLP-013, SLP-014.

## Proposed future decisions — do not presume accepted

- Browser↔Windows IPC beyond read-only v1 (ADR-009): extension client wiring, any element-detail observe contract, and any action-bearing messages.
- Small model benchmark candidates, quality thresholds and unload/streaming policy.
- Persistent task journal integrity, replay semantics and crash recovery.
- Screen capture redaction, storage and diagnostic export user controls.
- Production installer signing and update migration (v1 per-user packaging and the unsigned-alpha hashes policy are decided by ADR-007/ADR-008).

**Template for new ADR:** ID / Date / Status / Context / Decision / Options rejected / Rationale / Consequences / Revisit trigger / Requirement IDs / Relevant branch, PR and tests.
