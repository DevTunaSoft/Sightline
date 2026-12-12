using System.Globalization;

namespace Sightline.Core;

/// <summary>
/// Display hygiene for untrusted observed text (UIA names, window titles,
/// operator-typed values shown back in summaries). Control characters and
/// Unicode format characters — including bidi controls such as U+202A–U+202E
/// and U+2066–U+2069, zero-width characters, and U+FEFF — are replaced with a
/// space so displayed text cannot visually reorder or spoof surrounding labels.
/// Display-only: this never mutates stored values or receipts.
/// </summary>
public static class DisplayTextSafety
{
    public static bool MustReplaceForDisplay(char value) =>
        char.IsControl(value) ||
        CharUnicodeInfo.GetUnicodeCategory(value) == UnicodeCategory.Format;

    /// <summary>Replaces unsafe characters with spaces, trims, bounds length, and marks truncation with an ellipsis.</summary>
    public static string SafeSingleLine(string? value, int maxChars = 256)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (maxChars < 1)
            maxChars = 1;

        var chars = new char[Math.Min(value.Length, maxChars)];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = MustReplaceForDisplay(value[i]) ? ' ' : value[i];
        var text = new string(chars).Trim();
        return value.Length > maxChars ? text + "…" : text;
    }
}
