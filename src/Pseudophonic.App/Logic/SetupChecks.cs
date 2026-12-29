using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App;

/// <summary>What the set-up wizard needs to know about VB-CABLE and the Windows default device.</summary>
/// <param name="Cable">The cable device Pseudophonic would capture, or null when VB-CABLE is not installed.</param>
/// <param name="CableIsDefault">True when that device is the Windows default playback device.</param>
/// <param name="CableIsSurround">True when it is set to 5.1.</param>
/// <param name="DefaultDeviceName">Name of the current Windows default playback device, or null when there is none.</param>
public sealed record CableCheck(AudioEndpointInfo? Cable, bool CableIsDefault, bool CableIsSurround, string? DefaultDeviceName)
{
    public bool Installed => Cable != null;

    /// <summary>True when nothing on the Windows side needs changing.</summary>
    public bool AllGood => Installed && CableIsDefault && CableIsSurround;

    /// <summary>Channels the cable is set to, or zero.</summary>
    public int CableChannels => Cable?.Channels ?? 0;

    /// <summary>The name to tell the user to look for in the Windows sound settings.</summary>
    public string CableName => Cable?.FriendlyName ?? "Speakers (VB-Audio Virtual Cable)";
}

public static class SetupChecks
{
    public const string VbCableUrl = "https://www.vb-cable.com";

    /// <summary>The credit VB-Audio asks for wherever VB-CABLE is recommended.</summary>
    public const string VbCableCredit = "VB-CABLE is a donationware, all participations are welcome.";

    public static CableCheck Evaluate(IReadOnlyList<AudioEndpointInfo> endpoints, string? configuredSourceId = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        AudioEndpointInfo? cable = DeviceClassifier.ResolveSource(endpoints, configuredSourceId);
        if (cable != null && !DeviceClassifier.IsSourceCandidate(cable))
        {
            // A configured source that is not a virtual cable (someone chose their own) still counts.
            cable = DeviceClassifier.FindDefaultSource(endpoints) ?? cable;
        }

        AudioEndpointInfo? defaultDevice = endpoints.FirstOrDefault(e => e.IsDefault);
        return new CableCheck(
            cable,
            cable is { IsDefault: true },
            cable is { Channels: 6 },
            defaultDevice?.FriendlyName);
    }
}
