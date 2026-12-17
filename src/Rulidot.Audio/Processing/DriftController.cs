namespace Rulidot.Audio.Processing;

/// <summary>
/// Keeps a buffer's fill at its target by the ratio of a resampler: a PI controller on the smoothed fill, whose output
/// is the relative change of the ratio, limited to <see cref="MaxAdjust"/>. Two clocks that differ by a few dozen
/// parts per million make a buffer between them fill or empty by that much; the integral finds that difference and
/// holds it, the proportional part brings the fill back after a burst.
/// </summary>
internal sealed class DriftController(double targetFrames)
{
    /// <summary>The largest relative change: ±0.2 %, a pitch change of 3.5 cents, ten times the largest drift between two crystals.</summary>
    public const double MaxAdjust = 0.002;

    // Per update (every device period, some 100 a second): a fill 10 % off the target moves the ratio by 1e-4 at once
    // and by 1e-4 more in some ten seconds
    private const double Kp = 1e-3, Ki = 1e-6, Smoothing = 0.05;

    private double _smoothed = double.NaN;
    private double _integral;

    public double TargetFrames { get; } = targetFrames;

    /// <summary>The last adjustment (relative: 1e-4 is 100 ppm).</summary>
    public double Adjust { get; private set; }

    /// <summary>The smoothed fill, in frames.</summary>
    public double SmoothedFill => double.IsNaN(_smoothed) ? 0 : _smoothed;

    /// <summary>Forgets the history of the fill (a new stream, a cut), keeping the drift found so far: the clocks have not changed.</summary>
    public void Restart() => _smoothed = double.NaN;

    /// <summary>Takes the fill now and returns the adjustment: positive when the buffer holds too much (consume faster).</summary>
    public double Update(double fillFrames)
    {
        _smoothed = double.IsNaN(_smoothed) ? fillFrames : _smoothed + Smoothing * (fillFrames - _smoothed);
        double error = (_smoothed - TargetFrames) / TargetFrames;
        // (only near the target: far from it the fill is a transient, a stall or a burst, and no difference of the clocks)
        if (Math.Abs(error) < 0.5) _integral = Math.Clamp(_integral + Ki * error, -MaxAdjust, MaxAdjust);
        Adjust = Math.Clamp(Kp * error + _integral, -MaxAdjust, MaxAdjust);
        return Adjust;
    }
}
