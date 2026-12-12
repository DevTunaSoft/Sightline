using Xunit;

namespace Sightline.Windows.Tests;

/// <summary>
/// Pins <see cref="Program.IsNativeHostMode"/> launch-detection semantics.
/// The orchestrator table: explicit flag (first arg only), no-args +
/// redirected stdin (browser launch), no-args + terminal stdin (GUI), and
/// every CLI probe flag must never enter host mode. The browser-origin rows
/// pin the live-captured Chrome 159 / Edge 158 argv shape
/// ("chrome-extension://&lt;id&gt;/" + "--parent-window=&lt;hwnd&gt;", piped stdin).
/// </summary>
public sealed class ProgramModeTests
{
    private static bool Invoke(string joinedArgs, bool inputRedirected)
    {
        string[] args = joinedArgs.Length == 0 ? [] : joinedArgs.Split(' ');
        return Program.IsNativeHostMode(args, inputRedirected);
    }

    [Theory]
    // Explicit flag: recognized as the first argument only, stdin shape irrelevant.
    [InlineData("--native-host", false, true)]
    [InlineData("--native-host", true, true)]
    [InlineData("--native-host chrome-extension://abc/", false, true)]
    [InlineData("--native-host anything-else", true, true)]
    // Flag NOT in first position is not the explicit flag.
    [InlineData("anything-else --native-host", true, false)]
    [InlineData("--parent-window=123 --native-host", true, false)]
    // No arguments: redirected stdin = browser-style launch; terminal = GUI.
    [InlineData("", true, true)]
    [InlineData("", false, false)]
    // Browser launch shape (live-captured): origin arg (+ trailing
    // --parent-window) with piped stdin.
    [InlineData("chrome-extension://nnope/", true, true)]
    [InlineData("chrome-extension://nnope/ --parent-window=2622922", true, true)]
    [InlineData("chrome-extension://nnope/ --parent-window=2622922", false, false)]
    // CLI probes never enter host mode, redirected or not.
    [InlineData("--resource", true, false)]
    [InlineData("--resource", false, false)]
    [InlineData("--resource-session", true, false)]
    [InlineData("--resource-soak", true, false)]
    [InlineData("--component-resource diagnostics", true, false)]
    [InlineData("--observe 42", true, false)]
    [InlineData("--bogus", true, false)]
    // Origin-shaped arg in a non-first position does not count.
    [InlineData("--resource chrome-extension://nnope/", true, false)]
    public void IsNativeHostMode_Table(string joinedArgs, bool inputRedirected, bool expected)
    {
        Assert.Equal(expected, Invoke(joinedArgs, inputRedirected));
    }

    [Fact]
    public void IsNativeHostMode_NullArgsBehavesLikeNoArgs()
    {
        Assert.True(Program.IsNativeHostMode(null, inputRedirected: true));
        Assert.False(Program.IsNativeHostMode(null, inputRedirected: false));
    }
}
