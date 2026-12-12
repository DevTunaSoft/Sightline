using System.Text.Json;
using System.Threading;
using Sightline.App;
using Sightline.Core;
using Sightline.Windows;

/// <summary>
/// CLI-first entry point. Recognized flags (--native-host, --resource,
/// --resource-session, --resource-soak, --component-resource, --observe) run
/// headless exactly as before; WPF is touched only on the no-arguments path,
/// which launches the local operator approval console. OutputType stays Exe
/// (console subsystem) so probe output and exit codes are unchanged.
/// </summary>
internal static class Program
{
    // NOTE: [STAThread] on an async Main does not make the entry thread STA
    // (verified live: WPF threw "calling thread must be STA"). The GUI branch
    // therefore runs ApprovalHost on a dedicated STA thread spawned below.
    private static async Task<int> Main(string[] args)
    {
        // Native messaging host mode (--native-host): checked BEFORE the GUI
        // mutex/STA path below. Chrome spawns one short-lived host process per
        // connection (and kills it on disconnect), so this mode must not
        // acquire the "Sightline.App" GUI mutex: multiple concurrent hosts are
        // expected, and each owns a separate read-only automation session.
        // Trailing args are ignored (some browsers pass an origin argument).
        if (args.Length >= 1 && args[0] == "--native-host")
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

        if (args.Length != 2 || args[0] != "--observe" || !int.TryParse(args[1], out var processId))
        {
            Console.WriteLine("Sightline Windows Foundation v0");
            Console.WriteLine("Usage: Sightline.App [--native-host | --observe <process-id> | --resource | --resource-session | --resource-soak | --component-resource <diagnostics|window-discovery|process-inspection>]");
            Console.WriteLine("Run with no arguments to open the Windows approval console.");
            return 2;
        }

        try
        {
            await using var session = new WindowsAutomationSession();
            var snapshot = await session.Observer.ObserveAsync(processId, new ObservationBudget());
            Console.WriteLine($"Snapshot {snapshot.SnapshotId}: {snapshot.Elements.Count} elements; truncated={snapshot.Truncated}");
            foreach (var element in snapshot.Elements.Take(25))
                Console.WriteLine($"{element.Ref} depth={element.Depth} {element.ControlType} {element.Name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Observation failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
