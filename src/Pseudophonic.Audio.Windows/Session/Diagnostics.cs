using System.Globalization;
using System.Text;
using Pseudophonic.Core;

namespace Pseudophonic.Audio.Windows;

/// <summary>A point-in-time picture of a session, for the log file and for the hardware drift investigation.</summary>
public sealed record SessionDiagnostics
{
    public DateTimeOffset TakenAt { get; init; }

    public SessionState State { get; init; }

    /// <summary>Time since <c>Start</c> was called.</summary>
    public TimeSpan Uptime { get; init; }

    public VolumeMode ConfiguredVolumeMode { get; init; }

    /// <summary>The mode in force after resolving <see cref="VolumeMode.Auto"/>.</summary>
    public VolumeMode EffectiveVolumeMode { get; init; }

    public float MasterGain { get; init; }

    public bool Muted { get; init; }

    /// <summary>How many times the source stream had to be reopened.</summary>
    public long SourceRestarts { get; init; }

    public string? LastError { get; init; }

    public long EngineFramesPushed { get; init; }

    public required SourceDiagnostics Source { get; init; }

    public required IReadOnlyList<OutputDiagnostics> Outputs { get; init; }
}

public sealed record SourceDiagnostics
{
    public required string DeviceId { get; init; }

    public string? Name { get; init; }

    public int SampleRate { get; init; }

    public int Channels { get; init; }

    public uint ChannelMask { get; init; }

    public IReadOnlyList<Speaker> Layout { get; init; } = [];

    /// <summary>The device mix format as Windows describes it.</summary>
    public string MixFormat { get; init; } = "";

    public bool EventDriven { get; init; }

    public long Packets { get; init; }

    public long Frames { get; init; }

    public long SilentPackets { get; init; }

    public long Discontinuities { get; init; }

    public long TimestampErrors { get; init; }

    /// <summary>Longest time between two packets, which shows capture stalls.</summary>
    public double LongestGapMs { get; init; }

    /// <summary>Source sample rate measured against the system performance counter. Null until enough time has passed.</summary>
    public double? MeasuredRateHz { get; init; }

    /// <summary>Deviation of the source clock from nominal, in parts per million.</summary>
    public double? ClockOffsetPpm { get; init; }

    public float EndpointVolumeScalar { get; init; }

    public float EndpointVolumeDb { get; init; }

    public bool EndpointMuted { get; init; }

    /// <summary>True when the driver reports a hardware volume control (IAudioEndpointVolume::QueryHardwareSupport).</summary>
    public bool HardwareVolume { get; init; }
}

public sealed record OutputDiagnostics
{
    public required string DeviceId { get; init; }

    public required string Name { get; init; }

    public OutputState State { get; init; }

    /// <summary>Rate and channel count Pseudophonic feeds the stream.</summary>
    public int SampleRate { get; init; }

    public int Channels { get; init; }

    /// <summary>The device's own mix format, for comparison. Empty when the device has not been opened.</summary>
    public string DeviceMixFormat { get; init; } = "";

    /// <summary>Granted Windows buffer size in frames.</summary>
    public int BufferFrames { get; init; }

    public double BufferMs { get; init; }

    /// <summary>IAudioClient::GetStreamLatency.</summary>
    public double StreamLatencyMs { get; init; }

    /// <summary>Frames queued in the Windows buffer when last looked at.</summary>
    public int CurrentPaddingFrames { get; init; }

    /// <summary>IAudioClock::GetFrequency.</summary>
    public ulong ClockFrequency { get; init; }

    /// <summary>
    /// The device's real playback rate, from IAudioClock::GetPosition against the performance counter
    /// since the stream settled. Null until at least five seconds have been observed.
    /// </summary>
    public double? MeasuredRateHz { get; init; }

    /// <summary>Deviation of the device clock from nominal, in parts per million. Compare between outputs to see drift.</summary>
    public double? ClockOffsetPpm { get; init; }

    /// <summary>Length of the observation behind <see cref="MeasuredRateHz"/>.</summary>
    public double ClockObservedSeconds { get; init; }

    public long Wakeups { get; init; }

    public long EventTimeouts { get; init; }

    public long FramesWritten { get; init; }

    /// <summary>Frames for which the engine had real audio (the rest were silence fill).</summary>
    public long FramesWithAudio { get; init; }

    public long StreamRestarts { get; init; }

    public string? LastError { get; init; }

    /// <summary>The engine's own view of this output. Null when the engine is not running.</summary>
    public OutputStats? Engine { get; init; }
}

/// <summary>Renders diagnostics as plain text for a log file.</summary>
public static class DiagnosticsFormatter
{
    public static string Format(SessionDiagnostics d)
    {
        StringWriter writer = new(new StringBuilder(2048), CultureInfo.InvariantCulture);
        Write(writer, d);
        return writer.ToString();
    }

    public static void Write(TextWriter writer, SessionDiagnostics d)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        writer.WriteLine(string.Create(inv, $"Pseudophonic diagnostics at {d.TakenAt:yyyy-MM-dd HH:mm:ss zzz}"));
        writer.WriteLine(string.Create(inv, $"Session: {d.State}, up {d.Uptime.TotalSeconds:F1} s, source restarts {d.SourceRestarts}, engine frames pushed {d.EngineFramesPushed}"));
        writer.WriteLine(string.Create(inv, $"Volume: mode {d.ConfiguredVolumeMode} (effective {d.EffectiveVolumeMode}), master gain {d.MasterGain:F3}, muted {YesNo(d.Muted)}"));
        if (d.LastError != null)
        {
            writer.WriteLine($"Last error: {d.LastError}");
        }

        SourceDiagnostics s = d.Source;
        writer.WriteLine();
        writer.WriteLine($"Source: {s.Name ?? "(not open)"}");
        writer.WriteLine($"  id: {s.DeviceId}");
        writer.WriteLine(string.Create(inv, $"  capture format: {s.SampleRate} Hz, {s.Channels} ch, mask 0x{s.ChannelMask:X} [{string.Join(", ", s.Layout)}]"));
        writer.WriteLine($"  device mix format: {s.MixFormat}");
        writer.WriteLine(string.Create(inv, $"  capture: {(s.EventDriven ? "event-driven" : "polled")}, packets {s.Packets}, frames {s.Frames}, silent packets {s.SilentPackets}, discontinuities {s.Discontinuities}, timestamp errors {s.TimestampErrors}, longest gap {s.LongestGapMs:F1} ms"));
        writer.WriteLine(string.Create(inv, $"  clock: {Rate(s.MeasuredRateHz, s.ClockOffsetPpm)}"));
        writer.WriteLine(string.Create(inv, $"  endpoint volume: {s.EndpointVolumeScalar * 100:F0}% ({s.EndpointVolumeDb:F1} dB), muted {YesNo(s.EndpointMuted)}, hardware volume {YesNo(s.HardwareVolume)}"));

        foreach (OutputDiagnostics o in d.Outputs)
        {
            writer.WriteLine();
            writer.WriteLine($"Output: {o.Name} ({o.State})");
            writer.WriteLine($"  id: {o.DeviceId}");
            writer.WriteLine(string.Create(inv, $"  stream format: {o.SampleRate} Hz, {o.Channels} ch float; device mix format: {(o.DeviceMixFormat.Length == 0 ? "unknown" : o.DeviceMixFormat)}"));
            writer.WriteLine(string.Create(inv, $"  buffer: {o.BufferFrames} frames ({o.BufferMs:F1} ms), stream latency {o.StreamLatencyMs:F1} ms, current padding {o.CurrentPaddingFrames} frames"));
            writer.WriteLine(string.Create(inv, $"  clock: frequency {o.ClockFrequency}, {Rate(o.MeasuredRateHz, o.ClockOffsetPpm)} over {o.ClockObservedSeconds:F0} s"));
            writer.WriteLine(string.Create(inv, $"  render: wake-ups {o.Wakeups}, event time-outs {o.EventTimeouts}, frames written {o.FramesWritten}, with audio {o.FramesWithAudio}, stream restarts {o.StreamRestarts}"));
            if (o.Engine is { } e)
            {
                writer.WriteLine(string.Create(inv, $"  engine: buffered {e.BufferedMs:F1} ms, rate ratio {e.RateRatio:F6}, estimated drift {e.EstimatedDriftPpm:F1} ppm, underruns {e.Underruns}, overruns {e.Overruns}, frames read {e.FramesRead}"));
            }
            if (o.LastError != null)
            {
                writer.WriteLine($"  last error: {o.LastError}");
            }
        }

        List<OutputDiagnostics> measured = d.Outputs.Where(o => o.ClockOffsetPpm.HasValue).ToList();
        if (measured.Count >= 2)
        {
            double min = measured.Min(o => o.ClockOffsetPpm!.Value);
            double max = measured.Max(o => o.ClockOffsetPpm!.Value);
            writer.WriteLine();
            writer.WriteLine(string.Create(inv, $"Output clock spread: {max - min:F1} ppm between the fastest and slowest output ({(max - min) * 3.6:F1} ms of drift per hour if uncorrected)"));
        }
    }

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Rate(double? hz, double? ppm)
    {
        return hz.HasValue && ppm.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"measured {hz.Value:F3} Hz ({ppm.Value:+0.0;-0.0;0.0} ppm against the system clock)")
            : "not measured yet";
    }
}
