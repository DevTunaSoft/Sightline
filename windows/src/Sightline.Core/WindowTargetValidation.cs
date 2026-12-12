namespace Sightline.Core;

/// <summary>
/// Pure accept/reject decision for a requested top-level window target.
/// Phase 2 supplies live Win32/UIA observations (for example after
/// acquiring a window with FromHandle) as primitives; this helper contains
/// no Win32 or P/Invoke dependency so it can be unit-tested directly.
/// </summary>
public sealed record WindowTargetDecision(
    bool Accepted,
    SightlineErrorCode? ErrorCode,
    string? Detail = null);

/// <summary>
/// Validates that Win32 and UIA observations describe the same requested
/// window before any observation or action proceeds. Selection is by
/// requested HWND, never by first window for an owner process: when one
/// process owns several windows, the UIA native handle must equal the
/// requested handle exactly.
/// Precedence: invalid handle / not a window / unavailable owner fail as
/// <see cref="SightlineErrorCode.WindowNotFound"/>; native-handle and
/// owner-process identity mismatches fail as
/// <see cref="SightlineErrorCode.StateChanged"/>.
/// </summary>
public static class WindowTargetValidator
{
    public static WindowTargetDecision Validate(
        long requestedHandle,
        bool isWindow,
        int win32OwnerPid,
        long uiaNativeHandle,
        int uiaProcessId)
    {
        if (requestedHandle <= 0)
            return Reject(SightlineErrorCode.WindowNotFound, "Requested window handle is invalid.");

        if (!isWindow)
            return Reject(SightlineErrorCode.WindowNotFound, "Requested window is not a window.");

        if (win32OwnerPid <= 0)
            return Reject(SightlineErrorCode.WindowNotFound, "Requested window owner is unavailable.");

        if (uiaNativeHandle != requestedHandle)
            return Reject(SightlineErrorCode.StateChanged, "Target window identity changed.");

        if (uiaProcessId <= 0)
            return Reject(SightlineErrorCode.StateChanged, "UIA process identity is unavailable.");

        if (uiaProcessId != win32OwnerPid)
            return Reject(SightlineErrorCode.StateChanged, "Window owner identity changed.");

        return new WindowTargetDecision(
            Accepted: true,
            ErrorCode: null,
            Detail: "Window target identity verified.");
    }

    private static WindowTargetDecision Reject(SightlineErrorCode errorCode, string detail) =>
        new(Accepted: false, ErrorCode: errorCode, Detail: detail);
}
