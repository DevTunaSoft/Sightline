using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Sightline.Core;

namespace Sightline.Windows;

public sealed class Win32WindowDiscovery : IDesktopWindowDiscovery
{
    private const int MaxClassNameChars = 256;

    public static Win32WindowDiscovery Instance { get; } = new();
    public IReadOnlyList<DesktopWindowInfo> Discover(WindowDiscoveryOptions? options = null)
    {
        var effective = options ?? new WindowDiscoveryOptions();
        effective.Validate();

        var results = new List<DesktopWindowInfo>(Math.Min(effective.MaxWindows, 64));
        var titleBuffer = new StringBuilder(effective.MaxTitleChars + 1);
        var classBuffer = new StringBuilder(MaxClassNameChars + 1);
        var stoppedByLimit = false;

        bool Callback(nint handle, nint lParam)
        {
            if (effective.VisibleOnly && !IsWindowVisible(handle))
                return true;

            GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId > int.MaxValue)
                return true;

            var processIdValue = checked((int)processId);

            // Skip non-matching owners before allocating/copying any title
            // or class-name strings for windows the caller cannot select.
            if (!effective.IncludesProcess(processIdValue))
                return true;

            titleBuffer.Clear();
            _ = GetWindowTextW(handle, titleBuffer, titleBuffer.Capacity);
            var title = titleBuffer.ToString();

            if (!effective.IncludeUntitled && title.Length == 0)
                return true;

            classBuffer.Clear();
            _ = GetClassNameW(handle, classBuffer, classBuffer.Capacity);
            var className = classBuffer.ToString();

            results.Add(new DesktopWindowInfo(
                Handle: handle.ToInt64(),
                ProcessId: processIdValue,
                Title: title,
                IsVisible: IsWindowVisible(handle),
                IsEnabled: IsWindowEnabled(handle),
                ClassName: className));

            if (results.Count < effective.MaxWindows)
                return true;

            stoppedByLimit = true;
            return false;
        }

        EnumWindowsProc callback = Callback;
        var completed = EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);

        if (!completed && !stoppedByLimit)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        return results;
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    // Bounded by the caller (capacity MaxClassNameChars + 1, including the
    // null terminator). Failure returns 0 and leaves the buffer empty,
    // yielding an empty class name rather than throwing.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);
}
