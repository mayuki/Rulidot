using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The pages of a guest's memory written ahead of a resumed guest, and which pages a process has written (<see cref="MemoryPages"/>).</summary>
public class MemoryPagesTests
{
    private static ulong Page => (ulong)Environment.SystemPageSize;

    private static LinearMemory NewMemory(ulong wasmPages)
        => LinearMemory.IsGuardSupported ? LinearMemory.TryAllocateGuarded(wasmPages)! : LinearMemory.Allocate(wasmPages);

    [Fact]
    public void PagesWrittenAheadKeepWhatIsInThem()
    {
        using var memory = NewMemory(2);
        int pages = (int)(memory.Size / Page);
        for (int page = 0; page < pages; page += 3) memory.WriteU32((ulong)page * Page, (uint)page * 7 + 1);
        // (pages past the memory's end, and of no number, are passed over)
        int[] list = [.. Enumerable.Range(0, pages).Reverse(), -1, pages, int.MaxValue];
        var ahead = MemoryPages.WriteAhead(memory, list)!;
        ahead.Join();
        ahead.Dispose();
        for (int page = 0; page < pages; page++)
            Assert.Equal(page % 3 == 0 ? (uint)page * 7 + 1 : 0, memory.ReadU32((ulong)page * Page));
    }

    [Fact]
    public void NoPagesNoThread()
    {
        using var memory = NewMemory(1);
        Assert.Null(MemoryPages.WriteAhead(memory, ReadOnlyMemory<int>.Empty));
    }

    [Fact]
    public void TheWrittenPagesAreThoseWrittenThoseWrittenAheadAmongThem()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && LinearMemory.IsGuardSupported, "only Linux tells which pages a process has written (of a guarded memory: pages of its own)");
        using var memory = NewMemory(4);
        Assert.Empty(MemoryPages.Written(memory)!);
        memory.WriteU32(3 * Page, 1);
        memory.WriteU32(7 * Page + 100, 2);
        _ = memory.ReadU32(9 * Page); // (read: a page of zeros that is no page of its own)
        Assert.Equal([3, 7], MemoryPages.Written(memory)!);
        var ahead = MemoryPages.WriteAhead(memory, new[] { 5, 1, 3 })!;
        ahead.Join();
        ahead.Dispose();
        Assert.Equal([1, 3, 5, 7], MemoryPages.Written(memory)!);
        Assert.Equal((1u, 2u, 0u, 0u), (memory.ReadU32(3 * Page), memory.ReadU32(7 * Page + 100), memory.ReadU32(1 * Page), memory.ReadU32(5 * Page)));
    }

    [Fact]
    public void AWriterThatIsDisposedStops()
    {
        using var memory = NewMemory(1);
        int pages = (int)(memory.Size / Page);
        // (more than it writes in a long while: the disposal does not wait for them)
        var ahead = MemoryPages.WriteAhead(memory, Enumerable.Range(0, 50_000_000).Select(i => i % pages).ToArray())!;
        var stopped = System.Diagnostics.Stopwatch.StartNew();
        ahead.Dispose();
        Assert.True(stopped.Elapsed < TimeSpan.FromSeconds(5), $"the writer stopped after {stopped.Elapsed.TotalSeconds:F1} s");
    }
}
