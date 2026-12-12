using FlaUI.Core;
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
            // GetProcessById answers immediately. A handle of 0 is a healthy
            // WindowNotFound (mirrors the null-window path in the worker);
            // callers polling readiness may retry once a window appears.
            // A dead pid throws ArgumentException here, as Attach did before,
            // and is handled by the generic catch below.
            using (var target = System.Diagnostics.Process.GetProcessById(processId))
            {
                if (target.MainWindowHandle == 0)
                {
                    _circuitBreaker.RecordSuccess(processId);
                    Record(processId, started, "FAIL", SightlineErrorCode.WindowNotFound, "no-main-window");
                    throw new InvalidOperationException(SightlineErrorCode.WindowNotFound.ToString());
                }
            }

            // Attach watchdog: ObservationBudget bounds only traversal after a
            // window exists, so a hung UIA provider inside Attach/GetMainWindow
            // could block the caller indefinitely. Run ALL FlaUI work (attach,
            // window acquisition, traversal, disposal) on one Task.Run worker
            // thread so no FlaUI/COM object crosses back to the caller thread
            // or apartment (callers are the GUI STA thread and the console MTA
            // main thread; threadpool threads are MTA like the proven console
            // path). Only the managed SemanticSnapshot crosses back. The
            // supervisor below waits only for the attach phase; traversal
            // keeps its existing budget/cancellation semantics.
            var attachPhaseDone = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var abandoned = 0;
            var worker = Task.Run<SemanticSnapshot?>(() =>
            {
                Application? application = null;
                UIA3Automation? automation = null;
                try
                {
                    application = Application.Attach(processId);
                    automation = FlaUiAutomationFactory.Create(_runtimeOptions);
                    var window = application.GetMainWindow(automation);
                    attachPhaseDone.TrySetResult();
                    if (Volatile.Read(ref abandoned) != 0)
                        return null;
                    if (window is null)
                    {
                        _circuitBreaker.RecordSuccess(processId);
                        Record(processId, started, "FAIL", SightlineErrorCode.WindowNotFound, null);
                        throw new InvalidOperationException(SightlineErrorCode.WindowNotFound.ToString());
                    }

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

                    if (Volatile.Read(ref abandoned) != 0)
                        return null;

                    var handle = window.Properties.NativeWindowHandle.ValueOrDefault;
                    var snapshotId = $"ws:{processId}:{Interlocked.Increment(ref _snapshotSequence)}";
                    _leases.BeginSnapshot(snapshotId, processId, handle);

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

                    var snapshot = new SemanticSnapshot(
                        SnapshotId: snapshotId,
                        ProcessId: processId,
                        WindowHandle: handle,
                        CapturedAt: DateTimeOffset.UtcNow,
                        Elements: elements,
                        Truncated: truncated,
                        TruncationReason: reason);

                    _circuitBreaker.RecordSuccess(processId);
                    Record(processId, started, "PASS", null, $"elements={elements.Count};truncated={truncated}");
                    return snapshot;
                }
                catch
                {
                    // Signal faults during attach too, so the supervisor
                    // rethrows the real error instead of waiting out the
                    // attach timeout.
                    attachPhaseDone.TrySetResult();
                    throw;
                }
                finally
                {
                    // Disposal stays on this worker thread (the thread that
                    // attached), including on the abandoned path below.
                    automation?.Dispose();
                    application?.Dispose();
                }
            });

            try
            {
                await attachPhaseDone.Task
                    .WaitAsync(_runtimeOptions.EffectiveAttachTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Fail closed without touching the FlaUI Application from this
                // thread: attach may still be blocked on the worker. Abandon
                // that thread instead (one threadpool thread per timed-out
                // attach, limited by the circuit breaker below and reclaimed
                // at process exit); when/if attach unblocks, the worker sees
                // `abandoned`, disposes its own objects on its own thread, and
                // returns no snapshot and touches no leases. Its eventual
                // result/exception is discarded.
                Volatile.Write(ref abandoned, 1);
                ObserveAbandonedWorker(worker);
                _circuitBreaker.RecordFailure(processId);
                Record(processId, started, "FAIL", SightlineErrorCode.UiaUnavailable, "attach-timeout");
                throw new AttachTimeoutException(
                    $"{SightlineErrorCode.UiaUnavailable}: attach timed out.");
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref abandoned, 1);
                ObserveAbandonedWorker(worker);
                throw;
            }

            var snapshot = await worker.ConfigureAwait(false);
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

    private static void ObserveAbandonedWorker(Task worker) =>
        _ = worker.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    // Distinct from provider TimeoutExceptions (which take the generic
    // failure path): only the attach watchdog throws this, after recording.
    private sealed class AttachTimeoutException(string message) : TimeoutException(message);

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
