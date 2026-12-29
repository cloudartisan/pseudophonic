using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>What the windows need from the running application. Everything here is used on the UI thread.</summary>
internal interface IAppHost
{
    /// <summary>The saved configuration.</summary>
    PseudophonicConfig Config { get; }

    AppSettings Settings { get; }

    SessionController Controller { get; }

    IAudioTools Tools { get; }

    AutostartManager Autostart { get; }

    AppLog Log { get; }

    /// <summary>Raised on the UI thread, a moment after Windows reports that playback devices changed.</summary>
    event EventHandler? DevicesChanged;

    /// <summary>Raised on the UI thread when the session status changes.</summary>
    event EventHandler? StatusChanged;

    /// <summary>Raised on the UI thread after the saved configuration has been replaced.</summary>
    event EventHandler? ConfigChanged;

    /// <summary>The current playback devices. Empty, never an exception, when Windows audio is unavailable.</summary>
    IReadOnlyList<AudioEndpointInfo> ReadEndpoints();

    /// <summary>Saves the configuration and makes the session match it. Returns false with a reason if saving failed.</summary>
    bool Commit(PseudophonicConfig config, AppSettings settings, out string? error);

    /// <summary>Runs the session with a configuration that has not been saved, so the wizard can let the user hear it.</summary>
    void Preview(PseudophonicConfig config, AppSettings settings);

    /// <summary>Goes back to the saved configuration after a preview.</summary>
    void EndPreview();

    void ShowWizard();

    /// <summary>Asks where to save a diagnostics report, then writes it.</summary>
    void SaveDiagnostics(IWin32Window? owner);
}
