using System.Diagnostics;
using System.Runtime.InteropServices;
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

    [Fact]
    public async Task ObserveWindow_zero_or_negative_handle_fails_fast_with_window_not_found()
    {
        var observer = new FlaUiDesktopObserver();
        foreach (var handle in new long[] { 0, -1 })
        {
            var stopwatch = Stopwatch.StartNew();
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await observer.ObserveWindowAsync(handle, new ObservationBudget()));
            stopwatch.Stop();

            Assert.Equal(SightlineErrorCode.WindowNotFound.ToString(), exception.Message);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(10),
                $"Invalid-handle observation took {stopwatch.Elapsed}; expected a fast failure.");
        }
    }

    [Fact]
    public async Task ObserveWindow_bogus_handle_fails_fast_with_window_not_found()
    {
        // int.MaxValue is never a live HWND on Windows; guard anyway in
        // case handle reuse makes this precondition not hold.
        const long bogusHandle = int.MaxValue;
        if (IsWindow((nint)bogusHandle))
            return;

        var observer = new FlaUiDesktopObserver();
        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await observer.ObserveWindowAsync(bogusHandle, new ObservationBudget()));
        stopwatch.Stop();

        Assert.Equal(SightlineErrorCode.WindowNotFound.ToString(), exception.Message);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Bogus-handle observation took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public async Task ObserveWindow_destroyed_handle_fails_fast_with_window_not_found()
    {
        // Create then destroy a throwaway window in this process. If the
        // test session cannot create one (or the OS immediately reuses
        // the handle), there is nothing to prove here, matching the
        // precondition-guarded style of the pid tests above.
        const uint wsPopup = 0x80000000;
        var hwnd = CreateWindowExW(
            0, "STATIC", null, wsPopup, 0, 0, 0, 0, nint.Zero, nint.Zero, nint.Zero, nint.Zero);
        if (hwnd == 0)
            return;

        try
        {
            if (!IsWindow(hwnd))
                return;

            var handle = hwnd.ToInt64();
            DestroyWindow(hwnd);
            hwnd = 0;

            if (IsWindow((nint)handle))
                return;

            var observer = new FlaUiDesktopObserver();
            var stopwatch = Stopwatch.StartNew();
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await observer.ObserveWindowAsync(handle, new ObservationBudget()));
            stopwatch.Stop();

            Assert.Equal(SightlineErrorCode.WindowNotFound.ToString(), exception.Message);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(10),
                $"Destroyed-handle observation took {stopwatch.Elapsed}; expected a fast failure.");
        }
        finally
        {
            if (hwnd != 0)
                DestroyWindow(hwnd);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string? lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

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
    public async Task Executor_bogus_hwnd_with_live_pid_fails_fast_without_burning_approval_or_journal()
    {
        // int.MaxValue is never a live HWND on Windows; guard anyway in
        // case handle reuse makes this precondition not hold. The pid is
        // the live test-host pid (normally windowless), so only the HWND
        // probe can fail here — proving the executor selects by snapshot
        // HWND, not by main window for the pid.
        const long bogusHandle = int.MaxValue;
        if (IsWindow((nint)bogusHandle))
            return;

        var processId = Environment.ProcessId;
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("executor-bogus-hwnd", processId, bogusHandle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var snapshot = new SemanticSnapshot(
            SnapshotId: "executor-bogus-hwnd",
            ProcessId: processId,
            WindowHandle: bogusHandle,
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
            $"Bogus-HWND execution took {stopwatch.Elapsed}; expected a fast failure.");
        Assert.Equal(0, journal.BeginCalls);
        Assert.False(journal.HasPending);

        // The HWND pre-check runs before approval, so the one-shot
        // approval must still be armed. This IsApproved call itself is what
        // consumes it.
        Assert.True(approval.IsApproved(snapshot, action));
        Assert.False(approval.IsApproved(snapshot, action));
    }

    [Fact]
    public async Task Focus_verifier_bogus_hwnd_with_live_pid_fails_fast_with_window_not_found()
    {
        // int.MaxValue is never a live HWND on Windows; guard anyway in
        // case handle reuse makes this precondition not hold. The pid is
        // the live test-host pid (normally windowless), so only the HWND
        // probe can fail here — proving the verifier selects by snapshot
        // HWND, not by main window for the pid.
        const long bogusHandle = int.MaxValue;
        if (IsWindow((nint)bogusHandle))
            return;

        var processId = Environment.ProcessId;
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("focus-bogus-hwnd", processId, bogusHandle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var snapshot = new SemanticSnapshot(
            SnapshotId: "focus-bogus-hwnd",
            ProcessId: processId,
            WindowHandle: bogusHandle,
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
            $"Bogus-HWND focus verification took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public async Task Focus_verifier_owner_mismatch_fails_fast_with_window_not_found()
    {
        // Create a real window owned by this process, then claim a
        // different snapshot pid for it. The HWND probe must fail closed
        // (WindowNotFound) before any circuit/provider contact, mirroring
        // the executor pre-check.
        const uint wsPopup = 0x80000000;
        var hwnd = CreateWindowExW(
            0, "STATIC", null, wsPopup, 0, 0, 0, 0, nint.Zero, nint.Zero, nint.Zero, nint.Zero);
        if (hwnd == 0)
            return;

        try
        {
            if (!IsWindow(hwnd))
                return;

            var handle = hwnd.ToInt64();
            var ownerProcessId = Environment.ProcessId;
            var mismatchedProcessId = ownerProcessId == int.MaxValue ? 0 : ownerProcessId + 4;
            Assert.NotEqual(ownerProcessId, mismatchedProcessId);

            var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
            leases.BeginSnapshot("focus-owner-mismatch", mismatchedProcessId, handle);
            var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
            var snapshot = new SemanticSnapshot(
                SnapshotId: "focus-owner-mismatch",
                ProcessId: mismatchedProcessId,
                WindowHandle: handle,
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
                $"Owner-mismatch focus verification took {stopwatch.Elapsed}; expected a fast failure.");
        }
        finally
        {
            if (hwnd != 0)
                DestroyWindow(hwnd);
        }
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
