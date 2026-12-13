using System.Runtime.InteropServices;
using Sightline.Core;
using Sightline.Windows;
using Xunit;

namespace Sightline.Windows.Tests;

public sealed class ActionSafetyTests
{
    private static SemanticSnapshot Snapshot(string id, int processId = 42, long handle = 84) =>
        new(id, processId, handle, DateTimeOffset.UtcNow, Array.Empty<SemanticElement>(), false, null);

    // The executor probes the snapshot HWND before approval, so tests that
    // exercise approval/journal deny-ordering must supply a real window
    // owned by this process; a fake pid/handle correctly fails earlier as
    // WindowNotFound (see ObserverAttachTests). Tests that are rejected
    // before the probe (stale, sensitive, unidentifiable) keep fake ids.
    private sealed class LiveTestWindow : IDisposable
    {
        private nint _hwnd;

        private LiveTestWindow(nint hwnd)
        {
            _hwnd = hwnd;
            Handle = hwnd.ToInt64();
        }

        public int ProcessId => Environment.ProcessId;
        public long Handle { get; }

        public static LiveTestWindow? TryCreate()
        {
            const uint wsPopup = 0x80000000;
            var hwnd = CreateWindowExW(
                0, "STATIC", null, wsPopup, 0, 0, 0, 0, nint.Zero, nint.Zero, nint.Zero, nint.Zero);
            if (hwnd == 0 || !IsWindow(hwnd))
            {
                if (hwnd != 0)
                    DestroyWindow(hwnd);
                return null;
            }

            return new LiveTestWindow(hwnd);
        }

        public void Dispose()
        {
            if (_hwnd != 0)
            {
                DestroyWindow(_hwnd);
                _hwnd = nint.Zero;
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
    }

    [Fact]
    public async Task Desktop_actions_deny_without_trusted_approval_before_provider_access()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases);
        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle),
            new SemanticAction(SemanticActionKind.Invoke, reference));
        Assert.False(receipt.Ok);
        Assert.False(receipt.Verified);
        Assert.Equal(SightlineErrorCode.ConfirmationRequired, receipt.ErrorCode);
        Assert.Null(receipt.Readback);
    }

    [Fact]
    public async Task Approved_action_without_durable_journal_denies_before_process_attach()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases, approval: new AllowingApproval());

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle), new SemanticAction(SemanticActionKind.Invoke, reference));

        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.PermissionDenied, receipt.ErrorCode);
        Assert.False(receipt.Verified);
    }

    private sealed class AllowingApproval : IDesktopActionApproval
    {
        public bool IsApproved(SemanticSnapshot snapshot, SemanticAction action) => true;
    }

    [Fact]
    public async Task Existing_mutation_record_blocks_approved_action_before_UIA_attach()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var journal = new PendingJournal();
        var executor = new FlaUiActionExecutor(leases,
            approval: new AllowingApproval(), journal: journal);

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle), new SemanticAction(SemanticActionKind.Invoke, reference));

        Assert.Equal(SightlineErrorCode.UnknownEffect, receipt.ErrorCode);
        Assert.False(receipt.Ok);
        Assert.Equal(0, journal.BeginCalls);
    }

    private sealed class PendingJournal : IDesktopMutationJournal
    {
        public bool HasPending => true;
        public int BeginCalls { get; private set; }
        public bool TryBegin(SemanticSnapshot snapshot, SemanticAction action)
        {
            BeginCalls++;
            return false;
        }
        public bool TryCompleteVerified() => false;
        public bool TryCompleteWithOutcome(MutationJournalCompletionOutcome outcome) => false;
        public PendingMutationRead TryReadPending() => new(PendingMutationReadStatus.Unreadable);
        public void PreserveUnknown() { }
    }



    [Fact]
    public async Task Unapproved_SetValue_must_not_echo_candidate_values()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("Message", "Message", "Edit"));
        await using var diagnostics = new DiagnosticRecorder(16);
        var executor = new FlaUiActionExecutor(leases, diagnostics: diagnostics);
        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle), new SemanticAction(SemanticActionKind.SetValue, reference, "synthetic-unique-value"));
        Assert.Equal(SightlineErrorCode.ConfirmationRequired, receipt.ErrorCode);
        Assert.Null(receipt.Readback);
        var exported = System.Text.Json.JsonSerializer.Serialize(diagnostics.Snapshot());
        Assert.DoesNotContain("synthetic-unique-value", exported);
    }

    [Fact]
    public async Task Explicitly_denied_action_is_blocked_before_provider_access()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases, approval: new DenyingApproval());
        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle), new SemanticAction(SemanticActionKind.Invoke, reference));
        Assert.Equal(SightlineErrorCode.ConfirmationRequired, receipt.ErrorCode);
    }

    [Fact]
    public async Task Approval_provider_exception_fails_closed_before_attaching_to_process()
    {
        using var window = LiveTestWindow.TryCreate();
        if (window is null)
            return;

        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", window.ProcessId, window.Handle);
        var reference = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases, approval: new ThrowingApproval());
        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", window.ProcessId, window.Handle), new SemanticAction(SemanticActionKind.Invoke, reference));
        Assert.Equal(SightlineErrorCode.ConfirmationRequired, receipt.ErrorCode);
        Assert.False(receipt.Ok);
    }

    private sealed class ThrowingApproval : IDesktopActionApproval
    {
        public bool IsApproved(SemanticSnapshot snapshot, SemanticAction action) =>
            throw new InvalidOperationException("synthetic approval failure");
    }

    private sealed class DenyingApproval : IDesktopActionApproval
    {
        public bool IsApproved(SemanticSnapshot snapshot, SemanticAction action) => false;
    }

    [Fact]
    public async Task Stale_snapshot_is_rejected_before_live_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var elementRef = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases);

        var receipt = await executor.ExecuteAsync(
            Snapshot("stale"),
            new SemanticAction(SemanticActionKind.Invoke, elementRef));

        Assert.False(receipt.Ok);
        Assert.False(receipt.Verified);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Fact]
    public async Task Wrong_window_identity_is_rejected_before_live_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var elementRef = leases.Register(new WindowsElementLocator("ApplyButton", "Apply", "Button"));
        var executor = new FlaUiActionExecutor(leases);

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh", handle: 999),
            new SemanticAction(SemanticActionKind.Invoke, elementRef));

        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Fact]
    public async Task Unknown_ref_is_rejected_before_live_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var executor = new FlaUiActionExecutor(leases);

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh"),
            new SemanticAction(SemanticActionKind.Invoke, "w:42:g1:e404"));

        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Theory]
    [InlineData(SemanticActionKind.Invoke)]
    [InlineData(SemanticActionKind.SetValue)]
    public async Task Sensitive_leases_are_rejected_before_live_process_access(SemanticActionKind kind)
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var elementRef = leases.Register(new WindowsElementLocator(null, null, "Edit", IsSensitive: true));
        var executor = new FlaUiActionExecutor(leases);

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh"),
            kind == SemanticActionKind.Invoke
                ? new SemanticAction(kind, elementRef)
                : new SemanticAction(kind, elementRef, "should-not-be-sent"));

        Assert.False(receipt.Ok);
        Assert.False(receipt.Verified);
        Assert.Null(receipt.Readback);
        Assert.Equal(SightlineErrorCode.PermissionDenied, receipt.ErrorCode);
    }

    [Fact]
    public async Task Credential_named_controls_are_denied_before_provider_attach()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var elementRef = leases.Register(new WindowsElementLocator("new_password", "New password", "Edit"));
        var executor = new FlaUiActionExecutor(leases);

        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh"),
            new SemanticAction(SemanticActionKind.SetValue, elementRef, "synthetic-value"));

        Assert.Equal(SightlineErrorCode.PermissionDenied, receipt.ErrorCode);
        Assert.Null(receipt.Readback);
    }

    [Theory]
    [InlineData("ApplyButton", "Apply", "Button", true)]
    [InlineData("ApplyButton", "Delete", "Button", false)]
    [InlineData("OtherButton", "Apply", "Button", false)]
    [InlineData("ApplyButton", "Apply", "Edit", false)]
    public void Locator_requires_every_available_observed_identity_field(
        string automationId, string name, string type, bool expected)
    {
        var locator = new WindowsElementLocator("ApplyButton", "Apply", "Button");
        Assert.Equal(expected, locator.Matches(automationId, name, type));
    }

    [Fact]
    public void Unnamed_controls_are_not_guessable_action_targets()
    {
        var locator = new WindowsElementLocator(null, null, "Button");
        Assert.False(locator.IsIdentifiable);
        Assert.False(locator.Matches(null, null, "Button"));
        Assert.True(new WindowsElementLocator("ApplyButton", null, "Button").IsIdentifiable);
        Assert.True(new WindowsElementLocator(null, "Apply", "Button").IsIdentifiable);
    }

    [Fact]
    public async Task Unidentifiable_action_ref_is_rejected_without_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var reference = leases.Register(new WindowsElementLocator(null, null, "Button"));
        var executor = new FlaUiActionExecutor(leases);
        var receipt = await executor.ExecuteAsync(Snapshot("fresh"),
            new SemanticAction(SemanticActionKind.Invoke, reference));
        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Fact]
    public async Task Sensitive_focus_is_denied_before_attaching_to_process()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var reference = leases.Register(new WindowsElementLocator(null, null, "Edit", IsSensitive: true));
        var verifier = new FlaUiFocusVerifier(leases);
        var receipt = await verifier.FocusAndVerifyAsync(Snapshot("fresh"), reference);
        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.PermissionDenied, receipt.ErrorCode);
    }

    [Fact]
    public async Task Unknown_identity_focus_is_denied_without_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var reference = leases.Register(new WindowsElementLocator(null, null, "Button"));
        var verifier = new FlaUiFocusVerifier(leases);
        var receipt = await verifier.FocusAndVerifyAsync(Snapshot("fresh"), reference);
        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Fact]
    public async Task Focus_verifier_rejects_stale_ref_before_live_process_access()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var verifier = new FlaUiFocusVerifier(leases);

        var receipt = await verifier.FocusAndVerifyAsync(
            Snapshot("fresh"),
            "w:42:g1:e404");

        Assert.False(receipt.Ok);
        Assert.Equal(SightlineErrorCode.StateChanged, receipt.ErrorCode);
    }

    [Fact]
    public async Task Action_diagnostics_never_capture_SetValue_text()
    {
        var leases = new ElementLeaseRegistry<WindowsElementLocator>(16);
        leases.BeginSnapshot("fresh", 42, 84);
        var diagnostics = new DiagnosticRecorder(16);
        var executor = new FlaUiActionExecutor(
            leases,
            diagnostics: diagnostics);

        const string secret = "private-value-8675309";
        var receipt = await executor.ExecuteAsync(
            Snapshot("fresh"),
            new SemanticAction(SemanticActionKind.SetValue, "w:42:g1:e404", secret));

        Assert.False(receipt.Ok);
        var exported = System.Text.Json.JsonSerializer.Serialize(diagnostics.Snapshot());
        Assert.DoesNotContain(secret, exported);
        Assert.Contains("SetValue", exported);
        await diagnostics.DisposeAsync();
    }

    [Fact]
    public void Uia_circuit_opens_after_threshold_and_allows_one_probe_after_cooldown()
    {
        var now = DateTimeOffset.Parse("2026-11-10T00:00:00Z");
        var breaker = new UiaCircuitBreaker(
            new UiaCircuitBreakerOptions(MaxProcesses: 4, FailureThreshold: 2, Cooldown: TimeSpan.FromSeconds(5)),
            () => now);

        Assert.True(breaker.TryEnter(42));
        breaker.RecordFailure(42);
        Assert.True(breaker.TryEnter(42));
        breaker.RecordFailure(42);
        Assert.False(breaker.TryEnter(42));

        now = now.AddSeconds(6);
        Assert.True(breaker.TryEnter(42));
        Assert.False(breaker.TryEnter(42));

        breaker.RecordFailure(42);
        Assert.False(breaker.TryEnter(42));

        now = now.AddSeconds(6);
        Assert.True(breaker.TryEnter(42));
        breaker.RecordSuccess(42);
        Assert.True(breaker.TryEnter(42));
        Assert.Equal(0, breaker.TrackedProcessCount);
    }

    [Fact]
    public void Uia_circuit_cancellation_releases_half_open_probe()
    {
        var now = DateTimeOffset.Parse("2026-11-10T00:00:00Z");
        var breaker = new UiaCircuitBreaker(
            new UiaCircuitBreakerOptions(MaxProcesses: 4, FailureThreshold: 1, Cooldown: TimeSpan.FromSeconds(1)),
            () => now);

        Assert.True(breaker.TryEnter(42));
        breaker.RecordFailure(42);
        now = now.AddSeconds(2);

        Assert.True(breaker.TryEnter(42));
        breaker.RecordNeutral(42);
        Assert.True(breaker.TryEnter(42));
    }

    [Fact]
    public void Uia_circuit_process_table_is_hard_bounded()
    {
        var breaker = new UiaCircuitBreaker(
            new UiaCircuitBreakerOptions(MaxProcesses: 2, FailureThreshold: 3, Cooldown: TimeSpan.FromSeconds(5)));

        breaker.RecordFailure(1);
        breaker.RecordFailure(2);
        breaker.RecordFailure(3);

        Assert.Equal(2, breaker.TrackedProcessCount);
    }

    [Fact]
    public async Task Idle_session_construction_allocation_stays_bounded()
    {
        const int warmup = 25;
        const int cycles = 250;
        const long maxBytesPerSession = 4096;

        for (var i = 0; i < warmup; i++)
        {
            await using var warm = new WindowsAutomationSession();
        }

        var sessions = new WindowsAutomationSession[cycles];
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < cycles; i++)
            sessions[i] = new WindowsAutomationSession();

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        foreach (var session in sessions)
            await session.DisposeAsync();

        Assert.InRange(allocated, 0, maxBytesPerSession * cycles);
    }

    [Fact]
    public void Uia_runtime_options_reject_unbounded_or_tiny_timeouts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10)).Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5)).Validate());

        UiaRuntimeOptions.Default.Validate();
    }
}
