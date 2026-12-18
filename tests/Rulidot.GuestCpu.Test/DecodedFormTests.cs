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
