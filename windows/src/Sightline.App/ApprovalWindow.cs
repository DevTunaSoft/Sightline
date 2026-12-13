using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Sightline.Core;
using Sightline.Windows;

namespace Sightline.App;

/// <summary>
/// Slice-1 operator console: the user picks a window, observes it, picks one
/// element and action, reviews the exact summary, and approves or denies in
/// the owned confirmation dialog. There is no planner and no autonomous mode.
/// The executor only ever sees the session's approval/journal interfaces; the
/// concrete approval is armed exclusively by <see cref="ApprovalDialog"/>.
/// </summary>
internal sealed class ApprovalWindow : Window
{
    private readonly WindowsAutomationSession _session;
    private readonly OneShotDesktopActionApproval _approval;
    private readonly FileDesktopMutationJournal? _journal;
    private readonly JournalProvisioning _provisioning;

    private readonly TextBlock _status;
    private readonly TextBlock _provisioningError;
    private readonly TextBlock _journalLine;
    private readonly ListBox _windowsList;
    private readonly Button _refreshWindowsButton;
    private readonly Button _observeButton;
    private readonly TextBlock _snapshotInfo;
    private readonly ListBox _elementsList;
    private readonly RadioButton _invokeRadio;
    private readonly RadioButton _setValueRadio;
    private readonly TextBox _valueBox;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _reasonText;
    private readonly Button _reviewButton;

    private readonly StackPanel _pendingPanel;
    private readonly TextBlock _pendingSummary;
    private readonly Button _reobservePendingButton;
    private readonly Button _verifiedHappenedButton;
    private readonly Button _verifiedDidNotButton;
    private readonly Button _discardButton;
    private readonly StackPanel _discardConfirmPanel;
    private readonly Button _discardCancelButton;
    private readonly Button _discardConfirmButton;

    private IReadOnlyList<DesktopWindowInfo> _windows = Array.Empty<DesktopWindowInfo>();
    private SemanticSnapshot? _snapshot;
    private PendingMutationReadStatus _pendingStatus = PendingMutationReadStatus.None;
    private PendingMutationSummary? _pendingSummaryData;
    private SemanticSnapshot? _beforeUnknownSnapshot;
    private (string? Name, string? AutomationId)? _lastTargetIdentity;
    private (int ProcessId, string Description)? _processDescriptionCache;

    public ApprovalWindow(
        WindowsAutomationSession session,
        OneShotDesktopActionApproval approval,
        FileDesktopMutationJournal? journal,
        JournalProvisioning provisioning)
    {
        _session = session;
        _approval = approval;
        _journal = journal;
        _provisioning = provisioning;

        Title = "Sightline — Windows approval";
        Width = 980;
        Height = 760;
        MinWidth = 820;
        MinHeight = 560;
        Topmost = false;
        AutomationProperties.SetName(this, "Sightline Windows approval");

        var heading = Heading("Sightline Windows approval", 20);
        var explanation = new TextBlock
        {
            Text = "Operator console (slice 1): choose a window, observe it, pick one element and action, " +
                   "then review the exact summary. Nothing runs without your explicit one-time approval.",
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(explanation, "Console explanation");

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(_status, "Status");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        _provisioningError = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = provisioning.Error is null ? Visibility.Collapsed : Visibility.Visible,
            Text = provisioning.Error is null ? string.Empty : "Error: " + provisioning.Error,
            Margin = new Thickness(0, 8, 0, 0)
        };
        AutomationProperties.SetAutomationId(_provisioningError, "Journal provisioning error");

        _journalLine = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_journalLine, "Journal status");

        // --- Reconciliation panel (startup pending or post-unknown-effect) ---
        _pendingSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_pendingSummary, "Pending record summary");

        _reobservePendingButton = MakeButton("Re-observe to reconcile", "Re-observe to reconcile");
        _reobservePendingButton.Click += OnReobservePendingClick;
        _verifiedHappenedButton = MakeButton("I verified the effect happened", "I verified the effect happened");
        _verifiedHappenedButton.Click += (_, _) => CompletePending(
            MutationJournalCompletionOutcome.VerifiedEffect,
            "Verified: you attested the effect happened. The pending record is cleared.");
        _verifiedDidNotButton = MakeButton(
            "I verified it did not happen — do not retry", "I verified it did not happen — do not retry");
        _verifiedDidNotButton.Click += (_, _) => CompletePending(
            MutationJournalCompletionOutcome.VerifiedNoEffect,
            "Attested: you verified the effect did not happen. The pending record is cleared; do not retry that action.");

        _discardConfirmPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var discardWarning = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Warning: this permanently discards the pending record without knowing whether the previous " +
                   "action took effect. Only discard it if you have checked the application itself and are " +
                   "certain nothing is waiting to be reconciled. This cannot be undone."
        };
        AutomationProperties.SetName(discardWarning, "Discard warning");
        _discardConfirmButton = MakeButton("Discard record permanently", "Discard record permanently");
        _discardConfirmButton.Click += (_, _) => CompletePending(
            MutationJournalCompletionOutcome.DiscardedUnreadable,
            "Discarded: the unreadable pending record was discarded by your explicit confirmation.");
        _discardCancelButton = MakeButton("Cancel discard", "Cancel discard");
        _discardButton = MakeButton("Discard unreadable record…", "Discard unreadable record");
        _discardCancelButton.Click += (_, _) =>
        {
            _discardConfirmPanel.Visibility = Visibility.Collapsed;
            _discardButton.Focus();
        };
        _discardButton.Click += (_, _) =>
        {
            _discardConfirmPanel.Visibility = Visibility.Visible;
            _discardCancelButton.Focus();
        };
        _discardConfirmPanel.Children.Add(discardWarning);
        _discardConfirmPanel.Children.Add(_discardCancelButton);
        _discardConfirmPanel.Children.Add(_discardConfirmButton);

        var unknownLine = new TextBlock { Text = "Unknown effect is not a retry authorization." };
        AutomationProperties.SetName(unknownLine, "Unknown effect warning");

        _pendingPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
        _pendingPanel.Children.Add(Heading("Reconciliation required", 16));
        _pendingPanel.Children.Add(_pendingSummary);
        _pendingPanel.Children.Add(unknownLine);
        _pendingPanel.Children.Add(_reobservePendingButton);
        _pendingPanel.Children.Add(_verifiedHappenedButton);
        _pendingPanel.Children.Add(_verifiedDidNotButton);
        _pendingPanel.Children.Add(_discardButton);
        _pendingPanel.Children.Add(_discardConfirmPanel);

        // --- Window + observe ---
        _windowsList = new ListBox { Height = 130 };
        AutomationProperties.SetName(_windowsList, "Windows");
        _windowsList.SelectionChanged += (_, _) =>
        {
            if (_snapshot is not null && SelectedWindow() is { } window && window.Handle != _snapshot.WindowHandle)
                ClearObservation();
            UpdateSummary();
        };
        _refreshWindowsButton = MakeButton("Refresh windows", "Refresh windows");
        _refreshWindowsButton.Click += OnRefreshWindowsClick;

        _observeButton = MakeButton("Observe selected window", "Observe selected window");
        _observeButton.Click += OnObserveClick;
        _snapshotInfo = new TextBlock
        {
            Text = "No snapshot captured yet.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        AutomationProperties.SetAutomationId(_snapshotInfo, "Snapshot information");

        // --- Elements ---
        _elementsList = new ListBox { Height = 170 };
        AutomationProperties.SetName(_elementsList, "Elements");
        _elementsList.SelectionChanged += (_, _) => UpdateSummary();

        // --- Action ---
        _valueBox = new TextBox
        {
            IsEnabled = false,
            MinWidth = 360,
            Margin = new Thickness(0, 6, 0, 0)
        };
        AutomationProperties.SetName(_valueBox, "Value text");
        _valueBox.TextChanged += (_, _) => UpdateSummary();

        _invokeRadio = new RadioButton
        {
            Content = "Invoke",
            IsChecked = true,
            IsEnabled = false,
            Margin = new Thickness(0, 0, 16, 0)
        };
        AutomationProperties.SetName(_invokeRadio, "Invoke action");
        _setValueRadio = new RadioButton { Content = "SetValue (type text)", IsEnabled = false };
        AutomationProperties.SetName(_setValueRadio, "SetValue action");
        _invokeRadio.Checked += (_, _) => { _valueBox.IsEnabled = false; UpdateSummary(); };
        _setValueRadio.Checked += (_, _) => { _valueBox.IsEnabled = _snapshot is not null && _pendingStatus == PendingMutationReadStatus.None; UpdateSummary(); };

        var valueHint = new TextBlock
        {
            Text = "Value text is shown only while you review; it is never logged or written to receipts.",
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(valueHint, "Value text hint");

        // --- Summary + review ---
        var summaryHeading = Heading("Action summary", 16);
        _summaryText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(_summaryText, "Action summary text");
        AutomationProperties.SetLabeledBy(_summaryText, summaryHeading);
        _reasonText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(_reasonText, "Approvable");
        _reviewButton = MakeButton("Review action…", "Review action");
        _reviewButton.Click += OnReviewClick;

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(heading);
        panel.Children.Add(explanation);
        panel.Children.Add(_status);
        panel.Children.Add(_provisioningError);
        panel.Children.Add(_journalLine);
        panel.Children.Add(_pendingPanel);
        panel.Children.Add(Spacer());
        panel.Children.Add(Heading("1. Window", 16));
        panel.Children.Add(_windowsList);
        panel.Children.Add(_refreshWindowsButton);
        panel.Children.Add(Spacer());
        panel.Children.Add(Heading("2. Observe", 16));
        panel.Children.Add(_observeButton);
        panel.Children.Add(_snapshotInfo);
        panel.Children.Add(Spacer());
        panel.Children.Add(Heading("3. Element", 16));
        panel.Children.Add(_elementsList);
        panel.Children.Add(Spacer());
        panel.Children.Add(Heading("4. Action", 16));
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal };
        actionRow.Children.Add(_invokeRadio);
        actionRow.Children.Add(_setValueRadio);
        panel.Children.Add(actionRow);
        panel.Children.Add(_valueBox);
        panel.Children.Add(valueHint);
        panel.Children.Add(Spacer());
        panel.Children.Add(summaryHeading);
        panel.Children.Add(_summaryText);
        panel.Children.Add(_reasonText);
        panel.Children.Add(_reviewButton);

        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        Closed += (_, _) => _approval.Revoke();

        Loaded += (_, _) =>
        {
            // Initial focus only (Loaded fires once): pending reconciliation
            // takes priority when its panel is visible; _windowsList otherwise.
            if (_pendingPanel.Visibility == Visibility.Visible &&
                _verifiedHappenedButton.Visibility == Visibility.Visible &&
                _verifiedHappenedButton.IsEnabled)
            {
                _verifiedHappenedButton.Focus();
            }
            else if (_pendingPanel.Visibility == Visibility.Visible &&
                     _discardButton.Visibility == Visibility.Visible &&
                     _discardButton.IsEnabled)
            {
                _discardButton.Focus();
            }
            else
            {
                _windowsList.Focus();
            }
        };

        RefreshJournalState();
        if (!_provisioning.Ready)
        {
            SetStatus("Observation only — mutations are disabled (journal provisioning failed). You can observe windows, but no action can be approved.");
        }
        else
        {
            SetStatus(_pendingStatus == PendingMutationReadStatus.None
                ? "Ready: refresh the window list, then observe a window."
                : "Blocked: an unresolved previous action must be reconciled before any new action.");
        }
        UpdateSummary();
    }

    private static FrameworkElement Spacer() => new Border { Height = 12 };

    private static TextBlock Heading(string text, double fontSize)
    {
        var heading = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        AutomationProperties.SetName(heading, text);
        return heading;
    }

    private static Button MakeButton(string content, string automationName)
    {
        var button = new Button
        {
            Content = content,
            IsDefault = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 8, 0),
            Padding = new Thickness(10, 4, 10, 4)
        };
        AutomationProperties.SetName(button, automationName);
        return button;
    }

    private void SetStatus(string text) =>
        _status.Text = ApprovalText.SafeSingleLine(text, 500);

    /// <summary>
    /// Journal status line text. When the test-seam override is active, the
    /// override directory is always surfaced so the operator can see the
    /// journal does not live at the fixed per-user path.
    /// </summary>
    private string JournalLineText(string text) =>
        _provisioning.UsedOverride && _provisioning.JournalDirectory.Length > 0
            ? $"{text} (test override journal directory: {ApprovalText.SafeSingleLine(_provisioning.JournalDirectory, 220)})"
            : text;

    private DesktopWindowInfo? SelectedWindow() =>
        _windowsList.SelectedIndex >= 0 && _windowsList.SelectedIndex < _windows.Count
            ? _windows[_windowsList.SelectedIndex]
            : null;

    private SemanticElement? SelectedElement() =>
        _snapshot is not null && _elementsList.SelectedIndex >= 0 &&
        _elementsList.SelectedIndex < _snapshot.Elements.Count
            ? _snapshot.Elements[_elementsList.SelectedIndex]
            : null;

    private string DescribeProcess(int processId)
    {
        if (_processDescriptionCache is { } cached && cached.ProcessId == processId)
            return cached.Description;
        var description = $"PID {processId} — verify this is the expected app";
        try
        {
            var inspection = _session.ProcessInspector.Inspect(processId);
            if (inspection.Status == ProcessInspectionStatus.Available && inspection.Process is not null)
            {
                var name = ApprovalText.SafeSingleLine(inspection.Process.Name, 80);
                description = name.Length > 0 ? $"{name} (PID {processId})" : description;
            }
        }
        catch
        {
            // Display-only fallback already carries the raw PID.
        }

        _processDescriptionCache = (processId, description);
        return description;
    }

    // --- Window discovery / observation (read-only, user-triggered, no polling) ---

    private void OnRefreshWindowsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _windows = _session.WindowDiscovery.Discover();
            _windowsList.Items.Clear();
            foreach (var window in _windows)
            {
                _windowsList.Items.Add(
                    $"{ApprovalText.SafeSingleLine(window.Title, 120)} · {DescribeProcess(window.ProcessId)} · HWND {window.Handle}");
            }

            SetStatus($"Windows: {_windows.Count} shown.");
        }
        catch (Exception ex)
        {
            SetStatus($"Error: window list unavailable ({ex.GetType().Name}).");
        }
    }

    private async void OnObserveClick(object sender, RoutedEventArgs e)
    {
        var window = SelectedWindow();
        if (window is null)
        {
            SetStatus("Error: select a window first.");
            return;
        }

        _observeButton.IsEnabled = false;
        // Sequential session use: Review (and thus execution) must not start
        // while an observation is in flight on the threadpool. The finally
        // block re-enables via UpdateSummary once the await completes.
        _reviewButton.IsEnabled = false;
        try
        {
            // UIA runs off the UI thread via Task.Run (threadpool MTA avoids
            // STA/modal COM marshaling deadlocks live-verified in the dialog);
            // the await captures UI context, so all UI updates below resume
            // on the UI thread. Journal reads stay on the UI thread (fast
            // bounded file IO, no UIA).
            var snapshot = await Task.Run(() => _session.Observer.ObserveWindowAsync(window.Handle, new ObservationBudget()).AsTask());
            _snapshot = snapshot;
            _processDescriptionCache = null;
            _elementsList.Items.Clear();
            foreach (var element in snapshot.Elements)
                _elementsList.Items.Add(ElementDisplay(snapshot, element));
            _snapshotInfo.Text =
                $"Snapshot {ApprovalText.SnapshotSuffix(snapshot.SnapshotId)} · captured {snapshot.CapturedAt.ToLocalTime():HH:mm:ss} · " +
                $"{snapshot.Elements.Count} elements · truncated: {(snapshot.Truncated ? "yes" : "no")}.";
            SetStatus($"Observed: {snapshot.Elements.Count} elements" +
                      (snapshot.Truncated ? " (truncated — not approvable)." : "."));
        }
        catch (Exception ex)
        {
            SetStatus($"Error: observation failed ({ex.GetType().Name}).");
        }
        finally
        {
            _observeButton.IsEnabled = true;
            UpdateSummary();
        }
    }

    private string ElementDisplay(SemanticSnapshot snapshot, SemanticElement element)
    {
        var reasons = ElementReasons(snapshot, element);
        var label = !string.IsNullOrWhiteSpace(element.Name) ? element.Name : element.AutomationId;
        var text =
            $"{ApprovalText.SafeSingleLine(label, 120)} · {ApprovalText.SafeSingleLine(element.ControlType, 60)} · depth {element.Depth} · " +
            (element.IsEnabled ? "enabled" : "disabled");
        return reasons.Count == 0 ? text : text + $" · not approvable: {reasons[0]}";
    }

    // --- Summary + approvability (mirrors the approval/executor primitives) ---

    private SemanticAction BuildAction(SemanticElement element)
    {
        if (_setValueRadio.IsChecked == true)
            return new SemanticAction(SemanticActionKind.SetValue, element.Ref, _valueBox.Text);
        return new SemanticAction(SemanticActionKind.Invoke, element.Ref);
    }

    private IReadOnlyList<string> ApprovableReasons(SemanticSnapshot? snapshot, SemanticElement? element, SemanticAction? action)
    {
        var reasons = new List<string>();
        if (snapshot is null)
        {
            reasons.Add("Observe a window first.");
            return reasons;
        }

        if (snapshot.Truncated)
            reasons.Add("Snapshot is truncated.");
        if (snapshot.ProcessId <= 0 || snapshot.WindowHandle == 0 ||
            string.IsNullOrWhiteSpace(snapshot.SnapshotId) || snapshot.SnapshotId.Length > 128 ||
            snapshot.Elements.Count > 10_000)
            reasons.Add("Snapshot identity is incomplete.");

        if (element is null)
        {
            reasons.Add("Select an element.");
        }
        else
        {
            reasons.AddRange(ElementReasons(snapshot, element));
        }

        if (action is not null && !DesktopActionValidation.IsValid(action))
            reasons.Add("Action is malformed or its value is over 4000 characters.");

        if (_pendingStatus != PendingMutationReadStatus.None)
            reasons.Add("An unresolved previous action blocks approval.");
        if (!_provisioning.Ready)
            reasons.Add("Mutations are disabled (journal provisioning error).");
        return reasons;
    }

    private static IReadOnlyList<string> ElementReasons(SemanticSnapshot snapshot, SemanticElement element)
    {
        var reasons = new List<string>();
        if (!element.IsEnabled)
            reasons.Add("target is disabled");
        if (string.IsNullOrWhiteSpace(element.ControlType) || element.ControlType.Length > 128)
            reasons.Add("target control type is missing");
        if (string.IsNullOrWhiteSpace(element.Name) && string.IsNullOrWhiteSpace(element.AutomationId))
            reasons.Add("target has no name or automation ID");
        if (element.Name is { Length: > 256 } || element.AutomationId is { Length: > 128 })
            reasons.Add("target identifying text is oversized");
        if (SensitiveControlPolicy.IsSensitive(false, element.Name, element.AutomationId))
            reasons.Add("target looks sensitive (credential/payment)");
        if (snapshot.Elements.Count(candidate => string.Equals(candidate.Ref, element.Ref, StringComparison.Ordinal)) != 1)
            reasons.Add("target reference is duplicated or missing");
        if (snapshot.Elements.Count(candidate =>
                string.Equals(candidate.Name, element.Name, StringComparison.Ordinal) &&
                string.Equals(candidate.AutomationId, element.AutomationId, StringComparison.Ordinal) &&
                string.Equals(candidate.ControlType, element.ControlType, StringComparison.Ordinal) &&
                candidate.Depth == element.Depth) > 1)
            reasons.Add("an identical target appears more than once");
        return reasons;
    }

    private void UpdateSummary()
    {
        var element = SelectedElement();
        var action = _snapshot is not null && element is not null ? BuildAction(element) : null;
        var reasons = ApprovableReasons(_snapshot, element, action);

        if (_snapshot is null || element is null || action is null)
        {
            _summaryText.Text = "No action selected. Observe a window and select an element.";
        }
        else
        {
            _summaryText.Text = BuildSummaryText(_snapshot, element, action);
        }

        _reasonText.Text = reasons.Count == 0
            ? "Ready for review on this exact snapshot."
            : "Not approvable: " + string.Join(" ", reasons);
        _reviewButton.IsEnabled = reasons.Count == 0;
        _invokeRadio.IsEnabled = _setValueRadio.IsEnabled =
            _snapshot is not null && _pendingStatus == PendingMutationReadStatus.None;
        _valueBox.IsEnabled = _setValueRadio.IsChecked == true &&
                              _snapshot is not null && _pendingStatus == PendingMutationReadStatus.None;
    }

    private string BuildSummaryText(SemanticSnapshot snapshot, SemanticElement element, SemanticAction action)
    {
        var age = DateTimeOffset.UtcNow - snapshot.CapturedAt;
        var ageText = age < TimeSpan.Zero ? "age unknown (clock)" : $"age {(long)age.TotalSeconds}s";
        var valueText = action.Kind == SemanticActionKind.SetValue
            ? ApprovalText.SafeValuePreview(action.Value)
            : "— (Invoke has no value)";
        var journalText = _pendingStatus == PendingMutationReadStatus.None
            ? "No unresolved previous action"
            : "Unresolved previous action — reconciliation required";
        return string.Join(Environment.NewLine,
            $"Action: {action.Kind}",
            $"Value: {valueText}",
            $"Target: Name={ApprovalText.SafeSingleLine(element.Name, 256)} · " +
            $"AutomationId={ApprovalText.SafeSingleLine(element.AutomationId, 128)} · " +
            $"ControlType={ApprovalText.SafeSingleLine(element.ControlType, 128)} · Depth={element.Depth}",
            $"Process: {DescribeProcess(snapshot.ProcessId)}",
            $"Window HWND: {snapshot.WindowHandle}",
            $"Snapshot: {ApprovalText.SnapshotSuffix(snapshot.SnapshotId)} · captured {snapshot.CapturedAt.ToLocalTime():HH:mm:ss} · {ageText}",
            $"Journal: {journalText}");
    }

    // --- Review / approve / execute flow ---

    private void OnReviewClick(object sender, RoutedEventArgs e)
    {
        var snapshot = _snapshot;
        var element = SelectedElement();
        if (snapshot is null || element is null)
            return;
        var action = BuildAction(element);
        if (ApprovableReasons(snapshot, element, action).Count > 0)
        {
            UpdateSummary();
            return;
        }

        if (_journal?.HasPending == true)
        {
            RefreshJournalState();
            SetStatus("Error: an unresolved previous action blocks approval; reconcile it first.");
            return;
        }

        var dialog = new ApprovalDialog(
            _session, _approval, _journal, snapshot, action,
            BuildSummaryText(snapshot, element, action))
        {
            Owner = this
        };
        dialog.ShowDialog();

        if (dialog.TimedOut)
        {
            _approval.Revoke();
            SetStatus("Approval timed out; nothing was done.");
            ClearValueAfterOutcome();
            return;
        }

        if (dialog.BlockedByJournal)
        {
            _approval.Revoke();
            RefreshJournalState();
            SetStatus("Error: approval blocked by an unresolved previous action; reconcile it first.");
            ClearValueAfterOutcome();
            return;
        }

        if (dialog.ArmRejected)
        {
            _approval.Revoke();
            var target = (element.Name, element.AutomationId);
            _lastTargetIdentity = target;
            _beforeUnknownSnapshot = snapshot;
            ClearObservation();
            SetStatus("Approval rejected — control changed or not approvable; re-observe required.");
            ClearValueAfterOutcome();
            return;
        }

        if (dialog.Receipt is { } receipt)
        {
            _lastTargetIdentity = (element.Name, element.AutomationId);
            _beforeUnknownSnapshot = snapshot;
            HandleOutcome(receipt);
            ClearValueAfterOutcome();
            return;
        }

        _approval.Revoke();
        SetStatus("Action denied; nothing was executed.");
        ClearValueAfterOutcome();
    }

    private void HandleOutcome(ActionReceipt receipt)
    {
        _approval.Revoke();
        ClearObservation();

        if (receipt.Ok && receipt.Verified && receipt.ErrorCode is null)
        {
            RefreshJournalState();
            SetStatus("Verified: the action completed and its effect was verified. Observe again before any new action.");
            return;
        }

        if (receipt.ErrorCode == SightlineErrorCode.UnknownEffect)
        {
            RefreshJournalState();
            if (_journal?.HasPending == true)
            {
                SetStatus("Unknown effect: the action may or may not have happened. Reconcile below before any new action.");
            }
            else
            {
                // FlaUiActionExecutor ordering proves this branch never began
                // the mutation: TryBegin precedes any provider side effect, and
                // every unverified post-mutation path preserves the record.
                SetStatus("No action was taken: the mutation never began. Observe again before any new action.");
            }

            return;
        }

        // Pre-TryBegin codes in FlaUiActionExecutor ordering (validation, stale
        // lease, sensitive/unidentifiable, approval, circuit, window/element
        // re-resolution, live sensitive/disabled checks): the journal never
        // began for this attempt, so "no action was taken" is provable.
        SetStatus($"No action was taken: {PlainReason(receipt)} Observe again before any new action.");
        RefreshJournalState();
    }

    private static string PlainReason(ActionReceipt receipt) => receipt.ErrorCode switch
    {
        SightlineErrorCode.ConfirmationRequired => "the approval did not match the live control state.",
        SightlineErrorCode.PermissionDenied => "the target is sensitive or the journal is unavailable.",
        SightlineErrorCode.StateChanged => "the window or target changed since observation.",
        SightlineErrorCode.ControlNotActionable => "the action is malformed or the control does not support it.",
        SightlineErrorCode.WindowNotFound => "the target window is unavailable.",
        SightlineErrorCode.UiaUnavailable => "UI Automation is unavailable or temporarily refusing.",
        SightlineErrorCode.VerificationFailed => "no verified effect was established.",
        _ => $"no verified effect ({receipt.ErrorCode})."
    };

    private void ClearValueAfterOutcome() => _valueBox.Clear();

    private void ClearObservation()
    {
        _snapshot = null;
        _elementsList.Items.Clear();
        _elementsList.SelectedIndex = -1;
        _snapshotInfo.Text = "No snapshot captured yet.";
        UpdateSummary();
    }

    // --- Pending-record reconciliation ---

    private void RefreshJournalState()
    {
        if (_journal is null)
        {
            _pendingStatus = PendingMutationReadStatus.Unreadable;
            _pendingSummaryData = null;
            _journalLine.Text = JournalLineText("Journal: unavailable (see provisioning error above); mutations disabled.");
            _pendingPanel.Visibility = Visibility.Collapsed;
            UpdateSummary();
            return;
        }

        PendingMutationRead read;
        try
        {
            read = _journal.TryReadPending();
        }
        catch
        {
            read = new PendingMutationRead(PendingMutationReadStatus.Unreadable);
        }

        _pendingStatus = read.Status;
        _pendingSummaryData = read.Summary;
        _discardConfirmPanel.Visibility = Visibility.Collapsed;

        if (read.Status == PendingMutationReadStatus.None)
        {
            _journalLine.Text = JournalLineText(_provisioning.Ready
                ? "Journal: No unresolved previous action."
                : "Journal: mutations disabled (journal provisioning failed); observation only.");
            _pendingPanel.Visibility = Visibility.Collapsed;
        }
        else if (read.Status == PendingMutationReadStatus.Readable && read.Summary is { } summary)
        {
            _journalLine.Text = JournalLineText("Journal: unresolved previous action — reconciliation required.");
            _pendingSummary.Text =
                $"Recorded {summary.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss} · action kind {summary.Kind} · " +
                $"window HWND {summary.WindowHandle} · process {DescribeProcess(summary.ProcessId)} · " +
                $"record …{summary.RecordId.ToString("N")[^8..]}. " +
                "Check the application itself, then attest below.";
            _reobservePendingButton.Visibility = Visibility.Visible;
            _verifiedHappenedButton.Visibility = Visibility.Visible;
            _verifiedDidNotButton.Visibility = Visibility.Visible;
            _discardButton.Visibility = Visibility.Collapsed;
            _pendingPanel.Visibility = Visibility.Visible;
        }
        else
        {
            _journalLine.Text = JournalLineText("Journal: unresolved previous action — reconciliation required.");
            _pendingSummary.Text =
                "Unreadable pending record: a record exists but cannot be trusted or parsed. " +
                "It still blocks all actions until you discard it below.";
            _reobservePendingButton.Visibility = Visibility.Collapsed;
            _verifiedHappenedButton.Visibility = Visibility.Collapsed;
            _verifiedDidNotButton.Visibility = Visibility.Collapsed;
            _discardButton.Visibility = Visibility.Visible;
            _pendingPanel.Visibility = Visibility.Visible;
        }

        var attestationEnabled = _provisioning.Ready;
        _verifiedHappenedButton.IsEnabled = attestationEnabled;
        _verifiedDidNotButton.IsEnabled = attestationEnabled;
        _discardButton.IsEnabled = attestationEnabled;
        _discardConfirmButton.IsEnabled = attestationEnabled;
        UpdateSummary();
    }

    private void CompletePending(MutationJournalCompletionOutcome outcome, string successStatus)
    {
        if (_journal is null || !_provisioning.Ready)
        {
            SetStatus("Error: journal completion is disabled (provisioning error).");
            return;
        }

        // Bind the attestation to the record state present NOW, re-read at
        // completion time — not merely to which button was visible when the
        // panel was rendered. Discard is only for unreadable records; the
        // verified attestations are only for readable ones. A mismatch
        // refuses and leaves the journal untouched.
        PendingMutationReadStatus currentStatus;
        try
        {
            currentStatus = _journal.TryReadPending().Status;
        }
        catch
        {
            SetStatus("Error: could not re-read the pending record; nothing was cleared.");
            return;
        }

        _pendingStatus = currentStatus;
        var bindingOk = outcome switch
        {
            MutationJournalCompletionOutcome.DiscardedUnreadable =>
                currentStatus == PendingMutationReadStatus.Unreadable,
            MutationJournalCompletionOutcome.VerifiedEffect or MutationJournalCompletionOutcome.VerifiedNoEffect =>
                currentStatus == PendingMutationReadStatus.Readable,
            _ => false
        };
        if (!bindingOk)
        {
            SetStatus("Error: that completion does not match the pending record's current state; nothing was cleared.");
            return;
        }

        bool cleared;
        try
        {
            cleared = _journal.TryCompleteWithOutcome(outcome);
        }
        catch
        {
            cleared = false;
        }

        _approval.Revoke();
        if (cleared)
        {
            _beforeUnknownSnapshot = null;
            _lastTargetIdentity = null;
            RefreshJournalState();
            ClearObservation();
            SetStatus(successStatus + " Observe again before any new action.");
        }
        else
        {
            SetStatus("Error: could not clear the pending record; it still blocks actions.");
        }
    }

    private async void OnReobservePendingClick(object sender, RoutedEventArgs e)
    {
        if (_pendingSummaryData is not { } pending)
            return;

        _reobservePendingButton.IsEnabled = false;
        _observeButton.IsEnabled = false;
        _reviewButton.IsEnabled = false;
        try
        {
            // Same off-thread UIA pattern as OnObserveClick; sequential
            // session use is preserved by the disabled buttons above and the
            // finally block (await completion before anything re-enables).
            var snapshot = await Task.Run(() => _session.Observer.ObserveWindowAsync(pending.WindowHandle, new ObservationBudget()).AsTask());
            string comparison;
            if (_beforeUnknownSnapshot is { } before)
            {
                var (added, removed) = CountIdentityDelta(before, snapshot);
                comparison = $"Re-observed: {snapshot.Elements.Count} elements (was {before.Elements.Count}); " +
                             $"+{added} / −{removed} by name+type+id.";
            }
            else
            {
                comparison = $"Re-observed: {snapshot.Elements.Count} elements.";
            }

            if (_lastTargetIdentity is { } target)
            {
                var present = snapshot.Elements.Any(candidate =>
                    string.Equals(candidate.Name, target.Name, StringComparison.Ordinal) &&
                    string.Equals(candidate.AutomationId, target.AutomationId, StringComparison.Ordinal));
                comparison += $" Previous target still present: {(present ? "yes" : "no")}.";
            }

            if (snapshot.Truncated)
                comparison += " Snapshot is truncated, so this comparison is incomplete.";
            comparison += " The pending record is still unresolved — attest below only from what you verified in the app.";
            SetStatus(comparison);
        }
        catch (Exception ex)
        {
            SetStatus($"Error: re-observation failed ({ex.GetType().Name}).");
        }
        finally
        {
            _reobservePendingButton.IsEnabled = true;
            _observeButton.IsEnabled = true;
            UpdateSummary();
        }
    }

    private static (int Added, int Removed) CountIdentityDelta(SemanticSnapshot before, SemanticSnapshot after)
    {
        var counts = new Dictionary<(string?, string?, string), int>();
        foreach (var element in before.Elements)
        {
            var key = (element.Name, element.AutomationId, element.ControlType);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        var added = 0;
        foreach (var element in after.Elements)
        {
            var key = (element.Name, element.AutomationId, element.ControlType);
            if (counts.TryGetValue(key, out var remaining) && remaining > 0)
                counts[key] = remaining - 1;
            else
                added++;
        }

        var removed = counts.Values.Sum();
        return (added, removed);
    }
}
