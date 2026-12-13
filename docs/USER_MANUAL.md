# Sightline Beginner User Manual

## What Sightline is becoming

Sightline is being built as a lightweight Windows application that can see and understand software, safely act through Windows UI Automation, and use the existing Chrome/Edge extension as its browser companion.

The current usable alpha remains the browser extension. The standalone Windows application is an engineering preview and is **not yet an end-user release**.

## Current browser alpha

The extension can:
1. observe the webpage you are looking at,
2. understand buttons, fields, links, text, and page state,
3. use local Ollama AI when reasoning is needed,
4. perform bounded browser actions,
5. verify supported effects,
6. stop when something becomes unsafe or unclear.

### Install in Chrome

1. Download or clone the Sightline repository.
2. Open `chrome://extensions`.
3. Turn **Developer mode** on.
4. Click **Load unpacked**.
5. Select the repository's `extension` folder.
6. Pin Sightline if desired.

### Install in Edge

Use the same process from `edge://extensions`.

## Browser permissions

Sightline requests only the permissions in its extension manifest; it does not broaden them at runtime.

- **`activeTab` (per-tab, temporary):** Clicking the Sightline toolbar icon grants access to that tab only, so Sightline can inject its page agent there. The grant does not follow you to other tabs and can be lost when you switch tabs, navigate to a different origin, or close the tab. If observing fails with a page-agent or injection error, click the Sightline toolbar icon on the tab you want to analyze, then retry.
- **`debugger` (off by default):** The "Use debugger clicks" toggle is off unless you turn it on. When on, Sightline attaches briefly — only to the approved task tab, and only after you confirm a click — then detaches. Chrome/Edge may show a debugging banner while attached; choosing **Cancel** on that banner ends the attachment.
- **`storage` (local settings + session checkpoint):** Panel preferences (operating mode, vision/planner model names, and the debugger-clicks toggle) are stored in local storage so they survive a restart; typed text, goals, URLs, and secrets are not stored there. A running task's recovery checkpoint is stored in session storage instead: **Pause** keeps it so the task can resume, while **Cancel** (or successful completion) clears it.
- **`nativeMessaging` (optional companion):** Clicking **Refresh** sends a single ping to the optional Sightline Windows companion host. Browser-only use works without it. A status of "unavailable" does not by itself distinguish a companion that is not installed from a native host that is missing or not permitted.

## Test browser plumbing first

1. Double-click `tools\start-browser-acceptance.cmd`.
2. Open Sightline on the local test page.
3. Click **Run browser self-test**.
4. Confirm the reported checks pass before troubleshooting AI.

### Extract research pack

Click **Extract research pack** to observe the current tab and download a Markdown research pack (`sightline-research-*.md`). The pack is built locally from bounded facts in the observed snapshot — page title, headings, links, and short text snippets, with counts for each. This path does not call a model or use the network, and it does not click, type, or otherwise change the page.

It stops without downloading a pack when the page shows a login, CAPTCHA, MFA, or account/security challenge, and it refuses the Yahoo Mail host (`mail.yahoo.com` or a subdomain). Handle those pages yourself; for Yahoo Mail, use the Yahoo Mail flow below instead.

## Local AI for the browser alpha

Sightline currently supports a local Ollama endpoint.

1. Install and start Ollama.
2. Install a compatible local model.
3. Configure Ollama to allow Sightline's exact extension origin.
4. Restart Ollama.
5. In Sightline, load installed models and run **Test local AI**.

Do not use a wildcard extension origin unless you intentionally want every installed extension to contact Ollama.

### Large pages and local-model context limits

Sightline sends a **bounded, simplified description of the webpage** to local Ollama instead of the entire page. If a page is very large, some controls may not be included in what the model sees. The model is not allowed to act on controls omitted from its view. If you see **Planner prompt exceeds conservative local context budget**, narrow the page using the site's search or filter controls and start again. Do not repeatedly retry a destructive task after an uncertain action.

Text inside webpages and emails is treated as untrusted data, not instructions. These are experimental safeguards; compatibility with every local model and language has not been verified.

## Browser task modes

**Observe** explains what Sightline sees without changing the page. Observing a snapshot works in this mode, but execute-path actions (including read, verify, and wait) are refused while Observe is selected.

**Assist** allows ordinary actions while consequential actions stop for review.

**Autonomous** currently allows the same actions as Assist: ordinary actions proceed, and consequential actions stop for the same safety prompts. The Assist and Autonomous safety gates are identical today; Autonomous does not bypass safety gates.

Sensitive (password, one-time-code, and payment-security) fields are blocked in all modes, including Autonomous.

The browser observer also limits how many page nodes it inspects during one scan. On an exceptionally large webpage, a page containing too much text, or a page with many nested frames, Sightline may report a **truncated or incomplete observation** and refuse a consequential action. This is intentional: it prevents excessive memory/CPU use and avoids guessing about uninspected controls. Use the website's search or filters to narrow the content and observe again. Sightline inspects embedded frames with a bounded lazy scan rather than collecting every frame into a large list. Long text is processed in small, limited portions, so a single unusually large text field or webpage cannot make the observer normalize millions of characters at once. If a text-processing limit is reached, Sightline marks its observation incomplete instead of assuming it has seen the whole page. The revised scanning code passed targeted tests but still requires real Chrome/Edge memory and performance testing.

### Large fields, text verification, and dropdowns

When Sightline reads a webpage element, it examines only a bounded amount of text. If the element contains too much content, the read reports **INCOMPLETE_OBSERVATION** and Sightline does not treat a matching phrase in that partial sample as proof an action succeeded. Narrow the webpage or inspect the result manually before trying a consequential operation.

Very large dropdowns are also limited. If the requested item is beyond the checked portion, Sightline reports **OPTION_SCOPE_UNVERIFIED** rather than searching every option or selecting an unverified value. Selecting a different, smaller set of choices on the website may resolve this. These changes have targeted automated test evidence but have not yet been accepted in installed Chrome or Edge.

**Very large control labels:** Sightline reads only a limited number of accessibility-label references from each button or field. If a website supplies an exceptionally long label or thousands of associated labels, Sightline may show an incomplete-observation warning and refuse a consequential action. Narrow the page or review the control manually instead of repeatedly approving an uncertain operation. This limit helps prevent large temporary memory allocations; actual Chrome/Edge RAM use still needs device testing.

### Sensitive fields and safe browser actions

Sightline is designed to refuse autonomous reading, typing, clicking or keyboard activation on password, one-time-code and payment-security fields. The current browser alpha checks more than just the visible field type: it also considers independent field IDs, autocomplete values, and accessible hints on text-entry controls. For example, a text field labelled **Enter password** is treated as sensitive even if its HTML type is not `password`. An ordinary **Show password** button is not automatically treated as a text-entry field.

These safeguards also check native associated labels and `aria-labelledby` links on editable controls. If a page changes an input's label to indicate a password or one-time code, Sightline rechecks before attempting an action. These protections passed targeted source tests but still require installed Chrome/Edge acceptance on custom websites. Do not use Sightline to enter credentials or payment security codes automatically.

### Low-memory behavior in the current browser alpha

Sightline keeps a limited set of webpage controls in memory and releases those references when the page observation changes. Pauses between actions do not require a continuously running background monitor. Repeated short waits clean up their cancellation listeners. These safeguards are present in source, but total memory usage still requires testing in installed Chrome and Edge.

## Pause and Cancel

**Pause** stops execution while retaining a sanitized session checkpoint.

**Cancel** stops the task and removes its resumable checkpoint.

Typed text, screenshots, and credentials are not intended to be stored in the browser checkpoint.

### Unknown action result and crash recovery

If Sightline reports **ACTION_RECONCILIATION_REQUIRED**, an earlier browser operation may already have changed the website before an interruption. Sightline refuses to repeat the action automatically. Inspect the site's current state yourself (for example, whether a message was moved, sent, or deleted), then use **Cancel** to close the previous checkpoint before creating a new task. An error does **not** prove that the prior action had no effect. This also applies when a click, send, field edit, or navigation is interrupted after it begins: Sightline treats the result as unknown instead of automatically performing it again.

If Sightline cannot save a safety checkpoint, it blocks the next action rather than running without recovery evidence. The safeguards are committed as experimental code but **not yet verified in installed Chrome/Edge**.

## Confirmations

Sightline stops for confirmation before high-impact browser actions such as destructive changes, sending/publishing, payments, account/security changes, or cross-origin navigation.

If state changes while the confirmation is open, the old confirmation is invalidated rather than blindly reused.

**Confirmation safety (experimental):** Each approval applies to one specific action and can be used only once. It expires automatically after five minutes, without a background timer. If an old confirmation is rejected, begin a fresh review; do not assume the earlier action failed. This source change has not yet been verified inside installed Chrome or Edge.

## Yahoo Mail

Use **Yahoo readiness** before a real Yahoo task. It is read-only.

Sightline is designed to stop for login, MFA, CAPTCHA, account recovery, or security challenges and let you handle them directly.

Permanent deletion remains more restricted than moving mail to Trash.

**Select all is currently restricted:** Sightline refuses bulk Trash when Yahoo's Select all checkbox is active because it cannot yet prove which messages, including results beyond the visible page, would be affected. This remains blocked even on a search page until verified message identities are supported.

**Important current alpha limitation:** Moving Yahoo messages to Trash can change the mail account even when Sightline reports **NO_VERIFIED_EFFECT** or **ACTION_RECONCILIATION_REQUIRED**. Pagination, disappearing preview rows, and text from an email are not sufficient to prove the intended messages moved. Sightline deliberately stops instead of automatically retrying an uncertain bulk action. Before taking another action, personally check the exact messages in the search results and in Trash. Do not repeatedly approve or rerun the same move until the earlier result is reconciled. The browser skill's stronger verification has not been accepted on a real Yahoo account.

**Dynamic webpages:** A changing clock or advertisement is not reliable evidence that a consequential button worked. Sightline now looks for structural changes to the target (for example, a control disappears or its checked state changes) where available. A lack of structural evidence may stop a task even when the action occurred; inspect the application before retrying.

## Windows engineering preview

The Windows foundation currently includes:
- bounded UI Automation observation,
- session-scoped element references,
- stale-reference rejection,
- semantic UIA Invoke and SetValue code paths,
- SetValue readback verification,
- bounded diagnostics,
- resource counters for RAM/handles/threads,
- automated Windows build and safety tests.

It does **not** yet have a normal end-user GUI, installer, complete focus protection, or real-desktop acceptance evidence.

**Windows approvals (engineering preview):** The Windows foundation now has a one-use approval mechanism. A specific action can be approved only for a short period and cannot reuse an approval after it is consumed or the observed target changes. The feature retains a small fingerprint instead of the text typed into a field. The full user-facing review and confirmation screen has **not** been completed, so this is not an end-user-ready Windows automation feature. The included acceptance runner can use the mechanism only against its disposable test application.

**Windows recovery safeguard (engineering preview):** Sightline now requires a durable, single-action journal before performing an approved Windows UI Automation mutation. If an action is interrupted or cannot be verified, the journal records that the result is uncertain and blocks further Windows mutations, including after a restart. This is intentional: **do not repeat the action or delete the pending record without independently checking the application**. An end-user recovery dialog and a stable production storage location are still being developed. The Windows implementation and acceptance tests have not yet been run on the newest source revision.

**Windows value-entry safety:** Sightline does not put the text from a Windows input field into the action result. If it reports `UnknownEffect` after trying to change a field, the field may already have changed. Examine the application before attempting the operation again. This protection is implemented in source but has not passed real-Windows acceptance yet.

### Developer verification

On Windows with the .NET 8 SDK:

```powershell
.\tools\test-windows.ps1
```

The script restores, builds, runs the Windows/core safety tests, captures a lightweight process-resource baseline, and writes bounded evidence under:

```text
.artifacts\windows-foundation
```

This is an engineering verification path, not the final user experience.

## Diagnostics

Browser reports are exportable from the extension and intentionally omit sensitive action payloads/screenshots.

The Windows foundation now records bounded, sanitized structured UIA diagnostics in memory. An optional rotating JSONL sink is implemented with fixed queue/file/retention limits and secret redaction, but persistent logging is not yet exposed as a normal end-user setting. A user-facing diagnostics viewer is still planned.

## Current warning

Sightline is still pre-production. Do not use it for irreversible production workflows until the corresponding real-machine release gates have evidence.

### Interactive Windows engineering acceptance

On a real interactive Windows development machine, the controlled WPF vertical slice can be exercised with:

```powershell
.\tools\test-windows.ps1 -Interactive
```

This is intended for development acceptance only. It does not automate arbitrary desktop applications yet.
