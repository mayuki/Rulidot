using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The guest's code unchanged in a virtual machine of the host's (<see cref="CpuEngineOptions.Hypervisor"/> on macOS on
/// Apple silicon and on Windows on Arm, CpuEngine.Unchanged.cs): the page tables that are made of the guest's, what an
/// exception of the guest's code becomes, and the slices of time. Skipped where this process can have no virtual machine.
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class UnchangedTests
{
    private const ulong At = 0x50_0000, Data = TestMachine.DataAt;
    private const uint Nop = 0xD503201F, Svc = 0xD4000001, Self = 0x14000000;

    private static CpuEngineOptions Options(bool efficiency = false, int spaces = 16, CpuEnginePeers? peers = null) => new()
    {
        Hypervisor = true, HypervisorRequired = true, HypervisorEfficiency = efficiency, Complete = true, SvcExits = true, Spaces = spaces,
        Peers = peers, PollInterrupts = peers is not null, HypervisorProcessors = peers is null ? 1 : 2,
    };

    private static TestMachine NewMachine(CpuEngineOptions options, params uint[] words)
        => NewMachine(options, false, words);

    private static TestMachine NewMachine(CpuEngineOptions options, bool sv48, params uint[] words)
    {
        Assert.SkipUnless(CpuEngine.UnchangedHost, "the guest's code runs unchanged on macOS on Apple silicon and on Windows on Arm");
        Assert.SkipWhen(CpuEngine.WhyNoHypervisor() is not null, CpuEngine.WhyNoHypervisor() ?? "");
        var m = new TestMachine(options, sv48);
        Assert.True(m.Engine.RunsUnchanged);
        // (the budget is time here, and goes on while the host runs something else on the processor's core: a run that
        // is to end by itself gets ten seconds)
        m.Budget = 10_000_000_000;
        words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        return m;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASystemCallComesBackWithTheRegistersAsTheyAre(bool efficiency)
    {
        // ADD X0, X1, X2; ADDS X3, X3, #1; FADD D2, D0, D1; MSR TPIDR_EL0, X0; SVC
        using var m = NewMachine(Options(efficiency), 0x8B020020, 0xB1000463, 0x1E612802, 0xD51BD040, Svc, Svc);
        for (int i = 4; i < 31; i++) m.X(i) = (ulong)i * 0x1_0001_0001;
        for (int v = 3; v < 32; v++) { m.V(v) = (ulong)v << 33; m.V(v, 1) = ~(ulong)v; }
        m.X(1) = 40; m.X(2) = 2; m.X(3) = ulong.MaxValue; m.D(0) = 1.5; m.D(1) = 0.25;
        Assert.Equal(CpuExit.Syscall, m.Run(out long used));
        Assert.True(used > 0);
        Assert.Equal(At + 20, m.Pc);
        Assert.Equal(42UL, m.X(0));
        Assert.Equal(0UL, m.X(3));
        Assert.Equal(0b0110u, m.Nzcv);
        Assert.Equal(1.75, m.D(2));
        Assert.Equal(42UL, *(ulong*)(m.Regs + 280));
        Assert.Equal(TestMachine.StackTop, m.X(31));
        for (int i = 4; i < 31; i++) Assert.Equal((ulong)i * 0x1_0001_0001, m.X(i));
        for (int v = 3; v < 32; v++) { Assert.Equal((ulong)v << 33, m.V(v)); Assert.Equal(~(ulong)v, m.V(v, 1)); }
        // and on from there
        m.X(0) = 7;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(At + 24, m.Pc);
        Assert.Equal(7UL, m.X(0));
    }

    [Fact]
    public void AnAccessThatThePagesDoNotAllowIsAFaultAndThenIsMade()
    {
        // LDR X0, [X1]; STR X0, [X1, #8]; SVC
        using var m = NewMachine(Options(), 0xF9400020, 0xF9000420, Svc);
        m.X(1) = 0x7000_0000;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal((At, 0x7000_0000UL, false, false), (m.Pc, m.Engine.FaultAddress, m.Engine.FaultWrite, m.Engine.FaultExec));
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 99;
        m.Map(0x7000_0000, TestMachine.SparePage + 1);
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal((At + 4, 0x7000_0008UL, true, false), (m.Pc, m.Engine.FaultAddress, m.Engine.FaultWrite, m.Engine.FaultExec));
        Assert.Equal(99UL, m.X(0));
        m.Map(0x7000_0000, TestMachine.SparePage + 1, write: true);
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(99UL, ((ulong*)m.Page(TestMachine.SparePage + 1))[1]);
    }

    [Theory]
    [InlineData(0x0001_0000_0000_0000UL)]
    [InlineData(0x8000_0000_0000_0000UL)]
    [InlineData(0xFFFF_8000_0000_0000UL)] // (where the machine's own code has its memory)
    [InlineData(0xFFFF_8001_0000_0000UL)]
    [InlineData(0xFFFF_FFFF_FFFF_FFF8UL)]
    public void AnAddressThatIsNoneOfTheGuestsIsAFault(ulong address)
    {
        // (one machine after the other: Windows has one at a time for a process)
        using (var m = NewMachine(Options(), 0xF9400020, Svc))
        {
            m.X(1) = address;
            Assert.Equal(CpuExit.Fault, m.Run(out _));
            ulong fault = address;
#if RULIDOT_ANDROID_CPU
            // Android ignores the tag on data addresses. Instruction addresses keep it.
            fault &= 0x00FF_FFFF_FFFF_FFFFUL;
#endif
            Assert.Equal((At, fault), (m.Pc, m.Engine.FaultAddress));
        }
        using var jumps = NewMachine(Options(), 0xD61F0020); // BR X1
        jumps.X(1) = address;
        Assert.Equal(CpuExit.Fault, jumps.Run(out _));
        Assert.Equal((address, address, true), (jumps.Pc, jumps.Engine.FaultAddress, jumps.Engine.FaultExec));
    }

    // (the efficiency mode: with stretches on the engine's own code, which must see the same)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFlushTakesThePageThatWasThere(bool efficiency)
    {
        using var m = NewMachine(Options(efficiency), 0xF9400020, Svc);
        *(ulong*)m.Page(TestMachine.DataPage) = 1;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 2;
        ulong Load()
        {
            m.Pc = At; m.X(1) = Data;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            return m.X(0);
        }
        Assert.Equal(1UL, Load());
        m.Map(Data, TestMachine.SparePage + 1);
        m.Engine.FlushRange(Data, Data + 4096);
        Assert.Equal(2UL, Load());
        m.Map(Data, TestMachine.DataPage);
        m.Engine.FlushAll();
        Assert.Equal(1UL, Load());
        // A page less: the access is the guest's fault
        m.Unmap(Data);
        m.Engine.FlushRange(Data, Data + 4096);
        m.Pc = At;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        // Read-only where it was not
        m.Map(Data, TestMachine.DataPage, write: true);
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        ((uint*)m.Page(TestMachine.SparePage))[0] = 0xF9000020; // STR X0, [X1]
        m.Engine.FlushRange(At, At + 4096);
        Assert.Equal(1UL, Load());
        m.Map(Data, TestMachine.DataPage);
        m.Engine.FlushRange(Data, Data + 4096);
        m.Pc = At;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.True(m.Engine.FaultWrite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatTheKernelWroteRunsAfterItsFlush(bool efficiency)
    {
        using var m = NewMachine(Options(efficiency), 0xD2800020, Svc); // MOVZ X0, #1
        for (uint n = 1; n < 200; n++)
        {
            ((uint*)m.Page(TestMachine.SparePage))[0] = 0xD2800000 | n << 5;
            m.Engine.FlushRange(At, At + 4096);
            m.Pc = At;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(n, m.X(0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatTheGuestWroteRunsAfterItsOwnCacheMaintenance(bool efficiency)
    {
        // STR W0, [X1]; DC CVAU, X1; DSB ISH; IC IVAU, X1; DSB ISH; ISB; BR X1, where an SVC follows
        using var m = NewMachine(Options(efficiency), 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, 0xD61F0020);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        for (uint n = 1; n < 200; n++)
        {
            m.Pc = At; m.X(0) = 0xD2800002 | n << 5; m.X(1) = 0x60_0000; // MOVZ X2, #n
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(n, m.X(2));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASliceEndsWhereItsTimeDoes(bool efficiency)
    {
        using var m = NewMachine(Options(efficiency), 0x91000400, 0x17FFFFFF); // ADD X0, X0, #1; B .-4
        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 50; i++)
        {
            ulong before = m.X(0);
            Assert.Equal(CpuExit.Stop, m.Run(out long used, budget: 200_000));
            Assert.Equal(200_000, used);
            Assert.True(m.X(0) > before);
        }
        TimeSpan took = System.Diagnostics.Stopwatch.GetElapsedTime(t);
        Assert.True(took >= TimeSpan.FromMilliseconds(10), $"fifty slices of 200 microseconds in {took}");
    }

    [Fact]
    public void ABudgetOfOneIsOneInstruction()
    {
        using var m = NewMachine(Options(), 0x91000400, 0x91000400, 0x17FFFFFE); // ADD X0, X0, #1, twice; B .-8
        ulong[] pcs = [At + 4, At + 8, At, At + 4];
        foreach (ulong pc in pcs)
        {
            Assert.Equal(CpuExit.Stop, m.Run(out long used, budget: 1));
            Assert.Equal(1, used);
            Assert.Equal(pc, m.Pc);
        }
        Assert.Equal(3UL, m.X(0));
    }

    [Fact]
    public void TheCounterCountsNanosecondsThatTheGuestsCodeRan()
    {
        // MRS X0, CNTFRQ_EL0; MRS X1, CNTVCT_EL0; SUBS X3, X3, #1; B.NE .-4; MRS X2, CNTVCT_EL0; SVC
        using var m = NewMachine(Options(), 0xD53BE000, 0xD53BE041, 0xF1000463, 0x54FFFFE1, 0xD53BE042, Svc);
        m.X(3) = 1_000_000;
        Assert.Equal(CpuExit.Syscall, m.Run(out long used, budget: 1_000_000_000));
        Assert.Equal(1_000_000_000UL, m.X(0));
        Assert.True(m.X(2) > m.X(1) && m.X(2) - m.X(1) <= (ulong)used, $"{m.X(1)} to {m.X(2)} in {used}");
        Assert.True(m.X(2) - m.X(1) > 100_000, $"a million turns in {m.X(2) - m.X(1)} ns");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CounterReadsFollowTheGuestClockAcrossAReset(bool efficiency)
    {
        // MRS Xt, CNTVCT_EL0 for every Rt (including XZR), then SVC.
        uint[] words = new uint[35];
        for (int i = 0; i < 32; i++) words[i] = 0xD53BE040u | (uint)i;
        words[32] = Svc;
        words[33] = 0xD53BE000; // MRS X0, CNTFRQ_EL0
        words[34] = Svc;
        using var m = efficiency ? EfficiencyMachine(0, words) : NewMachine(Options(), words);
        m.Engine.Flags = CpuEngine.FlagsFromNzcv(0xA0000000);
        m.V(1) = 123;
        foreach (long offset in new[] { 100_000_000_000L, 1_000L })
        {
            var clock = new GuestClock(System.Diagnostics.Stopwatch.GetTimestamp(), offset);
            m.Engine.Clock = clock;
            m.Pc = At;
            ulong before = (ulong)clock.Now;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            ulong after = (ulong)(clock.Now + Ahead);
            for (int i = 0; i < 31; i++)
            {
                Assert.InRange(m.X(i), before, after);
                before = m.X(i);
            }
            Assert.Equal(At + 132, m.Pc);
            Assert.Equal(TestMachine.StackTop, m.X(31));
            Assert.Equal(0b1010u, m.Nzcv);
            Assert.Equal(123UL, m.V(1));
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(1_000_000_000UL, m.X(0));
        }

        m.Engine.Clock = null;
        m.Engine.CounterBase = 1_000_000_000_000;
        m.Pc = At;
        Assert.Equal(CpuExit.Syscall, m.Run(out long used));
        Assert.InRange((long)m.X(0), m.Engine.CounterBase, m.Engine.CounterBase + used);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedClockReadsRespectTheSliceTimer(bool efficiency)
    {
        // MRS X0, CNTVCT_EL0; B .-4
        uint[] words = [0xD53BE040, 0x17FFFFFF];
        using var m = efficiency ? EfficiencyMachine(0, words) : NewMachine(Options(), words);
        var clock = new GuestClock(System.Diagnostics.Stopwatch.GetTimestamp(), 1);
        m.Engine.Clock = clock;
        for (int i = 0; i < 3; i++)
        {
            long before = clock.Now;
            Assert.Equal(CpuExit.Stop, m.Run(out long used, budget: 1_000_000));
            Assert.Equal(1_000_000, used);
            Assert.InRange((long)m.X(0), before, clock.Now + Ahead);
        }
    }

#if RULIDOT_ANDROID_CPU
    // The Android CPU's machine on Windows on Arm answers a read of the clock itself (Arm64Machine.SetClock): what the
    // guest reads is never behind the host's clock, and ahead by no more than the way back from the machine takes.
    // That is 0.2 µs once the machine has been left a few times, and more just after a rest.
    private static long Ahead => Arm64Machine.IsHost ? 100_000 : 0;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMachineAnswersReadsOfTheClockItself(bool efficiency)
    {
        Assert.SkipUnless(Arm64Machine.IsHost, "the machine of Windows on Arm answers them; macOS's has the processor's counter be the host's clock");
        // MRS X0, CNTVCT_EL0; MRS X9, CNTVCT_EL0; MRS X30, CNTVCT_EL0; SVC; B .-16
        uint[] words = [0xD53BE040, 0xD53BE049, 0xD53BE05E, Svc, 0x17FFFFFC];
        using var m = efficiency ? EfficiencyMachine(0, words) : NewMachine(Options(), words);
        var clock = new GuestClock(System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency, 5_000_000_000);
        m.Engine.Clock = clock;
        ulong last = 0;
        for (int i = 0; i < 3000; i++)
        {
            // (a rest: the bias is found anew, and what the guest reads is still not behind)
            if (i == 2000) Thread.Sleep(1100);
            long before = clock.Now;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            long after = clock.Now;
            Assert.True((long)m.X(0) >= before, $"run {i}: {m.X(0)} read where the host's clock had been {before} before");
            Assert.True(m.X(0) > last && m.X(9) > m.X(0) && m.X(30) > m.X(9), $"run {i}: {last}, {m.X(0)}, {m.X(9)}, {m.X(30)}");
            if (i is < 2000 or >= 2100) Assert.True((long)m.X(30) <= after + Ahead, $"run {i}: {m.X(30)} read where the host's clock was {after} afterwards");
            last = m.X(30);
            if (i % 50 != 49) continue;
            // The engine reads the clock too (a stretch on its own code, the interpreter), by the host's alone: after the machine's
            ulong engine = m.Engine.Counter;
            Assert.True(engine > last && (long)engine <= clock.Now + Ahead, $"run {i}: the engine read {engine} after {last}");
            last = engine;
        }
        Assert.Equal(9000, m.Engine.MachineClockReads);
        Assert.Contains(" 0 other exceptions", m.Engine.HypervisorReport);
    }

    [Fact]
    public void WithSeveralCpusTheEngineAnswersReadsOfTheClock()
    {
        Assert.SkipUnless(Arm64Machine.IsHost, "the machine of Windows on Arm");
        // MRS X0, CNTVCT_EL0; SVC
        using var m = NewMachine(Options(peers: new CpuEnginePeers()), 0xD53BE040, Svc);
        var clock = new GuestClock(System.Diagnostics.Stopwatch.GetTimestamp(), 7_000_000_000);
        m.Engine.Clock = clock;
        long before = clock.Now;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.InRange((long)m.X(0), before, clock.Now);
        Assert.Equal(0, m.Engine.MachineClockReads);
    }
#else
    private static long Ahead => 0;
#endif

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherCpusInterruptEndsASlice(bool efficiency)
    {
        using var m = NewMachine(Options(efficiency, peers: new CpuEnginePeers()), Self);
        uint* word = (uint*)(m.Page(TestMachine.DataPage) + 64);
        m.Engine.InterruptWord = word;
        for (int after = 0; after < 3; after++)
        {
            // (while the engine spins, and once it sleeps)
            *word = 0;
            int delay = after * 20;
            nint at = (nint)word;
            var raise = new Thread(() => { Thread.Sleep(delay); Volatile.Write(ref *(uint*)at, 1); });
            raise.Start();
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.Equal(CpuExit.Stop, m.Run(out _, budget: 5_000_000_000));
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(t) < TimeSpan.FromSeconds(2), "the interrupt waited for the end of the slice");
            raise.Join();
        }
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(2, false)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(16, true)]
    [InlineData(0, true)]
    public void AnAddressSpaceComesBackAsItsTablesHaveItThen(int spaces, bool efficiency)
    {
        using var m = NewMachine(Options(efficiency, spaces: spaces), 0xF9400020, Svc);
        ulong Load()
        {
            m.Pc = At; m.X(1) = Data;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            return m.X(0);
        }
        int[] pages = [TestMachine.DataPage, TestMachine.SparePage + 1, TestMachine.SparePage + 2];
        for (int i = 0; i < 3; i++) *(ulong*)m.Page(pages[i]) = (ulong)i + 10;
        for (int turn = 0; turn < 12; turn++)
        {
            // Each space has a page of its own there, and another one from turn to turn, which nothing says
            for (ulong space = 1; space <= 3; space++)
            {
                int page = (int)(space + (ulong)turn) % 3;
                m.Map(Data, pages[page]);
                m.Engine.SwitchSpace(space);
                Assert.Equal((ulong)page + 10, Load());
            }
        }
        m.Unmap(Data);
        m.Engine.SwitchSpace(1);
        m.Pc = At; m.X(1) = Data;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
    }

    [Fact]
    public void SequentialReadsLookAheadAndRecheckThePagesWhenTheSpaceReturns()
    {
        Assert.SkipUnless(AppleHypervisor.IsHost, "Hypervisor.framework shadow mappings");
        using var m = EfficiencyMachine(0, 0xF9400020, Svc); // LDR X0, [X1]
        const ulong first = 0x100_0000;
        *(ulong*)m.Page(TestMachine.DataPage) = 11;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 22;
        for (int i = 0; i < 32; i++) m.Map(first + (ulong)i * 4096, TestMachine.DataPage);
        ulong Load(int page)
        {
            m.Pc = At; m.X(1) = first + (ulong)page * 4096;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            return m.X(0);
        }

        m.Engine.SwitchSpace(1);
        for (int i = 0; i <= 16; i++) Assert.Equal(11UL, Load(i));
        // The next page is already mapped. Only the system call leaves the machine.
        long before = m.Engine.MachineEntries;
        Assert.Equal(11UL, Load(17));
        Assert.Equal(before + 1, m.Engine.MachineEntries);

        m.Engine.SwitchSpace(2);
        m.Map(first + 18 * 4096, TestMachine.SparePage + 1);
        m.Unmap(first + 19 * 4096);
        m.Engine.SwitchSpace(1);
        Assert.Equal(22UL, Load(18));
        m.Pc = At; m.X(1) = first + 19 * 4096;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal(first + 19 * 4096, m.Engine.FaultAddress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShadowDetectsChangedPagesAndPermissionsWithoutAFlush(bool peers)
    {
        Assert.SkipUnless(AppleHypervisor.IsHost, "Hypervisor.framework shadow mappings");
        // LDR X0, [X1]; SVC; STR X0, [X1]; SVC
        var options = Options(peers: peers ? new CpuEnginePeers() : null);
        using var m = NewMachine(options, sv48: true, 0xF9400020, Svc, 0xF9000020, Svc);
        *(ulong*)m.Page(TestMachine.DataPage) = 11;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 22;
        CpuExit Access(ulong address, bool write = false)
        {
            m.Pc = write ? At + 8 : At;
            m.X(1) = address;
            return m.Run(out _);
        }

        for (int i = 0; i < 16; i++) m.Map(Data + (ulong)i * 4096, TestMachine.DataPage, write: true);
        m.Engine.SwitchSpace(1);
        // Start tracking before the faults. Sequential read-ahead must register its pages too.
        m.Engine.SwitchSpace(2);
        m.Engine.SwitchSpace(1);
        for (int i = 0; i < 16; i++) Assert.Equal(CpuExit.Syscall, Access(Data + (ulong)i * 4096));
        m.Engine.SwitchSpace(2);
#if RULIDOT_ANDROID_CPU
        long walks = m.Engine.ShadowWalks, unchanged = m.Engine.ShadowUnchanged;
#endif
        m.Engine.SwitchSpace(1);
#if RULIDOT_ANDROID_CPU
        // Code and 16 data pages. A peer can edit the guest tables during inspection.
        Assert.Equal(walks + (peers ? 17 : 0), m.Engine.ShadowWalks);
        Assert.Equal(unchanged + (peers ? 0 : 17), m.Engine.ShadowUnchanged);
#endif
        m.Engine.SwitchSpace(2);
        m.Map(Data, TestMachine.DataPage);
        m.Unmap(Data + 4096);
        m.Map(Data + 15 * 4096, TestMachine.SparePage + 1);
        m.Engine.SwitchSpace(1);
#if RULIDOT_ANDROID_CPU
        Assert.Equal(walks + (peers ? 34 : 3), m.Engine.ShadowWalks);
#endif
        Assert.Equal(CpuExit.Fault, Access(Data, write: true));
        Assert.Equal(CpuExit.Fault, Access(Data + 4096));
        Assert.Equal(CpuExit.Syscall, Access(Data + 15 * 4096));
        Assert.Equal(22UL, m.X(0));
        Assert.Equal(CpuExit.Syscall, Access(Data));
        Assert.Equal(11UL, m.X(0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AReplacedSv48PathCannotKeepAnOldMapping(int level)
    {
        Assert.SkipUnless(AppleHypervisor.IsHost, "Hypervisor.framework shadow mappings");
        using var m = NewMachine(Options(), sv48: true, 0xF9400020, Svc); // LDR X0, [X1]
        *(ulong*)m.Page(TestMachine.DataPage) = 11;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 22;
        ulong Load()
        {
            m.Pc = At; m.X(1) = Data;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            return m.X(0);
        }
        m.Engine.SwitchSpace(1);
        Assert.Equal(11UL, Load());
        m.Engine.SwitchSpace(2);
        m.Engine.SwitchSpace(1);
        m.Engine.SwitchSpace(2);
        m.ReplaceTables(Data, level);
        m.Map(Data, TestMachine.SparePage + 1);
        m.Engine.SwitchSpace(1);
        Assert.Equal(22UL, Load());
        m.Engine.FlushRange(Data, Data + 4096);
        m.Map(Data, TestMachine.DataPage);
        Assert.Equal(11UL, Load());
        m.Engine.SwitchSpace(2);
        m.Map(Data, TestMachine.SparePage + 1);
        m.Engine.SwitchSpace(1);
        Assert.Equal(22UL, Load());
    }

    [Fact]
    public void ShadowDropsExecutableAccessWhenCodeMovesOrLosesPermission()
    {
        Assert.SkipUnless(AppleHypervisor.IsHost, "Hypervisor.framework shadow mappings");
        using var m = NewMachine(Options(), sv48: true, 0xD2800020, Svc); // MOV X0, #1
        const int other = TestMachine.SparePage + 1;
        uint* code = (uint*)m.Page(other);
        code[0] = 0xD2800040; // MOV X0, #2
        code[1] = Svc;

        m.Engine.SwitchSpace(1);
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(1UL, m.X(0));
        m.Engine.SwitchSpace(2);
        m.Engine.SwitchSpace(1);
        m.Engine.SwitchSpace(2);
        m.Map(At, other, execute: true);
        m.Engine.SwitchSpace(1);
        m.Pc = At;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(2UL, m.X(0));
        m.Engine.SwitchSpace(2);
        m.Map(At, other, execute: false);
        m.Engine.SwitchSpace(1);
        m.Pc = At;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.True(m.Engine.FaultExec);
    }

#if RULIDOT_ANDROID_CPU
    [Theory]
    [InlineData(false, 2048)]
    [InlineData(true, 512)]
    public void ShadowBudgetDistinguishesDirectChecksFromFullWalks(bool peers, int returns)
    {
        Assert.SkipUnless(AppleHypervisor.IsHost, "Hypervisor.framework shadow mappings");
        using var m = NewMachine(Options(peers: peers ? new CpuEnginePeers() : null), sv48: true, 0xF9400020, Svc);
        void SwitchBack()
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
        }

        // Start tracking an empty space, then fill exactly 256 pages including code.
        m.Engine.SwitchSpace(1);
        SwitchBack();
        const ulong start = 0x100_0000;
        for (ulong i = 0; i < 255; i++) m.Map(start + i * 4096, TestMachine.DataPage);
        for (ulong i = 0; i < 255; i++)
        {
            m.Pc = At;
            m.X(1) = start + i * 4096;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
        }

        for (int i = 0; i < returns; i++) SwitchBack();
        Assert.Equal(peers ? 256L * returns : 0L, m.Engine.ShadowWalks);
        Assert.Equal(peers ? 0L : 256L * returns, m.Engine.ShadowUnchanged);
        // The following return discards the space without rechecking its pages.
        SwitchBack();
        Assert.Equal(256L * returns, m.Engine.ShadowWalks + m.Engine.ShadowUnchanged);
    }
#endif

    [Fact]
    public void ColdPagesCanChangeWhileTwoAddressSpacesTakeShortTurns()
    {
        using var m = NewMachine(Options(), sv48: true, 0xF9400020, Svc); // LDR X0, [X1]
        const ulong first = 0x100_0000, last = first + 511 * 4096;
        *(ulong*)m.Page(TestMachine.DataPage) = 11;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 22;
        CpuExit Load(ulong address)
        {
            m.Pc = At; m.X(1) = address;
            return m.Run(out _);
        }

        // Touch a whole leaf once, then keep just one page hot. Direct checks
        // retain the cold pages beyond the original 256 returns on Android.
        m.Engine.SwitchSpace(1);
        for (ulong address = first; address <= last; address += 4096) m.Map(address, TestMachine.DataPage);
        for (ulong address = first; address <= last; address += 4096)
            Assert.Equal(CpuExit.Syscall, Load(address));
        for (int i = 0; i < 256; i++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
            Assert.Equal(CpuExit.Syscall, Load(first));
            Assert.Equal(11UL, m.X(0));
        }
        m.Engine.SwitchSpace(2);
        m.Map(first, TestMachine.SparePage + 1);
        m.Unmap(last);
        m.Engine.SwitchSpace(1);
        Assert.Equal(CpuExit.Syscall, Load(first));
        Assert.Equal(22UL, m.X(0));
        Assert.Equal(CpuExit.Fault, Load(last));
        Assert.Equal(last, m.Engine.FaultAddress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatWasWrittenWhileItsSpaceWasAwayIsNewAfterItsFlush(bool efficiency)
    {
        using var m = NewMachine(Options(efficiency), 0xD2800020, Svc);
        m.Engine.SwitchSpace(1);
        for (uint n = 1; n < 50; n++)
        {
            m.Engine.SwitchSpace(2);
            ((uint*)m.Page(TestMachine.SparePage))[0] = 0xD2800000 | n << 5;
            // (a debugger's write, said by the page's address; or everything flushed)
            if (n % 2 == 0) m.Engine.FlushRange(At, At + 4096); else m.Engine.FlushAll();
            m.Engine.SwitchSpace(1);
            m.Pc = At;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(n, m.X(0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatChangedWhileItsSpaceWasAwayIsNewWithNoFlushAtAll(bool efficiency)
    {
        // As when a process ends and another has its first table, and one of its pages at the same address: nothing
        // says so but that the address space is the CPU's again, and the entry is as it was. (The efficiency mode:
        // after the first run, each on the engine's own code, which must not run what it made of the page before)
        using var m = NewMachine(Options(efficiency), sv48: true, 0xD2800020, Svc);
        int wrong = 0;
        for (uint n = 1; n < 2000; n++)
        {
            m.Engine.SwitchSpace(2);
            ((uint*)m.Page(TestMachine.SparePage))[0] = 0xD2800000 | n << 5;
            m.Engine.SwitchSpace(1);
            m.Pc = At;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            if (m.X(0) != n) wrong++;
        }
        Assert.Equal(0, wrong);
    }

    [Fact]
    public void MoreAddressSpacesAndPagesThanThereAreTablesFor()
    {
        // LDR X0, [X1]; SVC, at addresses gigabytes from each other: three tables for each
        using var m = NewMachine(Options(), 0xF9400020, Svc);
        *(ulong*)m.Page(TestMachine.DataPage) = 77;
        for (ulong i = 1; i < 8000; i++)
        {
            ulong address = i << 33;
            m.Map(address, TestMachine.DataPage);
            m.Pc = At; m.X(1) = address; m.X(0) = 0;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(77UL, m.X(0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MachinesOfOneProcessRunAtTheSameTime(bool efficiency)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows gives a process's memory to one virtual machine at a time");
        NewMachine(Options(), Nop).Dispose(); // (skips)
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = TestContext.Current.CancellationToken }, n =>
        {
            // (with lanes, a thread's own processor runs one machine's CPU and then another's)
            using var m = NewMachine(Options(efficiency), 0xF9400020, 0x91000400, 0xF9000020, Svc); // LDR X0, [X1]; ADD X0, X0, #1; STR X0, [X1]; SVC
            m.Map(Data, TestMachine.DataPage, write: true);
            *(ulong*)m.Page(TestMachine.DataPage) = (ulong)n << 32;
            for (int i = 0; i < 2000; i++)
            {
                m.Pc = At; m.X(1) = Data;
                Assert.Equal(CpuExit.Syscall, m.Run(out _));
            }
            Assert.Equal(((ulong)n << 32) + 2000, *(ulong*)m.Page(TestMachine.DataPage));
        });
    }

    // ---- stretches: in the efficiency mode, from a return of the kernel's on, the engine's own code ----

    private static TestMachine StretchingMachine(long most, params uint[] words)
    {
        Assert.SkipUnless(CpuEngine.UnchangedHost && CpuEngine.IsSupported, "stretches are macOS's and Windows on Arm's, where the engine makes machine code");
        TestMachine m = EfficiencyMachine(most, words);
        Assert.True(m.Engine.Stretching);
        return m;
    }

    /// <summary>A machine of the efficiency mode, with stretches of so many instructions at most (0: none, and every run enters the machine).</summary>
    private static TestMachine EfficiencyMachine(long stretchMost, params uint[] words)
    {
        long was = CpuEngine.StretchMost;
        CpuEngine.StretchMost = stretchMost;
        try
        {
            return NewMachine(Options(efficiency: true), words);
        }
        finally
        {
            CpuEngine.StretchMost = was;
        }
    }

    /// <summary>Two CPUs of a machine in the efficiency mode, even with a lower limit on the number of CPUs.</summary>
    private static (TestMachine A, TestMachine B) TwoStretchingCpus(CpuEnginePeers peers, params uint[] words)
    {
        int was = CpuEngine.StretchCpusMost;
        CpuEngine.StretchCpusMost = int.MaxValue;
        try
        {
            TestMachine a = NewMachine(Options(efficiency: true, peers: peers), words);
            try
            {
                return (a, new TestMachine(a, Options(efficiency: true, peers: peers)) { Budget = a.Budget });
            }
            catch
            {
                a.Dispose();
                throw;
            }
        }
        finally
        {
            CpuEngine.StretchCpusMost = was;
        }
    }

    [Fact]
    public void WhatComesAfterASystemCallRunsOnTheEnginesCode()
    {
        using var m = StretchingMachine(4096, 0x91000400, Svc, 0x17FFFFFE); // ADD X0, X0, #1; SVC; B .-8
        // (the first run is the machine's: no call of the kernel's came before it; and the first stretches that come to
        // code with no block yet leave it to the machine, four times for each of the two on macOS; on Windows on Arm,
        // where an exit costs more than a block, none)
        int cold = Arm64Machine.IsHost ? 0 : 8;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        long entries = m.Engine.MachineEntries;
        for (int i = 1; i < 10; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(entries + cold, m.Engine.MachineEntries);
        Assert.Equal(cold, m.Engine.StretchCounts.Cold);
        long stretches = m.Engine.StretchCounts.Run;
        for (int i = 10; i < 1000; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(1000UL, m.X(0));
        Assert.Equal(stretches + 990, m.Engine.StretchCounts.Run);
        Assert.Equal(entries + cold, m.Engine.MachineEntries);
    }

    [Fact]
    public void AStretchLongerThanItsMostGoesOnInTheMachine()
    {
        // MOV X3, X4; SUBS X3, X3, #1; B.NE .-4; ADD X0, X0, #1; SVC; B .-20
        using var m = StretchingMachine(1000, 0xAA0403E3, 0xF1000463, 0x54FFFFE1, 0x91000400, Svc, 0x17FFFFFB);
        m.X(4) = 100;
        for (int i = 0; i < 100; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        long before = m.Engine.StretchCounts.Long, entries = m.Engine.MachineEntries;
        m.X(4) = 10_000;
        for (int i = 0; i < 100; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(200UL, m.X(0));
        Assert.Equal(0UL, m.X(3));
        // (each that is tried is long, and after each the next ones go to the machine straight, more of them each time)
        long tried = m.Engine.StretchCounts.Long - before;
        Assert.InRange(tried, 2, 20);
        Assert.Equal(100, m.Engine.MachineEntries - entries);
    }

    [Fact]
    public void CodeThatTheMachineWroteIsNewOnTheEnginesCodeToo()
    {
        // At: STR W0, [X1]; DC CVAU, X1; DSB ISH; IC IVAU, X1; DSB ISH; ISB; SVC (in the machine);
        // At + 28: BR X1, to code that it wrote and an SVC (on the engine's code); At + 32: B .
        using var m = StretchingMachine(4096, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        for (uint n = 1; n < 100; n++)
        {
            // A slice that ends (shorter than a stretch: not one that sends the next to the machine): the next run is the machine's
            m.Pc = At + 32;
            Assert.Equal(CpuExit.Stop, m.Run(out _, budget: 1000));
            long stretches = m.Engine.StretchCounts.Run;
            m.Pc = At; m.X(0) = 0xD2800002 | n << 5; m.X(1) = 0x60_0000; // MOVZ X2, #n
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(stretches, m.Engine.StretchCounts.Run);
            // and after its system call the engine's
            m.Pc = At + 28;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(stretches + 1, m.Engine.StretchCounts.Run);
            Assert.Equal(n, m.X(2));
        }
        // (from the time the engine has made code of the page on, the machine wrote into it: after its first four
        // stretches there, which the machine ran; and maybe more, of the same page of the host's)
        Assert.True(m.Engine.MachineWatchHits >= 94, $"{m.Engine.MachineWatchHits} stores into watched pages");
        Assert.True(m.Engine.StretchCounts.Written >= 94, $"{m.Engine.StretchCounts.Written} pages of code written");
    }

    [Fact]
    public void StretchesPauseWhereTheMachineWritesIntoTheirCodeOften()
    {
        // As above, over and over: in every second stretch the code has had a store of the machine's since
        using var m = StretchingMachine(4096, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        long pausedAt = -1;
        for (uint n = 1; n < 400; n++)
        {
            m.Pc = At + 32;
            Assert.Equal(CpuExit.Stop, m.Run(out _, budget: 1000));
            m.Pc = At; m.X(0) = 0xD2800002 | (n & 0xFFFF) << 5; m.X(1) = 0x60_0000; // MOVZ X2, #n
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            m.Pc = At + 28;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(n, m.X(2));
            if (pausedAt < 0 && m.Engine.StretchCounts.Pauses != 0) pausedAt = m.Engine.StretchCounts.Run;
        }
        // (a window of 256 stretches, the half of them after a store: then none for the rest)
        Assert.Equal(1, m.Engine.StretchCounts.Pauses);
        Assert.Equal(pausedAt, m.Engine.StretchCounts.Run);
        Assert.InRange(pausedAt, 256, 300);
    }

    [Fact]
    public void CodeThatTheEngineWroteIsNewInTheMachineToo()
    {
        // At: STR W0, [X1]; DC CVAU, X1; DSB ISH; IC IVAU, X1; DSB ISH; ISB; SVC (on the engine's code, after a call);
        // At + 28: BR X1, to code that it wrote and an SVC (in the machine, after a slice that ended); At + 32: B .
        using var m = StretchingMachine(4096, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        m.Pc = At + 24;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        for (uint n = 1; n < 100; n++)
        {
            long stretches = m.Engine.StretchCounts.Run;
            m.Pc = At; m.X(0) = 0xD2800002 | n << 5; m.X(1) = 0x60_0000; // MOVZ X2, #n
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(stretches + 1, m.Engine.StretchCounts.Run);
            // (a slice that ends, on the engine's code too: the next run is the machine's)
            m.Pc = At + 32;
            Assert.Equal(CpuExit.Stop, m.Run(out _, budget: 1000));
            m.Pc = At + 28;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(stretches + 2, m.Engine.StretchCounts.Run);
            Assert.Equal(n, m.X(2));
        }
    }

    [Fact]
    public void MoreStoresOfTheMachineThanAreKeptAreAStoreIntoEveryPageOfCode()
    {
        // (a CPU that runs nothing while the others' machines write is told of every page, past so many)
        using var m = StretchingMachine(4096, 0xD2800020, Svc, 0x17FFFFFE); // MOVZ X0, #1; SVC; B .-8
        for (int i = 0; i < 3; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(1UL, m.X(0));
        // The kernel's write that nothing says (as the next address space's would be: the test above), and then
        // stores into other pages, more of them than the engine keeps
        ((uint*)m.Page(TestMachine.SparePage))[0] = 0xD2800040; // MOVZ X0, #2
        for (int i = 0; i < 5000; i++) m.Engine.Written((nint)m.Page(TestMachine.DataPage) + (nint)(i % 2) * 0x10_0000);
        long written = m.Engine.StretchCounts.Written;
        m.Pc = At;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(2UL, m.X(0));
        Assert.True(m.Engine.StretchCounts.Written > written);
    }

    [Fact]
    public void CodeThatAnotherCpuWroteOnItsEnginesCodeIsNewAfterItsCacheMaintenanceInTheMachine()
    {
        // The store on one CPU's engine (a stretch that ends right after it), the IC IVAU in its machine; the other
        // CPU's engine has code of the page, which it must compare before it runs it again.
        // At: STR W0, [X1]; DC CVAU, X1; DSB ISH; IC IVAU, X1; DSB ISH; ISB; SVC; At + 28: BR X1, to that code and an SVC
        var peers = new CpuEnginePeers();
        var (a, b) = TwoStretchingCpus(peers, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020);
        using var _a = a;
        using var _b = b;
        Assert.SkipUnless(a.Engine.Stretching && b.Engine.Stretching, "stretches are macOS's and Windows on Arm's, and RULIDOT_CPU_HVF_STRETCH=0 or RULIDOT_CPU_WHP_STRETCH=0 has none");
        a.Map(0x60_0000, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)a.Page(TestMachine.SparePage + 1))[0] = 0xD2800002; // MOVZ X2, #0
        ((uint*)a.Page(TestMachine.SparePage + 1))[1] = Svc;
        // (a run each that ends in a call of the kernel's: the next is a stretch)
        a.Pc = At + 24; Assert.Equal(CpuExit.Syscall, a.Run(out _));
        b.Pc = At + 24; Assert.Equal(CpuExit.Syscall, b.Run(out _));
        for (uint n = 1; n < 100; n++)
        {
            // The other CPU runs the page's code on its engine
            b.Pc = At + 28; b.X(1) = 0x60_0000;
            Assert.Equal(CpuExit.Syscall, b.Run(out _));
            Assert.Equal(n - 1, b.X(2));
            // This one stores on its engine, and its stretch ends there; the rest, the IC IVAU, is the machine's
            a.Pc = At; a.X(0) = 0xD2800002 | n << 5; a.X(1) = 0x60_0000; // MOVZ X2, #n
            long stretches = a.Engine.StretchCounts.Run;
            Assert.Equal(CpuExit.Stop, a.Run(out _, budget: 1));
            Assert.Equal(At + 4, a.Pc);
            Assert.Equal(stretches + 1, a.Engine.StretchCounts.Run);
            Assert.Equal(CpuExit.Syscall, a.Run(out _));
            Assert.Equal(stretches + 1, a.Engine.StretchCounts.Run);
        }
        b.Pc = At + 28;
        Assert.Equal(CpuExit.Syscall, b.Run(out _));
        Assert.Equal(99UL, b.X(2));
    }

    [Fact]
    public void OnWindowsOnArmStretchesIncludeSeveralCpusUnlessLimited()
    {
        Assert.SkipUnless(Arm64Machine.IsHost, "Windows on Arm only");
        bool enabled = CpuEngine.StretchMost > 0 &&
            (!int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_STRETCH_CPUS"), out int limit) || limit >= 2);
        var peers = new CpuEnginePeers();
        using var a = NewMachine(Options(efficiency: true, peers: peers), Svc, Svc);
        using var b = new TestMachine(a, Options(efficiency: true, peers: peers)) { Budget = a.Budget };
        foreach (TestMachine m in new[] { a, b })
        {
            Assert.Equal(enabled, m.Engine.Stretching);
            m.Pc = At;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(enabled ? 1 : 2, m.Engine.MachineEntries);
        }
    }

    [Fact]
    public void WithSeveralCpusTheMachinesCacheTypeIsTheEngines()
    {
        // A guest that reads CTR_EL0 in the machine is to make the IC IVAU that the other engines see, as on the
        // engine's code. Read into a scratch register, a high register and XZR, preserving everything else.
        var peers = new CpuEnginePeers();
        var (a, b) = TwoStretchingCpus(peers, 0xD53B0020, 0xD53B003E, 0xD53B003F, Svc);
        using var _a = a;
        using var _b = b;
        Assert.SkipUnless(a.Engine.Stretching, "stretches are macOS's and Windows on Arm's, and RULIDOT_CPU_HVF_STRETCH=0 or RULIDOT_CPU_WHP_STRETCH=0 has none");
        Assert.SkipUnless(Arm64Machine.IsHost, "on macOS the machine's CTR_EL0 is the host's, which says no DIC");
        for (int i = 1; i < 31; i++) a.X(i) = (ulong)i;
        Assert.Equal(CpuExit.Syscall, a.Run(out _));
        Assert.Equal(1, a.Engine.MachineEntries);
        Assert.Equal(0x8444C004UL, a.X(0));
        Assert.Equal(a.X(0), a.X(30));
        for (int i = 1; i < 30; i++) Assert.Equal((ulong)i, a.X(i));
        Assert.Equal(TestMachine.StackTop, a.X(31));
    }

    [Fact]
    public void ACacheFlushLoopStaysInTheMachineAndABadCleanStillFaults()
    {
        Assert.SkipUnless(Arm64Machine.IsHost && CpuEngine.StretchMost > 0, "Windows on Arm with stretches");
        // DC CVAU,X1; DSB ISH; IC IVAU,X1; DSB ISH; ISB; SUBS X3,X3,#1; B.NE .-24; SVC
        // Data is readable in the kernel's tables but has never been accessed through the machine's.
        var (a, b) = TwoStretchingCpus(new(), 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, 0xF1000463, 0x54FFFF41, Svc);
        using var _a = a;
        using var _b = b;
        a.X(1) = Data;
        a.X(3) = 256;
        Assert.Equal(CpuExit.Syscall, a.Run(out _));
        Assert.Equal(0UL, a.X(3));
        Assert.Equal(At + 32, a.Pc);
        if (a.Engine.CacheInShim) Assert.Equal(1, a.Engine.MachineEntries);
        b.Pc = At;
        b.X(1) = 0x7000_0000;
        Assert.Equal(CpuExit.Fault, b.Run(out _));
        Assert.Equal((At, b.X(1), false, false), (b.Pc, b.Engine.FaultAddress, b.Engine.FaultWrite, b.Engine.FaultExec));
    }

    [Fact]
    public void CacheNotificationsCoverBothPagesAndTheirAliasesWhenSingleStepping()
    {
        Assert.SkipUnless(Arm64Machine.IsHost && CpuEngine.StretchMost > 0, "Windows on Arm with stretches");
        // IC IVAU,X1; IC IVAU,X2; DSB ISH; ISB; SVC. B steps through other mappings of both pages.
        var (a, b) = TwoStretchingCpus(new(), 0xD50B7521, 0xD50B7522, 0xD5033B9F, 0xD5033FDF, Svc);
        using var _a = a;
        using var _b = b;
        const ulong alias = 0x60_0000;
        for (int i = 0; i < 2; i++)
        {
            int page = TestMachine.SparePage + 1 + i;
            a.X(i + 1) = Data + (ulong)i * 4096;
            a.Map(a.X(i + 1), page, execute: true);
            a.Map(alias + (ulong)i * 4096, page, execute: true);
            *(uint*)a.Page(page) = 0xD2800020; // MOV X0,#1
        }
        StepBoth(1);
        *(uint*)a.At(a.X(1)) = *(uint*)a.At(a.X(2)) = 0xD2800040; // MOV X0,#2
        Assert.Equal(CpuExit.Syscall, a.Run(out _));
        StepBoth(2);
        Assert.Equal(0, b.Engine.MachineEntries);

        void StepBoth(ulong expected)
        {
            for (int i = 0; i < 2; i++)
            {
                b.Pc = alias + (ulong)i * 4096;
                b.X(0) = 0;
                Assert.Equal(CpuExit.Stop, b.Run(out _, budget: 1));
                Assert.Equal(expected, b.X(0));
            }
        }
    }

    [Fact]
    public void AnIcIvauInTheMachineReachesAnotherCpuInsideALinkedLoop()
    {
        Assert.SkipUnless(Arm64Machine.IsHost, "Windows on Arm only");
        // A announces the change in the machine. B runs STR X0,[X1]; B .-4 on the engine until the branch becomes SVC.
        long was = CpuEngine.StretchMost;
        TestMachine a, b;
        try
        {
            CpuEngine.StretchMost = 10_000_000_000;
            (a, b) = TwoStretchingCpus(new(), 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xF9000020, 0x17FFFFFF);
        }
        finally { CpuEngine.StretchMost = was; }
        using var _a = a;
        using var _b = b;
        b.Pc = At + 12;
        Assert.Equal(CpuExit.Syscall, b.Run(out _));
        b.X(0) = 1;
        b.X(1) = Data;
        uint* interrupt = (uint*)b.At(Data + 64);
        b.Engine.InterruptWord = interrupt;
        CpuExit exit = default;
        var other = new Thread(() => exit = b.Run(out _));
        other.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref *(ulong*)a.At(Data)) != 0, TimeSpan.FromSeconds(5)));
            a.X(1) = At + 20;
            Volatile.Write(ref *(uint*)a.At(At + 20), Svc);
            Assert.Equal(CpuExit.Syscall, a.Run(out _));
            Assert.True(other.Join(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            Volatile.Write(ref *interrupt, 1);
            other.Join();
        }
        Assert.Equal(CpuExit.Syscall, exit);
        Assert.Equal(At + 24, b.Pc);
        Assert.Equal(1, b.Engine.MachineEntries);
        Assert.True(b.Engine.Statistics.Invalidated > 0);
    }

    // ---- lanes: in the efficiency mode a thread's own processor ----

    [Fact]
    public void AThreadsOwnProcessorRunsItsRuns()
    {
        Assert.SkipUnless(AppleHypervisor.IsHost && AppleProcessor.LanesOn, "lanes are macOS's, and RULIDOT_CPU_HVF_LANES=0 has none");
        using var m = EfficiencyMachine(0, 0x91000400, Svc, 0x17FFFFFE); // ADD X0, X0, #1; SVC; B .-8
        AppleProcessor apple = m.Engine.Apple!;
        Assert.True(apple.Laned);
        for (int i = 0; i < 1000; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(1000UL, m.X(0));
        Assert.Equal(apple.Entries, apple.LaneRuns);
        Assert.Equal(0, apple.EngineSleeps);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public void AThreadWithNoProcessorOfItsOwnHandsItsRunsOverBetweenALanesRuns(int handovers)
    {
        Assert.SkipUnless(AppleHypervisor.IsHost && AppleProcessor.LanesOn, "lanes are macOS's, and RULIDOT_CPU_HVF_LANES=0 has none");
        // As a thread that the process had no processor left for: its runs and a lane's by turns, on one box
        using var m = EfficiencyMachine(0, 0x91000400, Svc, 0x17FFFFFE); // ADD X0, X0, #1; SVC; B .-8
        AppleProcessor apple = m.Engine.Apple!;
        const int Turns = 500;
        using var go = new SemaphoreSlim(0);
        using var done = new SemaphoreSlim(0);
        Exception? failed = null;
        var other = new Thread(() =>
        {
            AppleProcessor.NoLaneHere = true;
            for (int i = 0; i < Turns; i++)
            {
                go.Wait();
                try
                {
                    for (int j = 0; j < handovers; j++)
                        Assert.Equal(CpuExit.Syscall, m.Run(out _));
                }
                catch (Exception e)
                {
                    failed ??= e;
                }
                done.Release();
            }
        });
        other.Start();
        for (int i = 0; i < Turns; i++)
        {
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            go.Release();
            done.Wait();
        }
        other.Join();
        Assert.Null(failed);
        Assert.Equal((1UL + (ulong)handovers) * Turns, m.X(0));
        Assert.InRange(apple.LaneRuns, Turns, apple.Entries - Turns * handovers);
    }

    [Fact]
    public void ThreadsGiveTheirProcessorsBackAsTheyEnd()
    {
        Assert.SkipUnless(AppleHypervisor.IsHost && AppleProcessor.LanesOn, "lanes are macOS's, and RULIDOT_CPU_HVF_LANES=0 has none");
        // More threads than the process has processors, one after another: each makes its own, and destroys it as it ends
        using var m = EfficiencyMachine(0, 0x91000400, Svc, 0x17FFFFFE); // ADD X0, X0, #1; SVC; B .-8
        AppleProcessor apple = m.Engine.Apple!;
        long made = AppleHypervisor.LanesMade;
        const int Threads = 100;
        for (int i = 0; i < Threads; i++)
        {
            Exception? failed = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Assert.Equal(CpuExit.Syscall, m.Run(out _));
                }
                catch (Exception e)
                {
                    failed = e;
                }
            });
            thread.Start();
            thread.Join();
            Assert.Null(failed);
        }
        Assert.Equal((ulong)Threads, m.X(0));
        Assert.Equal(Threads, AppleHypervisor.LanesMade - made);
        Assert.Equal(0, apple.LaneRefusals);
    }

    [Fact]
    public void AProcessorMoreThanAProcessHasIsRefusedAndTheEngineRunsAsEver()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows gives a process's memory to one virtual machine at a time (AnotherMachineOfAProcessIsRefused)");
        // (macOS gives a process 64)
        List<TestMachine> all = [];
        try
        {
            var peers = new CpuEnginePeers();
            all.Add(NewMachine(Options(peers: peers), Nop, Svc));
            // (as many as the process has left: the threads that ran the guest's code by lanes before have theirs still)
            while (true)
            {
                Assert.InRange(all.Count, 1, 64);
                try
                {
                    all.Add(NewMachine(Options(), Nop, Svc));
                }
                catch (InvalidOperationException e)
                {
                    Assert.Contains("64", e.Message);
                    break;
                }
            }
            Assert.Contains("64", Assert.Throws<InvalidOperationException>(() => new TestMachine(Options())).Message);
            // A machine of the efficiency mode has none either: its CPU's processor is made as the machine is
            Assert.Contains("64", Assert.Throws<InvalidOperationException>(() => new TestMachine(Options(efficiency: true))).Message);
            // Where it is not required, the engine makes its own code
            using (var other = new TestMachine(new CpuEngineOptions { Hypervisor = true }))
            {
                Assert.False(other.Engine.RunsUnchanged);
                Assert.Contains("64", other.Engine.HypervisorReport);
            }
            // But not for one more CPU of a machine whose other CPU has one
            Assert.Contains("another CPU", Assert.Throws<InvalidOperationException>(() => new TestMachine(all[0], new CpuEngineOptions { Hypervisor = true, Peers = peers })).Message);
            // And a machine whose first CPU has none has none
            var none = new CpuEnginePeers();
            using var first = new TestMachine(new CpuEngineOptions { Hypervisor = true, Peers = none });
            Assert.False(first.Engine.RunsUnchanged);
            all[^1].Dispose();
            all.RemoveAt(all.Count - 1);
            using var second = new TestMachine(first, new CpuEngineOptions { Hypervisor = true, Peers = none });
            Assert.False(second.Engine.RunsUnchanged);
            foreach (TestMachine m in all) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        }
        finally
        {
            foreach (TestMachine m in all) m.Dispose();
        }
        using var again = NewMachine(Options(), Nop, Svc);
        Assert.Equal(CpuExit.Syscall, again.Run(out _));
    }

    [Fact]
    public void AnotherMachineOfAProcessIsRefusedAndTheEngineRunsAsEver()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows gives a process's memory to one virtual machine at a time");
        using (var first = NewMachine(Options(), Nop, Svc))
        {
            Assert.Throws<InvalidOperationException>(() => new TestMachine(Options()));
            using (var other = new TestMachine(new CpuEngineOptions { Hypervisor = true }))
            {
                Assert.False(other.Engine.RunsUnchanged);
                Assert.Contains("no virtual machine", other.Engine.HypervisorReport);
            }
            // And a machine whose first CPU has none has none
            var none = new CpuEnginePeers();
            using var one = new TestMachine(new CpuEngineOptions { Hypervisor = true, Peers = none, HypervisorProcessors = 2 });
            using var two = new TestMachine(one, new CpuEngineOptions { Hypervisor = true, Peers = none, HypervisorProcessors = 2 });
            Assert.False(one.Engine.RunsUnchanged);
            Assert.False(two.Engine.RunsUnchanged);
            Assert.Equal(CpuExit.Syscall, first.Run(out _));
        }
        // (the first is gone: the next has it)
        using var again = NewMachine(Options(), Nop, Svc);
        Assert.Equal(CpuExit.Syscall, again.Run(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoCpusAddToOneWordWithoutLosingAny(bool efficiency)
    {
        var peers = new CpuEnginePeers();
        // LDXR X0, [X1]; ADD X0, X0, #1; STXR W2, X0, [X1]; CBNZ W2, .-12; LDADD X4, X5, [X6]; SUBS X3, X3, #1; B.NE .-24; SVC
        using var a = NewMachine(Options(efficiency, peers: peers), 0xC85F7C20, 0x91000400, 0xC8027C20, 0x35FFFFA2, 0xF82400C5, 0xF1000463, 0x54FFFF41, Svc);
        using var b = new TestMachine(a, Options(efficiency, peers: peers));
        const int Turns = 300_000;
        void Go(TestMachine m)
        {
            m.Pc = At; m.X(1) = Data; m.X(3) = Turns; m.X(4) = 3; m.X(6) = Data + 256;
            CpuExit exit;
            do exit = m.Run(out _, budget: 200_000); while (exit == CpuExit.Stop);
            Assert.Equal(CpuExit.Syscall, exit);
        }
        Exception? failed = null;
        var other = new Thread(() => { try { Go(b); } catch (Exception e) { failed = e; } });
        other.Start();
        Go(a);
        other.Join();
        Assert.Null(failed);
        Assert.Equal(2UL * Turns, *(ulong*)a.At(Data));
        Assert.Equal(6UL * Turns, *(ulong*)a.At(Data + 256));
    }
}
