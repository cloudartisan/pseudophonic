using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests;

public class SourceFormatsTests
{
    [Fact]
    public void MaskIsDecodedInAscendingBitOrder()
    {
        SourceFormat format = SourceFormats.FromChannelMask(48000, 6, 0x60F);
        Assert.Equal(
            [Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.SideLeft, Speaker.SideRight],
            format.Channels);
        Assert.Equal(48000, format.SampleRate);
        Assert.Equal(0x60Fu, SourceFormats.ToChannelMask(format));
    }

    [Theory]
    [InlineData(1, new[] { Speaker.FrontCentre })]
    [InlineData(2, new[] { Speaker.FrontLeft, Speaker.FrontRight })]
    [InlineData(4, new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.BackLeft, Speaker.BackRight })]
    [InlineData(6, new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackLeft, Speaker.BackRight })]
    [InlineData(8, new[] { Speaker.FrontLeft, Speaker.FrontRight, Speaker.FrontCentre, Speaker.Lfe, Speaker.BackLeft, Speaker.BackRight, Speaker.SideLeft, Speaker.SideRight })]
    public void ZeroMaskUsesTheUsualLayout(int channels, Speaker[] expected)
    {
        Assert.Equal(expected, SourceFormats.FromChannelMask(44100, channels, 0).Channels);
    }

    [Fact]
    public void ZeroMaskSixChannelsCanPreferSideSurrounds()
    {
        SourceFormat format = SourceFormats.FromChannelMask(48000, 6, 0, preferSideSurrounds: true);
        Assert.Equal(Speaker.SideLeft, format.Channels[4]);
        Assert.Equal(Speaker.SideRight, format.Channels[5]);
    }

    [Fact]
    public void ChannelCountAlwaysMatchesTheStream()
    {
        // More channels than mask bits: the extras are unassigned.
        SourceFormat sparse = SourceFormats.FromChannelMask(48000, 4, 0x3);
        Assert.Equal([Speaker.FrontLeft, Speaker.FrontRight, SourceFormats.Unassigned, SourceFormats.Unassigned], sparse.Channels);

        // More mask bits than channels: the first ones win.
        SourceFormat crowded = SourceFormats.FromChannelMask(48000, 2, 0x3F);
        Assert.Equal([Speaker.FrontLeft, Speaker.FrontRight], crowded.Channels);

        // Bits with no named position keep their slot.
        SourceFormat legacy = SourceFormats.FromChannelMask(48000, 8, 0xFF);
        Assert.Equal(8, legacy.Channels.Count);
        Assert.False(SourceFormats.IsKnown(legacy.Channels[6]));
        Assert.True(SourceFormats.IsKnown(legacy.Channels[0]));
        Assert.False(SourceFormats.IsKnown(SourceFormats.Unassigned));
    }

    [Fact]
    public void ShortcutsMatchTheMasks()
    {
        Assert.Equal(SourceFormats.Mask51Back, SourceFormats.ToChannelMask(SourceFormats.Surround51()));
        Assert.Equal(SourceFormats.Mask51Side, SourceFormats.ToChannelMask(SourceFormats.Surround51(sideSurrounds: true)));
        Assert.Equal(SourceFormats.Mask71, SourceFormats.ToChannelMask(SourceFormats.Surround71()));
        Assert.Equal(2, SourceFormats.Stereo(44100).Channels.Count);
        Assert.Single(SourceFormats.Mono().Channels);
    }
}
