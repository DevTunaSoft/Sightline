using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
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
/// must still be absolute, and provisioning (create + ACL) still applies.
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
            Directory.CreateDirectory(journalDirectory);
            if (IsReparsePoint(journalDirectory) ||
                (!usedOverride && IsReparsePoint(Path.GetDirectoryName(journalDirectory) ?? string.Empty)))
            {
                return new JournalProvisioning(
                    pendingFilePath, journalDirectory, false,
                    "Journal directory is a reparse point; mutations disabled, observation only.",
                    usedOverride);
            }

            if (!TryHardenDirectoryAcl(journalDirectory, out var aclError))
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

    private static bool IsReparsePoint(string directory) =>
        directory.Length > 0 &&
        Directory.Exists(directory) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Strips inherited ACEs and grants only the current user's SID full control,
    /// then re-reads the ACL and refuses anything broader or unverifiable.
    /// </summary>
    private static bool TryHardenDirectoryAcl(string directory, out string error)
    {
        error = string.Empty;
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is null)
            {
                error = "current user SID unavailable";
                return false;
            }

            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);

            var verify = new DirectoryInfo(directory).GetAccessControl();
            if (!verify.AreAccessRulesProtected)
            {
                error = "inherited ACEs remain";
                return false;
            }

            var rules = verify.GetAccessRules(
                includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            if (rules.Count == 0)
            {
                error = "no ACEs after hardening";
                return false;
            }

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.IdentityReference is not SecurityIdentifier sid)
                {
                    error = "unverifiable ACE identity";
                    return false;
                }

                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    error = "deny ACE present";
                    return false;
                }

                if (!sid.Equals(currentUser))
                {
                    error = "non-owner ACE remains";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            return false;
        }
    }
}
