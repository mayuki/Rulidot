namespace Rulidot.GuestCpu.Test;

/// <summary>
/// Two pages that share a place in a TLB and are used in turn: what one puts out of the TLB
/// is kept (CpuEngine.TlbSecond.cs, RULIDOT_CPU_TLB_SECOND) and comes back without a walk, and everything that
/// empties an entry of the TLB reaches a kept one too: a flush of the range or of everything, another address
/// space, and code made from the page (a store into it must come by the engine). The tests hold with the table on
/// and off; the counts are asked only where it is on.
/// </summary>
public unsafe class TlbSecondTests
{
    private const ulong Code = 0x50_0000, A = 0x60_0000, B = A + 16 * 4096; // (16 entries: A and B share a place)
    private const int PageA = TestMachine.SparePage, PageB = TestMachine.SparePage + 1, PageC = TestMachine.SparePage + 2, CodeOwn = TestMachine.SparePage + 3;

    public static TheoryData<CpuBackend> Backends => new() { CpuBackend.None, CpuBackend.Native, CpuBackend.Il };

    private static TestMachine NewMachine(CpuBackend backend, int spaces = 4)
    {
        if (backend == CpuBackend.None) Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        else if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks made as CIL need a 64-bit runtime that compiles dynamic methods");
        else Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, where the host lets the process run it");
        var m = new TestMachine(backend == CpuBackend.None
            ? new CpuEngineOptions { Backend = CpuBackend.None, Complete = true, TlbEntries = 16, Spaces = spaces }
            : new CpuEngineOptions { Backend = backend, TlbEntries = 16, Spaces = spaces });
        uint[] words =
        [
            // 0x00: x6 += [x1] + [x3], x5 times
            0xF9400022, 0xF9400064, 0x8B0200C6, 0x8B0400C6, 0xF10004A5, 0x54FFFF61, 0x00000000, 0,
            // 0x20: [x1] = x2; [x3] = x4, x5 times
            0xF9000022, 0xF9000064, 0xF10004A5, 0x54FFFFA1, 0x00000000, 0, 0, 0,
            // 0x40: [x3] = [x1] + 1, x5 times (a load from one page, a store into the other)
            0xF9400022, 0x91000442, 0xF9000062, 0xF10004A5, 0x54FFFF81, 0x00000000, 0, 0,
        ];
        words.CopyTo(new Span<uint>(m.Page(CodeOwn), words.Length));
        m.Map(Code, CodeOwn, execute: true);
        m.Map(A, PageA, write: true);
        m.Map(B, PageB, write: true);
        return m;
    }

    private static void Run(TestMachine m, int at, ulong x1, ulong x3, ulong times)
    {
        m.X(1) = x1; m.X(3) = x3; m.X(5) = times;
        m.Pc = Code + (ulong)at;
        // (the undefined word a program ends in: an engine that runs everything raises it, another hands it back)
        Assert.True(m.Run(out _) is CpuExit.Unsupported or CpuExit.Illegal);
        Assert.Equal(0u, m.Engine.ExitWord);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TwoPagesThatShareAPlaceAreBothReadAndWritten(CpuBackend backend)
    {
        using var m = NewMachine(backend);
        *(ulong*)m.Page(PageA) = 3;
        *(ulong*)m.Page(PageB) = 5;
        m.Engine.SwitchSpace(1);
        m.X(6) = 0;
        Run(m, 0, A, B, 1000);
        Assert.Equal(8000UL, m.X(6));
        long fills = m.Engine.Statistics.TlbFills;
        m.X(6) = 0;
        Run(m, 0, A, B, 1000);
        Assert.Equal(8000UL, m.X(6));
        // (the pages changed places a thousand times: no walk of the page tables for any of them)
        if (CpuEngine.s_second != 0) Assert.Equal(fills, m.Engine.Statistics.TlbFills);

        m.X(2) = 7; m.X(4) = 9;
        Run(m, 0x20, A, B, 1000);
        Assert.Equal(7UL, *(ulong*)m.Page(PageA));
        Assert.Equal(9UL, *(ulong*)m.Page(PageB));
        fills = m.Engine.Statistics.TlbFills;
        m.X(2) = 17; m.X(4) = 19;
        Run(m, 0x20, A, B, 1000);
        Assert.Equal(17UL, *(ulong*)m.Page(PageA));
        Assert.Equal(19UL, *(ulong*)m.Page(PageB));
        if (CpuEngine.s_second != 0) Assert.Equal(fills, m.Engine.Statistics.TlbFills);

        // A load from one and a store into the other need no place of the other's at all
        Run(m, 0x40, A, B, 1000);
        Assert.Equal(18UL, *(ulong*)m.Page(PageB));
        fills = m.Engine.Statistics.TlbFills;
        Run(m, 0x40, A, B, 1000);
        if (CpuEngine.s_second != 0) Assert.Equal(fills, m.Engine.Statistics.TlbFills);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AFlushReachesThePageThatWasPutOut(CpuBackend backend)
    {
        using var m = NewMachine(backend);
        *(ulong*)m.Page(PageA) = 3;
        *(ulong*)m.Page(PageB) = 5;
        *(ulong*)m.Page(PageC) = 100;
        m.Engine.SwitchSpace(1);
        // (A's entries are put out by B's: the last access of the loop is to B)
        m.X(6) = 0;
        Run(m, 0, A, B, 3);
        Assert.Equal(24UL, m.X(6));
        m.X(2) = 3; m.X(4) = 5;
        Run(m, 0x20, A, B, 3);

        // The kernel gives A another page and flushes the range: a load and a store see the new one
        m.Map(A, PageC, write: true);
        m.Engine.FlushRange(A, A + 4096);
        m.X(6) = 0;
        Run(m, 0, A, B, 1);
        Assert.Equal(105UL, m.X(6));
        m.X(2) = 101; m.X(4) = 5;
        Run(m, 0x20, A, B, 1);
        Assert.Equal(101UL, *(ulong*)m.Page(PageC));
        Assert.Equal(3UL, *(ulong*)m.Page(PageA));

        // And back, with a flush of everything, while A is the one put out again
        Run(m, 0x20, A, B, 3);
        m.Map(A, PageA, write: true);
        m.Engine.FlushAll();
        m.X(6) = 0;
        Run(m, 0, A, B, 1);
        Assert.Equal(8UL, m.X(6));
        m.X(2) = 33;
        Run(m, 0x20, A, B, 1);
        Assert.Equal(33UL, *(ulong*)m.Page(PageA));
        Assert.Equal(101UL, *(ulong*)m.Page(PageC));

        // A page that is gone is a fault, also where its entry was put out and kept
        m.X(2) = 3;
        Run(m, 0x20, A, B, 3);
        m.Unmap(A);
        m.Engine.FlushRange(A, A + 4096);
        m.X(1) = A; m.X(3) = B; m.X(5) = 1;
        m.Pc = Code;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal(A, m.Engine.FaultAddress);
    }

    [Theory]
    [InlineData(CpuBackend.None, 0)]
    [InlineData(CpuBackend.None, 4)]
    [InlineData(CpuBackend.Native, 0)]
    [InlineData(CpuBackend.Native, 4)]
    [InlineData(CpuBackend.Il, 4)]
    public void AnotherAddressSpaceHasItsOwnPagesThere(CpuBackend backend, int spaces)
    {
        using var m = NewMachine(backend, spaces);
        *(ulong*)m.Page(PageA) = 3;
        *(ulong*)m.Page(PageB) = 5;
        *(ulong*)m.Page(PageC) = 100;
        m.Engine.SwitchSpace(1);
        m.X(6) = 0;
        Run(m, 0, A, B, 3);
        m.X(2) = 3; m.X(4) = 5;
        Run(m, 0x20, A, B, 3);

        // The second address space has another page at A (the kernel says nothing of that to the CPU but the switch)
        m.Map(A, PageC, write: true);
        m.Engine.SwitchSpace(2);
        m.X(6) = 0;
        Run(m, 0, A, B, 2);
        Assert.Equal(210UL, m.X(6));
        m.X(2) = 102; m.X(4) = 5;
        Run(m, 0x20, A, B, 2);
        Assert.Equal(102UL, *(ulong*)m.Page(PageC));
        Assert.Equal(3UL, *(ulong*)m.Page(PageA));

        // The first again: its own page, read and written
        m.Map(A, PageA, write: true);
        m.Engine.SwitchSpace(1);
        m.X(6) = 0;
        Run(m, 0, A, B, 2);
        Assert.Equal(16UL, m.X(6));
        m.X(2) = 4; m.X(4) = 5;
        Run(m, 0x20, A, B, 2);
        Assert.Equal(4UL, *(ulong*)m.Page(PageA));
        Assert.Equal(102UL, *(ulong*)m.Page(PageC));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AStoreIntoAPageOfCodeComesByTheEngineThoughItsEntryWasKept(CpuBackend backend)
    {
        using var m = NewMachine(backend);
        // PageA is data at A and code at another address: mov x0, #1; udf
        const ulong CodeA = 0x70_0000;
        *(uint*)(m.Page(PageA) + 0x100) = 0xD2800020;
        *(uint*)(m.Page(PageA) + 0x104) = 0;
        m.Map(CodeA, PageA, execute: true);
        m.Engine.SwitchSpace(1);
        // Stores into both pages, the last into B: A's entry for stores is put out, and kept
        m.X(2) = 1; m.X(4) = 2;
        Run(m, 0x20, A, B, 3);
        // Code is made from PageA: from now on a store into it comes by the engine
        m.Pc = CodeA + 0x100;
        Assert.True(m.Run(out _) is CpuExit.Unsupported or CpuExit.Illegal);
        Assert.Equal(1UL, m.X(0));
        // The store that changes the code (mov x0, #2), by A, and the code again
        long stored = m.Engine.Statistics.StoresIntoCode;
        m.X(2) = 0xD2800040; m.X(4) = 2;
        Run(m, 0x20, A + 0x100, B, 1);
        Assert.Equal(0xD2800040u, *(uint*)(m.Page(PageA) + 0x100));
        Assert.True(m.Engine.Statistics.StoresIntoCode > stored, "the store into a page of code did not come by the engine");
        // (the store wrote eight bytes: the word after it is zero as before)
        m.Pc = CodeA + 0x100;
        Assert.True(m.Run(out _) is CpuExit.Unsupported or CpuExit.Illegal);
        Assert.Equal(2UL, m.X(0));


        // Again, from another state: the page's entry for stores is in the TLB (the store came by the engine), is put
        // out by B's and kept, and code is made from the page once more
        m.X(2) = 1; m.X(4) = 2;
        Run(m, 0x20, A, B, 3);
        m.Pc = CodeA + 0x100;
        Assert.True(m.Run(out _) is CpuExit.Unsupported or CpuExit.Illegal);
        Assert.Equal(2UL, m.X(0));
        m.X(2) = 0xD2800060; m.X(4) = 2;
        Run(m, 0x20, A + 0x100, B, 1);
        m.Pc = CodeA + 0x100;
        Assert.True(m.Run(out _) is CpuExit.Unsupported or CpuExit.Illegal);
        Assert.Equal(3UL, m.X(0));
    }
}
