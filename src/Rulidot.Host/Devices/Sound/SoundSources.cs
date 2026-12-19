namespace Rulidot.Devices;

/// <summary>Sources for the guest's recording that need no audio device (Rulidot.Audio has the host's microphone).</summary>
public static class SoundSources
{
    /// <summary>A source that has nothing: the guest records silence.</summary>
    public static ISoundSource Silence { get; } = new SilentSoundSource();

    /// <summary>A sine of <paramref name="hertz"/> at <paramref name="amplitude"/> (of full scale), for as long as the guest records.</summary>
    public static ISoundSource Tone(double hertz = 440, double amplitude = 0.25) => new ToneSoundSource(hertz, amplitude);

    /// <summary>
    /// Mono samples in [-1, 1] at <paramref name="rate"/>, played to the guest once from its first recording on (on
    /// every channel, resampled to the stream's rate), then silence; <paramref name="onEnd"/> is called once at their end.
    /// </summary>
    public static ISoundSource FromSamples(ReadOnlyMemory<float> samples, int rate, Action? onEnd = null) => new SamplesSoundSource(samples, rate, onEnd);

    /// <summary>A PCM WAV file (8- or 16-bit, any channels: mixed to mono), as <see cref="FromSamples"/> (upstream's CLI's <c>--sound-in-wav</c>).</summary>
    /// <exception cref="InvalidDataException">Not a PCM WAV file of 8- or 16-bit samples.</exception>
    public static ISoundSource Wav(string path, Action? onEnd = null)
    {
        var (format, data) = Pcm.ReadWav(File.ReadAllBytes(path));
        var all = new float[data.Length / format.BytesPerSample];
        Pcm.ToFloat(data, format.Sample, all);
        var mono = new float[all.Length / format.Channels];
        for (int i = 0; i < mono.Length; i++)
        {
            float sum = 0;
            for (int c = 0; c < format.Channels; c++) sum += all[i * format.Channels + c];
            mono[i] = sum / format.Channels;
        }
        return new SamplesSoundSource(mono, format.Rate, onEnd);
    }

    private sealed class SilentSoundSource : ISoundSource
    {
        public int Read(Span<byte> pcm, SoundFormat format) => 0;
    }
}

/// <summary>
/// A source of mono floats: <see cref="Read(Span{float}, int)"/> gives samples in [-1, 1] at the stream's rate, and
/// this class writes each on every channel in the stream's format. Called on the kernel's thread: return at once.
/// </summary>
public abstract class MonoSoundSource : ISoundSource
{
    private float[] _scratch = new float[2048];

    /// <summary>The capture stream changed.</summary>
    public virtual void OnStateChanged(SoundState state, SoundEvent change) { }

    /// <summary>Writes up to <c>samples.Length</c> samples at <paramref name="rate"/>, in order; returns how many.</summary>
    protected abstract int Read(Span<float> samples, int rate);

    public int Read(Span<byte> pcm, SoundFormat format)
    {
        int frames = pcm.Length / format.FrameBytes;
        if (frames == 0) return 0;
        if (_scratch.Length < frames) _scratch = new float[frames];
        int got = Math.Clamp(Read(_scratch.AsSpan(0, frames), format.Rate), 0, frames);
        for (int i = 0; i < got; i++)
        {
            float v = _scratch[i];
            for (int c = 0; c < format.Channels; c++)
            {
                int o = i * format.FrameBytes + c * format.BytesPerSample;
                if (format.Sample is SoundSampleFormat.U8) pcm[o] = Pcm.U8(v);
                else System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm[o..], Pcm.S16(v));
            }
        }
        return got;
    }
}

/// <summary>A sine (<see cref="SoundSources.Tone"/>), continuous across reads and streams.</summary>
internal sealed class ToneSoundSource(double hertz, double amplitude) : MonoSoundSource
{
    private double _phase;

    protected override int Read(Span<float> samples, int rate)
    {
        double step = hertz / rate;
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * _phase));
            _phase = (_phase + step) % 1;
        }
        return samples.Length;
    }
}

/// <summary>Samples played once (<see cref="SoundSources.FromSamples"/>), by linear interpolation to the stream's rate.</summary>
internal sealed class SamplesSoundSource(ReadOnlyMemory<float> samples, int rate, Action? onEnd) : MonoSoundSource
{
    private double _position;
    private Action? _onEnd = onEnd;

    protected override int Read(Span<float> output, int want)
    {
        var s = samples.Span;
        double step = (double)rate / want;
        int i = 0;
        for (; i < output.Length; i++)
        {
            int f = (int)_position;
            if (f >= s.Length) break;
            float a = s[f], b = f + 1 < s.Length ? s[f + 1] : a;
            output[i] = a + (b - a) * (float)(_position - f);
            _position += step;
        }
        if (i < output.Length && _onEnd is { } end)
        {
            _onEnd = null;
            end();
        }
        return i;
    }
}
