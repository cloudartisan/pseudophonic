namespace Pseudophonic.Core;

/// <summary>
/// Source speaker positions. Values are the WAVEFORMATEXTENSIBLE channel mask bits,
/// so a mask can be decoded by testing each value in ascending order.
/// </summary>
public enum Speaker : uint
{
    FrontLeft = 0x1,
    FrontRight = 0x2,
    FrontCentre = 0x4,
    Lfe = 0x8,
    BackLeft = 0x10,
    BackRight = 0x20,
    BackCentre = 0x100,
    SideLeft = 0x200,
    SideRight = 0x400,
}

/// <summary>Format of the captured stream: 32-bit float, interleaved, channels in the listed order.</summary>
public sealed record SourceFormat(int SampleRate, IReadOnlyList<Speaker> Channels);

/// <summary>
/// One physical output device (a monitor's speakers, or any other Windows render endpoint)
/// and where it sits relative to the listener.
/// </summary>
public sealed record OutputSpec
{
    /// <summary>Stable device identifier (the Windows endpoint id).</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Direction of the device centre. 0 is straight ahead, negative is left, positive is right, +/-180 is behind.</summary>
    public double AzimuthDegrees { get; init; }

    /// <summary>Angle between the device's left and right speakers as seen by the listener. Ignored for mono devices.</summary>
    public double WidthDegrees { get; init; } = 20;

    /// <summary>Extra delay for this device, used to line it up with the others by ear. Never negative.</summary>
    public double TrimMs { get; init; }

    public double GainDb { get; init; }

    /// <summary>Sample rate the device stream runs at.</summary>
    public int SampleRate { get; init; } = 48000;

    /// <summary>1 or 2. The engine produces this many interleaved channels for the device.</summary>
    public int Channels { get; init; } = 2;
}

public sealed record EngineOptions
{
    /// <summary>Audio held in each output's buffer when running normally. Sets the added latency.</summary>
    public double TargetBufferMs { get; init; } = 40;

    /// <summary>When the source is plain stereo, derive a centre feed so middle devices are not silent.</summary>
    public bool UpmixStereo { get; init; } = true;

    /// <summary>Level of the LFE channel folded into every output. Small speakers want this low.</summary>
    public double LfeGainDb { get; init; } = -6;

    /// <summary>0 keeps each source channel on its nearest speakers only; 1 spreads it more widely across neighbours.</summary>
    public double Spread { get; init; }

    /// <summary>Largest correction the drift controller may apply, as a fraction of the sample rate.</summary>
    public double MaxRateAdjust { get; init; } = 0.005;
}

/// <summary>
/// The whole signal path between capture and render.
/// One capture thread calls <see cref="Push"/>; each output's render thread calls <see cref="IOutputStream.Read"/>.
/// Those calls must be safe to make concurrently and must not allocate or block.
/// </summary>
public interface ISyncEngine : IDisposable
{
    SourceFormat Source { get; }

    IReadOnlyList<IOutputStream> Outputs { get; }

    /// <summary>Linear gain applied to everything, 0 to 1. Used to follow the Windows volume control.</summary>
    float MasterGain { get; set; }

    bool Muted { get; set; }

    /// <summary>Feed captured audio. Length must be a whole number of source frames.</summary>
    void Push(ReadOnlySpan<float> interleaved);

    EngineStats GetStats();
}

public interface IOutputStream
{
    OutputSpec Spec { get; }

    /// <summary>
    /// Fill the whole buffer with interleaved samples for this device. Always fills it,
    /// with silence where no audio is available. Returns the number of frames that held real audio.
    /// </summary>
    int Read(Span<float> interleaved);

    OutputStats GetStats();
}

public sealed record OutputStats(
    string Id,
    double BufferedMs,
    double RateRatio,
    double EstimatedDriftPpm,
    long Underruns,
    long Overruns,
    long FramesRead);

public sealed record EngineStats(long FramesPushed, IReadOnlyList<OutputStats> Outputs);

public interface ISyncEngineFactory
{
    ISyncEngine Create(SourceFormat source, IReadOnlyList<OutputSpec> outputs, EngineOptions options);
}
