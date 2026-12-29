using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests.Simulation;

/// <summary>A clock the simulation moves by hand. One tick is one nanosecond.</summary>
internal sealed class SimClock : TimeProvider
{
    public double NowSeconds { get; set; }

    public override long TimestampFrequency => 1_000_000_000;

    public override long GetTimestamp() => (long)Math.Round(NowSeconds * 1e9);
}

/// <summary>A virtual output device: its true clock error, callback size, start time and callback lateness.</summary>
internal sealed record SimDevice(OutputSpec Spec)
{
    /// <summary>How far the device's real sample rate is from nominal, in parts per million.</summary>
    public double ClockPpm { get; init; }

    public int BlockFrames { get; init; } = 480;

    /// <summary>When the device's first callback is due.</summary>
    public double StartSeconds { get; init; }

    /// <summary>Each callback arrives late by a random amount between zero and this.</summary>
    public double JitterSeconds { get; init; } = 0.001;
}

internal sealed record SimSettings
{
    public double SourceClockPpm { get; init; }

    public int SourceBlockFrames { get; init; } = 480;

    public double SourceJitterSeconds { get; init; } = 0.001;

    public int Seed { get; init; } = 12345;
}

/// <summary>
/// Drives a <see cref="SyncEngine"/> the way real devices would, on a simulated timeline. The source and every
/// output have their own clock, slightly wrong by a set amount, and callbacks arrive with random lateness.
/// Nothing depends on real time or threads, so a run is exactly repeatable.
/// </summary>
/// <remarks>
/// The model of a device is the simplest one: output frame <c>n</c> is heard at
/// <c>StartSeconds + n / actualRate</c>, and the callback asking for a block is due at the moment that block's
/// first frame is heard. Source frame <c>n</c> is captured at <c>n / actualSourceRate</c>, and a block is
/// pushed once its last frame has been captured.
/// </remarks>
internal sealed class AudioSimulation : IDisposable
{
    private readonly SimSettings _settings;
    private readonly SimDevice[] _devices;
    private readonly Random _random;
    private readonly float[] _sourceBlock;
    private readonly float[][] _outputBlocks;
    private readonly double[] _nextReadDue;
    private readonly long[] _framesRead;
    private readonly double _sourceRate;
    private readonly double[] _outputRates;
    private bool[]? _deviceRunning;
    private long _framesPushed;
    private double _nextPushDue;

    public AudioSimulation(SourceFormat source, IReadOnlyList<SimDevice> devices, EngineOptions options, SimSettings? settings = null)
    {
        _settings = settings ?? new SimSettings();
        _devices = [.. devices];
        _random = new Random(_settings.Seed);
        Clock = new SimClock();
        Engine = new SyncEngine(source, [.. devices.Select(d => d.Spec)], options, Clock);
        _sourceRate = source.SampleRate * (1 + (_settings.SourceClockPpm * 1e-6));
        _sourceBlock = new float[_settings.SourceBlockFrames * source.Channels.Count];
        _outputBlocks = [.. devices.Select(d => new float[d.BlockFrames * d.Spec.Channels])];
        _outputRates = [.. devices.Select(d => d.Spec.SampleRate * (1 + (d.ClockPpm * 1e-6)))];
        _nextReadDue = new double[_devices.Length];
        _framesRead = new long[_devices.Length];
        for (int i = 0; i < _devices.Length; i++)
        {
            _nextReadDue[i] = _devices[i].StartSeconds + Lateness(_devices[i].JitterSeconds);
        }

        _nextPushDue = (_settings.SourceBlockFrames / _sourceRate) + Lateness(_settings.SourceJitterSeconds);
    }

    public SyncEngine Engine { get; }

    public SimClock Clock { get; }

    /// <summary>Fills a block of source audio. Arguments: index of the block's first frame, interleaved buffer.</summary>
    public Action<long, Memory<float>>? Source { get; set; }

    /// <summary>Sees every block an output produces. Arguments: device index, index of the block's first frame, frames of real audio reported, interleaved block.</summary>
    public Action<int, long, int, ReadOnlyMemory<float>>? Observer { get; set; }

    /// <summary>Called after every push with the current time, for sampling statistics.</summary>
    public Action<double>? AfterPush { get; set; }

    /// <summary>When false the source stops delivering blocks, as loopback capture does when nothing is playing.</summary>
    public bool SourceRunning { get; set; } = true;

    /// <summary>Set to false to stop an output's callbacks, as a stalled device would.</summary>
    public bool[] DeviceRunning => _deviceRunning ??= [.. _devices.Select(_ => true)];

    /// <summary>The moment source frame <paramref name="frame"/> is captured.</summary>
    public double SourceFrameTime(double frame) => frame / _sourceRate;

    /// <summary>The moment output frame <paramref name="frame"/> of a device is heard.</summary>
    public double OutputFrameTime(int device, double frame) => _devices[device].StartSeconds + (frame / _outputRates[device]);

    public void RunUntil(double seconds)
    {
        while (true)
        {
            // Next event: the push, or whichever read is due soonest. A tie goes to the push.
            int next = -1;
            double due = _nextPushDue;
            for (int i = 0; i < _devices.Length; i++)
            {
                if (_nextReadDue[i] < due)
                {
                    due = _nextReadDue[i];
                    next = i;
                }
            }

            if (due > seconds)
            {
                Clock.NowSeconds = seconds;
                return;
            }

            Clock.NowSeconds = due;
            if (next < 0)
            {
                DoPush();
            }
            else
            {
                DoRead(next);
            }
        }
    }

    public void Dispose() => Engine.Dispose();

    private void DoPush()
    {
        int blockFrames = _settings.SourceBlockFrames;
        if (SourceRunning)
        {
            Array.Clear(_sourceBlock);
            Source?.Invoke(_framesPushed, _sourceBlock);
            Engine.Push(_sourceBlock);
            AfterPush?.Invoke(Clock.NowSeconds);
        }

        // The source clock keeps counting whether or not the block was delivered.
        _framesPushed += blockFrames;
        double ideal = (_framesPushed + blockFrames) / _sourceRate;
        _nextPushDue = Math.Max(Clock.NowSeconds, ideal + Lateness(_settings.SourceJitterSeconds));
    }

    private void DoRead(int index)
    {
        SimDevice device = _devices[index];
        if (_deviceRunning is null || _deviceRunning[index])
        {
            float[] block = _outputBlocks[index];
            int real = Engine.Outputs[index].Read(block);
            Observer?.Invoke(index, _framesRead[index], real, block);
        }

        // A device that misses its callback still plays the period out (as silence): its clock does not stop.
        _framesRead[index] += device.BlockFrames;
        double ideal = device.StartSeconds + (_framesRead[index] / _outputRates[index]);
        _nextReadDue[index] = Math.Max(Clock.NowSeconds, ideal + Lateness(device.JitterSeconds));
    }

    private double Lateness(double max) => max > 0 ? _random.NextDouble() * max : 0;
}

/// <summary>
/// A train of narrow Gaussian clicks for timing measurements: one every <see cref="PeriodFrames"/> source frames,
/// on every channel. Being smooth, a click survives resampling intact and its peak can be found to a small
/// fraction of a sample.
/// </summary>
internal static class ClickTrain
{
    public const int PeriodFrames = 24000;
    public const double SigmaFrames = 3;
    public const float Amplitude = 0.5f;

    /// <summary>Source frame of the centre of click <paramref name="number"/>.</summary>
    public static long ClickFrame(long number) => (number * PeriodFrames) + (PeriodFrames / 2);

    public static void Fill(long firstFrame, Memory<float> interleaved, int channels)
    {
        Span<float> block = interleaved.Span;
        int frames = block.Length / channels;
        for (int i = 0; i < frames; i++)
        {
            long frame = firstFrame + i;
            long offset = (frame % PeriodFrames) - (PeriodFrames / 2);
            if (Math.Abs(offset) > 40)
            {
                continue;
            }

            float value = Amplitude * (float)Math.Exp(-(offset * offset) / (2 * SigmaFrames * SigmaFrames));
            for (int c = 0; c < channels; c++)
            {
                block[(i * channels) + c] = value;
            }
        }
    }
}

/// <summary>Finds the clicks of a <see cref="ClickTrain"/> in one channel of an output and records where each peak fell.</summary>
internal sealed class ClickDetector
{
    private readonly float _threshold;
    private float _previous;
    private bool _inside;
    private bool _wantNext;
    private float _peak;
    private float _beforePeak;
    private float _afterPeak;
    private long _peakFrame;

    public ClickDetector(float threshold = 0.01f)
    {
        _threshold = threshold;
    }

    /// <summary>Position of each click's peak, in output frames, with the fraction found by fitting a Gaussian through the top three samples.</summary>
    public List<double> Peaks { get; } = [];

    public void Process(long firstFrame, ReadOnlySpan<float> interleaved, int channels, int channel = 0)
    {
        int frames = interleaved.Length / channels;
        for (int i = 0; i < frames; i++)
        {
            float value = interleaved[(i * channels) + channel];
            if (_wantNext)
            {
                _afterPeak = value;
                _wantNext = false;
            }

            if (value > _threshold)
            {
                if (!_inside || value > _peak)
                {
                    _inside = true;
                    _peak = value;
                    _beforePeak = _previous;
                    _peakFrame = firstFrame + i;
                    _wantNext = true;
                }
            }
            else if (_inside && !_wantNext)
            {
                _inside = false;
                Peaks.Add(_peakFrame + Refine(_beforePeak, _peak, _afterPeak));
            }

            _previous = value;
        }
    }

    // The log of a Gaussian is a parabola, so a parabola through the logs of three samples finds its top exactly.
    private static double Refine(float before, float peak, float after)
    {
        if (before <= 0 || after <= 0)
        {
            return 0;
        }

        double a = Math.Log(before), b = Math.Log(peak), c = Math.Log(after);
        double curvature = a - (2 * b) + c;
        return curvature < 0 ? Math.Clamp(0.5 * (a - c) / curvature, -0.5, 0.5) : 0;
    }
}
