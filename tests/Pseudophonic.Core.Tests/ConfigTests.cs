using System.Text.Json;
using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests;

public class ConfigTests
{
    private static PseudophonicConfig Sample() => new()
    {
        SourceDeviceId = "{0.0.0.00000000}.{virtual-cable}",
        Preset = Presets.Custom,
        Options = new EngineOptions { TargetBufferMs = 55, UpmixStereo = false, LfeGainDb = -12, Spread = 0.3, MaxRateAdjust = 0.002 },
        Outputs =
        [
            new OutputConfig { Id = "hdmi-1", Name = "AOC I2757 (left)", AzimuthDegrees = -30, WidthDegrees = 18, TrimMs = 2.5, GainDb = -1.5 },
            new OutputConfig { Id = "hdmi-2", Name = "AOC I2757 (centre)" },
            new OutputConfig { Id = "hdmi-3", Name = "AOC I2757 (right)", AzimuthDegrees = 30, WidthDegrees = 18, Enabled = false },
        ],
    };

    [Fact]
    public void RoundTripsThroughJson()
    {
        PseudophonicConfig original = Sample();
        string json = ConfigStore.Serialise(original);
        PseudophonicConfig loaded = ConfigStore.Deserialise(json);

        Assert.Equal(original.SourceDeviceId, loaded.SourceDeviceId);
        Assert.Equal(original.Preset, loaded.Preset);
        Assert.Equal(original.Options, loaded.Options);
        Assert.Equal(original.Outputs, loaded.Outputs);
        Assert.Equal(PseudophonicConfig.CurrentVersion, loaded.Version);
        Assert.Equal(json, ConfigStore.Serialise(loaded));

        // Camel-case names, indented: the file is meant to be readable and hand-editable.
        Assert.Contains("\"sourceDeviceId\"", json);
        Assert.Contains("\"azimuthDegrees\": -30", json);
        Assert.Contains("\n", json);
    }

    [Fact]
    public void RoundTripsThroughAFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "pseudophonic-tests-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "nested", "config.json");
        try
        {
            Assert.Equal(new PseudophonicConfig().Preset, ConfigStore.Load(path).Preset);
            ConfigStore.Save(path, Sample());
            ConfigStore.Save(path, Sample() with { SourceDeviceId = "second" });
            PseudophonicConfig loaded = ConfigStore.Load(path);
            Assert.Equal("second", loaded.SourceDeviceId);
            Assert.Equal(3, loaded.Outputs.Count);
            Assert.False(File.Exists(path + ".tmp"));

            File.WriteAllText(path, "{ this is not json");
            Assert.Throws<JsonException>(() => ConfigStore.Load(path));
            PseudophonicConfig fallback = ConfigStore.LoadOrDefault(path, out string? error);
            Assert.NotNull(error);
            Assert.Empty(fallback.Outputs);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ADamagedFileIsSetAsideNotLost()
    {
        string directory = Path.Combine(Path.GetTempPath(), "pseudophonic-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "config.json");
        var when = new DateTime(2026, 3, 9, 7, 5, 2);
        try
        {
            Assert.Null(ConfigStore.SetAside(path, when));

            File.WriteAllText(path, "{ this is not json");
            ConfigStore.LoadOrDefault(path, out string? error);
            Assert.NotNull(error);
            string? first = ConfigStore.SetAside(path, when);
            Assert.Equal(Path.Combine(directory, "config.bad-20260309-070502.json"), first);
            Assert.False(File.Exists(path));
            Assert.Equal("{ this is not json", File.ReadAllText(first!));

            // A new config can be saved, and a second bad file in the same second does not overwrite the first.
            ConfigStore.Save(path, Sample());
            File.WriteAllText(path, "also bad");
            string? second = ConfigStore.SetAside(path, when);
            Assert.Equal(Path.Combine(directory, "config.bad-20260309-070502-2.json"), second);
            Assert.Equal("{ this is not json", File.ReadAllText(first!));
            Assert.Equal("also bad", File.ReadAllText(second!));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HandWrittenJsonWithGapsAndCommentsLoads()
    {
        const string Json = """
            {
              // Only what differs from the defaults.
              "Preset": "shooter",
              "outputs": [
                { "id": "a", "azimuthDegrees": 400, "trimMs": -5, "widthDegrees": 500 },
                { "id": "a", "name": "duplicate" },
                { "id": "", "name": "no id" },
                { "id": "b", "gainDb": 99, },
              ],
            }
            """;
        PseudophonicConfig config = ConfigStore.Deserialise(Json);
        Assert.Equal(Presets.Shooter, config.Preset);
        Assert.Null(config.SourceDeviceId);
        Assert.Equal(2, config.Outputs.Count);
        Assert.Equal(40, config.Outputs[0].AzimuthDegrees, 9);
        Assert.Equal(0, config.Outputs[0].TrimMs);
        Assert.Equal(120, config.Outputs[0].WidthDegrees);
        Assert.True(config.Outputs[0].Enabled);
        Assert.Equal(12, config.Outputs[1].GainDb);
        Assert.Equal(20, config.Outputs[1].WidthDegrees);
        Assert.Equal(new EngineOptions(), config.Options);

        // A partly filled options block keeps the defaults for what it leaves out.
        PseudophonicConfig partial = ConfigStore.Deserialise("""{ "options": { "spread": 0.4 } }""");
        Assert.Equal(new EngineOptions { Spread = 0.4 }, partial.Options);
        Assert.Equal(Presets.Default, partial.Preset);
    }

    [Fact]
    public void NormaliseClampsOptions()
    {
        PseudophonicConfig config = new PseudophonicConfig
        {
            Preset = " ",
            Options = new EngineOptions { TargetBufferMs = 1, Spread = 7, MaxRateAdjust = 0.5, LfeGainDb = double.NaN },
        }.Normalise();
        Assert.Equal(Presets.Default, config.Preset);
        Assert.Equal(10, config.Options.TargetBufferMs);
        Assert.Equal(1, config.Options.Spread);
        Assert.Equal(0.02, config.Options.MaxRateAdjust);
        Assert.Equal(-6, config.Options.LfeGainDb);
    }

    [Fact]
    public void PresetSelectsOptionsUnlessCustom()
    {
        PseudophonicConfig config = Sample();
        Assert.Equal(config.Options, config.ResolveOptions());
        Assert.Equal(Presets.Find(Presets.Music)!.Options, (config with { Preset = Presets.Music }).ResolveOptions());
        Assert.Equal(config.Options, (config with { Preset = "Something from a newer version" }).ResolveOptions());
    }

    [Fact]
    public void PresetsAreDistinctAndWithinRange()
    {
        Assert.Equal([Presets.Racing, Presets.Shooter, Presets.Music], Presets.All.Select(p => p.Name));
        Assert.Equal(3, Presets.All.Select(p => p.Options).Distinct().Count());
        Assert.Null(Presets.Find(Presets.Custom));
        Assert.Null(Presets.Find(null));
        Assert.Same(Presets.All[0], Presets.Find("RACING"));
        foreach (Preset preset in Presets.All)
        {
            // A preset must survive normalisation unchanged, or loading a config would alter it.
            var config = new PseudophonicConfig { Preset = Presets.Custom, Options = preset.Options };
            Assert.Equal(preset.Options, config.Normalise().Options);
            Assert.False(string.IsNullOrWhiteSpace(preset.Description));
        }

        // Sharpest placement for the shooter, widest for music.
        Assert.True(Presets.Find(Presets.Shooter)!.Options.Spread < Presets.Find(Presets.Racing)!.Options.Spread);
        Assert.True(Presets.Find(Presets.Racing)!.Options.Spread < Presets.Find(Presets.Music)!.Options.Spread);
    }

    [Fact]
    public void OutputConfigBecomesAnOutputSpec()
    {
        OutputSpec spec = Sample().Outputs[0].ToSpec(44100, 1);
        Assert.Equal("hdmi-1", spec.Id);
        Assert.Equal(-30, spec.AzimuthDegrees);
        Assert.Equal(18, spec.WidthDegrees);
        Assert.Equal(2.5, spec.TrimMs);
        Assert.Equal(-1.5, spec.GainDb);
        Assert.Equal(44100, spec.SampleRate);
        Assert.Equal(1, spec.Channels);
    }
}

public class OutputLayoutTests
{
    [Fact]
    public void ThreeMonitorsSitThirtyDegreesApart()
    {
        var places = OutputLayout.Arrange(3);
        Assert.Equal([-30.0, 0.0, 30.0], places.Select(p => p.AzimuthDegrees));
        Assert.All(places, p => Assert.Equal(18, p.WidthDegrees));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    public void RowsAreSymmetricalOrderedAndStayInFront(int count)
    {
        var places = OutputLayout.Arrange(count);
        Assert.Equal(count, places.Count);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(-places[count - 1 - i].AzimuthDegrees, places[i].AzimuthDegrees, 3);
            Assert.InRange(Math.Abs(places[i].AzimuthDegrees), 0, MixMatrixBuilder.FrontLimitDegrees);
            if (i > 0)
            {
                Assert.True(places[i].AzimuthDegrees > places[i - 1].AzimuthDegrees);

                // Speakers of neighbouring devices do not overlap.
                Assert.True(places[i].AzimuthDegrees - places[i - 1].AzimuthDegrees >= places[i].WidthDegrees);
            }
        }
    }

    [Fact]
    public void AnExplicitArcIsDividedEvenly()
    {
        var places = OutputLayout.Arrange(2, totalArcDegrees: 100);
        Assert.Equal([-25.0, 25.0], places.Select(p => p.AzimuthDegrees));
        Assert.Equal(30, places[0].WidthDegrees);
        Assert.Empty(OutputLayout.Arrange(0));
    }

    [Fact]
    public void ArrangingConfigsSkipsDisabledDevicesAndKeepsEverythingElse()
    {
        OutputConfig[] outputs =
        [
            new OutputConfig { Id = "a", TrimMs = 3 },
            new OutputConfig { Id = "b", Enabled = false, AzimuthDegrees = 77 },
            new OutputConfig { Id = "c", GainDb = -2 },
        ];
        var arranged = OutputLayout.Arrange(outputs);
        Assert.Equal(-15, arranged[0].AzimuthDegrees);
        Assert.Equal(3, arranged[0].TrimMs);
        Assert.Equal(77, arranged[1].AzimuthDegrees);
        Assert.Equal(15, arranged[2].AzimuthDegrees);
        Assert.Equal(-2, arranged[2].GainDb);
    }
}
