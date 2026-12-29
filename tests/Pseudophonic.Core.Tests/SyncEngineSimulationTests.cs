using Pseudophonic.Core;
using Pseudophonic.Core.Tests.Simulation;
using Xunit.Abstractions;

namespace Pseudophonic.Core.Tests;

/// <summary>Whole-engine behaviour on the simulated timeline, with clocks that disagree and callbacks that arrive late.</summary>
public class SyncEngineSimulationTests(ITestOutputHelper output)
{
    private static readonly EngineOptions Defaults = new();

    // Capture-to-ear delay in the simulation: the target, plus the one device period the simple device model
    // adds because a block is requested as its first frame is due.
    private const double DevicePeriodSeconds = 0.010;

    [Fact]
    public void TenMinutesWithMismatchedClocksStaysLockedAndAligned()
    {
        SimDevice[] devices = SyncScenario.ThreeMonitors();
        double[] trueDriftPpm = [.. devices.Select(d => -d.ClockPpm)];
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Surround51(), devices, Defaults, 600);

        for (int d = 0; d < devices.Length; d++)
        {
            OutputStats final = result.Final.Outputs[d];
            Assert.Equal(0, final.Underruns);
            Assert.Equal(0, final.Overruns);
            Assert.InRange(final.EstimatedDriftPpm, trueDriftPpm[d] - 15, trueDriftPpm[d] + 15);
            Assert.InRange(final.FramesRead, 599 * 48000, 601 * 48000);

            // Convergence: the moment the drift estimate comes within 10 ppm of the truth and stays there.
            double converged = 0;
            double minBuffer = double.MaxValue, maxBuffer = double.MinValue, minRatio = double.MaxValue, maxRatio = double.MinValue;
            foreach ((double time, OutputStats stats) in result.History[d])
            {
                if (Math.Abs(stats.EstimatedDriftPpm - trueDriftPpm[d]) > 10)
                {
                    converged = time;
                }

                if (time >= 60)
                {
                    minBuffer = Math.Min(minBuffer, stats.BufferedMs);
                    maxBuffer = Math.Max(maxBuffer, stats.BufferedMs);
                    minRatio = Math.Min(minRatio, stats.RateRatio);
                    maxRatio = Math.Max(maxRatio, stats.RateRatio);
                }

                // The fill level never strays far, even while the drift is still being learnt.
                Assert.InRange(stats.BufferedMs, Defaults.TargetBufferMs - 1, Defaults.TargetBufferMs + 1);
            }

            output.WriteLine(
                $"{devices[d].Spec.Id}: clock {devices[d].ClockPpm:+0;-0} ppm, estimate {final.EstimatedDriftPpm:F1} ppm, " +
                $"converged by {converged:F0} s, buffer {minBuffer:F3}..{maxBuffer:F3} ms and ratio spread {(maxRatio - minRatio) * 1e6:F0} ppm after 60 s");
            Assert.True(converged <= 45, $"drift estimate took {converged} s to settle");
            Assert.InRange(minBuffer, Defaults.TargetBufferMs - 0.3, Defaults.TargetBufferMs);
            Assert.InRange(maxBuffer, Defaults.TargetBufferMs, Defaults.TargetBufferMs + 0.3);
            Assert.True((maxRatio - minRatio) * 1e6 < 150, "ratio wandered more than 150 ppm in steady state");
        }

        // Every click must have come out of every device, at the same moment to well within a millisecond.
        Assert.InRange(result.Delays[0].Count, 1195, 1200);
        double early = result.WorstMisalignment(0, 30);
        double settled = result.WorstMisalignment(30, 600);
        output.WriteLine($"worst inter-output misalignment: {early * 1000:F3} ms in the first 30 s, {settled * 1000:F3} ms from 30 s to 10 min");
        Assert.True(early < 0.0015, $"start-up misalignment {early * 1000:F3} ms");
        Assert.True(settled < 0.0005, $"steady-state misalignment {settled * 1000:F3} ms");

        // And the absolute delay is what was asked for.
        double expected = (Defaults.TargetBufferMs / 1000) + DevicePeriodSeconds;
        foreach ((long click, double delay) in result.Delays[1])
        {
            if (click >= 60)
            {
                Assert.InRange(delay, expected - 0.0008, expected + 0.0008);
            }
        }
    }

    [Fact]
    public void TrimDelaysAnOutputByTheRequestedAmount()
    {
        double[] trims = [0, 7, 12.5];
        SimDevice[] devices = SyncScenario.ThreeMonitors(trims);
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Stereo(), devices, Defaults, 60, new SimSettings { SourceClockPpm = 80 });

        for (int d = 1; d < devices.Length; d++)
        {
            var differences = result.Delays[d].Where(p => p.Key >= 60 && result.Delays[0].ContainsKey(p.Key))
                .Select(p => (p.Value - result.Delays[0][p.Key]) * 1000).ToList();
            Assert.NotEmpty(differences);
            output.WriteLine($"trim {trims[d]} ms measured as {differences.Average():F3} ms (range {differences.Min():F3}..{differences.Max():F3})");
            Assert.All(differences, value => Assert.InRange(value, trims[d] - 0.3, trims[d] + 0.3));
            Assert.Equal(Defaults.TargetBufferMs + trims[d], result.Final.Outputs[d].BufferedMs, 0);
        }

        double misalignment = result.WorstMisalignment(30, 60, [.. trims.Select(t => t / 1000)]);
        Assert.True(misalignment < 0.0005, $"{misalignment * 1000:F3} ms");
    }

    [Theory]
    [InlineData(48000, 44100)]
    [InlineData(44100, 48000)]
    public void DevicesAtADifferentSampleRateStayAlignedWithTheRest(int sourceRate, int oddRate)
    {
        SimDevice[] devices =
        [
            SyncScenario.Monitor("a", -30, 120, 0.001, sampleRate: 48000),
            SyncScenario.Monitor("b", 0, -90, 0.004, sampleRate: oddRate),
            SyncScenario.Monitor("c", 30, 40, 0.002, sampleRate: 44100),
        ];
        var source = new SourceFormat(sourceRate, SourceFormats.Surround51().Channels);
        SyncResult result = SyncScenario.RunClicks(source, devices, Defaults, 60);
        Assert.All(result.Final.Outputs, o => Assert.Equal(0, o.Underruns + o.Overruns));

        // Click times are worked out at 48 kHz in the helper, so compare the devices directly here.
        double worst = 0;
        foreach (long click in result.Delays[0].Keys.Where(k => k >= 60))
        {
            double[] delays = [.. result.Delays.Select(x => x[click])];
            worst = Math.Max(worst, delays.Max() - delays.Min());
        }

        output.WriteLine($"{sourceRate} Hz source, devices at 48000/{oddRate}/44100: worst misalignment {worst * 1000:F3} ms");
        Assert.True(worst < 0.0005, $"{worst * 1000:F3} ms");
    }

    [Fact]
    public void LargerClockErrorsAndBlockSizesStillLock()
    {
        SimDevice[] devices =
        [
            SyncScenario.Monitor("fast", -30, 900, 0.000) with { BlockFrames = 441 },
            SyncScenario.Monitor("slow", 0, -700, 0.002) with { BlockFrames = 1024, JitterSeconds = 0.002 },
            SyncScenario.Monitor("mono", 30, 50, 0.005) with { Spec = new OutputSpec { Id = "mono", Name = "mono", AzimuthDegrees = 30, Channels = 1 } },
        ];
        var settings = new SimSettings { SourceClockPpm = -300, SourceBlockFrames = 512, SourceJitterSeconds = 0.002, Seed = 99 };
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Surround71(), devices, Defaults, 90, settings);
        for (int d = 0; d < devices.Length; d++)
        {
            OutputStats stats = result.Final.Outputs[d];
            double truth = settings.SourceClockPpm - devices[d].ClockPpm;
            output.WriteLine($"{stats.Id}: estimate {stats.EstimatedDriftPpm:F1} ppm (true {truth}), buffer {stats.BufferedMs:F3} ms");
            Assert.Equal(0, stats.Underruns);
            Assert.Equal(0, stats.Overruns);
            Assert.InRange(stats.EstimatedDriftPpm, truth - 25, truth + 25);
            Assert.InRange(stats.BufferedMs, Defaults.TargetBufferMs - 0.5, Defaults.TargetBufferMs + 0.5);
        }

        // These devices have different periods, so their absolute delays differ by a fixed amount each
        // (that is what trim is for). What must hold is that each one's delay stays put.
        for (int d = 0; d < devices.Length; d++)
        {
            var late = result.Delays[d].Where(p => p.Key >= 80).Select(p => p.Value * 1000).ToList();
            Assert.True(late.Max() - late.Min() < 0.6, $"{devices[d].Spec.Id} delay wandered {late.Max() - late.Min():F3} ms");
        }
    }

    [Fact]
    public void OutputsStartTogetherAndSilentUntilTheBufferHasFilled()
    {
        SimDevice[] devices = SyncScenario.ThreeMonitors();
        using var sim = new AudioSimulation(SourceFormats.Stereo(), devices, Defaults);
        sim.Source = (_, block) => block.Span.Fill(0.5f);
        var firstSound = new double[devices.Length];
        Array.Fill(firstSound, double.NaN);
        sim.Observer = (device, frame, real, block) =>
        {
            ReadOnlySpan<float> samples = block.Span;
            for (int i = 0; i < samples.Length && double.IsNaN(firstSound[device]); i += 2)
            {
                if (samples[i] != 0 || samples[i + 1] != 0)
                {
                    firstSound[device] = sim.OutputFrameTime(device, frame + (i / 2));
                }
            }

            // The count of real frames is the tail of the block from where playback began.
            if (real == 0)
            {
                Assert.All(samples.ToArray(), value => Assert.Equal(0f, value));
            }
        };

        sim.RunUntil(0.5);

        // Source frame 0 is captured at time zero, so each device should first sound one target (plus its
        // period) later, whatever moment its callbacks happen to fall on.
        double expected = (Defaults.TargetBufferMs / 1000) + DevicePeriodSeconds;
        output.WriteLine("first sound at " + string.Join(", ", firstSound.Select(t => $"{t * 1000:F3} ms")));
        Assert.All(firstSound, time => Assert.InRange(time, expected - 0.0015, expected + 0.0015));
        Assert.True(firstSound.Max() - firstSound.Min() < 0.002);
        Assert.All(sim.Engine.GetStats().Outputs, o => Assert.Equal(0, o.Underruns));
    }

    [Fact]
    public void ACaptureGapCountsOneUnderrunPerOutputAndRealigns()
    {
        SimDevice[] devices = SyncScenario.ThreeMonitors();
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Surround51(), devices, Defaults, 60, everySecond: (sim, time) =>
        {
            // Loopback capture delivers nothing while nothing is playing: one second of that.
            sim.SourceRunning = time is < 20 or >= 21;
        });

        Assert.All(result.Final.Outputs, o => Assert.Equal(1, o.Underruns));
        Assert.All(result.Final.Outputs, o => Assert.Equal(0, o.Overruns));
        Assert.All(result.Final.Outputs, o => Assert.InRange(o.BufferedMs, Defaults.TargetBufferMs - 0.5, Defaults.TargetBufferMs + 0.5));
        double before = result.WorstMisalignment(15, 19.5);
        double justAfter = result.WorstMisalignment(21.5, 30);
        double later = result.WorstMisalignment(40, 60);
        output.WriteLine($"misalignment before the gap {before * 1000:F3} ms, just after {justAfter * 1000:F3} ms, later {later * 1000:F3} ms");
        Assert.True(justAfter < 0.002, $"{justAfter * 1000:F3} ms");
        Assert.True(later < 0.0005, $"{later * 1000:F3} ms");
    }

    [Fact]
    public void ADeviceThatStopsReadingForMinutesCostsOneOverrunAndComesBackAligned()
    {
        // The centre monitor goes to sleep for five minutes while the game keeps playing.
        SimDevice[] devices = SyncScenario.ThreeMonitors();
        long allocatedWhileAsleep = 0;
        long before = 0;
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Surround51(), devices, Defaults, 360, everySecond: (sim, time) =>
        {
            sim.DeviceRunning[1] = time is < 20 or >= 320;
            if (time == 30)
            {
                Assert.Equal(1, sim.Engine.GetStats().Outputs[1].Overruns);
                sim.Source = (_, block) => block.Span.Clear();
                sim.Observer = null;
                before = GC.GetAllocatedBytesForCurrentThread();
            }
            else if (time == 300)
            {
                allocatedWhileAsleep = GC.GetAllocatedBytesForCurrentThread() - before;
            }
        });

        // Push kept running for the whole time without holding on to anything. The only allocations in those
        // 270 simulated seconds are the once-a-second statistics snapshots this test itself asks for.
        output.WriteLine($"allocated during 270 s with a device asleep: {allocatedWhileAsleep} bytes");
        Assert.True(allocatedWhileAsleep < 270 * 2000, $"{allocatedWhileAsleep} bytes allocated");

        OutputStats sleeper = result.Final.Outputs[1];
        Assert.Equal(1, sleeper.Overruns);
        Assert.Equal(0, sleeper.Underruns);
        Assert.InRange(sleeper.BufferedMs, Defaults.TargetBufferMs - 0.5, Defaults.TargetBufferMs + 0.5);
        Assert.Equal(0, result.Final.Outputs[0].Overruns + result.Final.Outputs[0].Underruns);
        Assert.Equal(0, result.Final.Outputs[2].Overruns + result.Final.Outputs[2].Underruns);
    }

    [Fact]
    public void AfterALongSleepTheDeviceIsBackInStepWithTheOthers()
    {
        SimDevice[] devices = SyncScenario.ThreeMonitors();
        SyncResult result = SyncScenario.RunClicks(SourceFormats.Surround51(), devices, Defaults, 100, everySecond: (sim, time) =>
        {
            sim.DeviceRunning[1] = time is < 20 or >= 60;
        });

        Assert.Equal(1, result.Final.Outputs[1].Overruns);
        Assert.DoesNotContain(result.Delays[1].Keys, click => click is > 41 and < 119);
        double justAfter = result.WorstMisalignment(61, 70);
        double later = result.WorstMisalignment(80, 100);
        output.WriteLine($"misalignment just after waking {justAfter * 1000:F3} ms, later {later * 1000:F3} ms");
        Assert.True(justAfter < 0.002, $"{justAfter * 1000:F3} ms");
        Assert.True(later < 0.0005, $"{later * 1000:F3} ms");

        // Nothing stale is played on waking: every click the sleeper plays afterwards has the normal delay.
        double expected = (Defaults.TargetBufferMs / 1000) + DevicePeriodSeconds;
        Assert.All(result.Delays[1].Where(p => p.Key >= 119), p => Assert.InRange(p.Value, expected - 0.002, expected + 0.002));
    }

    [Fact]
    public void AShortStallIsTrimmedBackToTheTarget()
    {
        // The device misses 80 ms of callbacks: not enough to fill the ring, but far more than the controller
        // should try to slew away.
        SimDevice[] devices = [SyncScenario.Monitor("a", 0, 100, 0) with { JitterSeconds = 0 }, SyncScenario.Monitor("b", 30, -100, 0.003)];
        using var sim = new AudioSimulation(SourceFormats.Stereo(), devices, Defaults);
        sim.Source = (_, block) => block.Span.Fill(0.1f);
        sim.RunUntil(10);
        sim.DeviceRunning[0] = false;
        sim.RunUntil(10.08);
        sim.DeviceRunning[0] = true;
        sim.RunUntil(11);
        OutputStats stats = sim.Engine.GetStats().Outputs[0];
        Assert.Equal(1, stats.Overruns);
        Assert.Equal(0, stats.Underruns);
        Assert.InRange(stats.BufferedMs, Defaults.TargetBufferMs - 1, Defaults.TargetBufferMs + 1);
        Assert.Equal(0, sim.Engine.GetStats().Outputs[1].Overruns);
    }
}
