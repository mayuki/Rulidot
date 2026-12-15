// What unwinding N frames by an exception costs on this runtime: the way a dead task's stack is dropped
// (TaskSwitcher). A program of its own: dotnet run unwind.cs -c Release (docs/process-start-performance.md).
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

sealed class Dropped : Exception;

static class P
{
    static readonly Dropped s_one = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Down(int frames, bool fresh)
    {
        if (frames == 0) throw fresh ? new Dropped() : s_one;
        return Down(frames - 1, fresh) + 1; // (not a tail call)
    }

    static double Measure(int frames, bool fresh, int rounds)
    {
        long t = Stopwatch.GetTimestamp();
        for (int i = 0; i < rounds; i++)
        {
            try { Down(frames, fresh); }
            catch (Dropped) { }
        }
        return Stopwatch.GetElapsedTime(t).TotalMicroseconds / rounds;
    }

    static void Main()
    {
        foreach (bool fresh in (bool[])[true, false])
        {
            Measure(10, fresh, 20000); // (warm)
            foreach (int frames in (int[])[1, 5, 10, 20, 100, 1000])
                Console.WriteLine($"{(fresh ? "a new exception" : "the same exception")}, {frames,5} frames: {Measure(frames, fresh, frames > 100 ? 2000 : 50000),8:F2} us");
        }
    }
}
