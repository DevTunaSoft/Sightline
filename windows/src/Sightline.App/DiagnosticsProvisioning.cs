using System.IO;
using Sightline.Core;

namespace Sightline.App;

/// <summary>
/// Outcome of trusted-host diagnostics provisioning. When
/// <see cref="Ready"/> is false the GUI host falls back to in-memory
/// diagnostics only; unlike journal provisioning failure this never disables
/// mutations or observation. <see cref="Error"/> carries only fixed text and
/// exception type names, safe for a type-only stderr note.
/// </summary>
internal sealed record DiagnosticsProvisioning(
    string? DirectoryPath,
    bool Ready,
    string? Error,
    bool UsedOverride);

/// <summary>
/// Startup provisioning for the bounded diagnostic file sink, performed only
/// by trusted host code in the App (never Core): create the fixed per-user
/// diagnostics directory, reject reparse points, and harden the directory ACL
/// to the current user only via the shared
/// <see cref="TrustedDirectoryProvisioning"/> helpers. The
/// <c>SIGHTLINE_DIAGNOSTICS_DIR</c> override is a test seam only (mirroring
/// <c>SIGHTLINE_JOURNAL_DIR</c>); it must still be absolute and provisioning
/// (create + ACL) still applies. Unlike the journal override, a pre-existing
/// non-empty diagnostics directory is NOT refused: rotated
/// <c>sightline*.jsonl</c> files from prior runs are normal append/rotate
/// content, so the directory is reused and ACL-hardened in place.
/// </summary>
internal static class DiagnosticsProvisioningService
{
    public const string OverrideVariable = "SIGHTLINE_DIAGNOSTICS_DIR";

    public static DiagnosticsProvisioning Provision()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(OverrideVariable);
        var usedOverride = !string.IsNullOrWhiteSpace(overrideDirectory);
        string diagnosticsDirectory;
        try
        {
            var localApplicationData =
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            diagnosticsDirectory = DiagnosticFilePaths.ResolveDirectory(
                usedOverride ? overrideDirectory : null,
                localApplicationData);
            if (!usedOverride &&
                !DesktopMutationJournalPaths.IsPathUnderSightlineRoot(diagnosticsDirectory, localApplicationData))
            {
                return new DiagnosticsProvisioning(
                    diagnosticsDirectory, false,
                    "resolved diagnostics path is outside the fixed Sightline root",
                    usedOverride);
            }
        }
        catch (Exception ex)
        {
            return new DiagnosticsProvisioning(
                null, false,
                $"diagnostic location unavailable ({ex.GetType().Name})",
                usedOverride);
        }

        try
        {
            // Deliberately no non-empty refusal here (contrast journal
            // override): rotated diagnostic logs from a prior run are the
            // expected content of this directory and the sink appends/rotates
            // them in place. Create-if-absent, reparse rejection, and the same
            // current-user-only ACL hardening as the journal still apply.
            Directory.CreateDirectory(diagnosticsDirectory);
            if (TrustedDirectoryProvisioning.IsReparsePoint(diagnosticsDirectory) ||
                (!usedOverride && TrustedDirectoryProvisioning.IsReparsePoint(Path.GetDirectoryName(diagnosticsDirectory) ?? string.Empty)))
            {
                return new DiagnosticsProvisioning(
                    diagnosticsDirectory, false,
                    "diagnostics directory is a reparse point",
                    usedOverride);
            }

            if (!TrustedDirectoryProvisioning.TryHardenDirectoryAcl(diagnosticsDirectory, out var aclError))
            {
                return new DiagnosticsProvisioning(
                    diagnosticsDirectory, false,
                    $"diagnostics directory ACL is not current-user-only ({aclError})",
                    usedOverride);
            }

            return new DiagnosticsProvisioning(diagnosticsDirectory, true, null, usedOverride);
        }
        catch (Exception ex)
        {
            return new DiagnosticsProvisioning(
                diagnosticsDirectory, false,
                $"diagnostics directory could not be prepared ({ex.GetType().Name})",
                usedOverride);
        }
    }
}
