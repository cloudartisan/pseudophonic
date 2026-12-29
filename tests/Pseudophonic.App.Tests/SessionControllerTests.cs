using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

public class SessionControllerTests
{
    private readonly FakeCatalogue _catalogue = new() { Endpoints = Devices.ThreeMonitorRig() };
    private readonly FakeSessionFactory _factory = new();
    private readonly FakeClock _clock = new();
    private readonly List<string> _log = [];
    private int _statusChanges;

    private SessionController Create()
    {
        var controller = new SessionController(_catalogue, _factory, _log.Add, _clock.Read);
        controller.StatusChanged += (_, _) => _statusChanges++;
        return controller;
    }

    [Fact]
    public void PlanUsesTheSpeakersCableAndTheConfiguredOutputs()
    {
        PlanResult result = SessionPlanner.Build(Devices.ThreeMonitorConfig(), new AppSettings { VolumeMode = VolumeMode.ApplyInApp }, Devices.ThreeMonitorRig());
        Assert.Equal(PlanProblem.None, result.Problem);
        Assert.Equal(Devices.CableId, result.Plan!.SourceId);
        Assert.Equal(["{m1}", "{m2}", "{m3}"], result.Plan.Outputs.Select(o => o.Id));
        Assert.Equal([-30.0, 0.0, 30.0], result.Plan.Outputs.Select(o => o.AzimuthDegrees));
        Assert.Equal(VolumeMode.ApplyInApp, result.Plan.Options.VolumeMode);
        Assert.Equal(Presets.Find(Presets.Default)!.Options, result.Plan.Engine);
    }

    [Fact]
    public void PlanNeverPlaysIntoACableOrTheSource()
    {
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        config = config with
        {
            SourceDeviceId = "{phones}",
            Outputs = [.. config.Outputs, new OutputConfig { Id = Devices.Cable16Id }, new OutputConfig { Id = "{phones}" }],
        };
        PlanResult result = SessionPlanner.Build(config, new AppSettings(), Devices.ThreeMonitorRig());
        Assert.Equal("{phones}", result.Plan!.SourceId);
        Assert.Equal(["{m1}", "{m2}", "{m3}"], result.Plan.Outputs.Select(o => o.Id));
    }

    [Fact]
    public void PlanProblems()
    {
        Assert.Equal(PlanProblem.NoOutputs, SessionPlanner.Build(new PseudophonicConfig(), new AppSettings(), Devices.ThreeMonitorRig()).Problem);
        Assert.Equal(PlanProblem.NoSource, SessionPlanner.Build(Devices.ThreeMonitorConfig(), new AppSettings(), [Devices.Monitor("{m1}")]).Problem);
    }

    [Fact]
    public void ConfiguredSourceIsKeptWhileNoCableIsPresent()
    {
        PseudophonicConfig config = Devices.ThreeMonitorConfig() with { SourceDeviceId = "{old-cable}" };
        Assert.Equal("{old-cable}", SessionPlanner.Build(config, new AppSettings(), [Devices.Monitor("{m1}")]).Plan!.SourceId);

        // After a driver reinstall the cable has a new id. The one that is present is used.
        Assert.Equal(Devices.CableId, SessionPlanner.Build(config, new AppSettings(), Devices.ThreeMonitorRig()).Plan!.SourceId);
    }

    [Fact]
    public void StartsAutomaticallyWhenConfigured()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings { SetupComplete = true });
        Assert.Single(_factory.Created);
        Assert.True(_factory.Last.Started);
        Assert.Equal(AppStateKind.Starting, controller.Status.Kind);

        _factory.Last.RunAll();
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
        Assert.Equal(IconState.Running, controller.Status.Icon);
        Assert.Equal("Playing on 3 devices", controller.Status.Summary);
        Assert.False(controller.Status.IsStereoSource);
        Assert.True(_statusChanges >= 2);
    }

    [Fact]
    public void NothingConfiguredNeedsSetup()
    {
        using SessionController controller = Create();
        controller.Apply(new PseudophonicConfig(), new AppSettings());
        Assert.Empty(_factory.Created);
        Assert.Equal(AppStateKind.NeedsSetup, controller.Status.Kind);
        Assert.Equal(IconState.Problem, controller.Status.Icon);
    }

    [Fact]
    public void StereoSourceStillPlaysAndSaysSo()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll(sourceChannels: 2);
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
        Assert.True(controller.Status.IsStereoSource);
        Assert.Contains("stereo", controller.Status.Summary);
        Assert.Contains("5.1", controller.Status.Detail);
    }

    [Fact]
    public void SourceFormatChangeIsNoticedOnTick()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll(sourceChannels: 2);
        _factory.Last.SourceFormat = new SourceFormat(48000, [.. Enumerable.Repeat(Speaker.FrontLeft, 6)]);
        controller.Tick();
        Assert.False(controller.Status.IsStereoSource);
    }

    [Fact]
    public void MissingOutputIsDegradedAndRecovers()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();
        _factory.Last.RaiseOutput("{m2}", OutputState.WaitingForDevice);
        Assert.Equal(AppStateKind.Degraded, controller.Status.Kind);
        Assert.Equal("Playing on 2 of 3 devices", controller.Status.Summary);
        Assert.Contains("Middle", controller.Status.Detail);
        Assert.Equal(IconState.Problem, controller.Status.Icon);

        _factory.Last.RaiseOutput("{m2}", OutputState.Running);
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
        Assert.Single(_factory.Created);
    }

    [Fact]
    public void MissingSourceWaitsWithoutRestarting()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();
        _factory.Last.RaiseError("The source device went away.", willRetry: true);
        _factory.Last.Raise(SessionState.WaitingForSource);
        Assert.Equal(AppStateKind.WaitingForSource, controller.Status.Kind);
        controller.Refresh();
        Assert.Single(_factory.Created);

        _factory.Last.Raise(SessionState.Running);
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
        Assert.Null(controller.Status.LastError);
    }

    [Fact]
    public void StartsWhenTheCableAppearsLater()
    {
        _catalogue.Endpoints = [Devices.Monitor("{m1}"), Devices.Monitor("{m2}"), Devices.Monitor("{m3}")];
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(AppStateKind.NoSource, controller.Status.Kind);
        Assert.Empty(_factory.Created);

        _catalogue.Endpoints = Devices.ThreeMonitorRig();
        controller.Refresh();
        Assert.Single(_factory.Created);
        Assert.Equal(Devices.CableId, _factory.Last.Plan.SourceId);
    }

    [Fact]
    public void RescansForTheCableOnTickEvenWithoutANotification()
    {
        _catalogue.Endpoints = [Devices.Monitor("{m1}")];
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _catalogue.Endpoints = Devices.ThreeMonitorRig();

        controller.Tick();
        Assert.Empty(_factory.Created);
        _clock.Advance(SessionController.RescanInterval);
        controller.Tick();
        Assert.Single(_factory.Created);
    }

    [Fact]
    public void FatalErrorIsRetriedAfterADelay()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        FakeSession first = _factory.Last;
        first.RunAll();
        first.RaiseError("Engine failure.", willRetry: false);
        Assert.Equal(AppStateKind.Failed, controller.Status.Kind);
        Assert.Contains("Engine failure.", controller.Status.Detail);

        controller.Tick();
        Assert.Single(_factory.Created);
        _clock.Advance(SessionController.RetryDelay);
        controller.Tick();
        Assert.Equal(2, _factory.Created.Count);
        Assert.True(first.Disposed);
        Assert.True(_factory.Last.Started);
        Assert.Equal(AppStateKind.Starting, controller.Status.Kind);
    }

    [Fact]
    public void FactoryRejectionIsReportedAndRetried()
    {
        _factory.Failure = new ArgumentException("Bad outputs.");
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(AppStateKind.Failed, controller.Status.Kind);

        _factory.Failure = null;
        _clock.Advance(SessionController.RetryDelay);
        controller.Tick();
        Assert.Single(_factory.Created);
    }

    [Fact]
    public void DeviceListFailureIsSurvived()
    {
        _catalogue.Failure = new AudioDeviceException(unchecked((int)0x80070005), "Windows audio is unavailable.");
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(AppStateKind.NoSource, controller.Status.Kind);
        Assert.Contains(_log, l => l.Contains("Windows audio is unavailable."));
    }

    [Fact]
    public void LayoutChangeRestartsButSameConfigDoesNot()
    {
        using SessionController controller = Create();
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config, new AppSettings());
        FakeSession first = _factory.Last;
        first.RunAll();

        controller.Apply(config, new AppSettings());
        controller.Refresh();
        Assert.Single(_factory.Created);

        LayoutEditor editor = LayoutEditor.FromOutputs(config.Outputs);
        editor.SetTrim("{m3}", 20);
        controller.Apply(config with { Outputs = editor.ToOutputs() }, new AppSettings());
        Assert.Equal(2, _factory.Created.Count);
        Assert.True(first.Disposed);
        Assert.Equal(20, _factory.Last.Plan.Outputs[2].TrimMs);
    }

    [Fact]
    public void PresetChangeRestartsWithNewOptions()
    {
        using SessionController controller = Create();
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config, new AppSettings());
        controller.Apply(config with { Preset = Presets.Shooter }, new AppSettings());
        Assert.Equal(2, _factory.Created.Count);
        Assert.Equal(Presets.Find(Presets.Shooter)!.Options, _factory.Last.Plan.Engine);
    }

    [Fact]
    public void VolumeModeChangesWithoutARestart()
    {
        using SessionController controller = Create();
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config, new AppSettings());
        controller.Apply(config, new AppSettings { VolumeMode = VolumeMode.AlreadyApplied });
        Assert.Single(_factory.Created);
        Assert.Equal(VolumeMode.AlreadyApplied, _factory.Last.VolumeMode);
    }

    [Fact]
    public void DisableStopsAndEnableStartsAgain()
    {
        using SessionController controller = Create();
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config, new AppSettings());
        FakeSession first = _factory.Last;
        first.RunAll();

        controller.Apply(config, new AppSettings { Enabled = false });
        Assert.True(first.Disposed);
        Assert.Equal(AppStateKind.Disabled, controller.Status.Kind);
        Assert.Equal(IconState.Stopped, controller.Status.Icon);
        controller.Refresh();
        controller.Tick();
        Assert.Single(_factory.Created);

        controller.Apply(config, new AppSettings());
        Assert.Equal(2, _factory.Created.Count);
    }

    [Fact]
    public void EventsFromAReplacedSessionAreIgnored()
    {
        using SessionController controller = Create();
        PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config, new AppSettings());
        FakeSession first = _factory.Last;
        controller.Apply(config with { Preset = Presets.Music }, new AppSettings());
        _factory.Last.RunAll();

        first.RaiseError("Late failure.", willRetry: false);
        first.Raise(SessionState.WaitingForSource);
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
    }

    [Fact]
    public void ClickOnlyPlaysWhileRunning()
    {
        using SessionController controller = Create();
        Assert.False(controller.PlayClick());
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.False(controller.PlayClick());
        _factory.Last.RunAll();
        Assert.True(controller.PlayClick());
        Assert.Equal(1, _factory.Last.Clicks);
    }

    [Fact]
    public void DisposeStopsTheSession()
    {
        SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        controller.Dispose();
        Assert.True(_factory.Last.Disposed);
        controller.Refresh();
        controller.Tick();
        Assert.Null(controller.GetDiagnostics());
    }

    [Fact]
    public void WarnsWhenWindowsPlaysToAnotherDevice()
    {
        using SessionController controller = Create();
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();
        Assert.Equal(StatusNotice.None, controller.Status.Notice);
        Assert.Equal(IconState.Running, controller.Status.Icon);

        // The user picks the headphones as the Windows default device.
        _catalogue.Endpoints = [Devices.Cable(isDefault: false), Devices.Cable16(), Devices.Monitor("{m1}"), Devices.Monitor("{m2}"), Devices.Monitor("{m3}"), Devices.Headphones(isDefault: true)];
        int before = _statusChanges;
        controller.Refresh();
        Assert.Single(_factory.Created);
        Assert.Equal(AppStateKind.Running, controller.Status.Kind);
        Assert.Equal(StatusNotice.DefaultElsewhere, controller.Status.Notice);
        Assert.Equal(IconState.Problem, controller.Status.Icon);
        Assert.Equal("Windows sound is not going to VB-CABLE", controller.Status.Summary);
        Assert.StartsWith("Windows is sending sound to Headphones (Realtek(R) Audio), not VB-CABLE", controller.Status.Detail);
        Assert.True(_statusChanges > before);

        // And changes it back.
        _catalogue.Endpoints = Devices.ThreeMonitorRig();
        controller.Refresh();
        Assert.Equal(StatusNotice.None, controller.Status.Notice);
        Assert.Equal("Playing on 3 devices", controller.Status.Summary);
    }

    [Fact]
    public void NoDefaultDeviceWarningWhileSwitchedOffOrWithoutADefault()
    {
        using SessionController controller = Create();
        _catalogue.Endpoints = [Devices.Cable(isDefault: false), Devices.Monitor("{m1}"), Devices.Monitor("{m2}"), Devices.Monitor("{m3}")];
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();
        Assert.Equal(StatusNotice.None, controller.Status.Notice);

        _catalogue.Endpoints = [Devices.Cable(isDefault: false), Devices.Monitor("{m1}"), Devices.Monitor("{m2}"), Devices.Monitor("{m3}"), Devices.Headphones(isDefault: true)];
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings { Enabled = false });
        Assert.Equal(StatusNotice.None, controller.Status.Notice);
        Assert.Equal("Switched off", controller.Status.Summary);
    }

    [Fact]
    public void WarnsWhenTheCableSettingIsMissing()
    {
        LoopbackSwitch state = LoopbackSwitch.Missing;
        using var controller = new SessionController(_catalogue, _factory, _log.Add, _clock.Read, () => state);
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(StatusNotice.None, controller.Status.Notice);
        _factory.Last.RunAll();
        Assert.Equal(StatusNotice.CableSettingMissing, controller.Status.Notice);
        Assert.Equal(IconState.Problem, controller.Status.Icon);
        Assert.Equal("VB-CABLE needs a fix", controller.Status.Summary);
        Assert.Contains("installer", controller.Status.Detail);

        state = LoopbackSwitch.On;
        controller.Refresh();
        Assert.Equal(StatusNotice.None, controller.Status.Notice);
        Assert.Equal(IconState.Running, controller.Status.Icon);
    }

    [Fact]
    public void RenamingADeviceDoesNotCountAsAChange()
    {
        var a = SessionPlanner.Build(Devices.ThreeMonitorConfig(), new AppSettings(), Devices.ThreeMonitorRig()).Plan!;
        SessionPlan b = a with { Outputs = [.. a.Outputs.Select(o => o with { Name = "Renamed" })] };
        Assert.True(a.SameSignalPath(b));
        Assert.False(a.SameSignalPath(a with { Outputs = [.. a.Outputs.Take(2)] }));
        Assert.False(a.SameSignalPath(a with { SourceId = "{other}" }));
        Assert.False(a.SameSignalPath(null));
    }
}
