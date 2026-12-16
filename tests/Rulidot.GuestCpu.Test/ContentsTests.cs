namespace Rulidot.GuestCpu.Test;

/// <summary>
/// An engine whose flushes speak of mappings alone (<see cref="CpuEngineOptions.FlushesTellContents"/> off, the
/// kernel's contract from its version 5 on): that a page of code holds other code by the kernel's own writes is said
/// by <see cref="CpuEngine.ContentsChanged"/>, the kernel's kw_flush_icache.
/// </summary>
public sealed unsafe class ContentsTests
{
    private const ulong Code = TestMachine.CodeAt;

    private static TestMachine NewMachine()
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, where the host lets the process run it");
        return new TestMachine(new CpuEngineOptions { FlushesTellContents = false });
    }

    private static ulong CallFar(TestMachine m)
    {
        m.RunToEnd(Programs.CallFar);
        return m.X(0);
    }

    private static void Write(TestMachine m, uint word) => *(uint*)(m.Page(TestMachine.CodePage + 1) + (Programs.Far & 0xFFF)) = word;

    [Fact]
    public void AFlushSaysNothingOfWhatAPageHolds()
    {
        using var m = NewMachine();
        Assert.Equal(1011UL, CallFar(m));
        // Flushes of the mappings, of a range and of everything, as a fork and every page fault bring them: the
        // page's code runs again as it is, and is found by its page as before
        m.Engine.FlushRange(Code + 4096, Code + 8192);
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.FlushAll();
        long checkedBefore = m.Engine.Statistics.PagesChecked;
        Assert.Equal(1011UL, CallFar(m));
        Assert.Equal(checkedBefore, m.Engine.Statistics.PagesChecked);
    }

    [Fact]
    public void WhatTheKernelWroteIsRunOnceItSaysSo()
    {
        using var m = NewMachine();
        Assert.Equal(1011UL, CallFar(m));
        Write(m, 0xD28002C0); // mov x0, #22
        m.Engine.ContentsChanged(m.Page(TestMachine.CodePage + 1));
        Assert.Equal(1022UL, CallFar(m));
        Assert.Equal(1, m.Engine.ContentsChangedCount);
        // (and the page is compared once for it, not at every look from then on)
        long checkedBefore = m.Engine.Statistics.PagesChecked;
        m.Engine.FlushAll();
        Assert.Equal(1022UL, CallFar(m));
        Assert.Equal(checkedBefore, m.Engine.Statistics.PagesChecked);
    }

    [Fact]
    public void WhatTheKernelWroteWhileTheAddressSpaceWasAwayIsRunWhenItReturns()
    {
        using var m = NewMachine();
        m.Engine.SwitchSpace(1);
        Assert.Equal(1011UL, CallFar(m));
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.SwitchSpace(2);
        Write(m, 0xD28002C0);
        m.Engine.ContentsChanged(m.Page(TestMachine.CodePage + 1));
        m.Engine.SwitchSpace(1);
        Assert.Equal(1022UL, CallFar(m));
    }

    [Fact]
    public void APageThatIsAnotherPagesNowIsToldByThePage()
    {
        // A page of memory that the kernel freed and gave other code, mapped where the old code was: the mapping
        // is new (no flush need say so), and the kernel says of the page that its contents are new
        using var m = NewMachine();
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.SwitchSpace(7);
        Write(m, 0xD28002C0);
        m.Engine.ContentsChanged(m.Page(TestMachine.CodePage + 1));
        Assert.Equal(1022UL, CallFar(m));
    }

    [Fact]
    public void ContentsOfAPageWithoutCodeAreNobodysConcern()
    {
        using var m = NewMachine();
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.ContentsChanged(m.Page(TestMachine.DataPage));
        m.Engine.ContentsChanged(m.Page(TestMachine.SparePage));
        Assert.Equal(1011UL, CallFar(m));
    }
}
