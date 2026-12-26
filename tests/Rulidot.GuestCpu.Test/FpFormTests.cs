namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The decoded forms of scalar floating point that run by the host's arithmetic (kernel/cpu/CpuEngine.Interpreter.FpForms.cs)
/// against the path they stand before: the word interpreter (One, RareVector: ScalarFp, FpFused, Simd; SoftFloat
/// and IlTranslator's Arith, Fused, Compare, IntToFp, ToInteger). Every instruction that has such a form, one at a
/// time, over operands at the edges (zeros, subnormals, the least normal numbers, numbers that round, overflow and
/// underflow, infinities, quiet and signaling NaNs), with FPCR zero and with other rounding, flush to zero and the
/// default NaN, with FPSR clear, with IXC alone and with every flag, in each of the three loops: the whole register
/// file (the result, the other registers, FPSR), NZCV, how the run ended and what it counted are the same.
/// </summary>
public unsafe class FpFormTests
{
    private const ulong At = 0x50_0000;
    private const int OffFpcr = 268, OffFpsr = 272, RegsSize = 800;

    internal static readonly uint[] Singles =
    [
        0x00000000, 0x80000000, 0x3F800000, 0xBF800000, 0x3FC00000, 0x40400000, 0x3DCCCCCD, 0x4B800000, 0x4B800001, 0x7F7FFFFF,
        0xFF7FFFFF, 0x00800000, 0x00800001, 0x00000001, 0x007FFFFF, 0x80000001, 0x7F800000, 0xFF800000, 0x7FC00000, 0x7F800001,
        0xFFC12345, 0x0D800000, 0x0D7FFFFF, 0x1E3CE508, 0x60AD78EC, 0x7F000000, 0x3EAAAAAB, 0x4F000000, 0xCF000000, 0x4F800000,
        0x5F000000, 0xDF000000, 0x40490FDB, 0x3F000000, 0xBF000000, 0xBF7FFFFF, 0x4EFFFFFF, 0x33800000, 0x26901D7D, 0x58DE0B6B,
    ];

    internal static readonly ulong[] Doubles =
    [
        0x0000000000000000, 0x8000000000000000, 0x3FF0000000000000, 0xBFF0000000000000, 0x3FF8000000000000, 0x4008000000000000,
        0x3FB999999999999A, 0x4340000000000000, 0x4340000000000001, 0x7FEFFFFFFFFFFFFF, 0xFFEFFFFFFFFFFFFF, 0x0010000000000000,
        0x0010000000000001, 0x0000000000000001, 0x000FFFFFFFFFFFFF, 0x8000000000000001, 0x7FF0000000000000, 0xFFF0000000000000,
        0x7FF8000000000000, 0x7FF0000000000001, 0xFFF8000000012345, 0x07B0000000000000, 0x07AFFFFFFFFFFFFF, 0x16687E92154EF7AC,
        0x6974E718D7D7625A, 0x7FE0000000000000, 0x3FD5555555555555, 0x41E0000000000000, 0xC1E0000000000000, 0xC1E0000000200000,
        0xC1E0000000100000, 0x41DFFFFFFFE00000, 0x41F0000000000000, 0x41EFFFFFFFF00000, 0x43E0000000000000, 0xC3E0000000000000,
        0xC3E0000000000001, 0x400921FB54442D18, 0x3FE0000000000000, 0xBFE0000000000000, 0xBFEFFFFFFFFFFFFF, 0x41DFFFFFFFC00000,
        0x3CB0000000000000, 0x1FF0000000000000, 0x5FF0000000000000,
    ];

    internal static readonly ulong[] Integers =
    [
        0, 1, ulong.MaxValue, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x01000001, 0x01FFFFFF, 0x02000001, 0x7FFFFFFFFFFFFFFF,
        0x8000000000000000, 0x0020000000000001, 0x0020000000000000, 0x0040000000000001, 0xFFFFFFFF00000001, 0x00000001FFFFFFFF,
        123456789, 0xFFFFFF80, 0xFFFFFF7F, 0x7FFFFFC0, 0x8000000000000400, 0x7FFFFFFFFFFFFC00, 0x7FFFFFFFFFFFFE00, 0xFFFFFFFFFFFFFC00,
        0xFFFFFF0000000000, 0x0000008000000001, 0xDEADBEEF12345678,
    ];

    private static readonly uint[] Fpcrs = [0, 1 << 22, 3 << 22, 1 << 24, 1 << 25, 0x07C00000];
    private static readonly uint[] Fpsrs = [0, 0x10, 0x0800009F];

    private sealed class Machines : IDisposable
    {
        // (the first: no decoded form, every instruction from its word; then the forms as methods, the loop with its own jumps, the loop)
        public readonly TestMachine[] All =
        [
            New(0, true, true), New(-1, true, true), New(-1, true, false), New(-1, false, false),
        ];
        public readonly byte[][] Seen = new byte[4][];
        public long Cases, Ran;

        private static TestMachine New(int decodedPages, bool ownJumps, bool threaded) => new(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = decodedPages, OwnJumps = ownJumps, Threaded = threaded,
        });

        public Machines(uint[] words)
        {
            foreach (TestMachine m in All)
            {
                words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
                m.Map(At, TestMachine.SparePage, execute: true);
                Seen[Array.IndexOf(All, m)] = new byte[RegsSize];
            }
        }

        /// <summary>One instruction (rd 3, rn 0, rm 1, ra 2) in each machine from the same registers: the same in all.</summary>
        public void Run(uint[] words, int at, ulong v0, ulong v1, ulong v2, ulong x0, uint fpcr, uint fpsr, uint nzcv)
        {
            Cases++;
            (CpuExit Exit, long Used, ushort Flags) first = default;
            for (int i = 0; i < All.Length; i++)
            {
                TestMachine m = All[i];
                new Span<byte>(m.Regs, RegsSize).Clear();
                m.X(0) = x0;
                m.X(1) = 0x1111111111111111;
                m.X(3) = 0x3333333333333333;
                (m.V(0), m.V(0, 1)) = (v0, 0xA0A0A0A0A0A0A0A0);
                (m.V(1), m.V(1, 1)) = (v1, 0xA1A1A1A1A1A1A1A1);
                (m.V(2), m.V(2, 1)) = (v2, 0xA2A2A2A2A2A2A2A2);
                (m.V(3), m.V(3, 1)) = (0xD3D3D3D3D3D3D3D3, 0xE3E3E3E3E3E3E3E3);
                *(uint*)(m.Regs + OffFpcr) = fpcr;
                *(uint*)(m.Regs + OffFpsr) = fpsr;
                m.Engine.Flags = CpuEngine.FlagsFromNzcv(nzcv << 28);
                m.Pc = At + 4 * (ulong)at;
                CpuExit exit = m.Run(out long used, 1);
                var now = (exit, used, m.Engine.Flags);
                new Span<byte>(m.Regs, RegsSize).CopyTo(Seen[i]);
                if (i == 0)
                {
                    first = now;
                    if (exit == CpuExit.Stop && used == 1) Ran++;
                    continue;
                }
                if (now != first || !Seen[i].AsSpan().SequenceEqual(Seen[0]))
                {
                    int differs = 0;
                    while (differs < RegsSize && Seen[i][differs] == Seen[0][differs]) differs++;
                    Assert.Fail($"word {words[at]:x8} in loop {i}: v0 {v0:x16} v1 {v1:x16} v2 {v2:x16} x0 {x0:x16} fpcr {fpcr:x8} fpsr {fpsr:x8} nzcv {nzcv:x}: " +
                        $"{now} against {first} from the word; registers differ at byte {differs}; V3 {m.V(3):x16}:{m.V(3, 1):x16} against {BitConverter.ToUInt64(Seen[0], 288 + 48):x16}:{BitConverter.ToUInt64(Seen[0], 288 + 56):x16}, " +
                        $"X3 {m.X(3):x16} against {BitConverter.ToUInt64(Seen[0], 24):x16}, FPSR {m.Fpsr:x8} against {BitConverter.ToUInt32(Seen[0], OffFpsr):x8}");
                }
            }
        }

        public void Dispose()
        {
            foreach (TestMachine m in All) m.Dispose();
        }
    }

    private static ulong Low(bool dbl, int i) => dbl ? Doubles[i % Doubles.Length] : 0xC0FFEE0000000000 | Singles[i % Singles.Length];
    private static int Count(bool dbl) => dbl ? Doubles.Length : Singles.Length;

    [Fact]
    public void TwoOperandsAndComparisonsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        List<uint> words = [];
        foreach (uint type in new uint[] { 0, 1 })
        {
            // FMUL, FDIV, FADD, FSUB, and FMAX and FNMUL (no forms of their own)
            foreach (uint opcode in new uint[] { 0, 1, 2, 3, 4, 8 }) words.Add(0x1E200800 | type << 22 | 1 << 16 | opcode << 12 | 3);
            // FCMP, FCMPE
            words.Add(0x1E202000 | type << 22 | 1 << 16);
            words.Add(0x1E202010 | type << 22 | 1 << 16);
        }
        uint[] code = [.. words];
        using var machines = new Machines(code);
        for (int at = 0; at < code.Length; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            for (int a = 0; a < Count(dbl); a++)
                for (int b = 0; b < Count(dbl); b++)
                    foreach (uint fpcr in Fpcrs)
                        foreach (uint fpsr in Fpsrs)
                            machines.Run(code, at, Low(dbl, a), Low(dbl, b), 0, 0, fpcr, fpsr, (uint)(a + b) & 15);
        }
        Assert.True(machines.Cases > 400_000 && machines.Ran == machines.Cases, $"{machines.Ran} of {machines.Cases} ran");
    }

    [Fact]
    public void FusedMultiplyAddsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        List<uint> words = [];
        foreach (uint type in new uint[] { 0, 1 })
            foreach (uint o1 in new uint[] { 0, 1 })
                foreach (uint o0 in new uint[] { 0, 1 })
                    words.Add(0x1F000000 | type << 22 | o1 << 21 | 1 << 16 | o0 << 15 | 2 << 10 | 3);
        uint[] code = [.. words];
        using var machines = new Machines(code);
        // (every second operand of the lists, and a few more that meet: products that are exact, cancel, or are tiny)
        for (int at = 0; at < code.Length; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            int n = Count(dbl);
            for (int a = 0; a < n; a += 2)
                for (int b = 1; b < n; b += 2)
                    for (int c = 0; c < n; c += 3)
                        foreach (uint fpcr in new uint[] { 0, 3 << 22, 1 << 24 | 1 << 25 })
                            foreach (uint fpsr in new uint[] { 0, 0x10 })
                                machines.Run(code, at, Low(dbl, a), Low(dbl, b), Low(dbl, c), 0, fpcr, fpsr, (uint)(a + c) & 15);
            for (int a = 0; a < n; a++)
                foreach (uint fpsr in Fpsrs)
                {
                    machines.Run(code, at, Low(dbl, a), Low(dbl, a), Low(dbl, a), 0, 0, fpsr, 0);
                    machines.Run(code, at, Low(dbl, a), Low(dbl, 2), Low(dbl, a) ^ (dbl ? 1UL << 63 : 1UL << 31), 0, 0, fpsr, 0);
                    machines.Run(code, at, Low(dbl, a), Low(dbl, 0), Low(dbl, a), 0, 0, fpsr, 0);
                }
        }
        Assert.True(machines.Cases > 100_000 && machines.Ran == machines.Cases, $"{machines.Ran} of {machines.Cases} ran");
    }

    [Fact]
    public void OneOperandMovesSelectsAndConversionsDoWhatTheWordsDo()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        List<uint> words = [];
        foreach (uint type in new uint[] { 0, 1 })
        {
            // FCMP and FCMPE with zero; FMOV, FABS, FNEG, FSQRT, and FRINTZ (no form of its own)
            words.Add(0x1E202008 | type << 22);
            words.Add(0x1E202018 | type << 22);
            foreach (uint opcode in new uint[] { 0, 1, 2, 3, 11 }) words.Add(0x1E204000 | type << 22 | opcode << 15 | 3);
            // FMOV of immediates
            foreach (uint imm8 in new uint[] { 0x00, 0x70, 0xF0, 0x8F, 0x55, 0xFF }) words.Add(0x1E201000 | type << 22 | imm8 << 13 | 3);
            // FCVTZS and FCVTZU to W3 and X3, and FCVTNS and FCVTMU (no forms of their own)
            foreach (uint sf in new uint[] { 0, 1 })
            {
                words.Add(sf << 31 | 0x1E380003 | type << 22);
                words.Add(sf << 31 | 0x1E390003 | type << 22);
                words.Add(sf << 31 | 0x1E200003 | type << 22);
                words.Add(sf << 31 | 0x1E310003 | type << 22);
                // SCVTF and UCVTF from W0 and X0
                words.Add(sf << 31 | 0x1E220003 | type << 22);
                words.Add(sf << 31 | 0x1E230003 | type << 22);
            }
            // SCVTF and UCVTF of the scalars of AdvSIMD
            words.Add(0x5E21D803 | type << 22);
            words.Add(0x7E21D803 | type << 22);
        }
        // FMOV V3.D[1], X0; FMOV D3, XZR; FMOV S3, WZR; FMOV D3, X0; FMOV X3, V0.D[1]
        words.AddRange([0x9EAF0003, 0x9E6703E3, 0x1E2703E3, 0x9E670003, 0x9EAE0003]);
        int selects = words.Count;
        // FCSEL by every condition
        foreach (uint type in new uint[] { 0, 1 })
            for (uint cond = 0; cond < 16; cond++) words.Add(0x1E200C00 | type << 22 | 1 << 16 | cond << 12 | 3);
        uint[] code = [.. words];
        using var machines = new Machines(code);
        for (int at = 0; at < selects; at++)
        {
            bool dbl = (code[at] & 1 << 22) != 0;
            foreach (uint fpcr in Fpcrs)
                foreach (uint fpsr in Fpsrs)
                {
                    for (int a = 0; a < Count(dbl); a++) machines.Run(code, at, Low(dbl, a), 0, 0, 0x1234, fpcr, fpsr, (uint)a & 15);
                    for (int a = 0; a < Integers.Length; a++) machines.Run(code, at, Integers[a], 0, 0, Integers[a], fpcr, fpsr, (uint)a & 15);
                }
        }
        for (int at = selects; at < code.Length; at++)
            for (uint nzcv = 0; nzcv < 16; nzcv++)
                foreach (uint fpcr in new uint[] { 0, 1 << 25 })
                    for (int a = 0; a < 6; a++)
                        machines.Run(code, at, Low(true, 3 + 5 * a) ^ 0x00FF000000000000, Low(true, 4 + 3 * a), 0, 0, fpcr, 0, nzcv);
        Assert.True(machines.Cases > 50_000 && machines.Ran == machines.Cases, $"{machines.Ran} of {machines.Cases} ran");
    }
}
