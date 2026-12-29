namespace Pseudophonic.Audio.Windows;

/// <summary>The physical kind of an endpoint, as Windows reports it (EndpointFormFactor).</summary>
public enum EndpointFormFactor
{
    RemoteNetworkDevice = 0,
    Speakers = 1,
    LineLevel = 2,
    Headphones = 3,
    Microphone = 4,
    Headset = 5,
    Handset = 6,
    UnknownDigitalPassthrough = 7,
    Spdif = 8,

    /// <summary>HDMI or DisplayPort audio, which is what a monitor's speakers appear as.</summary>
    DigitalAudioDisplayDevice = 9,
    Unknown = 10,
}

/// <summary>One active Windows render (playback) endpoint.</summary>
public sealed record AudioEndpointInfo
{
    /// <summary>The stable Windows endpoint id. Use it as <c>OutputSpec.Id</c> or as the session source id.</summary>
    public required string Id { get; init; }

    /// <summary>Full name as shown in the Windows sound settings, for example "AOC I2757 (NVIDIA High Definition Audio)".</summary>
    public required string FriendlyName { get; init; }

    /// <summary>Short endpoint name without the adapter, for example "AOC I2757".</summary>
    public string Description { get; init; } = "";

    /// <summary>Name of the adapter the endpoint belongs to, for example "NVIDIA High Definition Audio".</summary>
    public string InterfaceName { get; init; } = "";

    public EndpointFormFactor FormFactor { get; init; } = EndpointFormFactor.Unknown;

    /// <summary>Channel count of the shared-mode mix format. Zero when the format could not be read.</summary>
    public int Channels { get; init; }

    /// <summary>Speaker mask of the mix format (WAVEFORMATEXTENSIBLE dwChannelMask).</summary>
    public uint ChannelMask { get; init; }

    /// <summary>Sample rate of the shared-mode mix format. Zero when the format could not be read.</summary>
    public int SampleRate { get; init; }

    public int BitsPerSample { get; init; }

    /// <summary>True when this is the default playback device (console role).</summary>
    public bool IsDefault { get; init; }

    /// <summary>True when this is the default communications playback device.</summary>
    public bool IsDefaultCommunications { get; init; }

    /// <summary>True when this looks like a VB-Audio virtual cable playback endpoint ("CABLE Input").</summary>
    public bool IsVirtualCable { get; init; }

    /// <summary>
    /// True when this is a virtual cable whose mix format is 5.1. When false for the cable, the app should
    /// tell the user to configure "CABLE Input" as 5.1 Surround in the Windows sound control panel.
    /// </summary>
    public bool IsVirtualCableSurround => IsVirtualCable && Channels == 6;
}

/// <summary>What happened to the set of audio devices.</summary>
public enum DeviceChangeKind
{
    Added,
    Removed,
    StateChanged,
    DefaultChanged,
    FormatChanged,
}

public sealed class DeviceChangedEventArgs : EventArgs
{
    public DeviceChangedEventArgs(DeviceChangeKind kind, string? deviceId)
    {
        Kind = kind;
        DeviceId = deviceId;
    }

    public DeviceChangeKind Kind { get; }

    /// <summary>The endpoint concerned. Null when the default device changed to "none".</summary>
    public string? DeviceId { get; }
}

/// <summary>
/// Lists playback devices and reports changes. Implemented by <see cref="WasapiDeviceCatalogue"/>;
/// the app can substitute a fake for tests.
/// </summary>
public interface IAudioDeviceCatalogue : IDisposable
{
    /// <summary>All active render endpoints. Safe to call from any thread, including a UI thread.</summary>
    IReadOnlyList<AudioEndpointInfo> GetRenderEndpoints();

    /// <summary>The first VB-Audio virtual cable playback endpoint, or null when none is installed or active.</summary>
    AudioEndpointInfo? FindVirtualCable();

    /// <summary>
    /// Raised on a thread-pool thread when devices are added, removed, change state, format or default.
    /// Several events usually arrive in a burst, so handlers should debounce before re-reading the list.
    /// </summary>
    event EventHandler<DeviceChangedEventArgs>? DevicesChanged;
}
