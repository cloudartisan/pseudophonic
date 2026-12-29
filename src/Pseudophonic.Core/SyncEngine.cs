namespace Pseudophonic.Core;

/// <summary>Creates <see cref="SyncEngine"/> instances.</summary>
public sealed class SyncEngineFactory : ISyncEngineFactory
{
    private readonly TimeProvider? _clock;

    /// <param name="clock">Clock used to time-stamp audio callbacks. Leave null for the system's high-resolution clock.</param>
    public SyncEngineFactory(TimeProvider? clock = null)
    {
        _clock = clock;
    }

    public ISyncEngine Create(SourceFormat source, IReadOnlyList<OutputSpec> outputs, EngineOptions options) =>
        new SyncEngine(source, outputs, options, _clock);
}

/// <summary>
/// The signal path from capture to render: mix, buffer, and per-output drift-corrected resampling.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Push"/> mixes each block of source frames through the <see cref="MixMatrix"/> into one ring
/// buffer per output, still at the source sample rate. Each output's <see cref="IOutputStream.Read"/> pulls
/// from its ring through a resampler whose ratio is steered by a <see cref="DriftController"/>.
/// </para>
/// <para>
/// What each output holds steady is its delay: the time between a frame being captured and the output
/// reading it. That is measured on every read as the ring's fill, plus the source frames that have been
/// captured since the last push but not delivered yet (worked out from the clock). Without that second term
/// the measurement would jump by a whole capture block at every push and beat slowly against the read
/// callbacks. Because every output measures against the same push time stamps, errors in those cancel
/// between outputs, and outputs given the same target stay aligned with each other.
/// </para>
/// <para>
/// The delay is counted after each read has taken its frames, so <see cref="EngineOptions.TargetBufferMs"/>
/// is the level the buffer falls to, and a device's own period comes on top of it. Counting that way stays
/// correct whether a device asks for fixed blocks or tops its buffer up by varying amounts.
/// </para>
/// </remarks>
public sealed class SyncEngine : ISyncEngine
{
    private const int MixChunkFrames = 256;
    private const double GainRampSeconds = 0.010;
    private const double MaxExtrapolationSeconds = 0.25;
    private const int SnapshotSpinLimit = 2048;

    private readonly OutputStream[] _outputs;
    private readonly TimeProvider _clock;
    private readonly double _secondsPerTick;
    private readonly int _sourceChannels;
    private readonly float[] _gainRamp = new float[MixChunkFrames];
    private readonly float _gainStepPerFrame;
    private float _currentGain = 1f;
    private volatile float _masterGain = 1f;
    private volatile bool _muted;
    private volatile bool _disposed;

    // Sequence lock guarding (ring fill levels, _lastPushTicks) as a pair. Odd while a push is in progress.
    private int _pushSequence;
    private long _lastPushTicks;
    private volatile bool _hasPushed;
    private long _framesPushed;

    /// <param name="source">Format of the frames given to <see cref="Push"/>.</param>
    /// <param name="outputs">The devices to feed. The list is copied.</param>
    /// <param name="options">Engine settings.</param>
    /// <param name="clock">Clock used to time-stamp callbacks. Leave null for the system's high-resolution clock.</param>
    public SyncEngine(SourceFormat source, IReadOnlyList<OutputSpec> outputs, EngineOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(options);
        if (source.Channels.Count == 0)
        {
            throw new ArgumentException("The source must have at least one channel.", nameof(source));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(source.SampleRate, 1, nameof(source));

        Source = source;
        Options = options;
        _clock = clock ?? TimeProvider.System;
        _secondsPerTick = 1.0 / _clock.TimestampFrequency;
        _sourceChannels = source.Channels.Count;
        _gainStepPerFrame = (float)(1.0 / (GainRampSeconds * source.SampleRate));
        Matrix = MixMatrixBuilder.Build(source, outputs, options);
        _outputs = new OutputStream[outputs.Count];
        for (int i = 0; i < outputs.Count; i++)
        {
            _outputs[i] = new OutputStream(this, outputs[i], Matrix.CopyOutputRows(i, outputs[i].Channels));
        }
    }

    public SourceFormat Source { get; }

    public EngineOptions Options { get; }

    /// <summary>The gains in use, for display or diagnosis.</summary>
    public MixMatrix Matrix { get; }

    public IReadOnlyList<IOutputStream> Outputs => _outputs;

    public float MasterGain
    {
        get => _masterGain;
        set => _masterGain = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
    }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public void Push(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / _sourceChannels;
        if (_disposed || frames == 0)
        {
            return;
        }

        long now = _clock.GetTimestamp();
        Volatile.Write(ref _pushSequence, _pushSequence + 1);

        float targetGain = _muted ? 0f : _masterGain;
        float gain = _currentGain;
        int done = 0;
        while (done < frames)
        {
            int count = Math.Min(MixChunkFrames, frames - done);
            ReadOnlySpan<float> chunk = interleaved.Slice(done * _sourceChannels, count * _sourceChannels);

            // Gain changes are slewed at a fixed rate, taking about 10 ms from silence to full level, so that
            // volume and mute changes never produce a step in the waveform.
            bool ramping = gain != targetGain;
            if (ramping)
            {
                for (int i = 0; i < count; i++)
                {
                    gain += Math.Clamp(targetGain - gain, -_gainStepPerFrame, _gainStepPerFrame);
                    _gainRamp[i] = gain;
                }
            }

            ReadOnlySpan<float> ramp = ramping ? _gainRamp.AsSpan(0, count) : default;
            foreach (OutputStream output in _outputs)
            {
                output.MixAndWrite(chunk, count, _sourceChannels, ramp, gain);
            }

            done += count;
        }

        _currentGain = gain;
        Volatile.Write(ref _lastPushTicks, now);
        _hasPushed = true;
        Volatile.Write(ref _pushSequence, _pushSequence + 1);
        Volatile.Write(ref _framesPushed, _framesPushed + frames);
    }

    public EngineStats GetStats()
    {
        var outputs = new OutputStats[_outputs.Length];
        for (int i = 0; i < outputs.Length; i++)
        {
            outputs[i] = _outputs[i].GetStats();
        }

        return new EngineStats(Volatile.Read(ref _framesPushed), outputs);
    }

    public void Dispose()
    {
        // Nothing to release: this only makes later Push and Read calls do nothing, so that a device callback
        // arriving during shutdown is harmless.
        _disposed = true;
    }

    /// <summary>
    /// Read a ring's fill level together with the time of the push that produced it.
    /// Returns false if a consistent pair could not be had because the capture thread was part-way through a push.
    /// </summary>
    private bool TrySnapshot(SpscRingBuffer ring, out int samples, out long pushTicks, out bool hasPushed)
    {
        for (int attempt = 0; attempt < SnapshotSpinLimit; attempt++)
        {
            int before = Volatile.Read(ref _pushSequence);
            if ((before & 1) == 0)
            {
                samples = ring.Count;
                pushTicks = Volatile.Read(ref _lastPushTicks);
                hasPushed = _hasPushed;
                if (Volatile.Read(ref _pushSequence) == before)
                {
                    return true;
                }
            }

            Thread.SpinWait(1);
        }

        samples = ring.Count;
        pushTicks = Volatile.Read(ref _lastPushTicks);
        hasPushed = _hasPushed;
        return false;
    }

    private sealed class OutputStream : IOutputStream
    {
        private const double FadeSeconds = 0.005;

        private readonly SyncEngine _engine;
        private readonly SpscRingBuffer _ring;
        private readonly SincResampler _resampler;
        private readonly DriftController _controller;
        private readonly int _channels;
        private readonly int _sourceRate;
        private readonly double _targetFrames;
        private readonly double _overrunSeconds;
        private readonly float _fadeStep;

        // Capture thread only.
        private readonly float[] _mixGains;
        private readonly float[] _mixScratch;
        private bool _ringWasFull;

        // Render thread only.
        private readonly float[] _interleavedWindow;
        private readonly float[] _planarWindow;
        private readonly int _windowCapacity;
        private double _phase;
        private bool _running;
        private float _fade;

        // Shared.
        private int _dropPending;
        private long _overruns;
        private long _underruns;
        private long _framesRead;
        private double _statBufferedMs;
        private double _statRatio = 1;
        private double _statDriftPpm;

        public OutputStream(SyncEngine engine, OutputSpec spec, float[] mixGains)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(spec.SampleRate, 1, nameof(spec));
            _engine = engine;
            Spec = spec;
            _mixGains = mixGains;
            _channels = spec.Channels;
            _sourceRate = engine.Source.SampleRate;
            EngineOptions options = engine.Options;
            double targetMs = Math.Max(1, Finite(options.TargetBufferMs)) + Math.Max(0, Finite(spec.TrimMs));
            _targetFrames = targetMs / 1000 * _sourceRate;
            _overrunSeconds = Math.Max(0.030, Math.Max(1, Finite(options.TargetBufferMs)) / 1000);
            _resampler = new SincResampler(_sourceRate, spec.SampleRate);
            _controller = new DriftController(options.MaxRateAdjust);
            _fadeStep = (float)(1.0 / (FadeSeconds * spec.SampleRate));

            // Room for twice the target plus half a second, so a stalled device has to be badly stuck before
            // the capture side runs out of space.
            int capacityFrames = (int)Math.Ceiling(((2 * targetMs) + 500) / 1000 * _sourceRate);
            _ring = new SpscRingBuffer(capacityFrames * _channels);
            _mixScratch = new float[MixChunkFrames * _channels];

            double maxStep = _resampler.NominalStep * (1 + Math.Clamp(Finite(options.MaxRateAdjust), 0, 0.1));
            _windowCapacity = (int)Math.Ceiling(SincResampler.MaxChunkFrames * maxStep) + _resampler.Taps + 2;
            _interleavedWindow = new float[_windowCapacity * _channels];
            _planarWindow = new float[_windowCapacity * _channels];
        }

        public OutputSpec Spec { get; }

        public OutputStats GetStats() => new(
            Spec.Id,
            Volatile.Read(ref _statBufferedMs),
            Volatile.Read(ref _statRatio),
            Volatile.Read(ref _statDriftPpm),
            Volatile.Read(ref _underruns),
            Interlocked.Read(ref _overruns),
            Volatile.Read(ref _framesRead));

        /// <summary>Capture thread: mix a chunk of source frames into this output's layout and queue it.</summary>
        public void MixAndWrite(ReadOnlySpan<float> source, int frames, int sourceChannels, ReadOnlySpan<float> gainRamp, float gain)
        {
            int channels = _channels;
            int room = _ring.FreeSpace / channels;
            if (room < frames)
            {
                // The render side has stopped taking audio. Keep what is queued, lose the newest, and let the
                // render side trim back to its target when it wakes. Count the stall once, not once per block.
                if (!_ringWasFull)
                {
                    _ringWasFull = true;
                    Volatile.Write(ref _dropPending, 1);
                    Interlocked.Increment(ref _overruns);
                }

                frames = room;
                if (frames <= 0)
                {
                    return;
                }
            }
            else
            {
                _ringWasFull = false;
            }

            ReadOnlySpan<float> gains = _mixGains;
            Span<float> mixed = _mixScratch.AsSpan(0, frames * channels);
            for (int i = 0; i < frames; i++)
            {
                ReadOnlySpan<float> frame = source.Slice(i * sourceChannels, sourceChannels);
                float frameGain = gainRamp.IsEmpty ? gain : gainRamp[i];
                for (int c = 0; c < channels; c++)
                {
                    ReadOnlySpan<float> row = gains.Slice(c * sourceChannels, sourceChannels);
                    float sum = 0;
                    for (int s = 0; s < frame.Length; s++)
                    {
                        sum += row[s] * frame[s];
                    }

                    mixed[(i * channels) + c] = sum * frameGain;
                }
            }

            _ring.Write(mixed);
        }

        public int Read(Span<float> interleaved)
        {
            int channels = _channels;
            int frames = interleaved.Length / channels;
            if (_engine._disposed || frames == 0)
            {
                interleaved.Clear();
                return 0;
            }

            if (Volatile.Read(ref _dropPending) != 0)
            {
                // The capture side ran out of room while this device was not reading (asleep, unplugged or
                // stalled) and has been discarding audio since. What is queued is stale by an unknown amount,
                // so throw it all away and start again from the target, in line with the other outputs.
                // The capture side has already counted the overrun.
                Volatile.Write(ref _dropPending, 0);
                _ring.Skip(_ring.Count);
                _phase = 0;
                _running = false;
                _fade = 0;
            }

            long now = _engine._clock.GetTimestamp();
            bool consistent = _engine.TrySnapshot(_ring, out int ringSamples, out long pushTicks, out bool hasPushed);
            int ringFrames = ringSamples / channels;

            // Source frames captured since the last push but not delivered yet. Negative when a push slipped
            // in after "now" was taken.
            double pending = hasPushed
                ? Math.Clamp((now - pushTicks) * _engine._secondsPerTick, -MaxExtrapolationSeconds, MaxExtrapolationSeconds) * _sourceRate
                : 0;

            // Distance from the read position to the capture position, in source frames. The resampler reads
            // CentreOffset frames into its window, so those are not ahead of it.
            double ahead = ringFrames - _resampler.CentreOffset - _phase + pending;
            double step = _resampler.NominalStep * _controller.RateRatio;
            int produced;
            if (!_running)
            {
                Volatile.Write(ref _statBufferedMs, Math.Max(0, ahead) / _sourceRate * 1000);
                produced = consistent ? TryStart(interleaved, frames, ringFrames, ahead, step) : 0;
                if (produced == 0)
                {
                    interleaved.Clear();
                }
            }
            else
            {
                if (consistent)
                {
                    double errorSeconds = (ahead - (frames * step) - _targetFrames) / _sourceRate;
                    if (errorSeconds > _overrunSeconds)
                    {
                        // Far too much queued: the device stopped reading for a while. Drop the oldest audio
                        // to get straight back to the target rather than playing late for many seconds.
                        Advance(errorSeconds * _sourceRate, ringFrames);
                        Interlocked.Increment(ref _overruns);

                        _controller.Realign();
                        errorSeconds = 0;
                    }

                    step = _resampler.NominalStep * _controller.Update(errorSeconds, (double)frames / Spec.SampleRate);
                    Volatile.Write(ref _statBufferedMs, ((_controller.SmoothedErrorSeconds * _sourceRate) + _targetFrames) / _sourceRate * 1000);
                    Volatile.Write(ref _statRatio, _controller.RateRatio);
                    Volatile.Write(ref _statDriftPpm, _controller.EstimatedDriftPpm);
                }

                produced = Produce(interleaved, frames, step);
                interleaved[(produced * channels)..].Clear();
            }

            Volatile.Write(ref _framesRead, _framesRead + frames);
            return produced;
        }

        /// <summary>
        /// While waiting for the buffer to fill: decide whether playback can begin within this block, and if so
        /// begin it at exactly the frame that leaves the target delay behind once the block has been read.
        /// Every output does the same sum against the same capture time stamps, so they all start aligned.
        /// </summary>
        private int TryStart(Span<float> interleaved, int frames, int ringFrames, double ahead, double step)
        {
            double surplus = ahead - _targetFrames;
            if (surplus <= 0)
            {
                return 0;
            }

            // Playing the last (frames - silent) frames of this block uses up exactly the surplus.
            double silentExact = frames - (surplus / step);
            int silent;
            double skip;
            if (silentExact <= 0)
            {
                // More than a whole block over: the excess is the oldest audio, and it is dropped.
                silent = 0;
                skip = surplus - (frames * step);
            }
            else
            {
                silent = (int)Math.Ceiling(silentExact);
                if (silent >= frames)
                {
                    return 0;
                }

                skip = (silent - silentExact) * step;
            }

            double position = _phase + skip;
            int skipFrames = (int)position;
            double phase = position - skipFrames;
            int play = frames - silent;

            // The delay includes frames that are captured but not pushed yet. If the target is shorter than
            // the capture period those cannot be played now, so keep waiting.
            int totalNeeded = skipFrames + _resampler.WindowFramesNeeded(play, phase, step);
            if (ringFrames < totalNeeded)
            {
                return 0;
            }

            _ring.Skip(skipFrames * _channels);
            _phase = phase;
            _running = true;
            _fade = 0;
            _controller.Realign();
            Volatile.Write(ref _statRatio, _controller.RateRatio);
            interleaved[..(silent * _channels)].Clear();
            int produced = Produce(interleaved[(silent * _channels)..], play, step);
            interleaved[((silent + produced) * _channels)..].Clear();
            return produced;
        }

        /// <summary>Resample up to <paramref name="frames"/> frames out of the ring. Stops early, and goes back to waiting, if the ring runs dry.</summary>
        private int Produce(Span<float> interleaved, int frames, double step)
        {
            int channels = _channels;
            int produced = 0;
            while (produced < frames)
            {
                int count = Math.Min(SincResampler.MaxChunkFrames, frames - produced);
                int ringFrames = _ring.Count / channels;
                int needed = _resampler.WindowFramesNeeded(count, _phase, step);
                bool starved = needed > ringFrames || needed > _windowCapacity;
                if (starved)
                {
                    count = _resampler.MaxOutputFrames(Math.Min(ringFrames, _windowCapacity), _phase, step, count);
                    needed = _resampler.WindowFramesNeeded(count, _phase, step);
                }

                if (count > 0)
                {
                    Span<float> window = _interleavedWindow.AsSpan(0, needed * channels);
                    _ring.Peek(window);
                    Span<float> planar = _planarWindow;
                    for (int c = 0; c < channels; c++)
                    {
                        Span<float> plane = planar.Slice(c * needed, needed);
                        for (int i = 0, j = c; i < needed; i++, j += channels)
                        {
                            plane[i] = window[j];
                        }
                    }

                    Span<float> target = interleaved.Slice(produced * channels, count * channels);
                    int advance = _resampler.Process(planar, needed, channels, count, ref _phase, step, target);
                    _ring.Skip(advance * channels);
                    ApplyFade(target, count, fadeOut: starved);
                    produced += count;
                }

                if (starved)
                {
                    // Underrun. Throw away the few frames of filter history left behind and wait for the buffer
                    // to reach its target again, which also brings this output back into line with the others.
                    Volatile.Write(ref _underruns, _underruns + 1);
                    _ring.Skip(_ring.Count);
                    _phase = 0;
                    _running = false;
                    _fade = 0;
                    break;
                }
            }

            return produced;
        }

        /// <summary>Move the read position forward by a possibly fractional number of source frames, dropping what is passed.</summary>
        private void Advance(double sourceFrames, int ringFrames)
        {
            double position = _phase + Math.Max(0, sourceFrames);
            int whole = (int)Math.Min(position, ringFrames);
            _ring.Skip(whole * _channels);
            _phase = Math.Clamp(position - whole, 0, 0.999999);
        }

        /// <summary>Short fade in after starting, and fade out over the last frames before an underrun, to soften the edges.</summary>
        private void ApplyFade(Span<float> block, int frames, bool fadeOut)
        {
            int channels = _channels;
            if (fadeOut)
            {
                float gain = _fade;
                float stepDown = gain / frames;
                for (int i = 0; i < frames; i++)
                {
                    gain -= stepDown;
                    for (int c = 0; c < channels; c++)
                    {
                        block[(i * channels) + c] *= Math.Max(gain, 0f);
                    }
                }

                return;
            }

            if (_fade >= 1f)
            {
                return;
            }

            for (int i = 0; i < frames && _fade < 1f; i++)
            {
                _fade = Math.Min(1f, _fade + _fadeStep);
                for (int c = 0; c < channels; c++)
                {
                    block[(i * channels) + c] *= _fade;
                }
            }
        }

        private static double Finite(double value) => double.IsFinite(value) ? value : 0;
    }
}
