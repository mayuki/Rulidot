namespace Rulidot.Audio.Processing;

/// <summary>
/// A ring of bytes for one producer thread and one consumer thread, without locks: the producer moves the head, the
/// consumer the tail, each published with a volatile write after the bytes it covers. Counters are 64-bit and never
/// wrap.
/// </summary>
internal sealed class ByteRing
{
    private readonly byte[] _buffer;
    private readonly int _mask;
    private long _head; // written by the producer
    private long _tail; // written by the consumer

    public ByteRing(int capacity)
    {
        if (capacity < 16 || (capacity & (capacity - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(capacity), "a power of two of at least 16");
        _buffer = new byte[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _buffer.Length;

    /// <summary>The bytes written and not read yet (either thread; a moment's view).</summary>
    public int Used => (int)(Volatile.Read(ref _head) - Volatile.Read(ref _tail));

    // ---- The producer's ----

    /// <summary>Writes both spans as one piece, or nothing if they do not fit.</summary>
    public bool TryWrite(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second = default)
    {
        long head = _head;
        long free = _buffer.Length - (head - Volatile.Read(ref _tail));
        if (first.Length + second.Length > free) return false;
        Copy(head, first);
        Copy(head + first.Length, second);
        Volatile.Write(ref _head, head + first.Length + second.Length);
        return true;
    }

    private void Copy(long at, ReadOnlySpan<byte> data)
    {
        int offset = (int)(at & _mask);
        int part = Math.Min(data.Length, _buffer.Length - offset);
        data[..part].CopyTo(_buffer.AsSpan(offset));
        data[part..].CopyTo(_buffer);
    }

    // ---- The consumer's ----

    /// <summary>Copies up to <c>destination.Length</c> bytes without consuming them; returns how many.</summary>
    public int Peek(Span<byte> destination)
    {
        long tail = _tail;
        int n = (int)Math.Min(destination.Length, Volatile.Read(ref _head) - tail);
        int offset = (int)(tail & _mask);
        int part = Math.Min(n, _buffer.Length - offset);
        _buffer.AsSpan(offset, part).CopyTo(destination);
        _buffer.AsSpan(0, n - part).CopyTo(destination[part..]);
        return n;
    }

    /// <summary>The next byte, if there is one (the type of the next record of a <see cref="PlaybackQueue"/>).</summary>
    public bool TryPeekType(out RecordType type)
    {
        Span<byte> one = stackalloc byte[1];
        bool there = Peek(one) == 1;
        type = (RecordType)one[0];
        return there;
    }

    /// <summary>Reads up to <c>destination.Length</c> bytes; returns how many.</summary>
    public int Read(Span<byte> destination)
    {
        int n = Peek(destination);
        Volatile.Write(ref _tail, _tail + n);
        return n;
    }

    /// <summary>Consumes up to <paramref name="count"/> bytes without reading them; returns how many.</summary>
    public int Skip(int count)
    {
        long tail = _tail;
        int n = (int)Math.Min(count, Volatile.Read(ref _head) - tail);
        Volatile.Write(ref _tail, tail + n);
        return n;
    }

    /// <summary>Consumes everything written so far.</summary>
    public void Clear() => Volatile.Write(ref _tail, Volatile.Read(ref _head));
}
