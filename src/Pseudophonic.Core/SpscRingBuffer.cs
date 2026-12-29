using System.Numerics;
using System.Runtime.InteropServices;

namespace Pseudophonic.Core;

/// <summary>
/// Lock-free ring buffer of floats for exactly one writing thread and one reading thread.
/// The writer only ever moves the tail and the reader only ever moves the head, so neither
/// can block the other. Nothing is allocated after construction.
/// </summary>
public sealed class SpscRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private PaddedLong _head;
    private PaddedLong _tail;

    /// <param name="minimumCapacity">Smallest number of samples the buffer must hold. Rounded up to a power of two.</param>
    public SpscRingBuffer(int minimumCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumCapacity, 1 << 30);
        int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)minimumCapacity);
        _buffer = new float[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _buffer.Length;

    /// <summary>
    /// Samples waiting to be read. From the reader this is a lower bound (more may arrive at any moment),
    /// from the writer an upper bound.
    /// </summary>
    public int Count => (int)(Volatile.Read(ref _tail.Value) - Volatile.Read(ref _head.Value));

    /// <summary>Samples that can be written. From the writer this is a lower bound.</summary>
    public int FreeSpace => Capacity - Count;

    /// <summary>Writer side. Copies as much as fits and returns the number of samples written.</summary>
    public int Write(ReadOnlySpan<float> source)
    {
        long tail = _tail.Value;
        long head = Volatile.Read(ref _head.Value);
        int count = Math.Min(source.Length, Capacity - (int)(tail - head));
        if (count <= 0)
        {
            return 0;
        }

        int start = (int)(tail & _mask);
        int first = Math.Min(count, Capacity - start);
        source[..first].CopyTo(_buffer.AsSpan(start, first));
        source[first..count].CopyTo(_buffer);

        // Publishing the tail once, after the copy, is what makes the new samples visible to the reader.
        Volatile.Write(ref _tail.Value, tail + count);
        return count;
    }

    /// <summary>Reader side. Copies up to <paramref name="destination"/>.Length samples out and removes them.</summary>
    public int Read(Span<float> destination)
    {
        int count = Peek(destination);
        Volatile.Write(ref _head.Value, _head.Value + count);
        return count;
    }

    /// <summary>Reader side. Copies samples out without removing them, starting <paramref name="offset"/> samples past the oldest.</summary>
    public int Peek(Span<float> destination, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        long head = _head.Value;
        long tail = Volatile.Read(ref _tail.Value);
        int available = (int)(tail - head) - offset;
        int count = Math.Min(destination.Length, available);
        if (count <= 0)
        {
            return 0;
        }

        int start = (int)((head + offset) & _mask);
        int first = Math.Min(count, Capacity - start);
        _buffer.AsSpan(start, first).CopyTo(destination);
        _buffer.AsSpan(0, count - first).CopyTo(destination[first..]);
        return count;
    }

    /// <summary>Reader side. Discards up to <paramref name="count"/> of the oldest samples and returns how many went.</summary>
    public int Skip(int count)
    {
        long head = _head.Value;
        long tail = Volatile.Read(ref _tail.Value);
        count = Math.Clamp(count, 0, (int)(tail - head));
        Volatile.Write(ref _head.Value, head + count);
        return count;
    }

    /// <summary>A counter on its own cache line, so the reader and writer do not slow each other down by sharing one.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedLong
    {
        [FieldOffset(64)]
        public long Value;
    }
}
