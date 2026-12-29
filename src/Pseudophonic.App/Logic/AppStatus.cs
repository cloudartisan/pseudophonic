using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App;

/// <summary>The one-word state of the application, which the tray icon reflects.</summary>
public enum AppStateKind
{
    /// <summary>Switched off by the user.</summary>
    Disabled,

    /// <summary>The set-up wizard has not been finished, or no output devices are chosen.</summary>
    NeedsSetup,

    /// <summary>VB-CABLE is not installed, so there is nothing to capture.</summary>
    NoSource,
    Starting,

    /// <summary>Playing on every chosen device.</summary>
    Running,

    /// <summary>Playing, but at least one chosen device is missing.</summary>
    Degraded,

    /// <summary>The source device is missing or busy. The session is retrying.</summary>
    WaitingForSource,

    /// <summary>The session stopped because of an error. Pseudophonic will try again.</summary>
    Failed,
}

/// <summary>The three pictures the tray icon can show.</summary>
public enum IconState
{
    Stopped,
    Running,
    Problem,
}

/// <summary>Something outside Pseudophonic that stops the sound even though the session itself is healthy.</summary>
public enum StatusNotice
{
    None,

    /// <summary>Windows is playing to some other device, so nothing reaches the source.</summary>
    DefaultElsewhere,

    /// <summary>The VB-CABLE registry value that capture depends on is missing.</summary>
    CableSettingMissing,
}

public sealed record OutputStatus(string Id, string Name, OutputState State);

/// <summary>A snapshot of what Pseudophonic is doing, in a form ready to show.</summary>
public sealed record AppStatus
{
    public AppStateKind Kind { get; init; } = AppStateKind.Disabled;

    public IReadOnlyList<OutputStatus> Outputs { get; init; } = [];

    /// <summary>Channels in the captured source, or zero when it is not open.</summary>
    public int SourceChannels { get; init; }

    public string SourceName { get; init; } = "";

    /// <summary>The most recent problem reported by the session, for the status page.</summary>
    public string? LastError { get; init; }

    /// <summary>What to call the source in messages: "VB-CABLE", or the device name when the user chose another source.</summary>
    public string SourceLabel { get; init; } = "VB-CABLE";

    /// <summary>
    /// Name of the Windows default playback device when it is present and is not the source.
    /// Null when the source is the default, or when that is not known.
    /// </summary>
    public string? OtherDefaultName { get; init; }

    /// <summary>True when the source is VB-CABLE and the registry value it needs for capture is missing.</summary>
    public bool CableSettingMissing { get; init; }

    public int RunningOutputs => Outputs.Count(o => o.State == OutputState.Running);

    /// <summary>The outside problem to report, if any. Only while playing: other states have their own words.</summary>
    public StatusNotice Notice => Kind is not (AppStateKind.Running or AppStateKind.Degraded)
        ? StatusNotice.None
        : OtherDefaultName != null ? StatusNotice.DefaultElsewhere
        : CableSettingMissing ? StatusNotice.CableSettingMissing
        : StatusNotice.None;

    /// <summary>True when the alignment click can be heard: the session is up and no output is still starting.</summary>
    public bool ReadyForClick => Kind is AppStateKind.Running or AppStateKind.Degraded
        && RunningOutputs > 0
        && Outputs.All(o => o.State != OutputState.Stopped);

    /// <summary>True when sound is flowing but the source is not 5.1, so nothing can come from the sides or behind.</summary>
    public bool IsStereoSource => SourceChannels is > 0 and < 6 && Kind is AppStateKind.Running or AppStateKind.Degraded;

    public bool IsProblem => Icon == IconState.Problem;

    public IconState Icon => Kind switch
    {
        AppStateKind.Running when Notice != StatusNotice.None => IconState.Problem,
        AppStateKind.Running or AppStateKind.Starting => IconState.Running,
        AppStateKind.Disabled => IconState.Stopped,
        _ => IconState.Problem,
    };

    /// <summary>One short line for the tray menu and tooltip.</summary>
    public string Summary
    {
        get
        {
            string devices = Outputs.Count == 1 ? "1 device" : $"{Outputs.Count} devices";
            switch (Notice)
            {
                case StatusNotice.DefaultElsewhere:
                    // Kept short for the tooltip. The detail names the device Windows is using.
                    return SourceLabel == "VB-CABLE" ? "Windows sound is not going to VB-CABLE" : "Windows sound is going somewhere else";
                case StatusNotice.CableSettingMissing:
                    return "VB-CABLE needs a fix";
            }

            return Kind switch
            {
                AppStateKind.Disabled => "Switched off",
                AppStateKind.NeedsSetup => "Needs setting up",
                AppStateKind.NoSource => "VB-CABLE not found",
                AppStateKind.Starting => "Starting",
                AppStateKind.Running => IsStereoSource ? $"Playing on {devices} (stereo source)" : $"Playing on {devices}",
                AppStateKind.Degraded => $"Playing on {RunningOutputs} of {devices}",
                AppStateKind.WaitingForSource => "Waiting for VB-CABLE",
                AppStateKind.Failed => "Stopped by a problem, retrying",
                _ => "",
            };
        }
    }

    /// <summary>A fuller sentence for the settings window and balloon tips.</summary>
    public string Detail
    {
        get
        {
            switch (Notice)
            {
                case StatusNotice.DefaultElsewhere:
                    return $"Windows is sending sound to {OtherDefaultName}, not {SourceLabel}, so Pseudophonic has nothing to play. "
                        + $"Open the Windows sound settings and make {SourceLabel} the default device.";
                case StatusNotice.CableSettingMissing:
                    return SetupChecks.RepairAdvice;
            }

            switch (Kind)
            {
                case AppStateKind.Disabled:
                    return "Pseudophonic is switched off. Choose Enable from its menu to switch it on.";
                case AppStateKind.NeedsSetup:
                    return "Pseudophonic has not been set up yet. Choose \"Run set-up again\" from its menu.";
                case AppStateKind.NoSource:
                    return "VB-CABLE was not found. Install it, or run set-up again for help.";
                case AppStateKind.Starting:
                    return "Starting.";
                case AppStateKind.Running:
                    return IsStereoSource
                        ? "Playing. Windows is sending stereo, so sound cannot be placed to the sides or behind. Set VB-CABLE to 5.1 Surround for full direction."
                        : "Playing on all devices.";
                case AppStateKind.Degraded:
                    string missing = string.Join(", ", Outputs.Where(o => o.State != OutputState.Running).Select(o => o.Name));
                    return $"Playing, but not on: {missing}. It will join in when it is back.";
                case AppStateKind.WaitingForSource:
                    return "Waiting for VB-CABLE to become available. Pseudophonic will carry on by itself when it does.";
                case AppStateKind.Failed:
                    return LastError is { Length: > 0 } ? $"Stopped by a problem: {LastError} Pseudophonic will try again." : "Stopped by a problem. Pseudophonic will try again.";
                default:
                    return "";
            }
        }
    }
}
