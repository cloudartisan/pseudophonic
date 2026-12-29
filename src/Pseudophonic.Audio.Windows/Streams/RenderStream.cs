using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Audio.Windows.Streams;

/// <summary>
/// A shared-mode 32-bit float render stream on one endpoint. Windows converts the channel count and
/// sample rate to the device mix format (AUTOCONVERTPCM), so any rate and 1..n channels can be fed.
/// Opening throws <see cref="AudioDeviceException"/>; the per-buffer members return HRESULTs so that
/// audio loops never throw.
/// </summary>
internal sealed class RenderStream : IDisposable
{
    private IAudioClient? _client;
    private IAudioRenderClient? _render;
    private IAudioClock? _clock;
    private AutoResetEvent? _event;
    private bool _started;

    private RenderStream()
    {
    }

    public int SampleRate { get; private set; }

    public int Channels { get; private set; }

    public int BufferFrames { get; private set; }

    /// <summary>Stream latency reported by Windows, in 100 ns units.</summary>
    public long LatencyHns { get; private set; }

    /// <summary>Units per second of <see cref="GetClockPosition"/> positions, or zero when there is no clock.</summary>
    public ulong ClockFrequency { get; private set; }

    public bool EventDriven => _event != null;

    public static unsafe RenderStream Open(IMMDevice device, int sampleRate, int channels, uint channelMask, double bufferMs, bool eventDriven)
    {
        RenderStream stream = new() { SampleRate = sampleRate, Channels = channels };
        try
        {
            stream._client = Com.ActivateAudioClient(device);
            WaveFormatExtensible format = AudioFormat.BuildFloat(sampleRate, channels, channelMask);
            uint flags = Native.StreamFlagsAutoConvertPcm | Native.StreamFlagsSrcDefaultQuality;
            if (eventDriven)
            {
                flags |= Native.StreamFlagsEventCallback;
            }
            long duration = (long)(Math.Max(bufferMs, 1) * 10_000);
            int hr = stream._client.Initialize(Native.ShareModeShared, flags, duration, 0, (nint)(&format), 0);
            if (HResults.IsBufferRequestRejected(hr))
            {
                // Some drivers refuse an explicit buffer size. Ask for the default on a fresh client,
                // because a client is not reliably reusable after a failed Initialize.
                Com.Release(ref stream._client);
                stream._client = Com.ActivateAudioClient(device);
                hr = stream._client.Initialize(Native.ShareModeShared, flags, 0, 0, (nint)(&format), 0);
            }
            HResults.Check(hr, $"Initialising the render stream ({sampleRate} Hz, {channels} ch float)");

            hr = stream._client.GetBufferSize(out uint bufferFrames);
            HResults.Check(hr, "Reading the render buffer size");
            stream.BufferFrames = (int)bufferFrames;

            if (stream._client.GetStreamLatency(out long latency) >= 0)
            {
                stream.LatencyHns = latency;
            }

            if (eventDriven)
            {
                stream._event = new AutoResetEvent(false);
                hr = stream._client.SetEventHandle(stream._event.SafeWaitHandle.DangerousGetHandle());
                HResults.Check(hr, "Setting the render event handle");
            }

            hr = stream._client.GetService(Native.IidIAudioRenderClient, out nint renderPointer);
            HResults.Check(hr, "Getting the render client");
            stream._render = Com.Wrap<IAudioRenderClient>(renderPointer);

            // The clock is only used for diagnostics, so its absence is not an error.
            if (stream._client.GetService(Native.IidIAudioClock, out nint clockPointer) >= 0)
            {
                stream._clock = Com.Wrap<IAudioClock>(clockPointer);
                if (stream._clock.GetFrequency(out ulong frequency) >= 0)
                {
                    stream.ClockFrequency = frequency;
                }
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Waits for the device to ask for more audio. Returns false on time-out. Event-driven streams only.</summary>
    public bool WaitForBuffer(int timeoutMs) => _event!.WaitOne(timeoutMs);

    public int Start()
    {
        int hr = _client!.Start();
        _started = hr >= 0;
        return hr;
    }

    /// <summary>Number of frames that can be written now.</summary>
    public int GetFreeFrames(out int freeFrames, out int paddingFrames)
    {
        int hr = _client!.GetCurrentPadding(out uint padding);
        paddingFrames = (int)padding;
        freeFrames = hr >= 0 ? Math.Max(0, BufferFrames - (int)padding) : 0;
        return hr;
    }

    public int GetBuffer(int frames, out nint data) => _render!.GetBuffer((uint)frames, out data);

    public int ReleaseBuffer(int frames, bool silent) => _render!.ReleaseBuffer((uint)frames, silent ? Native.BufferFlagsSilent : 0);

    /// <summary>Writes silence into all free space without touching the buffer memory.</summary>
    public int FillWithSilence()
    {
        int hr = GetFreeFrames(out int free, out _);
        if (hr < 0 || free == 0)
        {
            return hr;
        }
        hr = GetBuffer(free, out _);
        return hr < 0 ? hr : ReleaseBuffer(free, silent: true);
    }

    /// <summary>Reads the device clock. A negative result means no clock or a failed read.</summary>
    public int GetClockPosition(out ulong position, out ulong qpcHns)
    {
        if (_clock == null || ClockFrequency == 0)
        {
            position = 0;
            qpcHns = 0;
            return HResults.Fail;
        }
        return _clock.GetPosition(out position, out qpcHns);
    }

    public void Dispose()
    {
        if (_client != null && _started)
        {
            try
            {
                _ = _client.Stop();
            }
            catch (Exception)
            {
                // The device may already have gone.
            }
            _started = false;
        }
        Com.Release(ref _render);
        Com.Release(ref _clock);
        Com.Release(ref _client);
        _event?.Dispose();
        _event = null;
    }
}
