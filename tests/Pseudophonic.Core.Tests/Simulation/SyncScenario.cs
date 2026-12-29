using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests.Simulation;

/// <summary>What a click-train run measured.</summary>
internal sealed class SyncResult
{
    /// <summary>For each device, the capture-to-ear delay of every click it played, in seconds, keyed by click number.</summary>
    public required Dictionary<long, double>[] Delays { get; init; }

    /// <summary>Samples of each device's statistics, one per simulated second: (time, stats).</summary>
    public required List<(double Time, OutputStats Stats)>[] History { get; init; }

    public required EngineStats Final { get; init; }

    /// <summary>
    /// Largest difference in delay between any two devices for clicks captured in the given window, after
    /// removing each device's expected offset. Infinite if any device missed a click.
    /// </summary>
    public double WorstMisalignment(double fromSeconds, double toSeconds, double[]? expectedOffsets = null)
    {
        double worst = 0;
        foreach (long click in Delays[0].Keys)
        {
            double time = (double)ClickTrain.ClickFrame(click) / 48000;
            if (time < fromSeconds || time >= toSeconds)
            {
                continue;
            }

            double min = double.MaxValue, max = double.MinValue;
            for (int d = 0; d < Delays.Length; d++)
            {
                if (!Delays[d].TryGetValue(click, out double delay))
                {
                    return double.PositiveInfinity;
                }

                delay -= expectedOffsets?[d] ?? 0;
                min = Math.Min(min, delay);
                max = Math.Max(max, delay);
            }

            worst = Math.Max(worst, max - min);
        }

        return worst;
    }
}

internal static class SyncScenario
{
    /// <summary>Three stereo monitors whose clocks are +200, -150 and 0 ppm out, starting a few milliseconds apart.</summary>
    public static SimDevice[] ThreeMonitors(double[]? trimMs = null, int sampleRate = 48000) =>
    [
        Monitor("left", -30, 200, 0.0000, trimMs?[0] ?? 0, sampleRate),
        Monitor("centre", 0, -150, 0.0037, trimMs?[1] ?? 0, sampleRate),
        Monitor("right", 30, 0, 0.0061, trimMs?[2] ?? 0, sampleRate),
    ];

    public static SimDevice Monitor(string id, double azimuth, double ppm, double start, double trimMs = 0, int sampleRate = 48000) =>
        new(new OutputSpec { Id = id, Name = id, AzimuthDegrees = azimuth, WidthDegrees = 18, TrimMs = trimMs, SampleRate = sampleRate })
        {
            ClockPpm = ppm,
            StartSeconds = start,
            BlockFrames = sampleRate / 100,
        };

    /// <summary>Play a click train through the engine for <paramref name="seconds"/> and measure when each click comes out of each device.</summary>
    public static SyncResult RunClicks(
        SourceFormat source,
        SimDevice[] devices,
        EngineOptions options,
        double seconds,
        SimSettings? settings = null,
        Action<AudioSimulation, double>? everySecond = null)
    {
        using var sim = new AudioSimulation(source, devices, options, settings);
        int channels = source.Channels.Count;
        sim.Source = (frame, block) => ClickTrain.Fill(frame, block, channels);
        var detectors = devices.Select(_ => new ClickDetector()).ToArray();
        sim.Observer = (device, frame, _, block) => detectors[device].Process(frame, block.Span, devices[device].Spec.Channels);
        var history = devices.Select(_ => new List<(double, OutputStats)>()).ToArray();
        for (int second = 1; second <= (int)Math.Ceiling(seconds); second++)
        {
            sim.RunUntil(Math.Min(second, seconds));
            EngineStats stats = sim.Engine.GetStats();
            for (int d = 0; d < devices.Length; d++)
            {
                history[d].Add((sim.Clock.NowSeconds, stats.Outputs[d]));
            }

            everySecond?.Invoke(sim, sim.Clock.NowSeconds);
        }

        double clicksPerSecond = source.SampleRate * (1 + ((settings?.SourceClockPpm ?? 0) * 1e-6)) / ClickTrain.PeriodFrames;
        var delays = new Dictionary<long, double>[devices.Length];
        for (int d = 0; d < devices.Length; d++)
        {
            delays[d] = [];
            foreach (double peak in detectors[d].Peaks)
            {
                // Each peak belongs to the last click captured before it was heard.
                double heard = sim.OutputFrameTime(d, peak);
                long click = (long)Math.Floor((heard * clicksPerSecond) - 0.5);
                delays[d][click] = heard - sim.SourceFrameTime(ClickTrain.ClickFrame(click));
            }
        }

        return new SyncResult { Delays = delays, History = history, Final = sim.Engine.GetStats() };
    }
}
