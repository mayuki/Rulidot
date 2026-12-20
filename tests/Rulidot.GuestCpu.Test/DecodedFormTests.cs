namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The decoded form the engine's interpreter runs most instructions by (CpuEngine.Interpreter.Decode.cs): it runs
/// what the instructions' words do, is made again wherever the word is another, and is no reason for the
/// interpreter to stay in a page of code that is not where it was.
/// </summary>
public unsafe class DecodedFormTests
{
    private const ulong At = 0x50_0000;
    private const uint Udf = 0, Nop = 0xD503201F, Ret = 0xD65F03C0;

    // (-1: as it is by default; 1: every page of code has the same ops, each decoded again wherever the pages
    // differ; 0: no decoded form, every instruction from its word)
    public static TheoryData<int> Tables => [-1, 1, 0];

    private static uint MovZ(int rd, int value) => 0xD2800000 | (uint)value << 5 | (uint)rd;
    private static uint AddImm(int rd, int rn, int value) => 0x91000000 | (uint)value << 10 | (uint)rn << 5 | (uint)rd;
    private static uint SubsImm(int rd, int rn, int value) => 0xF1000000 | (uint)value << 10 | (uint)rn << 5 | (uint)rd;
    private static uint Bl(int words) => 0x94000000 | (uint)words & 0x3FFFFFF;
    private static uint BNe(int words) => 0x54000001 | ((uint)words & 0x7FFFF) << 5;

    private static TestMachine NewMachine(CpuBackend backend, int decodedPages)
    {
        if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        else if (backend == CpuBackend.Native) Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, where the host lets the process run it");
        return new TestMachine(new CpuEngineOptions { Backend = backend, Complete = true, SvcExits = true, DecodedPages = decodedPages });
    }

    private static void Put(TestMachine m, int page, int at, params uint[] words) => words.CopyTo(new Span<uint>(m.Page(page) + at, words.Length));

    // Exercise PCs near the top of the 48-bit guest address space, including the final page.
    [Theory]
    [InlineData(0x0000_8000_0050_0000UL, false)]
    [InlineData(0x0000_FFFF_FFFF_D000UL, false)]
    [InlineData(0x0000_8000_0050_0000UL, true)]
    [InlineData(0x0000_4000_0050_0000UL, false)]
    public void CallsPreserveTheHighBitsOfThePc(ulong start, bool noChain)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, NoChain = noChain,
            OwnJumps = true, Threaded = true,
        });
        const int Distance = 8192;
        const uint AdrX2 = 0x10000002, AdrpX3 = 0x90000003;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), Bl((Distance - 4) / 4), Udf);
        Put(m, TestMachine.SparePage + 1, 0, AddImm(0, 0, 1), AdrX2, AdrpX3, Ret);
        m.Map(start, TestMachine.SparePage, execute: true);
        m.Map(start + Distance, TestMachine.SparePage + 1, execute: true);
        CpuExit Run(long budget, out long used)
        {
            CpuExit exit;
            used = 0;
            do
            {
                exit = m.Run(out long ran, budget - used);
                used += ran;
                if (exit == CpuExit.Block) Assert.True(noChain && ran > 0);
            } while (exit == CpuExit.Block && used < budget);
            return exit;
        }

        for (int i = 0; i < 2; i++)
        {
            m.Pc = start;
            Assert.Equal(CpuExit.Illegal, Run(100, out long used));
            Assert.Equal(6, used);
            Assert.Equal(start + 8, m.Pc);
            Assert.Equal(start + 8, m.X(30));
            Assert.Equal(start + Distance + 4, m.X(2));
            Assert.Equal(start + Distance, m.X(3));
            Assert.Equal(1UL, m.X(0));
        }
        m.Pc = start;
        Assert.Equal(noChain ? CpuExit.Block : CpuExit.Stop, Run(3, out long retired));
        Assert.Equal(3, retired);
        Assert.Equal(start + Distance + 4, m.Pc);
    }

    [Fact]
    public void ReturningToAnAddressOutsideTheGuestAddressSpaceFaultsThere()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = NewMachine(CpuBackend.None, -1);
        Put(m, TestMachine.SparePage, 0, Ret, Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        const ulong Target = (1UL << 62) + At + 4;
        m.Pc = At;
        m.X(30) = Target;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(Target, m.Pc);
    }

    [Theory]
    [InlineData(true, true, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, false, -1)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 0)]
    public void ALoadAtTheEndOfAPageFaultsAndResumesAtTheRightOp(bool ownJumps, bool threaded, int pages)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = pages,
            OwnJumps = ownJumps, Threaded = threaded,
        });
        const ulong Data = At + 0x6000;
        Put(m, TestMachine.SparePage, 0xFFC, 0xF9400020); // LDR X0, [X1]
        Put(m, TestMachine.SparePage + 1, 0, AddImm(0, 0, 1), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(At + 0x1000, TestMachine.SparePage + 1, execute: true);
        m.Pc = At + 0xFFC;
        m.X(0) = 99;
        m.X(1) = Data;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(0, used);
        Assert.Equal(At + 0xFFC, m.Pc);
        Assert.Equal(Data, m.Engine.FaultAddress);
        Assert.Equal(99UL, m.X(0));

        *(ulong*)m.Page(TestMachine.SparePage + 2) = 41;
        m.Map(Data, TestMachine.SparePage + 2);
        m.Engine.FlushRange(Data, Data + 4096);
        Assert.Equal(CpuExit.Stop, m.Run(out used, 1));
        Assert.Equal(1, used);
        Assert.Equal(At + 0x1000, m.Pc);
        Assert.Equal(41UL, m.X(0));

        m.Pc = At + 0xFFC;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(2, used);
        Assert.Equal(At + 0x1004, m.Pc);
        Assert.Equal(42UL, m.X(0));
    }

    [Theory]
    [InlineData(true, true, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, false, -1)]
    [InlineData(true, true, 0)]
    public void AVectorFormKeepsFlagsAndTheOtherRegisterFileIntact(bool ownJumps, bool threaded, int pages)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = pages,
            OwnJumps = ownJumps, Threaded = threaded,
        });
        // FMUL D2,D0,D1 / FCMP D0,D1 / UMOV X11,V0.D[1] / MOVI V6.2D,#0 / FDIV D2,D0,D1
        // The last word is a reserved precision for scalar multiplication.
        Put(m, TestMachine.SparePage, 0, 0x1E610802, 0x1E612000, 0x4E183C0B, 0x6F00E406, 0x1E611802, 0x1EA10802);
        m.Map(At, TestMachine.SparePage, execute: true);
        foreach (ulong isa in new[] { CpuEngine.IsaAll, 0UL, CpuEngine.IsaAll })
        {
            m.Engine.SetIsa(isa);
            m.Pc = At;
            m.D(0) = 2.0;
            m.D(1) = 3.0;
            m.Fpsr = 0;
            m.V(0, 1) = 123;
            m.V(11) = 456;
            m.V(11, 1) = 789;
            m.V(6) = m.V(6, 1) = ulong.MaxValue;
            Assert.Equal(CpuExit.Stop, m.Run(out long used, 4));
            Assert.Equal(4, used);
            Assert.Equal(At + 16, m.Pc);
            Assert.Equal(6.0, m.D(2));
            Assert.Equal(8u, m.Nzcv);
            Assert.Equal(123UL, m.X(11));
            Assert.Equal(456UL, m.V(11));
            Assert.Equal(789UL, m.V(11, 1));
            Assert.Equal(0UL, m.V(6) | m.V(6, 1));
            m.D(1) = 0.0;
            Assert.Equal(CpuExit.Illegal, m.Run(out used));
            Assert.Equal(1, used);
            Assert.Equal(At + 20, m.Pc);
            Assert.Equal(double.PositiveInfinity, m.D(2));
            Assert.Equal(2u, m.Fpsr & 2u);
            Assert.Equal(8u, m.Nzcv);
        }
    }

    [Fact]
    public void APageOfFloatingPointOperationsRunsAcrossSeveralSlices()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = NewMachine(CpuBackend.None, -1);
        uint* words = (uint*)m.Page(TestMachine.SparePage);
        for (int i = 0; i < 1023; i++) words[i] = 0x1E612800; // FADD D0, D0, D1
        words[1023] = 0x17FFFC01; // B back to the first op
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        m.D(0) = 0;
        m.D(1) = 1;
        Assert.Equal(CpuExit.Stop, m.Run(out long used, 64 * 1024));
        Assert.Equal(64 * 1024, used);
        Assert.Equal(At, m.Pc);
        Assert.Equal(64.0 * 1023, m.D(0));
    }


    // Reached indexes a page by the low bits of its virtual page number. The caller and the
    // callee below have the same low bits. Neither the second entry nor its ops may outlive a remap.
    [Theory]
    [InlineData(true, true, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, false, -1)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 2)]
    [InlineData(true, true, 0)]
    public void ACallAcrossCollidingCodePagesSeesTheCurrentMapping(bool ownJumps, bool threaded, int pages)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = pages,
            OwnJumps = ownJumps, Threaded = threaded,
        });
        const int Distance = 16 * 1024 * 1024;
        const ulong Function = At + Distance;
        const int Calls = 300;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), MovZ(1, Calls), Bl((Distance - 8) / 4), SubsImm(1, 1, 1), BNe(-2), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        Put(m, TestMachine.SparePage + 1, 0, AddImm(0, 0, 1), Ret);
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 2), Ret);
        m.Map(Function, TestMachine.SparePage + 1, execute: true);

        void Run(int result)
        {
            m.Pc = At;
            long stretches = m.Engine.Statistics.OwnStretches;
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(2 + 5 * Calls, used);
            Assert.Equal(At + 20, m.Pc);
            Assert.Equal((ulong)(result * Calls), m.X(0));
            if (pages == -1)
                Assert.True(m.Engine.Statistics.OwnStretches - stretches < Calls, "the colliding pages keep displacing each other");
        }

        Run(1);
        m.Map(Function, TestMachine.SparePage + 2, execute: true);
        m.Engine.FlushRange(Function, Function + 4096);
        Run(2);
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 3), Ret);
        m.Engine.FlushRange(Function, Function + 4096);
        Run(3);
    }
    [Theory]
    [InlineData(true, true, -1, 16, 2)]
    [InlineData(true, true, -1, -16, 2)]
    [InlineData(true, false, -1, 255, 2)]
    [InlineData(false, false, -1, -256, 2)]
    [InlineData(true, true, 0, 16, 2)]
    [InlineData(true, true, -1, 16, 31)]
    public void APostIndexedQStoreWritesBackOnlyAfterBothHalvesSucceed(bool ownJumps, bool threaded, int pages, int by, int rn)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        using var m = new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = pages,
            OwnJumps = ownJumps, Threaded = threaded,
        });
        const ulong Low = 0x1122334455667788, High = 0xFFEEDDCCBBAA9988;
        const ulong Other = TestMachine.DataAt + 4096;
        Put(m, TestMachine.SparePage, 0, 0x3C800400U | ((uint)by & 511) << 12 | (uint)rn << 5 | 30);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.V(30) = Low;
        m.V(30, 1) = High;
        foreach (ulong address in new[] { Other - 64, Other - 16, Other - 8 })
        {
            m.Pc = At;
            m.X(rn) = address;
            *(ulong*)m.At(address) = 0;
            if (address == Other - 8)
            {
                Assert.Equal(CpuExit.Fault, m.Run(out long used, 1));
                Assert.Equal(0, used);
                Assert.True(m.Engine.FaultWrite);
                Assert.Equal(Other, m.Engine.FaultAddress);
                Assert.Equal(0UL, *(ulong*)m.At(address));
                Assert.Equal(At, m.Pc);
                Assert.Equal(address, m.X(rn));
                m.Map(Other, TestMachine.SparePage + 1, write: true);
            }
            Assert.Equal(CpuExit.Stop, m.Run(out long cost, 1));
            Assert.Equal(1, cost);
            Assert.Equal(At + 4, m.Pc);
            Assert.Equal(unchecked(address + (ulong)by), m.X(rn));
            Assert.Equal(Low, *(ulong*)m.At(address));
            Assert.Equal(High, *(ulong*)m.At(address + 8));
        }
    }

    /// <summary>
    /// Random instructions of every kind, and random words: the interpreter with its decoded forms leaves what it
    /// leaves when it runs each from its word, in registers, flags and memory, and stops where that stops.
    /// </summary>
    [Theory]
    [InlineData(false, false, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, true, -1)]
    [InlineData(false, false, 1)]
    public void TheDecodedFormRunsWhatTheWordsDo(bool anyWord, bool vectors, int decodedPages)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        const int Seed = 60613, Tests = 40_000, Chunk = 1000;
        using var words = new FuzzCases(Seed, vectorsOnly: vectors, backend: CpuBackend.Il) { AnyWord = anyWord, RandomFpcr = true, DecodedPages = 0 };
        using var decoded = new FuzzCases(Seed, vectorsOnly: vectors, backend: CpuBackend.Il) { AnyWord = anyWord, RandomFpcr = true, DecodedPages = decodedPages };
        var expected = words.Digests(Tests, Chunk, lazyFlags: false, own: true);
        var digests = decoded.Digests(Tests, Chunk, lazyFlags: false, own: true);
        Assert.Equal(expected.Count, digests.Count);
        for (int i = 0; i < digests.Count; i++)
            Assert.True(expected[i] == digests[i], $"tests {i * Chunk} to {(i + 1) * Chunk - 1} of seed {Seed} give another result by their decoded forms than from their words");
    }

    /// <summary>
    /// The interpreter of an engine that makes no blocks has three ways through the decoded forms: the loop that
    /// every engine has, the loop whose forms have their own jumps, and the forms as methods that jump to one
    /// another (the last two made from the first: LoopSourceTests). Each leaves what the instructions' words leave,
    /// on random instructions of every kind and on random words.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EveryLoopOfAnEngineThatMakesNoBlocksRunsWhatTheWordsDo(bool anyWord, bool vectors)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        const int Seed = 60614, Tests = 40_000, Chunk = 1000;
        List<string> Of(int decodedPages, bool ownJumps, bool threaded)
        {
            using var cases = new FuzzCases(Seed, vectorsOnly: vectors, backend: CpuBackend.None)
            {
                AnyWord = anyWord, RandomFpcr = true, DecodedPages = decodedPages, OwnJumps = ownJumps, Threaded = threaded,
            };
            return cases.Digests(Tests, Chunk, lazyFlags: false, own: true);
        }
        var expected = Of(0, ownJumps: false, threaded: false);
        (string Name, bool OwnJumps, bool Threaded)[] loops =
        [
            ("the loop", false, false), ("the loop whose forms have their own jumps", true, false),
            // (where the runtime makes no jump of a form's call of the next, this is the loop before it once more)
            ("the forms as methods", true, true),
        ];
        foreach (var (name, ownJumps, threaded) in loops)
        {
            var digests = Of(-1, ownJumps, threaded);
            Assert.Equal(expected.Count, digests.Count);
            for (int i = 0; i < digests.Count; i++)
                Assert.True(expected[i] == digests[i], $"tests {i * Chunk} to {(i + 1) * Chunk - 1} of seed {Seed} give another result by {name} than from their words");
        }
    }

    /// <summary>
    /// The forms of words that Rare runs too (LD1 and ST1 of whole registers, REV of vectors, ThreeSameWhole's, the
    /// cryptographic extensions) and of the logical instructions of a register turned right, in each of the three
    /// loops: registers and memory are what the words leave, with one to four registers, Q or not, written back by the
    /// bytes, by a register or not at all, SP as the base, registers whose numbers go round past 31, and accesses that
    /// lie in two pages (which the forms leave to One). Twice: decoded as the code first runs, and by the ops kept.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheFormsOfVectorsAndRotationsRunWhatTheWordsDo(bool ownJumps, bool threaded)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        const ulong Load = TestMachine.DataAt, Store = TestMachine.DataAt + 0x800, Across = TestMachine.DataAt + 0x1000 - 24, Sp = TestMachine.StackTop - 64;
        uint[] code =
        [
            0x4C407020, // LD1 {V0.16B}, [X1]
            0x4CDFA821, // LD1 {V1.4S, V2.4S}, [X1], #32
            0x4CC36C23, // LD1 {V3.2D, V4.2D, V5.2D}, [X1], X3
            0x0CDF2026, // LD1 {V6.8B, V7.8B, V8.8B, V9.8B}, [X1], #32
            0x4C40683E, // LD1 {V30.4S, V31.4S, V0.4S}, [X1]
            0x0CC3702A, // LD1 {V10.8B}, [X1], X3
            0x4C4073EB, // LD1 {V11.16B}, [SP]
            0x4C40A08C, // LD1 {V12.16B, V13.16B}, [X4] (in two pages)
            0x6E20080E, // REV32 V14.16B, V0.16B
            0x4E60082F, // REV64 V15.8H, V1.8H
            0x0E201850, // REV16 V16.8B, V2.8B
            0x0EA00871, // REV64 V17.2S, V3.2S
            0x6E600892, // REV32 V18.8H, V4.8H
            0x4E2008B3, // REV64 V19.16B, V5.16B
            0x4C9F704E, // ST1 {V14.16B}, [X2], #16
            0x4C83A84F, // ST1 {V15.4S, V16.4S}, [X2], X3
            0x0C9F6051, // ST1 {V17.8B, V18.8B, V19.8B}, [X2], #24
            0x4C002C40, // ST1 {V0.2D, V1.2D, V2.2D, V3.2D}, [X2]
            0x4C9FA08C, // ST1 {V12.16B, V13.16B}, [X4], #32 (in two pages)
            0x4AC734C5, // EOR W5, W6, W7, ROR #13
            0xCAEAC928, // EON X8, X9, X10, ROR #50
            0x0ACD058B, // AND W11, W12, W13, ROR #1
            0x8AF0FDEE, // BIC X14, X15, X16, ROR #63
            0x2AD37E51, // ORR W17, W18, W19, ROR #31
            0xAAF61EB4, // ORN X20, X21, X22, ROR #7
            0x5E1642B4, // SHA256H Q20, Q21, V22.4S
            0x5E1652F5, // SHA256H2 Q21, Q23, V22.4S
            0x5E282B38, // SHA256SU0 V24.4S, V25.4S
            0x5E1B6358, // SHA256SU1 V24.4S, V26.4S, V27.4S
            0x4E284BBC, // AESE V28.16B, V29.16B
            0x4EBA8739, // ADD V25.4S, V25.4S, V26.4S
            0x4EBB1F7A, // MOV V26.16B, V27.16B
            0x6E7D379B, // CMHI V27.8H, V28.8H, V29.8H
            Udf,
        ];
        List<byte[]> Of(int decodedPages)
        {
            using var m = new TestMachine(new CpuEngineOptions
            {
                Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = decodedPages, OwnJumps = ownJumps, Threaded = threaded,
            });
            Put(m, TestMachine.SparePage, 0, code);
            m.Map(At, TestMachine.SparePage, execute: true);
            m.Map(TestMachine.DataAt + 0x1000, TestMachine.SparePage + 1, write: true);
            var random = new Random(20261219);
            random.NextBytes(new Span<byte>(m.Page(TestMachine.DataPage), 4096));
            random.NextBytes(new Span<byte>(m.Page(TestMachine.SparePage + 1), 4096));
            random.NextBytes(new Span<byte>(m.Page(TestMachine.StackPage), 4096));
            random.NextBytes(new Span<byte>(m.Regs, 31 * 8));
            random.NextBytes(new Span<byte>(m.Regs + 288, 32 * 16));
            // (the bytes in two pages: the last 24 of the one and the first 8 of the next, which are elsewhere in the host's memory)
            byte[] loaded = new Span<byte>(m.At(Load), 256).ToArray();
            byte[] across = [.. new Span<byte>(m.At(Across), 24), .. new Span<byte>(m.At(Across + 24), 8)];
            List<byte[]> seen = [];
            for (int round = 0; round < 2; round++)
            {
                (m.X(1), m.X(2), m.X(3), m.X(4), m.X(31)) = (Load, Store, 48, Across, Sp);
                byte[] stack = new Span<byte>(m.At(Sp), 16).ToArray();
                m.Pc = At;
                Assert.Equal(CpuExit.Illegal, m.Run(out long used));
                Assert.Equal(code.Length - 1, used);
                Assert.Equal(At + 4 * (ulong)(code.Length - 1), m.Pc);
                // (what each does, beside what the words do: written back, the upper half of Q = 0, the order of REV)
                Assert.Equal((Load + 160, Store + 88, Across + 32, Sp), (m.X(1), m.X(2), m.X(4), m.X(31)));
                Assert.Equal(stack, m.VBytes(11).ToArray());
                Assert.Equal(0UL, m.V(10, 1));
                Assert.Equal(0UL, m.V(16, 1));
                if (round == 0)
                {
                    for (int i = 0; i < 16; i++) Assert.Equal(loaded[144 + (i & ~3) + 3 - (i & 3)], m.VBytes(14)[i]);
                    Assert.Equal(across, (byte[])[.. m.VBytes(12), .. m.VBytes(13)]);
                }
                seen.Add(new Span<byte>(m.Regs, 32 * 8).ToArray());
                seen.Add(new Span<byte>(m.Regs + 288, 32 * 16).ToArray());
                seen.Add(new Span<byte>(m.Page(TestMachine.DataPage), 4096).ToArray());
                seen.Add(new Span<byte>(m.Page(TestMachine.SparePage + 1), 4096).ToArray());
                seen.Add(BitConverter.GetBytes(m.Nzcv));
            }
            return seen;
        }
        var expected = Of(0);
        var decoded = Of(-1);
        Assert.Equal(expected.Count, decoded.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.True(expected[i].AsSpan().SequenceEqual(decoded[i]), $"part {i % 5} of round {i / 5} is another by the decoded forms than from the words");
    }

    /// <summary>
    /// The logical instructions of a register shifted right arithmetically or turned right, with flags and without,
    /// inverted or not, of 64 bits and of 32, and RORV: each alone, from random registers and flags, then NZCV read
    /// into X30, in each of the three loops, leaves what its word leaves. Each word runs 32 times, the first decoded
    /// as it runs and the others by the op kept.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheFormsOfShiftedAndRotatedLogicalInstructionsRunWhatTheWordsDo(bool ownJumps, bool threaded)
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        const uint MrsNzcv = 0xD53B421E; // MRS X30, NZCV
        uint[] words =
        [
            0x0A823420, 0x8AA5C883, 0x2A8804E6, 0xAAABFD49, // AND W0, W1, W2, ASR #13; BIC X3, X4, X5, ASR #50; ORR W6, W7, W8, ASR #1; ORN X9, X10, X11, ASR #63
            0x4A8E7DAC, 0xCAB1020F, 0x8A948272, 0x4A811421, // EOR W12, W13, W14, ASR #31; EON X15, X16, X17, ASR #0; AND X18, X19, X20, ASR #32; EOR W1, W1, W1, ASR #5
            0x4AC734C5, 0xCAEAC928, 0x0AED018B, 0xAAD0FDEE, // EOR W5, W6, W7, ROR #13; EON X8, X9, X10, ROR #50; BIC W11, W12, W13, ROR #0; ORR X14, X15, X16, ROR #63
            0x6AC22432, 0xEAE58494, 0x6AC80CFF, 0xEACBF15F, // ANDS W18, W1, W2, ROR #9; BICS X20, X4, X5, ROR #33; TST W7, W8, ROR #3; TST X10, X11, ROR #60
            0x6AF77ED5, 0x6A8E25B8, 0xEAB1FE1A, 0x6A887C3F, // BICS W21, W22, W23, ROR #31; ANDS W24, W13, W14, ASR #9; BICS X26, X16, X17, ASR #63; TST W1, W8, ASR #31
            0xEA8B009F, 0xEA820C42, 0x6ABB0359,             // TST X4, X11, ASR #0; ANDS X2, X2, X2, ASR #3; BICS W25, W26, W27, ASR #0
            0x1AC22C3D, 0x9AC52C80, 0x1AC32C63, 0x9AC72CE6, // ROR W29, W1, W2; ROR X0, X4, X5; ROR W3, W3, W3; ROR X6, X7, X7 (RORV)
        ];
        List<byte[]> Of(int decodedPages)
        {
            using var m = new TestMachine(new CpuEngineOptions
            {
                Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = decodedPages, OwnJumps = ownJumps, Threaded = threaded,
            });
            // (each word at a place of its own, four words apart: the word, MRS, UDF)
            for (int i = 0; i < words.Length; i++) Put(m, TestMachine.SparePage, 16 * i, words[i], MrsNzcv, Udf);
            m.Map(At, TestMachine.SparePage, execute: true);
            var random = new Random(31337);
            List<byte[]> seen = [];
            // (enough rounds that every flag of every word comes out both ways)
            for (int round = 0; round < 32; round++)
                for (int i = 0; i < words.Length; i++)
                {
                    random.NextBytes(new Span<byte>(m.Regs, 31 * 8));
                    // (and now and then a register that is all ones, or zero, for the flags' sake)
                    if (round % 4 == 2) m.X(random.Next(31)) = ulong.MaxValue;
                    if (round % 4 == 3) m.X(random.Next(31)) = 0;
                    m.Engine.Flags = CpuEngine.FlagsFromNzcv((uint)random.Next(16) << 28);
                    m.Pc = At + 16 * (ulong)i;
                    Assert.Equal(CpuExit.Illegal, m.Run(out long used));
                    Assert.Equal(2, used);
                    seen.Add([.. new Span<byte>(m.Regs, 31 * 8), .. BitConverter.GetBytes(m.Nzcv)]);
                }
            return seen;
        }
        var expected = Of(0);
        var decoded = Of(-1);
        Assert.Equal(expected.Count, decoded.Count);
        for (int k = 0; k < expected.Count; k++)
            Assert.True(expected[k].AsSpan().SequenceEqual(decoded[k]), $"{words[k % words.Length]:x8} (round {k / words.Length}) leaves another state by its decoded form than from its word");
    }

    /// <summary>
    /// The forms as methods are what an engine that makes no blocks runs by where the runtime's JIT ends them in a
    /// jump: on Linux on x64 it does (where this was seen; elsewhere the test says what the engine found).
    /// </summary>
    [Fact]
    public void TheFormsJumpToOneAnotherHere()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        bool seen = OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
            && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
        Assert.SkipUnless(seen || CpuEngine.ThreadedSupported, "a form's call of the next op's form is no jump here: the interpreter runs its loop of one method");
        Assert.True(CpuEngine.ThreadedSupported, "a form's call of the next op's form is no jump here: the interpreter runs its loop of one method");
        using var m = NewMachine(CpuBackend.None, -1);
        Assert.True(m.Engine.InterpreterIsThreaded);
    }

    [Fact]
    public void RevalidationFindsChangedWordsInEveryLaneAtBothEndsOfThePage()
    {
        using var m = NewMachine(CpuBackend.None, -1);
        var words = new Span<uint>(m.Page(TestMachine.SparePage), 1024);
        words.Fill(AddImm(0, 0, 1));
        m.Map(At, TestMachine.SparePage, execute: true);

        // Decode the entire page, then change two words in each of its first and last 16-word groups.
        // Each group is one vector on AVX-512, two on AVX2 and four on AdvSIMD.
        for (int round = 0; round <= 8; round++)
        {
            if (round != 0)
            {
                int i = round - 1;
                words[i] = words[15 - i] = words[1008 + i] = words[1023 - i] = AddImm(0, 0, 2);
                m.Engine.Revalidate(m.Page(TestMachine.SparePage));
            }
            m.Pc = At;
            m.X(0) = 0;
            Assert.Equal(CpuExit.Stop, m.Run(out long used, 1024));
            Assert.Equal(1024, used);
            Assert.Equal(At + 4096, m.Pc);
            Assert.Equal((ulong)(1024 + 4 * round), m.X(0));
        }
    }

    [Theory]
    [InlineData(0, 6u, 1)]
    [InlineData(1, 2u, 0)]
    public void ACompareCanEndTheSliceImmediatelyBeforeADecodedConditionalBranch(int value, uint flags, int added)
    {
        using var m = NewMachine(CpuBackend.None, -1);
        Put(m, TestMachine.SparePage, 0, SubsImm(31, 0, 0), BNe(2), AddImm(1, 1, 1), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.X(0) = (ulong)value;
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));

        m.Pc = At;
        m.X(1) = 0;
        m.Engine.Flags = CpuEngine.FlagsFromNzcv(0);
        Assert.Equal(CpuExit.Stop, m.Run(out long used, 1));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.Equal(flags, m.Nzcv);

        m.Pc = At;
        Assert.Equal(CpuExit.Stop, m.Run(out used, 2));
        Assert.Equal(2, used);
        Assert.Equal(At + (added == 0 ? 12UL : 8UL), m.Pc);
        Assert.Equal(flags, m.Nzcv);
        Assert.Equal(0UL, m.X(1));

        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(added, used);
        Assert.Equal((ulong)added, m.X(1));
    }

    /// <summary>
    /// A loop that calls into another page, and one that runs from a page's end into the next: every instruction is
    /// counted, a slice ends at its last, and what the code computes is what it computes in one piece.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void AnEngineThatMakesNoBlocksGoesOnFromPageToPage(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        const int N = 500;
        // x1 times: a call into the next page, and two instructions at this page's end before the loop's own end there
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), MovZ(1, N), Bl((0x1010 - 8) / 4), 0x14000000 | (0xFF8 - 12) / 4);
        Put(m, TestMachine.SparePage, 0xFF8, AddImm(0, 0, 1), AddImm(0, 0, 1));
        Put(m, TestMachine.SparePage + 1, 0, SubsImm(1, 1, 1), BNe((8 - 0x1004) / 4), Udf, Udf, AddImm(0, 0, 16), Ret);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(At + 0x1000, TestMachine.SparePage + 1, execute: true);

        const long All = 2 + N * 8;
        foreach (int slice in new[] { 1_000_000, 7, 1 })
        {
            m.Pc = At;
            long total = 0;
            CpuExit exit;
            while ((exit = m.Run(out long used, slice)) == CpuExit.Stop)
            {
                Assert.Equal(slice, used);
                total += used;
            }
            Assert.Equal(CpuExit.Illegal, exit);
            Assert.Equal(At + 0x1008, m.Pc);
            Assert.Equal((ulong)(N * 18), m.X(0));
            Assert.Equal(All / slice * slice, total);
        }
    }

    /// <summary>
    /// A page of code that is another page of memory now, and one whose words the kernel has changed where they
    /// are: once the engine is told, as the kernel tells it, the code that runs is the new one, although the
    /// interpreter has been in the page, and has its instructions decoded.
    /// </summary>
    [Theory]
    [InlineData(CpuBackend.None, -1)]
    [InlineData(CpuBackend.None, 1)]
    [InlineData(CpuBackend.Il, -1)]
    [InlineData(CpuBackend.Native, -1)]
    public void APageOfCodeThatIsAnotherNowIsNotRunAsItWas(CpuBackend backend, int decodedPages)
    {
        using var m = NewMachine(backend, decodedPages);
        const int N = 300;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), MovZ(1, N), Bl((0x1000 - 8) / 4), SubsImm(1, 1, 1), BNe(-2), Udf);
        Put(m, TestMachine.SparePage + 1, 0, AddImm(0, 0, 1), Ret);
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 2), Nop, Ret);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(At + 0x1000, TestMachine.SparePage + 1, execute: true);

        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal((ulong)N, m.X(0));
        Assert.Equal(2 + N * 5, used);

        // (the page at that address is another)
        m.Map(At + 0x1000, TestMachine.SparePage + 2, execute: true);
        m.Engine.FlushRange(At + 0x1000, At + 0x2000);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal((ulong)(2 * N), m.X(0));
        Assert.Equal(2 + N * 6, used);

        // (the page's words are others)
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 3), Ret);
        m.Engine.FlushRange(At + 0x1000, At + 0x2000);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal((ulong)(3 * N), m.X(0));
        Assert.Equal(2 + N * 5, used);
    }

    /// <summary>
    /// Code that writes an instruction it is about to run, in a page it has run before: the instruction the
    /// interpreter runs is the one that was written, with nobody told. (A block that stores into itself runs to
    /// its end as it was made, which the architecture allows of code that has not been announced.)
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void AnInstructionThatTheCodeWritesIsTheOneTheInterpreterRuns(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        // LDR W2, [X3]; STR W2, [X4]; NOP; MOVZ X0, #5 (which the store is over, or is not); UDF
        Put(m, TestMachine.SparePage, 0, 0xB9400062, 0xB9000082, Nop, MovZ(0, 5), Udf);
        m.Map(At, TestMachine.SparePage, write: true, execute: true);
        *(uint*)m.At(TestMachine.DataAt) = MovZ(0, 7);

        for (int round = 0; round < 3; round++)
        {
            // (first as it is, the store to the data; then over the instruction; then as it was once more)
            *(uint*)m.At(At + 12) = MovZ(0, 5);
            if (round == 2) m.Engine.FlushRange(At, At + 0x1000);
            m.X(3) = TestMachine.DataAt;
            m.X(4) = round == 1 ? At + 12 : TestMachine.DataAt + 64;
            m.Pc = At;
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(4, used);
            Assert.Equal(round == 1 ? 7UL : 5UL, m.X(0));
        }
    }

    /// <summary>
    /// A page of code that the engine has kept as it was is compared with that when its slot is filled again, and
    /// its ops are not looked at one by one while each is of a word the page had then. An instruction that became
    /// another where it is, with nobody told, ran (its op is of that word), and became what it was: the page is
    /// what the engine has kept once more, and what runs after the kernel's flush is the instruction that is
    /// there, not the op made in between.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void AnOpMadeOfAWordThatWasThereInBetweenDoesNotOutliveIt(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        Put(m, TestMachine.SparePage, 0, MovZ(0, 5), Udf);
        Put(m, TestMachine.SparePage, 0x100, MovZ(0, 6), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        // (the page's slot filled a few times over: from the second time on the engine keeps the page as it was)
        for (int look = 0; look < 4; look++)
        {
            m.Engine.FlushRange(At, At + 0x1000);
            m.Pc = At;
            Assert.Equal(CpuExit.Illegal, m.Run(out _));
            Assert.Equal(5UL, m.X(0));
        }

        // Another word where nothing has run yet, with nobody told, and run
        Put(m, TestMachine.SparePage, 0x100, MovZ(0, 9));
        m.Pc = At + 0x100;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(9UL, m.X(0));

        // The word that was there again, and the kernel's flush of the mapping
        Put(m, TestMachine.SparePage, 0x100, MovZ(0, 6));
        m.Engine.FlushRange(At, At + 0x1000);
        m.Pc = At + 0x100;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(6UL, m.X(0));
    }

    /// <summary>
    /// The same of a page that is mapped at a second address meanwhile: what runs there is what the page holds
    /// when it is mapped, and what runs at the first address afterwards is what the page holds then.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void APageKeptAsItWasRunsWhatItHoldsAtASecondAddress(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        const ulong Other = At + 0x40_0000;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 5), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        for (int look = 0; look < 4; look++)
        {
            m.Engine.FlushRange(At, At + 0x1000);
            m.Pc = At;
            Assert.Equal(CpuExit.Illegal, m.Run(out _));
            Assert.Equal(5UL, m.X(0));
        }

        // (the kernel gives the page other code and maps it at an address that had no mapping: no flush names it)
        Put(m, TestMachine.SparePage, 0, MovZ(0, 7), Udf);
        m.Map(Other, TestMachine.SparePage, execute: true);
        m.Pc = Other;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(7UL, m.X(0));

        // (and the code it had, at the first address again, whose mapping the kernel flushes)
        Put(m, TestMachine.SparePage, 0, MovZ(0, 5), Udf);
        m.Engine.FlushRange(At, At + 0x1000);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(5UL, m.X(0));
    }

    /// <summary>
    /// A page of memory that held code and holds other code now, which the kernel put there (a page it gave to
    /// another file's code), mapped at another address than the first was: the code that runs there is what the
    /// page holds. Nothing was stored into the page by the guest, and no mapping of the new address was flushed,
    /// since there was none.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void APageThatTheKernelGaveOtherCodeRunsThatCodeAtAnotherAddress(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        const ulong Other = At + 0x40_0000;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 5), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(5UL, m.X(0));

        // (the first mapping goes, as the kernel says it; the page gets its new code; the new mapping comes)
        m.Unmap(At);
        m.Engine.FlushRange(At, At + 0x1000);
        Put(m, TestMachine.SparePage, 0, MovZ(0, 7), MovZ(1, 9), Udf);
        m.Map(Other, TestMachine.SparePage, execute: true);
        m.Pc = Other;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(7UL, m.X(0));
        Assert.Equal(9UL, m.X(1));
    }
}
