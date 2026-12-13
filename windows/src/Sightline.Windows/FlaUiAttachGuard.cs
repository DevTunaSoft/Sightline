using System.Diagnostics;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Sightline.Core;

namespace Sightline.Windows;

internal enum MainWindowPrecheck
{
    HasMainWindow,
    NoMainWindow,
    Unavailable
}

// Distinct from provider TimeoutExceptions (which take each caller's generic
// failure path): only the attach watchdog throws this.
internal sealed class AttachTimeoutException(string message) : TimeoutException(message);

/// <summary>
/// Shared FlaUI attach protection for the observer, action executor, and
/// focus verifier. A hung or windowless UIA provider can block
/// Application.Attach/GetMainWindow indefinitely, and ObservationBudget
/// bounds only post-attach traversal, so every attach is preceded by a cheap
/// main-window pre-check and run on a worker thread supervised by
/// UiaRuntimeOptions.EffectiveAttachTimeout. The commit-aware overloads
/// additionally bound pre-commit worker work by
/// UiaRuntimeOptions.TransactionTimeout (see those overloads); the legacy
/// overloads keep the attach-only bound the observer relies on.
/// </summary>
internal static class FlaUiAttachGuard
{
    /// <summary>
    /// Resolves the process without touching FlaUI. NoMainWindow is a
    /// definitive answer (process alive, no window to attach to);
    /// Unavailable means the process could not be resolved/read (dead,
    /// exited mid-check, or inaccessible) and callers decide how much of
    /// their existing ordered failure handling still applies before the
    /// watchdog-bounded attach attempt fails fast.
    /// </summary>
    public static MainWindowPrecheck CheckMainWindow(int processId)
    {
        try
        {
            using var target = Process.GetProcessById(processId);
            return target.MainWindowHandle == 0
                ? MainWindowPrecheck.NoMainWindow
                : MainWindowPrecheck.HasMainWindow;
        }
        catch
        {
            return MainWindowPrecheck.Unavailable;
        }
    }

    // Volatile protocol state shared between the worker thread (writer of
    // Committed, reader of Abandoned) and the supervisor thread (writer of
    // Abandoned, reader of Committed). Access ONLY via Volatile.Read/Write.
    // Ordering contract for the commit-aware overloads: the worker writes
    // Committed=1 (markCommitted) and then immediately re-reads Abandoned
    // before its first side effect; on post-attach timeout the supervisor
    // writes Abandoned=1 and THEN reads Committed. The supervisor therefore
    // never abandons a worker that has passed its recheck, and never waits
    // on a worker that has not committed.
    private sealed class GuardState
    {
        public int Abandoned;
        public int Committed;
    }

    /// <summary>
    /// Runs Attach/GetMainWindow plus <paramref name="workOnWorker"/>
    /// entirely on one Task.Run worker thread, so no FlaUI/COM object
    /// crosses back to the caller thread or apartment (callers are the GUI
    /// STA thread and console MTA threads; threadpool threads are MTA like
    /// the proven console path); only workOnWorker's managed result crosses
    /// back. Disposal stays on the worker thread in all paths.
    ///
    /// Only the attach phase is time-bounded: the supervisor waits for the
    /// attach-phase signal up to EffectiveAttachTimeout (or cancellation,
    /// which propagates as OperationCanceledException). Attach faults signal
    /// completion too, so the real error rethrows instead of a timeout.
    /// On timeout the abandoned flag is set and AttachTimeoutException is
    /// thrown to the caller; the worker, when/if attach unblocks, observes
    /// the flag (workOnWorker receives an isAbandoned probe and must recheck
    /// it before any side effect) and disposes its own objects on its own
    /// thread, returning null. Its eventual result/exception is discarded
    /// (faults are observed via a continuation). Never dispose the FlaUI
    /// Application from the caller thread while attach may still be running.
    ///
    /// This legacy overload leaves post-attach work unbounded, exactly as
    /// before. The observer uses it: abandoning that worker after lease
    /// registration has not been verified safe, so no post-attach commit
    /// bound is applied on this path.
    /// </summary>
    public static async Task<T?> RunWithAttachWatchdogAsync<T>(
        int processId,
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<Application, UIA3Automation, AutomationElement?, Func<bool>, T?> workOnWorker)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        return await RunWithAttachWatchdogCoreAsync(
            processId,
            runtimeOptions,
            cancellationToken,
            (application, automation, window, isAbandoned, _) =>
                workOnWorker(application, automation, window, isAbandoned),
            boundPostAttachUntilCommitted: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Commit-aware overload of <see cref="RunWithAttachWatchdogAsync{T}"/>
    /// used by the action executor and focus verifier. Attach-phase
    /// behavior is unchanged (see the legacy overload). After the attach
    /// phase completes, the supervisor additionally waits on the worker
    /// bounded by UiaRuntimeOptions.TransactionTimeout. Work that hangs
    /// before <paramref name="workOnWorker"/> signals commit (for example
    /// element resolution or property reads on a hung provider) can no
    /// longer hang the caller indefinitely.
    ///
    /// Commit protocol (required of workOnWorker): call
    /// <c>markCommitted()</c> immediately before the first side effect
    /// (journal TryBegin for a mutation, Focus() for focus verification),
    /// then immediately re-read <c>isAbandoned()</c> and abort (return
    /// null) if set. On post-attach timeout the supervisor writes the
    /// abandoned flag BEFORE reading the committed flag (volatile-ordered):
    /// if still uncommitted, it throws AttachTimeoutException and observes
    /// the abandoned worker (which disposes its own FlaUI objects on its
    /// own thread when/if it unblocks); if committed, it awaits the worker
    /// to completion and returns/throws its real outcome instead of
    /// abandoning a possibly-begun side effect.
    /// </summary>
    public static async Task<T?> RunWithAttachWatchdogAsync<T>(
        int processId,
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<Application, UIA3Automation, AutomationElement?, Func<bool>, Action, T?> workOnWorker)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        return await RunWithAttachWatchdogCoreAsync(
            processId,
            runtimeOptions,
            cancellationToken,
            workOnWorker,
            boundPostAttachUntilCommitted: true).ConfigureAwait(false);
    }

    private static async Task<T?> RunWithAttachWatchdogCoreAsync<T>(
        int processId,
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<Application, UIA3Automation, AutomationElement?, Func<bool>, Action, T?> workOnWorker,
        bool boundPostAttachUntilCommitted)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        runtimeOptions.Validate();

        var attachPhaseDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new GuardState();
        var worker = Task.Run<T?>(() =>
        {
            Application? application = null;
            UIA3Automation? automation = null;
            try
            {
                application = Application.Attach(processId);
                automation = FlaUiAutomationFactory.Create(runtimeOptions);
                var window = application.GetMainWindow(automation);
                attachPhaseDone.TrySetResult();
                return workOnWorker(
                    application,
                    automation,
                    window,
                    () => Volatile.Read(ref state.Abandoned) != 0,
                    () => Volatile.Write(ref state.Committed, 1));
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
                automation?.Dispose();
                application?.Dispose();
            }
        });

        return await AwaitGuardedWorkerAsync(
            worker,
            attachPhaseDone,
            state,
            runtimeOptions,
            cancellationToken,
            boundPostAttachUntilCommitted).ConfigureAwait(false);
    }

    /// <summary>
    /// Same supervisor semantics as <see cref="RunWithAttachWatchdogAsync{T}"/>
    /// for window selection by HWND, which needs no Application.Attach:
    /// the worker creates the automation via the factory and runs
    /// <paramref name="acquireWindow"/> (for example
    /// <c>automation.FromHandle(hwnd)</c>) as the bounded attach phase,
    /// signals completion, then runs <paramref name="workOnWorker"/> on
    /// that same worker thread. Only the attach phase is time-bounded by
    /// EffectiveAttachTimeout; acquisition faults signal completion too
    /// so the real error rethrows instead of a timeout. On timeout the
    /// abandoned flag is set (workOnWorker must recheck it before any
    /// side effect), AttachTimeoutException is thrown to the caller, and
    /// the automation is disposed on the worker thread when/if acquisition
    /// unblocks.
    ///
    /// This legacy overload leaves post-acquisition work unbounded,
    /// exactly as before; the observer uses it (see the attach legacy
    /// overload for why no post-attach commit bound is applied there).
    /// </summary>
    public static async Task<T?> RunWithWindowWatchdogAsync<T>(
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<UIA3Automation, AutomationElement?> acquireWindow,
        Func<UIA3Automation, AutomationElement?, Func<bool>, T?> workOnWorker)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(acquireWindow);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        return await RunWithWindowWatchdogCoreAsync(
            runtimeOptions,
            cancellationToken,
            acquireWindow,
            (automation, window, isAbandoned, _) =>
                workOnWorker(automation, window, isAbandoned),
            boundPostAttachUntilCommitted: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Commit-aware mirror of the attach commit-aware overload for window
    /// selection by HWND: same TransactionTimeout post-attach bound and
    /// ordered markCommitted/recheck protocol as the commit-aware attach
    /// overload above.
    /// </summary>
    public static async Task<T?> RunWithWindowWatchdogAsync<T>(
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<UIA3Automation, AutomationElement?> acquireWindow,
        Func<UIA3Automation, AutomationElement?, Func<bool>, Action, T?> workOnWorker)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(acquireWindow);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        return await RunWithWindowWatchdogCoreAsync(
            runtimeOptions,
            cancellationToken,
            acquireWindow,
            workOnWorker,
            boundPostAttachUntilCommitted: true).ConfigureAwait(false);
    }

    private static async Task<T?> RunWithWindowWatchdogCoreAsync<T>(
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        Func<UIA3Automation, AutomationElement?> acquireWindow,
        Func<UIA3Automation, AutomationElement?, Func<bool>, Action, T?> workOnWorker,
        bool boundPostAttachUntilCommitted)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(acquireWindow);
        ArgumentNullException.ThrowIfNull(workOnWorker);
        runtimeOptions.Validate();

        var attachPhaseDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new GuardState();
        var worker = Task.Run<T?>(() =>
        {
            UIA3Automation? automation = null;
            try
            {
                automation = FlaUiAutomationFactory.Create(runtimeOptions);
                var window = acquireWindow(automation);
                attachPhaseDone.TrySetResult();
                return workOnWorker(
                    automation,
                    window,
                    () => Volatile.Read(ref state.Abandoned) != 0,
                    () => Volatile.Write(ref state.Committed, 1));
            }
            catch
            {
                // Signal faults during acquisition too, so the supervisor
                // rethrows the real error instead of waiting out the
                // attach timeout.
                attachPhaseDone.TrySetResult();
                throw;
            }
            finally
            {
                automation?.Dispose();
            }
        });

        return await AwaitGuardedWorkerAsync(
            worker,
            attachPhaseDone,
            state,
            runtimeOptions,
            cancellationToken,
            boundPostAttachUntilCommitted).ConfigureAwait(false);
    }

    private static async Task<T?> AwaitGuardedWorkerAsync<T>(
        Task<T?> worker,
        TaskCompletionSource attachPhaseDone,
        GuardState state,
        UiaRuntimeOptions runtimeOptions,
        CancellationToken cancellationToken,
        bool boundPostAttachUntilCommitted)
        where T : class
    {
        try
        {
            await attachPhaseDone.Task
                .WaitAsync(runtimeOptions.EffectiveAttachTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Volatile.Write(ref state.Abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw new AttachTimeoutException(
                $"{SightlineErrorCode.UiaUnavailable}: attach timed out.");
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref state.Abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw;
        }

        if (boundPostAttachUntilCommitted)
        {
            try
            {
                await worker
                    .WaitAsync(runtimeOptions.TransactionTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A completed worker distinguishes a real worker fault
                // (including a provider TimeoutException) from this
                // supervisor timer; rethrow/return its real outcome.
                if (worker.IsCompleted)
                    return await worker.ConfigureAwait(false);

                // Ordered protocol: abandoned store BEFORE committed load.
                Volatile.Write(ref state.Abandoned, 1);
                if (Volatile.Read(ref state.Committed) == 0)
                {
                    ObserveAbandonedWorker(worker);
                    throw new AttachTimeoutException(
                        $"{SightlineErrorCode.UiaUnavailable}: post-attach work timed out before commit.");
                }

                // Committed: a side effect or journal write may already
                // be in flight. Never abandon; fall through and await
                // the worker to completion below.
            }
            catch (OperationCanceledException)
            {
                if (worker.IsCompleted)
                    return await worker.ConfigureAwait(false);

                Volatile.Write(ref state.Abandoned, 1);
                if (Volatile.Read(ref state.Committed) == 0)
                {
                    ObserveAbandonedWorker(worker);
                    throw;
                }

                // Committed: cancellation must not orphan a begun side
                // effect either; fall through and await completion.
            }
        }

        return await worker.ConfigureAwait(false);
    }

    private static void ObserveAbandonedWorker(Task worker) =>
        _ = worker.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
}
