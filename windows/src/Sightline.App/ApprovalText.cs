namespace Sightline.App;

/// <summary>
/// Display-only text hygiene for the approval console. Observed UIA text is
/// untrusted page/application data: control characters are stripped and output
/// is single-line and bounded before it is shown. Values are never logged.
/// </summary>
internal static class ApprovalText
{
    public static string SafeSingleLine(string? value, int maxChars = 256)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (maxChars < 1)
            maxChars = 1;

        var chars = new char[Math.Min(value.Length, maxChars)];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = char.IsControl(value[i]) ? ' ' : value[i];
        var text = new string(chars).Trim();
        return value.Length > maxChars ? text + "…" : text;
    }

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
