using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// Stretches between the kernel's calls where the virtual machine runs the engine's own x64 code
/// (CpuEngine.HypervisorStretches.cs: Windows, the efficiency mode): the engine has code for the host beside the
/// machine's, and what one of them does the other sees. (<see cref="UnchangedTests"/> has them for macOS and Windows on
/// Arm.) Skipped where the process has no such machine to use.
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class HypervisorStretchTests
{
    private const ulong At = 0x50_0000, Data = TestMachine.DataAt, Written = 0x60_0000, KernelsCall = 0x70_0000;
    private const uint Svc = 0xD4000001, Self = 0x14000000;

    private static CpuEngineOptions Options(CpuEnginePeers? peers = null, int cache = 1 << 30) => new()
    {
        Hypervisor = true, HypervisorEfficiency = true, Complete = true, SvcExits = true, CodeCacheBytes = cache, NativeHot = 0,
        Peers = peers, HypervisorProcessors = peers is null ? 1 : 2,
    };

    private static T Stretching<T>(long most, Func<T> make)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "stretches beside generated code in a virtual machine are Windows' on x64");
        Assert.SkipWhen(CpuEngine.HypervisorUnsupported is not null, $"generated code cannot run in a virtual machine here: {CpuEngine.HypervisorUnsupported}");
        (long wasMost, int wasCpus) = (CpuEngine.StretchMost, CpuEngine.StretchCpusMost);
        (CpuEngine.StretchMost, CpuEngine.StretchCpusMost) = (most, int.MaxValue);
        try { return make(); }
        finally { (CpuEngine.StretchMost, CpuEngine.StretchCpusMost) = (wasMost, wasCpus); }
    }

    /// <summary>A machine whose stretches are of so many instructions at most, with the words at <see cref="At"/>.</summary>
    private static TestMachine NewMachine(long most, params uint[] words) => NewMachine(most, Options(), words);

    private static TestMachine NewMachine(long most, CpuEngineOptions options, params uint[] words)
    {
        TestMachine m = Stretching(most, () => new TestMachine(options));
        Assert.True(m.Engine.InVm, m.Engine.HypervisorReport ?? "no virtual machine, and no reason");
        Assert.Equal(most > 0, m.Engine.Stretching);
        words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        return m;
    }

    /// <summary>A slice that ends, which no call of the kernel's does: what runs next, runs in the machine.</summary>
    private static void EndSlice(TestMachine m, ulong self)
    {
        m.Pc = self;
        Assert.Equal(CpuExit.Stop, m.Run(out long used, budget: 100));
        Assert.Equal(100, used);
    }

    [Fact]
    public void WhatComesAfterASystemCallRunsOutsideTheMachine()
    {
        using var m = NewMachine(4096, 0x91000400, Svc, 0x17FFFFFE); // ADD X0, X0, #1; SVC; B .-8
        // (the first run is the machine's: no call of the kernel's came before it)
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        long entries = m.Engine.MachineEntries;
        Assert.True(entries > 0);
        for (int i = 1; i < 1000; i++)
        {
            Assert.Equal(CpuExit.Syscall, m.Run(out long used));
            Assert.Equal(3, used);
        }
        Assert.Equal(1000UL, m.X(0));
        Assert.Equal(999, m.Engine.StretchCounts.Run);
        Assert.Equal(0, m.Engine.StretchCounts.Long);
        Assert.Equal(entries, m.Engine.MachineEntries);
    }

    [Fact]
    public void WithNoInstructionsForAStretchEveryRunIsTheMachines()
    {
        using var m = NewMachine(0, 0x91000400, Svc, 0x17FFFFFE);
        for (int i = 0; i < 100; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(100UL, m.X(0));
        Assert.Equal(0, m.Engine.StretchCounts.Run);
        Assert.True(m.Engine.MachineEntries >= 100);
    }

    [Fact]
    public void AStretchLongerThanItsMostGoesOnInTheMachine()
    {
        // MOV X3, X4; SUBS X3, X3, #1; B.NE .-4; ADD X0, X0, #1; SVC; B .-20
        using var m = NewMachine(1000, 0xAA0403E3, 0xF1000463, 0x54FFFFE1, 0x91000400, Svc, 0x17FFFFFB);
        m.X(4) = 100;
        for (int i = 0; i < 100; i++) Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal(0, m.Engine.StretchCounts.Long);
        m.X(4) = 10_000;
        for (int i = 0; i < 100; i++)
        {
            long before = m.Engine.MachineEntries;
            Assert.Equal(CpuExit.Syscall, m.Run(out long used));
            Assert.Equal(20_004, used);
            Assert.True(m.Engine.MachineEntries > before);
        }
        Assert.Equal(200UL, m.X(0));
        Assert.Equal(0UL, m.X(3));
        // (each that is tried is long, and after each the next ones go to the machine straight, more of them each time)
        Assert.InRange(m.Engine.StretchCounts.Long, 2, 20);
    }

    /// <summary>Jumps to where none has gone yet each leave the machine: after some in a row the guest goes on outside it.</summary>
    [Fact]
    public void WhatLeavesTheMachineTooOftenGoesOnOutsideIt()
    {
        // 200 times ADR X1, .+12; ADD X0, X0, #1; BR X1, and SVC; B .
        const int Jumps = 200;
        var words = new uint[Jumps * 3 + 2];
        for (int i = 0; i < Jumps; i++) { words[i * 3] = 0x10000061; words[i * 3 + 1] = 0x91000400; words[i * 3 + 2] = 0xD61F0020; }
        (words[^2], words[^1]) = (Svc, Self);
        const ulong End = At + (Jumps * 3 + 1) * 4;
        long[] Entries(long most)
        {
            using var m = NewMachine(most, words);
            var entries = new long[100];
            for (int round = 0; round < entries.Length; round++)
            {
                EndSlice(m, End); // (what comes next begins in the machine)
                long before = m.Engine.MachineEntries;
                m.Pc = At;
                Assert.Equal(CpuExit.Syscall, m.Run(out long used));
                Assert.Equal(Jumps * 3 + 1, used);
                Assert.Equal((ulong)(round + 1) * Jumps, m.X(0));
                entries[round] = m.Engine.MachineEntries - before;
            }
            return entries;
        }
        Assert.InRange(Entries(most: 0)[0], Jumps, long.MaxValue);
        long[] stretching = Entries(most: 65536);
        Assert.InRange(stretching[0], 1, 10);
        // (each round gets three jumps further in the machine, until it has them all)
        Assert.Equal(1, stretching[^1]);
    }

    /// <summary>A read of the counter leaves the machine: a program that makes many goes on outside it.</summary>
    [Fact]
    public void ReadsOfTheCounterGoOnOutsideTheMachine()
    {
        // MRS X2, CNTVCT_EL0; SUBS X0, X0, #1; B.NE .-8; SVC; B .
        long Entries(long most)
        {
            using var m = NewMachine(most, 0xD53BE042, 0xF1000400, 0x54FFFFC1, Svc, Self);
            EndSlice(m, At + 16);
            long before = m.Engine.MachineEntries;
            m.Pc = At; m.X(0) = 1000;
            Assert.Equal(CpuExit.Syscall, m.Run(out long used));
            Assert.Equal((3001, 0UL), (used, m.X(0)));
            return m.Engine.MachineEntries - before;
        }
        Assert.InRange(Entries(most: 0), 1000, long.MaxValue);
        Assert.InRange(Entries(most: 65536), 1, 10);
    }

    [Fact]
    public void CodeThatTheMachineWroteIsNewOutsideItToo()
    {
        // At: STR W0, [X1]; DC CVAU, X1; DSB ISH; IC IVAU, X1; DSB ISH; ISB; SVC (in the machine);
        // At + 28: BR X1, to code that it wrote and an SVC (outside it); At + 32: B .
        using var m = NewMachine(4096, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        m.Map(Written, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        for (uint n = 1; n < 100; n++)
        {
            EndSlice(m, At + 32);
            long stretches = m.Engine.StretchCounts.Run;
            m.Pc = At; m.X(0) = 0xD2800002 | n << 5; m.X(1) = Written; // MOVZ X2, #n
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            // (the store is the machine's; the IC IVAU leaves it, and what follows is outside it where it was left soon in so
            // many rounds in a row: ReadsOfTheCounterGoOnOutsideTheMachine)
            Assert.InRange(m.Engine.StretchCounts.Run, stretches, stretches + 1);
            stretches = m.Engine.StretchCounts.Run;
            long entries = m.Engine.MachineEntries;
            m.Pc = At + 28;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal((stretches + 1, entries), (m.Engine.StretchCounts.Run, m.Engine.MachineEntries));
            Assert.Equal(n, m.X(2));
        }
    }

    [Fact]
    public void CodeThatAStretchWroteIsNewInTheMachineToo()
    {
        // (the same: the store outside the machine, after a call, and the code in it, after a slice that ended)
        using var m = NewMachine(4096, 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        m.Map(Written, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)m.Page(TestMachine.SparePage + 1))[1] = Svc;
        m.Pc = At + 24;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        for (uint n = 1; n < 100; n++)
        {
            long stretches = m.Engine.StretchCounts.Run;
            m.Pc = At; m.X(0) = 0xD2800002 | n << 5; m.X(1) = Written;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(stretches + 1, m.Engine.StretchCounts.Run);
            // (the slice that ends is a stretch too, the call's before it)
            EndSlice(m, At + 32);
            long entries = m.Engine.MachineEntries;
            m.Pc = At + 28;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            // (and one more where the machine was left soon in so many rounds in a row: WhatLeavesTheMachineTooOftenGoesOnOutsideIt)
            Assert.InRange(m.Engine.StretchCounts.Run, stretches + 2, stretches + 3);
            Assert.True(m.Engine.MachineEntries > entries);
            Assert.Equal(n, m.X(2));
        }
    }

    [Fact]
    public void CodeThatTheKernelWroteIsNewOnBothSides()
    {
        using var m = NewMachine(4096, Self);
        m.Map(Written, TestMachine.SparePage + 1, execute: true);
        uint* code = (uint*)m.Page(TestMachine.SparePage + 1);
        code[1] = Svc;
        for (uint n = 1; n < 50; n++)
        {
            code[0] = 0xD2800002 | n << 5; // MOVZ X2, #n
            if (n % 2 == 0) m.Engine.ContentsChanged((byte*)code); else m.Engine.FlushRange(Written, Written + 4096);
            for (int round = 0; round < 2; round++)
            {
                m.X(2) = 0;
                m.Pc = Written;
                Assert.Equal(CpuExit.Syscall, m.Run(out _));
                Assert.Equal(n, m.X(2)); // (in the machine, and then outside it)
                if (round == 0) continue;
                EndSlice(m, At);
            }
        }
        Assert.True(m.Engine.StretchCounts.Run >= 49);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatAnotherCpuAnnouncedIsNewOnBothSides(bool writtenInTheMachine)
    {
        var peers = new CpuEnginePeers();
        using TestMachine a = NewMachine(4096, Options(peers), 0xB9000020, 0xD50B7B21, 0xD5033B9F, 0xD50B7521, 0xD5033B9F, 0xD5033FDF, Svc, 0xD61F0020, Self);
        using TestMachine b = Stretching(4096, () => new TestMachine(a, Options(peers)));
        Assert.True(b.Engine.InVm && b.Engine.Stretching);
        a.Map(Written, TestMachine.SparePage + 1, write: true, execute: true);
        ((uint*)a.Page(TestMachine.SparePage + 1))[1] = Svc;
        for (uint n = 1; n < 100; n++)
        {
            if (writtenInTheMachine) EndSlice(a, At + 32);
            a.Pc = At; a.X(0) = 0xD2800002 | n << 5; a.X(1) = Written;
            Assert.Equal(CpuExit.Syscall, a.Run(out _));
            // The other CPU: in its machine, and then outside it
            EndSlice(b, At + 32);
            for (int round = 0; round < 2; round++)
            {
                b.Pc = At + 28; b.X(1) = Written; b.X(2) = 0;
                Assert.Equal(CpuExit.Syscall, b.Run(out _));
                Assert.Equal(n, b.X(2));
            }
        }
    }

    [Fact]
    public void AFaultIsTheSameOnBothSidesAndTheAccessIsMadeOnceThePageIsThere()
    {
        const ulong Away = 0x7100_0000;
        // LDR X0, [X1]; STR X0, [X1, #8]; SVC; B .
        using var m = NewMachine(4096, 0xF9400020, 0xF9000420, Svc, Self);
        ulong* page = (ulong*)m.Page(TestMachine.SparePage + 1);
        for (int round = 0; round < 6; round++)
        {
            bool outside = round % 2 != 0;
            if (outside) { m.Pc = At + 8; Assert.Equal(CpuExit.Syscall, m.Run(out _)); } else EndSlice(m, At + 12);
            m.Unmap(Away); m.Engine.FlushRange(Away, Away + 4096);
            page[0] = 99 + (ulong)round; page[1] = 0;
            m.X(1) = Away; m.X(0) = 0;
            m.Pc = At;
            Assert.Equal(CpuExit.Fault, m.Run(out _));
            Assert.Equal((At, Away, false, false), (m.Pc, m.Engine.FaultAddress, m.Engine.FaultWrite, m.Engine.FaultExec));
            m.Map(Away, TestMachine.SparePage + 1);
            Assert.Equal(CpuExit.Fault, m.Run(out _));
            Assert.Equal((At + 4, Away + 8, true, false), (m.Pc, m.Engine.FaultAddress, m.Engine.FaultWrite, m.Engine.FaultExec));
            m.Map(Away, TestMachine.SparePage + 1, write: true); m.Engine.FlushRange(Away, Away + 4096);
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal((99 + (ulong)round, 99 + (ulong)round), (m.X(0), page[1]));
        }
    }

    /// <summary>What a stretch found by an address with a tag, the machine has at the address without one when it runs next.</summary>
    [Fact]
    public void WhatAStretchFoundByATaggedAddressIsInTheMachineToo()
    {
        const ulong Tag = 0xB4UL << 56;
        // LDR X0, [X1]; ADD X0, X0, #1; STR X0, [X1]; SVC; B .
        using var m = NewMachine(4096, 0xF9400020, 0x91000400, 0xF9000020, Svc, Self);
        ulong* page = (ulong*)m.Page(TestMachine.SparePage + 1);
        m.Map(Written, TestMachine.SparePage + 1, write: true);
        for (ulong round = 0; round < 40; round++)
        {
            m.Pc = At + 12;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            m.Engine.SwitchSpace(round % 2 + 1); // (the machine's page tables are behind the TLB from here on)
            long stretches = m.Engine.StretchCounts.Run;
            m.Pc = At; m.X(1) = Written | Tag;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal((stretches + 1, round * 3 + 1), (m.Engine.StretchCounts.Run, page[0]));
            for (ulong n = 0; n < 2; n++)
            {
                EndSlice(m, At + 16);
                long entries = m.Engine.MachineEntries;
                m.Pc = At; m.X(1) = Written | (n == 0 ? Tag : 0);
                Assert.Equal(CpuExit.Syscall, m.Run(out _));
                Assert.True(m.Engine.MachineEntries > entries);
                Assert.Equal(round * 3 + 2 + n, page[0]);
            }
        }
    }

    [Fact]
    public void CallsThatNeverReturnGoAsDeepInTheMachineAsItsStackIs()
    {
        // SUBS X0, X0, #1; B.EQ .+8; BL .-8; SVC: each call is one of the host's where it has returns that nothing checks
        // (outside the machine as far down as the thread's stack goes, and in it as far as the machine's)
        using var m = NewMachine(1000, 0xF1000400, 0x54000040, 0x97FFFFFE, Svc);
        for (int round = 0; round < 4; round++)
        {
            m.Pc = At + 12;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            m.Engine.SwitchSpace((ulong)round);
            m.Pc = At; m.X(0) = 200_000;
            Assert.Equal(CpuExit.Syscall, m.Run(out long used));
            Assert.Equal(600_000, used);
            Assert.Equal(At + 12, m.X(30));
        }
        Assert.Equal(4, m.Engine.StretchCounts.Long);
    }

    [Fact]
    public void AddressSpacesThatTakeTurnsEachRunTheirOwnCodeAndData()
    {
        // LDR X3, [X1]; ADD X3, X3, #n; STR X3, [X1]; SUBS X4, X4, #1; B.NE .-4; SVC; the same addresses, other pages
        using var m = NewMachine(100, Svc);
        for (int space = 0; space < 2; space++)
            new uint[] { 0xF9400023, 0x91000463 + ((uint)space << 10), 0xF9000023, 0xF1000484, 0x54FFFFE1, Svc }
                .CopyTo(new Span<uint>(m.Page(TestMachine.SparePage + 1 + space), 6));
        ulong Count(int space) => *(ulong*)m.Page(TestMachine.SparePage + 3 + space);
        for (int round = 1; round <= 300; round++)
            for (int space = 0; space < 2; space++)
            {
                m.Map(Written, TestMachine.SparePage + 1 + space, execute: true);
                m.Map(Written + 0x1000, TestMachine.SparePage + 3 + space, write: true);
                m.Engine.SwitchSpace((ulong)space + 1);
                // (short, and every tenth time long: on in the machine)
                for (int part = 0; part < 2; part++)
                {
                    m.Pc = Written; m.X(1) = Written + 0x1000; m.X(4) = part == 1 && round % 10 == 0 ? 200UL : 3;
                    Assert.Equal(CpuExit.Syscall, m.Run(out _));
                }
                Assert.Equal((ulong)round * 2 * (ulong)(space + 1), Count(space));
            }
        Assert.True(m.Engine.StretchCounts.Run > 300, $"{m.Engine.StretchCounts}");
        Assert.True(m.Engine.StretchCounts.Long > 10, $"{m.Engine.StretchCounts}");
    }

    /// <summary>The machine's page tables are left behind while the guest runs outside it, and are the guest's again when it is entered.</summary>
    [Fact]
    public void WhatChangedWhileTheMachineDidNotRunIsAsTheGuestHasItWhenItDoes()
    {
        // LDR X3, [X1]; ADD X3, X3, #1; STR X3, [X1]; SVC; B .
        using var m = NewMachine(4096, 0xF9400023, 0x91000463, 0xF9000023, Svc, Self);
        const int First = TestMachine.SparePage + 1, Pages = 4;
        var expected = new ulong[Pages];
        int at = 0;
        m.Map(Written, First, write: true);
        void Count(bool outside)
        {
            long entries = m.Engine.MachineEntries;
            m.Pc = At; m.X(1) = Written;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(outside, m.Engine.MachineEntries == entries);
            expected[at]++;
            for (int page = 0; page < Pages; page++) Assert.Equal(expected[page], *(ulong*)m.Page(First + page));
        }
        void Remap(int by, Action told)
        {
            m.Map(Written, First + (at = (at + by) % Pages), write: true);
            told();
        }
        EndSlice(m, At + 16);
        for (int round = 0; round < 64; round++)
        {
            // (the slice before has ended: in the machine, whose page tables have the page then)
            Count(outside: false);
            // (each way of the kernel's to say that it is another page)
            Remap(1, (round & 3) switch
            {
                0 => () => m.Engine.SwitchSpace((ulong)round),
                1 => m.Engine.FlushAll,
                2 => () => m.Engine.FlushRange(Written, Written + 4096),
                _ => () => m.Engine.FlushRange(Written, Written + (4096UL << 11)),
            });
            // (used outside the machine since, or not; and another page once more after that)
            if ((round & 4) != 0) Count(outside: true);
            if ((round & 8) != 0) Remap(2, () => m.Engine.FlushRange(Written, Written + 4096));
            if ((round & 16) != 0) Count(outside: true);
            EndSlice(m, At + 16);
        }
    }

    public static TheoryData<int, int> ProgramsAndCaches()
    {
        var data = new TheoryData<int, int>();
        foreach (TheoryDataRow<int, bool, bool> row in HypervisorTests.ProgramsBothWays())
            if (row.Data is (int program, false, true)) { data.Add(program, 1 << 30); data.Add(program, 1 << 20); }
        return data;
    }

    /// <summary>
    /// Each test program in slices of a few instructions to some hundreds, each begun by a stretch of 37 at most and gone
    /// on with in the machine, against an engine without a machine: the same registers, flags and pc after every slice,
    /// and the same memory at the end. (Before each slice a call of the kernel's, or there is no stretch, and mostly an
    /// address space not seen before, or there is none after a few long ones.)
    /// </summary>
    [Theory]
    [MemberData(nameof(ProgramsAndCaches))]
    public void AProgramThatGoesFromAStretchIntoTheMachineComputesWhatItComputesOutsideOne(int program, int cache)
    {
        using TestMachine inside = NewMachine(37, Options(cache: cache), Svc);
        using var outside = new TestMachine(new CpuEngineOptions { Complete = true, SvcExits = true, NativeHot = 0 });
        foreach (TestMachine m in (TestMachine[])[outside, inside])
        {
            for (int i = 0; i < 31; i++) m.X(i) = Data + 8 * (ulong)i;
            for (int i = 0; i < 32; i++) m.V(i) = 0x3FF0_0000_0000_0000UL + (ulong)i;
            m.Pc = TestMachine.CodeAt + (ulong)program;
        }
        var random = new Random(program);
        // (the call's code where no program's is)
        inside.Map(KernelsCall, TestMachine.SparePage, execute: true);
        CpuExit exit = CpuExit.Stop;
        for (int slice = 0; slice < 1500 && exit == CpuExit.Stop; slice++)
        {
            ulong pc = inside.Pc;
            inside.Pc = KernelsCall;
            Assert.Equal(CpuExit.Syscall, inside.Run(out _));
            inside.Pc = pc;
            if (slice % 5 != 0) inside.Engine.SwitchSpace((ulong)slice / 3);
            // (the code of both goes, as when the cache is full)
            if (slice % 97 == 0) inside.Engine.ForgetCode();
            long budget = random.Next(1, slice % 3 == 0 ? 40 : 400);
            exit = outside.Run(out long usedOutside, budget);
            CpuExit exitInside = inside.Run(out long usedInside, budget);
            Assert.True((exit, usedOutside, outside.Pc, outside.Nzcv) == (exitInside, usedInside, inside.Pc, inside.Nzcv),
                $"slice {slice} of {budget} from {pc:x}: {exitInside} after {usedInside} instructions at {inside.Pc:x}, NZCV {inside.Nzcv:x}; outside {exit} after {usedOutside} at {outside.Pc:x}, NZCV {outside.Nzcv:x}");
            Assert.Equal(new ReadOnlySpan<byte>(outside.Regs, 800), new ReadOnlySpan<byte>(inside.Regs, 800));
        }
        for (int page = 0; page < TestMachine.SparePage; page++)
            Assert.True(new ReadOnlySpan<byte>(outside.Page(page), 4096).SequenceEqual(new ReadOnlySpan<byte>(inside.Page(page), 4096)), $"page {page} differs");
        Assert.True(inside.Engine.StretchCounts.Run > 0);
    }
}
