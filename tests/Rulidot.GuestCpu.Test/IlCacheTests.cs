namespace Rulidot.GuestCpu.Test;

/// <summary>
/// What the methods of blocks made as CIL may cost the host (<see cref="CpuEngine.IlCacheBytes"/>): bytes, for every
/// engine of the process together, what an engine has unlinked included. Alone, since the limit is the process's.
/// </summary>
[Collection(nameof(IlCacheTests))]
[CollectionDefinition(nameof(IlCacheTests), DisableParallelization = true)]
public unsafe class IlCacheTests
{
    // A page of sixteen runs of 63 additions to X0, each run ending in a jump to the next and the last one in a jump
    // into the page behind (as EngineTests' runs): mapped at one address after another, as much code as wanted.
    private const ulong Runs = 0x1000_0000;
    private const int RunBytes = 256, RunAdds = 63;

    private static TestMachine RunsMachine(int pages)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        var m = new TestMachine(new CpuEngineOptions { Backend = CpuBackend.Il });
        uint* code = (uint*)m.Page(TestMachine.SparePage);
        for (int i = 0; i < 1024; i++) code[i] = (i & 63) == 63 ? 0x14000001u : 0x91000400u; // b .+4; add x0, x0, #1
        for (int p = -1; p < pages; p++) m.Map(Runs + (ulong)(p * 4096L), TestMachine.SparePage, execute: true);
        return m;
    }

    /// <summary>Till what engines have let go of is collected (other tests' too).</summary>
    private static void Settled()
    {
        long deadline = Environment.TickCount64 + 30_000;
        while (CpuEngine.IlReleasing != 0 && Environment.TickCount64 < deadline) Thread.Sleep(10);
        Assert.Equal(0, CpuEngine.IlReleasing);
    }

    private static void Limited(long bytes, Action test)
    {
        long was = CpuEngine.IlCacheBytes;
        CpuEngine.IlCacheBytes = bytes;
        try { test(); }
        finally { CpuEngine.IlCacheBytes = was; }
    }

    [Fact]
    public void AnEngineEmptiesItsCacheAtTheLimitOfBytes()
    {
        const int pages = 24;
        using var m = RunsMachine(pages);
        Limited(256 << 10, () =>
        {
            long most = 0;
            for (int p = 0; p < pages; p++)
                for (int run = 0; run < 16; run++)
                {
                    Assert.Equal(TranslateResult.Native, m.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes)));
                    most = Math.Max(most, m.Engine.IlHeld);
                }
            Assert.True(m.Engine.Statistics.CacheFlushes >= 1, "the cache was not emptied");
            // (at most its share and the block that reached it)
            Assert.InRange(most, 1, CpuEngine.IlCacheBytes + (64 << 10));
            // What it runs then is right, the cache emptied on the way as often as it takes
            m.X(0) = 0;
            m.Pc = Runs;
            Assert.Equal(CpuExit.NoBlock, m.Run(out long used, budget: 100_000_000));
            Assert.Equal(Runs + pages * 4096UL, m.Pc);
            Assert.Equal(16UL * pages * RunAdds, m.X(0));
            Assert.Equal(16L * pages * (RunAdds + 1), used);
        });
    }

    [Fact]
    public void TheLimitIsEveryEnginesTogether()
    {
        const int pages = 16;
        using var a = RunsMachine(pages);
        using var b = RunsMachine(pages);
        // A's blocks, under the limit
        for (int p = 0; p < pages / 2; p++)
            for (int run = 0; run < 16; run++) a.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes));
        long held = a.Engine.IlHeld;
        Assert.True(held > 0);
        Settled();
        Limited(CpuEngine.IlHeldAll + held / 2, () =>
        {
            // B's reach the limit: A's are more than their share, and A is asked to empty its cache, which it does
            // before it makes another block (B, under its share, keeps its own)
            for (int p = 0; p < pages; p++)
                for (int run = 0; run < 16; run++) b.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes));
            Assert.Equal(0, a.Engine.Statistics.CacheFlushes);
            a.Engine.Translate(Runs + (ulong)(pages / 2 * 4096));
            Assert.Equal(1, a.Engine.Statistics.CacheFlushes);
            Assert.True(a.Engine.IlHeld < held, $"{a.Engine.IlHeld} bytes held, {held} before");
        });
    }

    [Fact]
    public void WhatIsLetGoOfIsCountedTillTheCollectorHasHadIt()
    {
        const int pages = 4;
        Settled();
        using var m = RunsMachine(pages);
        Translated(m, pages);
        long held = m.Engine.IlHeld;
        Assert.True(held > 0);
        // (a sixteenth of the limit or more: the collector is asked for)
        Limited(held * 8, () =>
        {
            // The cache emptied: its methods let go of, counted still, and collected in the background
            m.Engine.ForgetCode();
            Assert.Equal(0, m.Engine.IlHeld);
            Assert.InRange(CpuEngine.IlReleasing, 0, held);
            Settled();
        });
    }

    [Fact]
    public void AnEngineDisposedOfLeavesItsMethodsToTheCollector()
    {
        const int pages = 4;
        Settled();
        var m = RunsMachine(pages);
        Translated(m, pages);
        long held = m.Engine.IlHeld;
        Limited(held * 8, () =>
        {
            // (no collections asked for, which would hold the process's exit up)
            m.Dispose();
            Assert.Equal(0, CpuEngine.IlReleasing);
        });
    }

    private static void Translated(TestMachine m, int pages)
    {
        for (int p = 0; p < pages; p++)
            for (int run = 0; run < 16; run++) m.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes));
    }
}
