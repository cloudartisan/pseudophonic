using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests;

public class SpscRingBufferTests
{
    [Fact]
    public void CapacityRoundsUpToAPowerOfTwo()
    {
        Assert.Equal(1024, new SpscRingBuffer(1000).Capacity);
        Assert.Equal(1024, new SpscRingBuffer(1024).Capacity);
    }

    [Fact]
    public void ReadsBackWhatWasWrittenAcrossTheWrapPoint()
    {
        var ring = new SpscRingBuffer(16);
        var scratch = new float[16];
        float next = 0, expected = 0;
        for (int round = 0; round < 100; round++)
        {
            int count = 1 + (round % 11);
            var block = new float[count];
            for (int i = 0; i < count; i++)
            {
                block[i] = next++;
            }

            Assert.Equal(count, ring.Write(block));
            Assert.Equal(count, ring.Count);
            Assert.Equal(count, ring.Read(scratch.AsSpan(0, count)));
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(expected++, scratch[i]);
            }
        }

        Assert.Equal(0, ring.Count);
    }

    [Fact]
    public void WriteStopsWhenFullAndReadStopsWhenEmpty()
    {
        var ring = new SpscRingBuffer(8);
        Assert.Equal(8, ring.Write(new float[12]));
        Assert.Equal(0, ring.FreeSpace);
        Assert.Equal(0, ring.Write(new float[1]));
        Assert.Equal(8, ring.Read(new float[20]));
        Assert.Equal(0, ring.Read(new float[4]));
    }

    [Fact]
    public void PeekAndSkipDoNotDisturbTheRest()
    {
        var ring = new SpscRingBuffer(8);
        ring.Write([0, 1, 2, 3, 4, 5]);
        ring.Skip(4);
        ring.Write([6, 7, 8, 9]);

        var peeked = new float[3];
        Assert.Equal(3, ring.Peek(peeked, offset: 2));
        Assert.Equal([6f, 7f, 8f], peeked);
        Assert.Equal(6, ring.Count);
        Assert.Equal(2, ring.Skip(2));
        Assert.Equal(4, ring.Skip(100));
        Assert.Equal(0, ring.Peek(peeked));
    }

    [Fact]
    public void OneWriterAndOneReaderOnRealThreadsLoseNothing()
    {
        const int Total = 2_000_000;
        var ring = new SpscRingBuffer(4096);
        string? failure = null;

        var writer = new Thread(() =>
        {
            var block = new float[97];
            int next = 0;
            while (next < Total)
            {
                int count = Math.Min(block.Length, Total - next);
                for (int i = 0; i < count; i++)
                {
                    // Exact in a float: the values stay below 2^24.
                    block[i] = (next + i) & 0xFFFFF;
                }

                int written = ring.Write(block.AsSpan(0, count));
                next += written;
                if (written == 0)
                {
                    Thread.Yield();
                }
            }
        });

        var reader = new Thread(() =>
        {
            var block = new float[131];
            int next = 0;
            while (next < Total && failure is null)
            {
                int count = ring.Read(block);
                for (int i = 0; i < count; i++)
                {
                    if (block[i] != ((next + i) & 0xFFFFF))
                    {
                        failure = $"sample {next + i} was {block[i]}";
                        return;
                    }
                }

                next += count;
                if (count == 0)
                {
                    Thread.Yield();
                }
            }
        });

        writer.Start();
        reader.Start();
        Assert.True(reader.Join(TimeSpan.FromSeconds(60)), "reader did not finish");
        Assert.True(writer.Join(TimeSpan.FromSeconds(60)), "writer did not finish");
        Assert.Null(failure);
        Assert.Equal(0, ring.Count);
    }
}
