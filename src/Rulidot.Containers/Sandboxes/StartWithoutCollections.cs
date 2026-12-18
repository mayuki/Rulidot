using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Rulidot.Host;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// A container's helper process without garbage collections from its container's start to the report of the main
/// process's exit, for a second at most (docs/containers.md, The sandbox: The helper without a garbage collection
/// in a start). What a start allocates (the kernel's instance and its CPU's engine, the snapshot's records, the
/// protocol's buffers) was more than a new process has before the collector runs, and the helper's first collection
/// came in the middle of the start: a blocking, compacting one of the second generation that kept some 4 MiB and
/// took 6 to 8 ms, with the guest's threads stopped too, while the machine resumed or the agent prepared the
/// container's root. Ended after the start, the region left that collection to come some 20 ms later, in what a
/// container that ends at once (<c>run --rm</c> of a command) waits for: its machine's end and its removal. So it
/// lasts to the exit's report; a container that runs on has its first collection a second after its start was asked
/// for, or sooner once what the helper allocated meanwhile is the region's room (a busy one), and not some time
/// later with garbage kept in the meantime (an idle one).
/// <para>
/// The region is asked for without a full collection, which a heap of a few MiB makes 1 ms and one of 20 MiB 8 ms:
/// the runtime takes the room it has for the region at once, or there is none and the helper is as it was. A start
/// that allocates more than the room (one that makes the template, or precompiles the kernel) has the collections
/// it would have had, the first of which ends the region.
/// </para>
/// </summary>
internal static class StartWithoutCollections
{
    // The region's room, on the small object heap and on the large one: a start from a template allocates 8 MiB
    // in the Native AOT executable, 3.3 MiB of it large objects, and 6 MiB with the runtime's JIT; a start that
    // makes the template, 50 to 100 MiB
    private const long SmallObjects = 32L << 20, LargeObjects = 16L << 20;

    /// <summary>How long a region lasts at most.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(1);

    private static int s_last;      // the number of the last region begun
    private static int s_region;    // the region that is on and not ended by End, 0 for none
    private static long s_allocatedBefore, s_begunAt;

    /// <summary>
    /// Begins a region without collections, unless one is on, which ends by itself after <see cref="Longest"/>; the
    /// region's number, for <see cref="End"/> to end it sooner, or 0 when none began.
    /// </summary>
    public static int Begin() => Begin(Longest);

    /// <inheritdoc cref="Begin()"/>
    internal static int Begin(TimeSpan longest)
    {
        if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) return 0;
        if (StartTrace.Enabled)
        {
            s_allocatedBefore = GC.GetTotalAllocatedBytes();
            s_begunAt = Stopwatch.GetTimestamp();
        }
        try
        {
            if (!GC.TryStartNoGCRegion(SmallObjects + LargeObjects, LargeObjects, disallowFullBlockingGC: true)) return 0;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // (the room is more than the runtime gives a region, or another region began meanwhile)
            return 0;
        }
        int region = Interlocked.Increment(ref s_last);
        Volatile.Write(ref s_region, region);
        // (a region's timer ends that region only, not one of a later start's)
        _ = Task.Delay(longest).ContinueWith(static (_, state) => End((int)state!), region, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return region;
    }

    /// <summary>
    /// Ends the region that <see cref="Begin()"/> numbered, unless it has ended already: at its time, by
    /// <see cref="End"/> before, or by a collection (more was allocated than it has room for).
    /// </summary>
    public static void End(int region)
    {
        if (region == 0 || Interlocked.CompareExchange(ref s_region, 0, region) != region) return;
        bool on = GCSettings.LatencyMode == GCLatencyMode.NoGCRegion;
        if (StartTrace.Enabled)
            StartTrace.Mark(string.Create(CultureInfo.InvariantCulture,
                $"helper: collections again after {Stopwatch.GetElapsedTime(s_begunAt).TotalMilliseconds:F0} ms ({(GC.GetTotalAllocatedBytes() - s_allocatedBefore) / 1048576.0:F1} MiB allocated since the start was asked, {(on ? "without a collection" : "the region ended by one")})"));
        if (!on) return;
        try
        {
            GC.EndNoGCRegion();
        }
        catch (InvalidOperationException)
        {
        }
    }
}
