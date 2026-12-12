using System.Runtime.InteropServices;

namespace Sightline.Windows;

/// <summary>
/// Validator inputs probed from Win32 for one requested HWND. Failures are
/// reported as inputs (<see cref="IsWindow"/> false / owner 0) for
/// <see cref="Sightline.Core.WindowTargetValidator"/> to reject, never as
/// exceptions crossing this boundary.
/// </summary>
internal readonly record struct WindowTargetProbe(bool IsWindow, int OwnerProcessId);

/// <summary>
/// Bounded Win32 probe for a single window handle, following the interop
/// patterns in <see cref="Win32WindowDiscovery"/>. No P/Invoke failure —
/// invalid handles, non-windows, unavailable owners, or a failing native
/// call — throws out of <see cref="Probe"/>; callers map the returned
/// inputs through the validator instead.
/// </summary>
internal static class Win32WindowTarget
{
    public static WindowTargetProbe Probe(long windowHandle)
    {
        if (windowHandle <= 0)
            return new WindowTargetProbe(IsWindow: false, OwnerProcessId: 0);

        try
        {
            var handle = (nint)windowHandle;
            if (!IsWindow(handle))
                return new WindowTargetProbe(IsWindow: false, OwnerProcessId: 0);

            _ = GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId > int.MaxValue)
                return new WindowTargetProbe(IsWindow: true, OwnerProcessId: 0);

            return new WindowTargetProbe(IsWindow: true, OwnerProcessId: (int)processId);
        }
        catch
        {
            return new WindowTargetProbe(IsWindow: false, OwnerProcessId: 0);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
