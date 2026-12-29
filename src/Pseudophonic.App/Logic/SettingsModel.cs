using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>One line of the outputs table in the settings window.</summary>
public sealed record OutputRow(LayoutItem Item, bool Present)
{
    public string DisplayName => Present ? Item.Name : $"{Item.Name} (not connected)";
}

/// <summary>A choice in the source device list. A null id means "find VB-CABLE automatically".</summary>
public sealed record SourceChoice(string? Id, string Label);

/// <summary>
/// The settings window's working copy. Edits collect here and nothing reaches the audio session until
/// <see cref="BuildConfig"/> is applied, because most changes need the session restarted.
/// </summary>
public sealed class SettingsModel
{
    private readonly HashSet<string> _configured = new(StringComparer.OrdinalIgnoreCase);
    private PseudophonicConfig _savedConfig;
    private AppSettings _savedSettings;
    private IReadOnlyList<AudioEndpointInfo> _endpoints = [];
    private string _preset;
    private EngineOptions _options;
    private string _baseline = "";

    public SettingsModel(PseudophonicConfig config, AppSettings settings, IReadOnlyList<AudioEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(endpoints);
        _savedConfig = config;
        _savedSettings = settings;
        _preset = Presets.Find(config.Preset)?.Name ?? Presets.Custom;
        _options = config.ResolveOptions();
        SourceId = config.SourceDeviceId;
        VolumeMode = settings.VolumeMode;
        Layout = LayoutEditor.FromOutputs(config.Outputs);
        foreach (OutputConfig output in config.Outputs)
        {
            _configured.Add(output.Id);
        }

        UpdateDevices(endpoints);
        _baseline = ConfigStore.Serialise(BuildConfig());
    }

    public LayoutEditor Layout { get; }

    /// <summary>The chosen source, or null for automatic.</summary>
    public string? SourceId { get; set; }

    public VolumeMode VolumeMode { get; set; }

    /// <summary>The preset name. Choosing a built-in preset loads its values. "Custom" keeps the values as they are.</summary>
    public string Preset
    {
        get => _preset;
        set
        {
            Preset? preset = Presets.Find(value);
            if (preset != null)
            {
                _preset = preset.Name;
                _options = preset.Options;
            }
            else
            {
                _preset = Presets.Custom;
            }
        }
    }

    public IReadOnlyList<string> PresetNames => [.. Presets.All.Select(p => p.Name), Presets.Custom];

    public string PresetDescription => Presets.Find(_preset)?.Description ?? "Your own values, set below.";

    /// <summary>The engine options on show. Changing one by hand turns the preset into "Custom".</summary>
    public EngineOptions Options => _options;

    public double TargetBufferMs
    {
        get => _options.TargetBufferMs;
        set => Edit(_options with { TargetBufferMs = Math.Clamp(value, 10, 500) });
    }

    public double Spread
    {
        get => _options.Spread;
        set => Edit(_options with { Spread = Math.Clamp(value, 0, 1) });
    }

    public double LfeGainDb
    {
        get => _options.LfeGainDb;
        set => Edit(_options with { LfeGainDb = Math.Clamp(value, -60, 12) });
    }

    public bool UpmixStereo
    {
        get => _options.UpmixStereo;
        set => Edit(_options with { UpmixStereo = value });
    }

    /// <summary>Configured devices in left-to-right order, followed by other devices that could be added.</summary>
    public IReadOnlyList<OutputRow> Rows =>
        [.. Layout.Items.Select(i => new OutputRow(i, _endpoints.Any(e => DeviceClassifier.SameId(e.Id, i.Id))))];

    public IReadOnlyList<SourceChoice> SourceChoices
    {
        get
        {
            AudioEndpointInfo? automatic = DeviceClassifier.FindDefaultSource(_endpoints);
            var result = new List<SourceChoice>
            {
                new(null, automatic != null ? $"Automatic: {automatic.FriendlyName}" : "Automatic (VB-CABLE, not found)"),
            };
            foreach (AudioEndpointInfo endpoint in _endpoints.Where(DeviceClassifier.IsSourceCandidate))
            {
                result.Add(new SourceChoice(endpoint.Id, endpoint.FriendlyName));
            }

            if (!string.IsNullOrWhiteSpace(SourceId) && !result.Any(c => DeviceClassifier.SameId(c.Id, SourceId)))
            {
                AudioEndpointInfo? chosen = _endpoints.FirstOrDefault(e => DeviceClassifier.SameId(e.Id, SourceId));
                result.Add(new SourceChoice(SourceId, chosen?.FriendlyName ?? "Saved device (not connected)"));
            }

            return result;
        }
    }

    /// <summary>True when applying would change something.</summary>
    public bool IsDirty => ConfigStore.Serialise(BuildConfig()) != _baseline || BuildSettings() != _savedSettings;

    /// <summary>Takes a fresh device list: new devices appear as unticked rows, and present flags update.</summary>
    public void UpdateDevices(IReadOnlyList<AudioEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
        foreach (AudioEndpointInfo endpoint in DeviceClassifier.OutputCandidates(endpoints))
        {
            if (Layout.IndexOf(endpoint.Id) < 0)
            {
                Layout.Add(new LayoutItem { Id = endpoint.Id, Name = endpoint.FriendlyName, Enabled = false });
            }
            else if (string.IsNullOrWhiteSpace(Layout.Find(endpoint.Id)!.Name))
            {
                Layout.Update(endpoint.Id, i => i with { Name = endpoint.FriendlyName });
            }
        }

        // Unticked rows for devices that were never set up and have now gone are just clutter.
        foreach (LayoutItem item in Layout.Items.ToArray())
        {
            bool present = endpoints.Any(e => DeviceClassifier.SameId(e.Id, item.Id));
            if (!present && !item.Enabled && !_configured.Contains(item.Id))
            {
                Layout.Remove(item.Id);
            }
        }
    }

    public PseudophonicConfig BuildConfig()
    {
        // Devices that were only ever offered, and never ticked, are not written to the file.
        List<OutputConfig> outputs = [.. Layout.ToOutputs().Where(o => o.Enabled || _configured.Contains(o.Id))];
        return (_savedConfig with
        {
            SourceDeviceId = string.IsNullOrWhiteSpace(SourceId) ? null : SourceId,
            Preset = _preset,
            Options = _preset == Presets.Custom ? _options : _savedConfig.Options,
            Outputs = outputs,
        }).Normalise();
    }

    public AppSettings BuildSettings() => _savedSettings with { VolumeMode = VolumeMode };

    /// <summary>Call after the built configuration has been saved, so that <see cref="IsDirty"/> starts again from there.</summary>
    public void MarkSaved(PseudophonicConfig config, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        _savedConfig = config;
        _savedSettings = settings;
        foreach (OutputConfig output in config.Outputs)
        {
            _configured.Add(output.Id);
        }

        _baseline = ConfigStore.Serialise(BuildConfig());
    }

    private void Edit(EngineOptions options)
    {
        if (options != _options)
        {
            _options = options;
            _preset = Presets.Custom;
        }
    }
}
