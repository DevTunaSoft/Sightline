using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Sightline.App;

/// <summary>
/// Shared trusted-host directory provisioning primitives used by both journal
/// and diagnostics provisioning: reparse-point detection and current-user-only
/// ACL hardening. Extracted verbatim from journal provisioning so neither
/// caller weakens the other's semantics; the ACL helper strips inherited ACEs
/// and grants only the current user's SID full control, then re-reads the ACL
/// and refuses anything broader or unverifiable.
/// </summary>
internal static class TrustedDirectoryProvisioning
{
    public static bool IsReparsePoint(string directory) =>
        directory.Length > 0 &&
        Directory.Exists(directory) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Strips inherited ACEs and grants only the current user's SID full control,
    /// then re-reads the ACL and refuses anything broader or unverifiable.
    /// </summary>
    public static bool TryHardenDirectoryAcl(string directory, out string error)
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
