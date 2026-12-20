using System.Diagnostics;
using Rulidot.Devices;

namespace Rulidot.Samples.Android;

// Opt-in, on the real desktop compositor. Measure one outstanding tap at a
// time. A rendered frame must contain a change to the number, not just the
// clock or another part of the Android system UI.
internal sealed class DisplayBenchmark
{
    private const int Warmup = 5, Samples = 60;
    private readonly byte[] _last = new byte[12 * 150 * 4];
    private readonly byte[] _pixels = new byte[12 * 150 * 4];
    private TaskCompletionSource<(long Start, long End)>? _painted;
    private long _received, _start, _copied;
    private readonly List<double> _guest = [], _copy = [], _total = [], _draw = [], _work = [];

    public void Receiving(ShmExport frame)
    {
        var now = Stopwatch.GetTimestamp();
        if (_painted == null || _received != 0) return;
        for (int row = 0; row < 12; row++)
            frame.Read((ulong)(((500 + row * 10) * AndroidSession.Width + 285) * 4),
                _pixels.AsSpan(row * 600, 600));
        if (_last.AsSpan().SequenceEqual(_pixels)) return;
        _pixels.CopyTo(_last, 0);
        _received = now;
        _start = Stopwatch.GetTimestamp();
    }

    public void Copied()
    {
        if (_received != 0 && _copied == 0) _copied = Stopwatch.GetTimestamp();
    }

    // A scene can be replayed. Only the first draw of this sample counts.
    public (Action Before, Action After)? Markers()
    {
        if (_copied == 0 || _painted is not { } marker) return null;
        long start = 0;
        return (() => start = Stopwatch.GetTimestamp(),
            () => marker.TrySetResult((start, Stopwatch.GetTimestamp())));
    }

    public async Task RunAsync(AndroidSession session, CancellationToken token)
    {
        await Task.Delay(2000, token);
        var delays = new Random(42);
        for (int i = 0; i < Samples + Warmup; i++)
        {
            // Avoid phase-locking the next input to either display's refresh.
            await Task.Delay(delays.Next(10, 77), token);
            _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _received = _copied = 0;
            long tap = Stopwatch.GetTimestamp();
            session.Send("0 360 1030");
            session.Send("1 360 1030");
            var draw = await _painted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            _painted = null;
            if (i < Warmup) continue;
            _guest.Add(Stopwatch.GetElapsedTime(tap, _received).TotalMilliseconds);
            _copy.Add(Stopwatch.GetElapsedTime(_start, _copied).TotalMilliseconds);
            _draw.Add(Stopwatch.GetElapsedTime(draw.Start, draw.End).TotalMilliseconds);
            _work.Add(_copy[^1] + _draw[^1]);
            _total.Add(Stopwatch.GetElapsedTime(tap, draw.End).TotalMilliseconds);
        }
        void Print(string stage, List<double> values)
        {
            values.Sort();
            int n = values.Count;
            double median = (values[(n - 1) / 2] + values[n / 2]) / 2;
            double p95 = values[(int)Math.Ceiling(n * .95) - 1];
            Console.WriteLine(FormattableString.Invariant(
                $"Display benchmark {stage} ms n={n} mean={values.Average():F3} p50={median:F3} p95={p95:F3}"));
        }
        Print("tap-to-buffer", _guest);
        Print("host-copy", _copy);
        Print("host-draw", _draw);
        Print("host-copy+draw", _work);
        Print("tap-to-draw", _total);
    }
}
