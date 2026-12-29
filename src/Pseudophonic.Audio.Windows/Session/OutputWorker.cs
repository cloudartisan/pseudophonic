using System.Diagnostics;
using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;
using Pseudophonic.Core;

namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Owns the render thread of one output: opens the device, pulls audio from the engine into the
/// Windows buffer, and reopens the device whenever it goes away and comes back.
/// </summary>
internal sealed class OutputWorker
{
    private const int WaitTimeoutMs = 200;
    private const int StallTimeouts = 10;
    private const int ClockSampleInterval = 50;

    private readonly AudioSession _owner;
    private readonly IOutputStream _stream;
    private readonly OutputSpec _spec;
    private readonly AudioSessionOptions _options;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ClockTracker _clock = new();
    private Thread? _thread;
    private volatile bool _stop;

    private volatile int _state = (int)OutputState.Stopped;
    private volatile string? _mixFormat;
    private volatile string? _lastError;
    private string? _lastReported;
    private long _lastReportedAt;
    private long _wakeups;
    private long _timeouts;
    private long _framesWritten;
    private long _framesWithAudio;
    private long _restarts;
    private long _latencyHns;
    private long _clockFrequency;
    private int _padding;
    private int _bufferFrames;

    public OutputWorker(AudioSession owner, IOutputStream stream, AudioSessionOptions options)
    {
        _owner = owner;
        _stream = stream;
        _spec = stream.Spec;
        _options = options;
    }

    public OutputSpec Spec => _spec;

    public void Start()
    {
        _thread = Mta.CreateThread(Main, $"Pseudophonic render: {_spec.Name}");
        _thread.Start();
    }

    public void RequestStop()
    {
        _stop = true;
        _wake.Set();
    }

    /// <summary>Asks a waiting worker to retry its device now.</summary>
    public void Wake() => _wake.Set();

    public void Join()
    {
        _thread?.Join();
        _thread = null;
    }

    public OutputDiagnostics Snapshot(OutputStats? engineStats)
    {
        long frequency = Volatile.Read(ref _clockFrequency);
        double? measured = null;
        double? ppm = null;
        _clock.TryGetRatio(frequency, out double ratio, out double observed);
        if (ratio > 0)
        {
            measured = ratio * _spec.SampleRate;
            ppm = (ratio - 1) * 1e6;
        }
        int bufferFrames = Volatile.Read(ref _bufferFrames);
        return new OutputDiagnostics
        {
            DeviceId = _spec.Id,
            Name = _spec.Name,
            State = (OutputState)_state,
            SampleRate = _spec.SampleRate,
            Channels = _spec.Channels,
            DeviceMixFormat = _mixFormat ?? "",
            BufferFrames = bufferFrames,
            BufferMs = bufferFrames * 1000.0 / _spec.SampleRate,
            StreamLatencyMs = Volatile.Read(ref _latencyHns) / 10_000.0,
            CurrentPaddingFrames = Volatile.Read(ref _padding),
            ClockFrequency = (ulong)frequency,
            MeasuredRateHz = measured,
            ClockOffsetPpm = ppm,
            ClockObservedSeconds = observed,
            Wakeups = Volatile.Read(ref _wakeups),
            EventTimeouts = Volatile.Read(ref _timeouts),
            FramesWritten = Volatile.Read(ref _framesWritten),
            FramesWithAudio = Volatile.Read(ref _framesWithAudio),
            StreamRestarts = Volatile.Read(ref _restarts),
            LastError = _lastError,
            Engine = engineStats,
        };
    }

    private void Main()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = Com.CreateEnumerator();
            while (!_stop)
            {
                RenderStream stream;
                try
                {
                    stream = Open(enumerator);
                }
                catch (Exception ex)
                {
                    SetState(OutputState.WaitingForDevice);
                    Report($"Cannot open output '{_spec.Name}': {ex.Message}", ex.HResult);
                    _wake.WaitOne(_options.RetryIntervalMs);
                    continue;
                }

                SetState(OutputState.Running);
                int hr;
                string? failure = null;
                try
                {
                    hr = RenderLoop(stream);
                }
                catch (Exception ex)
                {
                    hr = ex.HResult < 0 ? ex.HResult : HResults.Fail;
                    failure = ex.Message;
                }
                finally
                {
                    stream.Dispose();
                }
                if (_stop)
                {
                    break;
                }

                Volatile.Write(ref _restarts, _restarts + 1);
                SetState(OutputState.WaitingForDevice);
                Report($"Output '{_spec.Name}' stopped: {failure ?? HResults.Format(hr)}", hr);
                _wake.WaitOne(500);
            }
        }
        catch (Exception ex)
        {
            Report($"Output '{_spec.Name}' failed: {ex.Message}", ex.HResult);
        }
        finally
        {
            Com.Release(ref enumerator);
            SetState(OutputState.Stopped);
        }
    }

    private RenderStream Open(IMMDeviceEnumerator enumerator)
    {
        IMMDevice? device = Com.GetDevice(enumerator, _spec.Id);
        try
        {
            Com.RequireActive(device, "the device");
            _mixFormat = Com.GetMixFormat(device).ToString();
            uint mask = AudioFormat.DefaultMask(_spec.Channels);
            RenderStream stream = RenderStream.Open(device, _spec.SampleRate, _spec.Channels, mask, _options.RenderBufferMs, eventDriven: true);
            Volatile.Write(ref _bufferFrames, stream.BufferFrames);
            Volatile.Write(ref _latencyHns, stream.LatencyHns);
            Volatile.Write(ref _clockFrequency, (long)stream.ClockFrequency);
            return stream;
        }
        finally
        {
            Com.Release(ref device);
        }
    }

    /// <summary>Runs until stopped (returns zero) or until a Windows call fails (returns its HRESULT).</summary>
    private unsafe int RenderLoop(RenderStream stream)
    {
        nint mmcss = _options.UseMmcss ? Mmcss.Enter() : 0;
        try
        {
            _clock.Reset();
            // Start from a full buffer of silence so the first real audio never underruns the device.
            int hr = stream.FillWithSilence();
            if (hr < 0)
            {
                return hr;
            }
            hr = stream.Start();
            if (hr < 0)
            {
                return hr;
            }

            int channels = stream.Channels;
            int idle = 0;
            int sinceClock = 0;
            while (!_stop)
            {
                bool signalled = stream.WaitForBuffer(WaitTimeoutMs);
                Volatile.Write(ref _wakeups, _wakeups + 1);
                if (signalled)
                {
                    idle = 0;
                }
                else
                {
                    Volatile.Write(ref _timeouts, _timeouts + 1);
                    if (++idle >= StallTimeouts)
                    {
                        return HResults.PseudophonicStreamStalled;
                    }
                }

                hr = stream.GetFreeFrames(out int free, out int padding);
                if (hr < 0)
                {
                    return hr;
                }
                Volatile.Write(ref _padding, padding);

                if (free > 0)
                {
                    hr = stream.GetBuffer(free, out nint data);
                    if (hr < 0)
                    {
                        return hr;
                    }
                    int real;
                    try
                    {
                        real = _stream.Read(new Span<float>((void*)data, free * channels));
                    }
                    catch
                    {
                        _ = stream.ReleaseBuffer(free, silent: true);
                        throw;
                    }
                    hr = stream.ReleaseBuffer(free, silent: false);
                    if (hr < 0)
                    {
                        return hr;
                    }
                    Volatile.Write(ref _framesWritten, _framesWritten + free);
                    Volatile.Write(ref _framesWithAudio, _framesWithAudio + real);
                }

                if (++sinceClock >= ClockSampleInterval)
                {
                    sinceClock = 0;
                    if (stream.GetClockPosition(out ulong position, out ulong qpc) == HResults.Ok)
                    {
                        _clock.Add((long)position, (long)qpc);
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

    private void SetState(OutputState state)
    {
        if (_state == (int)state)
        {
            return;
        }
        _state = (int)state;
        _owner.OnOutputState(_spec, state);
    }

    private void Report(string message, int hresult)
    {
        _lastError = message;
        // The same failure repeats on every retry while a monitor sleeps: report it once, then every 30 s.
        long now = Stopwatch.GetTimestamp();
        if (message == _lastReported && Stopwatch.GetElapsedTime(_lastReportedAt, now).TotalSeconds < 30)
        {
            return;
        }
        _lastReported = message;
        _lastReportedAt = now;
        _owner.OnError(_spec.Id, message, hresult, willRetry: true);
    }
}
