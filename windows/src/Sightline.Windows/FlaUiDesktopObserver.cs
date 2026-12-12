using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Sightline.Core;

namespace Sightline.Windows;

public sealed class FlaUiDesktopObserver : IDesktopObserver
{
    private static long _snapshotSequence;
    private readonly ElementLeaseRegistry<WindowsElementLocator> _leases;
    private readonly UiaRuntimeOptions _runtimeOptions;
    private readonly UiaCircuitBreaker _circuitBreaker;
    private readonly DiagnosticRecorder? _diagnostics;

    public FlaUiDesktopObserver(
        ElementLeaseRegistry<WindowsElementLocator>? leases = null,
        UiaRuntimeOptions? runtimeOptions = null,
        UiaCircuitBreaker? circuitBreaker = null,
        DiagnosticRecorder? diagnostics = null)
    {
        _leases = leases ?? new ElementLeaseRegistry<WindowsElementLocator>();
        _runtimeOptions = runtimeOptions ?? UiaRuntimeOptions.Default;
        _runtimeOptions.Validate();
        _circuitBreaker = circuitBreaker ?? new UiaCircuitBreaker();
        _diagnostics = diagnostics;
    }

    public ElementLeaseRegistry<WindowsElementLocator> Leases => _leases;

    public async ValueTask<SemanticSnapshot> ObserveAsync(
        int processId,
        ObservationBudget budget,
        CancellationToken cancellationToken = default)
    {
        budget.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var effectiveBudget = budget.MaxNodes <= _leases.Capacity
            ? budget
            : budget with { MaxNodes = _leases.Capacity };

        if (!_circuitBreaker.TryEnter(processId))
        {
            Record(processId, started, "BLOCKED", SightlineErrorCode.UiaUnavailable, "circuit-open");
            throw new InvalidOperationException($"{SightlineErrorCode.UiaUnavailable}: circuit open.");
        }

        try
        {
            // Fast-fail windowless targets before any FlaUI attach: Attach /
            // GetMainWindow can block indefinitely on a process with no main
            // window (e.g. a windowless CalculatorApp/forwarder stub), while
            // the pre-check answers immediately. A missing main window is a
            // healthy WindowNotFound (mirrors the null-window path in the
            // worker); callers polling readiness may retry once a window
            // appears. An unresolvable process keeps the previous behavior:
            // ArgumentException into the generic catch below.
            switch (FlaUiAttachGuard.CheckMainWindow(processId))
            {
                case MainWindowPrecheck.NoMainWindow:
                    _circuitBreaker.RecordSuccess(processId);
                    Record(processId, started, "FAIL", SightlineErrorCode.WindowNotFound, "no-main-window");
                    throw new InvalidOperationException(SightlineErrorCode.WindowNotFound.ToString());
                case MainWindowPrecheck.Unavailable:
                    throw new ArgumentException("Process is unavailable.", nameof(processId));
            }

            // Attach watchdog (FlaUiAttachGuard): ObservationBudget bounds
            // only traversal after a window exists, so a hung UIA provider
            // inside Attach/GetMainWindow could block the caller
            // indefinitely. All FlaUI work runs on the guard's worker
            // thread; only the managed SemanticSnapshot crosses back, and
            // traversal keeps its existing budget/cancellation semantics.
            SemanticSnapshot? snapshot;
            try
            {
                snapshot = await FlaUiAttachGuard.RunWithAttachWatchdogAsync<SemanticSnapshot>(
                    processId,
                    _runtimeOptions,
                    cancellationToken,
                    (application, automation, window, isAbandoned) =>
                    {
                        if (isAbandoned())
                            return null;
                        if (window is null)
                        {
                            _circuitBreaker.RecordSuccess(processId);
                            Record(processId, started, "FAIL", SightlineErrorCode.WindowNotFound, null);
                            throw new InvalidOperationException(SightlineErrorCode.WindowNotFound.ToString());
                        }

                        var handle = window.Properties.NativeWindowHandle.ValueOrDefault;
                        return BuildSnapshot(
                            automation,
                            window,
                            processId,
                            handle,
                            effectiveBudget,
                            cancellationToken,
                            started,
                            isAbandoned);
                    }).ConfigureAwait(false);
            }
            catch (AttachTimeoutException)
            {
                _circuitBreaker.RecordFailure(processId);
                Record(processId, started, "FAIL", SightlineErrorCode.UiaUnavailable, "attach-timeout");
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot is null)
                throw new InvalidOperationException(SightlineErrorCode.UiaUnavailable.ToString());
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            _circuitBreaker.RecordNeutral(processId);
            Record(processId, started, "CANCELLED", SightlineErrorCode.UserInterrupted, null);
            throw;
        }
        catch (AttachTimeoutException)
        {
            // Circuit failure and FAIL diagnostic were already recorded by
            // the watchdog branch above; do not record them twice.
            throw;
        }
        catch (InvalidOperationException ex) when (
            string.Equals(ex.Message, SightlineErrorCode.WindowNotFound.ToString(), StringComparison.Ordinal))
        {
            throw;
        }
        catch
        {
            _circuitBreaker.RecordFailure(processId);
            Record(processId, started, "FAIL", SightlineErrorCode.UiaUnavailable, null);
            throw;
        }
    }

    public async ValueTask<SemanticSnapshot> ObserveWindowAsync(
        long windowHandle,
        ObservationBudget budget,
        CancellationToken ct = default)
    {
        budget.Validate();
        ct.ThrowIfCancellationRequested();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var effectiveBudget = budget.MaxNodes <= _leases.Capacity
            ? budget
            : budget with { MaxNodes = _leases.Capacity };

        // Fast-fail before any FlaUI work, using the validator's precedence:
        // an invalid handle, a handle that is not a window, or a window
        // whose owner pid is unavailable are all WindowNotFound (mirroring
        // the pid path's no-main-window failure). The probed owner pid is
        // derived from Win32 here and never caller-supplied; the UIA inputs
        // are not known yet, and none are needed to reject at this stage.
        var probe = Win32WindowTarget.Probe(windowHandle);
        if (windowHandle <= 0 || !probe.IsWindow || probe.OwnerProcessId <= 0)
        {
            var precheck = WindowTargetValidator.Validate(
                requestedHandle: windowHandle,
                isWindow: probe.IsWindow,
                win32OwnerPid: probe.OwnerProcessId,
                uiaNativeHandle: 0,
                uiaProcessId: 0);
            var code = precheck.ErrorCode ?? SightlineErrorCode.WindowNotFound;
            Record(probe.OwnerProcessId, started, "FAIL", code, precheck.Detail);
            throw new InvalidOperationException(code.ToString());
        }

        var processId = probe.OwnerProcessId;

        // Circuit breaker is keyed by the derived owner pid (existing
        // semantics). Residual (AFH): a process owning several windows
        // (browser / AFH-style host) shares one pid, so one hung window
        // trips the breaker for its sibling windows during the cooldown.
        // Per-HWND keying is left to a later phase.
        if (!_circuitBreaker.TryEnter(processId))
        {
            Record(processId, started, "BLOCKED", SightlineErrorCode.UiaUnavailable, "circuit-open");
            throw new InvalidOperationException($"{SightlineErrorCode.UiaUnavailable}: circuit open.");
        }

        try
        {
            // Attach-phase watchdog for FromHandle acquisition, via the
            // guard's window overload: all FlaUI work stays on the worker
            // thread, only the managed snapshot crosses back, and the
            // acquisition phase is bounded by EffectiveAttachTimeout just
            // like the pid path's Attach/GetMainWindow phase. No
            // Application.Attach is used, so a non-main window of a
            // multi-window owner is selected by HWND, never by first
            // window for the pid.
            SemanticSnapshot? snapshot;
            try
            {
                snapshot = await FlaUiAttachGuard.RunWithWindowWatchdogAsync<SemanticSnapshot>(
                    _runtimeOptions,
                    ct,
                    automation => automation.FromHandle(new IntPtr(windowHandle)),
                    (automation, element, isAbandoned) =>
                    {
                        if (isAbandoned())
                            return null;

                        // Fail closed on any identity mismatch. The UIA
                        // inputs are read defensively: a provider refusing
                        // either identity reports 0, which the validator
                        // rejects. The Win32 inputs are the pre-watchdog
                        // probe, so a window replaced/reused between the
                        // probe and FromHandle mismatches the captured
                        // owner instead of silently adopting the new one.
                        long uiaNativeHandle = 0;
                        var uiaProcessId = 0;
                        if (element is not null)
                        {
                            try { uiaNativeHandle = element.Properties.NativeWindowHandle.ValueOrDefault; }
                            catch { uiaNativeHandle = 0; }
                            try { uiaProcessId = element.Properties.ProcessId.ValueOrDefault; }
                            catch { uiaProcessId = 0; }
                        }

                        var decision = WindowTargetValidator.Validate(
                            requestedHandle: windowHandle,
                            isWindow: probe.IsWindow,
                            win32OwnerPid: processId,
                            uiaNativeHandle: uiaNativeHandle,
                            uiaProcessId: uiaProcessId);
                        if (!decision.Accepted)
                        {
                            if (isAbandoned())
                                return null;

                            var code = decision.ErrorCode ?? SightlineErrorCode.StateChanged;
                            _circuitBreaker.RecordSuccess(processId);
                            Record(processId, started, "FAIL", code, decision.Detail);
                            throw new InvalidOperationException(code.ToString());
                        }

                        if (isAbandoned())
                            return null;

                        // Accepted implies a non-null element whose native
                        // handle equals the requested handle. The snapshot
                        // carries the derived owner pid and the requested
                        // handle; leases use the same identity.
                        return BuildSnapshot(
                            automation,
                            element!,
                            processId,
                            windowHandle,
                            effectiveBudget,
                            ct,
                            started,
                            isAbandoned);
                    }).ConfigureAwait(false);
            }
            catch (AttachTimeoutException)
            {
                _circuitBreaker.RecordFailure(processId);
                Record(processId, started, "FAIL", SightlineErrorCode.UiaUnavailable, "attach-timeout");
                throw;
            }

            ct.ThrowIfCancellationRequested();
            if (snapshot is null)
                throw new InvalidOperationException(SightlineErrorCode.UiaUnavailable.ToString());
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            _circuitBreaker.RecordNeutral(processId);
            Record(processId, started, "CANCELLED", SightlineErrorCode.UserInterrupted, null);
            throw;
        }
        catch (AttachTimeoutException)
        {
            // Circuit failure and FAIL diagnostic were already recorded by
            // the watchdog branch above; do not record them twice.
            throw;
        }
        catch (InvalidOperationException ex) when (
            string.Equals(ex.Message, SightlineErrorCode.WindowNotFound.ToString(), StringComparison.Ordinal) ||
            string.Equals(ex.Message, SightlineErrorCode.StateChanged.ToString(), StringComparison.Ordinal))
        {
            // Healthy provider response with a mismatched identity: the
            // worker already recorded circuit success and the FAIL
            // diagnostic; do not record them again as UiaUnavailable.
            throw;
        }
        catch
        {
            _circuitBreaker.RecordFailure(processId);
            Record(processId, started, "FAIL", SightlineErrorCode.UiaUnavailable, null);
            throw;
        }
    }

    // Shared traversal/lease/snapshot construction for the pid and HWND
    // paths. Runs entirely on the guard's worker thread; returns null
    // without registering leases if the watchdog abandoned the worker
    // during traversal. The caller supplies the snapshot identity:
    // processId is the pid path's requested pid or the HWND path's
    // derived Win32 owner pid, and windowHandle is the element's native
    // handle (pid path) or the validated requested handle (HWND path).
    private SemanticSnapshot? BuildSnapshot(
        UIA3Automation automation,
        AutomationElement window,
        int processId,
        long windowHandle,
        ObservationBudget effectiveBudget,
        CancellationToken cancellationToken,
        long started,
        Func<bool> isAbandoned)
    {
        var walker = automation.TreeWalkerFactory.GetControlViewWalker();
        IEnumerable<AutomationElement> Children(AutomationElement parent)
        {
            var child = walker.GetFirstChild(parent);
            while (child is not null)
            {
                yield return child;
                child = walker.GetNextSibling(child);
            }
        }

        var nodes = new BoundedTraversal<AutomationElement>().Walk(
            window,
            Children,
            effectiveBudget,
            cancellationToken,
            out var truncated,
            out var reason);

        if (isAbandoned())
            return null;

        var snapshotId = $"ws:{processId}:{Interlocked.Increment(ref _snapshotSequence)}";
        _leases.BeginSnapshot(snapshotId, processId, windowHandle);

        var elements = new List<SemanticElement>(nodes.Count);
        foreach (var (node, depth) in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Safe(() => node.Name);
            var automationId = Safe(() => node.AutomationId);
            var controlType = Safe(() => node.ControlType.ToString()) ?? "Unknown";
            // A provider refusing IsPassword metadata is treated as sensitive.
            var isPassword = Safe(() => node.Properties.IsPassword.Value, true);
            var sensitive = SensitiveControlPolicy.IsSensitive(isPassword, name, automationId);
            if (sensitive)
            {
                name = null;
                automationId = null;
            }
            var elementRef = _leases.Register(new WindowsElementLocator(automationId, name, controlType, sensitive));

            elements.Add(new SemanticElement(
                Ref: elementRef,
                Name: name,
                AutomationId: automationId,
                ControlType: controlType,
                IsEnabled: Safe(() => node.IsEnabled, false),
                Depth: depth));
        }

        var observation = new SemanticSnapshot(
            SnapshotId: snapshotId,
            ProcessId: processId,
            WindowHandle: windowHandle,
            CapturedAt: DateTimeOffset.UtcNow,
            Elements: elements,
            Truncated: truncated,
            TruncationReason: reason);

        _circuitBreaker.RecordSuccess(processId);
        Record(processId, started, "PASS", null, $"elements={elements.Count};truncated={truncated}");
        return observation;
    }

    private void Record(
        int processId,
        long started,
        string result,
        SightlineErrorCode? errorCode,
        string? detail)
    {
        _diagnostics?.Record(new DiagnosticEvent(
            DateTimeOffset.UtcNow,
            result == "FAIL" ? "ERROR" : result == "BLOCKED" ? "WARN" : "INFO",
            "uia.observe",
            Capability: "Windows.UIAutomation",
            Operation: "Observe",
            DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Result: result,
            ErrorCode: errorCode?.ToString(),
            Detail: detail is null ? $"process={processId}" : $"process={processId};{detail}"));
    }

    private static string? Safe(Func<string?> read)
    {
        try { return read(); }
        catch { return null; }
    }

    private static bool Safe(Func<bool> read, bool fallback)
    {
        try { return read(); }
        catch { return fallback; }
    }
}
