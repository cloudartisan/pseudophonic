using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

public static class AppVersion
{
    /// <summary>The informational version of the running program, for example "0.1.0" or "0.1.0+abc123".</summary>
    public static string Informational
    {
        get
        {
            Assembly assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
            return Of(assembly);
        }
    }

    public static string Of(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return !string.IsNullOrWhiteSpace(informational)
            ? informational
            : assembly.GetName().Version?.ToString() ?? "unknown";
    }
}

/// <summary>Builds the plain text report behind "Save diagnostics log" and <c>--diagnose</c>.</summary>
public static class DiagnosticsReport
{
    /// <param name="version">The program version.</param>
    /// <param name="paths">Where the config and logs live.</param>
    /// <param name="endpointsText">The device list, or the reason it could not be read.</param>
    /// <param name="config">The loaded configuration, or null when there is no config file.</param>
    /// <param name="configError">Why the config file could not be read, if that happened.</param>
    /// <param name="settings">The app settings.</param>
    /// <param name="status">The app status, when a tray instance is producing the report.</param>
    /// <param name="sessionText">Session diagnostics or a session run log, if any.</param>
    /// <param name="logTail">The end of the log file, if wanted.</param>
    /// <param name="loopback">The state of the VB-CABLE capture setting in the registry, when it was looked up.</param>
    public static string Build(
        string version,
        AppPaths paths,
        string endpointsText,
        PseudophonicConfig? config,
        string? configError,
        AppSettings settings,
        AppStatus? status,
        string? sessionText,
        string? logTail,
        LoopbackSwitch? loopback = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        CultureInfo inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder(4096);
        text.AppendLine(inv, $"Pseudophonic {version} diagnostics");
        text.AppendLine(inv, $"Taken: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        text.AppendLine(inv, $"System: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}");
        text.AppendLine();

        text.AppendLine("== Playback devices ==");
        text.AppendLine(endpointsText.TrimEnd());
        if (loopback is { } state)
        {
            text.AppendLine(inv, $"VB-CABLE capture setting ({LoopbackSwitchReader.ValueName}): {LoopbackSwitchReader.Describe(state)}");
        }

        text.AppendLine();

        text.AppendLine("== Configuration ==");
        text.AppendLine(inv, $"Config file: {paths.ConfigPath}");
        if (configError != null)
        {
            text.AppendLine(inv, $"The config file could not be read: {configError}");
        }

        if (config == null)
        {
            text.AppendLine("No configuration has been saved yet.");
        }
        else
        {
            EngineOptions options = config.ResolveOptions();
            text.AppendLine(inv, $"Source: {config.SourceDeviceId ?? "automatic"}");
            text.AppendLine(inv, $"Preset: {config.Preset} (buffer {options.TargetBufferMs:0.#} ms, spread {options.Spread:0.##}, LFE {options.LfeGainDb:0.#} dB, upmix stereo {(options.UpmixStereo ? "yes" : "no")})");
            text.AppendLine(inv, $"Set-up complete: {(settings.SetupComplete ? "yes" : "no")}; enabled: {(settings.Enabled ? "yes" : "no")}; volume mode: {settings.VolumeMode}");
            text.AppendLine(inv, $"Outputs: {config.Outputs.Count}");
            foreach (OutputConfig output in config.Outputs)
            {
                text.AppendLine(inv, $"  {(output.Enabled ? "on " : "off")} {output.Name}: azimuth {output.AzimuthDegrees:0.#}, width {output.WidthDegrees:0.#}, trim {output.TrimMs:0.#} ms, gain {output.GainDb:0.#} dB");
                text.AppendLine(inv, $"      id: {output.Id}");
            }
        }

        if (status != null)
        {
            text.AppendLine();
            text.AppendLine("== Status ==");
            text.AppendLine(inv, $"{status.Kind}: {status.Detail}");
            if (status.LastError != null)
            {
                text.AppendLine(inv, $"Last problem: {status.LastError}");
            }
        }

        if (!string.IsNullOrWhiteSpace(sessionText))
        {
            text.AppendLine();
            text.AppendLine("== Session ==");
            text.AppendLine(sessionText.TrimEnd());
        }

        if (!string.IsNullOrWhiteSpace(logTail))
        {
            text.AppendLine();
            text.AppendLine("== Recent log ==");
            text.AppendLine(logTail.TrimEnd());
        }

        return text.ToString();
    }

    /// <summary>The device list as text, or a sentence saying why it could not be read. Never throws for audio problems.</summary>
    public static string DescribeEndpoints(IAudioDeviceCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        try
        {
            return AudioHarness.DescribeEndpoints(catalogue);
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or COMException)
        {
            return $"The playback devices could not be listed: {ex.Message}";
        }
    }
}

/// <summary>
/// The command-line modes: print the version, list devices, or write a diagnostics report.
/// They show no window and return a process exit code.
/// </summary>
public sealed class CliRunner
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int BadArguments = 2;

    private readonly Func<IAudioDeviceCatalogue> _openCatalogue;
    private readonly AppPaths _paths;
    private readonly string _version;
    private readonly Func<SessionPlan, TextWriter, SessionDiagnostics>? _runSession;
    private readonly Func<LoopbackSwitch>? _readLoopback;

    /// <param name="openCatalogue">Opens the device catalogue. Only called by the modes that need it.</param>
    /// <param name="paths">Where the config lives.</param>
    /// <param name="version">The version to print.</param>
    /// <param name="runSession">Runs a short session, writing progress to the writer. Null to leave the session run out of reports.</param>
    /// <param name="readLoopback">Reads the VB-CABLE capture setting. Null to leave it out of reports.</param>
    public CliRunner(
        Func<IAudioDeviceCatalogue> openCatalogue,
        AppPaths paths,
        string version,
        Func<SessionPlan, TextWriter, SessionDiagnostics>? runSession = null,
        Func<LoopbackSwitch>? readLoopback = null)
    {
        ArgumentNullException.ThrowIfNull(openCatalogue);
        ArgumentNullException.ThrowIfNull(paths);
        _openCatalogue = openCatalogue;
        _paths = paths;
        _version = version;
        _runSession = runSession;
        _readLoopback = readLoopback;
    }

    /// <summary>The real thing: Windows devices, the user's config and a three second session run.</summary>
    public static CliRunner CreateDefault() => new(
        () => new WasapiDeviceCatalogue(),
        AppPaths.Default,
        AppVersion.Informational,
        (plan, log) => AudioHarness.RunSession(
            plan.SourceId,
            plan.Outputs,
            plan.Engine,
            new SyncEngineFactory(),
            TimeSpan.FromSeconds(3),
            log,
            plan.Options),
        LoopbackSwitchReader.Read);

    public int Run(CommandLineOptions options, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            switch (options.Command)
            {
                case AppCommand.Version:
                    output.WriteLine($"Pseudophonic {_version}");
                    return Success;
                case AppCommand.Help:
                    output.Write(CommandLine.Usage.ReplaceLineEndings());
                    return Success;
                case AppCommand.ListDevices:
                    return ListDevices(output, error);
                case AppCommand.Diagnose:
                    return Diagnose(options.DiagnosePath, output, error);
                case AppCommand.Invalid:
                    error.WriteLine(options.Error ?? "The command line was not understood.");
                    error.Write(CommandLine.Usage.ReplaceLineEndings());
                    return BadArguments;
                default:
                    error.WriteLine("Nothing to do.");
                    return BadArguments;
            }
        }
        finally
        {
            output.Flush();
            error.Flush();
        }
    }

    private int ListDevices(TextWriter output, TextWriter error)
    {
        try
        {
            using IAudioDeviceCatalogue catalogue = _openCatalogue();
            output.Write(AudioHarness.DescribeEndpoints(catalogue));
            return Success;
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or COMException)
        {
            error.WriteLine($"The playback devices could not be listed: {ex.Message}");
            return Failure;
        }
    }

    private int Diagnose(string? path, TextWriter output, TextWriter error)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            error.WriteLine("--diagnose needs the name of a file to write.");
            return BadArguments;
        }

        string report;
        try
        {
            report = BuildReport();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or COMException or IOException)
        {
            // Still write what is known. A report that says what went wrong is the point of the exercise.
            report = $"Pseudophonic {_version} diagnostics{Environment.NewLine}The report could not be completed: {ex.Message}{Environment.NewLine}";
        }

        try
        {
            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(full, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            output.WriteLine($"Diagnostics written to {full}");
            return Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            error.WriteLine($"Could not write '{path}': {ex.Message}");
            return Failure;
        }
    }

    private string BuildReport()
    {
        using IAudioDeviceCatalogue catalogue = _openCatalogue();
        string endpointsText = DiagnosticsReport.DescribeEndpoints(catalogue);

        PseudophonicConfig? config = null;
        string? configError = null;
        if (File.Exists(_paths.ConfigPath))
        {
            config = ConfigStore.LoadOrDefault(_paths.ConfigPath, out configError);
        }

        AppSettings settings = AppSettingsStore.LoadOrDefault(_paths.SettingsPath, out _);
        string? sessionText = null;
        if (config != null && configError == null && _runSession != null)
        {
            sessionText = RunSession(config, settings, catalogue);
        }

        return DiagnosticsReport.Build(_version, _paths, endpointsText, config, configError, settings, null, sessionText, null, _readLoopback?.Invoke());
    }

    private string RunSession(PseudophonicConfig config, AppSettings settings, IAudioDeviceCatalogue catalogue)
    {
        IReadOnlyList<AudioEndpointInfo> endpoints;
        try
        {
            endpoints = catalogue.GetRenderEndpoints();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or COMException)
        {
            return $"No session was run because the devices could not be listed: {ex.Message}";
        }

        PlanResult plan = SessionPlanner.Build(config, settings, endpoints);
        if (plan.Plan == null)
        {
            return plan.Problem == PlanProblem.NoSource
                ? "No session was run: VB-CABLE was not found and no source is configured."
                : "No session was run: no output devices are switched on in the configuration.";
        }

        var log = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            log.WriteLine("A session was run for about three seconds:");
            _runSession!(plan.Plan, log);
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or ArgumentException or COMException)
        {
            log.WriteLine($"The session run failed: {ex.Message}");
        }

        return log.ToString();
    }
}
