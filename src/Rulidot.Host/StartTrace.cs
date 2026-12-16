using System.Diagnostics;
using System.Globalization;

namespace Rulidot.Host;

/// <summary>
/// Where a start's time goes, turned on with the environment variable RULIDOT_TRACE_START: a line at each step of
/// a machine's and a container's start, with the wall clock (milliseconds of the minute, so that the lines of a
/// command and of the helper process it starts can be read as one sequence), the time since this process started,
/// the process ID, what the runtime's JIT has compiled in this process so far (methods, and the time they
/// took: of all threads together), and its garbage collections (how many, and the time they paused the process). 1 writes the lines to standard error; any other value names a file they are appended to,
/// which is how a helper process's lines are seen (its standard error is not the command's). Off, a mark is a test
/// of a static read-only field.
/// </summary>
internal static class StartTrace
{
    private static readonly string? s_target = Environment.GetEnvironmentVariable("RULIDOT_TRACE_START") is { Length: > 0 } value && value != "0" ? value : null;

    public static readonly bool Enabled = s_target is not null;

    private static readonly DateTime s_processStart = Enabled ? ProcessStart() : default;

    private static DateTime ProcessStart()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return DateTime.UtcNow;
        }
    }

    /// <summary>Says that a step is reached.</summary>
    public static void Mark(string step)
    {
        if (Enabled) Write(step);
    }

    private static void Write(string step)
    {
        var now = DateTime.UtcNow;
        double ofMinute = now.TimeOfDay.TotalMilliseconds % 60_000;
        string line = string.Create(CultureInfo.InvariantCulture,
            $"[start {ofMinute,9:F1} +{(now - s_processStart).TotalMilliseconds,7:F1} ms, pid {Environment.ProcessId}, jit {System.Runtime.JitInfo.GetCompiledMethodCount()} methods {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms, gc {GC.CollectionCount(0)} {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms] {step}");
        if (s_target is "1" or "true")
        {
            Console.Error.WriteLine(line);
            return;
        }
        try
        {
            // (a line at a time, appended: several processes write the same file)
            File.AppendAllText(s_target!, line + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
