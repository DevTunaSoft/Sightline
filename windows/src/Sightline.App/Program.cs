using System.Globalization;
using System.Text.Json;
using System.Threading;
using Sightline.App;
using Sightline.Core;
using Sightline.Windows;

/// <summary>
/// CLI-first entry point. Recognized flags (--native-host, --resource,
/// --resource-session, --resource-soak, --component-resource, --observe,
/// --windows, --observe-window) run
/// headless exactly as before; WPF is touched only on the no-arguments,
/// non-redirected-stdin path, which launches the local operator approval
/// console. OutputType stays Exe (console subsystem) so probe output and
/// exit codes are unchanged.
/// Every session constructed on a CLI probe or native-host path below
/// intentionally passes NO DiagnosticFileOptions (in-memory diagnostics
/// only): those processes are short-lived, and a file sink's flush/rotation
/// would race probe output and CI artifacts. The bounded diagnostic file
/// sink is wired only in the production GUI host (ApprovalHost).
/// </summary>
internal static class Program
{
    /// <summary>
    /// Pure native-host launch detection (pinned semantics, unit-tested):
    ///   explicit "--native-host" as the FIRST argument -> host mode
    ///     (trailing arguments ignored; the flag is NOT recognized in any
    ///     other position and does not need redirected stdin);
    ///   otherwise host mode requires redirected stdin AND one of:
    ///     no arguments at all, or a first argument that is a browser
    ///     extension origin ("chrome-extension://...").
    /// Everything else is not host mode: no-args with a terminal console
    /// launches the GUI, and every CLI probe flag (--resource,
    /// --resource-session, --resource-soak, --component-resource,
    /// --observe, --windows, --observe-window, or any other "--..."
    /// argument) never enters host mode,
    /// redirected or not -- probes must never be swallowed by the host.
    /// Precedence: Main checks IsNativeHostMode FIRST, before any probe
    /// dispatch, so a browser-origin argv shape (redirected stdin, first
    /// arg "chrome-extension://...") stays native-host mode even if a later
    /// token looks like a probe flag (e.g. "--windows"); a probe flag in
    /// first position is never a browser origin and never enters host mode.
    /// </summary>
    internal static bool IsNativeHostMode(string[]? args, bool inputRedirected)
    {
        if (args is { Length: > 0 } && args[0] == "--native-host")
            return true;
        if (!inputRedirected)
            return false;
        if (args is null || args.Length == 0)
            return true;
        return args[0] is not null
            && args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pure recognition for the exact "--windows" discovery dump form:
    /// a single argument, ordinal/case-sensitive. Any extra argument is not
    /// this mode and falls through to usage (exit 2) in Main.
    /// </summary>
    internal static bool IsWindowsDumpMode(string[]? args) =>
        args is { Length: 1 } && args[0] == "--windows";

    /// <summary>
    /// Pure recognition/parsing for the exact "--observe-window &lt;hwnd&gt;"
    /// form: exactly two arguments, the flag first, and a decimal long
    /// greater than zero (invariant culture, no sign/whitespace -- negative,
    /// zero, non-numeric, overflowing, missing, or extra arguments are
    /// rejected and fall through to usage exit 2 in Main).
    /// </summary>
    internal static bool TryParseObserveWindowHwnd(string[]? args, out long windowHandle)
    {
        windowHandle = 0;
        if (args is not { Length: 2 } || args[0] != "--observe-window")
            return false;
        if (!long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed <= 0)
            return false;
        windowHandle = parsed;
        return true;
    }

    /// <summary>
    /// One sanitized discovery-dump line. Title/class are observed-window
    /// data, so they pass through the same single-line display hygiene as
    /// the approval console before printing; only discovery fields are shown.
    /// </summary>
    internal static string FormatWindowDiscoveryLine(DesktopWindowInfo window) =>
        $"HWND={window.Handle} PID={window.ProcessId} Class={ApprovalText.SafeSingleLine(window.ClassName, 128)} Title={ApprovalText.SafeSingleLine(window.Title, 256)}";

    /// <summary>Shared snapshot printing for --observe and --observe-window.</summary>
    private static void PrintSnapshot(SemanticSnapshot snapshot)
    {
        Console.WriteLine($"Snapshot {snapshot.SnapshotId}: {snapshot.Elements.Count} elements; truncated={snapshot.Truncated}");
        foreach (var element in snapshot.Elements.Take(25))
            Console.WriteLine($"{element.Ref} depth={element.Depth} {element.ControlType} {element.Name}");
    }

    // NOTE: [STAThread] on an async Main does not make the entry thread STA
    // (verified live: WPF threw "calling thread must be STA"). The GUI branch
    // therefore runs ApprovalHost on a dedicated STA thread spawned below.
    private static async Task<int> Main(string[] args)
    {
        // Native messaging host mode: checked BEFORE the GUI mutex/STA path
        // below. Chrome spawns one short-lived host process per connection
        // (and kills it on disconnect), so this mode must not acquire the
        // "Sightline.App" GUI mutex: multiple concurrent hosts are expected,
        // and each owns a separate read-only automation session.
        //
        // Live-verified browser launch (Chrome 159 + Edge 158): the browser
        // starts the exe with NO --native-host flag -- argv is the calling
        // extension origin plus "--parent-window=<hwnd>", and stdin/stdout
        // are pipes. A terminal GUI launch has a console stdin (not
        // redirected) and no arguments. IsNativeHostMode pins exactly this
        // distinction (explicit first-arg flag, or redirected stdin with no
        // args / a browser origin arg); see the helper for the full table.
        // Edge case: launching the GUI with piped stdin (e.g. in a script)
        // enters host mode and exits on stdin EOF -- acceptable, because a
        // redirected stdin can never drive the interactive GUI anyway.
        if (IsNativeHostMode(args, Console.IsInputRedirected))
            return await NativeHost.RunAsync();

        if (args.Length == 0)
        {
            // GUI single-instance guard (no-args path only; every CLI flag
            // path below must stay mutex-free so headless probes never block
            // on a running GUI). The named mutex "Sightline.App" is acquired
            // on this entry thread and held for the whole GUI lifetime: the
            // STA thread spawned below runs ApprovalHost.Run(), this thread
            // joins it, and only then releases the mutex. Acquire/release
            // therefore stay on the same thread, as Mutex requires. The name
            // is session-local (no Global\ prefix) and matches AppMutex in
            // windows/installer/Sightline.iss, which uses it only to close a
            // running GUI gracefully during install/upgrade.
            // Semantics: a second GUI launch exits 0 immediately with
            // "already running" on stderr; it does not open a second window,
            // provision the journal, or disturb the running instance.
            using var guiMutex = new Mutex(
                initiallyOwned: false, name: "Sightline.App", out _);
            bool acquired;
            try
            {
                acquired = guiMutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // A previous GUI instance died holding the mutex; ownership
                // was still granted to us, so this launch may proceed.
                acquired = true;
            }
            if (!acquired)
            {
                Console.Error.WriteLine("Sightline is already running.");
                return 0;
            }

            try
            {
                var exitCode = 0;
                Exception? failure = null;
                var guiThread = new Thread(() =>
                {
                    try { exitCode = ApprovalHost.Run(); }
                    catch (Exception ex) { failure = ex; }
                })
                { IsBackground = false, Name = "SightlineGuiSta" };
                guiThread.SetApartmentState(ApartmentState.STA);
                guiThread.Start();
                guiThread.Join();
                if (failure is not null)
                {
                    // Exception messages/stack traces may echo observed UI text;
                    // report only the failure type to stderr.
                    Console.Error.WriteLine($"GUI failed to start ({failure.GetType().Name}).");
                    return 1;
                }
                return exitCode;
            }
            finally
            {
                guiMutex.ReleaseMutex();
            }
        }

        if (args.Length == 2 && args[0] == "--component-resource")
            return await ComponentResourceProbe.RunAsync(args[1]);

        if (args.Length == 1 && args[0] == "--resource")
        {
            Console.WriteLine(JsonSerializer.Serialize(ProcessResourceSampler.CaptureCurrent()));
            return 0;
        }

        if (args.Length == 1 && args[0] == "--resource-soak")
        {
            const int warmupCycles = 100;
            const int measuredCycles = 1000;
            const int sampleEvery = 100;

            static async ValueTask CycleAsync()
            {
                await using var session = new WindowsAutomationSession();
            }

            for (var i = 0; i < warmupCycles; i++)
                await CycleAsync();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var start = ProcessResourceSampler.CaptureCurrent();
            var samples = new List<object>(measuredCycles / sampleEvery);
            long peakWorkingSet = start.WorkingSetBytes;
            long peakPrivateMemory = start.PrivateMemoryBytes;
            var peakHandles = start.HandleCount;
            var peakThreads = start.ThreadCount;

            for (var i = 1; i <= measuredCycles; i++)
            {
                await CycleAsync();

                if (i % sampleEvery != 0)
                    continue;

                var sample = ProcessResourceSampler.CaptureCurrent();
                peakWorkingSet = Math.Max(peakWorkingSet, sample.WorkingSetBytes);
                peakPrivateMemory = Math.Max(peakPrivateMemory, sample.PrivateMemoryBytes);
                peakHandles = Math.Max(peakHandles, sample.HandleCount);
                peakThreads = Math.Max(peakThreads, sample.ThreadCount);
                samples.Add(new { Cycle = i, Sample = sample });
            }

            var beforeFinalGc = ProcessResourceSampler.CaptureCurrent();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var end = ProcessResourceSampler.CaptureCurrent();

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                WarmupCycles = warmupCycles,
                MeasuredCycles = measuredCycles,
                SampleEvery = sampleEvery,
                Start = start,
                BeforeFinalGc = beforeFinalGc,
                End = end,
                Peak = new
                {
                    WorkingSetBytes = peakWorkingSet,
                    PrivateMemoryBytes = peakPrivateMemory,
                    HandleCount = peakHandles,
                    ThreadCount = peakThreads
                },
                RetainedDelta = new
                {
                    WorkingSetBytes = end.WorkingSetBytes - start.WorkingSetBytes,
                    PrivateMemoryBytes = end.PrivateMemoryBytes - start.PrivateMemoryBytes,
                    HandleCount = end.HandleCount - start.HandleCount,
                    ThreadCount = end.ThreadCount - start.ThreadCount
                },
                Samples = samples
            }));
            return 0;
        }

        if (args.Length == 1 && args[0] == "--resource-session")
        {
            var before = ProcessResourceSampler.CaptureCurrent();
            await using var idleSession = new WindowsAutomationSession();
            var withSession = ProcessResourceSampler.CaptureCurrent();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Before = before,
                WithSession = withSession,
                Delta = new
                {
                    WorkingSetBytes = withSession.WorkingSetBytes - before.WorkingSetBytes,
                    PrivateMemoryBytes = withSession.PrivateMemoryBytes - before.PrivateMemoryBytes,
                    HandleCount = withSession.HandleCount - before.HandleCount,
                    ThreadCount = withSession.ThreadCount - before.ThreadCount
                }
            }));
            return 0;
        }

        if (IsWindowsDumpMode(args))
        {
            try
            {
                // Default options: bounded by WindowDiscoveryOptions defaults
                // (MaxWindows=128, MaxTitleChars=256), so this stays fast even
                // with many windows. Discovery fields only -- no window internals.
                var windows = Win32WindowDiscovery.Instance.Discover();
                Console.WriteLine($"Windows: {windows.Count}");
                foreach (var window in windows)
                    Console.WriteLine(FormatWindowDiscoveryLine(window));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Window discovery failed: {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        if (TryParseObserveWindowHwnd(args, out var windowHandle))
        {
            try
            {
                await using var session = new WindowsAutomationSession();
                var snapshot = await session.Observer.ObserveWindowAsync(windowHandle, new ObservationBudget());
                PrintSnapshot(snapshot);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Observation failed: {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        if (args.Length != 2 || args[0] != "--observe" || !int.TryParse(args[1], out var processId))
        {
            Console.WriteLine("Sightline Windows Foundation v0");
            Console.WriteLine("Usage: Sightline.App [--native-host | --observe <process-id> | --observe-window <hwnd> | --windows | --resource | --resource-session | --resource-soak | --component-resource <diagnostics|window-discovery|process-inspection>]");
            Console.WriteLine("Run with no arguments to open the Windows approval console.");
            return 2;
        }

        try
        {
            await using var session = new WindowsAutomationSession();
            var snapshot = await session.Observer.ObserveAsync(processId, new ObservationBudget());
            PrintSnapshot(snapshot);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Observation failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
