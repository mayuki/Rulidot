using System.Runtime;
using Rulidot.Containers.Sandboxes;

namespace Rulidot.Containers.Test;

/// <summary>
/// The tests of a region without garbage collections, which is the process's: one at a time, and not beside tests
/// that allocate, whose allocations would be the region's.
/// </summary>
[CollectionDefinition(nameof(NoOtherTests), DisableParallelization = true)]
public class NoOtherTests
{
}

/// <summary>
/// A container's helper without a garbage collection in its start (<see cref="StartWithoutCollections"/>): a region
/// that begins without a collection of its own and has room for what a start allocates, that ends by itself after
/// its time, one that is not the helper's left alone, and a helper that allocates more than the room has the
/// collection it would have had.
/// </summary>
[Collection(nameof(NoOtherTests))]
public class StartWithoutCollectionsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void TheStartHasNoCollection()
    {
        var keep = new List<byte[]>();
        for (int i = 0; i < 64; i++) keep.Add(new byte[64 * 1024]);    // (a heap that a full collection would take time over)
        GC.Collect();
        long collected = GC.GetGCMemoryInfo(GCKind.Any).Index;
        int region = StartWithoutCollections.Begin();
        try
        {
            Assert.NotEqual(0, region);
            Assert.Equal(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
            // (the region begins with no collection of the heap: the room is taken as it is, and what the runtime
            // counts as a collection then is none that it tells of)
            Assert.Equal(collected, GC.GetGCMemoryInfo(GCKind.Any).Index);
            int count = GC.CollectionCount(0);
            for (int i = 0; i < 100; i++) keep.Add(new byte[64 * 1024]);     // 6.4 MiB, as a start's
            for (int i = 0; i < 3; i++) keep.Add(new byte[1 << 20]);         // and large objects
            Assert.Equal(count, GC.CollectionCount(0));
        }
        finally
        {
            StartWithoutCollections.End(region);
        }
        Assert.NotEqual(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
        StartWithoutCollections.End(region);    // (once only)
        GC.KeepAlive(keep);
    }

    [Fact]
    public async Task ARegionEndsAfterItsTime()
    {
        int region = StartWithoutCollections.Begin(TimeSpan.FromMilliseconds(100));
        Assert.NotEqual(0, region);
        for (int waited = 0; GCSettings.LatencyMode == GCLatencyMode.NoGCRegion && waited < 10_000; waited += 20)
            await Task.Delay(20, Token);
        Assert.NotEqual(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
        StartWithoutCollections.End(region);    // (ended already: nothing to end)
        Assert.Equal(StartWithoutCollections.Longest, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AnEarlierRegionsTimeDoesNotEndALaterOne()
    {
        int first = StartWithoutCollections.Begin(TimeSpan.FromMilliseconds(200));
        Assert.NotEqual(0, first);
        StartWithoutCollections.End(first);
        int second = StartWithoutCollections.Begin(TimeSpan.FromMinutes(1));
        try
        {
            Assert.NotEqual(0, second);
            Assert.NotEqual(first, second);
            await Task.Delay(600, Token);    // (the first's time is past)
            Assert.Equal(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
        }
        finally
        {
            StartWithoutCollections.End(second);
        }
        Assert.NotEqual(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
    }

    [Fact]
    public void ARegionThatIsNotTheHelpersIsLeftAlone()
    {
        Assert.True(GC.TryStartNoGCRegion(16 << 20, disallowFullBlockingGC: true));
        try
        {
            int region = StartWithoutCollections.Begin();
            Assert.Equal(0, region);
            StartWithoutCollections.End(region);
            Assert.Equal(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
        }
        finally
        {
            GC.EndNoGCRegion();
        }
    }

    [Fact]
    public void MoreThanTheRoomHasItsCollections()
    {
        int region = StartWithoutCollections.Begin();
        Assert.NotEqual(0, region);
        int count = GC.CollectionCount(0);
        // More than the region's room for small objects (32 MiB), none of it kept
        for (int i = 0; i < 1024; i++) GC.KeepAlive(new byte[64 * 1024]);
        Assert.True(GC.CollectionCount(0) > count);
        Assert.NotEqual(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
        StartWithoutCollections.End(region);    // (ended by the collection already: nothing to end)
        Assert.NotEqual(GCLatencyMode.NoGCRegion, GCSettings.LatencyMode);
    }
}
