namespace Pseudophonic.App;

/// <summary>What the process was asked to do.</summary>
public enum AppCommand
{
    /// <summary>Run the tray application.</summary>
    Run,
    Version,
    ListDevices,
    Diagnose,
    Help,

    /// <summary>The arguments made no sense. <see cref="CommandLineOptions.Error"/> says why.</summary>
    Invalid,
}

/// <summary>The parsed command line.</summary>
/// <param name="Command">What to do.</param>
/// <param name="StartInTray">True for <c>--tray</c>: start without opening a window.</param>
/// <param name="DiagnosePath">The file <c>--diagnose</c> writes to.</param>
/// <param name="Error">Why the arguments were rejected, when <paramref name="Command"/> is <see cref="AppCommand.Invalid"/>.</param>
public sealed record CommandLineOptions(
    AppCommand Command,
    bool StartInTray = false,
    string? DiagnosePath = null,
    string? Error = null)
{
    /// <summary>True for the modes that print and exit without showing any window.</summary>
    public bool IsConsoleMode => Command != AppCommand.Run;
}

public static class CommandLine
{
    /// <summary>The switch that starts the application hidden in the notification area. The autostart entries use it.</summary>
    public const string TraySwitch = "--tray";

    public const string Usage =
        "Usage: Pseudophonic [--tray]\n" +
        "       Pseudophonic --version\n" +
        "       Pseudophonic --list-devices\n" +
        "       Pseudophonic --diagnose <file>\n" +
        "\n" +
        "  --tray             Start in the notification area without opening a window.\n" +
        "  --version          Print the version and exit.\n" +
        "  --list-devices     Print the active playback devices and exit.\n" +
        "  --diagnose <file>  Write a diagnostics report to the file and exit.\n";

    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        AppCommand command = AppCommand.Run;
        bool tray = false;
        string? diagnosePath = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? "";
            string name = Normalise(arg);
            switch (name)
            {
                case "--tray":
                    tray = true;
                    break;
                case "--version":
                case "-v":
                    command = Pick(command, AppCommand.Version);
                    break;
                case "--list-devices":
                    command = Pick(command, AppCommand.ListDevices);
                    break;
                case "--help":
                case "-h":
                case "-?":
                    command = Pick(command, AppCommand.Help);
                    break;
                case "--diagnose":
                    if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        return Invalid("--diagnose needs the name of a file to write.");
                    }

                    diagnosePath = args[++i];
                    command = Pick(command, AppCommand.Diagnose);
                    break;
                default:
                    if (name.StartsWith("--diagnose=", StringComparison.Ordinal) && arg.Length > arg.IndexOf('=') + 1)
                    {
                        diagnosePath = arg[(arg.IndexOf('=') + 1)..];
                        command = Pick(command, AppCommand.Diagnose);
                        break;
                    }

                    return Invalid($"Unknown option '{arg}'.");
            }
        }

        return new CommandLineOptions(command, tray, diagnosePath);
    }

    /// <summary>The first console command on the line wins, so "--version --diagnose x" only prints the version.</summary>
    private static AppCommand Pick(AppCommand current, AppCommand requested) =>
        current == AppCommand.Run ? requested : current;

    private static CommandLineOptions Invalid(string error) => new(AppCommand.Invalid, Error: error);

    /// <summary>Lower-cases the option name and accepts a leading slash in place of dashes, as Windows users expect.</summary>
    private static string Normalise(string arg)
    {
        string text = arg.Trim();
        int equals = text.IndexOf('=');
        string name = (equals >= 0 ? text[..equals] : text).ToLowerInvariant();
        string rest = equals >= 0 ? text[equals..] : "";
        if (name.StartsWith('/') && name.Length > 1)
        {
            name = (name.Length == 2 ? "-" : "--") + name[1..];
        }

        return name + rest;
    }
}
