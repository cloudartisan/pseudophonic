using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.Integration;

internal static class DeviceChecks
{
    private static string[] Positions => TestConfig.Positions;

    /// <summary>Check 9a: an output device disappears mid-session and comes back.</summary>
    public static void DeviceLoss(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        List<string> instances = Pnp.ScreamInstanceIds();
        if (instances.Count < TestConfig.Outputs)
        {
            c.Fail("Scream device nodes", $"found {instances.Count}: {string.Join(", ", instances)}");
            return;
        }
        string victim = instances[^1];
        OutputSpec[] specs = SessionChecks.BuildOutputs(d);

        ConcurrentQueue<DeviceChangedEventArgs> events = new();
        using WasapiDeviceCatalogue catalogue = new();
        catalogue.DevicesChanged += (_, e) =>
        {
            events.Enqueue(e);
            c.Log($"  device event: {e.Kind} {e.DeviceId}");
        };

        List<LoopbackRecorder> recorders = new();
        bool disabled = false;
        Func<(bool Ok, string Output)> restore = () => Pnp.Enable(victim);
        try
        {
            for (int i = 0; i < specs.Length; i++)
            {
                recorders.Add(LoopbackRecorder.Start(specs[i].Id, Positions[i]));
            }
            using SessionRun run = new(c, d.Cable.Id, specs, new EngineOptions());
            if (!run.StartAndWait(""))
            {
                return;
            }
            Thread.Sleep(2000);

            // Two ways of taking a device away. Disabling the device node is the closest to a monitor
            // being unplugged, but Windows Server refuses it while the device is playing. Disabling the
            // endpoint (what the Sound control panel does) invalidates the streams in the same way.
            c.Log($"  disabling {victim}");
            long disableAt = Clock.NowHns();
            (bool ok, string output) = Pnp.Disable(victim);
            string how = "device node disabled with Disable-PnpDevice";
            if (!ok)
            {
                c.Log($"  the device node could not be disabled: {output}");
                string endpoint = specs[^1].Id;
                disableAt = Clock.NowHns();
                (ok, string endpointOutput) = PolicyConfig.SetEndpointEnabled(endpoint, false);
                if (!ok)
                {
                    c.Skip("device loss", $"no way of taking a device away worked on this runner. Device node: {output}. Endpoint: {endpointOutput}");
                    return;
                }
                how = "endpoint disabled with IPolicyConfig.SetEndpointVisibility (the device node could not be disabled while in use)";
                restore = () => PolicyConfig.SetEndpointEnabled(endpoint, true);
            }
            disabled = true;
            c.Info("how the device was taken away", how);

            bool lost = c.WaitUntil(() => run.Session.GetDiagnostics().Outputs.Count(o => o.State == OutputState.WaitingForDevice) == 1, 20_000);
            SessionDiagnostics afterLoss = run.Session.GetDiagnostics();
            int lostIndex = afterLoss.Outputs.ToList().FindIndex(o => o.State == OutputState.WaitingForDevice);
            c.Require("the lost output goes to WaitingForDevice", lost,
                $"{States(afterLoss)}; {Fmt.N(Clock.Ms(Clock.NowHns() - disableAt), "F0")} ms after the disable command started{(lostIndex >= 0 ? "; its error: " + afterLoss.Outputs[lostIndex].LastError : "")}");
            if (!lost || lostIndex < 0)
            {
                return;
            }

            Thread.Sleep(3000);
            SessionDiagnostics later = run.Session.GetDiagnostics();
            long tone = Clock.NowHns();
            TestTonePlayer.Play(d.Cable.Id, new TestSignal { FrequencyHz = 500, DurationMs = 500, LevelDb = -12 });
            Thread.Sleep(350);
            long toneEnd = Clock.NowHns();
            List<string> survivors = new();
            bool othersFine = later.State == SessionState.Running && later.SourceRestarts == 0;
            for (int i = 0; i < specs.Length; i++)
            {
                if (i == lostIndex)
                {
                    continue;
                }
                long written = later.Outputs[i].FramesWritten - afterLoss.Outputs[i].FramesWritten;
                double level = recorders[i].TotalDb(tone, toneEnd);
                bool fine = later.Outputs[i].State == OutputState.Running && later.Outputs[i].StreamRestarts == 0 && written > later.Outputs[i].SampleRate * 2 && level > -60;
                othersFine &= fine;
                survivors.Add($"{Positions[i]}: {later.Outputs[i].State}, {written} frames written in 3 s, tone level {Fmt.Db(level)}, restarts {later.Outputs[i].StreamRestarts}");
            }
            c.Require("the session keeps playing on the other outputs", othersFine,
                $"session {later.State}, source restarts {later.SourceRestarts}; {string.Join("; ", survivors)}");

            c.Log($"  enabling {victim}");
            long enableAt = Clock.NowHns();
            (bool enabled, string enableOutput) = restore();
            disabled = !enabled;
            if (!enabled)
            {
                c.Fail("the lost output recovers", $"the device could not be enabled again: {enableOutput}");
                return;
            }
            bool recovered = c.WaitUntil(() => run.Session.GetDiagnostics().Outputs.All(o => o.State == OutputState.Running), 40_000);
            SessionDiagnostics afterRecovery = run.Session.GetDiagnostics();
            c.Require("the lost output recovers", recovered,
                $"{States(afterRecovery)}; {Fmt.N(Clock.Ms(Clock.NowHns() - enableAt), "F0")} ms after the enable command started; stream restarts {string.Join("/", afterRecovery.Outputs.Select(o => o.StreamRestarts))}");
            if (recovered)
            {
                Thread.Sleep(2500);
                using LoopbackRecorder fresh = LoopbackRecorder.Start(specs[lostIndex].Id, Positions[lostIndex] + "-recovered");
                Thread.Sleep(500);
                long from = Clock.NowHns();
                TestTonePlayer.Play(d.Cable.Id, new TestSignal { FrequencyHz = 500, DurationMs = 500, LevelDb = -12 });
                Thread.Sleep(350);
                long to = Clock.NowHns();
                double[] levels = new double[specs.Length];
                for (int i = 0; i < specs.Length; i++)
                {
                    levels[i] = (i == lostIndex ? fresh : recorders[i]).TotalDb(from, to);
                }
                SessionDiagnostics final = run.Session.GetDiagnostics();
                c.Require("audio reaches every output after recovery", levels.All(l => l > -60) && final.State == SessionState.Running,
                    $"tone level {TestConfig.Label} {string.Join(" / ", levels.Select(Fmt.Db))}; session {final.State}, source restarts {final.SourceRestarts}");
            }

            string lostId = specs[lostIndex].Id;
            int forLost = events.Count(e => string.Equals(e.DeviceId, lostId, StringComparison.OrdinalIgnoreCase));
            c.Soft("the catalogue reports the changes", forLost > 0,
                $"{events.Count} device events, {forLost} naming the lost endpoint; kinds: {string.Join(", ", events.GroupBy(e => e.Kind).Select(g => $"{g.Key} x{g.Count()}"))}");
            c.Info("session errors during loss and recovery", run.ErrorText);
        }
        finally
        {
            if (disabled)
            {
                (bool enabled, string output) = restore();
                c.Log($"  re-enabled the device: {enabled} {output}");
            }
            foreach (LoopbackRecorder recorder in recorders)
            {
                recorder.Stop();
                c.Log("  " + recorder.Describe());
            }
        }
    }

    private static string States(SessionDiagnostics d)
    {
        return $"session {d.State}; " + string.Join(", ", d.Outputs.Select((o, i) => $"{Positions[Math.Min(i, Positions.Length - 1)]} {o.State}"));
    }

    /// <summary>
    /// Check 9b: Windows keeps calling a registered notification client for as long as it is registered.
    /// A catalogue that is dropped without Dispose must therefore not leave a dangling callback behind.
    /// </summary>
    public static void NotificationLifetime(Ctx c)
    {
        List<string> instances = Pnp.ScreamInstanceIds();
        if (instances.Count < 1)
        {
            c.Fail("Scream device nodes", "none found");
            return;
        }
        string victim = instances[0];

        Abandon(8);
        for (int i = 0; i < 5; i++)
        {
            using WasapiDeviceCatalogue disposed = new();
            _ = disposed.GetRenderEndpoints();
        }
        CollectEverything();

        int seen = 0;
        using WasapiDeviceCatalogue live = new();
        live.DevicesChanged += (_, e) =>
        {
            Interlocked.Increment(ref seen);
            c.Log($"  device event: {e.Kind} {e.DeviceId}");
        };

        bool disabled = false;
        try
        {
            (bool ok, string output) = Pnp.Disable(victim);
            if (!ok)
            {
                c.Skip("survives a device change after dropping catalogues", $"the Scream device node could not be disabled on this runner: {output}");
                return;
            }
            disabled = true;
            c.WaitUntil(() => Volatile.Read(ref seen) > 0, 15_000);
            CollectEverything();
            Thread.Sleep(1000);
            (bool enabled, string enableOutput) = Pnp.Enable(victim);
            disabled = !enabled;
            c.Log($"  enabled again: {enabled} {enableOutput}");
            Thread.Sleep(4000);
            CollectEverything();
            Thread.Sleep(1000);
        }
        finally
        {
            if (disabled)
            {
                Pnp.Enable(victim);
            }
        }
        int total = Volatile.Read(ref seen);
        c.Require("live catalogue receives device events", total > 0, $"{total} events while a Scream device was disabled and enabled");
        c.Require("survives a device change after dropping catalogues", true,
            "8 catalogues dropped without Dispose and 5 disposed, garbage collected with finalisers run, then a device was disabled and enabled: the process is still alive");

        using WasapiDeviceCatalogue after = new();
        int count = after.GetRenderEndpoints().Count;
        c.Require("all devices back", c.WaitUntil(() => after.GetRenderEndpoints().Count(e => e.FriendlyName.Contains("Scream", StringComparison.OrdinalIgnoreCase)) >= 3, 30_000),
            $"{count} render endpoints straight after the test");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Abandon(int count)
    {
        for (int i = 0; i < count; i++)
        {
            WasapiDeviceCatalogue catalogue = new();
            _ = catalogue.GetRenderEndpoints();
            catalogue.DevicesChanged += (_, _) => { };
        }
    }

    private static void CollectEverything()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>Check 10: create and destroy everything many times over, collecting garbage in between.</summary>
    public static void Stress(Ctx c)
    {
        const int Cycles = 50;
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        OutputSpec[] specs = SessionChecks.BuildOutputs(d);
        SyncEngineFactory factory = new();
        using Process process = Process.GetCurrentProcess();

        int good = 0;
        int errors = 0;
        string? firstProblem = null;
        List<double> startTimes = new();
        int handlesAtStart = 0;
        int threadsAtStart = 0;
        long memoryAtStart = 0;
        Stopwatch total = Stopwatch.StartNew();
        for (int i = 0; i < Cycles; i++)
        {
            using (WasapiDeviceCatalogue catalogue = new())
            {
                int endpoints = catalogue.GetRenderEndpoints().Count;
                if (catalogue.FindVirtualCable() == null || endpoints < 4)
                {
                    firstProblem ??= $"cycle {i}: enumeration returned {endpoints} endpoints";
                }
            }

            using (AudioSession session = new(d.Cable.Id, specs, new EngineOptions(), factory))
            {
                string? lastError = null;
                session.ErrorOccurred += (_, e) =>
                {
                    Interlocked.Increment(ref errors);
                    lastError = e.Message;
                    if (CriticalErrors.IsCritical(e.HResult))
                    {
                        CriticalErrors.Record($"session error 0x{unchecked((uint)e.HResult):X8}: {e.Message}");
                    }
                };
                long begin = Clock.NowHns();
                session.Start();
                bool running = c.WaitUntil(() => session.State == SessionState.Running && session.GetDiagnostics().Outputs.All(o => o.State == OutputState.Running), 10_000, 10);
                double ms = Clock.Ms(Clock.NowHns() - begin);
                Thread.Sleep(150);
                if (i % 5 == 0)
                {
                    session.PlayAlignmentClick(-30);
                    Thread.Sleep(50);
                }
                SessionDiagnostics diagnostics = session.GetDiagnostics();
                session.Stop();
                if (running && session.State == SessionState.Stopped)
                {
                    good++;
                    startTimes.Add(ms);
                }
                else
                {
                    firstProblem ??= $"cycle {i}: running {running}, state after stop {session.State}, outputs {string.Join("/", diagnostics.Outputs.Select(o => o.State))}, error {lastError}";
                    c.Log($"  cycle {i} failed: {firstProblem}");
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (i == 4)
            {
                // Measure growth from here, after the first cycles have warmed everything up.
                process.Refresh();
                handlesAtStart = process.HandleCount;
                threadsAtStart = process.Threads.Count;
                memoryAtStart = process.PrivateMemorySize64;
            }
            if (i % 10 == 9)
            {
                c.Log($"  {i + 1} cycles done in {Fmt.N(total.Elapsed.TotalSeconds)} s");
            }
        }

        process.Refresh();
        startTimes.Sort();
        string timing = startTimes.Count > 0 ? $"time to all-Running median {Fmt.N(startTimes[startTimes.Count / 2], "F0")} ms, max {Fmt.N(startTimes[^1], "F0")} ms" : "no successful start";
        c.Require($"{Cycles} create, start, stop, dispose cycles", good == Cycles && firstProblem == null,
            $"{good} of {Cycles} good in {Fmt.N(total.Elapsed.TotalSeconds, "F0")} s; {timing}; session errors {errors}{(firstProblem != null ? "; first problem: " + firstProblem : "")}");
        int handleGrowth = process.HandleCount - handlesAtStart;
        int threadGrowth = process.Threads.Count - threadsAtStart;
        double memoryGrowthMb = (process.PrivateMemorySize64 - memoryAtStart) / 1048576.0;
        c.Soft("no leak over the cycles", handleGrowth < 150 && threadGrowth < 8 && memoryGrowthMb < 100,
            $"from cycle 5 to cycle {Cycles}: handles {handlesAtStart} to {process.HandleCount} ({handleGrowth:+0;-0;0}), threads {threadsAtStart} to {process.Threads.Count} ({threadGrowth:+0;-0;0}), private memory {memoryGrowthMb:+0.0;-0.0;0.0} MB");
    }
}
