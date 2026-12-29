using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests;

public class MixMatrixTests
{
    private static readonly EngineOptions Defaults = new();

    public static TheoryData<int, string, double, bool> PowerCases()
    {
        var data = new TheoryData<int, string, double, bool>();
        foreach (int n in new[] { 1, 2, 3, 4, 5 })
        {
            foreach (string source in new[] { "mono", "stereo", "5.1", "5.1side", "7.1" })
            {
                data.Add(n, source, 0, true);
                data.Add(n, source, 0.5, true);
                data.Add(n, source, 1, false);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PowerCases))]
    public void EverySourceChannelIsPlayedAtUnitPower(int deviceCount, string sourceName, double spread, bool upmix)
    {
        SourceFormat source = Source(sourceName);
        foreach (int channels in new[] { 1, 2 })
        {
            MixMatrix matrix = MixMatrixBuilder.Build(source, Row(deviceCount, channels), Defaults with { Spread = spread, UpmixStereo = upmix });
            Assert.Equal(deviceCount * channels, matrix.SpeakerCount);
            for (int s = 0; s < source.Channels.Count; s++)
            {
                double expected = source.Channels[s] == Speaker.Lfe ? Math.Pow(10, Defaults.LfeGainDb / 10) : 1;
                Assert.Equal(expected, matrix.ChannelPower(s), 4);
                for (int speaker = 0; speaker < matrix.SpeakerCount; speaker++)
                {
                    Assert.True(matrix[speaker, s] >= 0, "Gains are never negative.");
                }
            }
        }
    }

    [Fact]
    public void SingleStereoDeviceIsAPlainDownmix()
    {
        SourceFormat source = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(1), Defaults);
        float half = MathF.Sqrt(0.5f);
        AssertRow(m, source, Speaker.FrontLeft, 1, 0);
        AssertRow(m, source, Speaker.FrontRight, 0, 1);
        AssertRow(m, source, Speaker.FrontCentre, half, half);
        AssertRow(m, source, Speaker.BackLeft, 1, 0);
        AssertRow(m, source, Speaker.BackRight, 0, 1);
        float lfe = (float)(Math.Pow(10, -6 / 20.0) * half);
        AssertRow(m, source, Speaker.Lfe, lfe, lfe);
    }

    [Fact]
    public void SingleMonoDeviceGetsEverything()
    {
        SourceFormat source = SourceFormats.Surround71();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(1, channels: 1), Defaults);
        for (int s = 0; s < source.Channels.Count; s++)
        {
            float expected = source.Channels[s] == Speaker.Lfe ? (float)Math.Pow(10, -6 / 20.0) : 1f;
            Assert.Equal(expected, m[0, s], 4);
        }
    }

    [Fact]
    public void StereoOnOneStereoDevicePassesStraightThroughWithUpmixOn()
    {
        SourceFormat source = SourceFormats.Stereo();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(1), Defaults);
        AssertRow(m, source, Speaker.FrontLeft, 1, 0);
        AssertRow(m, source, Speaker.FrontRight, 0, 1);
    }

    [Fact]
    public void ThreeMonitorsPutEachFrontChannelOnItsOwnMonitor()
    {
        SourceFormat source = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(3), Defaults);
        Assert.Equal([1, 0, 0], DevicePowers(m, source, Speaker.FrontLeft));
        Assert.Equal([0, 1, 0], DevicePowers(m, source, Speaker.FrontCentre));
        Assert.Equal([0, 0, 1], DevicePowers(m, source, Speaker.FrontRight));
        Assert.Equal([1, 0, 0], DevicePowers(m, source, Speaker.BackLeft));
        Assert.Equal([0, 0, 1], DevicePowers(m, source, Speaker.BackRight));

        // The surrounds sit on the very outside speaker, further out than the front pair.
        int backLeft = IndexOf(source, Speaker.BackLeft);
        Assert.Equal(1, m[m.SpeakerIndex(0, 0), backLeft], 4);
        Assert.Equal(0, m[m.SpeakerIndex(0, 1), backLeft], 4);

        // LFE is everywhere, equally.
        int lfe = IndexOf(source, Speaker.Lfe);
        for (int speaker = 1; speaker < m.SpeakerCount; speaker++)
        {
            Assert.Equal(m[0, lfe], m[speaker, lfe], 5);
        }
    }

    [Fact]
    public void TwoMonitorsPutTheCentreChannelOnTheInnerSpeakers()
    {
        SourceFormat source = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(2), Defaults);
        int centre = IndexOf(source, Speaker.FrontCentre);
        Assert.Equal(0, m[m.SpeakerIndex(0, 0), centre], 4);
        Assert.Equal(0.7071, m[m.SpeakerIndex(0, 1), centre], 3);
        Assert.Equal(0.7071, m[m.SpeakerIndex(1, 0), centre], 3);
        Assert.Equal(0, m[m.SpeakerIndex(1, 1), centre], 4);
        Assert.Equal([1, 0], DevicePowers(m, source, Speaker.FrontLeft));
        Assert.Equal([0, 1], DevicePowers(m, source, Speaker.FrontRight));
    }

    [Fact]
    public void FiveMonitorsKeepTheFrontStageInsideAndGiveTheOuterPairToTheSurrounds()
    {
        SourceFormat source = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(5), Defaults);
        Assert.Equal([0, 1, 0, 0, 0], DevicePowers(m, source, Speaker.FrontLeft));
        Assert.Equal([0, 0, 1, 0, 0], DevicePowers(m, source, Speaker.FrontCentre));
        Assert.Equal([0, 0, 0, 1, 0], DevicePowers(m, source, Speaker.FrontRight));
        Assert.Equal([1, 0, 0, 0, 0], DevicePowers(m, source, Speaker.BackLeft));
        Assert.Equal([0, 0, 0, 0, 1], DevicePowers(m, source, Speaker.BackRight));
    }

    [Fact]
    public void ARealRearSpeakerTakesTheRearChannels()
    {
        var outputs = Row(3).ToList();
        outputs.Add(new OutputSpec { Id = "rear", Name = "rear", AzimuthDegrees = 180, Channels = 1 });

        var seven = new SourceFormat(48000, [.. SourceFormats.Surround71().Channels, Speaker.BackCentre]);
        MixMatrix m = MixMatrixBuilder.Build(seven, outputs, Defaults);
        Assert.Equal([0, 0, 0, 1], DevicePowers(m, seven, Speaker.BackCentre));
        Assert.Equal(0, DevicePowers(m, seven, Speaker.FrontLeft)[3]);
        Assert.Equal(0, DevicePowers(m, seven, Speaker.FrontCentre)[3]);

        // Back left is nearer the rear speaker than side left is, and neither reaches the right-hand monitor.
        double[] side = DevicePowers(m, seven, Speaker.SideLeft);
        double[] back = DevicePowers(m, seven, Speaker.BackLeft);
        Assert.True(back[3] > side[3] && side[3] > 0.1, $"side {side[3]}, back {back[3]}");
        Assert.True(side[0] > 0.1);
        Assert.Equal(0, side[2]);
        Assert.Equal(0, back[2]);
        Assert.Equal(1, side.Sum(), 4);

        // The mirror image holds on the right.
        double[] sideRight = DevicePowers(m, seven, Speaker.SideRight);
        Assert.Equal(side[3], sideRight[3], 4);
        Assert.Equal(side[0], sideRight[2], 4);
    }

    [Fact]
    public void SideSpeakersTakeTheSurroundsOutright()
    {
        var outputs = Row(3).ToList();
        outputs.Add(new OutputSpec { Id = "sl", Name = "sl", AzimuthDegrees = -110, Channels = 1 });
        outputs.Add(new OutputSpec { Id = "sr", Name = "sr", AzimuthDegrees = 110, Channels = 1 });
        SourceFormat source = SourceFormats.Surround51(sideSurrounds: true);
        MixMatrix m = MixMatrixBuilder.Build(source, outputs, Defaults);
        Assert.Equal([0, 0, 0, 1, 0], DevicePowers(m, source, Speaker.SideLeft));
        Assert.Equal([0, 0, 0, 0, 1], DevicePowers(m, source, Speaker.SideRight));
        Assert.Equal([1, 0, 0, 0, 0], DevicePowers(m, source, Speaker.FrontLeft));
    }

    [Fact]
    public void OnlySurroundDevicesStillPlayEverything()
    {
        OutputSpec[] outputs =
        [
            new OutputSpec { Id = "l", Name = "l", AzimuthDegrees = -90, Channels = 1 },
            new OutputSpec { Id = "r", Name = "r", AzimuthDegrees = 90, Channels = 1 },
        ];
        SourceFormat source = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(source, outputs, Defaults);
        Assert.True(DevicePowers(m, source, Speaker.FrontLeft)[0] > 0.5);
        Assert.Equal(0.5, DevicePowers(m, source, Speaker.FrontCentre)[0], 3);
        Assert.True(DevicePowers(m, source, Speaker.BackRight)[1] > 0.9);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void StereoUpmixFillsTheMiddleAndKeepsTheSidesApart(int deviceCount)
    {
        SourceFormat source = SourceFormats.Stereo();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(deviceCount), Defaults);

        // Left falls away steadily from the leftmost speaker to the rightmost, and right mirrors it.
        for (int speaker = 1; speaker < m.SpeakerCount; speaker++)
        {
            Assert.True(m[speaker, 0] < m[speaker - 1, 0], $"left gain should fall at speaker {speaker}");
            Assert.Equal(m[speaker, 0], m[m.SpeakerCount - 1 - speaker, 1], 5);
        }

        Assert.Equal(0, m[m.SpeakerCount - 1, 0], 5);
        Assert.Equal(0, m[0, 1], 5);

        // A sound equally in both channels is loudest in the middle, and no speaker is silent.
        float edge = m[0, 0] + m[0, 1];
        float middle = m[(m.SpeakerCount / 2) - 1, 0] + m[(m.SpeakerCount / 2) - 1, 1];
        Assert.True(middle > edge, $"middle {middle} should exceed edge {edge}");
        for (int speaker = 0; speaker < m.SpeakerCount; speaker++)
        {
            Assert.True(m[speaker, 0] + m[speaker, 1] > 0.2f);
        }
    }

    [Fact]
    public void StereoWithoutUpmixStaysOnTheFrontStage()
    {
        SourceFormat source = SourceFormats.Stereo();
        MixMatrix m = MixMatrixBuilder.Build(source, Row(3), Defaults with { UpmixStereo = false });
        Assert.Equal([1, 0, 0], DevicePowers(m, source, Speaker.FrontLeft));
        Assert.Equal([0, 0, 1], DevicePowers(m, source, Speaker.FrontRight));
    }

    [Theory]
    [InlineData(1, 0.0)]
    [InlineData(2, 0.0)]
    [InlineData(3, 0.0)]
    [InlineData(4, 0.0)]
    [InlineData(5, 0.0)]
    [InlineData(3, 0.5)]
    [InlineData(5, 1.0)]
    public void ASoundPannedLeftToRightMovesSteadilyAcrossTheSpeakers(int deviceCount, double spread)
    {
        // Pan a sound across the 5.1 front stage the way a game does (constant power between FL and FC, then
        // FC and FR) and follow where its power sits across the speakers.
        SourceFormat surround = SourceFormats.Surround51();
        MixMatrix m = MixMatrixBuilder.Build(surround, Row(deviceCount), Defaults with { Spread = spread });
        double previous = double.NegativeInfinity;
        for (int step = 0; step <= 200; step++)
        {
            double pan = (step / 100.0) - 1;
            var gains = new double[surround.Channels.Count];
            double angle = Math.Abs(pan) * Math.PI / 2;
            gains[IndexOf(surround, Speaker.FrontCentre)] = Math.Cos(angle);
            gains[IndexOf(surround, pan < 0 ? Speaker.FrontLeft : Speaker.FrontRight)] = Math.Sin(angle);
            double centroid = Centroid(m, gains);
            Assert.True(centroid >= previous - 1e-6, $"centroid went backwards at pan {pan}: {previous} then {centroid}");
            previous = centroid;
        }

        // The same for a stereo source panned from L to R through the upmix.
        SourceFormat stereo = SourceFormats.Stereo();
        m = MixMatrixBuilder.Build(stereo, Row(deviceCount), Defaults with { Spread = spread });
        previous = double.NegativeInfinity;
        double first = 0, last = 0;
        for (int step = 0; step <= 100; step++)
        {
            double angle = step / 100.0 * Math.PI / 2;
            double centroid = Centroid(m, [Math.Cos(angle), Math.Sin(angle)]);
            Assert.True(centroid >= previous - 1e-6, $"stereo centroid went backwards at step {step}");
            previous = centroid;
            first = step == 0 ? centroid : first;
            last = centroid;
        }

        Assert.True(first < 0 && last > 0);
        Assert.Equal(-first, last, 4);
    }

    [Fact]
    public void OutputGainScalesThatDeviceOnly()
    {
        SourceFormat source = SourceFormats.Surround51();
        OutputSpec[] plain = Row(3);
        OutputSpec[] trimmed = [plain[0], plain[1] with { GainDb = -6 }, plain[2]];
        MixMatrix a = MixMatrixBuilder.Build(source, plain, Defaults);
        MixMatrix b = MixMatrixBuilder.Build(source, trimmed, Defaults);
        double factor = Math.Pow(10, -6 / 20.0);
        for (int speaker = 0; speaker < a.SpeakerCount; speaker++)
        {
            for (int s = 0; s < source.Channels.Count; s++)
            {
                double expected = a.Speakers[speaker].OutputIndex == 1 ? a[speaker, s] * factor : a[speaker, s];
                Assert.Equal(expected, b[speaker, s], 5);
            }
        }
    }

    [Fact]
    public void ChannelsWithNoKnownPositionAreSilentAndTheInBetweenFrontOnesArePlaced()
    {
        // What the Windows layer can hand over: a slot with no mask bit, the two "of centre" front positions
        // some 7.1 layouts use, and a bit this app has never heard of (top centre).
        var source = new SourceFormat(48000,
        [
            Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe,
            (Speaker)0x40, (Speaker)0x80, (Speaker)0, (Speaker)0x800,
        ]);

        foreach (int deviceCount in new[] { 1, 3, 5 })
        {
            MixMatrix m = MixMatrixBuilder.Build(source, Row(deviceCount), Defaults);
            Assert.Equal(0, m.ChannelPower(6), 6);
            Assert.Equal(0, m.ChannelPower(7), 6);
            Assert.Equal(1, m.ChannelPower(4), 4);
            Assert.Equal(1, m.ChannelPower(5), 4);

            double left = Centroid(m, Only(source, 0));
            double leftOfCentre = Centroid(m, Only(source, 4));
            double centre = Centroid(m, Only(source, 2));
            double rightOfCentre = Centroid(m, Only(source, 5));
            double right = Centroid(m, Only(source, 1));
            Assert.True(left < leftOfCentre && leftOfCentre < centre, $"{left} < {leftOfCentre} < {centre}");
            Assert.True(centre < rightOfCentre && rightOfCentre < right, $"{centre} < {rightOfCentre} < {right}");
        }

        // The same through the mask decoder, and through a whole engine.
        SourceFormat wide = SourceFormats.FromChannelMask(48000, 8, 0xFF);
        Assert.Equal((Speaker)0x40, wide.Channels[6]);
        using var engine = new SyncEngine(wide, Row(3), Defaults);
        engine.Push(new float[8 * 480]);
        Assert.Equal(480, engine.GetStats().FramesPushed);
    }

    [Fact]
    public void ChannelsBeyondTheSecondOfADeviceAreLeftSilent()
    {
        SourceFormat source = SourceFormats.Surround51();
        OutputSpec[] outputs = [new OutputSpec { Id = "avr", Name = "avr", Channels = 6 }];
        MixMatrix m = MixMatrixBuilder.Build(source, outputs, Defaults);
        Assert.Equal(6, m.SpeakerCount);
        for (int s = 0; s < 6; s++)
        {
            for (int speaker = 2; speaker < 6; speaker++)
            {
                Assert.Equal(0, m[speaker, s]);
            }
        }

        Assert.Equal(1, m.ChannelPower(0), 4);
    }

    [Fact]
    public void NoOutputsGivesAnEmptyMatrix()
    {
        MixMatrix m = MixMatrixBuilder.Build(SourceFormats.Stereo(), [], Defaults);
        Assert.Equal(0, m.SpeakerCount);
        Assert.Equal(0, m.ChannelPower(0));
    }

    internal static OutputSpec[] Row(int count, int channels = 2)
    {
        var places = OutputLayout.Arrange(count);
        return [.. places.Select((p, i) => new OutputSpec
        {
            Id = $"dev{i}",
            Name = $"Monitor {i + 1}",
            AzimuthDegrees = p.AzimuthDegrees,
            WidthDegrees = p.WidthDegrees,
            Channels = channels,
        })];
    }

    private static SourceFormat Source(string name) => name switch
    {
        "mono" => SourceFormats.Mono(),
        "stereo" => SourceFormats.Stereo(),
        "5.1" => SourceFormats.Surround51(),
        "5.1side" => SourceFormats.Surround51(sideSurrounds: true),
        "7.1" => SourceFormats.Surround71(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static int IndexOf(SourceFormat source, Speaker speaker) => source.Channels.ToList().IndexOf(speaker);

    private static double[] Only(SourceFormat source, int channel)
    {
        var gains = new double[source.Channels.Count];
        gains[channel] = 1;
        return gains;
    }

    private static void AssertRow(MixMatrix m, SourceFormat source, Speaker speaker, float left, float right)
    {
        int s = IndexOf(source, speaker);
        Assert.Equal(left, m[0, s], 4);
        Assert.Equal(right, m[1, s], 4);
    }

    /// <summary>Share of a channel's power in each device, rounded so exact placements compare equal.</summary>
    private static double[] DevicePowers(MixMatrix m, SourceFormat source, Speaker speaker)
    {
        int s = IndexOf(source, speaker);
        return [.. Enumerable.Range(0, m.OutputCount).Select(i => Math.Round(m.OutputPower(i, s), 4))];
    }

    /// <summary>Power-weighted mean direction of a sound that the source carries with the given channel amplitudes.</summary>
    private static double Centroid(MixMatrix m, double[] sourceGains)
    {
        double weighted = 0, total = 0;
        for (int speaker = 0; speaker < m.SpeakerCount; speaker++)
        {
            double amplitude = 0;
            for (int s = 0; s < sourceGains.Length; s++)
            {
                amplitude += m[speaker, s] * sourceGains[s];
            }

            weighted += amplitude * amplitude * m.Speakers[speaker].AzimuthDegrees;
            total += amplitude * amplitude;
        }

        return weighted / total;
    }
}
