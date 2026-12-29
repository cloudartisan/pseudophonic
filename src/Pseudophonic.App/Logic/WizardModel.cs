using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

public enum WizardPage
{
    Cable,
    DefaultDevice,
    Outputs,
    Arrange,
    Alignment,
    Volume,
    Finish,
}

/// <summary>One device on the "choose outputs" page.</summary>
/// <param name="Present">False for a device that was set up before but is not connected now.</param>
public sealed record OutputChoice(string Id, string Name, bool Ticked, bool LooksLikeMonitor, bool Present);

/// <summary>
/// The state of the set-up wizard: which page is showing, what has been chosen so far and whether the
/// user may move on. The form only draws this and passes clicks to it.
/// </summary>
public sealed class WizardModel
{
    private readonly PseudophonicConfig _original;
    private readonly AppSettings _originalSettings;
    private readonly HashSet<string> _ticked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _knownNames = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<AudioEndpointInfo> _endpoints = [];
    private bool _devicesSeen;

    public WizardModel(PseudophonicConfig config, AppSettings settings, AutostartState autostart)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        _original = config;
        _originalSettings = settings;
        Preset = Presets.Find(config.Preset)?.Name ?? (settings.SetupComplete ? Presets.Custom : Presets.Default);
        VolumeMode = settings.VolumeMode;
        CanChangeAutostart = autostart != AutostartState.MachineWide;

        // A first run offers autostart ticked. A re-run shows what is actually set.
        StartWithWindows = autostart != AutostartState.Off || !settings.SetupComplete;

        Layout = LayoutEditor.FromOutputs(config.Outputs.Where(o => o.Enabled));
        foreach (OutputConfig output in config.Outputs)
        {
            _knownNames[output.Id] = output.Name;
            if (output.Enabled)
            {
                _ticked.Add(output.Id);
            }
        }

        Cable = SetupChecks.Evaluate([], config.SourceDeviceId);
    }

    public WizardPage Page { get; private set; } = WizardPage.Cable;

    public CableCheck Cable { get; private set; }

    public LayoutEditor Layout { get; }

    public string Preset { get; set; }

    public VolumeMode VolumeMode { get; private set; }

    /// <summary>Null until the volume check has been run in this wizard. Then whether it gave a clear answer.</summary>
    public bool? VolumeCheckConclusive { get; private set; }

    public bool StartWithWindows { get; set; }

    /// <summary>False when the installer's machine-wide autostart entry is in charge.</summary>
    public bool CanChangeAutostart { get; }

    public bool IsFirstPage => Page == WizardPage.Cable;

    public bool IsLastPage => Page == WizardPage.Finish;

    public int PageNumber => (int)Page + 1;

    public static int PageCount => Enum.GetValues<WizardPage>().Length;

    /// <summary>The source the session will capture, or null when there is none to be found.</summary>
    public string? SourceId => Cable.Cable?.Id ?? _original.SourceDeviceId;

    /// <summary>The devices offered on the "choose outputs" page.</summary>
    public IReadOnlyList<OutputChoice> Choices
    {
        get
        {
            var result = new List<OutputChoice>();
            foreach (AudioEndpointInfo endpoint in DeviceClassifier.OutputCandidates(_endpoints))
            {
                result.Add(new OutputChoice(endpoint.Id, endpoint.FriendlyName, _ticked.Contains(endpoint.Id), DeviceClassifier.LooksLikeMonitor(endpoint), true));
            }

            // Devices chosen earlier that are unplugged at the moment stay listed, so they are not lost.
            foreach (string id in _ticked)
            {
                if (!result.Any(c => DeviceClassifier.SameId(c.Id, id)) && !_endpoints.Any(e => DeviceClassifier.SameId(e.Id, id)))
                {
                    string name = _knownNames.GetValueOrDefault(id, id);
                    result.Add(new OutputChoice(id, string.IsNullOrWhiteSpace(name) ? id : name, true, false, false));
                }
            }

            return result;
        }
    }

    public int TickedCount => Choices.Count(c => c.Ticked);

    /// <summary>Why Next is unavailable, in words for the user, or null when it is available.</summary>
    public string? NextBlockedReason => Page switch
    {
        WizardPage.Cable when !Cable.Installed => "Install VB-CABLE to carry on.",
        WizardPage.Outputs when TickedCount == 0 => "Tick at least one device.",
        _ => null,
    };

    public bool CanGoNext => !IsLastPage && NextBlockedReason == null;

    public bool CanGoBack => !IsFirstPage;

    /// <summary>
    /// Takes a fresh list of Windows playback devices. The first list seen decides the starting ticks:
    /// the devices already set up, or failing that everything that looks like a monitor.
    /// </summary>
    public void UpdateDevices(IReadOnlyList<AudioEndpointInfo> endpoints, LoopbackSwitch loopback = LoopbackSwitch.Unknown)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
        Cable = SetupChecks.Evaluate(endpoints, _original.SourceDeviceId, loopback);
        foreach (AudioEndpointInfo endpoint in endpoints)
        {
            _knownNames[endpoint.Id] = endpoint.FriendlyName;
        }

        if (!_devicesSeen && endpoints.Count > 0)
        {
            _devicesSeen = true;
            if (_ticked.Count == 0)
            {
                foreach (AudioEndpointInfo endpoint in endpoints.Where(DeviceClassifier.LooksLikeMonitor))
                {
                    _ticked.Add(endpoint.Id);
                }
            }
        }

        // A cable can never be an output, even if an old config listed it.
        _ticked.RemoveWhere(id => endpoints.Any(e => DeviceClassifier.SameId(e.Id, id) && !DeviceClassifier.IsOutputCandidate(e)));
        if (Page >= WizardPage.Arrange)
        {
            SyncLayout();
        }
    }

    public void SetTicked(string id, bool ticked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (ticked)
        {
            _ticked.Add(id);
        }
        else
        {
            _ticked.Remove(id);
        }
    }

    public bool Next()
    {
        if (!CanGoNext)
        {
            return false;
        }

        if (Page == WizardPage.Outputs)
        {
            SyncLayout();
        }

        Page++;
        return true;
    }

    public bool Back()
    {
        if (!CanGoBack)
        {
            return false;
        }

        Page--;
        return true;
    }

    /// <summary>Records the outcome of the volume check.</summary>
    public void SetVolumeCheckResult(VolumeCalibrationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        VolumeMode = result.Recommended;
        VolumeCheckConclusive = result.Conclusive;
    }

    /// <summary>The configuration as chosen so far. Used both to try it out during the wizard and to save at the end.</summary>
    public PseudophonicConfig BuildConfig() => (_original with
    {
        Preset = Preset,
        Outputs = Layout.ToOutputs(),
    }).Normalise();

    /// <summary>The app settings to save when the wizard finishes.</summary>
    public AppSettings BuildSettings(bool finished) => _originalSettings with
    {
        SetupComplete = _originalSettings.SetupComplete || finished,
        Enabled = true,
        VolumeMode = VolumeMode,
    };

    private void SyncLayout()
    {
        Layout.SetDevices(Choices.Where(c => c.Ticked).Select(c => (c.Id, c.Name)));
    }
}
