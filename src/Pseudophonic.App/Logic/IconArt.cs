using System.Buffers.Binary;
using System.IO.Compression;

namespace Pseudophonic.App;

/// <summary>
/// Draws the Pseudophonic icon without any graphics library, and packs it as a Windows .ico file.
/// The picture is three bars on a dark tile, standing for a row of screens with sound levels.
/// Colour and bar heights change with the state, so the states differ in shape as well as colour.
/// Because it is plain arithmetic the result is identical on every machine, which lets the same code
/// make the tray icons at run time and the checked-in application icon.
/// </summary>
public static class IconArt
{
    /// <summary>Sizes for the application icon file.</summary>
    public static readonly IReadOnlyList<int> FileSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    /// <summary>Sizes for tray icons, covering 100% to 300% display scaling.</summary>
    public static readonly IReadOnlyList<int> TraySizes = [16, 20, 24, 32, 40, 48];

    private const int SamplesPerAxis = 4;

    private static readonly (byte R, byte G, byte B) Tile = (0x1F, 0x25, 0x30);
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>The picture as straight-alpha BGRA bytes, top row first.</summary>
    public static byte[] Render(IconState state, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 8);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 256);
        (byte R, byte G, byte B) barColour = state switch
        {
            IconState.Running => (0x3D, 0xDC, 0x97),
            IconState.Problem => (0xFF, 0xB0, 0x20),
            _ => (0x9A, 0xA4, 0xB2),
        };
        double[] heights = state switch
        {
            IconState.Running => [0.36, 0.60, 0.36],
            IconState.Problem => [0.60, 0.20, 0.60],
            _ => [0.14, 0.14, 0.14],
        };

        const double barWidth = 0.17;
        const double barGap = 0.085;
        const double barLeft = 0.16;
        const double barBottom = 0.80;

        byte[] pixels = new byte[size * size * 4];
        int samples = SamplesPerAxis * SamplesPerAxis;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int tileHits = 0;
                int barHits = 0;
                for (int sy = 0; sy < SamplesPerAxis; sy++)
                {
                    for (int sx = 0; sx < SamplesPerAxis; sx++)
                    {
                        double u = (x + ((sx + 0.5) / SamplesPerAxis)) / size;
                        double v = (y + ((sy + 0.5) / SamplesPerAxis)) / size;
                        if (!InRoundedRectangle(u, v, 0.03, 0.03, 0.97, 0.97, 0.20))
                        {
                            continue;
                        }

                        tileHits++;
                        for (int bar = 0; bar < 3; bar++)
                        {
                            double left = barLeft + (bar * (barWidth + barGap));
                            if (InRoundedRectangle(u, v, left, barBottom - heights[bar], left + barWidth, barBottom, 0.04))
                            {
                                barHits++;
                                break;
                            }
                        }
                    }
                }

                if (tileHits == 0)
                {
                    continue;
                }

                double mix = barHits / (double)tileHits;
                int offset = ((y * size) + x) * 4;
                pixels[offset] = Blend(Tile.B, barColour.B, mix);
                pixels[offset + 1] = Blend(Tile.G, barColour.G, mix);
                pixels[offset + 2] = Blend(Tile.R, barColour.R, mix);
                pixels[offset + 3] = (byte)Math.Round(255.0 * tileHits / samples);
            }
        }

        return pixels;
    }

    /// <summary>
    /// A complete .ico file holding the picture at each of the given sizes. Sizes below 256 are stored as
    /// 32-bit bitmaps, which every version of Windows reads, and 256 as PNG, as Windows expects.
    /// </summary>
    public static byte[] BuildIco(IconState state, IReadOnlyList<int> sizes)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        if (sizes.Count == 0)
        {
            throw new ArgumentException("At least one size is needed.", nameof(sizes));
        }

        var images = new List<byte[]>(sizes.Count);
        foreach (int size in sizes)
        {
            byte[] pixels = Render(state, size);
            images.Add(size >= 256 ? EncodePng(pixels, size) : EncodeBitmap(pixels, size));
        }

        const int headerSize = 6;
        const int entrySize = 16;
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[headerSize];
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)sizes.Count);
        stream.Write(header);

        int offset = headerSize + (entrySize * sizes.Count);
        Span<byte> entry = stackalloc byte[entrySize];
        for (int i = 0; i < sizes.Count; i++)
        {
            entry.Clear();
            entry[0] = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            entry[1] = entry[0];
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], 32);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)images[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)offset);
            stream.Write(entry);
            offset += images[i].Length;
        }

        foreach (byte[] image in images)
        {
            stream.Write(image);
        }

        return stream.ToArray();
    }

    /// <summary>A stand-alone PNG of the picture, for documentation or a quick look.</summary>
    public static byte[] BuildPng(IconState state, int size) => EncodePng(Render(state, size), size);

    private static bool InRoundedRectangle(double x, double y, double left, double top, double right, double bottom, double radius)
    {
        if (x < left || x > right || y < top || y > bottom)
        {
            return false;
        }

        radius = Math.Min(radius, Math.Min(right - left, bottom - top) / 2);
        double cx = Math.Clamp(x, left + radius, right - radius);
        double cy = Math.Clamp(y, top + radius, bottom - radius);
        double dx = x - cx;
        double dy = y - cy;
        return (dx * dx) + (dy * dy) <= radius * radius;
    }

    private static byte Blend(byte from, byte to, double amount) => (byte)Math.Round(from + ((to - from) * amount));

    /// <summary>The icon flavour of a device-independent bitmap: header, pixels bottom row first, then a 1-bit transparency mask.</summary>
    private static byte[] EncodeBitmap(byte[] pixels, int size)
    {
        int maskStride = ((size + 31) / 32) * 4;
        byte[] data = new byte[40 + (size * size * 4) + (maskStride * size)];
        Span<byte> span = data;
        BinaryPrimitives.WriteUInt32LittleEndian(span, 40);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], size);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], size * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], (uint)((size * size * 4) + (maskStride * size)));

        int maskStart = 40 + (size * size * 4);
        for (int y = 0; y < size; y++)
        {
            int sourceRow = (size - 1 - y) * size * 4;
            pixels.AsSpan(sourceRow, size * 4).CopyTo(span[(40 + (y * size * 4))..]);
            for (int x = 0; x < size; x++)
            {
                if (pixels[sourceRow + (x * 4) + 3] == 0)
                {
                    data[maskStart + (y * maskStride) + (x / 8)] |= (byte)(0x80 >> (x % 8));
                }
            }
        }

        return data;
    }

    private static byte[] EncodePng(byte[] pixels, int size)
    {
        // Scanlines are a filter byte (0, none) followed by RGBA.
        byte[] raw = new byte[size * ((size * 4) + 1)];
        for (int y = 0; y < size; y++)
        {
            int rowStart = y * ((size * 4) + 1);
            for (int x = 0; x < size; x++)
            {
                int source = ((y * size) + x) * 4;
                int target = rowStart + 1 + (x * 4);
                raw[target] = pixels[source + 2];
                raw[target + 1] = pixels[source + 1];
                raw[target + 2] = pixels[source];
                raw[target + 3] = pixels[source + 3];
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, size);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], size);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        Span<byte> name = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
        {
            name[i] = (byte)type[i];
        }

        stream.Write(name);
        stream.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, name), data) ^ 0xFFFFFFFF;
        Span<byte> check = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(check, crc);
        stream.Write(check);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
