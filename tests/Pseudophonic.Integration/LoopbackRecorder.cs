using System.Text;
using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;

namespace Pseudophonic.Integration;

/// <summary>
/// Records everything a render endpoint is sent, by loopback, with the time of every packet, so a
/// check can ask "how loud was this output between these two moments" and "when did the click arrive".
/// </summary>
internal sealed class LoopbackRecorder : IDisposable
{
    private readonly string _deviceId;
    private readonly bool _keepAlive;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly object _gate = new();
    private readonly List<Packet> _packets = new();
    private float[] _samples = new float[1 << 20];
    private long _sampleCount;
    private volatile bool _stop;
    private volatile Exception? _failure;

    private LoopbackRecorder(string deviceId, string name, bool keepAlive)
    {
        _deviceId = deviceId;
        _keepAlive = keepAlive;
        Name = name;
        _thread = Mta.CreateThread(Main, $"Recorder: {name}");
    }

    public readonly record struct Packet(long StartFrame, int Frames, long QpcHns, long ArrivalHns, uint Flags);

    public string Name { get; }

    public int Channels { get; private set; }

    public int SampleRate { get; private set; }

    public uint ChannelMask { get; private set; }

    public bool EventDriven { get; private set; }

    public int BufferFrames { get; private set; }

    public string MixFormat { get; private set; } = "";

    public Exception? Failure => _failure;

    public long Frames
    {
        get
        {
            lock (_gate)
            {
                return Channels == 0 ? 0 : _sampleCount / Channels;
            }
        }
    }

    public int PacketCount
    {
        get
        {
            lock (_gate)
            {
                return _packets.Count;
            }
        }
    }

    /// <summary>Opens the endpoint and starts recording. Throws when the endpoint cannot be opened.</summary>
    public static LoopbackRecorder Start(string deviceId, string name, bool keepAlive = true)
    {
        LoopbackRecorder recorder = new(deviceId, name, keepAlive);
        recorder._thread.Start();
        recorder._ready.Wait();
        if (recorder._failure is { } failure)
        {
            recorder._thread.Join();
            throw new InvalidOperationException($"Recorder for '{name}' could not start: {failure.Message}", failure);
        }
        return recorder;
    }

    public void Stop()
    {
        _stop = true;
        if (_thread.IsAlive)
        {
            _thread.Join();
        }
    }

    public void Dispose() => Stop();

    private unsafe void Main()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        LoopbackStream? loopback = null;
        try
        {
            enumerator = Com.CreateEnumerator();
            device = Com.GetDevice(enumerator, _deviceId);
            Com.RequireActive(device, "the device");
            loopback = LoopbackStream.Open(device, _keepAlive);
            Channels = loopback.Format.Channels;
            SampleRate = loopback.Format.SampleRate;
            ChannelMask = loopback.Format.ChannelMask;
            EventDriven = loopback.EventDriven;
            BufferFrames = loopback.BufferFrames;
            MixFormat = loopback.MixFormat.ToString();
            _ready.Set();

            int channels = Channels;
            while (!_stop)
            {
                loopback.Wait(20);
                HResults.Check(loopback.FeedKeepAlive(), "Feeding the keep-alive stream");
                while (true)
                {
                    HResults.Check(loopback.Capture.GetNextPacketSize(out uint next), "Reading the capture packet size");
                    if (next == 0)
                    {
                        break;
                    }
                    int hr = loopback.Capture.GetBuffer(out nint data, out uint count, out uint flags, out _, out ulong qpc);
                    HResults.Check(hr, "Reading a capture packet");
                    if (hr == HResults.AudclntSBufferEmpty || count == 0)
                    {
                        break;
                    }
                    long arrival = Clock.NowHns();
                    int samples = (int)count * channels;
                    lock (_gate)
                    {
                        if (_sampleCount + samples > _samples.Length)
                        {
                            Array.Resize(ref _samples, Math.Max(_samples.Length * 2, (int)(_sampleCount + samples)));
                        }
                        Span<float> target = _samples.AsSpan((int)_sampleCount, samples);
                        if ((flags & Native.BufferFlagsSilent) != 0)
                        {
                            target.Clear();
                        }
                        else
                        {
                            new ReadOnlySpan<float>((void*)data, samples).CopyTo(target);
                        }
                        _packets.Add(new Packet(_sampleCount / channels, (int)count, (long)qpc, arrival, flags));
                        _sampleCount += samples;
                    }
                    HResults.Check(loopback.Capture.ReleaseBuffer(count), "Releasing a capture packet");
                }
            }
        }
        catch (Exception ex)
        {
            _failure = ex;
        }
        finally
        {
            _ready.Set();
            loopback?.Dispose();
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    // ---- Analysis. Everything below may be called while the recorder is still running. ----

    /// <summary>
    /// True when the packet times stamped by Windows look trustworthy; otherwise arrival times are used.
    /// </summary>
    public bool UsesDeviceTimestamps
    {
        get
        {
            lock (_gate)
            {
                return QpcUsable();
            }
        }
    }

    private bool QpcUsable()
    {
        if (_packets.Count == 0)
        {
            return false;
        }
        int bad = 0;
        foreach (Packet p in _packets)
        {
            long lag = p.ArrivalHns - p.QpcHns;
            // A stamp is believable when it is near the moment the packet was read. Loopback packets
            // are stamped with the time the audio is due to be played, which was seen to be 20 to 30 ms
            // after they can be read.
            if (p.QpcHns <= 0 || (p.Flags & Native.BufferFlagsTimestampError) != 0 || lag < -1_500_000 || lag > 20_000_000)
            {
                bad++;
            }
        }
        return bad * 20 <= _packets.Count;
    }

    private long PacketTime(Packet p, bool qpc)
    {
        // An arrival time marks roughly the end of the packet, a device stamp its first frame.
        return qpc ? p.QpcHns : p.ArrivalHns - ((long)p.Frames * 10_000_000 / SampleRate);
    }

    /// <summary>The frame that was captured at the given time. Clamped to what has been recorded.</summary>
    private long FrameAt(long hns, bool qpc)
    {
        if (_packets.Count == 0)
        {
            return 0;
        }
        int low = 0;
        int high = _packets.Count - 1;
        int found = -1;
        // Packet times increase, so search for the last packet that starts at or before the time.
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (PacketTime(_packets[mid], qpc) <= hns)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        if (found < 0)
        {
            return 0;
        }
        Packet p = _packets[found];
        long offset = (hns - PacketTime(p, qpc)) * SampleRate / 10_000_000;
        return p.StartFrame + Math.Min(offset, p.Frames);
    }

    private long TimeOfFrame(long frame, bool qpc)
    {
        int low = 0;
        int high = _packets.Count - 1;
        int found = 0;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (_packets[mid].StartFrame <= frame)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        Packet p = _packets[found];
        return PacketTime(p, qpc) + ((frame - p.StartFrame) * 10_000_000 / SampleRate);
    }

    /// <summary>Mean power per channel between two moments, as dB relative to full scale (-200 for silence).</summary>
    public double[] RmsDb(long fromHns, long toHns)
    {
        lock (_gate)
        {
            bool qpc = QpcUsable();
            long from = FrameAt(fromHns, qpc);
            long to = FrameAt(toHns, qpc);
            double[] sums = new double[Channels];
            for (long frame = from; frame < to; frame++)
            {
                for (int c = 0; c < Channels; c++)
                {
                    double v = _samples[(frame * Channels) + c];
                    sums[c] += v * v;
                }
            }
            double[] result = new double[Channels];
            for (int c = 0; c < Channels; c++)
            {
                result[c] = to > from ? Signals.LinearToDb(Math.Sqrt(sums[c] / (to - from))) : -200;
            }
            return result;
        }
    }

    /// <summary>Power of all channels together between two moments, in dB (-200 for silence).</summary>
    public double TotalDb(long fromHns, long toHns)
    {
        double power = 0;
        foreach (double db in RmsDb(fromHns, toHns))
        {
            if (db > -199)
            {
                power += Math.Pow(10, db / 10);
            }
        }
        return power <= 0 ? -200 : 10 * Math.Log10(power);
    }

    /// <summary>Largest absolute sample between two moments, linear.</summary>
    public double Peak(long fromHns, long toHns)
    {
        lock (_gate)
        {
            bool qpc = QpcUsable();
            long from = FrameAt(fromHns, qpc) * Channels;
            long to = FrameAt(toHns, qpc) * Channels;
            double peak = 0;
            for (long i = from; i < to; i++)
            {
                peak = Math.Max(peak, Math.Abs(_samples[i]));
            }
            return peak;
        }
    }

    /// <summary>
    /// The time at which the signal first reaches the given fraction of its peak between two moments,
    /// or null when the window holds nothing above the floor.
    /// </summary>
    public long? FirstArrival(long fromHns, long toHns, double fractionOfPeak = 0.25, double floor = 1e-4, bool? deviceStamps = null)
    {
        lock (_gate)
        {
            bool qpc = deviceStamps ?? QpcUsable();
            long from = FrameAt(fromHns, qpc);
            long to = FrameAt(toHns, qpc);
            double peak = 0;
            for (long i = from * Channels; i < to * Channels; i++)
            {
                peak = Math.Max(peak, Math.Abs(_samples[i]));
            }
            if (peak < floor)
            {
                return null;
            }
            double threshold = peak * fractionOfPeak;
            for (long frame = from; frame < to; frame++)
            {
                for (int c = 0; c < Channels; c++)
                {
                    if (Math.Abs(_samples[(frame * Channels) + c]) >= threshold)
                    {
                        return TimeOfFrame(frame, qpc);
                    }
                }
            }
            return null;
        }
    }

    /// <summary>One line describing how the capture itself behaved.</summary>
    public string Describe()
    {
        lock (_gate)
        {
            int silent = 0;
            int discontinuities = 0;
            int timestampErrors = 0;
            long longestGap = 0;
            List<long> lags = new();
            for (int i = 0; i < _packets.Count; i++)
            {
                Packet p = _packets[i];
                silent += (p.Flags & Native.BufferFlagsSilent) != 0 ? 1 : 0;
                // The first packet after a start is always flagged as a discontinuity.
                discontinuities += i > 0 && (p.Flags & Native.BufferFlagsDataDiscontinuity) != 0 ? 1 : 0;
                timestampErrors += (p.Flags & Native.BufferFlagsTimestampError) != 0 ? 1 : 0;
                lags.Add(p.ArrivalHns - p.QpcHns);
                if (i > 0)
                {
                    longestGap = Math.Max(longestGap, p.ArrivalHns - _packets[i - 1].ArrivalHns);
                }
            }
            lags.Sort();
            string lag = lags.Count == 0 ? "n/a" : $"{Fmt.N(Clock.Ms(lags[0]))}/{Fmt.N(Clock.Ms(lags[lags.Count / 2]))}/{Fmt.N(Clock.Ms(lags[^1]))} ms";
            long frames = Channels == 0 ? 0 : _sampleCount / Channels;
            StringBuilder text = new();
            text.Append($"{Name}: {MixFormat}; {(EventDriven ? "event-driven" : "polled")}; buffer {BufferFrames} frames; ");
            text.Append($"{_packets.Count} packets, {frames} frames ({Fmt.N(SampleRate == 0 ? 0 : frames / (double)SampleRate, "F2")} s); ");
            text.Append($"{silent} silent, {discontinuities} discontinuities, {timestampErrors} timestamp errors; ");
            text.Append($"longest gap {Fmt.N(Clock.Ms(longestGap))} ms; read lag min/median/max {lag}; ");
            text.Append($"time base: {(QpcUsable() ? "device stamps" : "arrival times")}");
            if (_failure is { } failure)
            {
                text.Append($"; FAILED: {failure.Message}");
            }
            return text.ToString();
        }
    }

    /// <summary>Saves the recording as a 16-bit PCM WAV file.</summary>
    public void WriteWav(string path)
    {
        float[] samples;
        long count;
        lock (_gate)
        {
            samples = _samples;
            count = _sampleCount;
        }
        if (Channels == 0)
        {
            return;
        }
        using FileStream file = File.Create(path);
        using BinaryWriter writer = new(file);
        int dataBytes = (int)count * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)Channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * Channels * 2);
        writer.Write((short)(Channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        for (long i = 0; i < count; i++)
        {
            writer.Write((short)Math.Clamp((int)MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue));
        }
    }
}
