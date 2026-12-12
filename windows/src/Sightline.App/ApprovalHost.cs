using System.Windows;
using Sightline.Core;
using Sightline.Windows;

namespace Sightline.App;

/// <summary>
/// Trusted GUI host entry point (no-args launch only): provisions the durable
/// journal, constructs the ONE automation session wired to the concrete
/// one-shot approval and journal primitives, and shows the operator console.
/// The executor only sees interfaces; the concrete approval instance stays
/// host-side so only the dialog's Approve handler can arm it. When journal
/// provisioning failed, the session is built without a journal so execution is
/// impossible while observation remains available.
/// </summary>
internal static class ApprovalHost
{
    public static int Run()
    {
        var provisioning = JournalProvisioningService.Provision();
        FileDesktopMutationJournal? journal = provisioning.PendingFilePath is { } path
            ? new FileDesktopMutationJournal(path)
            : null;
        var approval = new OneShotDesktopActionApproval();
        var session = new WindowsAutomationSession(
            actionApproval: approval,
            actionJournal: provisioning.Ready ? journal : null);

        try
        {
            var application = new Application();
            var window = new ApprovalWindow(session, approval, journal, provisioning);
            application.Run(window);
            return 0;
        }
        finally
        {
            approval.Revoke();
            journal?.Dispose();
            try
            {
                // No diagnostic file sink is configured by this host, so this
                // completes synchronously; the guard keeps shutdown fail-closed.
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Disposal failure must not mask the operator's exit path.
            }
        }
    }
}
