using System.Diagnostics;
using Sightline.Core;
using Sightline.Windows;
using Xunit;

namespace Sightline.Windows.Tests;

public sealed class ObserverAttachTests
{
    [Fact]
    public async Task Windowless_process_fails_fast_with_window_not_found()
    {
        // The xUnit test host normally has no main window. If a windowed
        // host runs these tests, the precondition does not hold and there
        // is nothing to prove here.
        using (var self = Process.GetProcessById(Environment.ProcessId))
        {
            if (self.MainWindowHandle != 0)
                return;
        }

        var observer = new FlaUiDesktopObserver();
        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await observer.ObserveAsync(Environment.ProcessId, new ObservationBudget()));
        stopwatch.Stop();

        Assert.Equal(SightlineErrorCode.WindowNotFound.ToString(), exception.Message);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Windowless observation took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public async Task Dead_process_fails_fast()
    {
        // Windows process ids are small multiples of four, so this id is
        // never assigned to a live process; guard anyway in case it is.
        const int deadProcessId = int.MaxValue;
        try
        {
            using var _ = Process.GetProcessById(deadProcessId);
            return;
        }
        catch (ArgumentException)
        {
        }

        var observer = new FlaUiDesktopObserver();
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await observer.ObserveAsync(deadProcessId, new ObservationBudget()));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Dead-process observation took {stopwatch.Elapsed}; expected a fast failure.");
    }

    private static bool TestHostIsWindowless()
    {
        using var self = Process.GetProcessById(Environment.ProcessId);
        return self.MainWindowHandle == 0;
    }

    private sealed class CountingJournal : IDesktopMutationJournal
    {
        public bool HasPending { get; private set; }
        public int BeginCalls { get; private set; }
        public bool TryBegin(SemanticSnapshot snapshot, SemanticAction action)
        {
            BeginCalls++;
            HasPending = true;
            return true;
        }
        public bool TryCompleteVerified() => false;
        public bool TryCompleteWithOutcome(MutationJournalCompletionOutcome outcome) => false;
        public PendingMutationRead TryReadPending() => new(PendingMutationReadStatus.Unreadable);
        public void PreserveUnknown() { }
    }

    [Fact]
    public async Task Executor_windowless_process_fails_fast_without_burning_approval_or_journal()
    {
        if (!TestHostIsWindowless())
            return;

        var processId = Environment.ProcessId;
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("executor-windowless", processId, 84);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var snapshot = new SemanticSnapshot(
            SnapshotId: "executor-windowless",
            ProcessId: processId,
            WindowHandle: 84,
            CapturedAt: DateTimeOffset.UtcNow,
            Elements: new[]
            {
                new SemanticElement(
                    Ref: reference, Name: "Apply", AutomationId: "ApplyButton",
                    ControlType: "Button", IsEnabled: true, Depth: 1)
            },
            Truncated: false,
            TruncationReason: null);
        var action = new SemanticAction(SemanticActionKind.Invoke, reference);

        var approval = new OneShotDesktopActionApproval(TimeSpan.FromSeconds(30));
        Assert.True(approval.ArmAfterUserConfirmation(snapshot, action));
        var journal = new CountingJournal();
        var executor = new FlaUiActionExecutor(leases, approval: approval, journal: journal);

        var stopwatch = Stopwatch.StartNew();
        var receipt = await executor.ExecuteAsync(snapshot, action);
        stopwatch.Stop();

        Assert.False(receipt.Ok);
        Assert.False(receipt.Verified);
        Assert.Equal(SightlineErrorCode.WindowNotFound, receipt.ErrorCode);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Windowless execution took {stopwatch.Elapsed}; expected a fast failure.");
        Assert.Equal(0, journal.BeginCalls);
        Assert.False(journal.HasPending);

        // The windowless pre-check runs before approval, so the one-shot
        // approval must still be armed. This IsApproved call itself is what
        // consumes it.
        Assert.True(approval.IsApproved(snapshot, action));
        Assert.False(approval.IsApproved(snapshot, action));
    }

    [Fact]
    public async Task Focus_verifier_windowless_process_fails_fast_with_window_not_found()
    {
        if (!TestHostIsWindowless())
            return;

        var processId = Environment.ProcessId;
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("focus-windowless", processId, 84);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var snapshot = new SemanticSnapshot(
            SnapshotId: "focus-windowless",
            ProcessId: processId,
            WindowHandle: 84,
            CapturedAt: DateTimeOffset.UtcNow,
            Elements: new[]
            {
                new SemanticElement(
                    Ref: reference, Name: "Apply", AutomationId: "ApplyButton",
                    ControlType: "Button", IsEnabled: true, Depth: 1)
            },
            Truncated: false,
            TruncationReason: null);
        var verifier = new FlaUiFocusVerifier(leases);

        var stopwatch = Stopwatch.StartNew();
        var receipt = await verifier.FocusAndVerifyAsync(snapshot, reference);
        stopwatch.Stop();

        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.WindowNotFound, receipt.ErrorCode);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Windowless focus verification took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public void Attach_timeout_is_bounded_and_defaults_to_five_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), UiaRuntimeOptions.Default.EffectiveAttachTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(5),
            new UiaRuntimeOptions(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)).EffectiveAttachTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(3),
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3)).EffectiveAttachTimeout);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)).Validate());
    }
}
