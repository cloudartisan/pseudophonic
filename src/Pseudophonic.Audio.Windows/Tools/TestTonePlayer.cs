using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;

namespace Pseudophonic.Audio.Windows;

public enum TestSignalKind
{
    /// <summary>A sine tone with soft edges.</summary>
    Tone,

    /// <summary>A short sharp tick, the same one <see cref="AudioSession.PlayAlignmentClick"/> uses.</summary>
    Click,
}

/// <summary>What <see cref="TestTonePlayer"/> should play.</summary>
public sealed record TestSignal
{
    public TestSignalKind Kind { get; init; } = TestSignalKind.Tone;

    /// <summary>Tone pitch. Ignored for clicks.</summary>
    public double FrequencyHz { get; init; } = 440;

    /// <summary>Tone length. Ignored for clicks.</summary>
    public double DurationMs { get; init; } = 600;

    /// <summary>Peak level relative to full scale. Kept quiet by default; values above 0 are treated as 0.</summary>
    public double LevelDb { get; init; } = -20;

    /// <summary>How many times the signal is played.</summary>
    public int Repeat { get; init; } = 1;

    /// <summary>Silence between repeats.</summary>
    public double GapMs { get; init; } = 400;

    public static TestSignal DefaultTone { get; } = new();

    public static TestSignal DefaultClick { get; } = new() { Kind = TestSignalKind.Click, LevelDb = -12, Repeat = 3 };
}

/// <summary>
/// Plays a short test signal straight to one endpoint, bypassing the engine. Used by the set-up wizard
/// to answer "which monitor is this?" and to check left and right. The endpoint's own volume applies
/// and is not changed. For the alignment click on all outputs at once, use
/// <see cref="AudioSession.PlayAlignmentClick"/>.
/// </summary>
public static class TestTonePlayer
{
    /// <summary>Plays the signal and completes when it has finished. Runs on its own thread.</summary>
    /// <param name="deviceId">Endpoint id of the render device.</param>
    /// <param name="signal">What to play.</param>
    /// <param name="channel">Zero-based channel of the device mix format (0 is left, 1 is right), or null for all channels.</param>
    /// <param name="cancellationToken">Cuts the signal short.</param>
    /// <exception cref="AudioDeviceException">The device could not be opened or failed while playing.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The device has no such channel.</exception>
    public static Task PlayAsync(string deviceId, TestSignal signal, int? channel = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(signal);
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = Mta.CreateThread(
            () =>
            {
                try
                {
                    PlayCore(deviceId, signal, channel, cancellationToken);
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            },
            "Pseudophonic test tone");
        thread.Start();
        return completion.Task;
    }

    /// <summary>Blocking form of <see cref="PlayAsync"/>.</summary>
    public static void Play(string deviceId, TestSignal signal, int? channel = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(signal);
        Mta.Run(() => PlayCore(deviceId, signal, channel, cancellationToken));
    }

    private static unsafe void PlayCore(string deviceId, TestSignal signal, int? channel, CancellationToken cancellationToken)
    {
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDevice? device = null;
        RenderStream? stream = null;
        try
        {
            device = Com.GetDevice(enumerator, deviceId);
            Com.RequireActive(device, "the device");
            AudioFormat mix = Com.GetMixFormat(device);
            if (channel is { } requested && (requested < 0 || requested >= mix.Channels))
            {
                throw new ArgumentOutOfRangeException(nameof(channel), $"The device has {mix.Channels} channels.");
            }

            int rate = mix.SampleRate;
            int channels = mix.Channels;
            float level = Signals.DbToLinear(Math.Min(signal.LevelDb, 0));
            float[] burst = signal.Kind == TestSignalKind.Click
                ? Signals.BuildClick(rate)
                : Signals.BuildTone(rate, signal.FrequencyHz, Math.Clamp(signal.DurationMs, 10, 10_000));
            int repeat = Math.Clamp(signal.Repeat, 1, 100);
            int gapFrames = (int)(rate * Math.Clamp(signal.GapMs, 0, 10_000) / 1000);
            int leadFrames = rate / 20;
            int period = burst.Length + gapFrames;
            long totalFrames = leadFrames + ((long)period * repeat) - gapFrames + (rate / 10);

            stream = RenderStream.Open(device, rate, channels, mix.ChannelMask, 100, eventDriven: false);
            long written = 0;
            bool started = false;
            while (written < totalFrames && !cancellationToken.IsCancellationRequested)
            {
                HResults.Check(stream.GetFreeFrames(out int free, out _), "Reading the buffer level");
                int frames = (int)Math.Min(free, totalFrames - written);
                if (frames > 0)
                {
                    HResults.Check(stream.GetBuffer(frames, out nint data), "Getting the render buffer");
                    Span<float> buffer = new((void*)data, frames * channels);
                    buffer.Clear();
                    for (int i = 0; i < frames; i++)
                    {
                        long position = written + i - leadFrames;
                        if (position < 0 || position / period >= repeat)
                        {
                            continue;
                        }
                        int index = (int)(position % period);
                        if (index >= burst.Length)
                        {
                            continue;
                        }
                        float value = burst[index] * level;
                        if (channel is { } only)
                        {
                            buffer[(i * channels) + only] = value;
                        }
                        else
                        {
                            buffer.Slice(i * channels, channels).Fill(value);
                        }
                    }
                    HResults.Check(stream.ReleaseBuffer(frames, silent: false), "Releasing the render buffer");
                    written += frames;
                }
                if (!started)
                {
                    HResults.Check(stream.Start(), "Starting the test stream");
                    started = true;
                }
                Thread.Sleep(10);
            }

            // Let what was written play out before the stream is torn down.
            for (int i = 0; i < 50 && !cancellationToken.IsCancellationRequested; i++)
            {
                if (stream.GetFreeFrames(out _, out int padding) < 0 || padding == 0)
                {
                    break;
                }
                Thread.Sleep(10);
            }
        }
        finally
        {
            stream?.Dispose();
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }
}
