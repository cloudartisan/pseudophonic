using System.Buffers.Binary;
using System.IO.Compression;

namespace Pseudophonic.App.Tests;

public class IconArtTests
{
    private sealed record IcoImage(int Size, bool IsPng, byte[] Bgra);

    /// <summary>Reads an .ico file back into pixels, checking its structure on the way.</summary>
    private static List<IcoImage> ReadIco(byte[] ico)
    {
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        var images = new List<IcoImage>();
        int expectedOffset = 6 + (16 * count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = ico.AsSpan(6 + (16 * i), 16);
            int size = entry[0] == 0 ? 256 : entry[0];
            Assert.Equal(entry[0], entry[1]);
            Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]));
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]));
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            Assert.Equal(expectedOffset, offset);
            expectedOffset += length;
            byte[] data = ico.AsSpan(offset, length).ToArray();
            bool png = data[0] == 0x89;
            images.Add(new IcoImage(size, png, png ? DecodePng(data, size) : DecodeBitmap(data, size)));
        }

        Assert.Equal(ico.Length, expectedOffset);
        return images;
    }

    private static byte[] DecodeBitmap(byte[] data, int size)
    {
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(data));
        Assert.Equal(size, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)));
        Assert.Equal(size * 2, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14)));
        int maskStride = ((size + 31) / 32) * 4;
        Assert.Equal(40 + (size * size * 4) + (maskStride * size), data.Length);
        byte[] pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            data.AsSpan(40 + ((size - 1 - y) * size * 4), size * 4).CopyTo(pixels.AsSpan(y * size * 4));
        }

        return pixels;
    }

    private static byte[] DecodePng(byte[] data, int size)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, data[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(data, 12, 4));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));
        Assert.Equal(8, data[24]);
        Assert.Equal(6, data[25]);
        int position = 8;
        using var idat = new MemoryStream();
        bool ended = false;
        while (position < data.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position));
            string type = System.Text.Encoding.ASCII.GetString(data, position + 4, 4);
            if (type == "IDAT")
            {
                idat.Write(data, position + 8, length);
            }

            ended |= type == "IEND";
            position += 12 + length;
        }

        Assert.True(ended);
        Assert.Equal(data.Length, position);
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        byte[] scanlines = raw.ToArray();
        Assert.Equal(size * ((size * 4) + 1), scanlines.Length);
        byte[] pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            int row = y * ((size * 4) + 1);
            Assert.Equal(0, scanlines[row]);
            for (int x = 0; x < size; x++)
            {
                int source = row + 1 + (x * 4);
                int target = ((y * size) + x) * 4;
                pixels[target] = scanlines[source + 2];
                pixels[target + 1] = scanlines[source + 1];
                pixels[target + 2] = scanlines[source];
                pixels[target + 3] = scanlines[source + 3];
            }
        }

        return pixels;
    }

    [Theory]
    [InlineData(IconState.Running)]
    [InlineData(IconState.Stopped)]
    [InlineData(IconState.Problem)]
    public void IcoFileIsWellFormedAndHoldsTheRenderedPixels(IconState state)
    {
        List<IcoImage> images = ReadIco(IconArt.BuildIco(state, IconArt.FileSizes));
        Assert.Equal(IconArt.FileSizes, images.Select(i => i.Size));
        foreach (IcoImage image in images)
        {
            Assert.Equal(image.Size == 256, image.IsPng);
            Assert.Equal(IconArt.Render(state, image.Size), image.Bgra);
        }
    }

    [Fact]
    public void PictureHasATransparentCornerAnOpaqueMiddleAndColouredBars()
    {
        byte[] pixels = IconArt.Render(IconState.Running, 32);
        Assert.Equal(0, pixels[3]);
        int middle = ((16 * 32) + 16) * 4;
        Assert.Equal(255, pixels[middle + 3]);

        // The middle bar is green: more green than red or blue.
        Assert.True(pixels[middle + 1] > pixels[middle] && pixels[middle + 1] > pixels[middle + 2]);
    }

    [Fact]
    public void StatesLookDifferentAtTraySize()
    {
        byte[] running = IconArt.Render(IconState.Running, 16);
        byte[] stopped = IconArt.Render(IconState.Stopped, 16);
        byte[] problem = IconArt.Render(IconState.Problem, 16);
        Assert.NotEqual(running, stopped);
        Assert.NotEqual(running, problem);
        Assert.NotEqual(stopped, problem);
    }

    [Fact]
    public void RenderingIsRepeatable()
    {
        Assert.Equal(IconArt.Render(IconState.Problem, 48), IconArt.Render(IconState.Problem, 48));
    }

    /// <summary>
    /// The application icon in the repository must be exactly what the code draws. To refresh it after
    /// changing the drawing, run the tests once with PSEUDOPHONIC_WRITE_ICON=1.
    /// </summary>
    [Fact]
    public void CheckedInApplicationIconMatchesTheDrawing()
    {
        string path = Path.Combine(Repository.Root, "src", "Pseudophonic.App", "Assets", "pseudophonic.ico");
        byte[] expected = IconArt.BuildIco(IconState.Running, IconArt.FileSizes);
        if (Environment.GetEnvironmentVariable("PSEUDOPHONIC_WRITE_ICON") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, expected);
        }

        Assert.True(File.Exists(path), $"Missing {path}. Run the tests with PSEUDOPHONIC_WRITE_ICON=1 to create it.");
        List<IcoImage> actual = ReadIco(File.ReadAllBytes(path));
        List<IcoImage> wanted = ReadIco(expected);
        Assert.Equal(wanted.Count, actual.Count);
        for (int i = 0; i < wanted.Count; i++)
        {
            Assert.Equal(wanted[i].Size, actual[i].Size);
            Assert.Equal(wanted[i].Bgra, actual[i].Bgra);
        }
    }
}

internal static class Repository
{
    public static string Root
    {
        get
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Pseudophonic.slnx")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("Could not find the repository root.");
        }
    }
}

public class SourceHygieneTests
{
    private static IEnumerable<string> SourceFiles()
    {
        string[] roots =
        [
            Path.Combine(Repository.Root, "src", "Pseudophonic.App"),
            Path.Combine(Repository.Root, "tests", "Pseudophonic.App.Tests"),
        ];
        string separator = Path.DirectorySeparatorChar.ToString();
        return roots
            .SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".manifest", StringComparison.Ordinal))
            .Where(f => !f.Contains(separator + "bin" + separator) && !f.Contains(separator + "obj" + separator));
    }

    /// <summary>House style: no em dashes or en dashes anywhere, in code, comments or text shown to the user.</summary>
    [Fact]
    public void NoEmOrEnDashes()
    {
        char[] banned = [(char)0x2013, (char)0x2014];
        foreach (string file in SourceFiles())
        {
            string text = File.ReadAllText(file);
            Assert.True(text.IndexOfAny(banned) < 0, $"{file} contains an em dash or en dash.");
        }
    }

    /// <summary>House style: blank lines carry no whitespace, and no line has trailing whitespace.</summary>
    [Fact]
    public void NoTrailingWhitespace()
    {
        foreach (string file in SourceFiles())
        {
            int number = 0;
            foreach (string line in File.ReadLines(file))
            {
                number++;
                Assert.False(line.Length > 0 && char.IsWhiteSpace(line[^1]), $"{file} line {number} ends with whitespace.");
            }
        }
    }

    /// <summary>User-facing text is plain ASCII, which also keeps emojis and curly quotes out.</summary>
    [Fact]
    public void OnlyPlainCharacters()
    {
        foreach (string file in SourceFiles())
        {
            string text = File.ReadAllText(file);
            int index = text.AsSpan().IndexOfAnyExceptInRange((char)0x09, (char)0x7E);
            Assert.True(index < 0 || text[index] == '\uFEFF', $"{file} contains the character U+{(index < 0 ? 0 : text[index]):X4}.");
        }
    }
}
