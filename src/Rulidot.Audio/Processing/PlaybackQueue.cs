using System.Buffers.Binary;
using Rulidot.Devices;

namespace Rulidot.Audio.Processing;

/// <summary>
/// What the kernel's thread hands the device's thread: the guest's PCM and the changes of its stream, as records in
/// one ring in the order they happened, so that a stream's end, a new format or a new start meets the PCM where it
/// was. A drop (<c>snd_pcm_drop</c>, an underrun) must take effect at once rather than after what is queued: the
/// producer counts it before it writes its record, and the consumer, seeing the count ahead of the drops it met,
/// skips everything up to the record.
/// </summary>
internal sealed class PlaybackQueue(int capacity = 1 << 18)
{
    internal const int HeaderBytes = 8;

    private readonly ByteRing _ring = new(capacity);
    private int _drops;      // drops requested (the producer's count, ahead of the records)
    private int _drains;     // drains written
    private int _clear;      // the consumer is to empty the ring (a drop that did not fit)
    private long _pcmIn;     // PCM bytes written (the producer's)
    private long _pcmOut;    // PCM bytes read or skipped (the consumer's)

    public ByteRing Ring => _ring;

    /// <summary>Drops the producer asked for.</summary>
    public int Drops => Volatile.Read(ref _drops);

    /// <summary>The bytes of PCM in the ring, without the records' headers: what is queued, exactly.</summary>
    public long PcmBytes => Math.Clamp(Volatile.Read(ref _pcmIn) - Volatile.Read(ref _pcmOut), 0, _ring.Used);

    /// <summary>Drains the producer wrote.</summary>
    public int Drains => Volatile.Read(ref _drains);

    // ---- The producer's (the kernel's thread) ----

    public bool WriteFormat(SoundFormat format)
    {
        Span<byte> payload = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(payload, format.Rate);
        BinaryPrimitives.WriteInt32LittleEndian(payload[4..], format.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(payload[8..], (int)format.Sample);
        return Write(RecordType.Format, payload);
    }

    public bool WritePcm(ReadOnlySpan<byte> pcm)
    {
        if (!Write(RecordType.Pcm, pcm)) return false;
        Volatile.Write(ref _pcmIn, _pcmIn + pcm.Length);
        return true;
    }

    public bool WriteStart() => Write(RecordType.Start, default);

    public bool WriteDrain()
    {
        if (!Write(RecordType.Drain, default)) return false;
        Interlocked.Increment(ref _drains);
        return true;
    }

    /// <summary>Everything written so far is to be dropped (at once, not after it was played).</summary>
    public void WriteDrop()
    {
        Interlocked.Increment(ref _drops);
        if (!Write(RecordType.Drop, default))
        {
            // (the ring is full: the consumer empties it instead of looking for the record)
            Interlocked.Decrement(ref _drops);
            Volatile.Write(ref _clear, 1);
        }
    }

    private bool Write(RecordType type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload.Length);
        return _ring.TryWrite(header, payload);
    }

    // ---- The consumer's (the device's thread, or the control thread while no device runs) ----

    /// <summary>Reads PCM of the current record.</summary>
    public int ReadPcm(Span<byte> destination)
    {
        int n = _ring.Read(destination);
        Volatile.Write(ref _pcmOut, _pcmOut + n);
        return n;
    }

    /// <summary>Skips PCM of the current record.</summary>
    public int SkipPcm(int count)
    {
        int n = _ring.Skip(count);
        Volatile.Write(ref _pcmOut, _pcmOut + n);
        return n;
    }

    /// <summary>Empties the ring (with no producer writing, or one whose next writes may be lost with it).</summary>
    public void Clear()
    {
        long written = Volatile.Read(ref _pcmIn);
        _ring.Clear();
        Volatile.Write(ref _pcmOut, written);
    }

    /// <summary>Takes the request to empty the ring, if there is one.</summary>
    public bool TakeClear() => Interlocked.Exchange(ref _clear, 0) != 0;

    /// <summary>Reads the next record's header, or false if there is none yet.</summary>
    public bool TryReadHeader(out RecordType type, out int length)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        if (_ring.Peek(header) < HeaderBytes)
        {
            type = default;
            length = 0;
            return false;
        }
        _ring.Skip(HeaderBytes);
        type = (RecordType)header[0];
        length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        return true;
    }

    /// <summary>The payload of a format record.</summary>
    public SoundFormat ReadFormat()
    {
        Span<byte> payload = stackalloc byte[12];
        _ring.Read(payload);
        return new SoundFormat(BinaryPrimitives.ReadInt32LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload[4..]),
            (SoundSampleFormat)BinaryPrimitives.ReadInt32LittleEndian(payload[8..]));
    }
}

internal enum RecordType : byte
{
    Format = 1,
    Pcm = 2,
    Start = 3,
    Drain = 4,
    Drop = 5,
}
