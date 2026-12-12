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
/// UiaRuntimeOptions.EffectiveAttachTimeout.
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
        runtimeOptions.Validate();

        var attachPhaseDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = 0;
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
                    () => Volatile.Read(ref abandoned) != 0);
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

        try
        {
            await attachPhaseDone.Task
                .WaitAsync(runtimeOptions.EffectiveAttachTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Volatile.Write(ref abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw new AttachTimeoutException(
                $"{SightlineErrorCode.UiaUnavailable}: attach timed out.");
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw;
        }

        return await worker.ConfigureAwait(false);
    }

    /// <summary>
    /// Same supervisor semantics as <see cref="RunWithAttachWatchdogAsync"/>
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
        runtimeOptions.Validate();

        var attachPhaseDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = 0;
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
                    () => Volatile.Read(ref abandoned) != 0);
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

        try
        {
            await attachPhaseDone.Task
                .WaitAsync(runtimeOptions.EffectiveAttachTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Volatile.Write(ref abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw new AttachTimeoutException(
                $"{SightlineErrorCode.UiaUnavailable}: attach timed out.");
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref abandoned, 1);
            ObserveAbandonedWorker(worker);
            throw;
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
