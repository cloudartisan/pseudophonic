using System.Numerics;

namespace Pseudophonic.Core;

/// <summary>Helpers for building a <see cref="SourceFormat"/> from what Windows reports about a stream.</summary>
public static class SourceFormats
{
    /// <summary>Mask for 5.1 with back surrounds (KSAUDIO_SPEAKER_5POINT1).</summary>
    public const uint Mask51Back = 0x3F;

    /// <summary>Mask for 5.1 with side surrounds (KSAUDIO_SPEAKER_5POINT1_SURROUND).</summary>
    public const uint Mask51Side = 0x60F;

    /// <summary>Mask for 7.1 with back and side surrounds (KSAUDIO_SPEAKER_7POINT1_SURROUND).</summary>
    public const uint Mask71 = 0x63F;

    /// <summary>
    /// A channel slot that carries no known position. It keeps its place in the interleaved
    /// stream but is not routed anywhere.
    /// </summary>
    public const Speaker Unassigned = 0;

    public static SourceFormat Mono(int sampleRate = 48000) =>
        new(sampleRate, [Speaker.FrontCentre]);

    public static SourceFormat Stereo(int sampleRate = 48000) =>
        new(sampleRate, [Speaker.FrontLeft, Speaker.FrontRight]);

    public static SourceFormat Surround51(int sampleRate = 48000, bool sideSurrounds = false) =>
        FromChannelMask(sampleRate, 6, sideSurrounds ? Mask51Side : Mask51Back);

    public static SourceFormat Surround71(int sampleRate = 48000) =>
        FromChannelMask(sampleRate, 8, Mask71);

    /// <summary>
    /// Build a format from a WAVEFORMATEXTENSIBLE channel mask. Channels appear in ascending bit order,
    /// which is the order Windows interleaves them in. A mask of 0 selects the usual layout for the
    /// channel count. Mask bits this app has no position for, and channels beyond the bits in the mask,
    /// become <see cref="Unassigned"/> slots so the interleaving stays correct.
    /// </summary>
    /// <param name="sampleRate">Stream sample rate in Hz.</param>
    /// <param name="channelCount">Number of interleaved channels in the stream.</param>
    /// <param name="channelMask">dwChannelMask, or 0 when unknown (plain WAVEFORMATEX).</param>
    /// <param name="preferSideSurrounds">When the mask is 0 and there are six channels, label the surrounds as side rather than back.</param>
    public static SourceFormat FromChannelMask(int sampleRate, int channelCount, uint channelMask, bool preferSideSurrounds = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        if (channelMask == 0)
        {
            channelMask = DefaultMask(channelCount, preferSideSurrounds);
        }

        var channels = new Speaker[channelCount];
        int index = 0;
        for (int bit = 0; bit < 32 && index < channelCount; bit++)
        {
            uint value = 1u << bit;
            if ((channelMask & value) != 0)
            {
                // Unknown positions keep their raw bit value: the mix matrix ignores what it cannot place.
                channels[index++] = (Speaker)value;
            }
        }

        while (index < channelCount)
        {
            channels[index++] = Unassigned;
        }

        return new SourceFormat(sampleRate, channels);
    }

    /// <summary>The channel mask describing a format, the inverse of <see cref="FromChannelMask"/>.</summary>
    public static uint ToChannelMask(SourceFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        uint mask = 0;
        foreach (Speaker speaker in format.Channels)
        {
            mask |= (uint)speaker;
        }

        return mask;
    }

    /// <summary>The layout Windows assumes for a channel count when no mask is given.</summary>
    public static uint DefaultMask(int channelCount, bool preferSideSurrounds = false) => channelCount switch
    {
        1 => (uint)Speaker.FrontCentre,
        2 => 0x3,
        3 => 0x7,
        4 => 0x33,
        5 => 0x37,
        6 => preferSideSurrounds ? Mask51Side : Mask51Back,
        7 => 0x70F,
        8 => Mask71,
        _ => channelCount >= 32 ? uint.MaxValue : (1u << channelCount) - 1,
    };

    /// <summary>True when the speaker value is one of the positions named in <see cref="Speaker"/>.</summary>
    public static bool IsKnown(Speaker speaker) =>
        BitOperations.PopCount((uint)speaker) == 1 && Enum.IsDefined(speaker);
}
