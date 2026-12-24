namespace Rulidot.GuestCpu.Test;

/// <summary>
/// Scalar floating point in blocks made as CIL against the engine's interpreter running the same instruction from
/// its word. A block has the host's arithmetic of such an instruction inlined, its one case of the method the
/// interpreter calls (kernel/cpu/IlTranslator.Simd.cs: ArithIn, FusedIn, CompareIn, ToIntegerIn, IntToFp;
/// IlTranslator.Fp.cs: OneIn, ConvertIn), and hands back what that does not make. Every such instruction, one at
/// a time, over the operands at the edges of <see cref="FpFormTests"/> (zeros, subnormals, the least normal numbers,
/// numbers that round, overflow and underflow, infinities, NaNs; integers around 2^24, 2^53, 2^63 and 2^64), with
/// FPCR zero and not, with FPSR clear and set: the whole register file (the result, the other registers, FPSR),
/// NZCV, how the run ended and what it counted are the same.
/// </summary>
public unsafe class IlScalarFpTests
{
    private const ulong At = 0x50_0000;
    private const int OffFpcr = 268, OffFpsr = 272, RegsSize = 800;
    private const uint Udf = 0;

    /// <summary>The interpreter from the words, and blocks made as CIL: each word in a block of its own, before a word that is no instruction.</summary>
    private sealed class Pair : IDisposable
    {
        public readonly TestMachine Words = New(CpuBackend.None), Blocks = New(CpuBackend.Il);
        private readonly byte[] _seen = new byte[RegsSize];
        private readonly uint[] _code;
        public long Cases;

        private static TestMachine New(CpuBackend backend) => new(new CpuEngineOptions
        {
            Backend = backend, Complete = true, SvcExits = true, DecodedPages = backend == CpuBackend.None ? 0 : new CpuEngineOptions().DecodedPages,
        });

        public Pair(uint[] words)
        {
            Assert.True(words.Length <= 512, "a page holds 512 instructions with their ends");
            _code = words;
            foreach (TestMachine m in new[] { Words, Blocks })
            {
                var page = new Span<uint>(m.Page(TestMachine.SparePage), 1024);
                for (int i = 0; i < words.Length; i++) (page[2 * i], page[2 * i + 1]) = (words[i], Udf);
                m.Map(At, TestMachine.SparePage, execute: true);
            }
        }

        /// <summary>One instruction (rd 3, rn 0, rm 1, ra 2) in both machines from the same registers: the same in both.</summary>
        public void Run(int at, ulong v0, ulong v0High, ulong v1, ulong v1High, ulong v2, ulong x0, uint fpcr, uint fpsr, uint nzcv, ulong v3 = 0xD3D3D3D3D3D3D3D3)
        {
            Cases++;
            (CpuExit Exit, long Used, ushort Flags) first = default;
            foreach (TestMachine m in new[] { Words, Blocks })
            {
                new Span<byte>(m.Regs, RegsSize).Clear();
                m.X(0) = x0;
                m.X(1) = 0x1111111111111111;
                m.X(3) = 0x3333333333333333;
                (m.V(0), m.V(0, 1)) = (v0, v0High);
                (m.V(1), m.V(1, 1)) = (v1, v1High);
                (m.V(2), m.V(2, 1)) = (v2, 0xA2A2A2A2A2A2A2A2);
                (m.V(3), m.V(3, 1)) = (v3, 0xE3E3E3E3E3E3E3E3);
                *(uint*)(m.Regs + OffFpcr) = fpcr;
                *(uint*)(m.Regs + OffFpsr) = fpsr;
                m.Engine.Flags = CpuEngine.FlagsFromNzcv(nzcv << 28);
                m.Pc = At + 8 * (ulong)at;
                CpuExit exit = m.Run(out long used);
                var now = (exit, used, m.Engine.Flags);
                if (m == Words)
                {
                    Assert.True(exit == CpuExit.Illegal && used == 1 && m.Pc == At + 8 * (ulong)at + 4, $"word {_code[at]:x8}: the interpreter left with {now} at {m.Pc:x}");
                    first = now;
                    new Span<byte>(m.Regs, RegsSize).CopyTo(_seen);
                    continue;
                }
                var regs = new Span<byte>(m.Regs, RegsSize);
                if (now != first || !regs.SequenceEqual(_seen))
                {
                    int differs = 0;
                    while (differs < RegsSize && regs[differs] == _seen[differs]) differs++;
                    Assert.Fail($"word {_code[at]:x8} as CIL: v0 {v0High:x16}:{v0:x16} v1 {v1High:x16}:{v1:x16} v2 {v2:x16} x0 {x0:x16} fpcr {fpcr:x8} fpsr {fpsr:x8} nzcv {nzcv:x}: " +
                        $"{now} against {first} from the word; registers differ at byte {differs}; V3 {m.V(3, 1):x16}:{m.V(3):x16} against {BitConverter.ToUInt64(_seen, 288 + 56):x16}:{BitConverter.ToUInt64(_seen, 288 + 48):x16}, " +
                        $"X3 {m.X(3):x16} against {BitConverter.ToUInt64(_seen, 24):x16}, FPSR {m.Fpsr:x8} against {BitConverter.ToUInt32(_seen, OffFpsr):x8}");
                }
            }
        }

        /// <summary>How many of the cases the blocks ran themselves (the others they handed back to the interpreter).</summary>
        public long InBlocks => Cases - Blocks.Engine.Statistics.OwnInstructions;

        public void Dispose()
        {
            Words.Dispose();
            Blocks.Dispose();
        }
    }

    private static ulong Low(bool dbl, int i) => dbl ? FpFormTests.Doubles[i % FpFormTests.Doubles.Length] : 0xC0FFEE0000000000 | FpFormTests.Singles[i % FpFormTests.Singles.Length];
    private static int Count(bool dbl) => dbl ? FpFormTests.Doubles.Length : FpFormTests.Singles.Length;

    // (the default, another rounding, flush to zero, the default NaN: all but the first are the interpreter's whole)
    private static readonly uint[] Fpcrs = [0, 3 << 22, 1 << 24, 1 << 25];
    private static readonly uint[] Fpsrs = [0, 0x10, 0x0800009F];

    [Fact]
    public void TwoOperandsAndComparisonsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        List<uint> words = [];
        List<int> kinds = []; // 0: Vn and Vm; 1: the two lanes of Vn; 2: Vn and the lane 1 of Vm
        void Add(uint word, int kind = 0) { words.Add(word | 1 << 16 | 3); kinds.Add(kind); }
        foreach (uint type in new uint[] { 0, 1 })
        {
            // FMUL, FDIV, FADD, FSUB, FMAX, FMIN, FMAXNM, FMINNM, FNMUL
            for (uint opcode = 0; opcode <= 8; opcode++) Add(0x1E200800 | type << 22 | opcode << 12);
            // FCMP, FCMPE
            words.Add(0x1E202000 | type << 22 | 1 << 16); kinds.Add(0);
            words.Add(0x1E202010 | type << 22 | 1 << 16); kinds.Add(0);
            // The scalars of AdvSIMD: FMULX, FCMEQ, FCMGE, FCMGT, FACGE, FACGT, FABD
            foreach (uint word in new uint[] { 0x5E20DC00, 0x5E20E400, 0x7E20E400, 0x7EA0E400, 0x7E20EC00, 0x7EA0EC00, 0x7EA0D400 }) Add(word | type << 22);
            // of a pair: FADDP, FMAXP, FMINP, FMAXNMP, FMINNMP
            foreach (uint word in new uint[] { 0x7E30D800, 0x7E30F800, 0x7EB0F800, 0x7E30C800, 0x7EB0C800 }) { words.Add(word | type << 22 | 3); kinds.Add(1); }
            // and by an element, the second: FMUL, FMULX, FMLA, FMLS
            foreach (uint word in new uint[] { 0x5F809000, 0x7F809000, 0x5F801000, 0x5F805000 }) Add(word | type << 22 | (type == 0 ? 1u << 21 : 1u << 11), 2);
        }
        uint[] code = [.. words];
        using var pair = new Pair(code);
        for (int at = 0; at < code.Length; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            for (int a = 0; a < Count(dbl); a++)
                for (int b = 0; b < Count(dbl); b++)
                    foreach (uint fpcr in a % 4 == 0 ? Fpcrs : Fpcrs[..1])
                        foreach (uint fpsr in (a + b) % 3 == 0 ? Fpsrs : Fpsrs[..2])
                        {
                            // (FMLA and FMLS by an element: the destination is the accumulator)
                            ulong x = Low(dbl, a), y = Low(dbl, b), accumulator = Low(dbl, a + 2 * b + 1);
                            switch (kinds[at])
                            {
                                case 0: pair.Run(at, x, 0xA0A0A0A0A0A0A0A0, y, 0xA1A1A1A1A1A1A1A1, 0, 0, fpcr, fpsr, (uint)(a + b) & 15); break;
                                case 1 when dbl: pair.Run(at, x, y, 0, 0, 0, 0, fpcr, fpsr, 0); break;
                                case 1: pair.Run(at, (uint)x | y << 32, 0xA0A0A0A0A0A0A0A0, 0, 0, 0, 0, fpcr, fpsr, 0); break;
                                // (the first lane of Vm another number, 3: the wrong lane is another result)
                                case 2 when dbl: pair.Run(at, x, 0xA0A0A0A0A0A0A0A0, 0x4008000000000000, y, 0, 0, fpcr, fpsr, 0, accumulator); break;
                                default: pair.Run(at, x, 0xA0A0A0A0A0A0A0A0, 0x40400000 | y << 32, 0xA1A1A1A1A1A1A1A1, 0, 0, fpcr, fpsr, 0, accumulator); break;
                            }
                        }
        }
        Assert.True(pair.Cases > 300_000 && pair.InBlocks > pair.Cases / 4, $"the blocks ran {pair.InBlocks:N0} of {pair.Cases:N0} themselves");
    }

    [Fact]
    public void FusedMultiplyAddsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        List<uint> words = [];
        foreach (uint type in new uint[] { 0, 1 })
            foreach (uint o1 in new uint[] { 0, 1 })
                foreach (uint o0 in new uint[] { 0, 1 })
                    words.Add(0x1F000000 | type << 22 | o1 << 21 | 1 << 16 | o0 << 15 | 2 << 10 | 3);
        uint[] code = [.. words];
        using var pair = new Pair(code);
        const ulong High = 0xA0A0A0A0A0A0A0A0;
        for (int at = 0; at < code.Length; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            int n = Count(dbl);
            for (int a = 0; a < n; a += 2)
                for (int b = 1; b < n; b += 2)
                    for (int c = 0; c < n; c += 3)
                        foreach (uint fpcr in new uint[] { 0, 3 << 22 })
                            foreach (uint fpsr in new uint[] { 0, 0x10 })
                                pair.Run(at, Low(dbl, a), High, Low(dbl, b), High, Low(dbl, c), 0, fpcr, fpsr, (uint)(a + c) & 15);
            for (int a = 0; a < n; a++)
                foreach (uint fpsr in Fpsrs)
                {
                    pair.Run(at, Low(dbl, a), High, Low(dbl, a), High, Low(dbl, a), 0, 0, fpsr, 0);
                    pair.Run(at, Low(dbl, a), High, Low(dbl, 2), High, Low(dbl, a) ^ (dbl ? 1UL << 63 : 1UL << 31), 0, 0, fpsr, 0);
                    pair.Run(at, Low(dbl, a), High, Low(dbl, 0), High, Low(dbl, a), 0, 0, fpsr, 0);
                }
        }
        Assert.True(pair.Cases > 50_000 && pair.InBlocks > pair.Cases / 16, $"the blocks ran {pair.InBlocks:N0} of {pair.Cases:N0} themselves");
    }

    [Fact]
    public void OneOperandRoundingsAndConversionsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        List<uint> words = [];
        foreach (uint type in new uint[] { 0, 1 })
        {
            // FCMP and FCMPE with zero
            words.Add(0x1E202008 | type << 22);
            words.Add(0x1E202018 | type << 22);
            // FMOV, FABS, FNEG, FSQRT, FCVT to the other precision, FRINTN, FRINTP, FRINTM, FRINTZ, FRINTA, FRINTX, FRINTI
            foreach (uint opcode in new uint[] { 0, 1, 2, 3, type == 0 ? 5u : 4u, 8, 9, 10, 11, 12, 14, 15 }) words.Add(0x1E204000 | type << 22 | opcode << 15 | 3);
            foreach (uint sf in new uint[] { 0, 1 })
            {
                // FCVTNS, FCVTNU, FCVTAS, FCVTAU, FCVTPS, FCVTPU, FCVTMS, FCVTMU, FCVTZS, FCVTZU to W3 and X3
                foreach (uint how in new uint[] { 0x00, 0x01, 0x04, 0x05, 0x08, 0x09, 0x10, 0x11, 0x18, 0x19 }) words.Add(sf << 31 | 0x1E200003 | type << 22 | how << 16);
                // SCVTF and UCVTF from W0 and X0
                words.Add(sf << 31 | 0x1E220003 | type << 22);
                words.Add(sf << 31 | 0x1E230003 | type << 22);
            }
            // The scalars of AdvSIMD: SCVTF, UCVTF; FCVTNS, FCVTMS, FCVTAS, FCVTPS, FCVTZS and the unsigned ones; the compares with zero
            foreach (uint word in new uint[]
            {
                0x5E21D800, 0x7E21D800, 0x5E21A800, 0x5E21B800, 0x5E21C800, 0x5EA1A800, 0x5EA1B800, 0x7E21A800, 0x7E21B800, 0x7E21C800, 0x7EA1A800, 0x7EA1B800,
                0x5EA0C800, 0x5EA0D800, 0x5EA0E800, 0x7EA0C800, 0x7EA0D800,
            }) words.Add(word | type << 22 | 3);
        }
        uint[] code = [.. words];
        using var pair = new Pair(code);
        for (int at = 0; at < code.Length; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            foreach (uint fpcr in Fpcrs)
                foreach (uint fpsr in Fpsrs)
                {
                    for (int a = 0; a < Count(dbl); a++) pair.Run(at, Low(dbl, a), 0xA0A0A0A0A0A0A0A0, 0, 0, 0, 0x1234, fpcr, fpsr, (uint)a & 15);
                    foreach (ulong integer in FpFormTests.Integers) pair.Run(at, integer, 0xA0A0A0A0A0A0A0A0, 0, 0, 0, integer, fpcr, fpsr, 5);
                }
        }
        Assert.True(pair.Cases > 50_000 && pair.InBlocks > pair.Cases / 16, $"the blocks ran {pair.InBlocks:N0} of {pair.Cases:N0} themselves");
    }

    /// <summary>
    /// SCVTF and UCVTF by the host's conversion (IlTranslator.IntToFp, which blocks and the interpreter both take
    /// with FPCR zero: the result converted back says whether it is exact) against the soft float: the bits and
    /// IXC, of integers at the tables' edges, around every power of two, around the ties of both precisions, and at random.
    /// </summary>
    [Fact]
    public void TheHostsConversionOfAnIntegerIsTheSoftFloats()
    {
        byte* regs = stackalloc byte[RegsSize];
        long cases = 0;
        void Check(ulong value)
        {
            for (int how = 0; how < 4; how++)
            {
                bool dbl = (how & 1) != 0, unsigned = (how & 2) != 0;
                new Span<byte>(regs, RegsSize).Clear();
                ulong made = IlTranslator.IntToFp(value, how, regs);
                uint fpsr = 0;
                ulong soft = SoftFloat.FromFixed(value, 64, 0, unsigned, dbl ? 64 : 32, 0, ref fpsr);
                cases++;
                if (made != soft || *(uint*)(regs + OffFpsr) != fpsr)
                    Assert.Fail($"{value:x16} {(unsigned ? "unsigned" : "signed")} to a {(dbl ? "double" : "single")}: {made:x} with FPSR {*(uint*)(regs + OffFpsr):x} by the host, {soft:x} with {fpsr:x} by the soft float");
            }
        }
        foreach (ulong value in FpFormTests.Integers) Check(value);
        for (int bit = 0; bit < 64; bit++)
            for (long delta = -300; delta <= 300; delta++)
            {
                Check((1UL << bit) + (ulong)delta);
                Check(~(1UL << bit) + (ulong)delta);
            }
        var rng = new Random(20261224);
        for (int i = 0; i < 200_000; i++)
        {
            ulong value = (ulong)rng.NextInt64(long.MinValue, long.MaxValue);
            int low = rng.Next(1, 41);
            ulong tie = (value >> low << low) + (1UL << (low - 1));
            Check(value); Check(value >> rng.Next(64)); Check(tie); Check(tie - 1); Check(tie + 1);
        }
        Assert.True(cases > 4_000_000);
    }
}
