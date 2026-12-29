using Pseudophonic.Core;
using Pseudophonic.Core.Tests.Simulation;

namespace Pseudophonic.Core.Tests;

public class SyncEngineTests
{
    private static readonly EngineOptions Defaults = new();

    /// <summary>Run a steady level through a quiet simulation and return each device's last block.</summary>
    private static float[][] SteadyState(SourceFormat source, OutputSpec[] outputs, float[] frame, double seconds = 1, Action<AudioSimulation>? configure = null)
    {
        SimDevice[] devices = [.. outputs.Select(o => new SimDevice(o) { JitterSeconds = 0, BlockFrames = o.SampleRate / 100 })];
        using var sim = new AudioSimulation(source, devices, Defaults, new SimSettings { SourceJitterSeconds = 0 });
        sim.Source = (_, block) =>
        {
            Span<float> span = block.Span;
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = frame[i % frame.Length];
            }
        };
        var last = new float[outputs.Length][];
        sim.Observer = (device, _, _, block) => last[device] = block.ToArray();
        configure?.Invoke(sim);
        sim.RunUntil(seconds);
        return last;
    }

    [Fact]
    public void ASteadyLevelArrivesAtEachSpeakerScaledByTheMatrix()
    {
        SourceFormat source = SourceFormats.Surround51();
        OutputSpec[] outputs = MixMatrixTests.Row(3);
        float[] frame = [0.1f, -0.2f, 0.3f, 0.05f, 0.15f, -0.25f];
        MixMatrix matrix = MixMatrixBuilder.Build(source, outputs, Defaults);
        float[][] blocks = SteadyState(source, outputs, frame);
        for (int d = 0; d < outputs.Length; d++)
        {
            for (int c = 0; c < 2; c++)
            {
                float expected = 0;
                for (int s = 0; s < frame.Length; s++)
                {
                    expected += matrix[matrix.SpeakerIndex(d, c), s] * frame[s];
                }

                for (int i = c; i < blocks[d].Length; i += 2)
                {
                    Assert.Equal(expected, blocks[d][i], 4);
                }
            }
        }
    }

    [Fact]
    public void EngineExposesItsContract()
    {
        SourceFormat source = SourceFormats.Stereo();
        OutputSpec[] outputs = MixMatrixTests.Row(2);
        using ISyncEngine engine = new SyncEngineFactory().Create(source, outputs, Defaults);
        Assert.Same(source, engine.Source);
        Assert.Equal(2, engine.Outputs.Count);
        Assert.Same(outputs[1], engine.Outputs[1].Spec);
        Assert.Equal(1f, engine.MasterGain);
        Assert.False(engine.Muted);
        engine.MasterGain = 3;
        Assert.Equal(1f, engine.MasterGain);
        engine.MasterGain = float.NaN;
        Assert.Equal(0f, engine.MasterGain);

        engine.Push(new float[2 * 100]);
        engine.Push(new float[(2 * 50) + 1]);
        EngineStats stats = engine.GetStats();
        Assert.Equal(150, stats.FramesPushed);
        Assert.Equal(["dev0", "dev1"], stats.Outputs.Select(o => o.Id));
        Assert.Equal(1, stats.Outputs[0].RateRatio);
    }

    [Fact]
    public void ReadAlwaysFillsTheWholeBufferEvenWithNothingToPlay()
    {
        using var engine = new SyncEngine(SourceFormats.Stereo(), MixMatrixTests.Row(1), Defaults, new SimClock());
        var buffer = new float[961];
        Array.Fill(buffer, 9f);
        Assert.Equal(0, engine.Outputs[0].Read(buffer));
        Assert.All(buffer, value => Assert.Equal(0f, value));
        Assert.Equal(480, engine.Outputs[0].GetStats().FramesRead);
        Assert.Equal(0, engine.Outputs[0].Read([]));
    }

    [Fact]
    public void AfterDisposePushAndReadDoNothing()
    {
        var engine = new SyncEngine(SourceFormats.Stereo(), MixMatrixTests.Row(1), Defaults, new SimClock());
        engine.Dispose();
        engine.Push(new float[960]);
        Assert.Equal(0, engine.GetStats().FramesPushed);
        var buffer = new float[960];
        Array.Fill(buffer, 9f);
        Assert.Equal(0, engine.Outputs[0].Read(buffer));
        Assert.All(buffer, value => Assert.Equal(0f, value));
        engine.Dispose();
    }

    [Fact]
    public void NoOutputsIsAllowed()
    {
        using var engine = new SyncEngine(SourceFormats.Surround51(), [], Defaults);
        engine.Push(new float[6 * 480]);
        Assert.Equal(480, engine.GetStats().FramesPushed);
        Assert.Empty(engine.Outputs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GainAndMuteChangesAreRampedNotStepped(bool useMute)
    {
        SourceFormat source = SourceFormats.Mono();
        SimDevice[] devices = [new SimDevice(MixMatrixTests.Row(1, channels: 1)[0]) { JitterSeconds = 0 }];
        using var sim = new AudioSimulation(source, devices, Defaults, new SimSettings { SourceJitterSeconds = 0 });
        sim.Source = (_, block) => block.Span.Fill(0.8f);
        var heard = new List<float>();
        sim.Observer = (_, _, _, block) => heard.AddRange(block.ToArray());

        sim.RunUntil(1.0);
        Assert.Equal(0.8f, heard[^1], 4);
        if (useMute)
        {
            sim.Engine.Muted = true;
        }
        else
        {
            sim.Engine.MasterGain = 0;
        }

        int changeAt = heard.Count;
        sim.RunUntil(1.5);
        Assert.Equal(0f, heard[^1], 5);

        // Falling from 0.8 to nothing takes about 10 ms (480 frames), so no step is much over 0.8 / 480.
        float biggestStep = 0;
        int firstQuiet = -1, lastLoud = -1;
        for (int i = changeAt; i < heard.Count; i++)
        {
            biggestStep = Math.Max(biggestStep, Math.Abs(heard[i] - heard[i - 1]));
            if (heard[i] > 0.79f)
            {
                lastLoud = i;
            }

            if (firstQuiet < 0 && heard[i] < 0.001f)
            {
                firstQuiet = i;
            }
        }

        Assert.InRange(biggestStep, 0.0005f, 0.8f / 480 * 1.5f);
        Assert.InRange(firstQuiet - lastLoud, 400, 560);

        // And back up again the same way.
        sim.Engine.Muted = false;
        sim.Engine.MasterGain = 0.5f;
        changeAt = heard.Count;
        sim.RunUntil(2.0);
        Assert.Equal(0.4f, heard[^1], 4);
        for (int i = changeAt; i < heard.Count; i++)
        {
            Assert.True(Math.Abs(heard[i] - heard[i - 1]) < 0.8f / 480 * 1.5f);
        }
    }

    [Fact]
    public void PushAndReadDoNotAllocate()
    {
        var clock = new SimClock();
        using var engine = new SyncEngine(SourceFormats.Surround51(), MixMatrixTests.Row(3), Defaults, clock);
        var source = new float[6 * 480];
        Array.Fill(source, 0.1f);
        var block = new float[2 * 480];

        void Cycle(int count)
        {
            for (int i = 0; i < count; i++)
            {
                clock.NowSeconds += 0.01;
                engine.Push(source);
                for (int o = 0; o < engine.Outputs.Count; o++)
                {
                    engine.Outputs[o].Read(block);
                }
            }
        }

        // Warm up (start-up, first run of every path), then measure a steady second, an underrun and a recovery.
        Cycle(200);
        engine.MasterGain = 0.5f;
        long before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(100);
        for (int i = 0; i < 20; i++)
        {
            clock.NowSeconds += 0.01;
            engine.Outputs[0].Read(block);
        }

        engine.Muted = true;
        Cycle(100);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.True(engine.GetStats().Outputs[0].Underruns >= 1);
        Assert.True(engine.Outputs[1].Read(block) > 0);
    }

    [Fact]
    public void RealThreadsCanPushAndReadConcurrentlyWithoutCorruption()
    {
        // One capture thread and three render threads, unpaced and deliberately untidy, for a short while.
        // Timing is meaningless here, so this checks only what must hold regardless: no exceptions, every
        // sample finite and within the level the matrix allows, and the counters consistent.
        SourceFormat source = SourceFormats.Surround51();
        OutputSpec[] outputs = MixMatrixTests.Row(3);
        using var engine = new SyncEngine(source, outputs, Defaults);
        using var stop = new CancellationTokenSource();
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        long pushed = 0;
        var reads = new long[outputs.Length];
        var real = new long[outputs.Length];

        var capture = new Thread(() =>
        {
            try
            {
                var block = new float[6 * 480];
                Array.Fill(block, 0.1f);
                var random = new Random(1);
                while (!stop.IsCancellationRequested)
                {
                    int frames = random.Next(1, 481);
                    engine.Push(block.AsSpan(0, frames * 6));
                    pushed += frames;
                    engine.MasterGain = (float)random.NextDouble();
                    engine.Muted = random.Next(50) == 0;
                    if (random.Next(4) == 0)
                    {
                        Thread.Sleep(1);
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Enqueue("capture: " + ex);
            }
        });

        Thread[] renders = [.. outputs.Select((spec, index) => new Thread(() =>
        {
            try
            {
                var block = new float[2 * 480];
                var random = new Random(100 + index);
                while (!stop.IsCancellationRequested)
                {
                    int frames = random.Next(1, 481);
                    Span<float> span = block.AsSpan(0, frames * 2);
                    span.Fill(float.NaN);
                    int got = engine.Outputs[index].Read(span);
                    reads[index] += frames;
                    real[index] += got;
                    if (got < 0 || got > frames)
                    {
                        failures.Enqueue($"render {index}: Read returned {got} for {frames} frames");
                    }

                    foreach (float value in span)
                    {
                        // Six channels at 0.1 cannot add up to more than 0.6 through unit-power gains.
                        if (!float.IsFinite(value) || Math.Abs(value) > 0.7f)
                        {
                            failures.Enqueue($"render {index}: bad sample {value}");
                            return;
                        }
                    }

                    if (random.Next(4) == 0)
                    {
                        Thread.Sleep(1);
                    }

                    Assert.Equal(spec.Id, engine.GetStats().Outputs[index].Id);
                }
            }
            catch (Exception ex)
            {
                failures.Enqueue($"render {index}: " + ex);
            }
        }))];

        capture.Start();
        foreach (Thread render in renders)
        {
            render.Start();
        }

        Thread.Sleep(400);
        stop.Cancel();
        Assert.True(capture.Join(TimeSpan.FromSeconds(30)));
        Assert.All(renders, render => Assert.True(render.Join(TimeSpan.FromSeconds(30))));

        Assert.Empty(failures);
        EngineStats stats = engine.GetStats();
        Assert.Equal(pushed, stats.FramesPushed);
        Assert.True(pushed > 0);
        for (int i = 0; i < outputs.Length; i++)
        {
            Assert.Equal(reads[i], stats.Outputs[i].FramesRead);
            Assert.True(reads[i] > 0);
            Assert.InRange(stats.Outputs[i].RateRatio, 0.995, 1.005);
            Assert.True(double.IsFinite(stats.Outputs[i].BufferedMs));
        }
    }
}
