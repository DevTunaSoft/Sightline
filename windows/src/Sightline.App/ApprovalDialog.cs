using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Sightline.Core;
using Sightline.Windows;

namespace Sightline.App;

/// <summary>
/// Owned confirmation dialog for one exact desktop action. This is the ONLY
/// place in the host that may call
/// <see cref="OneShotDesktopActionApproval.ArmAfterUserConfirmation"/>, and it
/// does so only from the Approve button handler. Initial focus is Deny,
/// Approve is never the default button, Esc means Deny, and a 120-second
/// window-scoped DispatcherTimer auto-denies on expiry.
/// </summary>
internal sealed class ApprovalDialog : Window
{
    private const int TtlSeconds = 120;

    private readonly WindowsAutomationSession _session;
    private readonly OneShotDesktopActionApproval _approval;
    private readonly IDesktopMutationJournal? _journal;
    private readonly SemanticSnapshot _snapshot;
    private readonly SemanticAction _action;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _countdown;
    private readonly TextBlock _live;
    private readonly Button _denyButton;
    private readonly Button _approveButton;

    private int _remainingSeconds = TtlSeconds;
    private bool _executing;

    public ActionReceipt? Receipt { get; private set; }
    public bool TimedOut { get; private set; }
    public bool ArmRejected { get; private set; }
    public bool BlockedByJournal { get; private set; }

    public ApprovalDialog(
        WindowsAutomationSession session,
        OneShotDesktopActionApproval approval,
        IDesktopMutationJournal? journal,
        SemanticSnapshot snapshot,
        SemanticAction action,
        string summaryText)
    {
        _session = session;
        _approval = approval;
        _journal = journal;
        _snapshot = snapshot;
        _action = action;

        Title = "Confirm Windows action";
        Width = 580;
        this.SizeToContent = System.Windows.SizeToContent.Height;
        ShowInTaskbar = false;
        Topmost = false;

        var heading = new TextBlock
        {
            Text = "Confirm this exact Windows action",
            FontSize = 18,
            FontWeight = FontWeights.Bold
        };
        AutomationProperties.SetName(heading, "Confirm this exact Windows action");

        var summary = new TextBlock
        {
            Text = summaryText,
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(summary, "Action summary");
        AutomationProperties.SetLabeledBy(summary, heading);

        _countdown = new TextBlock { Text = "2:00 remaining to approve." };
        AutomationProperties.SetAutomationId(_countdown, "Time remaining to approve");
        AutomationProperties.SetLiveSetting(_countdown, AutomationLiveSetting.Off);

        _live = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_live, "Approval announcements");
        AutomationProperties.SetLiveSetting(_live, AutomationLiveSetting.Polite);

        _denyButton = new Button
        {
            Content = "Deny",
            IsDefault = false,
            IsCancel = true,
            MinWidth = 110
        };
        AutomationProperties.SetName(_denyButton, "Deny");
        _denyButton.Click += OnDenyClick;

        _approveButton = new Button
        {
            Content = "Approve once",
            IsDefault = false,
            IsCancel = false,
            MinWidth = 130,
            IsEnabled = _journal?.HasPending != true
        };
        AutomationProperties.SetName(_approveButton, "Approve once");
        _approveButton.Click += OnApproveClick;

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(_denyButton);
        buttons.Children.Add(_approveButton);

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(heading);
        panel.Children.Add(Spacer());
        panel.Children.Add(summary);
        panel.Children.Add(Spacer());
        panel.Children.Add(_countdown);
        panel.Children.Add(_live);
        panel.Children.Add(Spacer());
        panel.Children.Add(buttons);
        Content = panel;

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, OnTimerTick, Dispatcher);

        Loaded += (_, _) =>
        {
            _denyButton.Focus();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
        Closing += (_, e) =>
        {
            // The dialog must survive until the in-flight execution settles;
            // closing mid-execute would strand the receipt and the journal.
            if (_executing)
                e.Cancel = true;
        };
        PreviewKeyDown += OnPreviewKeyDown;
        AutomationProperties.SetName(this, "Confirm Windows action");
    }

    private static FrameworkElement Spacer() => new Border { Height = 10 };

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_executing)
            return;
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            TimedOut = true;
            _timer.Stop();
            _approval.Revoke();
            _live.Text = "Approval time expired.";
            DialogResult = false;
            return;
        }

        _countdown.Text = $"{_remainingSeconds / 60}:{_remainingSeconds % 60:00} remaining to approve.";
        // Only the 30s / 10s marks are announced; the per-second countdown is not.
        if (_remainingSeconds == 30)
            _live.Text = "30 seconds remaining to approve.";
        else if (_remainingSeconds == 10)
            _live.Text = "10 seconds remaining to approve.";
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _executing)
            return;
        e.Handled = true;
        Deny();
    }

    private void OnDenyClick(object sender, RoutedEventArgs e)
    {
        if (!_executing)
            Deny();
    }

    private void Deny()
    {
        _timer.Stop();
        _approval.Revoke();
        DialogResult = false;
    }

    private async void OnApproveClick(object sender, RoutedEventArgs e)
    {
        if (_executing)
            return;
        _executing = true;
        _timer.Stop();
        _approveButton.IsEnabled = false;
        _denyButton.IsEnabled = false;

        try
        {
            // Never burn an approval on a blocked journal: the executor
            // consumes approval before its own journal check, so the host
            // must check pending state BEFORE arming.
            if (_journal?.HasPending == true)
            {
                BlockedByJournal = true;
                _approval.Revoke();
                DialogResult = false;
                return;
            }

            // The ONLY ArmAfterUserConfirmation call site in the host.
            if (!_approval.ArmAfterUserConfirmation(_snapshot, _action))
            {
                ArmRejected = true;
                _approval.Revoke();
                DialogResult = false;
                return;
            }

            _live.Text = "Approved. Executing once… This dialog cannot be cancelled until it finishes.";
            try
            {
                // Run the UIA work on a threadpool (MTA) thread: calling FlaUI
                // synchronously on this modal WPF STA thread deadlocked in
                // live acceptance (dialog open indefinitely, journal never
                // created), while the same executor from a console MTA thread
                // passes repeatedly. The HasPending check and Arm above stay
                // on the UI thread (pure managed hashing, no UIA); this await
                // resumes on the UI thread for Receipt/DialogResult updates.
                // Session use remains strictly sequential: the dialog is modal
                // and _executing blocks re-entry, so no other session
                // operation can start while execution is in flight.
                Receipt = await Task.Run(() => _session.Actions.ExecuteAsync(_snapshot, _action).AsTask());
            }
            catch (Exception ex)
            {
                // Exception text may echo provider data; surface only its type.
                Receipt = new ActionReceipt(
                    false, SightlineErrorCode.UiaUnavailable, false,
                    Detail: $"Execution failed ({ex.GetType().Name}).");
            }
            finally
            {
                _approval.Revoke();
            }

            DialogResult = true;
        }
        catch
        {
            _approval.Revoke();
            DialogResult = false;
        }
    }
}
