namespace Rulidot.GuestCpu.Test;

/// <summary>
/// Generated code in a virtual machine of the host's hypervisor (<see cref="CpuEngineOptions.Hypervisor"/>: the
/// Windows Hypervisor Platform, KVM), by exits (<see cref="CpuEngineOptions.HypervisorEfficiency"/>) and by the mailbox (the latency mode):
/// the golden tests' random tests and the test programs against the engine outside a machine, and several CPUs of
/// one machine. Where the process has no hypervisor to use (no /dev/kvm, the platform off) they are skipped.
/// </summary>
public unsafe class HypervisorTests
{
    private const ulong Code = TestMachine.CodeAt, Data = TestMachine.DataAt;

    private static void SkipUnlessSupported()
        => Assert.SkipWhen(CpuEngine.HypervisorUnsupported is not null, $"generated code cannot run in a virtual machine here: {CpuEngine.HypervisorUnsupported}");

    private static CpuEngineOptions InVm(bool spin, CpuEnginePeers? peers = null, int processors = 1, bool complete = false)
        => new() { Hypervisor = true, HypervisorEfficiency = !spin, Peers = peers, HypervisorProcessors = processors, Complete = complete };

    /// <summary>The engine has its machine, or the test says why not.</summary>
    private static void AssertInVm(CpuEngine e) => Assert.True(e.InVm, e.HypervisorReport ?? "no virtual machine, and no reason");

    /// <summary>
    /// The golden tests' random tests (GoldenTests: the engine outside a machine against Unicorn), one by one, in a
    /// machine and outside one, from the same registers and data, each to its end: the same way back, after as many
    /// instructions, with the same registers and data. (Not the golden digests themselves: outside a machine a block
    /// ends at an access in two pages, which runs alone, and the digests have where; in a machine none does.)
    /// RULIDOT_TEST_VM_TESTS: so many tests of each (where the machine is slow, as nested in an emulator).
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    // A CPU among several: its atomic instructions are other code (locked)
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public void EachRandomTestInAMachineComputesWhatItComputesOutsideOne(bool vectors, bool shared, bool spin)
    {
        SkipUnlessSupported();
        long count = long.TryParse(Environment.GetEnvironmentVariable("RULIDOT_TEST_VM_TESTS"), out long few) && few > 0 ? few : 100_000;
        using var outside = new FuzzCases(1001, vectorsOnly: vectors, backend: CpuBackend.Native);
        using var inside = new FuzzCases(1001, vectorsOnly: vectors, backend: CpuBackend.Native) { Hypervisor = true, HypervisorSpin = spin };
        long done = 0, unknown = 0;
        while (done < count)
        {
            using CpuEngine a = outside.NewEngine(lazyFlags: false, shared: shared), b = inside.NewEngine(lazyFlags: false, shared: shared);
            AssertInVm(b);
            var round = outside.NewRound(a, count - done);
            Assert.Equal(round, inside.NewRound(b, count - done));
            foreach (var (pc, n) in round)
            {
                var expected = outside.Run(a, pc, whole: n);
                var actual = inside.Run(b, pc, whole: n);
                string what = Differs(outside, inside, expected, actual);
                if (what != "" && expected == actual && expected?.Exit == CpuExit.HandBack && TakeUnknown(outside, inside))
                {
                    what = Differs(outside, inside, expected, actual);
                    unknown++;
                }
                string words = string.Join(' ', Enumerable.Range(0, n).Select(i => (*(uint*)(outside.Memory + pc + (ulong)i * 4)).ToString("x8")));
                Assert.True(what == "", $"test {done} at {pc:x} ({words}): in the machine it {what}");
                done++;
            }
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{done:N0} tests, {unknown:N0} of them ended at an access whose first part the machine had made");
    }

    private static string Differs(FuzzCases outside, FuzzCases inside, (CpuExit, int)? expected, (CpuExit, int)? actual)
        => expected != actual ? $"came back {actual} for {expected}"
            : new ReadOnlySpan<byte>(outside.Regs, FuzzCases.RegsSize).CommonPrefixLength(new ReadOnlySpan<byte>(inside.Regs, FuzzCases.RegsSize)) is var at and < FuzzCases.RegsSize
                ? $"left other registers (at byte {at} of the register file: {*(ulong*)(inside.Regs + (at & ~7)):x} for {*(ulong*)(outside.Regs + (at & ~7)):x})"
            : !new ReadOnlySpan<byte>(outside.Memory + FuzzCases.DataBase, (int)FuzzCases.DataSize).SequenceEqual(new ReadOnlySpan<byte>(inside.Memory + FuzzCases.DataBase, (int)FuzzCases.DataSize))
                ? "left other data" : "";

    /// <summary>
    /// A test that ended at a load or store of a pair or of a structure that did not run (handed back): where its
    /// bytes lie in two pages and the second faults, the machine has made the first part (a register loaded, the
    /// first half stored), one x64 access after another, where the engine outside a machine makes none of it before
    /// it knows both pages. AArch64 leaves the registers that such an instruction loads, and the memory that it
    /// stores to, UNKNOWN after its fault (and the kernel runs it again, whole). Those registers, and the data near
    /// its base, are taken from outside the machine; everything else must be the same (the base register too, which
    /// a fault leaves as it was). False: not such an instruction.
    /// </summary>
    private static bool TakeUnknown(FuzzCases outside, FuzzCases inside)
    {
        ulong* o = (ulong*)outside.Regs, i = (ulong*)inside.Regs;
        ulong pc = o[32];
        if (i[32] != pc || pc < FuzzCases.CodeBase || pc >= FuzzCases.CodeBase + FuzzCases.CodeSize) return false;
        uint w = *(uint*)(outside.Memory + pc);
        bool pair = (w >> 27 & 7) == 5, structure = (w & 0xBF00_0000) is 0x0C00_0000 or 0x0D00_0000;
        if (!pair && !structure) return false;
        bool load = (w >> 22 & 1) != 0, vector = structure || (w >> 26 & 1) != 0;
        int t = (int)(w & 31), t2 = pair ? (int)(w >> 10 & 31) : -1;
        if (load && !vector)
        {
            foreach (int r in (ReadOnlySpan<int>)[t, t2]) if (r != 31) i[r] = o[r];
        }
        else if (load)
        {
            // (a pair's two registers; a structure's up to four, from Vt on)
            foreach (int r in pair ? (ReadOnlySpan<int>)[t, t2] : [t, (t + 1) & 31, (t + 2) & 31, (t + 3) & 31])
                Buffer.MemoryCopy(outside.Regs + FuzzCases.OffV + 16 * r, inside.Regs + FuzzCases.OffV + 16 * r, 16, 16);
        }
        else
        {
            // (a pair's offset is at most 1,008 bytes from its base, a structure's address its base)
            ulong at = o[(int)(w >> 5 & 31)], low = Math.Max(at > 1024 ? at - 1024 : 0, FuzzCases.DataBase), high = Math.Min(at + 1088, FuzzCases.DataBase + FuzzCases.DataSize);
            if (low < high) Buffer.MemoryCopy(outside.Memory + low, inside.Memory + low, high - low, high - low);
        }
        return true;
    }

    public static TheoryData<int, bool, bool> ProgramsBothWays()
    {
        var data = new TheoryData<int, bool, bool>();
        foreach (int program in (int[])[Programs.Sum, Programs.Fib, Programs.Flags, Programs.Exclusive, Programs.Atomics, Programs.Float,
            Programs.FloatNaN, Programs.Vectors, Programs.SelfModifying, Programs.Load, Programs.Barriers, Programs.Across, Programs.Sizes,
            Programs.Between, Programs.Status, Programs.Convert, Programs.InTurn, Programs.Sha512, Programs.Poly, Programs.Floats,
            Programs.Kept, Programs.Deep, Programs.Others, Programs.CallFar])
        {
            data.Add(program, false, false);
            data.Add(program, true, false);
            data.Add(program, false, true);
            data.Add(program, true, true);
        }
        return data;
    }

    /// <summary>
    /// Each test program, from the same registers, in a machine and outside one: they come back the same way, after
    /// as many instructions, with the same registers and memory. (Their pointers in every register: what they
    /// load, they find, what they store goes to the data page.) Complete: the engine runs every instruction
    /// itself, as the kernel has it (<see cref="CpuEngineOptions.Complete"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsBothWays))]
    public void AProgramInAMachineComputesWhatItComputesOutsideOne(int program, bool spin, bool complete)
    {
        SkipUnlessSupported();
        using var outside = new TestMachine(new CpuEngineOptions { Complete = complete });
        using var inside = new TestMachine(InVm(spin, complete: complete));
        AssertInVm(inside.Engine);
        foreach (TestMachine m in (TestMachine[])[outside, inside])
        {
            for (int i = 0; i < 31; i++) m.X(i) = Data + 8 * (ulong)i;
            for (int i = 0; i < 32; i++) m.V(i) = 0x3FF0_0000_0000_0000UL + (ulong)i;
            m.Pc = Code + (ulong)program;
        }
        CpuExit exitOutside = outside.Run(out long usedOutside, budget: 200_000), exitInside = inside.Run(out long usedInside, budget: 200_000);
        if (!complete) { exitOutside = NotRun(exitOutside); exitInside = NotRun(exitInside); }
        Assert.True((exitOutside, usedOutside, outside.Pc) == (exitInside, usedInside, inside.Pc),
            $"in the machine {exitInside} after {usedInside} instructions at {inside.Pc:x} (fault at {inside.Engine.FaultAddress:x}), outside {exitOutside} after {usedOutside} at {outside.Pc:x}");
        Assert.Equal(outside.Nzcv, inside.Nzcv);
        Assert.Equal(new ReadOnlySpan<byte>(outside.Regs, 800), new ReadOnlySpan<byte>(inside.Regs, 800));
        for (int page = 0; page < TestMachine.Pages; page++)
            Assert.True(new ReadOnlySpan<byte>(outside.Page(page), 4096).SequenceEqual(new ReadOnlySpan<byte>(inside.Page(page), 4096)), $"page {page} differs");
    }

    /// <summary>
    /// A fault and a hand back are the same to a test, as to FuzzCases: the instruction at pc has not run. (An access
    /// in two pages is handed back outside a machine, to the caller's interpreter, before anything is looked up; in
    /// a machine its fault comes first, and the engine's interpreter says what it is: with
    /// <see cref="CpuEngineOptions.Complete"/>, as the kernel has it, the interpreter says so both ways.)
    /// </summary>
    private static CpuExit NotRun(CpuExit exit) => exit == CpuExit.Fault ? CpuExit.HandBack : exit;

    /// <summary>Two CPUs of one machine, a virtual processor each, at once.</summary>
    private static (TestMachine A, TestMachine B) NewMachines(bool spin)
    {
        SkipUnlessSupported();
        var peers = new CpuEnginePeers();
        var a = new TestMachine(InVm(spin, peers, processors: 2));
        var b = new TestMachine(a, InVm(spin, peers, processors: 2));
        AssertInVm(a.Engine); AssertInVm(b.Engine);
        return (a, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoCpusOfAMachineCountingTogetherLoseNothing(bool spin)
    {
        var (a, b) = NewMachines(spin);
        using var _ = a; using var __ = b;
        const int Times = 100_000;
        new Span<ulong>(a.At(Data), 4).Clear();

        CpuExit Count(TestMachine cpu, int bit)
        {
            cpu.X(0) = Times; cpu.X(2) = Data; cpu.X(12) = 1UL << bit; cpu.X(13) = 0;
            cpu.Pc = Code + Programs.Counting;
            return cpu.Run(out long _, budget: 100L * Times);
        }

        CpuExit exitA = default, exitB = default;
        var second = new Thread(() => exitB = Count(b, 1));
        second.Start();
        exitA = Count(a, 0);
        second.Join();

        Assert.Equal(CpuExit.Unsupported, exitA);
        Assert.Equal(CpuExit.Unsupported, exitB);
        ulong* data = (ulong*)a.At(Data);
        Assert.Equal(2UL * Times, data[0]); // LDADD
        Assert.Equal(2UL * Times, data[1]); // LDXR and STXR
        Assert.Equal(2UL * Times, data[2]); // CAS
        Assert.Equal(3UL, data[3]);         // LDSET
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeAnnouncedOnOneCpuReachesAnotherThatRunsItInTheMachine(bool spin)
    {
        var (a, b) = NewMachines(spin);
        using var _ = a; using var __ = b;
        a.Map(Code, TestMachine.CodePage, write: true, execute: true);

        CpuExit exitB = default;
        var started = new ManualResetEventSlim();
        var second = new Thread(() =>
        {
            b.X(10) = Code + Programs.GiveOne;
            b.Pc = Code + Programs.Watch;
            started.Set();
            exitB = b.Run(out long _, budget: 20_000_000_000);
        });
        second.Start();
        started.Wait();
        Thread.Sleep(50);

        a.X(4) = *(uint*)a.At(Code + Programs.Two); a.X(5) = Code + Programs.GiveOne;
        a.RunToEnd(Programs.Announce);
        second.Join();

        Assert.Equal(CpuExit.Unsupported, exitB);
        Assert.Equal(2UL, b.X(0));
        Assert.True(b.X(1) > 1, "the function was not called before it changed");
    }

    /// <summary>
    /// A CPU's engine goes, and another comes to the machine: its virtual processor is a new one or (KVM, which
    /// destroys none before the machine) the one that was left, and it computes as the first did.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEngineThatComesAfterAnotherInTheMachineRuns(bool spin)
    {
        var (a, b) = NewMachines(spin);
        using var _ = a;
        b.X(1) = 10;
        b.RunToEnd(Programs.Sum);
        ulong sum = b.X(0);
        CpuEnginePeers peers = b.Engine.Opt.Peers!;
        b.Dispose();
        for (int round = 0; round < 3; round++)
        {
            using var c = new TestMachine(a, InVm(spin, peers, processors: 2));
            AssertInVm(c.Engine);
            c.X(1) = 10;
            c.RunToEnd(Programs.Sum);
            Assert.Equal(sum, c.X(0));
        }
        a.X(1) = 10;
        a.RunToEnd(Programs.Sum);
        Assert.Equal(sum, a.X(0));
    }

    /// <summary>
    /// Two threads take turns with one engine, as the kernel's tasks do with a CPU, while a page of data is mapped
    /// elsewhere and back: each reads what is mapped now. (With exits, KVM before Linux 6.13: a virtual processor
    /// for each thread, KvmHypervisor.PerThread, whose TLB knows the page as it was when it last ran.)
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreadsThatTakeTurnsWithAnEngineReadWhatIsMappedNow(bool spin)
    {
        SkipUnlessSupported();
        using var m = new TestMachine(InVm(spin));
        AssertInVm(m.Engine);
        *(ulong*)m.Page(TestMachine.DataPage) = 0xA;
        *(ulong*)m.Page(TestMachine.SparePage) = 0xB;

        // (the second thread runs what it is given, while the test's waits)
        using var turns = new System.Collections.Concurrent.BlockingCollection<Action>();
        using var done = new AutoResetEvent(false);
        Exception? failed = null;
        var second = new Thread(() =>
        {
            foreach (Action turn in turns.GetConsumingEnumerable())
            {
                try { turn(); } catch (Exception e) { failed = e; }
                done.Set();
            }
        });
        second.Start();

        ulong Load(bool onSecond)
        {
            ulong read = 0;
            void Turn()
            {
                m.X(1) = Data;
                m.RunToEnd(Programs.Load);
                read = m.X(2);
            }
            if (!onSecond) Turn();
            else
            {
                turns.Add(Turn);
                done.WaitOne();
                if (failed is not null) throw new Exception("on the second thread", failed);
            }
            return read;
        }

        void MapData(int page)
        {
            m.Map(Data, page, write: true);
            m.Engine.FlushRange(Data, Data + 4096);
        }

        try
        {
            for (int round = 0; round < 3; round++)
            {
                Assert.Equal(0xAUL, Load(onSecond: false));
                MapData(TestMachine.SparePage);
                Assert.Equal(0xBUL, Load(onSecond: true));
                Assert.Equal(0xBUL, Load(onSecond: false));
                MapData(TestMachine.DataPage);
                Assert.Equal(0xAUL, Load(onSecond: false));
                Assert.Equal(0xAUL, Load(onSecond: true));
            }
        }
        finally
        {
            turns.CompleteAdding();
            second.Join();
        }
    }

    /// <summary>
    /// The same virtual addresses, different pages. Two of them compete for one software TLB entry:
    /// both should still be in the machine after a switch. The kernel need not report changes while away.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningToAnAddressSpaceKeepsItsOwnPagesAndLinks(bool spin)
    {
        SkipUnlessSupported();
        using var m = new TestMachine(InVm(spin));
        AssertInVm(m.Engine);
        const ulong other = Data + (1UL << 28);
        for (int i = 0; i < 4; i++) *(ulong*)m.Page(TestMachine.SparePage + i) = (ulong)(100 + i);
        void Switch(int space, int page)
        {
            m.Map(Data, TestMachine.SparePage + page, write: true);
            m.Map(other, TestMachine.SparePage + page + 1, write: true);
            m.Engine.SwitchSpace((ulong)space);
        }

        void Check(int page)
        {
            m.X(1) = Data;
            m.RunToEnd(Programs.Load);
            Assert.Equal((ulong)(100 + page), m.X(2));
            m.X(1) = other;
            m.RunToEnd(Programs.Load);
            Assert.Equal((ulong)(101 + page), m.X(2));
            m.RunToEnd(Programs.CallFar);
            Assert.Equal(1011UL, m.X(0));
        }

        Switch(1, 0);
        Check(0);
        m.RunToEnd(Programs.CallFar); // take the linked call once, to link its return path too
        Switch(2, 2);
        Check(2);
        var before = m.Engine.Statistics;
        for (int i = 0; i < 8; i++)
        {
            Switch(1, 0);
            Check(0);
            Switch(2, 2);
            Check(2);
        }
        Assert.Equal(before.TlbFills, m.Engine.Statistics.TlbFills);
        Assert.Equal(before.LinkExits, m.Engine.Statistics.LinkExits);
        Switch(1, 1);
        Check(1);
        m.Engine.SwitchSpace(2);
        m.Unmap(Data);
        m.Engine.SwitchSpace(1);
        m.X(1) = Data;
        m.Pc = Code + Programs.Load;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal(Data, m.Engine.FaultAddress);
    }

    /// <summary>Machines one after another in a process, each with its own memory: nothing of one is left for the next.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MachinesOneAfterAnother(bool spin)
    {
        SkipUnlessSupported();
        for (int round = 0; round < 4; round++)
        {
            using var m = new TestMachine(InVm(spin));
            AssertInVm(m.Engine);
            m.X(0) = 20;
            m.RunToEnd(Programs.Fib);
            using var outside = new TestMachine();
            outside.X(0) = 20;
            outside.RunToEnd(Programs.Fib);
            Assert.Equal(outside.X(0), m.X(0));
        }
    }
}
