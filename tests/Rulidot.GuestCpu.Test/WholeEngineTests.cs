namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The engine alone (<see cref="CpuEngineOptions.Complete"/>): every instruction its own, behind its blocks by its
/// interpreter, and what an instruction raises said by the engine itself, with nothing that asks for another
/// interpreter. Whatever its blocks are made as.
/// </summary>
public unsafe class WholeEngineTests
{
    // (None: no blocks at all, the interpreter alone)
    public static TheoryData<CpuBackend> Backends => [CpuBackend.Native, CpuBackend.Il, CpuBackend.None];

    private const ulong At = 0x50_0000;
    private const uint Udf = 0, Nop = 0xD503201F;

    /// <summary>A machine with the words at <see cref="At"/>, and its pc there.</summary>
    private static TestMachine NewMachine(CpuBackend backend, params uint[] words) => NewMachine(backend, false, words);

    private static TestMachine NewMachine(CpuBackend backend, bool everyFlag, params uint[] words) => NewMachine(backend, everyFlag, true, words);

    // (sha: false for x64 code as on a host without the SHA extension)
    private static TestMachine NewMachine(CpuBackend backend, bool everyFlag, bool sha, params uint[] words)
    {
        if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        else if (backend == CpuBackend.Native) Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, where the host lets the process run it");
        var m = new TestMachine(new CpuEngineOptions { Backend = backend, Complete = true, SvcExits = true, AlwaysSaveFlags = everyFlag, HostSha = sha && new CpuEngineOptions().HostSha });
        words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        return m;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AWordThatIsNoInstructionIsSaidWhereItIs(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD2800020, Udf); // MOVZ X0, #1; an undefined word
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.Equal(Udf, m.Engine.ExitWord);
        Assert.Equal(1UL, m.X(0));
    }

    [Theory]
    [InlineData(0xD4000002u)] // HVC
    [InlineData(0xD4000003u)] // SMC
    [InlineData(0xD4400000u)] // HLT
    [InlineData(0xD5381000u)] // MRS X0, SCTLR_EL1
    [InlineData(0xD50342DFu)] // MSR DAIFSet, #2
    [InlineData(0xD508871Fu)] // TLBI VMALLE1
    [InlineData(0xD69F03E0u)] // ERET
    [InlineData(0x1EE02820u)] // FADD of halves
    [InlineData(0x38BFC020u ^ 0x04000000u)] // an atomic of vectors
    public void WhatEl0MayNotRunIsIllegal(uint word)
    {
        foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
        {
            if (backend == CpuBackend.Il ? !CpuEngine.IlSupported : backend == CpuBackend.Native && !CpuEngine.IsSupported) continue;
            using var m = NewMachine(backend, Nop, word);
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(1, used);
            Assert.Equal(At + 4, m.Pc);
            Assert.Equal(word, m.Engine.ExitWord);
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ABreakpointIsSaidWithItsWord(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, Nop, 0xD4200060); // BRK #3
        Assert.Equal(CpuExit.Breakpoint, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(At + 8, m.Pc);
        Assert.Equal(0xD4200060u, m.Engine.ExitWord);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ASystemCallRetiresAndIsSaid(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD2800BA8, 0xD4000001, Udf); // MOVZ X8, #93; SVC #0
        Assert.Equal(CpuExit.Syscall, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(At + 8, m.Pc);
        Assert.Equal(93UL, m.X(8));
    }

    [Theory]
    [InlineData(0xC85F7C20u, false)] // LDXR X0, [X1]
    [InlineData(0xC8DFFC20u, false)] // LDAR X0, [X1]
    [InlineData(0xC89FFC20u, true)]  // STLR X0, [X1]
    [InlineData(0xF8220020u, true)]  // LDADD X2, X0, [X1]
    [InlineData(0xC8A07C22u, true)]  // CAS X0, X2, [X1]
    public void AnExclusiveOrAtomicAccessThatIsNotAlignedIsSaidWithItsAddress(uint word, bool stores)
    {
        foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
        {
            if (backend == CpuBackend.Il ? !CpuEngine.IlSupported : backend == CpuBackend.Native && !CpuEngine.IsSupported) continue;
            using var m = NewMachine(backend, Nop, word);
            m.X(1) = TestMachine.DataAt + 3;
            *(ulong*)m.At(TestMachine.DataAt) = 0x1122334455667788;
            m.X(0) = 5; m.X(2) = 7;
            Assert.Equal(CpuExit.Misaligned, m.Run(out long used));
            Assert.Equal(1, used);
            Assert.Equal(At + 4, m.Pc);
            Assert.Equal(TestMachine.DataAt + 3, m.Engine.FaultAddress);
            // (nothing of it has happened)
            Assert.Equal(5UL, m.X(0));
            Assert.Equal(0x1122334455667788UL, *(ulong*)m.At(TestMachine.DataAt));
            _ = stores;
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AJumpToAPcThatIsNotAlignedIsSaidThere(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD61F0020); // BR X1
        m.X(1) = At + 0x102;
        Assert.Equal(CpuExit.Misaligned, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 0x102, m.Pc);
        Assert.Equal(At + 0x102, m.Engine.FaultAddress);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AJumpIntoAPageThatIsNoCodeIsAFaultOfTheCode(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, 0xD61F0020); // BR X1
        m.X(1) = TestMachine.DataAt + 0x40;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(TestMachine.DataAt + 0x40, m.Pc);
        Assert.True(m.Engine.FaultExec);
        Assert.Equal(TestMachine.DataAt + 0x40, m.Engine.FaultAddress);
    }

    /// <summary>
    /// Code that has its block already, in a page that is not mapped when the engine looks for the block and is when
    /// it asks why there is none: another CPU of the process has had the page's fault meanwhile.
    /// </summary>
    [Theory]
    [InlineData(CpuBackend.Native)]
    [InlineData(CpuBackend.Il)]
    public void ABlockWhosePageAnotherCpuMapsMeanwhileRuns(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0x91000400, Udf); // ADD X0, X0, #1
        Assert.Equal(CpuExit.Illegal, m.Run(out long _));
        Assert.Equal(1UL, m.X(0));
        m.Engine.FlushAll();
        m.Pc = At;
        m.MappedAfter = 1;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(0, m.MappedAfter);
        Assert.Equal(1, used);
        Assert.Equal(2UL, m.X(0));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnAccessToAPageThatIsNotThereIsAFaultOfTheData(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, 0xF9400020, Udf); // LDR X0, [X1]
        m.X(1) = 0x7000_0000;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.False(m.Engine.FaultExec);
        Assert.False(m.Engine.FaultWrite);
        Assert.Equal(0x7000_0000UL, m.Engine.FaultAddress);
        // And a store into a page the guest may only read: the code's own
        m.Pc = At + 0x10;
        *(uint*)m.At(At + 0x10) = 0xF9000020; // STR X0, [X1]
        m.X(1) = At + 0x800;
        Assert.Equal(CpuExit.Fault, m.Run(out used));
        Assert.Equal(0, used);
        Assert.True(m.Engine.FaultWrite);
        Assert.False(m.Engine.FaultExec);
        Assert.Equal(At + 0x800, m.Engine.FaultAddress);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AStoreInTwoPagesOfWhichOneIsNotThereChangesNeither(CpuBackend backend)
    {
        // STP X2, X3, [X1]: its first register in the last bytes of the data's page, its second where nothing is
        using var m = NewMachine(backend, Nop, 0xA9000C22, Udf);
        m.X(1) = TestMachine.DataAt + 0xFFC;
        m.X(2) = 0x0102030405060708; m.X(3) = 0x1112131415161718;
        *(uint*)m.At(TestMachine.DataAt + 0xFFC) = 0xAABBCCDD;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.True(m.Engine.FaultWrite);
        // (some byte of the page that is not there)
        Assert.Equal((TestMachine.DataAt + 0x1000) >> 12, m.Engine.FaultAddress >> 12);
        Assert.Equal(0xAABBCCDDu, *(uint*)m.At(TestMachine.DataAt + 0xFFC));
        // With the page there, the same store is made, half here and half there
        m.Map(TestMachine.DataAt + 0x1000, TestMachine.SparePage + 1, write: true);
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(1, used);
        Assert.Equal(0x05060708u, *(uint*)m.At(TestMachine.DataAt + 0xFFC));
        Assert.Equal(0x01020304u, *(uint*)m.At(TestMachine.DataAt + 0x1000));
        Assert.Equal(0x1112131415161718UL, *(ulong*)m.At(TestMachine.DataAt + 0x1004));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ASliceEndsWhereItsBudgetDoes(CpuBackend backend)
    {
        using var m = NewMachine(backend);
        const int N = 1000, Slice = 37;
        m.X(1) = N;
        m.Pc = TestMachine.CodeAt + Programs.Sum;
        long total = 0;
        CpuExit exit;
        while ((exit = m.Run(out long used, Slice)) == CpuExit.Stop)
        {
            // (to the instruction: no block is left half run, and none is waited for)
            Assert.Equal(Slice, used);
            total += used;
        }
        Assert.Equal(CpuExit.Illegal, exit);
        Assert.Equal((ulong)(N * (N + 1) / 2), m.X(0));
        Assert.Equal((1 + 3 * N) / Slice * Slice, total);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnInterruptThatWaitsStopsTheEngineBeforeItRuns(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, Nop, Udf);
        uint pending = 1;
        m.Engine.InterruptWord = &pending;
        Assert.Equal(CpuExit.Stop, m.Run(out long used));
        Assert.Equal(0, used);
        Assert.Equal(At, m.Pc);
        pending = 0;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(2, used);
        m.Engine.InterruptWord = null;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void FloatingPointThatTheHostDoesOtherwiseIsTheEnginesOwn(CpuBackend backend)
    {
        // FADD D0, D1, D2 of the two infinities: the default NaN, and an invalid operation; FDIV D3, D4, D5 by zero;
        // FCVTZS W6, D7 of a number that does not fit; FADD D8, D9, D10 with FPCR rounding upwards
        using var m = NewMachine(backend, 0x1E622820, 0x1E651883, 0x1E7800E6, 0xD51B4400 | 11, 0x1E6A2928, Udf);
        m.D(1) = double.PositiveInfinity; m.D(2) = double.NegativeInfinity;
        m.D(4) = 3; m.D(5) = 0;
        m.D(7) = 1e20;
        m.X(11) = 1 << 22;
        m.D(9) = 1; m.D(10) = double.Epsilon;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(5, used);
        Assert.Equal(0x7FF8000000000000UL, m.V(0));
        Assert.Equal(double.PositiveInfinity, m.D(3));
        Assert.Equal(0x7FFFFFFFUL, m.X(6));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(1) + 1, m.V(8));
        // IOC (twice), DZC, IXC
        Assert.Equal(0x13u, m.Fpsr & 0x9F);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheCpuSaysOfItselfWhatKwemusDoes(CpuBackend backend)
    {
        // MRS X0, MIDR_EL1; X1, ID_AA64ISAR0_EL1; X2, CNTFRQ_EL0; X3, CNTVCT_EL0; X4, TPIDRRO_EL0; X5, ID_AA64PFR0_EL1
        using var m = NewMachine(backend, 0xD5380000, 0xD5380601, 0xD53BE002, 0xD53BE043, 0xD53BD064, 0xD5380405, Udf);
        m.X(4) = 99;
        m.Engine.CounterBase = 1000;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(6, used);
        Assert.Equal(0xF0000UL, m.X(0));
        Assert.Equal(0x100212120UL, m.X(1));
        Assert.Equal(1_000_000_000UL, m.X(2));
        Assert.Equal(1003UL, m.X(3)); // (the instructions that had retired before it)
        Assert.Equal(0UL, m.X(4));
        Assert.Equal(0x11UL, m.X(5));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheCounterIsTheClockThatTheEngineIsGiven(CpuBackend backend)
    {
        // CMP X9, X9 (Z and C); MRS X3, CNTVCT_EL0; B.NE to the UDF, which is not taken if NZCV is kept; MOVZ X0, #7;
        // MRS X4, CNTVCT_EL0; MRS XZR, CNTVCT_EL0; MRS X5, CNTFRQ_EL0; UDF
        using var m = NewMachine(backend, 0xEB09013F, 0xD53BE043, 0x540000A1, 0xD28000E0, 0xD53BE044, 0xD53BE05F, 0xD53BE005, Udf);
        // A clock that reads a day and some when the stopwatch was started an hour ago
        const long day = 86_400_000_000_000;
        var clock = new GuestClock(System.Diagnostics.Stopwatch.GetTimestamp() - 3600 * System.Diagnostics.Stopwatch.Frequency, day);
        m.Engine.Clock = clock;
        m.Engine.CounterBase = 1000;
        for (int round = 0; round < 3; round++)
        {
            m.Pc = At;
            m.X(3) = m.X(4) = 0;
            long before = clock.Now;
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            long after = clock.Now;
            Assert.Equal(7, used);
            Assert.Equal(At + 28, m.Pc);
            Assert.Equal(7UL, m.X(0));
            // Nanoseconds of the clock, in the order they were read in; a gigahertz
            Assert.InRange((long)m.X(3), before, after);
            Assert.InRange((long)m.X(4), (long)m.X(3), after);
            Assert.InRange(before, day + 3_600_000_000_000, day + 3_700_000_000_000);
            Assert.Equal(1_000_000_000UL, m.X(5));
        }
        // And without the clock again: the instructions that had retired before each read, in code that was made with it
        m.Engine.Clock = null;
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal((1001UL, 1004UL), (m.X(3), m.X(4)));
    }

    [Fact]
    public void AClockIsTwoNumbersOfTheStopwatch()
    {
        Assert.Equal(new GuestClock(123456789012, -5), GuestClock.Parse("123456789012,-5"));
        Assert.Equal(new GuestClock(-1, 0), GuestClock.Parse("-1,0"));
        foreach (string not in (string[])["", "1", "1,", ",1", "1,2,3", "a,b", "1.5,2", " 1,2"]) Assert.Null(GuestClock.Parse(not));
        // Ticks as nanoseconds, rounded down, whatever the frequency (a nanosecond on Linux and macOS, 100 ns on
        // Windows, and others): the exact quotient, which is what the kernel's host computes for the kernel's clock
        foreach (long frequency in (long[])[1_000_000_000, 10_000_000, 24_000_000, 3_579_545])
        {
            foreach (long ticks in (long[])[0, 1, frequency - 1, frequency, frequency + 1, 12_345_678_901, frequency * 86_400 * 365 * 50 + 7])
                Assert.Equal((long)((Int128)ticks * 1_000_000_000 / frequency), GuestClock.Nanoseconds(ticks, frequency));
        }
        Assert.Equal(GuestClock.Nanoseconds(12_345_678_901, System.Diagnostics.Stopwatch.Frequency), GuestClock.Nanoseconds(12_345_678_901));
    }

    // An instruction of each optional part of the instruction set (the contract's KW_ISA bits), and one of the
    // same class that is of no part: left out, the first is no instruction and the second runs as before
    public static TheoryData<CpuBackend, ulong, uint, uint> OptionalParts
    {
        get
        {
            var data = new TheoryData<CpuBackend, ulong, uint, uint>();
            (ulong Part, uint Word, uint Beside)[] parts =
            [
                (CpuEngine.IsaAes, 0x4E284820, 0x4E205820),    // AESE V0.16B, V1.16B; CNT V0.16B, V1.16B
                (CpuEngine.IsaPmull, 0x0EE2E020, 0x0E22E020),  // PMULL V0.1Q, V1.1D, V2.1D; PMULL V0.8H, V1.8B, V2.8B
                (CpuEngine.IsaSha1, 0x5E280820, 0x5EE0B820),   // SHA1H S0, S1; ABS D0, D1 (of the scalars)
                (CpuEngine.IsaSha2, 0x5E024020, 0x5EE0B820),   // SHA256H Q0, Q1, V2.4S
                (CpuEngine.IsaCrc32, 0x1AC24020, 0x1AC20820),  // CRC32B W0, W1, W2; UDIV W0, W1, W2
                (CpuEngine.IsaLse, 0xF8220020, 0xF8BFC020),    // LDADD X2, X0, [X1]; LDAPR X0, [X1]
                (CpuEngine.IsaSha512, 0xCE628020, 0x4E205820), // SHA512H Q0, Q1, V2.2D
                (CpuEngine.IsaSha3, 0xCE020C20, 0x4E205820),   // EOR3 V0.16B, V1.16B, V2.16B, V3.16B
            ];
            foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
                foreach (var (part, word, beside) in parts)
                    data.Add(backend, part, word, beside);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OptionalParts))]
    public void AnOptionalPartThatIsLeftOutIsNoInstruction(CpuBackend backend, ulong part, uint word, uint beside)
    {
        // The instruction, then MRS X9, ID_AA64ISAR0_EL1, then the one beside it
        using var m = NewMachine(backend, Nop, beside, 0xD5380609, word, Udf);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true);
        m.X(1) = 0x60_0000;
        // With every part: all three run, and the CPU says it has them all
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(4, used);
        Assert.Equal(At + 16, m.Pc);
        Assert.Equal(0x100212120UL, m.X(9));

        // Without the part (and without SHA-512 where SHA-256 goes): the word is none, where it stands
        ulong left = CpuEngine.IsaAll & ~part;
        ulong now = m.Engine.SetIsa(left);
        Assert.Equal(part == CpuEngine.IsaSha2 ? left & ~CpuEngine.IsaSha512 : left, now);
        Assert.Equal(now, m.Engine.Isa);
        m.Pc = At;
        m.X(1) = 0x60_0000;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(3, used);
        Assert.Equal(At + 12, m.Pc);
        Assert.Equal(word, m.Engine.ExitWord);
        // (and the CPU says so of itself: the part's field of ID_AA64ISAR0_EL1 is lower or nothing)
        Assert.True(m.X(9) < 0x100212120UL, $"ID_AA64ISAR0_EL1 is {m.X(9):x}");

        // With it again: as at first
        Assert.Equal(CpuEngine.IsaAll, m.Engine.SetIsa(CpuEngine.IsaAll));
        m.Pc = At;
        m.X(1) = 0x60_0000;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(4, used);
        Assert.Equal(0x100212120UL, m.X(9));
    }

    // SHA256H and SHA256H2 on the same words, as code has them (OpenSSL's copy of abcd before SHA256H, clang's
    // SHA256H into the copy, SHA256H2 first, efgh copied too, wk copied and its register written), which blocks made as
    // CIL and x64 code without the host's SHA extension compute as one, and words that only look so (the copy undone,
    // the new abcd read, another wk, the two apart, a load between, a copy of another register), which they compute
    // one by one
    public static TheoryData<string, uint[], int> Sha256Pairs => new()
    {
        { "OpenSSL's", [0x4EA01C02, 0x5E104020, 0x5E105041], 1 },             // MOV V2, V0; SHA256H Q0, Q1, V16; SHA256H2 Q1, Q2, V16
        { "clang's", [0x4EBE1FC9, 0x5E282BBC, 0x5E1F4349, 0x5E1F53DA], 1 },   // MOV V9, V30; SHA256SU0 V28, V29; SHA256H Q9, Q26, V31; SHA256H2 Q26, Q30, V31
        { "SHA256H2 first", [0x4EA41C85, 0x5E065064, 0x5E0640A3], 1 },        // MOV V5, V4; SHA256H2 Q4, Q3, V6; SHA256H Q3, Q5, V6
        { "efgh copied too", [0x4EB81F1A, 0x4EB71EFE, 0x5E1D431E, 0x5E1D52FA], 1 }, // MOV V26, V24; MOV V30, V23; SHA256H Q30, Q24, V29; SHA256H2 Q26, Q23, V29
        { "wk copied, its register written", [0x4EA11C30, 0x4EA01C02, 0x5E014020, 0x5E105041], 1 }, // MOV V16, V1; MOV V2, V0; SHA256H Q0, Q1, V1; SHA256H2 Q1, Q2, V16
        { "the halves the same", [0x4EA01C01, 0x5E104000, 0x5E105021], 1 },   // MOV V1, V0; SHA256H Q0, Q0, V16; SHA256H2 Q1, Q1, V16
        { "the copy undone", [0x4EA01C02, 0x4EA38442, 0x5E104020, 0x5E105041], 0 }, // ... ADD V2.4S, V2.4S, V3.4S between
        { "the new abcd read", [0x5E104020, 0x5E105001], 0 },                 // SHA256H Q0, Q1, V16; SHA256H2 Q1, Q0, V16
        { "another wk", [0x4EA01C02, 0x5E104020, 0x5E115041], 0 },            // ... SHA256H2 Q1, Q2, V17
        { "the two apart", [0x4EA01C02, 0x5E104020, 0x4EA584A5, 0x5E105041], 0 }, // ... ADD V5.4S between them
        { "a load between", [0x4EA01C02, 0x3DC00027, 0x5E104020, 0x5E105041], 0 }, // ... LDR Q7, [X1] after the copy
        { "a copy of efgh", [0x4EA11C22, 0x5E104020, 0x5E105041], 0 },        // MOV V2, V1; ...
    };

    [Theory]
    [MemberData(nameof(Sha256Pairs))]
    public void PairsOfSha256hAndSha256h2AreMadeAsOneWhereTheWordsShowIt(string name, uint[] words, int pairs)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        var (expected, _) = RunOnRandomRegisters(CpuBackend.None, name.Length * 7919, words);
        var (registers, made) = RunOnRandomRegisters(CpuBackend.Il, name.Length * 7919, words);
        Assert.True(expected.AsSpan().SequenceEqual(registers), $"{name}: blocks made as CIL leave other registers than the interpreter");
        Assert.Equal(pairs, made);
    }

    [Theory]
    [MemberData(nameof(Sha256Pairs))]
    public void X64CodeWithoutTheShaExtensionMakesPairsAsOneToo(string name, uint[] words, int pairs)
    {
        Assert.SkipUnless(CpuEngine.IsSupported && CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.X64, "x64 code");
        var (expected, _) = RunOnRandomRegisters(CpuBackend.None, name.Length * 7919, words);
        var (registers, made) = RunOnRandomRegisters(CpuBackend.Native, name.Length * 7919, words);
        Assert.True(expected.AsSpan().SequenceEqual(registers), $"{name}: x64 code leaves other registers than the interpreter");
        Assert.Equal(pairs, made);
    }

    /// <summary>
    /// The instructions of SHA-1 and SHA-256, each on registers drawn anew (the same one twice or three times among
    /// them), as x64 code makes them on a host without the SHA extension: every register as the interpreter leaves
    /// it, those too whose host registers the rounds borrow, and NZCV where the code after reads it.
    /// </summary>
    [Fact]
    public void X64CodeWithoutTheShaExtensionComputesWhatTheInterpreterDoes()
    {
        Assert.SkipUnless(CpuEngine.IsSupported && CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.X64, "x64 code");
        uint[] three = [0x5E000000, 0x5E001000, 0x5E002000, 0x5E003000, 0x5E004000, 0x5E005000, 0x5E006000]; // SHA1C, SHA1P, SHA1M, SHA1SU0, SHA256H, SHA256H2, SHA256SU1
        uint[] two = [0x5E280800, 0x5E281800, 0x5E282800]; // SHA1H, SHA1SU1, SHA256SU0
        var random = new Random(1804);
        for (int round = 0; round < 60; round++)
        {
            // CMP X3, X4, a dozen of them on few registers, CSET X5, HI, and sums that read what the rounds borrowed
            var words = new List<uint> { 0xEB04007F };
            for (int i = 0; i < 12; i++)
            {
                uint d = (uint)random.Next(4), n = (uint)random.Next(4), m = (uint)random.Next(4);
                int which = random.Next(three.Length + two.Length);
                words.Add(which < three.Length ? three[which] | m << 16 | n << 5 | d : two[which - three.Length] | n << 5 | d);
            }
            words.AddRange([0x9A9F97E5, 0x8B010006, 0x8B090107, 0x8B14026B, 0x8B0A004C]); // CSET X5, HI; ADD X6, X0, X1; X7, X8, X9; X11, X19, X20; X12, X2, X10
            uint[] code = [.. words];
            var (expected, _) = RunOnRandomRegisters(CpuBackend.None, round, code);
            var (registers, _) = RunOnRandomRegisters(CpuBackend.Native, round, code);
            Assert.True(expected.AsSpan().SequenceEqual(registers), $"other registers than the interpreter's after {string.Join(' ', code.Select(w => w.ToString("X8")))}");
        }
    }

    /// <summary>Runs words on registers drawn by a seed: X0 to X30, SP and V0 to V31 after them, and the pairs made as one.</summary>
    private static (byte[] Registers, long Pairs) RunOnRandomRegisters(CpuBackend backend, int seed, uint[] words)
    {
        using var m = NewMachine(backend, everyFlag: false, sha: false, [.. words, Udf]);
        var random = new Random(seed);
        random.NextBytes(new Span<byte>(m.Regs, 31 * 8));
        random.NextBytes(new Span<byte>(m.Regs + 288, 32 * 16));
        m.X(1) = TestMachine.DataAt;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(words.Length, used);
        if (backend == CpuBackend.Native) Assert.Equal(0, m.Engine.Statistics.OwnInstructions); // (nothing of it was the interpreter's)
        return ([.. new Span<byte>(m.Regs, 32 * 8), .. new Span<byte>(m.Regs + 288, 32 * 16)], m.Engine.Sha256Pairs);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheProgramsRunAsTheInterpreterAloneRunsThem(CpuBackend backend) => ProgramsRunAsTheInterpreterAloneRunsThem(backend, 0);

    /// <summary>
    /// Machine code of code that is hot only (<see cref="CpuEngineOptions.NativeHot"/>): interpreted until it has
    /// been reached so often, then a block. Whatever the count, the programs leave what they leave without it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(16)]
    public void TheProgramsRunTheSameWithBlocksOfHotCodeOnly(int hot) => ProgramsRunAsTheInterpreterAloneRunsThem(CpuBackend.Native, hot);

    [Fact]
    public void MachineCodeIsMadeOfHotCodeOnly()
    {
        Assert.SkipUnless(CpuEngine.IsSupported && CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.X64, "x64 code of hot code only");
        // MOVZ X0, #0; MOVZ X1, #100; loop: ADD X0, X0, X1; SUBS X1, X1, #1; B.NE loop; an undefined word
        uint[] words = [0xD2800000, 0xD2800C81, 0x8B010000, 0xF1000421, 0x54FFFFC1, Udf];
        long[] blocks = new long[2], interpreted = new long[2];
        for (int i = 0; i < 2; i++)
        {
            using var m = new TestMachine(new CpuEngineOptions { Backend = CpuBackend.Native, Complete = true, SvcExits = true, NativeHot = i == 0 ? 60000 : 8 });
            words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
            m.Map(At, TestMachine.SparePage, execute: true);
            m.Pc = At;
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(302, used);
            Assert.Equal(5050UL, m.X(0));
            Assert.Equal(At + 20, m.Pc);
            (blocks[i], interpreted[i]) = (m.Engine.Statistics.Blocks, m.Engine.Statistics.OwnInstructions);
        }
        // Never hot: no block, every instruction the interpreter's. Hot after eight times: the loop's block, and a few turns before it
        Assert.Equal(0, blocks[0]);
        Assert.Equal(302, interpreted[0]);
        Assert.True(blocks[1] >= 1, "the loop has no block");
        Assert.InRange(interpreted[1], 2, 60);
    }

    private static void ProgramsRunAsTheInterpreterAloneRunsThem(CpuBackend backend, int hot)
    {
        if (hot != 0) Assert.SkipUnless(CpuEngine.IsSupported && CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.X64, "x64 code of hot code only");
        // The programs of the other tests, each from registers that mostly point into the data: whatever comes of
        // that (an end at its undefined word, a fault, the budget's end), the engine with its blocks and the
        // interpreter alone, which Unicorn agreed with, say the same and leave the same registers and data
        int[] programs =
        [
            Programs.Sum, Programs.Fib, Programs.Flags, Programs.Exclusive, Programs.Atomics, Programs.Float, Programs.FloatNaN, Programs.Vectors,
            Programs.Load, Programs.Counting, Programs.Barriers, Programs.Across, Programs.Sizes, Programs.Between, Programs.Status, Programs.Convert,
            Programs.Sha512, Programs.Poly, Programs.Floats, Programs.Kept, Programs.Deep, Programs.Others,
        ];
        foreach (int program in programs)
        {
            // (with NZCV stored wherever it is set: a block's code otherwise leaves flags that nothing reads as they were)
            using var m = hot == 0 ? NewMachine(backend, everyFlag: true)
                : new TestMachine(new CpuEngineOptions { Backend = backend, Complete = true, SvcExits = true, AlwaysSaveFlags = true, NativeHot = hot });
            // (never hot: all of it interpreted)
            using var alone = new TestMachine(new CpuEngineOptions { Backend = CpuBackend.Il, Complete = true, SvcExits = true, IlHot = 60000 });
            foreach (TestMachine machine in new[] { m, alone })
            {
                for (int g = 0; g < 31; g++) machine.X(g) = TestMachine.DataAt + 0x400 + 16 * (ulong)g;
                machine.X(1) = 9;
                for (int v = 0; v < 32; v++)
                {
                    machine.V(v) = BitConverter.DoubleToUInt64Bits(1.5 * v - 7);
                    machine.V(v, 1) = BitConverter.SingleToUInt32Bits(0.25f * v) | (ulong)BitConverter.SingleToUInt32Bits(-3f * v) << 32;
                }
                for (int i = 0; i < 4096; i++) machine.At(TestMachine.DataAt)[i] = (byte)(i * 7 + 3);
                machine.Pc = TestMachine.CodeAt + (ulong)program;
            }
            CpuExit exit = m.Run(out long used, 20_000), same = alone.Run(out long usedThere, 20_000);
            string where = $"the program at {program:x}";
            Assert.True(same == exit, $"{where} came back with {exit} at {m.Pc:x}, the interpreter alone with {same} at {alone.Pc:x}");
            Assert.True(usedThere == used, $"{where} ran {used} instructions, the interpreter alone {usedThere}");
            Assert.True(new ReadOnlySpan<byte>(m.Regs, 264).SequenceEqual(new ReadOnlySpan<byte>(alone.Regs, 264)), $"{where} leaves other registers than the interpreter alone");
            Assert.True(new ReadOnlySpan<byte>(m.Regs + 268, 800 - 268).SequenceEqual(new ReadOnlySpan<byte>(alone.Regs + 268, 800 - 268)), $"{where} leaves other FP or vector registers than the interpreter alone");
            Assert.True(alone.Nzcv == m.Nzcv, $"{where} leaves other flags than the interpreter alone");
            Assert.True(new ReadOnlySpan<byte>(m.At(TestMachine.DataAt), 4096).SequenceEqual(new ReadOnlySpan<byte>(alone.At(TestMachine.DataAt), 4096)), $"{where} leaves other data than the interpreter alone");
        }
    }
}
