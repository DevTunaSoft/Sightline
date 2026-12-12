using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class WindowTargetValidationTests
{
    // requestedHandle, isWindow, win32OwnerPid, uiaNativeHandle, uiaProcessId
    [Theory]
    [InlineData(0, true, 4242, 0, 4242, SightlineErrorCode.WindowNotFound, "Requested window handle is invalid.")]
    [InlineData(-1, true, 4242, -1, 4242, SightlineErrorCode.WindowNotFound, "Requested window handle is invalid.")]
    [InlineData(1002, false, 4242, 1002, 4242, SightlineErrorCode.WindowNotFound, "Requested window is not a window.")]
    [InlineData(1002, true, 0, 1002, 4242, SightlineErrorCode.WindowNotFound, "Requested window owner is unavailable.")]
    [InlineData(1002, true, 4242, 1001, 4242, SightlineErrorCode.StateChanged, "Target window identity changed.")]
    [InlineData(1002, true, 4242, 0, 4242, SightlineErrorCode.StateChanged, "Target window identity changed.")]
    [InlineData(1002, true, 4242, 1002, 0, SightlineErrorCode.StateChanged, "UIA process identity is unavailable.")]
    [InlineData(1002, true, 4242, 1002, 9999, SightlineErrorCode.StateChanged, "Window owner identity changed.")]
    public void Invalid_targets_are_rejected_with_the_matching_error_code(
        long requestedHandle,
        bool isWindow,
        int win32OwnerPid,
        long uiaNativeHandle,
        int uiaProcessId,
        SightlineErrorCode expectedErrorCode,
        string expectedDetail)
    {
        var decision = WindowTargetValidator.Validate(
            requestedHandle, isWindow, win32OwnerPid, uiaNativeHandle, uiaProcessId);

        Assert.False(decision.Accepted);
        Assert.Equal(expectedErrorCode, decision.ErrorCode);
        Assert.Equal(expectedDetail, decision.Detail);
    }

    [Fact]
    public void Matching_target_is_accepted()
    {
        var decision = WindowTargetValidator.Validate(
            requestedHandle: 1002,
            isWindow: true,
            win32OwnerPid: 4242,
            uiaNativeHandle: 1002,
            uiaProcessId: 4242);

        Assert.True(decision.Accepted);
        Assert.Null(decision.ErrorCode);
        Assert.Equal("Window target identity verified.", decision.Detail);
    }

    [Fact]
    public void Same_owner_windows_are_selected_by_hwnd_not_first_window()
    {
        // One owner process (AFH-style multi-window host) with two windows.
        var first = new DesktopWindowInfo(
            Handle: 1001, ProcessId: 4242, Title: "First document",
            IsVisible: true, IsEnabled: true, ClassName: "AFHFrame");
        var second = new DesktopWindowInfo(
            Handle: 1002, ProcessId: 4242, Title: "Second document",
            IsVisible: true, IsEnabled: true, ClassName: "AFHFrame");
        Assert.Equal(first.ProcessId, second.ProcessId);
        Assert.NotEqual(first.Handle, second.Handle);

        // Selecting the second window by HWND is accepted even though the
        // owner also has an earlier window.
        var selected = WindowTargetValidator.Validate(
            requestedHandle: second.Handle,
            isWindow: true,
            win32OwnerPid: second.ProcessId,
            uiaNativeHandle: second.Handle,
            uiaProcessId: second.ProcessId);
        Assert.True(selected.Accepted);
        Assert.Null(selected.ErrorCode);

        // If resolution silently fell back to the first window for the
        // owner pid, the UIA native handle would name the first window
        // instead of the requested one and must be rejected.
        var wrongWindow = WindowTargetValidator.Validate(
            requestedHandle: second.Handle,
            isWindow: true,
            win32OwnerPid: second.ProcessId,
            uiaNativeHandle: first.Handle,
            uiaProcessId: second.ProcessId);
        Assert.False(wrongWindow.Accepted);
        Assert.Equal(SightlineErrorCode.StateChanged, wrongWindow.ErrorCode);
    }
}
