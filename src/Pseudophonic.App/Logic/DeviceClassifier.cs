using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App;

/// <summary>Decides what each playback device is for: the source to capture, a likely monitor, or neither.</summary>
public static class DeviceClassifier
{
    private static readonly string[] DisplayAdapterHints =
    [
        "NVIDIA High Definition Audio",
        "AMD High Definition Audio",
        "ATI High Definition Audio",
        "ATI HDMI",
        "Intel(R) Display Audio",
        "Intel Display Audio",
        "HDMI",
        "DisplayPort",
        "Display Audio",
    ];

    /// <summary>
    /// True for the VB-CABLE "CABLE In 16 Ch" device. Current VB-CABLE packs install it beside the normal
    /// device. It cannot be set to 5.1 in Windows, so Pseudophonic never uses it as a source or an output.
    /// </summary>
    public static bool IsSixteenChannelCable(AudioEndpointInfo endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsVirtualCable)
        {
            return false;
        }

        return endpoint.Channels == 16
            || ContainsAny(endpoint.FriendlyName, "16 Ch", "16Ch", "16-Ch")
            || ContainsAny(endpoint.Description, "16 Ch", "16Ch", "16-Ch");
    }

    /// <summary>True when the device can be captured from: a virtual cable other than the 16 channel one.</summary>
    public static bool IsSourceCandidate(AudioEndpointInfo endpoint) =>
        endpoint.IsVirtualCable && !IsSixteenChannelCable(endpoint);

    /// <summary>
    /// The device to capture when the user has not chosen one. Current VB-CABLE drivers call it
    /// "Speakers (VB-Audio Virtual Cable)" and older ones "CABLE Input (VB-Audio Virtual Cable)".
    /// Either is preferred over the extra cables (CABLE-A, CABLE-B) of the paid packs.
    /// </summary>
    public static AudioEndpointInfo? FindDefaultSource(IEnumerable<AudioEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        AudioEndpointInfo? best = null;
        int bestScore = -1;
        foreach (AudioEndpointInfo endpoint in endpoints)
        {
            if (!IsSourceCandidate(endpoint))
            {
                continue;
            }

            int score = 0;
            if (endpoint.Description.StartsWith("Speakers", StringComparison.OrdinalIgnoreCase)
                || endpoint.FriendlyName.StartsWith("Speakers", StringComparison.OrdinalIgnoreCase)
                || ContainsAny(endpoint.FriendlyName, "CABLE Input")
                || ContainsAny(endpoint.Description, "CABLE Input"))
            {
                score += 4;
            }

            if (endpoint.IsDefault)
            {
                score += 2;
            }

            if (endpoint.IsVirtualCableSurround)
            {
                score += 1;
            }

            if (score > bestScore)
            {
                best = endpoint;
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>
    /// The source to use: the configured one when it is present, otherwise the best cable found.
    /// Null when there is nothing to capture from.
    /// </summary>
    public static AudioEndpointInfo? ResolveSource(IReadOnlyList<AudioEndpointInfo> endpoints, string? configuredId)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (!string.IsNullOrWhiteSpace(configuredId))
        {
            foreach (AudioEndpointInfo endpoint in endpoints)
            {
                if (SameId(endpoint.Id, configuredId))
                {
                    return endpoint;
                }
            }
        }

        return FindDefaultSource(endpoints);
    }

    /// <summary>True when the device may be played on: anything that is not a virtual cable.</summary>
    public static bool IsOutputCandidate(AudioEndpointInfo endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return !endpoint.IsVirtualCable;
    }

    /// <summary>Devices offered as outputs, in the order Windows lists them.</summary>
    public static IReadOnlyList<AudioEndpointInfo> OutputCandidates(IEnumerable<AudioEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return [.. endpoints.Where(IsOutputCandidate)];
    }

    /// <summary>
    /// True when the device looks like a monitor's built-in speakers: Windows reports it as HDMI or
    /// DisplayPort audio, or it belongs to a graphics card's audio adapter.
    /// </summary>
    public static bool LooksLikeMonitor(AudioEndpointInfo endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!IsOutputCandidate(endpoint))
        {
            return false;
        }

        if (endpoint.FormFactor == EndpointFormFactor.DigitalAudioDisplayDevice)
        {
            return true;
        }

        // "NVIDIA Virtual Audio Device" and "NVIDIA Broadcast" are not monitors.
        if (ContainsAny(endpoint.InterfaceName, "Virtual", "Broadcast") || ContainsAny(endpoint.FriendlyName, "Virtual Audio", "Broadcast"))
        {
            return false;
        }

        return ContainsAny(endpoint.InterfaceName, DisplayAdapterHints) || ContainsAny(endpoint.FriendlyName, DisplayAdapterHints);
    }

    /// <summary>Endpoint ids are compared without regard to case, as Windows does.</summary>
    public static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string? text, params string[] needles)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (string needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
