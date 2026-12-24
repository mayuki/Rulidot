using System.Runtime.InteropServices;

namespace Rulidot.Devices;

/// <summary>
/// The system timer's resolution while the guest's sound card has a stream running (Windows; docs/sound.md, Clocks,
/// latency and drift). rulidot-snd hands over or asks for PCM every 2 to 10 ms by an hrtimer, and the kernel's idle wait,
/// which that timer ends, has the system's resolution: typically 15.6 ms on Windows, past the 15 ms a tick may be late
/// before the guest's stream slips behind real time. While a stream runs the process asks for 1 ms
/// (<c>timeBeginPeriod</c>; since Windows 10 version 2004 for this process alone, and Windows 11 keeps it for a
/// process that is audible). Elsewhere the waits have the resolution already, and this does nothing.
/// </summary>
internal static partial class TimerResolution
{
    private static readonly Lock s_gate = new();
    private static int s_holders;

    /// <summary>A stream started.</summary>
    public static void Acquire()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (s_gate)
        {
            if (s_holders++ == 0) _ = timeBeginPeriod(1);
        }
    }

    /// <summary>A stream that <see cref="Acquire"/>d ended.</summary>
    public static void Release()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (s_gate)
        {
            if (s_holders > 0 && --s_holders == 0) _ = timeEndPeriod(1);
        }
    }

    [LibraryImport("winmm.dll")]
    private static partial uint timeBeginPeriod(uint period);

    [LibraryImport("winmm.dll")]
    private static partial uint timeEndPeriod(uint period);
}
