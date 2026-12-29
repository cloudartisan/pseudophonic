using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;

namespace Pseudophonic.Audio.Windows;

/// <summary>Levels seen on a render endpoint over a short time.</summary>
/// <param name="SampleRate">Rate of the endpoint's mix format.</param>
/// <param name="Channels">Channel count of the endpoint's mix format.</param>
/// <param name="Frames">Frames captured.</param>
/// <param name="Packets">Capture packets received.</param>
/// <param name="RmsDb">RMS level per channel relative to full scale; -200 for digital silence.</param>
/// <param name="PeakDb">Peak level per channel relative to full scale; -200 for digital silence.</param>
/// <param name="FirstSoundMs">Time from the start of the measurement to the first sample above -60 dB on any channel, or null when there was none.</param>
public sealed record LoopbackMeasurement(
    int SampleRate,
    int Channels,
    long Frames,
    long Packets,
    IReadOnlyList<double> RmsDb,
    IReadOnlyList<double> PeakDb,
    double? FirstSoundMs);

/// <summary>
/// Listens to what a render endpoint is being sent (by loopback) and measures its level. Lets a test
/// harness confirm that audio really arrives at each output, without microphones.
/// </summary>
public static class LoopbackProbe
{
    /// <summary>Captures the endpoint for the given time and returns the levels seen. Blocks for that long.</summary>
    /// <exception cref="AudioDeviceException">The device could not be opened or failed during the measurement.</exception>
    public static LoopbackMeasurement Measure(string deviceId, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return Mta.Run(() => MeasureCore(deviceId, duration, cancellationToken));
    }

    private static unsafe LoopbackMeasurement MeasureCore(string deviceId, TimeSpan duration, CancellationToken cancellationToken)
    {
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDevice? device = null;
        LoopbackStream? loopback = null;
        try
        {
            device = Com.GetDevice(enumerator, deviceId);
            Com.RequireActive(device, "the device");
            loopback = LoopbackStream.Open(device, keepAlive: true);
            int channels = loopback.Format.Channels;
            int rate = loopback.Format.SampleRate;
            double[] sumSquares = new double[channels];
            double[] peaks = new double[channels];
            long frames = 0;
            long packets = 0;
            long firstSoundFrame = -1;
            long targetFrames = (long)(duration.TotalSeconds * rate);
            long deadline = Environment.TickCount64 + (long)duration.TotalMilliseconds + 2000;

            while (frames < targetFrames && Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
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
                    int hr = loopback.Capture.GetBuffer(out nint data, out uint count, out uint flags, out _, out _);
                    HResults.Check(hr, "Reading a capture packet");
                    if (hr == HResults.AudclntSBufferEmpty || count == 0)
                    {
                        break;
                    }
                    if ((flags & Native.BufferFlagsSilent) == 0)
                    {
                        ReadOnlySpan<float> samples = new((void*)data, (int)count * channels);
                        for (int i = 0; i < (int)count; i++)
                        {
                            for (int c = 0; c < channels; c++)
                            {
                                double value = Math.Abs(samples[(i * channels) + c]);
                                sumSquares[c] += value * value;
                                if (value > peaks[c])
                                {
                                    peaks[c] = value;
                                }
                                if (value > 0.001 && firstSoundFrame < 0)
                                {
                                    firstSoundFrame = frames + i;
                                }
                            }
                        }
                    }
                    frames += count;
                    packets++;
                    HResults.Check(loopback.Capture.ReleaseBuffer(count), "Releasing a capture packet");
                }
            }

            double[] rms = new double[channels];
            double[] peak = new double[channels];
            for (int c = 0; c < channels; c++)
            {
                rms[c] = Signals.LinearToDb(frames > 0 ? Math.Sqrt(sumSquares[c] / frames) : 0);
                peak[c] = Signals.LinearToDb(peaks[c]);
            }
            double? firstSoundMs = firstSoundFrame >= 0 ? firstSoundFrame * 1000.0 / rate : null;
            return new LoopbackMeasurement(rate, channels, frames, packets, rms, peak, firstSoundMs);
        }
        finally
        {
            loopback?.Dispose();
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }
}
