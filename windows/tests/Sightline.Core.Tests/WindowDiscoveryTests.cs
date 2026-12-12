using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class WindowDiscoveryTests
{
    [Fact]
    public void Process_filter_defaults_to_null_and_validates()
    {
        var options = new WindowDiscoveryOptions();

        Assert.Null(options.ProcessId);
        options.Validate();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4242)]
    [InlineData(int.MaxValue)]
    public void Positive_process_filters_validate(int processId)
    {
        new WindowDiscoveryOptions(ProcessId: processId).Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Non_positive_process_filters_are_rejected(int processId)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WindowDiscoveryOptions(ProcessId: processId).Validate());

        Assert.Equal(nameof(WindowDiscoveryOptions.ProcessId), error.ParamName);
    }

    [Fact]
    public void Includes_process_honors_null_and_specific_filters()
    {
        var unfiltered = new WindowDiscoveryOptions();
        Assert.True(unfiltered.IncludesProcess(4242));
        Assert.True(unfiltered.IncludesProcess(9999));

        var filtered = new WindowDiscoveryOptions(ProcessId: 4242);
        Assert.True(filtered.IncludesProcess(4242));
        Assert.False(filtered.IncludesProcess(9999));
        Assert.False(filtered.IncludesProcess(0));
    }

    [Fact]
    public void Desktop_window_info_class_name_defaults_to_empty()
    {
        // Existing five-argument constructions remain source-compatible.
        var window = new DesktopWindowInfo(
            Handle: 1002, ProcessId: 4242, Title: "Document",
            IsVisible: true, IsEnabled: true);

        Assert.Equal("", window.ClassName);
    }
}
