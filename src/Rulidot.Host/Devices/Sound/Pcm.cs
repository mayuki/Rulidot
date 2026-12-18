using System.Buffers.Binary;
using System.Text;

namespace Rulidot.Devices;

/// <summary>Conversions of the sound card's PCM, and WAV files (upstream's floatToPcm, pcmToFloat32, wavHeader, convertPcm).</summary>
public static class Pcm
{
    /// <summary>Converts samples (interleaved, any channel count) to floats in [-1, 1]. Returns the samples converted.</summary>
    public static int ToFloat(ReadOnlySpan<byte> pcm, SoundSampleFormat sample, Span<float> destination)
    {
        if (sample is SoundSampleFormat.U8)
        {
            int n = Math.Min(pcm.Length, destination.Length);
            for (int i = 0; i < n; i++) destination[i] = (pcm[i] - 128) / 128f;
            return n;
        }
        int count = Math.Min(pcm.Length / 2, destination.Length);
        for (int i = 0; i < count; i++) destination[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(2 * i)..]) / 32768f;
        return count;
    }

    /// <summary>Converts floats (clamped to [-1, 1]) to samples. Returns the samples converted.</summary>
    public static int FromFloat(ReadOnlySpan<float> samples, SoundSampleFormat sample, Span<byte> destination)
    {
        if (sample is SoundSampleFormat.U8)
        {
            int n = Math.Min(samples.Length, destination.Length);
            for (int i = 0; i < n; i++) destination[i] = U8(samples[i]);
            return n;
        }
        int count = Math.Min(samples.Length, destination.Length / 2);
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteInt16LittleEndian(destination[(2 * i)..], S16(samples[i]));
        return count;
    }

    /// <summary>One float as an unsigned 8-bit sample.</summary>
    public static byte U8(float value) => (byte)Math.Clamp(MathF.Round(value * 128f) + 128f, 0f, 255f);

    /// <summary>One float as a signed 16-bit sample.</summary>
    public static short S16(float value) => (short)Math.Clamp(MathF.Round(value * 32768f), -32768f, 32767f);

    /// <summary>
    /// Converts PCM from one format to another: the channels mapped (mono to every channel, stereo to mono by the
    /// mean), the rate by linear interpolation within the chunk. For files and tests: a chunk is converted on its own,
    /// so a stream converted chunk by chunk is not seamless (Rulidot.Audio's converter is).
    /// </summary>
    public static byte[] Convert(ReadOnlySpan<byte> data, SoundFormat from, SoundFormat to)
    {
        if (from == to) return data.ToArray();
        int inFrames = data.Length / from.FrameBytes;
        var src = new float[inFrames * from.Channels];
        ToFloat(data[..(inFrames * from.FrameBytes)], from.Sample, src);
        int outFrames = (int)((long)inFrames * to.Rate / from.Rate);
        var mixed = new float[outFrames * to.Channels];
        for (int i = 0; i < outFrames; i++)
        {
            double x = (double)i * from.Rate / to.Rate;
            int i0 = (int)x, i1 = Math.Min(i0 + 1, inFrames - 1);
            float t = (float)(x - i0);
            for (int c = 0; c < to.Channels; c++)
            {
                float a = Sample(src, from.Channels, i0, c, to.Channels), b = Sample(src, from.Channels, i1, c, to.Channels);
                mixed[i * to.Channels + c] = a + (b - a) * t;
            }
        }
        var output = new byte[outFrames * to.FrameBytes];
        FromFloat(mixed, to.Sample, output);
        return output;
    }

    private static float Sample(float[] src, int channels, int frame, int channel, int outChannels)
    {
        if (outChannels == 1 && channels == 2) return (src[2 * frame] + src[2 * frame + 1]) / 2;
        return src[frame * channels + Math.Min(channel, channels - 1)];
    }

    /// <summary>The 44-byte header of a PCM WAV file of <paramref name="dataBytes"/> bytes of <paramref name="format"/>.</summary>
    public static byte[] WavHeader(SoundFormat format, long dataBytes)
    {
        uint data = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        var h = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 36 + data);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), (ushort)format.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), (uint)format.Rate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), (uint)(format.Rate * format.FrameBytes));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)format.FrameBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), (ushort)(format.BytesPerSample * 8));
        Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), data);
        return h;
    }

    /// <summary>
    /// Reads a PCM WAV file of 8- or 16-bit samples (WAVE_FORMAT_PCM, or WAVE_FORMAT_EXTENSIBLE of PCM). Its format
    /// may have any channel count; <see cref="SoundFormat.Channels"/> is the file's.
    /// </summary>
    /// <exception cref="InvalidDataException">Not such a file.</exception>
    public static (SoundFormat Format, byte[] Data) ReadWav(byte[] file)
    {
        ReadOnlySpan<byte> b = file;
        string Tag(int o) => Encoding.ASCII.GetString(file, o, 4);
        if (b.Length < 12 || Tag(0) != "RIFF" || Tag(8) != "WAVE") throw new InvalidDataException("not a WAV file");
        SoundFormat? format = null;
        for (int o = 12; o + 8 <= b.Length;)
        {
            string id = Tag(o);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(b[(o + 4)..]);
            int body = o + 8;
            if (id == "fmt ")
            {
                if (size < 16 || body + 16 > b.Length) throw new InvalidDataException("a short fmt chunk");
                int code = BinaryPrimitives.ReadUInt16LittleEndian(b[body..]), channels = BinaryPrimitives.ReadUInt16LittleEndian(b[(body + 2)..]);
                int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[(body + 4)..]), bits = BinaryPrimitives.ReadUInt16LittleEndian(b[(body + 14)..]);
                if (code is not (1 or 0xFFFE) || bits is not (8 or 16) || channels == 0 || rate <= 0)
                    throw new InvalidDataException($"only 8- or 16-bit PCM WAV files (format {code}, {bits} bit)");
                format = new SoundFormat(rate, channels, bits == 8 ? SoundSampleFormat.U8 : SoundSampleFormat.S16LE);
            }
            else if (id == "data")
            {
                if (format is not { } f) throw new InvalidDataException("data before fmt");
                int length = (int)Math.Min(size, b.Length - body);
                length -= length % f.FrameBytes;
                return (f, b.Slice(body, length).ToArray());
            }
            o = (int)Math.Min(int.MaxValue, body + size + (size & 1));
        }
        throw new InvalidDataException("no data chunk");
    }
}
