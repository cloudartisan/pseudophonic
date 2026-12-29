using System.Runtime.InteropServices;
using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Audio.Windows.Streams;

/// <summary>
/// Loopback capture of everything played to one render endpoint, delivered as 32-bit float in the
/// endpoint's own channel layout and rate. Optionally keeps a silent render stream running on the
/// same endpoint, because loopback delivers no packets while nothing is playing.
/// </summary>
internal sealed class LoopbackStream : IDisposable
{
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private AutoResetEvent? _event;
    private IAudioClient? _keepAliveClient;
    private IAudioRenderClient? _keepAliveRender;
    private int _keepAliveBufferFrames;
    private bool _started;

    private LoopbackStream()
    {
    }

    public AudioFormat Format { get; private set; }

    /// <summary>The device mix format as reported, before any conversion to float.</summary>
    public AudioFormat MixFormat { get; private set; }

    public int BufferFrames { get; private set; }

    /// <summary>False when the system refused event-driven loopback and the stream is polled instead.</summary>
    public bool EventDriven => _event != null;

    public IAudioCaptureClient Capture => _capture!;

    public static LoopbackStream Open(IMMDevice device, bool keepAlive)
    {
        LoopbackStream stream = new();
        try
        {
            try
            {
                stream.OpenCapture(device, eventDriven: true);
            }
            catch (AudioDeviceException)
            {
                // Event-driven loopback needs Windows 10 1703. Fall back to polling with a fresh client.
                stream.ReleaseCapture();
                stream.OpenCapture(device, eventDriven: false);
            }
            if (keepAlive)
            {
                stream.OpenKeepAlive(device);
            }
            int hr = stream._client!.Start();
            HResults.Check(hr, "Starting loopback capture");
            stream._started = true;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private unsafe void OpenCapture(IMMDevice device, bool eventDriven)
    {
        _client = Com.ActivateAudioClient(device);
        int hr = _client.GetMixFormat(out nint mixPointer);
        HResults.Check(hr, "Reading the source mix format");
        try
        {
            MixFormat = AudioFormat.Parse(mixPointer);
            Format = MixFormat with { BitsPerSample = 32, IsFloat = true };
            uint flags = Native.StreamFlagsLoopback;
            if (eventDriven)
            {
                flags |= Native.StreamFlagsEventCallback;
            }
            WaveFormatExtensible floatFormat = AudioFormat.BuildFloat(MixFormat.SampleRate, MixFormat.Channels, MixFormat.ChannelMask);
            nint formatPointer = mixPointer;
            if (!MixFormat.IsFloat32)
            {
                // Rare: the engine mixes in an integer format. Ask Windows to convert to float.
                formatPointer = (nint)(&floatFormat);
                flags |= Native.StreamFlagsAutoConvertPcm | Native.StreamFlagsSrcDefaultQuality;
            }
            const long Duration = 2_000_000; // 200 ms of capture buffer.
            hr = _client.Initialize(Native.ShareModeShared, flags, Duration, 0, formatPointer, 0);
            if (HResults.IsBufferRequestRejected(hr))
            {
                // Some drivers refuse an explicit buffer size. Ask for the default on a fresh client,
                // because a client is not reliably reusable after a failed Initialize.
                Com.Release(ref _client);
                _client = Com.ActivateAudioClient(device);
                hr = _client.Initialize(Native.ShareModeShared, flags, 0, 0, formatPointer, 0);
            }
            HResults.Check(hr, $"Initialising loopback capture ({MixFormat})");
        }
        finally
        {
            Marshal.FreeCoTaskMem(mixPointer);
        }

        hr = _client.GetBufferSize(out uint bufferFrames);
        HResults.Check(hr, "Reading the capture buffer size");
        BufferFrames = (int)bufferFrames;

        if (eventDriven)
        {
            _event = new AutoResetEvent(false);
            hr = _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
            HResults.Check(hr, "Setting the capture event handle");
        }

        hr = _client.GetService(Native.IidIAudioCaptureClient, out nint capturePointer);
        HResults.Check(hr, "Getting the capture client");
        _capture = Com.Wrap<IAudioCaptureClient>(capturePointer);
    }

    private void OpenKeepAlive(IMMDevice device)
    {
        _keepAliveClient = Com.ActivateAudioClient(device);
        int hr = _keepAliveClient.GetMixFormat(out nint mixPointer);
        HResults.Check(hr, "Reading the source mix format");
        try
        {
            hr = _keepAliveClient.Initialize(Native.ShareModeShared, 0, 1_000_000, 0, mixPointer, 0);
            HResults.Check(hr, "Initialising the silent keep-alive stream");
        }
        finally
        {
            Marshal.FreeCoTaskMem(mixPointer);
        }
        hr = _keepAliveClient.GetBufferSize(out uint frames);
        HResults.Check(hr, "Reading the keep-alive buffer size");
        _keepAliveBufferFrames = (int)frames;
        hr = _keepAliveClient.GetService(Native.IidIAudioRenderClient, out nint renderPointer);
        HResults.Check(hr, "Getting the keep-alive render client");
        _keepAliveRender = Com.Wrap<IAudioRenderClient>(renderPointer);
        HResults.Check(FeedKeepAlive(), "Priming the keep-alive stream");
        hr = _keepAliveClient.Start();
        HResults.Check(hr, "Starting the keep-alive stream");
    }

    /// <summary>
    /// Waits until a packet is probably ready. The wait is short even when event-driven, so callers
    /// must always poll <see cref="Capture"/> afterwards; that also covers drivers that never signal.
    /// </summary>
    public void Wait(int timeoutMs)
    {
        if (_event != null)
        {
            _event.WaitOne(timeoutMs);
        }
        else
        {
            Thread.Sleep(Math.Min(timeoutMs, 5));
        }
    }

    /// <summary>Tops the keep-alive stream up with silence. Returns a failure HRESULT when the device has gone.</summary>
    public int FeedKeepAlive()
    {
        if (_keepAliveClient == null)
        {
            return HResults.Ok;
        }
        int hr = _keepAliveClient.GetCurrentPadding(out uint padding);
        if (hr < 0)
        {
            return hr;
        }
        int free = _keepAliveBufferFrames - (int)padding;
        if (free <= 0)
        {
            return HResults.Ok;
        }
        hr = _keepAliveRender!.GetBuffer((uint)free, out _);
        return hr < 0 ? hr : _keepAliveRender.ReleaseBuffer((uint)free, Native.BufferFlagsSilent);
    }

    private void ReleaseCapture()
    {
        Com.Release(ref _capture);
        Com.Release(ref _client);
        _event?.Dispose();
        _event = null;
    }

    public void Dispose()
    {
        try
        {
            if (_started)
            {
                _ = _client?.Stop();
            }
            _ = _keepAliveClient?.Stop();
        }
        catch (Exception)
        {
            // The device may already have gone.
        }
        _started = false;
        Com.Release(ref _keepAliveRender);
        Com.Release(ref _keepAliveClient);
        ReleaseCapture();
    }
}
