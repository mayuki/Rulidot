// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot.GuestCpu.Test;

/// <summary>
/// AdvSIMD computed whole by the host's vectors (kernel/cpu/CpuEngine.Interpreter.SimdWhole.cs, the form
/// Kind.VecWhole) against what it stands before: the word interpreter, which computes every instruction lane by lane
/// (One, RareVector, Simd; SoftFloat for the floating point). Every word of the classes the form takes
/// instructions from (with every opcode, size and immediate, so the words next to them too, and the words that are
/// no instruction), one at a time, over lanes at the edges of each width, in each of the three loops: the whole
/// register file (the result, the other registers, FPSR with QC and the floating-point flags), NZCV, how the run
/// ended and what it counted are the same.
/// </summary>
public unsafe class VecWholeTests
{
    private const ulong At = 0x50_0000;
    private const int OffFpcr = 268, OffFpsr = 272, OffV = 288, RegsSize = 800, CodePages = 4, PageWords = 1024;

    /// <summary>The registers an instruction of the tests starts from: V0 to V2 and V3 (Rn, Rm, the tables' second; Rd), X0, FPCR and FPSR.</summary>
    private struct Start
    {
        public ulong N0, N1, M0, M1, T0, T1, D0, D1, X0;
        public uint Fpcr, Fpsr;
    }

    private sealed class Machines : IDisposable
    {
        // (the first: no decoded form, every instruction from its word; then the forms as methods, the loop with its own jumps, the loop)
        public readonly TestMachine[] All =
        [
            New(0, true, true), New(-1, true, true), New(-1, true, false), New(-1, false, false),
        ];
        private readonly byte[][] _seen = new byte[4][];
        private readonly byte[] _rest = new byte[RegsSize];
        private readonly uint[] _words;
        public long Cases, Ran;

        private static TestMachine New(int decodedPages, bool ownJumps, bool threaded) => new(new CpuEngineOptions
        {
            Backend = CpuBackend.None, Complete = true, SvcExits = true, DecodedPages = decodedPages, OwnJumps = ownJumps, Threaded = threaded,
        });

        public Machines(uint[] words)
        {
            Assert.True(words.Length <= CodePages * PageWords, "more words than the machines have pages for");
            _words = words;
            for (int i = 0; i < All.Length; i++)
            {
                TestMachine m = All[i];
                words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
                for (int page = 0; page < CodePages; page++) m.Map(At + (ulong)page * 4096, TestMachine.SparePage + page, execute: true);
                _seen[i] = new byte[RegsSize];
            }
            // What the registers that a case does not set hold: the same in every case, and no two bytes of a register alike
            var random = new Random(20261224);
            random.NextBytes(_rest);
        }

        /// <summary>One instruction in each machine from the same registers: the same in all. True: it ran (it is an instruction).</summary>
        public bool Run(int at, in Start start, uint nzcv = 0)
        {
            Cases++;
            (CpuExit Exit, long Used, ushort Flags) first = default;
            for (int i = 0; i < All.Length; i++)
            {
                TestMachine m = All[i];
                new Span<byte>(m.Regs, RegsSize).Clear();
                _rest.AsSpan(OffV, 32 * 16).CopyTo(new Span<byte>(m.Regs + OffV, 32 * 16));
                m.X(0) = start.X0;
                m.X(1) = 0x1111111111111111;
                m.X(3) = 0x3333333333333333;
                (m.V(0), m.V(0, 1)) = (start.N0, start.N1);
                (m.V(1), m.V(1, 1)) = (start.M0, start.M1);
                (m.V(2), m.V(2, 1)) = (start.T0, start.T1);
                (m.V(3), m.V(3, 1)) = (start.D0, start.D1);
                *(uint*)(m.Regs + OffFpcr) = start.Fpcr;
                *(uint*)(m.Regs + OffFpsr) = start.Fpsr;
                m.Engine.Flags = CpuEngine.FlagsFromNzcv(nzcv << 28);
                m.Pc = At + 4 * (ulong)at;
                CpuExit exit = m.Run(out long used, 1);
                var now = (exit, used, m.Engine.Flags);
                new Span<byte>(m.Regs, RegsSize).CopyTo(_seen[i]);
                if (i == 0)
                {
                    first = now;
                    continue;
                }
                if (now != first || !_seen[i].AsSpan().SequenceEqual(_seen[0]))
                {
                    int differs = 0;
                    while (differs < RegsSize && _seen[i][differs] == _seen[0][differs]) differs++;
                    Assert.Fail($"word {_words[at]:x8} (form {CpuEngine.WholeKind(_words[at])}) in loop {i}: V0 {start.N1:x16}:{start.N0:x16} V1 {start.M1:x16}:{start.M0:x16} V2 {start.T1:x16}:{start.T0:x16} " +
                        $"V3 {start.D1:x16}:{start.D0:x16} x0 {start.X0:x16} fpcr {start.Fpcr:x8} fpsr {start.Fpsr:x8}: {now} against {first} from the word; registers differ at byte {differs}; " +
                        $"V3 {m.V(3, 1):x16}:{m.V(3):x16} against {BitConverter.ToUInt64(_seen[0], OffV + 56):x16}:{BitConverter.ToUInt64(_seen[0], OffV + 48):x16}, " +
                        $"X3 {m.X(3):x16} against {BitConverter.ToUInt64(_seen[0], 24):x16}, FPSR {m.Fpsr:x8} against {BitConverter.ToUInt32(_seen[0], OffFpsr):x8}");
                }
            }
            bool ran = first.Exit == CpuExit.Stop && first.Used == 1;
            if (ran) Ran++;
            return ran;
        }

        public void Dispose()
        {
            foreach (TestMachine m in All) m.Dispose();
        }
    }

    // ---- the lanes ----

    /// <summary>The numbers at the edges of a width: zero, the least and the greatest with a sign and without, their neighbours, one of each sign from the middle.</summary>
    private static ulong[] Edges(int size)
    {
        int bits = 8 << size;
        ulong mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1, top = 1UL << (bits - 1);
        return [0, 1, mask, top, top - 1, top + 1, mask - 1, 0x2B3C4D5E6F708192 & (top - 1), (0xC7D6E5F4A3B2C1D0 | top) & mask, 2];
    }

    private static ulong Lanes(int size, Func<int, ulong> lane)
    {
        ulong v = 0;
        int bits = 8 << size;
        for (int i = 0; i < 64 / bits; i++) v |= (lane(i) & (bits == 64 ? ulong.MaxValue : (1UL << bits) - 1)) << (i * bits);
        return v;
    }

    /// <summary>
    /// Registers whose lanes of one width are at its edges, so that every pair of edges meets in a lane of Vn and
    /// Vm (and each with a few of Vd's); then registers of any bits.
    /// </summary>
    private static List<Start> IntegerStarts()
    {
        List<Start> starts = [];
        for (int size = 0; size < 4; size++)
        {
            ulong[] e = Edges(size);
            int lanes = 16 >> size, k = e.Length;
            // (lane i of Vn has edge i + j, of Vm edge i + j + r ... : over j and r every pair)
            for (int r = 0; r < k; r++)
                for (int j = 0; j < k; j += lanes)
                {
                    int rr = r, jj = j;
                    starts.Add(new Start
                    {
                        N0 = Lanes(size, i => e[(i + jj) % k]), N1 = Lanes(size, i => e[(i + lanes / 2 + jj) % k]),
                        M0 = Lanes(size, i => e[(i + jj + rr) % k]), M1 = Lanes(size, i => e[(i + lanes / 2 + jj + rr) % k]),
                        T0 = Lanes(size, i => e[(3 * i + rr) % k]), T1 = Lanes(size, i => e[(3 * i + jj + 1) % k]),
                        D0 = Lanes(size, i => e[(7 * i + jj + 2 * rr + 3) % k]), D1 = Lanes(size, i => e[(7 * i + rr + 5) % k]),
                        X0 = size == 3 ? e[(rr + jj) % k] : e[(rr + jj) % k] | 0xA5A5A5A5UL << 32,
                        Fpsr = (rr & 1) != 0 ? 0x08000000u : 0,
                    });
                }
        }
        var random = new Random(24122026);
        for (int i = 0; i < 12; i++)
        {
            starts.Add(new Start
            {
                N0 = (ulong)random.NextInt64(), N1 = (ulong)random.NextInt64() << 1, M0 = (ulong)random.NextInt64() << 1 | 1, M1 = (ulong)random.NextInt64(),
                T0 = (ulong)random.NextInt64(), T1 = (ulong)random.NextInt64() << 1, D0 = (ulong)random.NextInt64(), D1 = (ulong)random.NextInt64() << 1,
                X0 = (ulong)random.NextInt64() << 1,
            });
        }
        // Indices for the tables in Vm: inside one register, inside four, outside
        starts.Add(new Start { N0 = 0x0706050403020100, N1 = 0x0F0E0D0C0B0A0908, M0 = 0x1F10201100400F3F, M1 = 0xFF80413E2F1E0D30, D0 = 0xD0D1D2D3D4D5D6D7, D1 = 0xD8D9DADBDCDDDEDF });
        starts.Add(new Start { N0 = 0x8877665544332211, N1 = 0x00FFEEDDCCBBAA99, M0 = 0x0001020304050607, M1 = 0x08090A0B0C0D0E0F, D0 = 0x0123456789ABCDEF, D1 = 0xFEDCBA9876543210 });
        return starts;
    }

    private void Sweep(List<uint> words, List<Start> starts, long least, Func<uint, bool>? every = null)
    {
        long cases = 0, ran = 0;
        var forms = new HashSet<uint>();
        for (int from = 0; from < words.Count; from += CodePages * PageWords)
        {
            uint[] code = [.. words.Skip(from).Take(CodePages * PageWords)];
            using var machines = new Machines(code);
            for (int at = 0; at < code.Length; at++)
            {
                bool instruction = false;
                foreach (Start start in starts) instruction = machines.Run(at, start);
                if (instruction && CpuEngine.WholeKind(code[at]) != 0) forms.Add(code[at]);
                // (a word the form takes is an instruction: it never leaves one to the helper that the helper does not run)
                if (!instruction) Assert.True(CpuEngine.WholeKind(code[at]) == 0, $"word {code[at]:x8} has a form and is no instruction");
                if (every != null && every(code[at])) Assert.True(CpuEngine.WholeKind(code[at]) != 0, $"word {code[at]:x8} has no form");
            }
            cases += machines.Cases;
            ran += machines.Ran;
        }
        Assert.True(forms.Count >= least, $"{forms.Count} words with a form of {words.Count} ({ran} of {cases} cases ran)");
    }

    // ---- the integer instructions ----

    /// <summary>Skips where the engine does not run, and where RULIDOT_CPU_VEC_FORMS=0 leaves no instruction the form.</summary>
    private static void SkipUnlessTheFormIsOn()
    {
        Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
        Assert.SkipUnless(CpuEngine.WholeKind(0x6F00E400) != 0, "RULIDOT_CPU_VEC_FORMS=0 turns the form off");   // MOVI V0.2D, #0
    }

    [Fact]
    public void CopiesExtractsTablesAndPermutesDoWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        // DUP, INS, SMOV, UMOV: 0 Q op 01110000 imm5 0 imm4 1 Rn Rd, with every imm5 and imm4; from V0 or X0 into V3 or X3
        for (uint q = 0; q < 2; q++)
            for (uint op = 0; op < 2; op++)
                for (uint imm5 = 0; imm5 < 32; imm5++)
                    for (uint imm4 = 0; imm4 < 16; imm4++)
                        words.Add(0x0E000400 | q << 30 | op << 29 | imm5 << 16 | imm4 << 11 | 3);
        for (uint imm5 = 0; imm5 < 32; imm5++)
        {
            // MOV of an element to a scalar; then into the register it comes from, from XZR, and to XZR
            words.Add(0x5E000400 | imm5 << 16 | 3);
            words.Add(0x5E000400 | imm5 << 16);
            words.Add(0x6E000400 | imm5 << 16 | (imm5 & 14) << 11);
            words.Add(0x4E000C00 | imm5 << 16 | 31 << 5 | 3);
            words.Add(0x4E001C00 | imm5 << 16 | 31 << 5 | 3);
            words.Add(0x4E003C00 | imm5 << 16 | 31);
            words.Add(0x0E002C00 | imm5 << 16 | 31);
        }
        // EXT from every position; TBL and TBX of one to four registers (from V0 on, and from V30 on around to V1)
        for (uint q = 0; q < 2; q++)
        {
            for (uint at = 0; at < 16; at++) words.Add(0x2E000000 | q << 30 | 1 << 16 | at << 11 | 3);
            for (uint length = 0; length < 4; length++)
                for (uint keep = 0; keep < 2; keep++)
                {
                    words.Add(0x0E000000 | q << 30 | 1 << 16 | length << 13 | keep << 12 | 3);
                    words.Add(0x0E000000 | q << 30 | 1 << 16 | length << 13 | keep << 12 | 30 << 5 | 3);
                    words.Add(0x0E000000 | q << 30 | 1 << 16 | length << 13 | keep << 12 | 1);
                }
            // UZP1, TRN1, ZIP1, UZP2, TRN2, ZIP2 (and the two opcodes that are none), of every size
            for (uint size = 0; size < 4; size++)
                for (uint opcode = 0; opcode < 8; opcode++)
                {
                    words.Add(0x0E000800 | q << 30 | size << 22 | 1 << 16 | opcode << 12 | 3);
                    words.Add(0x0E000800 | q << 30 | size << 22 | opcode << 12 | 3);
                }
        }
        Sweep(words, IntegerStarts(), 500);
    }

    [Fact]
    public void ImmediatesDoWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        // MOVI, MVNI, ORR, BIC, FMOV: 0 Q op 0111100000 abc cmode 0 1 defgh Rd
        foreach (uint imm8 in new uint[] { 0x00, 0x01, 0x55, 0x70, 0x80, 0xAA, 0xC3, 0xFF })
            for (uint q = 0; q < 2; q++)
                for (uint op = 0; op < 2; op++)
                    for (uint cmode = 0; cmode < 16; cmode++)
                        for (uint o2 = 0; o2 < 2; o2++)
                            words.Add(0x0F000400 | q << 30 | op << 29 | (imm8 >> 5) << 16 | cmode << 12 | o2 << 11 | (imm8 & 31) << 5 | 3);
        List<Start> starts = IntegerStarts();
        Sweep(words, starts.GetRange(starts.Count - 14, 14), 480, w => (w & 1 << 11) == 0 && (w & 0x6000F000) != 0x2000F000);
    }

    [Fact]
    public void ThreeRegistersDoWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        for (uint u = 0; u < 2; u++)
            for (uint size = 0; size < 4; size++)
            {
                for (uint opcode = 0; opcode < 32; opcode++)
                {
                    // Of one arrangement (0 Q U 01110 size 1 Rm opcode 1 Rn Rd), and the scalars
                    words.Add(0x0E200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11 | 3);
                    words.Add(0x4E200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11 | 3);
                    words.Add(0x5E200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11 | 3);
                    // (the result into a source)
                    words.Add(0x4E200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11);
                    words.Add(0x4E200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11 | 1);
                }
                for (uint opcode = 0; opcode < 16; opcode++)
                {
                    // A result or a source of twice the width (0 Q U 01110 size 1 Rm opcode 00 Rn Rd)
                    words.Add(0x0E200000 | u << 29 | size << 22 | 1 << 16 | opcode << 12 | 3);
                    words.Add(0x4E200000 | u << 29 | size << 22 | 1 << 16 | opcode << 12 | 3);
                    words.Add(0x5E200000 | u << 29 | size << 22 | 1 << 16 | opcode << 12 | 3);
                    words.Add(0x4E200000 | u << 29 | size << 22 | 1 << 16 | opcode << 12);
                    words.Add(0x0E200000 | u << 29 | size << 22 | 1 << 16 | opcode << 12 | 1);
                }
            }
        Sweep(words, IntegerStarts(), 300);
    }

    [Fact]
    public void TwoRegistersAndAcrossLanesDoWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        for (uint u = 0; u < 2; u++)
            for (uint size = 0; size < 4; size++)
                for (uint opcode = 0; opcode < 32; opcode++)
                {
                    // Two registers (0 Q U 01110 size 10000 opcode 10 Rn Rd), across the lanes (size 11000 opcode 10), and the scalars of both
                    foreach (uint kind in new uint[] { 0x0E200800, 0x4E200800, 0x5E200800, 0x0E300800, 0x4E300800, 0x5E300800 })
                    {
                        words.Add(kind | u << 29 | size << 22 | opcode << 12 | 3);
                        words.Add(kind | u << 29 | size << 22 | opcode << 12);
                    }
                }
        Sweep(words, IntegerStarts(), 150);
    }

    [Fact]
    public void ByElementDoesWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        // 0 Q U 01111 size L M Rm opcode H 0 Rn Rd, and the scalars: with every index, by V1 (of words also V17)
        for (uint u = 0; u < 2; u++)
            for (uint size = 0; size < 4; size++)
                for (uint opcode = 0; opcode < 16; opcode++)
                    for (uint hlm = 0; hlm < 8; hlm++)
                        foreach (uint kind in new uint[] { 0x0F000000, 0x4F000000, 0x5F000000 })
                            words.Add(kind | u << 29 | size << 22 | (hlm & 2) << 20 | (hlm & 1) << 20 | 1 << 16 | opcode << 12 | (hlm & 4) << 9 | 3);
        Sweep(words, IntegerStarts(), 250);
    }

    [Fact]
    public void ShiftsByAnImmediateDoWhatTheWordsDo()
    {
        SkipUnlessTheFormIsOn();
        List<uint> words = [];
        // 0 Q U 011110 immh immb opcode 1 Rn Rd, and the scalars: every count of every width for the opcodes that
        // have a form, and for the others the counts at the ends of each width
        for (uint u = 0; u < 2; u++)
            for (uint opcode = 0; opcode < 32; opcode++)
                for (uint amount = 8; amount < 128; amount++)
                {
                    int bits = 8 << (31 - System.Numerics.BitOperations.LeadingZeroCount(amount >> 3)), by = (int)amount - bits;
                    bool has = opcode is 0 or 2 or 4 or 6 or 8 or 10 or 16 or 17 or 20;
                    if (!has && by != 0 && by != 1 && by != bits / 2 && by != bits - 1) continue;
                    words.Add(0x0F000400 | u << 29 | amount << 16 | opcode << 11 | 3);
                    words.Add(0x4F000400 | u << 29 | amount << 16 | opcode << 11 | 3);
                    words.Add(0x5F000400 | u << 29 | amount << 16 | opcode << 11 | 3);
                    if (has && (by == 0 || by == bits - 1)) words.Add(0x4F000400 | u << 29 | amount << 16 | opcode << 11);
                }
        List<Start> starts = IntegerStarts();
        // (every third of the registers at the edges, and those of any bits)
        List<Start> some = [.. starts.Where((_, i) => i % 3 == 0 || i >= starts.Count - 14)];
        Sweep(words, some, 3000);
    }

    // ---- floating point ----

    // Numbers that the host's arithmetic runs (normal, with results that are), and the others: zeros, the least
    // normal numbers and subnormal ones, the greatest, infinities, quiet and signaling NaNs, the bounds of what a
    // product may be (2^-100, 2^-900), of the integers' ranges, and numbers whose products and sums overflow or are tiny
    private static readonly uint[] NiceSingles =
    [
        0x3F800000, 0x3FC00000, 0x40400000, 0x3DCCCCCD, 0x4B800000, 0x4B800001, 0x3EAAAAAB, 0xBF800000, 0x40490FDB, 0x3F000000,
        0xBF000000, 0x501502F9, 0x3A800000, 0xC0E80000, 0x42C80000, 0x1E3CE508, 0x60AD78EC,
    ];

    private static readonly uint[] OtherSingles =
    [
        0x00000000, 0x80000000, 0x00800000, 0x00800001, 0x00000001, 0x007FFFFF, 0x80000001, 0x7F7FFFFF, 0xFF7FFFFF, 0x7F800000,
        0xFF800000, 0x7FC00000, 0x7F800001, 0xFFC12345, 0x0D800000, 0x0D7FFFFF, 0x7F000000, 0x4F000000, 0xCF000000, 0x4F800000,
        0x5F000000, 0x4EFFFFFF, 0xBF7FFFFF, 0x33800000, 0x26901D7D, 0x58DE0B6B,
    ];

    private static readonly ulong[] NiceDoubles =
    [
        0x3FF0000000000000, 0x3FF8000000000000, 0x4008000000000000, 0x3FB999999999999A, 0x4340000000000000, 0x4340000000000001,
        0x3FD5555555555555, 0xBFF0000000000000, 0x400921FB54442D18, 0x3FE0000000000000, 0xBFE0000000000000, 0x4202A05F20000000,
        0x3F50000000000000, 0xC01D000000000000, 0x4059000000000000, 0x16687E92154EF7AC, 0x6974E718D7D7625A,
    ];

    private static readonly ulong[] OtherDoubles =
    [
        0x0000000000000000, 0x8000000000000000, 0x0010000000000000, 0x0010000000000001, 0x0000000000000001, 0x000FFFFFFFFFFFFF,
        0x8000000000000001, 0x7FEFFFFFFFFFFFFF, 0xFFEFFFFFFFFFFFFF, 0x7FF0000000000000, 0xFFF0000000000000, 0x7FF8000000000000,
        0x7FF0000000000001, 0xFFF8000000012345, 0x07B0000000000000, 0x07AFFFFFFFFFFFFF, 0x7FE0000000000000, 0x41E0000000000000,
        0xC1E0000000000000, 0x41F0000000000000, 0x43E0000000000000, 0xC3E0000000000000, 0xC3E0000000000001, 0x41DFFFFFFFC00000,
        0xBFEFFFFFFFFFFFFF, 0x3CB0000000000000, 0x1FF0000000000000, 0x5FF0000000000000,
    ];

    // Integers that a single or a double holds, and that round on the way: at ties, beside them, at the ends of the ranges
    private static readonly uint[] Integers32 =
    [
        0, 1, 0xFFFFFFFF, 0x7FFFFFFF, 0x80000000, 0x01000000, 0x01000001, 0x01000002, 0x01000003, 0xFFFFFF80, 0xFFFFFF7F, 0x00FFFFFF,
        0x80000080, 0x80000081, 0x7FFFFFC0, 0x7FFFFFBF, 123456789, 0xFF000001, 0xFEFFFFFF, 0x80000040,
    ];

    private static readonly ulong[] Integers64 =
    [
        0, 1, ulong.MaxValue, 0x7FFFFFFFFFFFFFFF, 0x8000000000000000, 0x0020000000000000, 0x0020000000000001, 0x0020000000000002,
        0x0020000000000003, 0x0040000000000001, 0xFFFFFFFFFFFFFC00, 0x7FFFFFFFFFFFFC00, 0x7FFFFFFFFFFFFE00, 0x8000000000000400,
        0x8000000000000401, 0xFFE0000000000001, 123456789, 0x00000001FFFFFFFF, 0xFFFFFFFF00000001, 0xDEADBEEF12345678,
    ];

    // FPCR and FPSR: the default and clear, IXC alone, every flag; other rounding, flush to zero, the default NaN
    private static readonly (uint Fpcr, uint Fpsr)[] States = [(0, 0), (0, 0x10), (0, 0x0800009F), (1 << 22, 0x10), (1 << 24, 0), (1 << 25 | 3 << 22, 0x10)];

    private static ulong Pair(uint low, uint high) => low | (ulong)high << 32;

    /// <summary>
    /// The registers of the floating-point tests, of singles or of doubles: lanes of numbers the host runs, in every
    /// state of FPCR and FPSR; the same with one lane of one register another kind of number, at every place; two such
    /// numbers in a lane of Vn and Vm; integers for the conversions.
    /// </summary>
    private static List<Start> FpStarts(bool dbl)
    {
        int lanes = dbl ? 2 : 4, nice = dbl ? NiceDoubles.Length : NiceSingles.Length, others = dbl ? OtherDoubles.Length : OtherSingles.Length;
        ulong Nice(int i) => dbl ? NiceDoubles[i % nice] : NiceSingles[i % nice];
        ulong Other(int i) => dbl ? OtherDoubles[i] : OtherSingles[i];
        // (a register: its lanes by a function, one of them replaced)
        (ulong, ulong) Register(Func<int, ulong> lane, int place = -1, ulong other = 0)
        {
            ulong At(int i) => i == place ? other : lane(i);
            return dbl ? (At(0), At(1)) : (Pair((uint)At(0), (uint)At(1)), Pair((uint)At(2), (uint)At(3)));
        }
        Start Made(int r, int which = -1, int place = -1, ulong other = 0, ulong second = 0, bool both = false)
        {
            var start = new Start { X0 = 0x1234 };
            (start.N0, start.N1) = Register(i => Nice(i + r), which == 0 || both ? place : -1, other);
            (start.M0, start.M1) = Register(i => Nice(2 * i + 3 * r + 1), which == 1 || both ? place : -1, both ? second : other);
            (start.D0, start.D1) = Register(i => Nice(3 * i + r + 2), which == 2 ? place : -1, other);
            (start.T0, start.T1) = Register(i => Nice(5 * i + r + 3));
            return start;
        }
        List<Start> starts = [];
        void Add(Start start, int states)
        {
            for (int i = 0; i < states; i++) starts.Add(start with { Fpcr = States[i].Fpcr, Fpsr = States[i].Fpsr });
        }
        for (int r = 0; r < nice; r++) Add(Made(r), States.Length);
        for (int o = 0; o < others; o++)
            for (int place = 0; place < lanes; place++)
                for (int which = 0; which < 3; which++)
                    Add(Made(o, which, place, Other(o)), 4);
        for (int a = 0; a < others; a++)
            for (int b = 0; b < others; b++)
                Add(Made(a + b, place: 1, other: Other(a), second: Other(b), both: true), 2);
        int integers = dbl ? Integers64.Length : Integers32.Length;
        for (int r = 0; r < integers; r++)
        {
            int rr = r;
            Start start = Made(r);
            (start.N0, start.N1) = Register(i => dbl ? Integers64[(i + rr) % integers] : Integers32[(i + rr) % integers]);
            Add(start, 4);
            // (and integers that every lane converts exactly)
            (start.N0, start.N1) = Register(i => dbl ? (ulong)(long)(1000 * (i - rr)) : (uint)(1000 * (i - rr)));
            Add(start, 2);
        }
        return starts;
    }

    private static List<uint> FpWords()
    {
        List<uint> words = [];
        for (uint u = 0; u < 2; u++)
            for (uint size = 0; size < 4; size++)
                foreach (uint q in new uint[] { 0x0E000000, 0x4E000000, 0x5E000000 })
                {
                    // Three registers: opcodes 24 to 31 (FMAXNM, FMLA, FADD, FMULX, FCMEQ, FMAX, FRECPS and their kin by U and bit 23)
                    for (uint opcode = 24; opcode < 32; opcode++) words.Add(q | 0x00200400 | u << 29 | size << 22 | 1 << 16 | opcode << 11 | 3);
                    // Two registers: the compares with zero, FABS, FNEG, the conversions, the roundings, FSQRT and the estimates; FMAXV and its kin
                    for (uint opcode = 12; opcode < 32; opcode++)
                    {
                        if (opcode is > 15 and < 22) continue;
                        words.Add(q | 0x00200800 | u << 29 | size << 22 | opcode << 12 | 3);
                        if (opcode is 12 or 13 or 15) words.Add(q | 0x00300800 | u << 29 | size << 22 | opcode << 12 | 3);
                    }
                    // By an element: FMLA, FMLS, FMUL, FMULX with every index
                    if (size >= 2)
                        foreach (uint opcode in new uint[] { 1, 5, 9 })
                            for (uint hl = 0; hl < 4; hl++)
                                words.Add(q | 0x01000000 | u << 29 | size << 22 | (hl & 1) << 21 | 1 << 16 | opcode << 12 | (hl & 2) << 10 | 3);
                }
        // (the result into a source: FMLA V0, V0, V1; FADD V1, V0, V1; FADDP V0, V0, V0)
        words.AddRange([0x4E21CC00, 0x4E61CC00, 0x4E21D401, 0x4E61D401, 0x6E20D400, 0x6E60D400, 0x0E21CC00, 0x2E20D400]);
        return words;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatingPointDoesWhatTheWordsDo(bool dbl)
    {
        SkipUnlessTheFormIsOn();
        // (bit 22 is the width in every one of these classes)
        List<uint> words = [.. FpWords().Where(w => ((w & 1 << 22) != 0) == dbl)];
        Sweep(words, FpStarts(dbl), dbl ? 37 : 85);
    }

    [Fact]
    public void TheHostsArithmeticRunsTheLanesThatMeetItsConditionsAndNoOthers()
    {
        SkipUnlessTheFormIsOn();
        // The form itself, without a loop: of numbers the host runs it does the instruction while FPSR has IXC (and
        // while it is clear what is exact); with FPCR set, or a NaN in a lane that takes part, it leaves it
        (string Name, uint Word)[] words =
        [
            ("fadd v3.4s, v0.4s, v1.4s", 0x4E21D403), ("fsub v3.4s, v0.4s, v1.4s", 0x4EA1D403), ("fmul v3.4s, v0.4s, v1.4s", 0x6E21DC03),
            ("fdiv v3.4s, v0.4s, v1.4s", 0x6E21FC03), ("fmla v3.4s, v0.4s, v1.4s", 0x4E21CC03), ("fmls v3.4s, v0.4s, v1.4s", 0x4EA1CC03),
            ("fcmeq v3.4s, v0.4s, v1.4s", 0x4E21E403), ("fcmge v3.4s, v0.4s, v1.4s", 0x6E21E403), ("fcmgt v3.4s, v0.4s, v1.4s", 0x6EA1E403),
            ("facgt v3.4s, v0.4s, v1.4s", 0x6EA1EC03), ("fmax v3.4s, v0.4s, v1.4s", 0x4E21F403), ("fmin v3.4s, v0.4s, v1.4s", 0x4EA1F403),
            ("fmaxnm v3.4s, v0.4s, v1.4s", 0x4E21C403), ("faddp v3.4s, v0.4s, v1.4s", 0x6E21D403), ("fsqrt v3.4s, v0.4s", 0x6EA1F803),
            ("fcmgt v3.4s, v0.4s, #0.0", 0x4EA0C803), ("fcmle v3.4s, v0.4s, #0.0", 0x6EA0D803), ("fmul v3.4s, v0.4s, v1.s[3]", 0x4FA19803),
            ("fmla v3.4s, v0.4s, v1.s[1]", 0x4FA11003), ("fmls v3.4s, v0.4s, v1.s[2]", 0x4F815803), ("fadd v3.2s, v0.2s, v1.2s", 0x0E21D403),
            ("fmul v3.2s, v0.2s, v1.2s", 0x2E21DC03), ("fmla v3.2s, v0.2s, v1.2s", 0x0E21CC03), ("fadd v3.2d, v0.2d, v1.2d", 0x4E61D403),
            ("fmul v3.2d, v0.2d, v1.2d", 0x6E61DC03), ("fdiv v3.2d, v0.2d, v1.2d", 0x6E61FC03), ("fmla v3.2d, v0.2d, v1.2d", 0x4E61CC03),
            ("fcmgt v3.2d, v0.2d, v1.2d", 0x6EE1E403), ("fmax v3.2d, v0.2d, v1.2d", 0x4E61F403), ("fsqrt v3.2d, v0.2d", 0x6EE1F803),
            ("fmul v3.2d, v0.2d, v1.d[1]", 0x4FC19803), ("fmla v3.2d, v0.2d, v1.d[0]", 0x4FC11003), ("faddp v3.2d, v0.2d, v1.2d", 0x6E61D403),
        ];
        byte* regs = stackalloc byte[RegsSize];
        foreach ((string name, uint word) in words)
        {
            bool dbl = (word & 1 << 22) != 0, half = (word & 1 << 30) == 0;
            Assert.True(CpuEngine.WholeKind(word) != 0, $"{name} has no form");
            // V0 = 1.5, 3, 0.1, 16777216; V1 = 3, 1.5, 1/3, 1; V3 = 0.5, -1, pi, 100 (of doubles the first two of each)
            void Set(uint fpcr, uint fpsr, ulong nan = 0)
            {
                new Span<byte>(regs, RegsSize).Clear();
                ulong* v = (ulong*)(regs + OffV);
                if (dbl) (v[0], v[1], v[2], v[3], v[6], v[7]) = (NiceDoubles[1], NiceDoubles[2], NiceDoubles[2], NiceDoubles[1], NiceDoubles[9], NiceDoubles[7]);
                else
                {
                    (v[0], v[1]) = (Pair(NiceSingles[1], NiceSingles[2]), Pair(NiceSingles[3], NiceSingles[4]));
                    (v[2], v[3]) = (Pair(NiceSingles[2], NiceSingles[1]), Pair(NiceSingles[6], NiceSingles[0]));
                    (v[6], v[7]) = (Pair(NiceSingles[9], NiceSingles[7]), Pair(NiceSingles[8], NiceSingles[14]));
                }
                if (nan == 1) v[0] = dbl ? 0x7FF8000000000000 : Pair(NiceSingles[1], 0x7FC00000);
                // (above the two singles of a half register)
                if (nan == 2) (v[1], v[3]) = (Pair(0x7FC00000, 0x7F800001), Pair(0, 0x7F800000));
                *(uint*)(regs + OffFpcr) = fpcr;
                *(uint*)(regs + OffFpsr) = fpsr;
            }
            Set(0, 0x10);
            Assert.True(CpuEngine.TryWhole(regs, word) == true, $"{name}: not by the host although IXC is set");
            Assert.Equal(0x10u, *(uint*)(regs + OffFpsr));
            Set(1 << 22, 0x10);
            Assert.True(CpuEngine.TryWhole(regs, word) == false, $"{name}: by the host although FPCR rounds another way");
            Set(1 << 24, 0x10);
            Assert.True(CpuEngine.TryWhole(regs, word) == false, $"{name}: by the host although FPCR flushes to zero");
            Set(0, 0x10, nan: 1);
            Assert.True(CpuEngine.TryWhole(regs, word) == false, $"{name}: by the host although a lane is a NaN");
            if (half && !dbl)
            {
                Set(0, 0x10, nan: 2);
                Assert.True(CpuEngine.TryWhole(regs, word) == true, $"{name}: not by the host for what is above the two lanes that take part");
            }
        }
        // While IXC is clear: what is exact is the host's (1.5 + 3, 1.5 * 3 in every lane), what rounds is not (0.1 + 1/3)
        foreach (uint word in new uint[] { 0x4E21D403, 0x6E21DC03, 0x4E61D403, 0x6E61DC03 })
        {
            bool dbl = (word & 1 << 22) != 0;
            new Span<byte>(regs, RegsSize).Clear();
            ulong* v = (ulong*)(regs + OffV);
            (v[0], v[1]) = dbl ? (NiceDoubles[1], NiceDoubles[1]) : (Pair(NiceSingles[1], NiceSingles[1]), Pair(NiceSingles[1], NiceSingles[1]));
            (v[2], v[3]) = dbl ? (NiceDoubles[2], NiceDoubles[2]) : (Pair(NiceSingles[2], NiceSingles[2]), Pair(NiceSingles[2], NiceSingles[2]));
            Assert.True(CpuEngine.TryWhole(regs, word) == true, $"{word:x8}: an exact result is not the host's while IXC is clear");
            v[1] = dbl ? NiceDoubles[3] : Pair(NiceSingles[1], NiceSingles[3]);
            v[3] = dbl ? NiceDoubles[6] : Pair(NiceSingles[2], NiceSingles[6]);
            Assert.True(CpuEngine.TryWhole(regs, word) == false, $"{word:x8}: a result that rounds is the host's while IXC is clear");
            Assert.Equal(0u, *(uint*)(regs + OffFpsr));
        }
    }

    /// <summary>
    /// The form is the decoder's where the interpreter is the engine. As the first tier of the blocks it decodes
    /// the same words for the Vector form, unless RULIDOT_CPU_VEC_FORMS=1 asks for the form in every engine.
    /// </summary>
    [Theory]
    [InlineData(CpuBackend.None)]
    [InlineData(CpuBackend.Il)]
    [InlineData(CpuBackend.Native)]
    public void OnlyAnEngineThatMakesNoBlocksDecodesTheForm(CpuBackend backend)
    {
        SkipUnlessTheFormIsOn();
        if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks made as CIL need a 64-bit runtime that compiles dynamic methods");
        else if (backend == CpuBackend.Native) Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, where the host lets the process run it");
        using var machine = new TestMachine(backend == CpuBackend.None
            ? new CpuEngineOptions { Backend = CpuBackend.None, Complete = true }
            : new CpuEngineOptions { Backend = backend });
        bool formsHere = backend == CpuBackend.None || Environment.GetEnvironmentVariable("RULIDOT_CPU_VEC_FORMS") == "1";

        // MOVI V0.2D, #0; DUP V0.16B, W1; USHR V0.2S, V1.2S, #10; EXT V0.16B, V1.16B, V2.16B, #8; UQSUB H0, H1, H2; FADD V0.4S, V1.4S, V2.4S
        foreach (uint word in new uint[] { 0x6F00E400, 0x4E010C20, 0x2F360420, 0x6E024020, 0x7E622C20, 0x4E22D420 })
        {
            int kind = CpuEngine.WholeKind(word);
            Assert.True(kind != 0, $"word {word:x8} has no form");
            Assert.True(machine.Engine.WholeKindHere(word) == (formsHere ? kind : 0), $"word {word:x8} with {backend}: the decoder makes it {machine.Engine.WholeKindHere(word)}, the form is {kind}");
        }
        // (the classes as the tests above sweep them: a word is the form's here only where it is the form's at all, and in a first tier none is)
        int here = 0;
        for (uint rest = 0; rest < 1 << 18; rest++)
        {
            uint word = (rest & 0x7FFF) << 10 | (rest >> 15) << 28 | 0x0E000003;
            int kind = machine.Engine.WholeKindHere(word);
            if (kind == 0) continue;
            here++;
            Assert.True(formsHere && kind == CpuEngine.WholeKind(word), $"word {word:x8} with {backend}: the decoder makes it the form's {kind}, the form is {CpuEngine.WholeKind(word)}");
        }
        Assert.True(formsHere ? here > 10000 : here == 0, $"{here} words of the form with {backend}");
    }

    [Fact]
    public void EveryInstructionOfTheFormIsMetByTheseTests()
    {
        SkipUnlessTheFormIsOn();
        // (the classes as the tests above sweep them: each kind of the form's instructions has a word among them)
        var kinds = new HashSet<int>();
        for (uint rest = 0; rest < 1 << 18; rest++)
        {
            // (bits 10 to 24, and 28 to 30: scalar, U, Q; Rn 0, Rd 3)
            kinds.Add(CpuEngine.WholeKind((rest & 0x7FFF) << 10 | (rest >> 15) << 28 | 0x0E000003));
        }
        for (int kind = 1; kind <= CpuEngine.WholeLast; kind++) Assert.True(kinds.Contains(kind), $"no word of kind {kind}");
    }
}
