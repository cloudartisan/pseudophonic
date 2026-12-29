namespace Pseudophonic.Core;

/// <summary>A named set of engine options.</summary>
public sealed record Preset(string Name, string Description, EngineOptions Options);

/// <summary>
/// The built-in presets. They are deliberately modest: each is the default options with two or three values
/// moved, and none does any processing the others lack.
/// </summary>
public static class Presets
{
    public const string Racing = "Racing";
    public const string Shooter = "Shooter";
    public const string Music = "Music";

    /// <summary>Name used in the config when the user has set the options by hand.</summary>
    public const string Custom = "Custom";

    public const string Default = Racing;

    /// <summary>All built-in presets, in the order a menu should list them.</summary>
    public static IReadOnlyList<Preset> All { get; } =
    [
        // A car passing should glide from screen to screen, so a little spread softens the hand-over between
        // neighbouring monitors. Engine and road rumble live in the LFE channel, so it stays at the default.
        new Preset(
            Racing,
            "Smooth movement across the screens, with the rumble kept in.",
            new EngineOptions { TargetBufferMs = 40, Spread = 0.25, LfeGainDb = -6 }),

        // Pin-point direction matters most, so no spread at all. A slightly shorter buffer trims latency, and
        // the LFE is turned down so explosions do not drown footsteps on small speakers.
        new Preset(
            Shooter,
            "Sharpest direction and least delay, with less boom.",
            new EngineOptions { TargetBufferMs = 30, Spread = 0, LfeGainDb = -9 }),

        // Music is nearly always stereo and delay does not matter, so the buffer is longer for safety and
        // the sound is spread into an even wall across the screens rather than pulled to the edges.
        new Preset(
            Music,
            "An even spread across all screens, with a longer buffer.",
            new EngineOptions { TargetBufferMs = 60, Spread = 0.5, LfeGainDb = -6 }),
    ];

    /// <summary>Find a preset by name, ignoring case. Returns null for <see cref="Custom"/> or any unknown name.</summary>
    public static Preset? Find(string? name)
    {
        foreach (Preset preset in All)
        {
            if (string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        return null;
    }
}
