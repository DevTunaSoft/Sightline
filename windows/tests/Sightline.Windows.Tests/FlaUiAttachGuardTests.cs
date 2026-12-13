using System.Diagnostics;
using Sightline.Windows;
using Xunit;

namespace Sightline.Windows.Tests;

// Post-attach commit watchdog (FlaUiAttachGuard commit-aware overloads).
// The workOnWorker delegates below mirror the executor protocol exactly:
// markCommitted(), then re-read isAbandoned(), then the first side effect
// (here a counted fake TryBegin standing in for the durable journal).
// TransactionTimeout is the 500ms validation minimum so the supervisor
// bound fires quickly; blocking gates are released in finally blocks and
// self-expire after 30s so a failing assertion cannot wedge the test host.
public sealed class FlaUiAttachGuardTests
{
    private static UiaRuntimeOptions FastPostAttachOptions() => new(
        TimeSpan.FromSeconds(1),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Uncommitted_post_attach_worker_times_out_and_never_reaches_try_begin()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var workerReturned = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var tryBeginCalls = 0;

        // Window-overload mirror: same shared supervisor core as the attach
        // overload the executor uses. (The attach overload itself cannot be
        // exercised against the windowless test host: Attach/GetMainWindow
        // on a windowless process blocks indefinitely, which is exactly why
        // production pre-checks windowless processes before the guard.)
        var supervisor = FlaUiAttachGuard.RunWithWindowWatchdogAsync<string>(
            FastPostAttachOptions(),
            CancellationToken.None,
            automation => null,
            (automation, element, isAbandoned, markCommitted) =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
                if (isAbandoned())
                {
                    workerReturned.TrySetResult(null);
                    return null;
                }

                markCommitted();
                if (isAbandoned())
                {
                    workerReturned.TrySetResult(null);
                    return null;
                }

                Interlocked.Increment(ref tryBeginCalls);
                workerReturned.TrySetResult("real");
                return "real";
            });

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<AttachTimeoutException>(async () =>
                await supervisor);
            stopwatch.Stop();

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                $"Uncommitted post-attach timeout took {stopwatch.Elapsed}; expected the 500ms TransactionTimeout bound.");
        }
        finally
        {
            release.Set();
        }

        await workerReturned.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, Volatile.Read(ref tryBeginCalls));
    }

    [Fact]
    public async Task Committed_worker_is_awaited_and_returns_real_result()
    {
        var committed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var tryBeginCalls = 0;

        var supervisor = FlaUiAttachGuard.RunWithWindowWatchdogAsync<string>(
            FastPostAttachOptions(),
            CancellationToken.None,
            automation => null,
            (automation, element, isAbandoned, markCommitted) =>
            {
                // Simulate the executor passing its post-commit recheck
                // and entering TryBegin/mutation, then blocking there.
                markCommitted();
                committed.TrySetResult();
                Interlocked.Increment(ref tryBeginCalls);
                release.Wait(TimeSpan.FromSeconds(30));
                return "committed-result";
            });

        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // Past the 500ms post-attach bound: the supervisor must have
            // read committed and be awaiting the worker, not thrown.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.False(supervisor.IsCompleted);

            release.Set();
            var result = await supervisor.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("committed-result", result);
            Assert.Equal(1, Volatile.Read(ref tryBeginCalls));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Abandon_between_commit_and_try_begin_aborts_before_try_begin()
    {
        var committed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var tryBeginCalls = 0;

        var supervisor = FlaUiAttachGuard.RunWithWindowWatchdogAsync<string>(
            FastPostAttachOptions(),
            CancellationToken.None,
            automation => null,
            (automation, element, isAbandoned, markCommitted) =>
            {
                // Executor order: mark committed, then immediately recheck
                // abandoned, then TryBegin. The gate parks the worker
                // between commit and recheck while the supervisor times
                // out and writes the abandoned flag.
                markCommitted();
                committed.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
                if (isAbandoned())
                    return null;

                Interlocked.Increment(ref tryBeginCalls);
                return "should-not-reach";
            });

        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // Past the 500ms bound: supervisor wrote abandoned, read
            // committed=1, and must be awaiting this worker (not throwing
            // AttachTimeoutException and not returning early).
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.False(supervisor.IsCompleted);

            release.Set();
            var result = await supervisor.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Null(result);
            Assert.Equal(0, Volatile.Read(ref tryBeginCalls));
        }
        finally
        {
            release.Set();
        }
    }
}
