using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

public class SettingsModelTests
{
    private static SettingsModel Create(PseudophonicConfig? config = null, AppSettings? settings = null) =>
        new(config ?? Devices.ThreeMonitorConfig(), settings ?? new AppSettings { SetupComplete = true }, Devices.ThreeMonitorRig());

    [Fact]
    public void OpensCleanAndListsConfiguredDevicesFirst()
    {
        SettingsModel model = Create();
        Assert.False(model.IsDirty);
        Assert.Equal(["{m1}", "{m2}", "{m3}", "{phones}"], model.Rows.Select(r => r.Item.Id));
        Assert.Equal([true, true, true, false], model.Rows.Select(r => r.Item.Enabled));
        Assert.All(model.Rows, r => Assert.True(r.Present));
    }

    [Fact]
    public void UntouchedExtraDevicesAreNotSaved()
    {
        SettingsModel model = Create();
        Assert.Equal(3, model.BuildConfig().Outputs.Count);
        model.Layout.SetEnabled("{phones}", true);
        model.Layout.SetPlacement("{phones}", Placement.Behind);
        Assert.True(model.IsDirty);
        PseudophonicConfig config = model.BuildConfig();
        Assert.Equal(4, config.Outputs.Count);
        Assert.Equal(180, Math.Abs(config.Outputs[3].AzimuthDegrees));
    }

    [Fact]
    public void EditsMakeItDirtyAndSavingClearsIt()
    {
        SettingsModel model = Create();
        model.Layout.SetGain("{m2}", -4);
        Assert.True(model.IsDirty);
        PseudophonicConfig config = model.BuildConfig();
        Assert.Equal(-4, config.Outputs[1].GainDb);
        model.MarkSaved(config, model.BuildSettings());
        Assert.False(model.IsDirty);
    }

    [Fact]
    public void ChoosingAPresetLoadsItsValues()
    {
        SettingsModel model = Create();
        model.Preset = Presets.Music;
        Assert.Equal(Presets.Find(Presets.Music)!.Options, model.Options);
        Assert.Equal(Presets.Music, model.BuildConfig().Preset);
        Assert.True(model.IsDirty);
    }

    [Fact]
    public void EditingAValueTurnsThePresetIntoCustom()
    {
        SettingsModel model = Create();
        model.Preset = Presets.Shooter;
        model.TargetBufferMs = 80;
        Assert.Equal(Presets.Custom, model.Preset);
        PseudophonicConfig config = model.BuildConfig();
        Assert.Equal(Presets.Custom, config.Preset);
        Assert.Equal(80, config.ResolveOptions().TargetBufferMs);

        // The other values carried over from the preset that was showing.
        Assert.Equal(Presets.Find(Presets.Shooter)!.Options.LfeGainDb, config.ResolveOptions().LfeGainDb);
    }

    [Fact]
    public void SettingAValueToWhatItAlreadyIsKeepsThePreset()
    {
        SettingsModel model = Create();
        model.Spread = model.Spread;
        model.UpmixStereo = model.UpmixStereo;
        Assert.Equal(Presets.Racing, model.Preset);
        Assert.False(model.IsDirty);
    }

    [Fact]
    public void ValuesAreClamped()
    {
        SettingsModel model = Create();
        model.TargetBufferMs = 5000;
        model.Spread = 3;
        model.LfeGainDb = -500;
        Assert.Equal(500, model.TargetBufferMs);
        Assert.Equal(1, model.Spread);
        Assert.Equal(-60, model.LfeGainDb);
    }

    [Fact]
    public void SourceChoicesOfferAutomaticAndRealCablesOnly()
    {
        SettingsModel model = Create();
        IReadOnlyList<SourceChoice> choices = model.SourceChoices;
        Assert.Null(choices[0].Id);
        Assert.Contains("Speakers (VB-Audio Virtual Cable)", choices[0].Label);
        Assert.Equal([null, Devices.CableId], choices.Select(c => c.Id));

        model.SourceId = Devices.CableId;
        Assert.True(model.IsDirty);
        Assert.Equal(Devices.CableId, model.BuildConfig().SourceDeviceId);
    }

    [Fact]
    public void SavedSourceThatHasGoneIsStillListed()
    {
        SettingsModel model = Create(Devices.ThreeMonitorConfig() with { SourceDeviceId = "{gone}" });
        Assert.Contains(model.SourceChoices, c => c.Id == "{gone}" && c.Label.Contains("not connected"));
        Assert.False(model.IsDirty);
    }

    [Fact]
    public void VolumeModeIsAnAppSetting()
    {
        SettingsModel model = Create();
        model.VolumeMode = VolumeMode.ApplyInApp;
        Assert.True(model.IsDirty);
        Assert.Equal(VolumeMode.ApplyInApp, model.BuildSettings().VolumeMode);
        Assert.True(model.BuildSettings().SetupComplete);
    }

    [Fact]
    public void UnpluggedConfiguredDeviceStaysAndIsMarked()
    {
        SettingsModel model = Create();
        List<AudioEndpointInfo> endpoints = Devices.ThreeMonitorRig();
        endpoints.RemoveAll(e => e.Id is "{m2}" or "{phones}");
        model.UpdateDevices(endpoints);
        Assert.Equal(["{m1}", "{m2}", "{m3}"], model.Rows.Select(r => r.Item.Id));
        Assert.False(model.Rows[1].Present);
        Assert.Contains("not connected", model.Rows[1].DisplayName);
        Assert.False(model.IsDirty);
    }

    [Fact]
    public void ReorderingChangesTheAngles()
    {
        SettingsModel model = Create();
        model.Layout.MoveLeft("{m3}");
        PseudophonicConfig config = model.BuildConfig();
        Assert.Equal(["{m1}", "{m3}", "{m2}"], config.Outputs.Select(o => o.Id));
        Assert.Equal([-30.0, 0.0, 30.0], config.Outputs.Select(o => o.AzimuthDegrees));
    }

    [Fact]
    public void CustomPresetKeepsItsSavedValues()
    {
        PseudophonicConfig config = Devices.ThreeMonitorConfig() with
        {
            Preset = Presets.Custom,
            Options = new EngineOptions { TargetBufferMs = 75, Spread = 0.1, LfeGainDb = -12, UpmixStereo = false },
        };
        SettingsModel model = Create(config);
        Assert.Equal(Presets.Custom, model.Preset);
        Assert.Equal(75, model.TargetBufferMs);
        Assert.False(model.UpmixStereo);
        Assert.False(model.IsDirty);
        Assert.Equal(config.Options, model.BuildConfig().Options);
    }
}
