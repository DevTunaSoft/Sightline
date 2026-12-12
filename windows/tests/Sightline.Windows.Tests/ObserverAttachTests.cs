using System.Diagnostics;
using Sightline.Core;
using Sightline.Windows;
using Xunit;

namespace Sightline.Windows.Tests;

public sealed class ObserverAttachTests
{
    [Fact]
    public async Task Windowless_process_fails_fast_with_window_not_found()
    {
        // The xUnit test host normally has no main window. If a windowed
        // host runs these tests, the precondition does not hold and there
        // is nothing to prove here.
        using (var self = Process.GetProcessById(Environment.ProcessId))
        {
            if (self.MainWindowHandle != 0)
                return;
        }

        var observer = new FlaUiDesktopObserver();
        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await observer.ObserveAsync(Environment.ProcessId, new ObservationBudget()));
        stopwatch.Stop();

        Assert.Equal(SightlineErrorCode.WindowNotFound.ToString(), exception.Message);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Windowless observation took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public async Task Dead_process_fails_fast()
    {
        // Windows process ids are small multiples of four, so this id is
        // never assigned to a live process; guard anyway in case it is.
        const int deadProcessId = int.MaxValue;
        try
        {
            using var _ = Process.GetProcessById(deadProcessId);
            return;
        }
        catch (ArgumentException)
        {
        }

        var observer = new FlaUiDesktopObserver();
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await observer.ObserveAsync(deadProcessId, new ObservationBudget()));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Dead-process observation took {stopwatch.Elapsed}; expected a fast failure.");
    }

    [Fact]
    public void Attach_timeout_is_bounded_and_defaults_to_five_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), UiaRuntimeOptions.Default.EffectiveAttachTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(5),
            new UiaRuntimeOptions(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)).EffectiveAttachTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(3),
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3)).EffectiveAttachTimeout);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UiaRuntimeOptions(
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)).Validate());
    }
}
