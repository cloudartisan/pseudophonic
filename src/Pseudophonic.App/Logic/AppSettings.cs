using System.Text.Json;
using System.Text.Json.Serialization;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>
/// Settings that belong to the tray application and not to the audio engine. They live in their own
/// file beside the engine's config.json so that the engine's config model stays free of app concerns.
/// </summary>
public sealed record AppSettings
{
    /// <summary>True once the set-up wizard has been finished at least once.</summary>
    public bool SetupComplete { get; init; }

    /// <summary>False when the user has chosen Disable from the tray menu. Remembered between runs.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>How the Windows volume of the source device is treated. Set by the volume check.</summary>
    public VolumeMode VolumeMode { get; init; } = VolumeMode.Auto;

    /// <summary>
    /// True once the user has ticked "Do not show this again" on the reminder that Windows still plays
    /// into VB-CABLE after Pseudophonic is switched off or closed.
    /// </summary>
    public bool HideCableReminder { get; init; }
}

/// <summary>Where Pseudophonic keeps its files.</summary>
public sealed record AppPaths(string ConfigPath, string SettingsPath, string LogDirectory)
{
    public static AppPaths Default
    {
        get
        {
            string config = ConfigStore.DefaultPath;
            string settings = Path.Combine(Path.GetDirectoryName(config) ?? ".", "settings.json");
            string logs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Pseudophonic",
                "logs");
            return new AppPaths(config, settings, logs);
        }
    }
}

/// <summary>Reads and writes <see cref="AppSettings"/> as JSON.</summary>
public static class AppSettingsStore
{
    public static string Serialise(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var file = new AppSettingsFile
        {
            SetupComplete = settings.SetupComplete,
            Enabled = settings.Enabled,
            VolumeMode = settings.VolumeMode.ToString(),
            HideCableReminder = settings.HideCableReminder,
        };
        return JsonSerializer.Serialize(file, AppSettingsJsonContext.Default.AppSettingsFile);
    }

    /// <summary>Parses settings. Throws <see cref="JsonException"/> if the text is not valid.</summary>
    public static AppSettings Deserialise(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        AppSettingsFile file = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettingsFile) ?? new AppSettingsFile();
        return new AppSettings
        {
            SetupComplete = file.SetupComplete,
            Enabled = file.Enabled,
            VolumeMode = Enum.TryParse(file.VolumeMode, ignoreCase: true, out VolumeMode mode) && Enum.IsDefined(mode)
                ? mode
                : VolumeMode.Auto,
            HideCableReminder = file.HideCableReminder,
        };
    }

    /// <summary>Loads the settings, falling back to the defaults if the file is missing or damaged.</summary>
    public static AppSettings LoadOrDefault(string path, out string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        error = null;
        try
        {
            return File.Exists(path) ? Deserialise(File.ReadAllText(path)) : new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return new AppSettings();
        }
    }

    /// <summary>Writes the settings, replacing any existing file in one step.</summary>
    public static void Save(string path, AppSettings settings)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string json = Serialise(settings);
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

/// <summary>The shape of the settings file. Settable properties so that defaults survive missing values.</summary>
internal sealed class AppSettingsFile
{
    public bool SetupComplete { get; set; }

    public bool Enabled { get; set; } = true;

    public string? VolumeMode { get; set; } = "Auto";

    public bool HideCableReminder { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AppSettingsFile))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext;
