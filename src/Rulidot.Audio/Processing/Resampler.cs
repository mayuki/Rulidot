namespace Rulidot.Audio.Processing;

/// <summary>
/// A polyphase windowed-sinc resampler of interleaved float frames whose ratio may change between calls
/// (<see cref="Step"/>), which is how the drift between two clocks is corrected. Each output frame is the input
/// interpolated at a fractional position: <see cref="Taps"/> input frames around it weighted by a Kaiser-windowed
/// sinc, whose table has <see cref="Phases"/> phases with linear interpolation between them. The filter is centred on
/// the position, so an output frame is the input at its position, <see cref="Taps"/>/2 frames late.
/// </summary>
internal sealed class Resampler
{
    public const int Taps = 32;
    public const int Phases = 256;
    private const int Half = Taps / 2;
    private const double KaiserBeta = 8.0;

    private readonly int _channels;
    private readonly float[] _table; // (Phases + 1) rows of Taps coefficients
    private float[] _history; // interleaved frames; [0, _frames) valid
    private int _frames;
    private double _position; // of the next output frame, in frames of _history

    /// <param name="channels">Channels of a frame.</param>
    /// <param name="nominalStep">
    /// Input frames per output frame as the rates make it (input rate / output rate): above 1 the passband is narrowed
    /// to the output's Nyquist frequency, so that nothing above it folds back.
    /// </param>
    public Resampler(int channels, double nominalStep)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        Step = nominalStep;
        _table = MakeTable(nominalStep > 1 ? 0.97 / nominalStep : 0.97);
        _history = new float[channels * 4096];
        Reset();
    }

    /// <summary>Input frames per output frame; may be changed between calls.</summary>
    public double Step { get; set; }

    public int Channels => _channels;

    /// <summary>Input frames that are here and not passed yet: what the resampler holds of the stream.</summary>
    public double Buffered => Math.Max(0, _frames - Half - _position);

    /// <summary>Forgets everything; the next output frame is the next input frame (after the filter's lead of zeros).</summary>
    public void Reset()
    {
        // (Half - 1 frames of zeros before the first: the filter reaches back that far)
        _frames = Half - 1;
        Array.Clear(_history, 0, _frames * _channels);
        _position = Half - 1;
    }

    /// <summary>Appends input frames (interleaved).</summary>
    public void Push(ReadOnlySpan<float> frames)
    {
        int count = frames.Length / _channels;
        Compact();
        if ((_frames + count) * _channels > _history.Length)
            Array.Resize(ref _history, Math.Max(_history.Length * 2, (_frames + count) * _channels));
        frames[..(count * _channels)].CopyTo(_history.AsSpan(_frames * _channels));
        _frames += count;
    }

    /// <summary>Appends frames of silence: what makes the last input frames come out at the end of a stream.</summary>
    public void PushSilence(int count)
    {
        Compact();
        if ((_frames + count) * _channels > _history.Length)
            Array.Resize(ref _history, Math.Max(_history.Length * 2, (_frames + count) * _channels));
        Array.Clear(_history, _frames * _channels, count * _channels);
        _frames += count;
    }

    /// <summary>How many output frames the input held makes, at the current step.</summary>
    public int Available
    {
        get
        {
            // The last output needs frames up to floor(position) + Half
            double last = _frames - Half - 1;
            return last < _position ? 0 : (int)Math.Floor((last - _position) / Step) + 1;
        }
    }

    /// <summary>Writes up to <c>output.Length / Channels</c> frames; returns how many.</summary>
    public int Pull(Span<float> output)
    {
        int want = output.Length / _channels;
        int made = 0;
        var h = _history.AsSpan();
        var table = _table.AsSpan();
        while (made < want)
        {
            int i0 = (int)_position;
            if (i0 + Half >= _frames) break;
            double frac = _position - i0;
            double p = frac * Phases;
            int phase = (int)p;
            float t = (float)(p - phase);
            var a = table.Slice(phase * Taps, Taps);
            var b = table.Slice((phase + 1) * Taps, Taps);
            int first = i0 - Half + 1; // the taps cover [first, first + Taps)
            for (int c = 0; c < _channels; c++)
            {
                float sum = 0;
                int at = first * _channels + c;
                for (int k = 0; k < Taps; k++, at += _channels)
                {
                    float w = a[k] + (b[k] - a[k]) * t;
                    sum += h[at] * w;
                }
                output[made * _channels + c] = sum;
            }
            made++;
            _position += Step;
        }
        return made;
    }

    /// <summary>Drops the input frames no output needs any more.</summary>
    private void Compact()
    {
        int drop = (int)_position - (Half - 1);
        if (drop <= 0) return;
        drop = Math.Min(drop, _frames);
        Array.Copy(_history, drop * _channels, _history, 0, (_frames - drop) * _channels);
        _frames -= drop;
        _position -= drop;
    }

    /// <summary>
    /// The coefficients for each phase: tap k of phase φ weighs input frame first + k, at distance
    /// (k - Half + 1) - φ from the position, by cutoff · sinc(cutoff · d) · Kaiser(d / Half), the row normalised to a
    /// sum of 1 (unity gain at 0 Hz).
    /// </summary>
    private static float[] MakeTable(double cutoff)
    {
        var table = new float[(Phases + 1) * Taps];
        double i0Beta = BesselI0(KaiserBeta);
        for (int phase = 0; phase <= Phases; phase++)
        {
            double frac = (double)phase / Phases;
            double sum = 0;
            for (int k = 0; k < Taps; k++)
            {
                double d = k - Half + 1 - frac;
                double x = d / Half;
                double window = Math.Abs(x) >= 1 ? 0 : BesselI0(KaiserBeta * Math.Sqrt(1 - x * x)) / i0Beta;
                double arg = Math.PI * cutoff * d;
                double sinc = Math.Abs(arg) < 1e-12 ? 1 : Math.Sin(arg) / arg;
                double v = cutoff * sinc * window;
                table[phase * Taps + k] = (float)v;
                sum += v;
            }
            for (int k = 0; k < Taps; k++) table[phase * Taps + k] = (float)(table[phase * Taps + k] / sum);
        }
        return table;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, q = x * x / 4;
        for (int k = 1; k < 50; k++)
        {
            term *= q / (k * k);
            sum += term;
            if (term < sum * 1e-17) break;
        }
        return sum;
    }
}
