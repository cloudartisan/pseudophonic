using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pseudophonic.Core;

/// <summary>One output device as the user has set it up.</summary>
public sealed record OutputConfig
{
    /// <summary>Stable device identifier (the Windows endpoint id).</summary>
    public required string Id { get; init; }

    /// <summary>Friendly name, kept so the device can be shown while it is unplugged.</summary>
    public string Name { get; init; } = "";

    /// <summary>Direction of the device centre. 0 is straight ahead, negative is left, +/-180 is behind.</summary>
    public double AzimuthDegrees { get; init; }

    /// <summary>Angle between the device's left and right speakers as seen by the listener.</summary>
    public double WidthDegrees { get; init; } = 20;

    /// <summary>Extra delay for this device in milliseconds.</summary>
    public double TrimMs { get; init; }

    public double GainDb { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>The engine's description of this device, once its stream format is known.</summary>
    public OutputSpec ToSpec(int sampleRate = 48000, int channels = 2) => new()
    {
        Id = Id,
        Name = Name,
        AzimuthDegrees = AzimuthDegrees,
        WidthDegrees = WidthDegrees,
        TrimMs = Math.Max(0, TrimMs),
        GainDb = GainDb,
        SampleRate = sampleRate,
        Channels = channels,
    };
}

/// <summary>Everything Pseudophonic remembers between runs.</summary>
public sealed record PseudophonicConfig
{
    public const int CurrentVersion = 1;

    /// <summary>Format version of the file, for future migrations.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Endpoint id of the virtual device audio is captured from. Null means not chosen yet.</summary>
    public string? SourceDeviceId { get; init; }

    /// <summary>Name of the selected preset, or <see cref="Presets.Custom"/> to use <see cref="Options"/> as they stand.</summary>
    public string Preset { get; init; } = Presets.Default;

    /// <summary>Options used when the preset is <see cref="Presets.Custom"/> or not recognised.</summary>
    public EngineOptions Options { get; init; } = new();

    /// <summary>Output devices, in left-to-right order.</summary>
    public IReadOnlyList<OutputConfig> Outputs { get; init; } = [];

    /// <summary>The options to run with: the selected preset's, or <see cref="Options"/> if no built-in preset is selected.</summary>
    public EngineOptions ResolveOptions() => Presets.Find(Preset)?.Options ?? Options;

    /// <summary>A copy with every value forced into its sensible range. Applied to whatever is loaded from disk.</summary>
    public PseudophonicConfig Normalise()
    {
        var outputs = new List<OutputConfig>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (OutputConfig? output in Outputs ?? [])
        {
            // Drop entries with no id and repeats of an id: neither can be matched to a device.
            if (output is null || string.IsNullOrWhiteSpace(output.Id) || !seen.Add(output.Id))
            {
                continue;
            }

            outputs.Add(output with
            {
                Name = output.Name ?? "",
                AzimuthDegrees = MixMatrixBuilder.WrapDegrees(output.AzimuthDegrees),
                WidthDegrees = Clamp(output.WidthDegrees, 0, 120, 20),
                TrimMs = Clamp(output.TrimMs, 0, 500, 0),
                GainDb = Clamp(output.GainDb, -60, 12, 0),
            });
        }

        EngineOptions options = Options ?? new EngineOptions();
        var defaults = new EngineOptions();
        return this with
        {
            Version = CurrentVersion,
            SourceDeviceId = string.IsNullOrWhiteSpace(SourceDeviceId) ? null : SourceDeviceId,
            Preset = string.IsNullOrWhiteSpace(Preset) ? Presets.Default : Presets.Find(Preset)?.Name ?? Preset,
            Options = options with
            {
                TargetBufferMs = Clamp(options.TargetBufferMs, 10, 500, defaults.TargetBufferMs),
                LfeGainDb = Clamp(options.LfeGainDb, -60, 12, defaults.LfeGainDb),
                Spread = Clamp(options.Spread, 0, 1, defaults.Spread),
                MaxRateAdjust = Clamp(options.MaxRateAdjust, 0.0005, 0.02, defaults.MaxRateAdjust),
            },
            Outputs = outputs,
        };
    }

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>Reads and writes <see cref="PseudophonicConfig"/> as JSON.</summary>
public static class ConfigStore
{
    /// <summary>%AppData%\Pseudophonic\config.json on Windows, and the equivalent elsewhere.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Pseudophonic",
        "config.json");

    public static string Serialise(PseudophonicConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return JsonSerializer.Serialize(ConfigFile.From(config), PseudophonicJsonContext.Default.ConfigFile);
    }

    /// <summary>Parse and normalise a config. Throws <see cref="JsonException"/> if the text is not a valid config.</summary>
    public static PseudophonicConfig Deserialise(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        ConfigFile? file = JsonSerializer.Deserialize(json, PseudophonicJsonContext.Default.ConfigFile);
        return (file?.ToConfig() ?? new PseudophonicConfig()).Normalise();
    }

    /// <summary>
    /// Load the config at <paramref name="path"/>. A missing file gives the default config.
    /// Throws <see cref="JsonException"/> or <see cref="IOException"/> if the file exists but cannot be used.
    /// </summary>
    public static PseudophonicConfig Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return File.Exists(path) ? Deserialise(File.ReadAllText(path)) : new PseudophonicConfig();
    }

    /// <summary>
    /// Load the config, falling back to the default if the file is missing, unreadable or malformed.
    /// <paramref name="error"/> says what went wrong, or is null if nothing did.
    /// </summary>
    public static PseudophonicConfig LoadOrDefault(string path, out string? error)
    {
        error = null;
        try
        {
            return Load(path);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return new PseudophonicConfig();
        }
    }

    /// <summary>
    /// Move a config file that cannot be used out of the way, to <c>config.bad-yyyyMMdd-HHmmss.json</c>
    /// beside it, so that the next save does not destroy whatever the user had. Never throws.
    /// </summary>
    /// <param name="path">The file to set aside.</param>
    /// <param name="now">The local time to stamp into the new name.</param>
    /// <returns>The new path, or null if there was no file or it could not be moved.</returns>
    public static string? SetAside(string path, DateTime now)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            string name = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            string stamp = now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string target = Path.Combine(directory, $"{name}.bad-{stamp}{extension}");

            // Two damaged files in the same second are unlikely, but neither may be lost.
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(directory, $"{name}.bad-{stamp}-{n}{extension}");
            }

            File.Move(path, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Write the config, replacing any existing file in one step so a crash cannot leave half a file.</summary>
    public static void Save(string path, PseudophonicConfig config)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string json = Serialise(config);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporary = path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// The shape of the file on disk. These are plain classes with settable properties because the JSON source
/// generator only keeps a property's default value, when the file leaves it out, for properties it can set
/// after construction. The public records use init-only properties, which would come back as zero or false.
/// </summary>
internal sealed class ConfigFile
{
    public int Version { get; set; } = PseudophonicConfig.CurrentVersion;

    public string? SourceDeviceId { get; set; }

    public string? Preset { get; set; } = Presets.Default;

    public OptionsFile? Options { get; set; }

    public List<OutputFile?>? Outputs { get; set; }

    public static ConfigFile From(PseudophonicConfig config) => new()
    {
        Version = config.Version,
        SourceDeviceId = config.SourceDeviceId,
        Preset = config.Preset,
        Options = new OptionsFile
        {
            TargetBufferMs = config.Options.TargetBufferMs,
            UpmixStereo = config.Options.UpmixStereo,
            LfeGainDb = config.Options.LfeGainDb,
            Spread = config.Options.Spread,
            MaxRateAdjust = config.Options.MaxRateAdjust,
        },
        Outputs = [.. config.Outputs.Select(o => new OutputFile
        {
            Id = o.Id,
            Name = o.Name,
            AzimuthDegrees = o.AzimuthDegrees,
            WidthDegrees = o.WidthDegrees,
            TrimMs = o.TrimMs,
            GainDb = o.GainDb,
            Enabled = o.Enabled,
        })],
    };

    public PseudophonicConfig ToConfig()
    {
        OptionsFile options = Options ?? new OptionsFile();
        var outputs = new List<OutputConfig>();
        foreach (OutputFile? output in Outputs ?? [])
        {
            if (output is not null)
            {
                outputs.Add(new OutputConfig
                {
                    Id = output.Id ?? "",
                    Name = output.Name ?? "",
                    AzimuthDegrees = output.AzimuthDegrees,
                    WidthDegrees = output.WidthDegrees,
                    TrimMs = output.TrimMs,
                    GainDb = output.GainDb,
                    Enabled = output.Enabled,
                });
            }
        }

        return new PseudophonicConfig
        {
            Version = Version,
            SourceDeviceId = SourceDeviceId,
            Preset = Preset ?? Presets.Default,
            Options = new EngineOptions
            {
                TargetBufferMs = options.TargetBufferMs,
                UpmixStereo = options.UpmixStereo,
                LfeGainDb = options.LfeGainDb,
                Spread = options.Spread,
                MaxRateAdjust = options.MaxRateAdjust,
            },
            Outputs = outputs,
        };
    }
}

internal sealed class OptionsFile
{
    private static readonly EngineOptions Defaults = new();

    public double TargetBufferMs { get; set; } = Defaults.TargetBufferMs;

    public bool UpmixStereo { get; set; } = Defaults.UpmixStereo;

    public double LfeGainDb { get; set; } = Defaults.LfeGainDb;

    public double Spread { get; set; } = Defaults.Spread;

    public double MaxRateAdjust { get; set; } = Defaults.MaxRateAdjust;
}

internal sealed class OutputFile
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public double AzimuthDegrees { get; set; }

    public double WidthDegrees { get; set; } = 20;

    public double TrimMs { get; set; }

    public double GainDb { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>Source-generated JSON metadata, so the config still serialises when the app is trimmed.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ConfigFile))]
internal sealed partial class PseudophonicJsonContext : JsonSerializerContext;
