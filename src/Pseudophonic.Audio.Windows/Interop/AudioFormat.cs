using System.Numerics;
using Pseudophonic.Core;

namespace Pseudophonic.Audio.Windows.Interop;

/// <summary>The parts of a WAVEFORMATEX or WAVEFORMATEXTENSIBLE that Pseudophonic cares about.</summary>
internal readonly record struct AudioFormat(int SampleRate, int Channels, uint ChannelMask, int BitsPerSample, bool IsFloat)
{
    public bool IsFloat32 => IsFloat && BitsPerSample == 32;

    /// <summary>Reads a format from native memory (for example a GetMixFormat result). Does not free it.</summary>
    public static unsafe AudioFormat Parse(nint pointer)
    {
        WaveFormatExtensible* f = (WaveFormatExtensible*)pointer;
        int channels = f->Channels;
        bool extensible = f->FormatTag == Native.WaveFormatExtensibleTag && f->CbSize >= 22;
        bool isFloat = extensible ? f->SubFormat == Native.SubTypeIeeeFloat : f->FormatTag == Native.WaveFormatIeeeFloat;
        uint mask = extensible ? f->ChannelMask : 0;
        if (BitOperations.PopCount(mask) != channels)
        {
            mask = DefaultMask(channels);
        }
        return new AudioFormat((int)f->SamplesPerSec, channels, mask, f->BitsPerSample, isFloat);
    }

    /// <summary>Builds a 32-bit float WAVEFORMATEXTENSIBLE.</summary>
    public static WaveFormatExtensible BuildFloat(int sampleRate, int channels, uint channelMask)
    {
        ushort blockAlign = (ushort)(channels * sizeof(float));
        return new WaveFormatExtensible
        {
            FormatTag = Native.WaveFormatExtensibleTag,
            Channels = (ushort)channels,
            SamplesPerSec = (uint)sampleRate,
            AvgBytesPerSec = (uint)(sampleRate * blockAlign),
            BlockAlign = blockAlign,
            BitsPerSample = 32,
            CbSize = 22,
            ValidBitsPerSample = 32,
            ChannelMask = channelMask,
            SubFormat = Native.SubTypeIeeeFloat,
        };
    }

    /// <summary>The usual Windows speaker mask for a channel count, or zero when there is no convention.</summary>
    public static uint DefaultMask(int channels) => channels switch
    {
        1 => 0x4,
        2 => 0x3,
        3 => 0x7,
        4 => 0x33,
        5 => 0x37,
        6 => 0x3F,
        7 => 0x13F,
        8 => 0x63F,
        _ => 0,
    };

    /// <summary>
    /// Decodes the channel mask into one <see cref="Speaker"/> per interleaved channel, in stream order.
    /// Mask bits that <see cref="Speaker"/> does not name are passed through as their raw bit value,
    /// and channels with no mask bit at all are reported as <c>(Speaker)0</c>, so the count always
    /// matches the stream.
    /// </summary>
    public IReadOnlyList<Speaker> ToSpeakers()
    {
        List<Speaker> speakers = new(Channels);
        uint mask = ChannelMask;
        for (int bit = 0; bit < 32 && speakers.Count < Channels; bit++)
        {
            uint value = 1u << bit;
            if ((mask & value) != 0)
            {
                speakers.Add((Speaker)value);
            }
        }
        while (speakers.Count < Channels)
        {
            speakers.Add(0);
        }
        return speakers;
    }

    public override string ToString()
    {
        return $"{SampleRate} Hz, {Channels} ch, mask 0x{ChannelMask:X}, {BitsPerSample}-bit {(IsFloat ? "float" : "PCM")}";
    }
}
