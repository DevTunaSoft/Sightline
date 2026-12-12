using System.IO;
using Sightline.Core;

namespace Sightline.App;

/// <summary>
/// Outcome of trusted-host journal provisioning. When <see cref="Ready"/> is
/// false, mutations stay disabled and only observation remains available.
/// </summary>
internal sealed record JournalProvisioning(
    string? PendingFilePath,
    string JournalDirectory,
    bool Ready,
    string? Error,
    bool UsedOverride);

/// <summary>
/// Startup provisioning for the durable mutation journal, performed only by
/// trusted host code in the App (never Core): create the fixed per-user journal
/// directory, reject reparse points, and harden the directory ACL to the current
/// user only. The <c>SIGHTLINE_JOURNAL_DIR</c> override is a test seam only; it
/// must still be absolute, and provisioning (create + ACL) still applies. An
/// override directory that already exists and is non-empty is refused before
/// any ACL hardening, so the test seam can never strip ACEs from whatever
/// pre-existing directory it happens to point at; the fixed default path has
/// no such check, so a pending record from a prior run still reconciles.
/// </summary>
internal static class JournalProvisioningService
{
    public const string OverrideVariable = "SIGHTLINE_JOURNAL_DIR";

    public static JournalProvisioning Provision()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(OverrideVariable);
        var usedOverride = !string.IsNullOrWhiteSpace(overrideDirectory);
        string pendingFilePath;
        string journalDirectory;
        try
        {
            var localApplicationData =
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            pendingFilePath = DesktopMutationJournalPaths.ResolvePendingFilePath(
                usedOverride ? overrideDirectory : null,
                localApplicationData);
            journalDirectory = Path.GetDirectoryName(pendingFilePath) ?? string.Empty;
            if (!usedOverride &&
                !DesktopMutationJournalPaths.IsPathUnderSightlineRoot(pendingFilePath, localApplicationData))
            {
                return new JournalProvisioning(
                    pendingFilePath, journalDirectory, false,
                    "Resolved journal path is outside the fixed Sightline root; mutations disabled, observation only.",
                    usedOverride);
            }
        }
        catch (Exception ex)
        {
            return new JournalProvisioning(
                null, string.Empty, false,
                $"Journal location unavailable ({ex.GetType().Name}); mutations disabled, observation only.",
                usedOverride);
        }

        try
        {
            // Test-seam guard, checked before creating anything and again
            // after creation (narrowing the race) but always before ACL
            // hardening touches the directory.
            if (usedOverride && DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(journalDirectory))
                return RefusedOverride(pendingFilePath, journalDirectory);
            Directory.CreateDirectory(journalDirectory);
            if (usedOverride && DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(journalDirectory))
                return RefusedOverride(pendingFilePath, journalDirectory);
            if (TrustedDirectoryProvisioning.IsReparsePoint(journalDirectory) ||
                (!usedOverride && TrustedDirectoryProvisioning.IsReparsePoint(Path.GetDirectoryName(journalDirectory) ?? string.Empty)))
            {
                return new JournalProvisioning(
                    pendingFilePath, journalDirectory, false,
                    "Journal directory is a reparse point; mutations disabled, observation only.",
                    usedOverride);
            }

            if (!TrustedDirectoryProvisioning.TryHardenDirectoryAcl(journalDirectory, out var aclError))
            {
                return new JournalProvisioning(
                    pendingFilePath, journalDirectory, false,
                    $"Journal directory ACL is not current-user-only ({aclError}); mutations disabled, observation only.",
                    usedOverride);
            }

            return new JournalProvisioning(pendingFilePath, journalDirectory, true, null, usedOverride);
        }
        catch (Exception ex)
        {
            return new JournalProvisioning(
                pendingFilePath, journalDirectory, false,
                $"Journal directory could not be prepared ({ex.GetType().Name}: {ApprovalText.SafeSingleLine(ex.Message, 160)}); mutations disabled, observation only.",
                usedOverride);
        }
    }

    private static JournalProvisioning RefusedOverride(string pendingFilePath, string journalDirectory) =>
        new(pendingFilePath, journalDirectory, false,
            "SIGHTLINE_JOURNAL_DIR override directory already exists and is not empty; refusing to provision journal ACLs on a pre-existing directory. Point the override at a new or empty directory; mutations disabled, observation only.",
            true);
}
