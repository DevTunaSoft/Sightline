using Sightline.Core;

namespace Sightline.Windows;

public sealed class FlaUiFocusVerifier : IDesktopFocusVerifier
{
    private readonly ElementLeaseRegistry<WindowsElementLocator> _leases;
    private readonly FlaUiElementResolver _resolver;
    private readonly UiaRuntimeOptions _runtimeOptions;
    private readonly UiaCircuitBreaker _circuitBreaker;
    private readonly DiagnosticRecorder? _diagnostics;

    public FlaUiFocusVerifier(
        ElementLeaseRegistry<WindowsElementLocator> leases,
        ObservationBudget? resolutionBudget = null,
        UiaRuntimeOptions? runtimeOptions = null,
        UiaCircuitBreaker? circuitBreaker = null,
        DiagnosticRecorder? diagnostics = null)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _resolver = new FlaUiElementResolver(resolutionBudget);
        _runtimeOptions = runtimeOptions ?? UiaRuntimeOptions.Default;
        _runtimeOptions.Validate();
        _circuitBreaker = circuitBreaker ?? new UiaCircuitBreaker();
        _diagnostics = diagnostics;
    }

    public async ValueTask<FocusReceipt> FocusAndVerifyAsync(
        SemanticSnapshot snapshot,
        string elementRef,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        if (!_leases.TryResolve(
                snapshot.SnapshotId,
                snapshot.ProcessId,
                snapshot.WindowHandle,
                elementRef,
                out var locator) ||
            locator is null)
        {
            return Recorded(
                elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.StateChanged, "Element reference is stale."));
        }

        // Focusing a password control can also expose it to subsequent keyboard
        // events; reject it even when the requested operation is only focus.
        if (locator.IsSensitive || SensitiveControlPolicy.IsSensitive(false, locator.Name, locator.AutomationId))
            return Recorded(elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.PermissionDenied, "Sensitive controls cannot be focused."));
        if (!locator.IsIdentifiable)
            return Recorded(elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.StateChanged, "Control lacks reliable identifying metadata."));

        // HWND fast-fail: the snapshot window must be a live window owned by
        // the snapshot process, so a bogus/destroyed/replaced handle (or a
        // handle owned by another process) can never be focused into. This
        // is fail-closed WindowNotFound for every probe failure — invalid
        // handle, not a window, unavailable owner, or owner mismatch —
        // including for a live process whose requested window is not its
        // main window (AFH-style hosts). The probe is a local Win32 query;
        // the circuit is untouched because no provider is contacted.
        var probe = Win32WindowTarget.Probe(snapshot.WindowHandle);
        if (snapshot.WindowHandle <= 0 || !probe.IsWindow ||
            probe.OwnerProcessId <= 0 || probe.OwnerProcessId != snapshot.ProcessId)
            return Recorded(elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.WindowNotFound, "Target window is unavailable."));

        if (!_circuitBreaker.TryEnter(snapshot.ProcessId))
        {
            return Recorded(
                elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.UiaUnavailable, "UI Automation circuit is temporarily open."));
        }

        try
        {
            // Attach watchdog (FlaUiAttachGuard): FromHandle acquisition of
            // the snapshot HWND and all remaining FlaUI work stay on the
            // guard's worker thread bounded by EffectiveAttachTimeout; only
            // the managed receipt crosses back. Pre-commit work is
            // additionally bounded by TransactionTimeout until
            // markCommitted() immediately before Focus(); on an uncommitted
            // timeout the abandoned worker rechecks the flag before
            // resolving/focusing and disposes on its own thread. No
            // Application.Attach/GetMainWindow is used, so a non-main window
            // of a multi-window owner is selected by HWND, never by first
            // window for the pid.
            FocusReceipt? receipt;
            try
            {
                receipt = await FlaUiAttachGuard.RunWithWindowWatchdogAsync<FocusReceipt>(
                    _runtimeOptions,
                    cancellationToken,
                    automation => automation.FromHandle(new IntPtr(snapshot.WindowHandle)),
                    (automation, window, isAbandoned, markCommitted) =>
                    {
                        if (isAbandoned())
                            return null;
                        if (window is null)
                            return HealthyFailure(elementRef, snapshot.ProcessId, started,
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
                            return HealthyFailure(elementRef, snapshot.ProcessId, started,
                                decision.ErrorCode ?? SightlineErrorCode.StateChanged,
                                decision.Detail ?? "Target window identity changed.");

                        if (isAbandoned())
                            return null;

                        var element = _resolver.ResolveUnique(window, automation, locator, cancellationToken);
                        if (element is null)
                            return HealthyFailure(elementRef, snapshot.ProcessId, started,
                                SightlineErrorCode.StateChanged, "Target element changed or is ambiguous.");

                        // Provider state may change between observation and focus.
                        var isPassword = Safe(() => element.Properties.IsPassword.Value, true);
                        var name = SafeText(() => element.Name);
                        var automationId = SafeText(() => element.AutomationId);
                        if (SensitiveControlPolicy.IsSensitive(isPassword, name, automationId))
                            return HealthyFailure(elementRef, snapshot.ProcessId, started,
                                SightlineErrorCode.PermissionDenied, "Sensitive controls cannot be focused.");

                        if (!element.Properties.IsKeyboardFocusable.ValueOrDefault)
                            return HealthyFailure(elementRef, snapshot.ProcessId, started,
                                SightlineErrorCode.ControlNotActionable, "Target cannot accept keyboard focus.");

                        if (isAbandoned())
                            return null;

                        // Commit point (see FlaUiAttachGuard): Focus has no
                        // journal, but it must not act after the supervisor
                        // timed out. Mark committed, then recheck abandoned
                        // immediately before Focus().
                        markCommitted();
                        if (isAbandoned())
                            return null;

                        element.Focus();
                        var verified = element.Properties.HasKeyboardFocus.ValueOrDefault;
                        var focusReceipt = verified
                            ? new FocusReceipt(true, null, "Target reported keyboard focus.")
                            : Fail(SightlineErrorCode.VerificationFailed, "Target did not report keyboard focus after focus request.");

                        _circuitBreaker.RecordSuccess(snapshot.ProcessId);
                        return Recorded(elementRef, snapshot.ProcessId, started, focusReceipt);
                    }).ConfigureAwait(false);
            }
            catch (AttachTimeoutException)
            {
                _circuitBreaker.RecordFailure(snapshot.ProcessId);
                return Recorded(elementRef, snapshot.ProcessId, started,
                    Fail(SightlineErrorCode.UiaUnavailable, "UI Automation attach timed out."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (receipt is null)
            {
                _circuitBreaker.RecordFailure(snapshot.ProcessId);
                return Recorded(elementRef, snapshot.ProcessId, started,
                    Fail(SightlineErrorCode.UiaUnavailable, "UI Automation attach was abandoned."));
            }
            return receipt;
        }
        catch (OperationCanceledException)
        {
            _circuitBreaker.RecordNeutral(snapshot.ProcessId);
            _diagnostics?.Record(new DiagnosticEvent(
                DateTimeOffset.UtcNow,
                "INFO",
                "uia.focus",
                Capability: "Windows.UIAutomation",
                Operation: "Focus",
                TargetRef: elementRef,
                DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Result: "CANCELLED",
                ErrorCode: SightlineErrorCode.UserInterrupted.ToString(),
                Detail: $"process={snapshot.ProcessId}"));
            throw;
        }
        catch
        {
            _circuitBreaker.RecordFailure(snapshot.ProcessId);
            return Recorded(
                elementRef, snapshot.ProcessId, started,
                Fail(SightlineErrorCode.UiaUnavailable, "UI Automation could not verify keyboard focus."));
        }
    }

    private FocusReceipt HealthyFailure(
        string elementRef,
        int processId,
        long started,
        SightlineErrorCode code,
        string detail)
    {
        _circuitBreaker.RecordSuccess(processId);
        return Recorded(elementRef, processId, started, Fail(code, detail));
    }

    private FocusReceipt Recorded(
        string elementRef,
        int processId,
        long started,
        FocusReceipt receipt)
    {
        _diagnostics?.Record(new DiagnosticEvent(
            DateTimeOffset.UtcNow,
            receipt.Ok ? "INFO" : "WARN",
            "uia.focus",
            Capability: "Windows.UIAutomation",
            Operation: "Focus",
            TargetRef: elementRef,
            DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Result: receipt.Ok ? "VERIFIED" : "FAIL",
            ErrorCode: receipt.ErrorCode?.ToString(),
            Detail: $"process={processId}"));
        return receipt;
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch { return fallback; }
    }

    private static string? SafeText(Func<string?> read)
    {
        try { return read(); }
        catch { return null; }
    }

    private static FocusReceipt Fail(SightlineErrorCode code, string detail) =>
        new(false, code, detail);
}
