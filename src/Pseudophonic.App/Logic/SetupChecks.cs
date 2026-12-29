using Microsoft.Win32;
using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App;

/// <summary>
/// The state of the VB-CABLE registry value that lets programs listen to what the cable is playing
/// (WASAPI loopback). The Pseudophonic installer writes it. Without it the capture can be silent.
/// </summary>
public enum LoopbackSwitch
{
    /// <summary>It could not be read, so nothing is said about it.</summary>
    Unknown,
    On,

    /// <summary>The value is absent or zero.</summary>
    Missing,
}

/// <summary>Reads the VB-CABLE loopback value from the registry. Never throws.</summary>
public static class LoopbackSwitchReader
{
    public const string KeyPath = @"SOFTWARE\VB-Audio\Cable";
    public const string ValueName = "VBAudioCableWDM_LoopBack";

    public static LoopbackSwitch Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return LoopbackSwitch.Unknown;
        }

        try
        {
            // The driver reads the 64-bit view, whatever kind of process wrote the value.
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? key = root.OpenSubKey(KeyPath, writable: false);
            return Interpret(key?.GetValue(ValueName));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return LoopbackSwitch.Unknown;
        }
    }

    /// <summary>Turns the raw registry value (null when absent) into a state.</summary>
    public static LoopbackSwitch Interpret(object? value) => value switch
    {
        null => LoopbackSwitch.Missing,
        int number => number != 0 ? LoopbackSwitch.On : LoopbackSwitch.Missing,
        long number => number != 0 ? LoopbackSwitch.On : LoopbackSwitch.Missing,
        _ => LoopbackSwitch.Unknown,
    };

    /// <summary>One line for the diagnostics report.</summary>
    public static string Describe(LoopbackSwitch state) => state switch
    {
        LoopbackSwitch.On => "present",
        LoopbackSwitch.Missing => "MISSING (run the Pseudophonic installer again to put it back)",
        _ => "could not be read",
    };
}

/// <summary>What the set-up wizard needs to know about VB-CABLE and the Windows default device.</summary>
/// <param name="Cable">The cable device Pseudophonic would capture, or null when VB-CABLE is not installed.</param>
/// <param name="CableIsDefault">True when that device is the Windows default playback device.</param>
/// <param name="CableIsSurround">True when it is set to 5.1.</param>
/// <param name="DefaultDeviceName">Name of the current Windows default playback device, or null when there is none.</param>
/// <param name="Loopback">State of the VB-CABLE registry value that capture depends on.</param>
public sealed record CableCheck(
    AudioEndpointInfo? Cable,
    bool CableIsDefault,
    bool CableIsSurround,
    string? DefaultDeviceName,
    LoopbackSwitch Loopback = LoopbackSwitch.Unknown)
{
    public bool Installed => Cable != null;

    /// <summary>True when VB-CABLE is installed but the registry value it needs for capture is not there.</summary>
    public bool NeedsRepair => Installed && Cable is { IsVirtualCable: true } && Loopback == LoopbackSwitch.Missing;

    /// <summary>True when nothing on the Windows side needs changing.</summary>
    public bool AllGood => Installed && CableIsDefault && CableIsSurround && !NeedsRepair;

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

    /// <summary>What to tell the user when <see cref="CableCheck.NeedsRepair"/> is true.</summary>
    public const string RepairAdvice =
        "VB-CABLE is installed, but a setting Pseudophonic needs is missing, so you may hear nothing. " +
        "To fix it, run the Pseudophonic installer again, then restart Windows.";

    public static CableCheck Evaluate(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        string? configuredSourceId = null,
        LoopbackSwitch loopback = LoopbackSwitch.Unknown)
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
            defaultDevice?.FriendlyName,
            loopback);
    }
}

/// <summary>
/// The reminder shown when the user switches Pseudophonic off or closes it while Windows still plays
/// into VB-CABLE: from then on nothing is heard, and nothing else says why.
/// </summary>
public static class CableReminder
{
    public const string Text =
        "Windows is still sending its sound to VB-CABLE. With Pseudophonic off, you will hear nothing.\n\n" +
        "To get sound back, open the Windows sound settings and pick your speakers or headphones.";

    /// <summary>True when the reminder applies and the user has not asked for it to stay away.</summary>
    public static bool ShouldShow(AppSettings settings, IReadOnlyList<AudioEndpointInfo> endpoints, string? configuredSourceId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(endpoints);
        if (settings.HideCableReminder)
        {
            return false;
        }

        CableCheck check = SetupChecks.Evaluate(endpoints, configuredSourceId);
        return check.Cable is { IsVirtualCable: true } && check.CableIsDefault;
    }
}
