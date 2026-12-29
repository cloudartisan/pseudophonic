using System.Text.RegularExpressions;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

public class AppSettingsTests
{
    [Fact]
    public void RoundTrips()
    {
        var settings = new AppSettings { SetupComplete = true, Enabled = false, VolumeMode = VolumeMode.AlreadyApplied, HideCableReminder = true };
        Assert.Equal(settings, AppSettingsStore.Deserialise(AppSettingsStore.Serialise(settings)));
    }

    [Fact]
    public void MissingValuesTakeDefaults()
    {
        AppSettings settings = AppSettingsStore.Deserialise("{ \"setupComplete\": true }");
        Assert.True(settings.SetupComplete);
        Assert.True(settings.Enabled);
        Assert.Equal(VolumeMode.Auto, settings.VolumeMode);
        Assert.False(settings.HideCableReminder);
    }

    [Fact]
    public void CableReminderOnlyWhenWindowsPlaysIntoTheCableAndNotHidden()
    {
        Assert.True(CableReminder.ShouldShow(new AppSettings(), Devices.ThreeMonitorRig(), null));
        Assert.False(CableReminder.ShouldShow(new AppSettings { HideCableReminder = true }, Devices.ThreeMonitorRig(), null));

        // Windows plays to the headphones: switching Pseudophonic off silences nothing.
        List<AudioEndpointInfo> elsewhere = [Devices.Cable(isDefault: false), Devices.Monitor("{m1}"), Devices.Headphones(isDefault: true)];
        Assert.False(CableReminder.ShouldShow(new AppSettings(), elsewhere, null));

        // No cable, or a source the user chose that is not a cable.
        Assert.False(CableReminder.ShouldShow(new AppSettings(), [Devices.Headphones(isDefault: true)], null));
        Assert.False(CableReminder.ShouldShow(new AppSettings(), [Devices.Headphones(isDefault: true)], "{phones}"));
        Assert.False(string.IsNullOrWhiteSpace(CableReminder.Text));
    }

    [Fact]
    public void UnknownVolumeModeFallsBackToAuto()
    {
        Assert.Equal(VolumeMode.Auto, AppSettingsStore.Deserialise("{ \"volumeMode\": \"Loud\" }").VolumeMode);
        Assert.Equal(VolumeMode.Auto, AppSettingsStore.Deserialise("{ \"volumeMode\": \"42\" }").VolumeMode);
    }

    [Fact]
    public void SavesAndLoadsAndSurvivesADamagedFile()
    {
        using var folder = new TempFolder();
        string path = folder.File(Path.Combine("nested", "settings.json"));
        Assert.Equal(new AppSettings(), AppSettingsStore.LoadOrDefault(path, out string? error));
        Assert.Null(error);

        AppSettingsStore.Save(path, new AppSettings { SetupComplete = true });
        Assert.True(AppSettingsStore.LoadOrDefault(path, out error).SetupComplete);
        Assert.Null(error);

        File.WriteAllText(path, "{ not json");
        Assert.Equal(new AppSettings(), AppSettingsStore.LoadOrDefault(path, out error));
        Assert.NotNull(error);
    }

    [Fact]
    public void SettingsLiveBesideTheConfig()
    {
        AppPaths paths = AppPaths.Default;
        Assert.Equal(Path.GetDirectoryName(paths.ConfigPath), Path.GetDirectoryName(paths.SettingsPath));
        Assert.EndsWith("logs", paths.LogDirectory);
    }
}

public class AppLogTests
{
    [Fact]
    public void WritesTimestampedLines()
    {
        using var folder = new TempFolder();
        var log = new AppLog(folder.File("logs"), clock: () => new DateTime(2026, 3, 4, 5, 6, 7, 8));
        log.Info("Hello");
        log.Error("Bad", new InvalidOperationException("boom"));
        string text = File.ReadAllText(log.CurrentPath);
        Assert.StartsWith("2026-03-04 05:06:07.008 INFO  Hello", text);
        Assert.Contains("ERROR Bad", text);
        Assert.Contains("boom", text);
    }

    [Fact]
    public void RotatesBySizeAndKeepsAFixedNumberOfFiles()
    {
        using var folder = new TempFolder();
        var log = new AppLog(folder.Path, maxBytes: 200, keep: 2);
        for (int i = 0; i < 40; i++)
        {
            log.Info($"Line number {i:D3} with some padding to fill the file up");
        }

        string[] files = [.. Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order()!];
        Assert.Equal(["pseudophonic.1.log", "pseudophonic.2.log", "pseudophonic.log"], files);
        Assert.All(files, f => Assert.True(new FileInfo(folder.File(f)).Length <= 200));
        Assert.Contains("Line number 039", File.ReadAllText(log.CurrentPath));
    }

    [Fact]
    public void TailReturnsWholeLinesFromTheEnd()
    {
        using var folder = new TempFolder();
        var log = new AppLog(folder.Path);
        for (int i = 0; i < 50; i++)
        {
            log.Info($"Entry {i}");
        }

        string tail = log.ReadTail(300);
        Assert.Contains("Entry 49", tail);
        Assert.DoesNotContain("Entry 0" + Environment.NewLine, tail);
        Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2} "), tail);
    }

    [Fact]
    public void NeverThrowsWhenTheFolderCannotBeUsed()
    {
        using var folder = new TempFolder();
        string blocker = folder.File("blocker");
        File.WriteAllText(blocker, "a file where a folder should be");
        var log = new AppLog(Path.Combine(blocker, "logs"));
        log.Info("Dropped");
        Assert.Equal("", log.ReadTail());
    }
}

public class ProblemNotifierTests
{
    private readonly FakeClock _clock = new();

    private static AppStatus Status(AppStateKind kind) => new() { Kind = kind };

    [Fact]
    public void ADifferentDefaultDeviceIsMentionedOnce()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        AppStatus elsewhere = new() { Kind = AppStateKind.Running, OtherDefaultName = "Headphones" };
        Assert.Null(notifier.Observe(Status(AppStateKind.Running)));
        Assert.Null(notifier.Observe(elsewhere));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(elsewhere.Detail, notifier.Observe(elsewhere));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(notifier.Observe(elsewhere));

        // Put right and then wrong again: that is news.
        Assert.Null(notifier.Observe(Status(AppStateKind.Running)));
        Assert.Null(notifier.Observe(elsewhere));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.NotNull(notifier.Observe(elsewhere));
    }

    [Fact]
    public void BriefProblemsAreNeverMentioned()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        Assert.Null(notifier.Observe(Status(AppStateKind.WaitingForSource)));
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(notifier.Observe(Status(AppStateKind.WaitingForSource)));
        Assert.Null(notifier.Observe(Status(AppStateKind.Running)));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(notifier.Observe(Status(AppStateKind.Running)));
    }

    [Fact]
    public void PersistentProblemIsMentionedOnce()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        Assert.Null(notifier.Observe(Status(AppStateKind.WaitingForSource)));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(Status(AppStateKind.WaitingForSource).Detail, notifier.Observe(Status(AppStateKind.WaitingForSource)));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(notifier.Observe(Status(AppStateKind.WaitingForSource)));
    }

    [Fact]
    public void TipsAreSpacedApartEvenForDifferentProblems()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        notifier.Observe(Status(AppStateKind.WaitingForSource));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.NotNull(notifier.Observe(Status(AppStateKind.WaitingForSource)));

        notifier.Observe(Status(AppStateKind.Degraded));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(notifier.Observe(Status(AppStateKind.Degraded)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.NotNull(notifier.Observe(Status(AppStateKind.Degraded)));
    }

    [Fact]
    public void SameProblemIsNewsAgainAfterWorkingInBetween()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        notifier.Observe(Status(AppStateKind.Degraded));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.NotNull(notifier.Observe(Status(AppStateKind.Degraded)));

        notifier.Observe(Status(AppStateKind.Running));
        _clock.Advance(TimeSpan.FromMinutes(30));
        notifier.Observe(Status(AppStateKind.Degraded));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.NotNull(notifier.Observe(Status(AppStateKind.Degraded)));
    }

    [Fact]
    public void SwitchedOffIsNotAProblem()
    {
        var notifier = new ProblemNotifier(_clock.Read);
        notifier.Observe(Status(AppStateKind.Disabled));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(notifier.Observe(Status(AppStateKind.Disabled)));
    }
}

public class DebouncerTests
{
    [Fact]
    public async Task BurstBecomesOneCall()
    {
        int calls = 0;
        var done = new TaskCompletionSource();
        using var debouncer = new Debouncer(TimeSpan.FromMilliseconds(80), () =>
        {
            Interlocked.Increment(ref calls);
            done.TrySetResult();
        });
        for (int i = 0; i < 10; i++)
        {
            debouncer.Trigger();
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(250);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TriggerAfterDisposeIsHarmless()
    {
        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(10), () => { });
        debouncer.Dispose();
        debouncer.Trigger();
        debouncer.Dispose();
    }
}

public class StatusFormatterTests
{
    [Fact]
    public void RowsShowLiveNumbersForPlayingOutputs()
    {
        var diagnostics = new SessionDiagnostics
        {
            Source = new SourceDiagnostics { DeviceId = "s", Name = "Speakers (VB-Audio Virtual Cable)", Channels = 6, SampleRate = 48000 },
            Outputs =
            [
                new OutputDiagnostics { DeviceId = "a", Name = "Left", State = OutputState.Running, Engine = new OutputStats("a", 41.6, 1, -12.4, 3, 0, 1000) },
                new OutputDiagnostics { DeviceId = "b", Name = "Right", State = OutputState.WaitingForDevice },
            ],
        };
        IReadOnlyList<StatusRow> rows = StatusFormatter.Rows(diagnostics, new AppStatus());
        Assert.Equal("Playing", rows[0].State);
        Assert.Equal("42 ms", rows[0].Buffered);
        Assert.Equal("-12 ppm", rows[0].Drift);
        Assert.Equal("3", rows[0].Underruns);
        Assert.Equal("Not connected", rows[1].State);
        Assert.Equal("", rows[1].Buffered);
        Assert.Contains("5.1 surround, 48000 Hz", StatusFormatter.SourceLine(diagnostics, new AppStatus()));
    }

    [Fact]
    public void WithoutASessionRowsComeFromTheStatus()
    {
        var status = new AppStatus { Outputs = [new OutputStatus("a", "Left", OutputState.Stopped)], SourceName = "Cable" };
        StatusRow row = Assert.Single(StatusFormatter.Rows(null, status));
        Assert.Equal("Stopped", row.State);
        Assert.Equal("Source: Cable", StatusFormatter.SourceLine(null, status));
        Assert.Equal("Source: not open", StatusFormatter.SourceLine(null, new AppStatus()));
    }

    [Fact]
    public void EveryStateHasWords()
    {
        foreach (AppStateKind kind in Enum.GetValues<AppStateKind>())
        {
            var status = new AppStatus { Kind = kind, Outputs = [new OutputStatus("a", "Left", OutputState.WaitingForDevice)] };
            Assert.False(string.IsNullOrWhiteSpace(status.Summary));
            Assert.False(string.IsNullOrWhiteSpace(status.Detail));
            Assert.True(status.Summary.Length <= 60);

            foreach (AppStatus noticed in new[] { status with { OtherDefaultName = "Headphones" }, status with { CableSettingMissing = true } })
            {
                Assert.False(string.IsNullOrWhiteSpace(noticed.Summary));
                Assert.False(string.IsNullOrWhiteSpace(noticed.Detail));
                Assert.True(noticed.Summary.Length <= 49, "the tooltip holds 63 characters including \"Pseudophonic: \"");
            }
        }
    }
}

public class CliRunnerTests
{
    private static (int Code, string Out, string Err) Run(CliRunner runner, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = runner.Run(CommandLine.Parse(args), output, error);
        return (code, output.ToString(), error.ToString());
    }

    private static CliRunner Runner(TempFolder folder, FakeCatalogue? catalogue = null, Func<SessionPlan, TextWriter, SessionDiagnostics>? run = null) =>
        new(
            () => catalogue ?? new FakeCatalogue { Endpoints = Devices.ThreeMonitorRig() },
            new AppPaths(folder.File("config.json"), folder.File("settings.json"), folder.File("logs")),
            "1.2.3+test",
            run);

    [Fact]
    public void VersionPrintsAndTouchesNoDevices()
    {
        using var folder = new TempFolder();
        var runner = new CliRunner(() => throw new InvalidOperationException("must not open devices"), AppPaths.Default, "1.2.3+test");
        (int code, string output, string error) = Run(runner, "--version");
        Assert.Equal(0, code);
        Assert.Equal("Pseudophonic 1.2.3+test" + Environment.NewLine, output);
        Assert.Equal("", error);
    }

    [Fact]
    public void RealVersionIsNotEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppVersion.Of(typeof(CliRunner).Assembly)));
        Assert.StartsWith("0.", AppVersion.Of(typeof(CliRunner).Assembly));
    }

    [Fact]
    public void ListDevicesPrintsEveryEndpoint()
    {
        using var folder = new TempFolder();
        (int code, string output, _) = Run(Runner(folder), "--list-devices");
        Assert.Equal(0, code);
        Assert.Contains("6 active playback device(s)", output);
        Assert.Contains("CABLE In 16 Ch", output);
        Assert.Contains("virtual cable, 5.1", output);
    }

    [Fact]
    public void ListDevicesFailureGivesAMessageAndNonZero()
    {
        using var folder = new TempFolder();
        var catalogue = new FakeCatalogue { Failure = new AudioDeviceException(-1, "Windows audio is unavailable.") };
        (int code, string output, string error) = Run(Runner(folder, catalogue), "--list-devices");
        Assert.Equal(CliRunner.Failure, code);
        Assert.Equal("", output);
        Assert.Contains("Windows audio is unavailable.", error);
    }

    [Fact]
    public void DiagnoseWithoutConfigWritesDevicesOnly()
    {
        using var folder = new TempFolder();
        bool ran = false;
        string report = folder.File(Path.Combine("out", "report.txt"));
        (int code, string output, _) = Run(Runner(folder, run: (_, _) => { ran = true; return null!; }), "--diagnose", report);
        Assert.Equal(0, code);
        Assert.Contains(report, output);
        string text = File.ReadAllText(report);
        Assert.StartsWith("Pseudophonic 1.2.3+test diagnostics", text);
        Assert.Contains("Speakers (VB-Audio Virtual Cable)", text);
        Assert.Contains("No configuration has been saved yet.", text);
        Assert.DoesNotContain("VB-CABLE capture setting", text);
        Assert.False(ran);
    }

    [Fact]
    public void DiagnoseReportsTheCableCaptureSetting()
    {
        using var folder = new TempFolder();
        var paths = new AppPaths(folder.File("config.json"), folder.File("settings.json"), folder.File("logs"));
        foreach ((LoopbackSwitch state, string expected) in new[] { (LoopbackSwitch.On, "present"), (LoopbackSwitch.Missing, "MISSING"), (LoopbackSwitch.Unknown, "could not be read") })
        {
            var runner = new CliRunner(() => new FakeCatalogue { Endpoints = Devices.ThreeMonitorRig() }, paths, "1.2.3+test", null, () => state);
            string report = folder.File("report.txt");
            Assert.Equal(0, Run(runner, "--diagnose", report).Code);
            Assert.Contains($"VB-CABLE capture setting (VBAudioCableWDM_LoopBack): {expected}", File.ReadAllText(report));
        }
    }

    [Fact]
    public void DiagnoseWithConfigRunsAShortSession()
    {
        using var folder = new TempFolder();
        ConfigStore.Save(folder.File("config.json"), Devices.ThreeMonitorConfig());
        SessionPlan? seen = null;
        CliRunner runner = Runner(folder, run: (plan, log) =>
        {
            seen = plan;
            log.WriteLine("final diagnostics: all well");
            return new SessionDiagnostics { Source = new SourceDiagnostics { DeviceId = plan.SourceId }, Outputs = [] };
        });
        string report = folder.File("report.txt");
        Assert.Equal(0, Run(runner, "--diagnose", report).Code);
        Assert.Equal(Devices.CableId, seen!.SourceId);
        Assert.Equal(3, seen.Outputs.Count);
        string text = File.ReadAllText(report);
        Assert.Contains("== Session ==", text);
        Assert.Contains("final diagnostics: all well", text);
        Assert.Contains("Preset: Racing", text);
    }

    [Fact]
    public void DiagnoseRecordsASessionFailureAndStillSucceeds()
    {
        using var folder = new TempFolder();
        ConfigStore.Save(folder.File("config.json"), Devices.ThreeMonitorConfig());
        CliRunner runner = Runner(folder, run: (_, _) => throw new AudioDeviceException(-1, "The device is in use."));
        string report = folder.File("report.txt");
        Assert.Equal(0, Run(runner, "--diagnose", report).Code);
        Assert.Contains("The session run failed: The device is in use.", File.ReadAllText(report));
    }

    [Fact]
    public void DiagnoseSurvivesUnavailableAudio()
    {
        using var folder = new TempFolder();
        var catalogue = new FakeCatalogue { Failure = new AudioDeviceException(-1, "Windows audio is unavailable.") };
        string report = folder.File("report.txt");
        Assert.Equal(0, Run(Runner(folder, catalogue), "--diagnose", report).Code);
        Assert.Contains("could not be listed: Windows audio is unavailable.", File.ReadAllText(report));
    }

    [Fact]
    public void DiagnoseToAnUnwritablePlaceFails()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("blocker"), "x");
        (int code, _, string error) = Run(Runner(folder), "--diagnose", Path.Combine(folder.File("blocker"), "report.txt"));
        Assert.Equal(CliRunner.Failure, code);
        Assert.Contains("Could not write", error);
    }

    [Fact]
    public void BadArgumentsPrintUsageToStandardError()
    {
        using var folder = new TempFolder();
        (int code, string output, string error) = Run(Runner(folder), "--nope");
        Assert.Equal(CliRunner.BadArguments, code);
        Assert.Equal("", output);
        Assert.Contains("--nope", error);
        Assert.Contains("Usage:", error);
    }

    [Fact]
    public void HelpPrintsUsage()
    {
        using var folder = new TempFolder();
        (int code, string output, _) = Run(Runner(folder), "--help");
        Assert.Equal(0, code);
        Assert.Contains("--diagnose <file>", output);
    }
}
