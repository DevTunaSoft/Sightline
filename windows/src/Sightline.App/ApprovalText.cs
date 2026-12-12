using Sightline.Core;

namespace Sightline.App;

/// <summary>
/// Display-only text hygiene for the approval console. Observed UIA text is
/// untrusted page/application data: control characters and Unicode format
/// characters (including bidi controls) are stripped via
/// <see cref="DisplayTextSafety"/> and output is single-line and bounded
/// before it is shown. Values are never logged.
/// </summary>
internal static class ApprovalText
{
    public static string SafeSingleLine(string? value, int maxChars = 256) =>
        DisplayTextSafety.SafeSingleLine(value, maxChars);

    /// <summary>
    /// Summary display for a proposed SetValue payload: at most 256 sanitized
    /// characters plus the total length. Display-only; never persisted.
    /// </summary>
    public static string SafeValuePreview(string? value)
    {
        if (value is null)
            return "(no value)";
        return value.Length <= 256
            ? SafeSingleLine(value, 256)
            : SafeSingleLine(value, 256) + $" (length {value.Length})";
    }

    public static string SnapshotSuffix(string? snapshotId)
    {
        if (string.IsNullOrEmpty(snapshotId))
            return "(none)";
        return snapshotId.Length <= 8 ? snapshotId : snapshotId[^8..];
    }
}
