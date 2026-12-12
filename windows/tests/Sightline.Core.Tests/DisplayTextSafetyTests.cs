using System.Globalization;
using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class DisplayTextSafetyTests
{
    [Theory]
    [InlineData('\n')]
    [InlineData('\r')]
    [InlineData('\t')]
    [InlineData('\0')]
    [InlineData('\u202A')] // left-to-right embedding
    [InlineData('\u202B')]
    [InlineData('\u202C')] // pop directional formatting
    [InlineData('\u202D')]
    [InlineData('\u202E')] // right-to-left override
    [InlineData('\u2066')] // left-to-right isolate
    [InlineData('\u2067')]
    [InlineData('\u2068')]
    [InlineData('\u2069')] // pop directional isolate
    [InlineData('\u200B')] // zero-width space
    [InlineData('\uFEFF')] // BOM / zero-width no-break space
    public void Unsafe_display_characters_must_be_replaced(char value)
    {
        Assert.True(DisplayTextSafety.MustReplaceForDisplay(value));
        Assert.Equal("a b", DisplayTextSafety.SafeSingleLine($"a{value}b"));
    }

    [Fact]
    public void Bidi_controls_cannot_reorder_displayed_text()
    {
        var rendered = DisplayTextSafety.SafeSingleLine("Open\u202Egnirts\u2066 file");
        Assert.Equal("Open gnirts  file", rendered);
        Assert.All(rendered, character =>
            Assert.False(
                char.IsControl(character) ||
                CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format));
    }

    [Fact]
    public void Ordinary_text_is_preserved()
    {
        Assert.Equal("café — naïve · 42", DisplayTextSafety.SafeSingleLine("café — naïve · 42"));
        Assert.False(DisplayTextSafety.MustReplaceForDisplay('é'));
        Assert.False(DisplayTextSafety.MustReplaceForDisplay('—'));
        Assert.False(DisplayTextSafety.MustReplaceForDisplay('a'));
    }

    [Fact]
    public void Truncation_still_bounds_and_marks_output()
    {
        var rendered = DisplayTextSafety.SafeSingleLine(new string('x', 300) + "\u202E", 256);
        Assert.EndsWith("…", rendered);
        Assert.True(rendered.Length <= 257);
    }

    [Fact]
    public void Null_and_empty_render_empty()
    {
        Assert.Equal(string.Empty, DisplayTextSafety.SafeSingleLine(null));
        Assert.Equal(string.Empty, DisplayTextSafety.SafeSingleLine(string.Empty));
        Assert.Equal(string.Empty, DisplayTextSafety.SafeSingleLine("\u202E\u2066"));
    }
}
