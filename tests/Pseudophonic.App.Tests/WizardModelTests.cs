using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

public class WizardModelTests
{
    private static WizardModel FirstRun(List<AudioEndpointInfo>? endpoints = null, AutostartState autostart = AutostartState.Off)
    {
        var model = new WizardModel(new PseudophonicConfig(), new AppSettings(), autostart);
        model.UpdateDevices(endpoints ?? Devices.ThreeMonitorRig());
        return model;
    }

    [Fact]
    public void CableChecksOnTheIdealRig()
    {
        CableCheck check = SetupChecks.Evaluate(Devices.ThreeMonitorRig());
        Assert.True(check.Installed);
        Assert.True(check.CableIsDefault);
        Assert.True(check.CableIsSurround);
        Assert.True(check.AllGood);
        Assert.Equal("Speakers (VB-Audio Virtual Cable)", check.CableName);
    }

    [Fact]
    public void CableChecksSpotStereoAndWrongDefault()
    {
        List<AudioEndpointInfo> endpoints = [Devices.Cable(channels: 2, isDefault: false), Devices.Cable16(), Devices.Headphones(isDefault: true)];
        CableCheck check = SetupChecks.Evaluate(endpoints);
        Assert.True(check.Installed);
        Assert.False(check.CableIsDefault);
        Assert.False(check.CableIsSurround);
        Assert.Equal(2, check.CableChannels);
        Assert.Equal("Headphones (Realtek(R) Audio)", check.DefaultDeviceName);
    }

    [Fact]
    public void MissingLoopbackSettingNeedsRepair()
    {
        Assert.False(SetupChecks.Evaluate(Devices.ThreeMonitorRig(), null, LoopbackSwitch.On).NeedsRepair);
        Assert.False(SetupChecks.Evaluate(Devices.ThreeMonitorRig(), null, LoopbackSwitch.Unknown).NeedsRepair);

        CableCheck missing = SetupChecks.Evaluate(Devices.ThreeMonitorRig(), null, LoopbackSwitch.Missing);
        Assert.True(missing.NeedsRepair);
        Assert.False(missing.AllGood);

        // With no cable there is nothing to repair: installing it comes first.
        Assert.False(SetupChecks.Evaluate([Devices.Monitor("{m1}")], null, LoopbackSwitch.Missing).NeedsRepair);
    }

    [Fact]
    public void LoopbackSettingIsReadFromTheRawRegistryValue()
    {
        Assert.Equal(LoopbackSwitch.Missing, LoopbackSwitchReader.Interpret(null));
        Assert.Equal(LoopbackSwitch.Missing, LoopbackSwitchReader.Interpret(0));
        Assert.Equal(LoopbackSwitch.On, LoopbackSwitchReader.Interpret(1));
        Assert.Equal(LoopbackSwitch.Unknown, LoopbackSwitchReader.Interpret("1"));
    }

    [Fact]
    public void WizardModelCarriesTheLoopbackSetting()
    {
        var model = new WizardModel(new PseudophonicConfig(), new AppSettings(), AutostartState.Off);
        model.UpdateDevices(Devices.ThreeMonitorRig(), LoopbackSwitch.Missing);
        Assert.True(model.Cable.NeedsRepair);

        // It warns but does not block: the user can still finish set-up.
        Assert.True(model.CanGoNext);
    }

    [Fact]
    public void SixteenChannelCableAloneDoesNotCountAsInstalled()
    {
        Assert.False(SetupChecks.Evaluate([Devices.Cable16(), Devices.Monitor("{m1}")]).Installed);
    }

    [Fact]
    public void CannotLeaveTheFirstPageWithoutTheCable()
    {
        WizardModel model = FirstRun([Devices.Monitor("{m1}")]);
        Assert.False(model.CanGoNext);
        Assert.NotNull(model.NextBlockedReason);
        Assert.False(model.Next());
        Assert.Equal(WizardPage.Cable, model.Page);

        // Installing it while the wizard is open unblocks the page.
        model.UpdateDevices(Devices.ThreeMonitorRig());
        Assert.True(model.CanGoNext);
    }

    [Fact]
    public void StereoCableDoesNotBlockTheWizard()
    {
        WizardModel model = FirstRun([Devices.Cable(channels: 2, isDefault: false), Devices.Monitor("{m1}")]);
        Assert.True(model.Next());
        Assert.Equal(WizardPage.DefaultDevice, model.Page);
        Assert.False(model.Cable.AllGood);
        Assert.True(model.CanGoNext);
    }

    [Fact]
    public void MonitorsArePreTickedAndCablesAreNotOffered()
    {
        WizardModel model = FirstRun();
        IReadOnlyList<OutputChoice> choices = model.Choices;
        Assert.Equal(["{m1}", "{m2}", "{m3}", "{phones}"], choices.Select(c => c.Id));
        Assert.Equal([true, true, true, false], choices.Select(c => c.Ticked));
        Assert.Equal(3, model.TickedCount);
    }

    [Fact]
    public void LaterDeviceChangesDoNotUndoTheUsersTicks()
    {
        WizardModel model = FirstRun();
        model.SetTicked("{m3}", false);
        model.SetTicked("{phones}", true);
        model.UpdateDevices(Devices.ThreeMonitorRig());
        Assert.Equal([true, true, false, true], model.Choices.Select(c => c.Ticked));
    }

    [Fact]
    public void AtLeastOneOutputIsNeeded()
    {
        WizardModel model = FirstRun([Devices.Cable(), Devices.Headphones()]);
        model.Next();
        model.Next();
        Assert.Equal(WizardPage.Outputs, model.Page);
        Assert.Equal(0, model.TickedCount);
        Assert.False(model.CanGoNext);
        model.SetTicked("{phones}", true);
        Assert.True(model.CanGoNext);
    }

    [Fact]
    public void WalkingThroughProducesAThreeScreenConfig()
    {
        WizardModel model = FirstRun();
        Assert.True(model.IsFirstPage);
        while (model.Page != WizardPage.Arrange)
        {
            Assert.True(model.Next());
        }

        Assert.Equal(["{m1}", "{m2}", "{m3}"], model.Layout.Items.Select(i => i.Id));
        model.Layout.MoveRight("{m1}");
        model.Layout.SetTrim("{m3}", 15);
        while (!model.IsLastPage)
        {
            Assert.True(model.Next());
        }

        Assert.False(model.CanGoNext);
        model.Preset = Presets.Shooter;
        PseudophonicConfig config = model.BuildConfig();
        Assert.Equal(["{m2}", "{m1}", "{m3}"], config.Outputs.Select(o => o.Id));
        Assert.Equal([-30.0, 0.0, 30.0], config.Outputs.Select(o => o.AzimuthDegrees));
        Assert.Equal(15, config.Outputs[2].TrimMs);
        Assert.Equal(Presets.Shooter, config.Preset);
        Assert.Null(config.SourceDeviceId);
        Assert.Equal(Devices.CableId, model.SourceId);

        AppSettings settings = model.BuildSettings(finished: true);
        Assert.True(settings.SetupComplete);
        Assert.True(settings.Enabled);
        Assert.Equal(WizardModel.PageCount, model.PageNumber);

        // The result is something the planner can start.
        Assert.NotNull(SessionPlanner.Build(config, settings, Devices.ThreeMonitorRig()).Plan);
    }

    [Fact]
    public void BackAndForthKeepsArrangement()
    {
        WizardModel model = FirstRun();
        model.Next();
        model.Next();
        model.Next();
        model.Layout.MoveRight("{m1}");
        model.Layout.SetPlacement("{m3}", Placement.Behind);
        Assert.True(model.Back());
        model.SetTicked("{phones}", true);
        model.Next();
        Assert.Equal(["{m2}", "{m1}", "{m3}", "{phones}"], model.Layout.Items.Select(i => i.Id));
        Assert.Equal(Placement.Behind, model.Layout.Find("{m3}")!.Placement);
        Assert.Equal(180, Math.Abs(model.BuildConfig().Outputs[2].AzimuthDegrees));
    }

    [Fact]
    public void RerunStartsFromTheSavedSetUp()
    {
        PseudophonicConfig saved = Devices.ThreeMonitorConfig() with { Preset = Presets.Music };
        saved = saved with { Outputs = [saved.Outputs[2], saved.Outputs[0] with { Enabled = false }, saved.Outputs[1]] };
        var model = new WizardModel(saved, new AppSettings { SetupComplete = true, VolumeMode = VolumeMode.ApplyInApp }, AutostartState.PerUser);
        List<AudioEndpointInfo> endpoints = Devices.ThreeMonitorRig();
        endpoints.RemoveAll(e => e.Id == "{m2}");
        model.UpdateDevices(endpoints);

        Assert.Equal(Presets.Music, model.Preset);
        Assert.True(model.StartWithWindows);
        Assert.Equal(VolumeMode.ApplyInApp, model.BuildSettings(finished: false).VolumeMode);
        OutputChoice unplugged = model.Choices.Single(c => c.Id == "{m2}");
        Assert.True(unplugged.Ticked);
        Assert.False(unplugged.Present);
        Assert.False(model.Choices.Single(c => c.Id == "{m1}").Ticked);
        Assert.Equal(["{m3}", "{m2}"], model.Layout.Items.Select(i => i.Id));
    }

    [Fact]
    public void AutostartDefaultsOnForAFirstRunAndIsLockedWhenTheInstallerSetIt()
    {
        Assert.True(FirstRun().StartWithWindows);
        Assert.True(FirstRun().CanChangeAutostart);
        WizardModel locked = FirstRun(autostart: AutostartState.MachineWide);
        Assert.True(locked.StartWithWindows);
        Assert.False(locked.CanChangeAutostart);

        var rerun = new WizardModel(Devices.ThreeMonitorConfig(), new AppSettings { SetupComplete = true }, AutostartState.Off);
        Assert.False(rerun.StartWithWindows);
    }

    [Fact]
    public void VolumeCheckResultIsStored()
    {
        WizardModel model = FirstRun();
        Assert.Null(model.VolumeCheckConclusive);
        model.SetVolumeCheckResult(new VolumeCalibrationResult(VolumeMode.AlreadyApplied, true, -30, -40, 10, 10, "ok"));
        Assert.True(model.VolumeCheckConclusive);
        Assert.Equal(VolumeMode.AlreadyApplied, model.BuildSettings(finished: true).VolumeMode);
    }

    [Fact]
    public void CancellingLeavesSetupIncompleteOnAFirstRun()
    {
        Assert.False(FirstRun().BuildSettings(finished: false).SetupComplete);
    }
}
