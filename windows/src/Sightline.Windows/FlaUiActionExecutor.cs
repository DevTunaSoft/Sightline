using FlaUI.Core.AutomationElements;
using Sightline.Core;

namespace Sightline.Windows;

public sealed class FlaUiActionExecutor : IDesktopActionExecutor
{
    private readonly ElementLeaseRegistry<WindowsElementLocator> _leases;
    private readonly FlaUiElementResolver _resolver;
    private readonly UiaRuntimeOptions _runtimeOptions;
    private readonly UiaCircuitBreaker _circuitBreaker;
    private readonly DiagnosticRecorder? _diagnostics;
    private readonly IDesktopActionApproval? _approval;
    private readonly IDesktopMutationJournal? _journal;

    public FlaUiActionExecutor(
        ElementLeaseRegistry<WindowsElementLocator> leases,
        ObservationBudget? resolutionBudget = null,
        UiaRuntimeOptions? runtimeOptions = null,
        UiaCircuitBreaker? circuitBreaker = null,
        DiagnosticRecorder? diagnostics = null,
        IDesktopActionApproval? approval = null,
        IDesktopMutationJournal? journal = null)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _resolver = new FlaUiElementResolver(resolutionBudget);
        _runtimeOptions = runtimeOptions ?? UiaRuntimeOptions.Default;
        _runtimeOptions.Validate();
        _circuitBreaker = circuitBreaker ?? new UiaCircuitBreaker();
        _diagnostics = diagnostics;
        _approval = approval;
        _journal = journal;
    }

    public async ValueTask<ActionReceipt> ExecuteAsync(
        SemanticSnapshot snapshot,
        SemanticAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        if (!DesktopActionValidation.IsValid(action))
        {
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.ControlNotActionable, "Malformed or oversized desktop action."));
        }

        if (!_leases.TryResolve(
                snapshot.SnapshotId,
                snapshot.ProcessId,
                snapshot.WindowHandle,
                action.Ref,
                out var locator) ||
            locator is null)
        {
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.StateChanged, "Element reference is stale."));
        }

        // Sensitive observation intentionally erases identifying metadata. Check
        // the leased sensitivity flag BEFORE rejecting an unnamed locator, so
        // credential controls cannot be misreported as ordinary stale targets.
        if (locator.IsSensitive || SensitiveControlPolicy.IsSensitive(false, locator.Name, locator.AutomationId))
        {
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.PermissionDenied, "Sensitive control actions are not permitted."));
        }

        if (!locator.IsIdentifiable)
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.StateChanged, "Control lacks reliable identifying metadata."));

        // HWND fast-fail BEFORE consuming the one-shot approval: the snapshot
        // window must be a live window owned by the snapshot process, so a
        // bogus/destroyed/replaced handle (or a handle owned by another
        // process) can never be acted on and burning the approval (and
        // touching the journal) would be pure loss. This is fail-closed
        // WindowNotFound for every probe failure — invalid handle, not a
        // window, unavailable owner, or owner mismatch — including for a
        // live process whose requested window is not its main window
        // (AFH-style hosts). The probe is a local Win32 query; the circuit
        // is untouched because no provider is contacted.
        var probe = Win32WindowTarget.Probe(snapshot.WindowHandle);
        if (snapshot.WindowHandle <= 0 || !probe.IsWindow ||
            probe.OwnerProcessId <= 0 || probe.OwnerProcessId != snapshot.ProcessId)
            return Recorded(action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.WindowNotFound, "Target window is unavailable."));

        // All desktop mutations require a trusted, action-specific host approval.
        // A Windows approval UI has shipped (GUI slice 1); when no approval
        // provider is present, approval still defaults to DENY.
        // Snapshot/window/element identity must still be revalidated after approval.
        bool approved;
        try { approved = _approval?.IsApproved(snapshot, action) == true; }
        catch { approved = false; }
        if (!approved)
        {
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.ConfirmationRequired, "Explicit trusted Windows action approval is required."));
        }

        if (_journal is null)
            return Recorded(action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.PermissionDenied, "Durable Windows mutation journal is required."));

        // Avoid allocating a FlaUI automation session when a prior, unresolved
        // action already blocks mutation. Inaccessible journal state fails closed.
        bool pending;
        try { pending = _journal.HasPending; }
        catch { pending = true; }
        if (pending)
            return Recorded(action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.UnknownEffect, "Previous desktop action requires reconciliation."));

        if (!_circuitBreaker.TryEnter(snapshot.ProcessId))
        {
            return Recorded(
                action, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.UiaUnavailable, "UI Automation circuit is temporarily open."));
        }

        // Written by the guard's worker thread before the mutation, read by
        // the catches below (including on abandon/cancel paths where the
        // worker may still be alive), so this is an interlocked flag.
        var mutationStarted = 0;
        try
        {
            // Attach watchdog (FlaUiAttachGuard): FromHandle acquisition of
            // the snapshot HWND runs on the guard's worker thread bounded by
            // EffectiveAttachTimeout, and ALL remaining FlaUI/journal/
            // mutation work stays on that thread so no FlaUI object crosses
            // apartments. Pre-commit work (resolve/property reads) is
            // additionally bounded by TransactionTimeout until the worker
            // marks committed immediately before TryBegin and rechecks the
            // abandoned flag; on an uncommitted timeout the guard throws
            // before the journal is touched and the inner catch returns a
            // pre-mutation receipt. Once committed, the guard awaits this
            // worker to completion instead of abandoning it. No
            // Application.Attach/GetMainWindow is used, so a non-main window
            // of a multi-window owner is selected by HWND, never by first
            // window for the pid.
            ActionReceipt? receipt;
            try
            {
                receipt = await FlaUiAttachGuard.RunWithWindowWatchdogAsync<ActionReceipt>(
                    _runtimeOptions,
                    cancellationToken,
                    automation => automation.FromHandle(new IntPtr(snapshot.WindowHandle)),
                    (automation, window, isAbandoned, markCommitted) =>
                    {
                        if (isAbandoned())
                            return null;
                        if (window is null)
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                SightlineErrorCode.WindowNotFound, "Target window is unavailable.");

                        // Fail closed on any identity mismatch. The UIA
                        // inputs are read defensively: a provider refusing
                        // either identity reports 0, which the validator
                        // rejects. The Win32 inputs are the pre-watchdog
                        // probe, so a window replaced/reused between the
                        // probe and FromHandle mismatches the captured
                        // owner instead of silently adopting the new one.
                        long uiaWindowHandle = 0;
                        var uiaOwnerPid = 0;
                        try { uiaWindowHandle = window.Properties.NativeWindowHandle.ValueOrDefault; }
                        catch { uiaWindowHandle = 0; }
                        try { uiaOwnerPid = window.Properties.ProcessId.ValueOrDefault; }
                        catch { uiaOwnerPid = 0; }

                        var decision = WindowTargetValidator.Validate(
                            requestedHandle: snapshot.WindowHandle,
                            isWindow: probe.IsWindow,
                            win32OwnerPid: probe.OwnerProcessId,
                            uiaNativeHandle: uiaWindowHandle,
                            uiaProcessId: uiaOwnerPid);
                        if (!decision.Accepted)
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                decision.ErrorCode ?? SightlineErrorCode.StateChanged,
                                decision.Detail ?? "Target window identity changed.");

                        if (isAbandoned())
                            return null;

                        var element = _resolver.ResolveUnique(window, automation, locator, cancellationToken);
                        if (element is null)
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                SightlineErrorCode.StateChanged, "Target element changed or is ambiguous.");

                        // Re-check against the live provider before any side effect.
                        // Unknown password metadata is not permission to act.
                        var isPassword = Safe(() => element.Properties.IsPassword.Value, true);
                        var liveName = SafeText(() => element.Name);
                        var liveAutomationId = SafeText(() => element.AutomationId);
                        if (SensitiveControlPolicy.IsSensitive(isPassword, liveName, liveAutomationId))
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                SightlineErrorCode.PermissionDenied, "Sensitive control actions are not permitted.");

                        if (!Safe(() => element.IsEnabled, false))
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                SightlineErrorCode.ControlNotActionable, "Target control is disabled.");

                        // Persist a single bounded record *before* touching the provider.
                        // Missing storage and unresolved actions both fail closed.
                        cancellationToken.ThrowIfCancellationRequested();

                        // CRITICAL: final abandoned check immediately before
                        // TryBegin. If the caller already timed out/cancelled
                        // during attach, abort here without touching the
                        // journal or provider, so no mutation can land after
                        // a failure receipt has been returned.
                        if (isAbandoned())
                            return null;

                        // Commit point (ordered volatile protocol, see
                        // FlaUiAttachGuard): mark committed BEFORE the
                        // abandoned recheck immediately below, itself
                        // immediately before TryBegin. If the supervisor's
                        // post-attach timeout already wrote the abandoned
                        // flag, this recheck aborts before the journal; if
                        // the supervisor reads committed first, it awaits
                        // this worker instead of abandoning a begun mutation.
                        markCommitted();
                        if (isAbandoned())
                            return null;

                        bool durable;
                        try { durable = _journal.TryBegin(snapshot, action); }
                        catch { durable = false; }
                        if (!durable)
                            return HealthyFailure(action, snapshot.ProcessId, started,
                                SightlineErrorCode.UnknownEffect, "Unresolved or unavailable action journal; reconcile before retry.");

                        // An exception after this boundary may mean the action was applied.
                        Interlocked.Exchange(ref mutationStarted, 1);
                        cancellationToken.ThrowIfCancellationRequested();
                        var mutationReceipt = action.Kind switch
                        {
                            SemanticActionKind.Invoke => Invoke(element),
                            SemanticActionKind.SetValue => SetValue(element, action.Value),
                            _ => Fail(SightlineErrorCode.ControlNotActionable, "Unsupported semantic action.")
                        };

                        if (mutationReceipt.Ok && mutationReceipt.Verified)
                        {
                            bool cleared;
                            try { cleared = _journal.TryCompleteVerified(); }
                            catch { cleared = false; }
                            if (!cleared)
                                mutationReceipt = Fail(SightlineErrorCode.UnknownEffect,
                                    "Verified action could not clear its durable record; reconcile before retry.");
                            else
                                mutationReceipt = DesktopMutationOutcome.RequireVerifiedEffect(mutationReceipt);
                        }
                        else
                        {
                            // An accepted Invoke is NOT proof of an application effect.
                            // Preserve the file and mark the attempt as unknown; callers
                            // must not continue or replay it until independent review.
                            try { _journal.PreserveUnknown(); } catch { }
                            mutationReceipt = DesktopMutationOutcome.RequireVerifiedEffect(mutationReceipt);
                        }
                        _circuitBreaker.RecordSuccess(snapshot.ProcessId);
                        return Recorded(action, snapshot.ProcessId, started, mutationReceipt);
                    }).ConfigureAwait(false);
            }
            catch (AttachTimeoutException)
            {
                // Attach timeout or uncommitted post-attach timeout:
                // mutation cannot have begun and the journal is untouched
                // (the abandoned worker rechecks the flag after marking
                // committed, before TryBegin, and disposes on its own
                // thread).
                _circuitBreaker.RecordFailure(snapshot.ProcessId);
                return Recorded(action, snapshot.ProcessId, started,
                    Fail(SightlineErrorCode.UiaUnavailable, "UI Automation attach timed out."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (receipt is null)
            {
                // Worker aborted via the abandoned flag before TryBegin, so
                // no mutation began; fail closed without touching the journal.
                _circuitBreaker.RecordFailure(snapshot.ProcessId);
                return Recorded(action, snapshot.ProcessId, started,
                    Fail(SightlineErrorCode.UiaUnavailable, "UI Automation attach was abandoned."));
            }
            return receipt;
        }
        catch (OperationCanceledException)
        {
            _circuitBreaker.RecordNeutral(snapshot.ProcessId);
            if (Volatile.Read(ref mutationStarted) != 0)
            {
                try { _journal?.PreserveUnknown(); } catch { }
                return Recorded(action, snapshot.ProcessId, started,
                    Fail(SightlineErrorCode.UnknownEffect, "Action was interrupted after mutation began; reconcile before retry."));
            }
            RecordCancelled(action, snapshot.ProcessId, started);
            throw;
        }
        catch
        {
            _circuitBreaker.RecordFailure(snapshot.ProcessId);
            if (Volatile.Read(ref mutationStarted) != 0)
            {
                try { _journal?.PreserveUnknown(); } catch { }
            }
            return Recorded(
                action, snapshot.ProcessId, started,
                Volatile.Read(ref mutationStarted) != 0
                    ? Fail(SightlineErrorCode.UnknownEffect, "UI Automation failed after mutation began; reconcile before retry.")
                    : Fail(SightlineErrorCode.UiaUnavailable, "UI Automation rejected the requested action."));
        }
    }

    private ActionReceipt HealthyFailure(
        SemanticAction action,
        int processId,
        long started,
        SightlineErrorCode code,
        string detail)
    {
        _circuitBreaker.RecordSuccess(processId);
        return Recorded(action, processId, started, Fail(code, detail));
    }

    private ActionReceipt Recorded(
        SemanticAction action,
        int processId,
        long started,
        ActionReceipt receipt)
    {
        _diagnostics?.Record(new DiagnosticEvent(
            DateTimeOffset.UtcNow,
            receipt.Ok ? "INFO" : "WARN",
            "uia.action",
            Capability: "Windows.UIAutomation",
            Operation: action.Kind.ToString(),
            TargetRef: action.Ref,
            DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Result: receipt.Ok ? (receipt.Verified ? "VERIFIED" : "ACCEPTED") : "FAIL",
            ErrorCode: receipt.ErrorCode?.ToString(),
            Detail: $"process={processId};verified={receipt.Verified}"));
        return receipt;
    }

    private void RecordCancelled(SemanticAction action, int processId, long started)
    {
        _diagnostics?.Record(new DiagnosticEvent(
            DateTimeOffset.UtcNow,
            "INFO",
            "uia.action",
            Capability: "Windows.UIAutomation",
            Operation: action.Kind.ToString(),
            TargetRef: action.Ref,
            DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Result: "CANCELLED",
            ErrorCode: SightlineErrorCode.UserInterrupted.ToString(),
            Detail: $"process={processId}"));
    }

    private static ActionReceipt Invoke(AutomationElement element)
    {
        var pattern = element.Patterns.Invoke.PatternOrDefault;
        if (pattern is null)
            return Fail(SightlineErrorCode.ControlNotActionable, "Invoke pattern is unavailable.");

        pattern.Invoke();
        return new ActionReceipt(
            Ok: true,
            ErrorCode: null,
            Verified: false,
            Detail: "Invoke was accepted by UI Automation; application-specific effect verification is still required.");
    }

    private static ActionReceipt SetValue(AutomationElement element, string? requestedValue)
    {
        if (requestedValue is null)
            return Fail(SightlineErrorCode.ControlNotActionable, "SetValue requires a value.");

        var pattern = element.Patterns.Value.PatternOrDefault;
        if (pattern is null)
            return Fail(SightlineErrorCode.ControlNotActionable, "Value pattern is unavailable.");
        if (pattern.IsReadOnly.ValueOrDefault)
            return Fail(SightlineErrorCode.ControlNotActionable, "Target value is read-only.");

        pattern.SetValue(requestedValue);
        // Readback is compared in-process and immediately discarded. Never
        // return a field's text (which could have become sensitive) in a receipt.
        return DesktopValueVerification.FromReadback(requestedValue, pattern.Value.Value);
    }

    private static string? SafeText(Func<string?> read)
    {
        try { return read(); }
        catch { return null; }
    }

    private static ActionReceipt Fail(SightlineErrorCode code, string detail) =>
        new(false, code, false, Detail: detail);

    private static bool Safe(Func<bool> read, bool fallback)
    {
        try { return read(); }
        catch { return fallback; }
    }
}
