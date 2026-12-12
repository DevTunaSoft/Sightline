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
/// This host is also the ONLY session that gets a bounded diagnostic file
/// sink (provisioned under <c>%LocalAppData%\Sightline\diagnostics</c>, or the
/// <c>SIGHTLINE_DIAGNOSTICS_DIR</c> test seam). CLI probes and the native host
/// in Program.cs intentionally stay in-memory only: they are short-lived and
/// exit immediately, where file-sink flush/rotation would race probe output
/// and CI artifacts. Diagnostics provisioning failure falls back to in-memory
/// only and never disables mutations or observation.
/// </summary>
internal static class ApprovalHost
{
    public static int Run()
    {
        var provisioning = JournalProvisioningService.Provision();
        FileDesktopMutationJournal? journal = provisioning.PendingFilePath is { } path
            ? new FileDesktopMutationJournal(path)
            : null;
        var diagnosticsProvisioning = DiagnosticsProvisioningService.Provision();
        var diagnosticFileOptions = TryCreateDiagnosticFileOptions(diagnosticsProvisioning);
        var approval = new OneShotDesktopActionApproval();
        var session = new WindowsAutomationSession(
            diagnosticFileOptions: diagnosticFileOptions,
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
                // Session disposal completes the diagnostic file sink (when
                // provisioned): its channel completes and the bounded writer
                // drains/flushes. Sink and recorder continuations are
                // ConfigureAwait(false) throughout, so this blocking wait on
                // the STA thread cannot deadlock on a captured sync context;
                // the guard keeps shutdown fail-closed if disposal faults.
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Disposal failure must not mask the operator's exit path.
            }
        }
    }

    private static DiagnosticFileOptions? TryCreateDiagnosticFileOptions(
        DiagnosticsProvisioning diagnosticsProvisioning)
    {
        if (!diagnosticsProvisioning.Ready || diagnosticsProvisioning.DirectoryPath is not { } directory)
        {
            Console.Error.WriteLine(
                $"Diagnostic file sink unavailable ({diagnosticsProvisioning.Error}); continuing with in-memory diagnostics only.");
            return null;
        }

        try
        {
            // Defaults from DiagnosticFileOptions (bounded queue, file size,
            // retention, and detail truncation); the sink itself redacts.
            var options = new DiagnosticFileOptions(directory);
            options.Validate();
            return options;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Diagnostic file sink unavailable ({ex.GetType().Name}); continuing with in-memory diagnostics only.");
            return null;
        }
    }
}
