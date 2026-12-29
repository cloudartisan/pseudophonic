using System.Diagnostics;
using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;
using Pseudophonic.Core;

namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Captures everything played to the source endpoint (normally VB-CABLE "CABLE Input") by loopback,
/// runs it through the sync engine and plays it on the output endpoints.
/// <para>
/// The session looks after itself once started: a missing or sleeping output is retried until it
/// returns while the other outputs keep playing, and a lost or reconfigured source restarts the
/// whole signal path with the new format. All members are safe to call from any thread, including
/// a UI thread. Events are raised on thread-pool threads, one at a time and in order.
/// </para>
/// </summary>
public sealed class AudioSession : IDisposable
{
    private const int CaptureWaitMs = 20;
    private const int ClockSampleInterval = 50;

    private readonly IReadOnlyList<OutputSpec> _requestedOutputs;
    private readonly EngineOptions _engineOptions;
    private readonly ISyncEngineFactory _factory;
    private readonly AudioSessionOptions _options;
    private readonly SerialDispatcher _events = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _lifecycle = new();
    private readonly object _engineLock = new();

    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private readonly SessionStateGate _state = new();
    private volatile int _volumeMode;
    private volatile Generation? _generation;
    private volatile string? _lastError;
    private int _volumeDirty;
    private int _clickRequests;
    private float _clickLevel = 0.25f;
    private long _sourceRestarts;
    private long _startedAt;

    /// <param name="sourceDeviceId">Endpoint id of the render device to capture, normally the virtual cable.</param>
    /// <param name="outputs">
    /// The devices to play on. <c>SampleRate</c> is replaced by each device's own mix rate when the session
    /// starts; see <see cref="EffectiveOutputs"/>. <c>Channels</c> must be 1 or 2.
    /// </param>
    /// <param name="engineOptions">Passed to the engine unchanged.</param>
    /// <param name="engineFactory">Creates the engine each time the signal path is (re)built.</param>
    /// <param name="options">Windows-side settings. Null for the defaults.</param>
    /// <exception cref="ArgumentException">No outputs, duplicate outputs, an output that is also the source, or a bad channel count.</exception>
    public AudioSession(
        string sourceDeviceId,
        IReadOnlyList<OutputSpec> outputs,
        EngineOptions engineOptions,
        ISyncEngineFactory engineFactory,
        AudioSessionOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDeviceId);
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(engineOptions);
        ArgumentNullException.ThrowIfNull(engineFactory);
        if (outputs.Count == 0)
        {
            throw new ArgumentException("At least one output is required.", nameof(outputs));
        }
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (OutputSpec output in outputs)
        {
            if (string.Equals(output.Id, sourceDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Output '{output.Name}' is the source device. Playing back into the source would feed back.", nameof(outputs));
            }
            if (!seen.Add(output.Id))
            {
                throw new ArgumentException($"Output '{output.Name}' is listed twice.", nameof(outputs));
            }
            if (output.Channels is not (1 or 2))
            {
                throw new ArgumentException($"Output '{output.Name}' must have 1 or 2 channels.", nameof(outputs));
            }
        }

        SourceDeviceId = sourceDeviceId;
        _requestedOutputs = outputs.ToArray();
        _engineOptions = engineOptions;
        _factory = engineFactory;
        _options = options ?? new AudioSessionOptions();
        _volumeMode = (int)_options.VolumeMode;
    }

    /// <summary>Raised when <see cref="State"/> changes.</summary>
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    /// <summary>Raised when one output starts playing, loses its device or stops.</summary>
    public event EventHandler<OutputStateChangedEventArgs>? OutputStateChanged;

    /// <summary>
    /// Raised for every problem. Most are recoverable and the session retries by itself
    /// (<see cref="SessionErrorEventArgs.WillRetry"/>); repeated identical failures are reported sparingly.
    /// </summary>
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public string SourceDeviceId { get; }

    public SessionState State => _state.Current;

    /// <summary>The outputs as given to the constructor.</summary>
    public IReadOnlyList<OutputSpec> Outputs => _requestedOutputs;

    /// <summary>The outputs as given to the engine, with real device sample rates. Empty while the source is not open.</summary>
    public IReadOnlyList<OutputSpec> EffectiveOutputs => _generation?.Specs ?? [];

    /// <summary>The captured format. Null while the source is not open.</summary>
    public SourceFormat? SourceFormat => _generation?.SourceFormat;

    /// <summary>How the source device's volume is treated. Can be changed while running.</summary>
    public VolumeMode VolumeMode
    {
        get => (VolumeMode)_volumeMode;
        set
        {
            _volumeMode = (int)value;
            Interlocked.Exchange(ref _volumeDirty, 1);
        }
    }

    /// <summary>The mode in force after resolving <see cref="VolumeMode.Auto"/> against the source driver.</summary>
    public VolumeMode EffectiveVolumeMode => Resolve(VolumeMode, _generation?.Volume?.HardwareVolume ?? false);

    /// <summary>Starts the session. Returns at once; watch <see cref="StateChanged"/> for progress. Does nothing if already started.</summary>
    public void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is { IsAlive: true })
            {
                return;
            }
            _stopRequested = false;
            _lastError = null;
            _startedAt = Stopwatch.GetTimestamp();
            SetState(SessionState.Starting);
            _thread = Mta.CreateThread(SupervisorMain, "Pseudophonic capture");
            _thread.Start();
        }
    }

    /// <summary>Stops all streams and waits for the audio threads to finish. Does nothing if not started.</summary>
    public void Stop()
    {
        Thread? thread;
        lock (_lifecycle)
        {
            thread = _thread;
            if (thread == null)
            {
                return;
            }
            _stopRequested = true;
            if (thread.IsAlive)
            {
                SetState(SessionState.Stopping);
            }
            _wake.Set();
        }
        thread.Join();
        lock (_lifecycle)
        {
            if (ReferenceEquals(_thread, thread))
            {
                _thread = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        Stop();
        _disposed = true;
    }

    /// <summary>The engine's statistics, or null when the engine is not running.</summary>
    public EngineStats? GetStats()
    {
        lock (_engineLock)
        {
            return _generation?.Engine.GetStats();
        }
    }

    /// <summary>
    /// Plays one short click through the engine on every output at once (it is mixed into every source
    /// channel except LFE), for lining the outputs up by ear with <c>OutputSpec.TrimMs</c>.
    /// The click passes through the engine's master gain. Ignored unless the session is running.
    /// </summary>
    /// <param name="levelDb">Peak level relative to full scale.</param>
    public void PlayAlignmentClick(double levelDb = -12)
    {
        if (_generation == null)
        {
            return;
        }
        Volatile.Write(ref _clickLevel, Signals.DbToLinear(Math.Min(levelDb, 0)));
        if (Volatile.Read(ref _clickRequests) < 4)
        {
            Interlocked.Increment(ref _clickRequests);
        }
    }

    /// <summary>Takes a diagnostics snapshot. Cheap; safe to call every second or so.</summary>
    public SessionDiagnostics GetDiagnostics()
    {
        Generation? g;
        EngineStats? stats = null;
        lock (_engineLock)
        {
            g = _generation;
            if (g != null)
            {
                try
                {
                    stats = g.Engine.GetStats();
                }
                catch (Exception)
                {
                    // Diagnostics must not fail because the engine could not report.
                }
            }
        }

        SourceDiagnostics source;
        List<OutputDiagnostics> outputs = new();
        if (g == null)
        {
            source = new SourceDiagnostics { DeviceId = SourceDeviceId };
            foreach (OutputSpec spec in _requestedOutputs)
            {
                outputs.Add(new OutputDiagnostics
                {
                    DeviceId = spec.Id,
                    Name = spec.Name,
                    State = OutputState.Stopped,
                    SampleRate = spec.SampleRate,
                    Channels = spec.Channels,
                });
            }
        }
        else
        {
            source = g.SnapshotSource(SourceDeviceId);
            foreach (OutputWorker worker in g.Workers)
            {
                OutputStats? engineStats = stats?.Outputs.FirstOrDefault(o => string.Equals(o.Id, worker.Spec.Id, StringComparison.OrdinalIgnoreCase));
                outputs.Add(worker.Snapshot(engineStats));
            }
        }

        long startedAt = Volatile.Read(ref _startedAt);
        return new SessionDiagnostics
        {
            TakenAt = DateTimeOffset.Now,
            State = State,
            Uptime = State == SessionState.Stopped || startedAt == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(startedAt),
            ConfiguredVolumeMode = VolumeMode,
            EffectiveVolumeMode = EffectiveVolumeMode,
            MasterGain = g?.AppliedGain ?? 1,
            Muted = g?.AppliedMute ?? false,
            SourceRestarts = Volatile.Read(ref _sourceRestarts),
            LastError = _lastError,
            EngineFramesPushed = stats?.FramesPushed ?? 0,
            Source = source,
            Outputs = outputs,
        };
    }

    internal void OnOutputState(OutputSpec spec, OutputState state)
    {
        _events.Post(() => OutputStateChanged?.Invoke(this, new OutputStateChangedEventArgs(spec.Id, spec.Name, state)));
    }

    internal void OnError(string? outputId, string message, int hresult, bool willRetry)
    {
        if (outputId == null)
        {
            _lastError = message;
        }
        _events.Post(() => ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(outputId, message, hresult, willRetry)));
    }

    private static VolumeMode Resolve(VolumeMode mode, bool hardwareVolume)
    {
        if (mode != VolumeMode.Auto)
        {
            return mode;
        }
        return hardwareVolume ? VolumeMode.ApplyInApp : VolumeMode.AlreadyApplied;
    }

    private void SetState(SessionState state)
    {
        // The gate drops changes that arrive too late (Stopping after the capture thread has already
        // reported Stopped, for one), and the event is queued inside it so that events keep the order
        // of the changes.
        _state.TryMove(state, applied => _events.Post(() => StateChanged?.Invoke(this, new SessionStateChangedEventArgs(applied))));
    }

    private void OnDeviceChange(DeviceChangeKind kind, string? deviceId)
    {
        // Windows notification thread: only set events here.
        _wake.Set();
        Generation? g = _generation;
        if (g != null)
        {
            foreach (OutputWorker worker in g.Workers)
            {
                worker.Wake();
            }
        }
    }

    private void SupervisorMain()
    {
        IMMDeviceEnumerator? enumerator = null;
        DeviceNotificationClient? watcher = null;
        nint watcherReference = 0;
        try
        {
            enumerator = Com.CreateEnumerator();
            DeviceNotificationClient candidate = new(OnDeviceChange);
            // Windows does not AddRef the client, so hold a reference for as long as it is registered.
            watcherReference = Com.AddCallbackReference<IMMNotificationClient>(candidate);
            if (enumerator.RegisterEndpointNotificationCallback(candidate) >= 0)
            {
                watcher = candidate;
            }

            string? lastOpenError = null;
            while (!_stopRequested)
            {
                Generation generation;
                try
                {
                    generation = OpenGeneration(enumerator);
                    lastOpenError = null;
                }
                catch (EngineSetupException ex)
                {
                    // Retrying cannot fix a configuration the engine rejects.
                    OnError(null, ex.Message, 0, willRetry: false);
                    return;
                }
                catch (Exception ex)
                {
                    SetState(SessionState.WaitingForSource);
                    string message = $"Cannot open the source device: {ex.Message}";
                    if (message != lastOpenError)
                    {
                        lastOpenError = message;
                        OnError(null, message, ex.HResult, willRetry: true);
                    }
                    _wake.WaitOne(_options.RetryIntervalMs);
                    continue;
                }

                SetState(SessionState.Running);
                int hr;
                string? failure = null;
                try
                {
                    hr = CaptureLoop(generation);
                }
                catch (Exception ex)
                {
                    hr = ex.HResult < 0 ? ex.HResult : HResults.Fail;
                    failure = ex.Message;
                }
                CloseGeneration(generation);
                if (_stopRequested)
                {
                    break;
                }

                Interlocked.Increment(ref _sourceRestarts);
                SetState(SessionState.WaitingForSource);
                OnError(null, $"The source stream stopped: {failure ?? HResults.Format(hr)}", hr, willRetry: true);
                _wake.WaitOne(500);
            }
        }
        catch (Exception ex)
        {
            OnError(null, $"The audio session failed: {ex.Message}", ex.HResult, willRetry: false);
        }
        finally
        {
            if (enumerator != null && watcher != null)
            {
                try
                {
                    _ = enumerator.UnregisterEndpointNotificationCallback(watcher);
                }
                catch (Exception)
                {
                    // Best effort.
                }
            }
            Com.Release(ref enumerator);
            // Only after unregistering: Windows may call the client until then.
            Com.ReleaseCallbackReference(ref watcherReference);
            SetState(SessionState.Stopped);
        }
    }

    private Generation OpenGeneration(IMMDeviceEnumerator enumerator)
    {
        IMMDevice? device = Com.GetDevice(enumerator, SourceDeviceId);
        LoopbackStream? loopback = null;
        SourceVolume? volume = null;
        ISyncEngine? engine = null;
        try
        {
            Com.RequireActive(device, "the source device");
            string? name = Com.GetFriendlyName(device);
            loopback = LoopbackStream.Open(device, keepAlive: true);
            try
            {
                volume = SourceVolume.Open(device, () => Interlocked.Exchange(ref _volumeDirty, 1));
            }
            catch (AudioDeviceException ex)
            {
                // Without a volume interface the audio still flows, at full level.
                OnError(null, $"Cannot follow the source volume: {ex.Message}", ex.HResult, willRetry: true);
            }

            OutputSpec[] specs = new OutputSpec[_requestedOutputs.Count];
            for (int i = 0; i < specs.Length; i++)
            {
                specs[i] = WithDeviceRate(enumerator, _requestedOutputs[i]);
            }

            SourceFormat sourceFormat = new(loopback.Format.SampleRate, loopback.Format.ToSpeakers());
            IOutputStream[] streams = new IOutputStream[specs.Length];
            try
            {
                engine = _factory.Create(sourceFormat, specs, _engineOptions);
                for (int i = 0; i < specs.Length; i++)
                {
                    string id = specs[i].Id;
                    streams[i] = engine.Outputs.FirstOrDefault(o => string.Equals(o.Spec.Id, id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"The engine did not create an output for '{specs[i].Name}'.");
                }
            }
            catch (Exception ex)
            {
                throw new EngineSetupException($"The sync engine could not be set up: {ex.Message}", ex);
            }

            Generation generation = new(loopback, volume, engine, sourceFormat, specs, name);
            generation.Workers = streams.Select(s => new OutputWorker(this, s, _options)).ToArray();
            ApplyVolume(generation);
            Interlocked.Exchange(ref _volumeDirty, 0);
            lock (_engineLock)
            {
                _generation = generation;
            }
            foreach (OutputWorker worker in generation.Workers)
            {
                worker.Start();
            }
            return generation;
        }
        catch
        {
            engine?.Dispose();
            volume?.Dispose();
            loopback?.Dispose();
            throw;
        }
        finally
        {
            Com.Release(ref device);
        }
    }

    /// <summary>Replaces the requested sample rate by the device's mix rate when the device can be asked.</summary>
    private static OutputSpec WithDeviceRate(IMMDeviceEnumerator enumerator, OutputSpec spec)
    {
        IMMDevice? device = null;
        try
        {
            device = Com.GetDevice(enumerator, spec.Id);
            if (Com.IsActive(device))
            {
                AudioFormat mix = Com.GetMixFormat(device);
                if (mix.SampleRate > 0)
                {
                    return spec with { SampleRate = mix.SampleRate };
                }
            }
        }
        catch (Exception)
        {
            // The device is absent for now. Windows converts from the assumed rate if it returns with another.
        }
        finally
        {
            Com.Release(ref device);
        }
        return spec;
    }

    private void CloseGeneration(Generation generation)
    {
        foreach (OutputWorker worker in generation.Workers)
        {
            worker.RequestStop();
        }
        foreach (OutputWorker worker in generation.Workers)
        {
            worker.Join();
        }
        generation.Volume?.Dispose();
        generation.Loopback.Dispose();
        lock (_engineLock)
        {
            _generation = null;
            try
            {
                generation.Engine.Dispose();
            }
            catch (Exception)
            {
                // Nothing more can be done with a failing engine.
            }
        }
    }

    private void ApplyVolume(Generation g)
    {
        SourceVolume? volume = g.Volume;
        float gain = 1;
        bool mute = false;
        if (volume != null)
        {
            volume.Refresh();
            mute = volume.Muted;
            if (Resolve(VolumeMode, volume.HardwareVolume) == VolumeMode.ApplyInApp)
            {
                gain = volume.LinearGain;
            }
        }
        g.Engine.MasterGain = gain;
        g.Engine.Muted = mute;
        g.AppliedGain = gain;
        g.AppliedMute = mute;
    }

    /// <summary>
    /// The capture thread body. Runs until stop is requested (returns zero) or a Windows call fails
    /// (returns its HRESULT). Nothing in the loop allocates.
    /// </summary>
    private unsafe int CaptureLoop(Generation g)
    {
        LoopbackStream loopback = g.Loopback;
        IAudioCaptureClient capture = loopback.Capture;
        ISyncEngine engine = g.Engine;
        int channels = loopback.Format.Channels;
        float[] scratch = g.Scratch;
        int scratchFrames = scratch.Length / channels;
        int sinceClock = ClockSampleInterval;
        nint mmcss = _options.UseMmcss ? Mmcss.Enter() : 0;
        try
        {
            while (!_stopRequested)
            {
                loopback.Wait(CaptureWaitMs);

                int hr = loopback.FeedKeepAlive();
                if (hr < 0)
                {
                    return hr;
                }
                if (Interlocked.Exchange(ref _volumeDirty, 0) != 0)
                {
                    ApplyVolume(g);
                }

                while (true)
                {
                    hr = capture.GetNextPacketSize(out uint nextPacket);
                    if (hr < 0)
                    {
                        return hr;
                    }
                    if (nextPacket == 0)
                    {
                        break;
                    }
                    hr = capture.GetBuffer(out nint data, out uint frameCount, out uint flags, out ulong devicePosition, out ulong qpcPosition);
                    if (hr < 0)
                    {
                        return hr;
                    }
                    if (hr == HResults.AudclntSBufferEmpty || frameCount == 0)
                    {
                        break;
                    }

                    int frames = (int)frameCount;
                    bool silent = (flags & Native.BufferFlagsSilent) != 0;
                    bool click = g.ClickPosition >= 0 || Volatile.Read(ref _clickRequests) > 0;
                    if (!silent && !click)
                    {
                        engine.Push(new ReadOnlySpan<float>((void*)data, frames * channels));
                    }
                    else
                    {
                        // Silent packets carry no valid data, and a click must not be written into the
                        // capture buffer, so both go through the scratch buffer.
                        float* samples = (float*)data;
                        for (int offset = 0; offset < frames; offset += scratchFrames)
                        {
                            int chunk = Math.Min(scratchFrames, frames - offset);
                            Span<float> buffer = scratch.AsSpan(0, chunk * channels);
                            if (silent)
                            {
                                buffer.Clear();
                            }
                            else
                            {
                                new ReadOnlySpan<float>(samples + (offset * channels), chunk * channels).CopyTo(buffer);
                            }
                            if (click)
                            {
                                MixClick(g, buffer, chunk, channels);
                            }
                            engine.Push(buffer);
                        }
                    }

                    long now = Stopwatch.GetTimestamp();
                    if (g.LastPacketAt != 0 && now - g.LastPacketAt > g.LongestGapTicks)
                    {
                        Volatile.Write(ref g.LongestGapTicks, now - g.LastPacketAt);
                    }
                    g.LastPacketAt = now;
                    Volatile.Write(ref g.Packets, g.Packets + 1);
                    Volatile.Write(ref g.Frames, g.Frames + frames);
                    if (silent)
                    {
                        Volatile.Write(ref g.SilentPackets, g.SilentPackets + 1);
                    }
                    if ((flags & Native.BufferFlagsDataDiscontinuity) != 0)
                    {
                        Volatile.Write(ref g.Discontinuities, g.Discontinuities + 1);
                    }
                    if ((flags & Native.BufferFlagsTimestampError) != 0)
                    {
                        Volatile.Write(ref g.TimestampErrors, g.TimestampErrors + 1);
                    }
                    else if (++sinceClock >= ClockSampleInterval)
                    {
                        sinceClock = 0;
                        g.Clock.Add((long)devicePosition, (long)qpcPosition);
                    }

                    hr = capture.ReleaseBuffer(frameCount);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }
            }
            return HResults.Ok;
        }
        finally
        {
            Mmcss.Leave(mmcss);
        }
    }

    private void MixClick(Generation g, Span<float> buffer, int frames, int channels)
    {
        if (g.ClickPosition < 0)
        {
            Interlocked.Decrement(ref _clickRequests);
            g.ClickPosition = 0;
        }
        float[] click = g.Click;
        bool[] lfe = g.IsLfe;
        float level = Volatile.Read(ref _clickLevel);
        int position = g.ClickPosition;
        for (int frame = 0; frame < frames && position < click.Length; frame++, position++)
        {
            float value = click[position] * level;
            int start = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                if (!lfe[channel])
                {
                    buffer[start + channel] += value;
                }
            }
        }
        g.ClickPosition = position >= click.Length ? -1 : position;
    }

    /// <summary>Marks an engine configuration failure, which retrying cannot fix.</summary>
    private sealed class EngineSetupException : Exception
    {
        public EngineSetupException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    /// <summary>Everything that lives from one opening of the source device to its loss or to stop.</summary>
    private sealed class Generation
    {
        public readonly LoopbackStream Loopback;
        public readonly SourceVolume? Volume;
        public readonly ISyncEngine Engine;
        public readonly SourceFormat SourceFormat;
        public readonly OutputSpec[] Specs;
        public readonly string? SourceName;
        public readonly float[] Scratch;
        public readonly float[] Click;
        public readonly bool[] IsLfe;
        public readonly ClockTracker Clock = new();
        public OutputWorker[] Workers = [];

        // Written by the capture thread only, read by diagnostics.
        public long Packets;
        public long Frames;
        public long SilentPackets;
        public long Discontinuities;
        public long TimestampErrors;
        public long LongestGapTicks;
        public long LastPacketAt;
        public int ClickPosition = -1;
        public volatile float AppliedGain = 1;
        public volatile bool AppliedMute;

        public Generation(LoopbackStream loopback, SourceVolume? volume, ISyncEngine engine, SourceFormat sourceFormat, OutputSpec[] specs, string? sourceName)
        {
            Loopback = loopback;
            Volume = volume;
            Engine = engine;
            SourceFormat = sourceFormat;
            Specs = specs;
            SourceName = sourceName;
            int channels = loopback.Format.Channels;
            Scratch = new float[Math.Max(loopback.BufferFrames, 4800) * channels];
            Click = Signals.BuildClick(loopback.Format.SampleRate);
            IsLfe = sourceFormat.Channels.Select(s => s == Speaker.Lfe).ToArray();
        }

        public SourceDiagnostics SnapshotSource(string deviceId)
        {
            AudioFormat format = Loopback.Format;
            double? measured = null;
            double? ppm = null;
            if (Clock.TryGetRatio(format.SampleRate, out double ratio, out _))
            {
                measured = ratio * format.SampleRate;
                ppm = (ratio - 1) * 1e6;
            }
            return new SourceDiagnostics
            {
                DeviceId = deviceId,
                Name = SourceName,
                SampleRate = format.SampleRate,
                Channels = format.Channels,
                ChannelMask = format.ChannelMask,
                Layout = SourceFormat.Channels,
                MixFormat = Loopback.MixFormat.ToString(),
                EventDriven = Loopback.EventDriven,
                Packets = Volatile.Read(ref Packets),
                Frames = Volatile.Read(ref Frames),
                SilentPackets = Volatile.Read(ref SilentPackets),
                Discontinuities = Volatile.Read(ref Discontinuities),
                TimestampErrors = Volatile.Read(ref TimestampErrors),
                LongestGapMs = Volatile.Read(ref LongestGapTicks) * 1000.0 / Stopwatch.Frequency,
                MeasuredRateHz = measured,
                ClockOffsetPpm = ppm,
                EndpointVolumeScalar = Volume?.Scalar ?? 1,
                EndpointVolumeDb = Volume?.Decibels ?? 0,
                EndpointMuted = Volume?.Muted ?? false,
                HardwareVolume = Volume?.HardwareVolume ?? false,
            };
        }
    }
}
