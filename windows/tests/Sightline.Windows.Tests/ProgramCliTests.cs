using Sightline.Core;
using Xunit;

namespace Sightline.Windows.Tests;

/// <summary>
/// Pins the pure CLI helpers for "--windows" and "--observe-window &lt;hwnd&gt;"
/// (<see cref="Program.IsWindowsDumpMode"/>,
/// <see cref="Program.TryParseObserveWindowHwnd"/>), the sanitized dump-line
/// formatter, and native-host precedence: Main checks
/// <see cref="Program.IsNativeHostMode"/> FIRST, so a browser-origin argv
/// shape with redirected stdin stays native-host even when a later token
/// looks like a probe flag, while a probe flag in first position never
/// enters host mode (redirected or not).
/// </summary>
public sealed class ProgramCliTests
{
    private static string[] Split(string joinedArgs) =>
        joinedArgs.Length == 0 ? [] : joinedArgs.Split(' ');

    // ---- IsWindowsDumpMode: exact form only ----

    [Theory]
    [InlineData("--windows", true)]
    [InlineData("--windows extra", false)]
    [InlineData("--window", false)]
    [InlineData("--Windows", false)]
    [InlineData("--observe-window 123", false)]
    [InlineData("--observe 42", false)]
    [InlineData("", false)]
    public void IsWindowsDumpMode_Table(string joinedArgs, bool expected)
    {
        Assert.Equal(expected, Program.IsWindowsDumpMode(Split(joinedArgs)));
    }

    [Fact]
    public void IsWindowsDumpMode_NullArgsIsFalse()
    {
        Assert.False(Program.IsWindowsDumpMode(null));
    }

    // ---- TryParseObserveWindowHwnd ----

    [Theory]
    [InlineData("--observe-window 123", true, 123)]
    [InlineData("--observe-window 1", true, 1)]
    [InlineData("--observe-window 00123", true, 123)]
    [InlineData("--observe-window 9223372036854775807", true, long.MaxValue)]
    [InlineData("--observe-window", false, 0)]
    [InlineData("--observe-window 123 extra", false, 0)]
    [InlineData("--observe-window 0", false, 0)]
    [InlineData("--observe-window -1", false, 0)]
    [InlineData("--observe-window -9223372036854775807", false, 0)]
    [InlineData("--observe-window abc", false, 0)]
    [InlineData("--observe-window 12.3", false, 0)]
    [InlineData("--observe-window 9223372036854775808", false, 0)]
    [InlineData("--observe-window +123", false, 0)]
    [InlineData("--observe 123", false, 0)]
    [InlineData("--window 123", false, 0)]
    [InlineData("--windows", false, 0)]
    [InlineData("", false, 0)]
    public void TryParseObserveWindowHwnd_Table(string joinedArgs, bool expected, long expectedHandle)
    {
        var ok = Program.TryParseObserveWindowHwnd(Split(joinedArgs), out var handle);
        Assert.Equal(expected, ok);
        Assert.Equal(expectedHandle, handle);
    }

    [Fact]
    public void TryParseObserveWindowHwnd_NullArgsIsFalse()
    {
        Assert.False(Program.TryParseObserveWindowHwnd(null, out var handle));
        Assert.Equal(0, handle);
    }

    [Fact]
    public void TryParseObserveWindowHwnd_RejectsWhitespacePaddedValue()
    {
        Assert.False(Program.TryParseObserveWindowHwnd(["--observe-window", " 123"], out _));
        Assert.False(Program.TryParseObserveWindowHwnd(["--observe-window", "123 "], out _));
        Assert.False(Program.TryParseObserveWindowHwnd(["--observe-window", ""], out _));
    }

    // ---- Native-host precedence (IsNativeHostMode is checked first in Main) ----

    [Theory]
    // New probe flags in first position never enter host mode, redirected or not.
    [InlineData("--windows", true, false)]
    [InlineData("--windows", false, false)]
    [InlineData("--observe-window 123", true, false)]
    [InlineData("--observe-window 123", false, false)]
    [InlineData("--observe-window", true, false)]
    // Browser-origin argv shape stays native-host even if a later token
    // looks like a new probe flag (Main checks IsNativeHostMode first).
    [InlineData("chrome-extension://nnope/ --windows", true, true)]
    [InlineData("chrome-extension://nnope/ --observe-window 123", true, true)]
    [InlineData("chrome-extension://nnope/ --windows", false, false)]
    public void IsNativeHostMode_NewFlagsTable(string joinedArgs, bool inputRedirected, bool expected)
    {
        Assert.Equal(expected, Program.IsNativeHostMode(Split(joinedArgs), inputRedirected));
    }

    // ---- FormatWindowDiscoveryLine ----

    [Fact]
    public void FormatWindowDiscoveryLine_ShowsDiscoveryFieldsOnlyAndSanitizes()
    {
        var window = new DesktopWindowInfo(
            Handle: 123,
            ProcessId: 456,
            Title: "Calculator\nFrame\tX",
            IsVisible: true,
            IsEnabled: true,
            ClassName: "CalcFrame");

        var line = Program.FormatWindowDiscoveryLine(window);

        Assert.Equal("HWND=123 PID=456 Class=CalcFrame Title=Calculator Frame X", line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\t', line);
    }

    [Fact]
    public void FormatWindowDiscoveryLine_CapsTitleAndClassLengths()
    {
        var window = new DesktopWindowInfo(
            Handle: 7,
            ProcessId: 8,
            Title: new string('t', 300),
            IsVisible: true,
            IsEnabled: true,
            ClassName: new string('c', 300));

        var line = Program.FormatWindowDiscoveryLine(window);

        // Class capped at 128 (+ ellipsis) and title at 256 (+ ellipsis).
        Assert.Contains("Class=" + new string('c', 128) + "…", line);
        Assert.EndsWith(new string('t', 256) + "…", line);
    }
}
