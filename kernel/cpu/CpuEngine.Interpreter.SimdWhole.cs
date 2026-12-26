// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rulidot.GuestCpu;

// AdvSIMD by the host's vectors, as one decoded form of the interpreter's loop (Kind.VecWhole; the op's A says
// which of the instructions below, WholeOf decides it once for a word): a register is computed whole, where
// CpuEngine.Interpreter.Simd.cs computes every instruction lane by lane on integers of 128 bits. That file stays
// what every instruction is tested against, and what runs a word that has no form here or that is not decoded
// (Rare, and the blocks' helper): nothing of it calls into this file.
//
// The integer instructions here are whole: what they compute is the lanes' result for every operand, with QC as
// the saturating ones raise it. The floating-point ones are the host's arithmetic under the conditions of the
// scalar forms (CpuEngine.Interpreter.FpForms.cs: FPCR zero, no NaN and no infinity, a result that is a normal
// number or an exact zero, and no flag raised that FPSR has not already), in every lane at once; where a lane does
// not meet them nothing is done, and the instruction is the Vector form's.
public sealed unsafe partial class CpuEngine
{
    /// <summary>The instructions of <see cref="Kind.VecWhole"/>: the op's A. From <see cref="FpAdd"/> on a form may leave its instruction to the helper.</summary>
    private enum Whole : byte
    {
        None,
        // Between elements and registers: MOV of an element to a scalar, INS of an element, DUP of an element and
        // of a general register, INS of a general register, SMOV, UMOV; EXT, TBL and TBX, the six permutes
        MovEl, InsEl, DupEl, DupX, InsX, Smov, Umov, Ext, Tbl, Uzp, Trn, Zip,
        // MOVI, MVNI and FMOV of an immediate (Imm: the 64 bits of each half; B: Rd; C: Q), ORR and BIC of one
        Imm, ImmOrr, ImmBic,
        // Three registers of one arrangement: the halving sums and difference, the saturating sums and differences
        // of vectors and of scalars, ADD, SUB and the compares of D registers, SABD and SABA, MLA and MLS, the
        // sums, maxima and minima of neighbours
        Hadd, Rhadd, Hsub, Qadd, Qsub, SatScalar, ThreeD, Abd, Aba, Mla, Pair,
        // A result of twice the width (ADDL, SUBL, ABDL, ABAL, MULL, MLAL, MLSL), a first source of it (ADDW,
        // SUBW), the high halves of a sum or a difference (ADDHN, RADDHN, SUBHN, RSUBHN)
        Long, Wide, Hn,
        // Two registers: SADDLP and its kin, CNT, NOT, the compares with zero, ABS and NEG, XTN, FABS and FNEG
        Addlp, Cnt, Not, CmpZero, AbsNeg, Xtn, FpBits,
        // One result of all the lanes: ADDV, SADDLV and UADDLV, the maxima and minima; ADDP of a D register's two
        Addv, Addlv, MaxMinV, AddpD,
        // By one element of the second register: MUL, MLA, MLS; the multiplies of twice the width
        MulEl, LongEl,
        // Shifts by an immediate: to the right (rounded or not, added or not), SRI, SHL and SLI, SHRN and RSHRN, SSHLL and USHLL
        Shr, Sri, Shl, Shrn, Shll,
        // Floating point by the host's arithmetic: FADD and FSUB, FMUL, FDIV, FMLA and FMLS, the compares, the
        // maxima and minima, FADDP, SCVTF and UCVTF, FCVTZS and FCVTZU, FSQRT, the compares with zero, FMUL and
        // FMLA and FMLS by an element
        FpAdd, FpMul, FpDiv, FpMla, FpCmp, FpMinMax, FpAddp, FpCvtIF, FpCvtFI, FpSqrt, FpCmpZero, FpMulEl, FpMlaEl,
    }

    /// <summary>Whether a decoder makes <see cref="Kind.VecWhole"/> at all (RULIDOT_CPU_VEC_FORMS=0: never, every such word is the Vector form's).</summary>
    private static readonly bool s_vecForms = Environment.GetEnvironmentVariable("RULIDOT_CPU_VEC_FORMS") != "0";

    /// <summary>RULIDOT_CPU_VEC_FORMS=1: the decoder of every engine makes the form, a first tier's too (<see cref="VecForms"/>).</summary>
    private static readonly bool s_vecFormsInEveryEngine = Environment.GetEnvironmentVariable("RULIDOT_CPU_VEC_FORMS") == "1";

    /// <summary>
    /// Whether this engine's decoder makes <see cref="Kind.VecWhole"/>: where the interpreter is the engine. As the
    /// first tier of an engine that makes blocks it runs code that is not hot yet, and the few vector
    /// instructions among it do not pay for the form's code: a runtime with a JIT compiles
    /// <see cref="WholeRun"/> for the first of them (10 KiB of machine code, 5 to 7 ms at the first tier and 25 to
    /// 40 ms optimized on the 2.1 GHz host of docs/interpreter-performance.md), which was 0.3% to 0.9% of the
    /// processor time of a process that ran a guest for six to ten seconds on machine code.
    /// </summary>
    private bool VecForms => s_vecForms && (_alone || s_vecFormsInEveryEngine);

    // ---- which instruction a word is ----

    /// <summary>
    /// What <see cref="WholeRun"/> runs a word as, or <see cref="Whole.None"/>. The classes and their conditions
    /// are <see cref="Simd"/>'s: a word that is no instruction there is none here. The op keeps the word in Imm, as
    /// <see cref="Kind.Vector"/> does, but for the immediates.
    /// </summary>
    private static Whole WholeOf(Op* op, uint w)
    {
        if (!s_vecForms) return Whole.None;
        bool scalar;
        if ((w & 0x9E000000) == 0x0E000000) scalar = false;      // 0 Q U 0111x
        else if ((w & 0xDE000000) == 0x5E000000) scalar = true;  // 01 U 1111x
        else return Whole.None;
        bool q = (w & 1 << 30) != 0, u = (w & 1 << 29) != 0;
        int size = (int)(w >> 22) & 3;
        if ((w & 1 << 24) == 0)
        {
            if ((w & 1 << 21) == 0)
            {
                if ((w & 1 << 10) != 0) return (w & 0x00E08000) == 0 ? CopyOf(w, scalar, q, u) : Whole.None;
                if (scalar || (w & 1 << 15) != 0) return Whole.None;
                // EXT (a position inside the eight bytes of a half register), TBL and TBX, the permutes
                if (u) return (w & 0x00C00000) == 0 && (q || (w & 1 << 14) == 0) ? Whole.Ext : Whole.None;
                if ((w & 1 << 11) == 0) return (w & 0x00C00000) == 0 ? Whole.Tbl : Whole.None;
                if (size == 3 && !q) return Whole.None;
                return ((w >> 12) & 3) switch { 1 => Whole.Uzp, 2 => Whole.Trn, 3 => Whole.Zip, _ => Whole.None };
            }
            if ((w & 1 << 10) != 0) return ThreeSameOf(w, scalar, q, u, size);
            if ((w & 1 << 11) == 0)
            {
                // (the saturating doubling multiplies and PMULL are the lanes')
                if (size == 3 || scalar) return Whole.None;
                return ((w >> 12) & 15) switch { 0 or 2 or 5 or 7 or 8 or 10 or 12 => Whole.Long, 1 or 3 => Whole.Wide, 4 or 6 => Whole.Hn, _ => Whole.None };
            }
            if ((w & 0x001E0000) == 0x00000000) return scalar ? Whole.None : TwoRegistersOf(w, q, u, size);
            if ((w & 0x001E0000) != 0x00100000) return Whole.None;
            int across = (int)(w >> 12) & 31;
            if (scalar) return across == 27 && !u && size == 3 ? Whole.AddpD : Whole.None;
            if (size == 3 || (size == 2 && !q)) return Whole.None;
            return across switch { 3 => Whole.Addlv, 10 or 26 => Whole.MaxMinV, 27 when !u => Whole.Addv, _ => Whole.None };
        }
        if ((w & 1 << 10) == 0) return scalar ? Whole.None : ByElementOf(w, q, u, size);
        if ((w & 1 << 23) != 0) return Whole.None;
        if ((w & 0x00780000) == 0) return scalar ? Whole.None : ImmediateOf(op, w, q);
        return ShiftOf(w, scalar, q, u);
    }

    private static Whole CopyOf(uint w, bool scalar, bool q, bool op)
    {
        int imm5 = (int)(w >> 16) & 31, imm4 = (int)(w >> 11) & 15, size = LowestSetBit(imm5);
        if (size > 3) return Whole.None;
        if (scalar) return !op && imm4 == 0 ? Whole.MovEl : Whole.None;
        if (op) return q ? Whole.InsEl : Whole.None;
        return imm4 switch
        {
            0 => size == 3 && !q ? Whole.None : Whole.DupEl,
            1 => size == 3 && !q ? Whole.None : Whole.DupX,
            3 => q ? Whole.InsX : Whole.None,
            5 => size > (q ? 2 : 1) ? Whole.None : Whole.Smov,
            7 => (q ? size != 3 : size == 3) ? Whole.None : Whole.Umov,
            _ => Whole.None,
        };
    }

    private static Whole ThreeSameOf(uint w, bool scalar, bool q, bool u, int size)
    {
        int opcode = (int)(w >> 11) & 31;
        if (opcode >= 24)
        {
            // (the scalars of these are the lanes'; bit 22 is the width here, and bit 23 the instruction's)
            if (scalar || ((w & 1 << 22) != 0 && !q)) return Whole.None;
            return ((opcode & 7) | (u ? 8 : 0) | ((w & 1 << 23) != 0 ? 16 : 0)) switch
            {
                0b00010 or 0b10010 => Whole.FpAdd,                                      // FADD, FSUB
                0b01011 => Whole.FpMul,
                0b01111 => Whole.FpDiv,
                0b00001 or 0b10001 => Whole.FpMla,                                      // FMLA, FMLS
                0b00100 or 0b01100 or 0b11100 or 0b01101 or 0b11101 => Whole.FpCmp,     // FCMEQ, FCMGE, FCMGT, FACGE, FACGT
                0b00110 or 0b10110 or 0b00000 or 0b10000 => Whole.FpMinMax,             // FMAX, FMIN, FMAXNM, FMINNM
                0b01010 => Whole.FpAddp,
                _ => Whole.None,
            };
        }
        // (ThreeSame's conditions; the logical ones, ADD and its kin of vectors are ThreeSameWhole's)
        bool with64 = opcode is 1 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 16 or 17 or 23;
        if (size == 3 && (!with64 || (!q && !scalar))) return Whole.None;
        if (opcode == 23 && u) return Whole.None;
        if (scalar)
        {
            if (opcode is 1 or 5) return Whole.SatScalar;
            return size == 3 && opcode is 6 or 7 or 16 or 17 ? Whole.ThreeD : Whole.None;
        }
        return opcode switch
        {
            0 => Whole.Hadd, 2 => Whole.Rhadd, 4 => Whole.Hsub, 1 => Whole.Qadd, 5 => Whole.Qsub,
            14 => Whole.Abd, 15 => Whole.Aba, 18 => Whole.Mla, 20 or 21 or 23 => Whole.Pair,
            _ => Whole.None,
        };
    }

    private static Whole TwoRegistersOf(uint w, bool q, bool u, int size)
    {
        int opcode = (int)(w >> 12) & 31;
        if (opcode >= 22 || (opcode >= 12 && opcode <= 15 && size >= 2))
        {
            // TwoRegistersFp's: bit 22 the width, bit 23 with U and the opcode the instruction
            if (opcode is 22 or 23 || ((w & 1 << 22) != 0 && !q)) return Whole.None;
            return (opcode | (u ? 32 : 0) | ((w & 1 << 23) != 0 ? 64 : 0)) switch
            {
                (64 | 15) or (64 | 32 | 15) => Whole.FpBits,                            // FABS, FNEG
                29 or (32 | 29) => Whole.FpCvtIF,                                       // SCVTF, UCVTF
                (64 | 27) or (64 | 32 | 27) => Whole.FpCvtFI,                           // FCVTZS, FCVTZU
                64 | 32 | 31 => Whole.FpSqrt,
                (64 | 12) or (64 | 13) or (64 | 14) or (64 | 32 | 12) or (64 | 32 | 13) => Whole.FpCmpZero,
                _ => Whole.None,
            };
        }
        if (size == 3 && !q) return Whole.None;
        return opcode switch
        {
            2 or 6 => size == 3 ? Whole.None : Whole.Addlp,
            5 => size != 0 ? Whole.None : u ? Whole.Not : Whole.Cnt,
            8 or 9 => Whole.CmpZero,
            10 => u ? Whole.None : Whole.CmpZero,
            11 => Whole.AbsNeg,
            18 => u || size == 3 ? Whole.None : Whole.Xtn,
            _ => Whole.None,
        };
    }

    private static Whole ByElementOf(uint w, bool q, bool u, int size)
    {
        int opcode = (int)(w >> 12) & 15;
        if (opcode is 1 or 5 or 9)
        {
            // FMLA, FMLS, FMUL (FMULX is the lanes')
            if (u || size < 2 || (size == 3 && ((w & 1 << 21) != 0 || !q))) return Whole.None;
            return opcode == 9 ? Whole.FpMulEl : Whole.FpMlaEl;
        }
        if (size is 0 or 3) return Whole.None;
        if (u ? opcode is 0 or 4 : opcode == 8) return Whole.MulEl;
        return opcode is 2 or 6 or 10 ? Whole.LongEl : Whole.None;
    }

    private static Whole ImmediateOf(Op* op, uint w, bool q)
    {
        // Immediate's cases, the 64 bits made here once
        if ((w & 1 << 11) != 0) return Whole.None;
        bool invert = (w & 1 << 29) != 0;
        int cmode = (int)(w >> 12) & 15;
        ulong imm8 = (w >> 16 & 7) << 5 | (w >> 5 & 31), imm;
        switch (cmode >> 1)
        {
            case 0 or 1 or 2 or 3: imm = imm8 << 8 * (cmode >> 1); imm |= imm << 32; break;
            case 4 or 5: imm = imm8 << 8 * (cmode >> 1 & 1); imm |= imm << 16; imm |= imm << 32; break;
            case 6: imm = (cmode & 1) == 0 ? imm8 << 8 | 0xFF : imm8 << 16 | 0xFFFF; imm |= imm << 32; break;
            default:
                if ((cmode & 1) == 0)
                {
                    if (!invert) imm = imm8 * 0x0101010101010101;
                    else
                    {
                        imm = 0;
                        for (int i = 0; i < 8; i++)
                            if ((imm8 >> i & 1) != 0) imm |= 0xFFUL << 8 * i;
                    }
                }
                else if (!invert)
                {
                    imm = IlTranslator.FpImm((int)imm8, false);
                    imm |= imm << 32;
                }
                else
                {
                    if (!q) return Whole.None;
                    imm = IlTranslator.FpImm((int)imm8, true);
                }
                break;
        }
        op->B = (byte)(w & 31);
        op->C = (byte)(q ? 1 : 0);
        if (cmode < 12 && (cmode & 1) != 0)
        {
            op->Imm = (long)imm;
            return invert ? Whole.ImmBic : Whole.ImmOrr;
        }
        op->Imm = (long)(cmode < 14 && invert ? ~imm : imm);
        return Whole.Imm;
    }

    private static Whole ShiftOf(uint w, bool scalar, bool q, bool u)
    {
        int opcode = (int)(w >> 11) & 31, size = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15);
        if (opcode is 16 or 17 or 20)
        {
            // SHRN and RSHRN, SSHLL and USHLL (the saturating narrowing ones are the lanes')
            if (size == 3 || scalar) return Whole.None;
            return opcode == 20 ? Whole.Shll : u ? Whole.None : Whole.Shrn;
        }
        // (of the scalars only those of 64 bits are here)
        if (size == 3 ? !q && !scalar : scalar) return Whole.None;
        return opcode switch { 0 or 2 or 4 or 6 => Whole.Shr, 8 when u => Whole.Sri, 10 => Whole.Shl, _ => Whole.None };
    }

    /// <summary>For the tests: the last of the form's instructions, and which of them a word is (0: none).</summary>
    internal const int WholeLast = (int)Whole.FpMlaEl;

    /// <summary>For the tests: which of the form's instructions this engine's decoder makes a word (0: none, the word is not the form's here).</summary>
    internal int WholeKindHere(uint w)
    {
        Op op = default;
        return KindOf(&op, w, VecForms) == Kind.VecWhole ? op.A : 0;
    }

    internal static int WholeKind(uint w)
    {
        Op op = default;
        return (int)WholeOf(&op, w);
    }

    /// <summary>For the tests: the form on a register file, without a loop. Null: the word has none; false: it left the instruction to the helper.</summary>
    internal static bool? TryWhole(byte* regs, uint w)
    {
        Op op = default;
        op.Imm = w;
        Whole how = WholeOf(&op, w);
        if (how == Whole.None) return null;
        op.A = (byte)how;
        return WholeRun((ulong*)regs, &op);
    }

    // ---- the lanes of a register, by their width ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Element(ulong* v, int size, int i) => size switch { 0 => ((byte*)v)[i], 1 => ((ushort*)v)[i], 2 => ((uint*)v)[i], _ => v[i] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetElement(ulong* v, int size, int i, ulong value)
    {
        switch (size)
        {
            case 0: ((byte*)v)[i] = (byte)value; break;
            case 1: ((ushort*)v)[i] = (ushort)value; break;
            case 2: ((uint*)v)[i] = (uint)value; break;
            default: v[i] = value; break;
        }
    }

    // (halves are taken and put together as 128 bits: a Vector64 is not the host's on x64, where each one made the
    // value pass through memory, 7 ns an instruction)

    /// <summary>The lower half, and nothing above it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Lower(Vector128<ulong> v) => v & Vector128.Create(ulong.MaxValue, 0UL);

    /// <summary>The lower halves of two registers, the first's below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Lowers(Vector128<ulong> n, Vector128<ulong> m)
        => Sse2.IsSupported ? Sse2.UnpackLow(n, m) : Vector128.Create(n.ToScalar(), m.ToScalar());

    /// <summary>The upper halves of two registers, the first's below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Uppers(Vector128<ulong> n, Vector128<ulong> m)
        => Sse2.IsSupported ? Sse2.UnpackHigh(n, m) : Vector128.Create(n.GetElement(1), m.GetElement(1));

    /// <summary>The lower half with ones above it: of two singles, lanes that meet every condition and raise nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> OnesAbove<T>(Vector128<T> v)
        => Vector128.ConditionalSelect(Vector128.Create(ulong.MaxValue, 0UL).As<ulong, T>(), v, Vector128<T>.One);

    /// <summary>An element's bits in every element.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Spread(ulong value, int size) => size switch
    {
        0 => Vector128.Create((byte)value).AsUInt64(), 1 => Vector128.Create((ushort)value).AsUInt64(),
        2 => Vector128.Create((uint)value).AsUInt64(), _ => Vector128.Create(value),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Added(Vector128<ulong> a, Vector128<ulong> b, int size) => size switch
    {
        0 => (a.AsByte() + b.AsByte()).AsUInt64(), 1 => (a.AsUInt16() + b.AsUInt16()).AsUInt64(),
        2 => (a.AsUInt32() + b.AsUInt32()).AsUInt64(), _ => a + b,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Subtracted(Vector128<ulong> a, Vector128<ulong> b, int size) => size switch
    {
        0 => (a.AsByte() - b.AsByte()).AsUInt64(), 1 => (a.AsUInt16() - b.AsUInt16()).AsUInt64(),
        2 => (a.AsUInt32() - b.AsUInt32()).AsUInt64(), _ => a - b,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Product<T>(Vector128<ulong> a, Vector128<ulong> b) => (a.As<ulong, T>() * b.As<ulong, T>()).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSign<T>() => typeof(T) == typeof(sbyte) || typeof(T) == typeof(short) || typeof(T) == typeof(int) || typeof(T) == typeof(long);

    /// <summary>The half of a register that takes part (su: the element's size, and 4 without a sign), each element in one of twice the width.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Widened(Vector128<ulong> v, int su, bool upper) => su switch
    {
        0 => (upper ? Vector128.WidenUpper(v.AsSByte()) : Vector128.WidenLower(v.AsSByte())).AsUInt64(),
        1 => (upper ? Vector128.WidenUpper(v.AsInt16()) : Vector128.WidenLower(v.AsInt16())).AsUInt64(),
        2 => (upper ? Vector128.WidenUpper(v.AsInt32()) : Vector128.WidenLower(v.AsInt32())).AsUInt64(),
        4 => (upper ? Vector128.WidenUpper(v.AsByte()) : Vector128.WidenLower(v.AsByte())).AsUInt64(),
        5 => (upper ? Vector128.WidenUpper(v.AsUInt16()) : Vector128.WidenLower(v.AsUInt16())).AsUInt64(),
        _ => upper ? Vector128.WidenUpper(v.AsUInt32()) : Vector128.WidenLower(v.AsUInt32()),
    };

    /// <summary>Elements of twice the size's width shifted right, their lower halves side by side in the lower half of the result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Narrowed(Vector128<ulong> v, int size, int by) => size switch
    {
        0 => Vector128.Narrow(v.AsUInt16() >>> by, Vector128<ushort>.Zero).AsUInt64(),
        1 => Vector128.Narrow(v.AsUInt32() >>> by, Vector128<uint>.Zero).AsUInt64(),
        _ => Vector128.Narrow(v >>> by, Vector128<ulong>.Zero).AsUInt64(),
    };

    /// <summary>The distance of two elements (SABD, UABD): the greater less the smaller, in the element's width.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Apart<T>(Vector128<ulong> n, Vector128<ulong> m)
    {
        Vector128<T> a = n.As<ulong, T>(), b = m.As<ulong, T>();
        return (Vector128.Max(a, b) - Vector128.Min(a, b)).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Apart(Vector128<ulong> n, Vector128<ulong> m, int su) => su switch
    {
        0 => Apart<sbyte>(n, m), 1 => Apart<short>(n, m), 2 => Apart<int>(n, m),
        4 => Apart<byte>(n, m), 5 => Apart<ushort>(n, m), _ => Apart<uint>(n, m),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Extreme<T>(Vector128<ulong> n, Vector128<ulong> m, bool min)
        => (min ? Vector128.Min(n.As<ulong, T>(), m.As<ulong, T>()) : Vector128.Max(n.As<ulong, T>(), m.As<ulong, T>())).AsUInt64();

    /// <summary>The greatest or the smallest of a register's elements (whole: of the upper half's too), in the lowest element.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ExtremeOfAll<T>(Vector128<ulong> n, bool whole, bool min)
    {
        // (halves folded onto one another: an element's result is of elements that are there, above it of anything)
        if (whole) n = Extreme<T>(n, Vector128.CreateScalar(n.GetElement(1)), min);
        if (Unsafe.SizeOf<T>() < 8) n = Extreme<T>(n, n >>> 32, min);
        if (Unsafe.SizeOf<T>() < 4) n = Extreme<T>(n, n >>> 16, min);
        if (Unsafe.SizeOf<T>() < 2) n = Extreme<T>(n, n >>> 8, min);
        return n.ToScalar();
    }

    /// <summary>SHADD, SRHADD, SHSUB and the unsigned ones (opcode 0, 2, 4), without the bit that a sum of the element's width has no place for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Halved<T>(Vector128<ulong> n, Vector128<ulong> m, int opcode)
    {
        // (the element's own shift to the right: of a T with a sign it keeps the sign)
        Vector128<T> a = n.As<ulong, T>(), b = m.As<ulong, T>(), half = (a ^ b) >> 1;
        return (opcode == 0 ? (a & b) + half : opcode == 2 ? (a | b) - half : half - (~a & b)).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Halved(Vector128<ulong> n, Vector128<ulong> m, int su, int opcode) => su switch
    {
        0 => Halved<sbyte>(n, m, opcode), 1 => Halved<short>(n, m, opcode), 2 => Halved<int>(n, m, opcode),
        4 => Halved<byte>(n, m, opcode), 5 => Halved<ushort>(n, m, opcode), _ => Halved<uint>(n, m, opcode),
    };

    /// <summary>SQADD, UQADD, SQSUB, UQSUB of every element; sat: one of them was outside the range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Saturated<T>(Vector128<ulong> n, Vector128<ulong> m, bool subtract, out bool sat)
    {
        Vector128<T> a = n.As<ulong, T>(), b = m.As<ulong, T>();
        Vector128<T> r = subtract ? Vector128.SubtractSaturate(a, b) : Vector128.AddSaturate(a, b);
        sat = r != (subtract ? a - b : a + b);
        return r.AsUInt64();
    }

    /// <summary>SQADD, UQADD, SQSUB, UQSUB of one element (the scalars).</summary>
    private static ulong SaturatedScalar(ulong a, ulong b, int size, bool unsigned, bool subtract, ref bool sat)
    {
        int bits = 8 << size;
        ulong mask = MaskOf(size);
        a &= mask;
        b &= mask;
        if (unsigned)
        {
            if (subtract)
            {
                if (a >= b) return a - b;
                sat = true;
                return 0;
            }
            ulong sum = a + b;
            if (sum <= mask && sum >= a) return sum;
            sat = true;
            return mask;
        }
        long x = (long)(a << (64 - bits)) >> (64 - bits), y = (long)(b << (64 - bits)) >> (64 - bits), most = long.MaxValue >> (64 - bits), r;
        if (size == 3)
        {
            r = subtract ? x - y : x + y;
            // (the signs say it: of a sum, both operands' against the result's; of a difference, the operands' against each other and the result's)
            if ((subtract ? (x ^ y) & (x ^ r) : (x ^ r) & (y ^ r)) < 0)
            {
                sat = true;
                r = x < 0 ? long.MinValue : long.MaxValue;
            }
            return (ulong)r;
        }
        r = subtract ? x - y : x + y;
        if (r > most) { sat = true; r = most; }
        else if (r < ~most) { sat = true; r = ~most; }
        return (ulong)r & mask;
    }

    /// <summary>The sums of neighbours, each in an element of T's width, twice theirs (SADDLP, UADDLP: T's sign is theirs).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> PairsAdded<T>(Vector128<ulong> n, int bits)
    {
        Vector128<T> v = n.As<ulong, T>();
        return ((v << bits >> bits) + (v >> bits)).AsUInt64();
    }

    /// <summary>A shift to the right by 1 to the element's width (opcode bit 2: rounded; bit 1: added to what Vd had), of numbers with T's sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftedRight<T>(Vector128<ulong> n, Vector128<ulong> d, int right, int opcode)
    {
        Vector128<T> v = n.As<ulong, T>();
        int bits = 8 * Unsafe.SizeOf<T>();
        // (the host's shifts take a count below the width; by the width itself what is left is the sign in every bit, or nothing)
        Vector128<T> r = right < bits ? v >> right : HasSign<T>() ? v >> bits - 1 : Vector128<T>.Zero;
        // (rounded: the last bit that leaves is added)
        if ((opcode & 4) != 0) r += v >>> right - 1 & Vector128<T>.One;
        if ((opcode & 2) != 0) r += d.As<ulong, T>();
        return r.AsUInt64();
    }

    /// <summary>SRI: to the right, into the bits below what Vd keeps.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> InsertedRight<T>(Vector128<ulong> n, Vector128<ulong> d, int right)
    {
        if (right == 8 * Unsafe.SizeOf<T>()) return d;
        Vector128<T> below = Vector128<T>.AllBitsSet >>> right;
        return (d.As<ulong, T>() & ~below | n.As<ulong, T>() >>> right).AsUInt64();
    }

    /// <summary>SHL; SLI (insert): to the left, above the bits that Vd keeps.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftedLeft<T>(Vector128<ulong> n, Vector128<ulong> d, int left, bool insert)
    {
        Vector128<T> r = n.As<ulong, T>() << left;
        if (insert) r |= d.As<ulong, T>() & ~(Vector128<T>.AllBitsSet << left);
        return r.AsUInt64();
    }

    // ---- the permutes ----

    /// <summary>UZP1, UZP2 (part 1): the even or the odd elements of the first register, then the second's; not whole: of the lower halves.</summary>
    private static Vector128<ulong> Uzp(Vector128<ulong> n, Vector128<ulong> m, int part, int size, bool whole)
    {
        if (!whole)
        {
            // (the two lower halves side by side, and nothing for the upper half of the result)
            n = Lowers(n, m);
            m = Vector128<ulong>.Zero;
        }
        int by = part != 0 ? 8 << size : 0;
        return size switch
        {
            0 => Vector128.Narrow(n.AsUInt16() >>> by, m.AsUInt16() >>> by).AsUInt64(),
            1 => Vector128.Narrow(n.AsUInt32() >>> by, m.AsUInt32() >>> by).AsUInt64(),
            2 => Vector128.Narrow(n >>> by, m >>> by).AsUInt64(),
            _ => part != 0 ? Uppers(n, m) : Lowers(n, m),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Trn<T>(Vector128<ulong> n, Vector128<ulong> m, int part, int bits)
    {
        // (in elements of twice the width: the first register's halves below, the second's above)
        Vector128<T> a = n.As<ulong, T>(), b = m.As<ulong, T>(), low = Vector128<T>.AllBitsSet >>> bits;
        return (part != 0 ? a >>> bits | b & ~low : a & low | b << bits).AsUInt64();
    }

    /// <summary>TRN1, TRN2 (part 1): the even or the odd elements of the two registers, the first's in the even places.</summary>
    private static Vector128<ulong> Trn(Vector128<ulong> n, Vector128<ulong> m, int part, int size, bool whole)
    {
        Vector128<ulong> r = size switch
        {
            0 => Trn<ushort>(n, m, part, 8), 1 => Trn<uint>(n, m, part, 16), 2 => Trn<ulong>(n, m, part, 32),
            _ => part != 0 ? Uppers(n, m) : Lowers(n, m),
        };
        return whole ? r : Lower(r);
    }

    /// <summary>ZIP1, ZIP2 (part 1): the elements of the lower or the upper halves of the two registers in turn.</summary>
    private static Vector128<ulong> Zip(Vector128<ulong> n, Vector128<ulong> m, int part, int size, bool whole)
    {
        // (not whole: the halves are of the lower eight bytes, which the lower halves widened have in turn, the second half of them above)
        bool upper = whole && part != 0;
        Vector128<ulong> r;
        switch (size)
        {
            case 0:
                {
                    Vector128<byte> a = n.AsByte(), b = m.AsByte();
                    r = ((upper ? Vector128.WidenUpper(a) : Vector128.WidenLower(a)) | (upper ? Vector128.WidenUpper(b) : Vector128.WidenLower(b)) << 8).AsUInt64();
                    break;
                }
            case 1:
                {
                    Vector128<ushort> a = n.AsUInt16(), b = m.AsUInt16();
                    r = ((upper ? Vector128.WidenUpper(a) : Vector128.WidenLower(a)) | (upper ? Vector128.WidenUpper(b) : Vector128.WidenLower(b)) << 16).AsUInt64();
                    break;
                }
            case 2:
                {
                    Vector128<uint> a = n.AsUInt32(), b = m.AsUInt32();
                    r = (upper ? Vector128.WidenUpper(a) : Vector128.WidenLower(a)) | (upper ? Vector128.WidenUpper(b) : Vector128.WidenLower(b)) << 32;
                    break;
                }
            default:
                return upper ? Uppers(n, m) : Lowers(n, m);
        }
        if (!whole) r = part != 0 ? Vector128.CreateScalar(r.GetElement(1)) : Lower(r);
        return r;
    }

    /// <summary>
    /// A result of twice the width: SADDL and SSUBL (opcode 0, 2), SABAL and SABDL (5, 7), SMLAL, SMLSL and SMULL
    /// (8, 10, 12) and the unsigned ones, of the lower halves' elements or the upper ones'.
    /// </summary>
    private static Vector128<ulong> Longer(Vector128<ulong> n, Vector128<ulong> m, Vector128<ulong> d, int opcode, int su, bool upper)
    {
        int wide = (su & 3) + 1;
        Vector128<ulong> r;
        if (opcode is 5 or 7)
        {
            // (the distance in the element's own width, where it has no sign)
            r = Widened(Apart(n, m, su), su | 4, upper);
            return opcode == 5 ? Added(d, r, wide) : r;
        }
        Vector128<ulong> a = Widened(n, su, upper), b = Widened(m, su, upper);
        if (opcode == 0) return Added(a, b, wide);
        if (opcode == 2) return Subtracted(a, b, wide);
        r = wide switch { 1 => Product<ushort>(a, b), 2 => Product<uint>(a, b), _ => Product<ulong>(a, b) };
        return opcode == 8 ? Added(d, r, wide) : opcode == 10 ? Subtracted(d, r, wide) : r;
    }

    // ---- the form ----

    /// <summary>
    /// The instruction of a <see cref="Kind.VecWhole"/> op. False (of the floating-point ones only): nothing done,
    /// and the instruction is the Vector form's.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WholeRun(ulong* x, Op* op)
    {
        Whole how = (Whole)op->A;
        uint w = (uint)op->Imm;
        if (how >= Whole.FpAdd) return WholeFp(x, w, how);
        // (whole: a vector of 128 bits; a scalar's word has bit 30 too)
        bool whole = (w & 0x50000000) == 0x40000000, u = (w & 1 << 29) != 0;
        int size = (int)(w >> 22) & 3, su = size | (int)(w >> 27) & 4, rd = (int)w & 31, rn = (int)(w >> 5) & 31;
        ulong* pd = V(x, rd), pn = V(x, rn), pm = V(x, (int)(w >> 16) & 31);
        Vector128<ulong> n = Vector128.Load(pn), m = Vector128.Load(pm), r;
        switch (how)
        {
            case Whole.MovEl:
                {
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5);
                    r = Vector128.CreateScalar(Element(pn, of, imm5 >> (of + 1)));
                    break;
                }
            case Whole.InsEl:
                {
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5);
                    SetElement(pd, of, imm5 >> (of + 1), Element(pn, of, (int)(w >> 11 & 15) >> of));
                    return true;
                }
            case Whole.DupEl:
                {
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5);
                    r = Spread(Element(pn, of, imm5 >> (of + 1)), of);
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.DupX:
                r = Spread(Zr(x, rn), BitOperations.TrailingZeroCount(w >> 16 & 31));
                if (!whole) r = Lower(r);
                break;
            case Whole.InsX:
                {
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5);
                    SetElement(pd, of, imm5 >> (of + 1), Zr(x, rn));
                    return true;
                }
            case Whole.Smov:
                {
                    // To X (Q) or to W, of an element with its sign
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5), at = imm5 >> (of + 1);
                    long v = of switch { 0 => ((sbyte*)pn)[at], 1 => ((short*)pn)[at], _ => ((int*)pn)[at] };
                    if (rd != 31) x[rd] = whole ? (ulong)v : (uint)v;
                    return true;
                }
            case Whole.Umov:
                {
                    int imm5 = (int)(w >> 16) & 31, of = BitOperations.TrailingZeroCount(imm5);
                    if (rd != 31) x[rd] = Element(pn, of, imm5 >> (of + 1));
                    return true;
                }
            case Whole.Ext:
                {
                    // The bytes from a position on, the second register's above the first's: an index past a
                    // register's 16 selects nothing of it
                    Vector128<byte> at = Vector128<byte>.Indices + Vector128.Create((byte)(w >> 11 & 15));
                    if (whole) r = (Vector128.Shuffle(n.AsByte(), at) | Vector128.Shuffle(m.AsByte(), at - Vector128.Create((byte)16))).AsUInt64();
                    else r = Lower(Vector128.Shuffle(Lowers(n, m).AsByte(), at).AsUInt64());
                    break;
                }
            case Whole.Tbl:
                {
                    // TBL, TBX: bytes of one to four registers by the indices in Vm; out of the table zero, or what Vd had
                    int length = (int)(w >> 13 & 3) + 1;
                    Vector128<byte> index = m.AsByte(), got = Vector128.Shuffle(n.AsByte(), index);
                    for (int i = 1; i < length; i++)
                        got |= Vector128.Shuffle(Vector128.Load((byte*)V(x, (rn + i) & 31)), index - Vector128.Create((byte)(16 * i)));
                    if ((w & 1 << 12) != 0) got = Vector128.ConditionalSelect(Vector128.LessThan(index, Vector128.Create((byte)(16 * length))), got, Vector128.Load((byte*)pd));
                    r = got.AsUInt64();
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Uzp: r = Uzp(n, m, (int)(w >> 14) & 1, size, whole); break;
            case Whole.Trn: r = Trn(n, m, (int)(w >> 14) & 1, size, whole); break;
            case Whole.Zip: r = Zip(n, m, (int)(w >> 14) & 1, size, whole); break;
            case Whole.Imm:
                {
                    ulong* to = V(x, op->B);
                    to[0] = (ulong)op->Imm;
                    to[1] = op->C != 0 ? (ulong)op->Imm : 0;
                    return true;
                }
            case Whole.ImmOrr:
                {
                    ulong* to = V(x, op->B);
                    to[0] |= (ulong)op->Imm;
                    to[1] = op->C != 0 ? to[1] | (ulong)op->Imm : 0;
                    return true;
                }
            case Whole.ImmBic:
                {
                    ulong* to = V(x, op->B);
                    to[0] &= ~(ulong)op->Imm;
                    to[1] = op->C != 0 ? to[1] & ~(ulong)op->Imm : 0;
                    return true;
                }
            case Whole.Hadd: r = Halved(n, m, su, 0); if (!whole) r = Lower(r); break;
            case Whole.Rhadd: r = Halved(n, m, su, 2); if (!whole) r = Lower(r); break;
            case Whole.Hsub: r = Halved(n, m, su, 4); if (!whole) r = Lower(r); break;
            case Whole.Qadd:
            case Whole.Qsub:
                {
                    // (what is above the lower halves takes no part, in QC neither)
                    if (!whole) { n = Lower(n); m = Lower(m); }
                    bool subtract = how == Whole.Qsub, sat;
                    r = su switch
                    {
                        0 => Saturated<sbyte>(n, m, subtract, out sat), 1 => Saturated<short>(n, m, subtract, out sat),
                        2 => Saturated<int>(n, m, subtract, out sat), 3 => Saturated<long>(n, m, subtract, out sat),
                        4 => Saturated<byte>(n, m, subtract, out sat), 5 => Saturated<ushort>(n, m, subtract, out sat),
                        6 => Saturated<uint>(n, m, subtract, out sat), _ => Saturated<ulong>(n, m, subtract, out sat),
                    };
                    if (sat) *(uint*)((byte*)x + KFpsr) |= FpsrQc;
                    break;
                }
            case Whole.SatScalar:
                {
                    bool sat = false;
                    r = Vector128.CreateScalar(SaturatedScalar(pn[0], pm[0], size, u, (w & 1 << 13) != 0, ref sat));
                    if (sat) *(uint*)((byte*)x + KFpsr) |= FpsrQc;
                    break;
                }
            case Whole.ThreeD:
                {
                    // ADD, SUB; CMGT, CMHI; CMGE, CMHS; CMTST, CMEQ of D registers
                    ulong a = pn[0], b = pm[0];
                    r = Vector128.CreateScalar(((w >> 11) & 31) switch
                    {
                        16 => u ? a - b : a + b,
                        6 => (u ? a > b : (long)a > (long)b) ? ulong.MaxValue : 0,
                        7 => (u ? a >= b : (long)a >= (long)b) ? ulong.MaxValue : 0,
                        _ => (u ? a == b : (a & b) != 0) ? ulong.MaxValue : 0,
                    });
                    break;
                }
            case Whole.Abd: r = Apart(n, m, su); if (!whole) r = Lower(r); break;
            case Whole.Aba: r = Added(Vector128.Load(pd), Apart(n, m, su), size); if (!whole) r = Lower(r); break;
            case Whole.Mla:
                r = size switch { 0 => Product<byte>(n, m), 1 => Product<ushort>(n, m), _ => Product<uint>(n, m) };
                r = u ? Subtracted(Vector128.Load(pd), r, size) : Added(Vector128.Load(pd), r, size);
                if (!whole) r = Lower(r);
                break;
            case Whole.Pair:
                {
                    // SMAXP, UMAXP, SMINP, UMINP, ADDP: of neighbours, the first register's below the second's
                    Vector128<ulong> even = Uzp(n, m, 0, size, whole), odd = Uzp(n, m, 1, size, whole);
                    int opcode = (int)(w >> 11) & 31;
                    if (opcode == 23) r = Added(even, odd, size);
                    else
                    {
                        bool min = opcode == 21;
                        r = su switch
                        {
                            0 => Extreme<sbyte>(even, odd, min), 1 => Extreme<short>(even, odd, min), 2 => Extreme<int>(even, odd, min),
                            4 => Extreme<byte>(even, odd, min), 5 => Extreme<ushort>(even, odd, min), _ => Extreme<uint>(even, odd, min),
                        };
                    }
                    break;
                }
            case Whole.Long: r = Longer(n, m, Vector128.Load(pd), (int)(w >> 12) & 15, su, whole); break;
            case Whole.Wide:
                // SADDW, UADDW, SSUBW, USUBW (opcode 1, 3)
                r = Widened(m, su, whole);
                r = (w & 1 << 13) != 0 ? Subtracted(n, r, size + 1) : Added(n, r, size + 1);
                break;
            case Whole.Hn:
                {
                    // ADDHN, RADDHN, SUBHN, RSUBHN (opcode 4, 6; U: rounded): into the lower half, or with Q into the upper one beside what the lower one had
                    r = (w & 1 << 13) != 0 ? Subtracted(n, m, size + 1) : Added(n, m, size + 1);
                    if (u) r = Added(r, Spread(1UL << ((8 << size) - 1), size + 1), size + 1);
                    r = Narrowed(r, size, 8 << size);
                    if (whole) r = Lowers(Vector128.Load(pd), r);
                    break;
                }
            case Whole.Addlp:
                r = su switch
                {
                    0 => PairsAdded<short>(n, 8), 1 => PairsAdded<int>(n, 16), 2 => PairsAdded<long>(n, 32),
                    4 => PairsAdded<ushort>(n, 8), 5 => PairsAdded<uint>(n, 16), _ => PairsAdded<ulong>(n, 32),
                };
                // (SADALP, UADALP: added to what Vd had)
                if ((w & 1 << 14) != 0) r = Added(r, Vector128.Load(pd), size + 1);
                if (!whole) r = Lower(r);
                break;
            case Whole.Cnt:
                // The bits of each byte counted: in twos, in fours, then in the byte
                r = n - (n >>> 1 & Vector128.Create(0x5555555555555555UL));
                r = (r & Vector128.Create(0x3333333333333333UL)) + (r >>> 2 & Vector128.Create(0x3333333333333333UL));
                r = r + (r >>> 4) & Vector128.Create(0x0F0F0F0F0F0F0F0FUL);
                if (!whole) r = Lower(r);
                break;
            case Whole.Not: r = ~n; if (!whole) r = Lower(r); break;
            case Whole.CmpZero:
                {
                    // CMGT, CMGE (U), CMEQ, CMLE (U), CMLT with zero: by what is above zero and what is zero
                    Vector128<ulong> above, zero;
                    switch (size)
                    {
                        case 0: above = Vector128.GreaterThan(n.AsSByte(), Vector128<sbyte>.Zero).AsUInt64(); zero = Vector128.Equals(n.AsSByte(), Vector128<sbyte>.Zero).AsUInt64(); break;
                        case 1: above = Vector128.GreaterThan(n.AsInt16(), Vector128<short>.Zero).AsUInt64(); zero = Vector128.Equals(n.AsInt16(), Vector128<short>.Zero).AsUInt64(); break;
                        case 2: above = Vector128.GreaterThan(n.AsInt32(), Vector128<int>.Zero).AsUInt64(); zero = Vector128.Equals(n.AsInt32(), Vector128<int>.Zero).AsUInt64(); break;
                        default: above = Vector128.GreaterThan(n.AsInt64(), Vector128<long>.Zero).AsUInt64(); zero = Vector128.Equals(n, Vector128<ulong>.Zero); break;
                    }
                    int opcode = (int)(w >> 12) & 31;
                    r = opcode == 8 ? u ? above | zero : above : opcode == 9 ? u ? ~above : zero : ~(above | zero);
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.AbsNeg:
                {
                    // ABS, NEG (U): the least number is its own negative
                    r = Subtracted(Vector128<ulong>.Zero, n, size);
                    if (!u)
                        r = size switch
                        {
                            0 => Vector128.ConditionalSelect(Vector128.LessThan(n.AsSByte(), Vector128<sbyte>.Zero).AsUInt64(), r, n),
                            1 => Vector128.ConditionalSelect(Vector128.LessThan(n.AsInt16(), Vector128<short>.Zero).AsUInt64(), r, n),
                            2 => Vector128.ConditionalSelect(Vector128.LessThan(n.AsInt32(), Vector128<int>.Zero).AsUInt64(), r, n),
                            _ => Vector128.ConditionalSelect(Vector128.LessThan(n.AsInt64(), Vector128<long>.Zero).AsUInt64(), r, n),
                        };
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Xtn:
                r = Narrowed(n, size, 0);
                if (whole) r = Lowers(Vector128.Load(pd), r);
                break;
            case Whole.FpBits:
                {
                    // FABS, FNEG (U): the sign of each number, of 64 bits or of 32
                    Vector128<ulong> sign = Vector128.Create((w & 1 << 22) != 0 ? 1UL << 63 : 0x8000000080000000UL);
                    r = u ? n ^ sign : n & ~sign;
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Addv:
                if (!whole) n = Lower(n);
                r = Vector128.CreateScalar(size switch { 0 => Vector128.Sum(n.AsByte()), 1 => Vector128.Sum(n.AsUInt16()), _ => (ulong)Vector128.Sum(n.AsUInt32()) });
                break;
            case Whole.Addlv:
                {
                    // SADDLV, UADDLV: the sum in an element of twice the width, which has room for it
                    if (!whole) n = Lower(n);
                    r = Vector128.CreateScalar(su switch
                    {
                        0 => (ushort)(Vector128.Sum(Vector128.WidenLower(n.AsSByte())) + Vector128.Sum(Vector128.WidenUpper(n.AsSByte()))),
                        1 => (uint)(Vector128.Sum(Vector128.WidenLower(n.AsInt16())) + Vector128.Sum(Vector128.WidenUpper(n.AsInt16()))),
                        2 => (ulong)(Vector128.Sum(Vector128.WidenLower(n.AsInt32())) + Vector128.Sum(Vector128.WidenUpper(n.AsInt32()))),
                        4 => (ushort)(Vector128.Sum(Vector128.WidenLower(n.AsByte())) + Vector128.Sum(Vector128.WidenUpper(n.AsByte()))),
                        5 => Vector128.Sum(Vector128.WidenLower(n.AsUInt16())) + Vector128.Sum(Vector128.WidenUpper(n.AsUInt16())),
                        _ => Vector128.Sum(Vector128.WidenLower(n.AsUInt32())) + Vector128.Sum(Vector128.WidenUpper(n.AsUInt32())),
                    });
                    break;
                }
            case Whole.MaxMinV:
                {
                    // SMAXV, UMAXV (opcode 10), SMINV, UMINV (26)
                    bool min = (w & 1 << 16) != 0;
                    r = Vector128.CreateScalar<ulong>(su switch
                    {
                        0 => (byte)ExtremeOfAll<sbyte>(n, whole, min), 1 => (ushort)ExtremeOfAll<short>(n, whole, min), 2 => (uint)ExtremeOfAll<int>(n, whole, min),
                        4 => (byte)ExtremeOfAll<byte>(n, whole, min), 5 => (ushort)ExtremeOfAll<ushort>(n, whole, min), _ => (uint)ExtremeOfAll<uint>(n, whole, min),
                    });
                    break;
                }
            case Whole.AddpD: r = Vector128.CreateScalar(pn[0] + pn[1]); break;
            case Whole.MulEl:
            case Whole.LongEl:
                {
                    // (the second register's number has five bits where the index leaves M to it: of halves it has four)
                    uint h = w >> 11 & 1, l = w >> 21 & 1;
                    ulong second = size == 1 ? ((ushort*)V(x, (int)(w >> 16) & 15))[h << 2 | l << 1 | w >> 20 & 1] : ((uint*)pm)[h << 1 | l];
                    m = Spread(second, size);
                    int opcode = (int)(w >> 12) & 15;
                    if (how == Whole.LongEl)
                    {
                        // SMLAL, SMLSL, SMULL and the unsigned ones (opcode 2, 6, 10): Longer's 8, 10, 12
                        r = Longer(n, m, Vector128.Load(pd), opcode == 2 ? 8 : opcode == 6 ? 10 : 12, su, whole);
                        break;
                    }
                    // MUL (opcode 8), MLA, MLS (0, 4)
                    r = size == 1 ? Product<ushort>(n, m) : Product<uint>(n, m);
                    if (opcode == 0) r = Added(Vector128.Load(pd), r, size);
                    else if (opcode == 4) r = Subtracted(Vector128.Load(pd), r, size);
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Shr:
                {
                    // SSHR, SSRA, SRSHR, SRSRA and the unsigned ones, of vectors and of D registers
                    int of = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15), right = (16 << of) - (int)(w >> 16 & 127), opcode = (int)(w >> 11) & 31;
                    Vector128<ulong> d = Vector128.Load(pd);
                    r = (of | (int)(w >> 27) & 4) switch
                    {
                        0 => ShiftedRight<sbyte>(n, d, right, opcode), 1 => ShiftedRight<short>(n, d, right, opcode),
                        2 => ShiftedRight<int>(n, d, right, opcode), 3 => ShiftedRight<long>(n, d, right, opcode),
                        4 => ShiftedRight<byte>(n, d, right, opcode), 5 => ShiftedRight<ushort>(n, d, right, opcode),
                        6 => ShiftedRight<uint>(n, d, right, opcode), _ => ShiftedRight<ulong>(n, d, right, opcode),
                    };
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Sri:
                {
                    int of = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15), right = (16 << of) - (int)(w >> 16 & 127);
                    Vector128<ulong> d = Vector128.Load(pd);
                    r = of switch
                    {
                        0 => InsertedRight<byte>(n, d, right), 1 => InsertedRight<ushort>(n, d, right),
                        2 => InsertedRight<uint>(n, d, right), _ => InsertedRight<ulong>(n, d, right),
                    };
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Shl:
                {
                    // SHL; SLI (U)
                    int of = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15), left = (int)(w >> 16 & 127) - (8 << of);
                    Vector128<ulong> d = Vector128.Load(pd);
                    r = of switch
                    {
                        0 => ShiftedLeft<byte>(n, d, left, u), 1 => ShiftedLeft<ushort>(n, d, left, u),
                        2 => ShiftedLeft<uint>(n, d, left, u), _ => ShiftedLeft<ulong>(n, d, left, u),
                    };
                    if (!whole) r = Lower(r);
                    break;
                }
            case Whole.Shrn:
                {
                    // SHRN, RSHRN (rounded: half of what leaves is added before; what a sum has no place for is above the half that is kept)
                    int of = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15), right = (16 << of) - (int)(w >> 16 & 127);
                    if ((w & 1 << 11) != 0) n = Added(n, Spread(1UL << (right - 1), of + 1), of + 1);
                    r = Narrowed(n, of, right);
                    if (whole) r = Lowers(Vector128.Load(pd), r);
                    break;
                }
            default:
                {
                    // SSHLL, USHLL: each element of a half into one of twice the width, shifted there
                    int of = 31 - BitOperations.LeadingZeroCount(w >> 19 & 15), left = (int)(w >> 16 & 127) - (8 << of);
                    r = Widened(n, of | (int)(w >> 27) & 4, whole);
                    r = of switch { 0 => (r.AsUInt16() << left).AsUInt64(), 1 => (r.AsUInt32() << left).AsUInt64(), _ => r << left };
                    break;
                }
        }
        r.Store(pd);
        return true;
    }

    // ---- floating point ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> MulAdd(Vector128<float> a, Vector128<float> b, Vector128<float> c)
        => Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : AdvSimd.IsSupported ? AdvSimd.FusedMultiplyAdd(c, a, b) : Vector128.FusedMultiplyAdd(a, b, c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> MulAdd(Vector128<double> a, Vector128<double> b, Vector128<double> c)
        => Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.FusedMultiplyAdd(c, a, b) : Vector128.FusedMultiplyAdd(a, b, c);

    /// <summary>a * b + c, rounded once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> MulAdd<T>(Vector128<T> a, Vector128<T> b, Vector128<T> c)
        => typeof(T) == typeof(float) ? MulAdd(a.As<T, float>(), b.As<T, float>(), c.As<T, float>()).As<float, T>()
            : MulAdd(a.As<T, double>(), b.As<T, double>(), c.As<T, double>()).As<double, T>();

    /// <summary>A constant in every lane of a single's bits or a double's.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<TBits> FpBits<TBits>(uint single, ulong dbl)
        => typeof(TBits) == typeof(uint) ? Vector128.Create(single).As<uint, TBits>() : Vector128.Create(dbl).As<ulong, TBits>();

    /// <summary>Every lane is a normal number or a zero (<see cref="NormalOrZero(uint)"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NormalOrZero<T, TBits>(Vector128<T> v)
    {
        Vector128<TBits> min = FpBits<TBits>(MinBits32, MinBits64), t = (v.As<T, TBits>() & FpBits<TBits>(0x7FFFFFFF, 0x7FFFFFFFFFFFFFFF)) - min;
        return (Vector128.LessThan(t, FpBits<TBits>(InfBits32, InfBits64) - min) | Vector128.Equals(t, Vector128<TBits>.Zero - min)) == Vector128<TBits>.AllBitsSet;
    }

    /// <summary>Every lane is finite and from 2^-100 (of doubles 2^-900) on: far from tiny, and not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Safe<T, TBits>(Vector128<T> v)
    {
        Vector128<TBits> safe = FpBits<TBits>(SafeBits32, SafeBits64);
        return Vector128.LessThan((v.As<T, TBits>() & FpBits<TBits>(0x7FFFFFFF, 0x7FFFFFFFFFFFFFFF)) - safe, FpBits<TBits>(InfBits32, InfBits64) - safe) == Vector128<TBits>.AllBitsSet;
    }

    /// <summary>Every lane with the other sign (a zero too).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> Negated<T, TBits>(Vector128<T> v) => (v.As<T, TBits>() ^ FpBits<TBits>(0x80000000, 0x8000000000000000)).As<TBits, T>();

    /// <summary>No lane is a NaN.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Ordered<T>(Vector128<T> a, Vector128<T> b) => (Vector128.Equals(a, a) & Vector128.Equals(b, b)).AsUInt64() == Vector128<ulong>.AllBitsSet;

    /// <summary>
    /// The floating-point instructions of <see cref="Kind.VecWhole"/>, under the scalar forms' conditions in every
    /// lane. False: nothing done.
    /// </summary>
    private static bool WholeFp(ulong* x, uint w, Whole how)
    {
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0) return false;
        bool sticky = (fp & FpsrIxcAbove) != 0, whole = (w & 1 << 30) != 0, dbl = (w & 1 << 22) != 0, u = (w & 1 << 29) != 0;
        ulong* pd = V(x, (int)w & 31);
        Vector128<ulong> n = Vector128.Load(V(x, (int)(w >> 5) & 31)), m = Vector128.Load(V(x, (int)(w >> 16) & 31));
        // (FSUB and FMLS: bit 23; by an element they have the opcode's bit 2)
        bool second = (w & 1 << 23) != 0;
        switch (how)
        {
            case Whole.FpCvtIF:
                {
                    // SCVTF, UCVTF: each lane as the scalar forms convert it (Fp_CvtIF)
                    if (dbl)
                    {
                        long v0 = (long)n.GetElement(0), v1 = (long)n.GetElement(1);
                        // (whether 64 bits are exact in a double, and an unsigned integer from 2^63 on, are the helper's)
                        if (!sticky || (u && (v0 | v1) < 0)) return false;
                        Vector128.Create((double)v0, v1).AsUInt64().Store(pd);
                        return true;
                    }
                    if (!whole) n = Lower(n);
                    Vector128<uint> from = n.AsUInt32();
                    long i0 = u ? from.GetElement(0) : (int)from.GetElement(0), i1 = u ? from.GetElement(1) : (int)from.GetElement(1);
                    long i2 = u ? from.GetElement(2) : (int)from.GetElement(2), i3 = u ? from.GetElement(3) : (int)from.GetElement(3);
                    float f0 = i0, f1 = i1, f2 = i2, f3 = i3;
                    if (!sticky && ((long)f0 != i0 || (long)f1 != i1 || (long)f2 != i2 || (long)f3 != i3)) return false;
                    Vector128.Create(f0, f1, f2, f3).AsUInt64().Store(pd);
                    return true;
                }
            case Whole.FpCvtFI:
                {
                    // FCVTZS, FCVTZU: of numbers inside the range (Fp_Fcvtz); a NaN and a number outside it raise IOC
                    if (dbl)
                    {
                        double d0 = n.AsDouble().GetElement(0), d1 = n.AsDouble().GetElement(1);
                        if (u || !(d0 >= -9223372036854775808.0 && d0 < 9223372036854775808.0 && d1 >= -9223372036854775808.0 && d1 < 9223372036854775808.0)) return false;
                        if (!sticky && (Math.Truncate(d0) != d0 || Math.Truncate(d1) != d1)) return false;
                        Vector128.Create((long)d0, (long)d1).AsUInt64().Store(pd);
                        return true;
                    }
                    if (!whole) n = Lower(n);
                    Vector128<float> from = n.AsSingle();
                    double a0 = from.GetElement(0), a1 = from.GetElement(1), a2 = from.GetElement(2), a3 = from.GetElement(3);
                    double least = u ? -1.0 : -2147483649.0, most = u ? 4294967296.0 : 2147483648.0;
                    if (!(a0 > least && a0 < most && a1 > least && a1 < most && a2 > least && a2 < most && a3 > least && a3 < most)) return false;
                    if (!sticky && (Math.Truncate(a0) != a0 || Math.Truncate(a1) != a1 || Math.Truncate(a2) != a2 || Math.Truncate(a3) != a3)) return false;
                    Vector128.Create((uint)(long)a0, (uint)(long)a1, (uint)(long)a2, (uint)(long)a3).AsUInt64().Store(pd);
                    return true;
                }
            case Whole.FpAddp:
                {
                    // FADDP: the sums of neighbours, the first register's below the second's
                    Vector128<ulong> even = Uzp(n, m, 0, dbl ? 3 : 2, whole);
                    m = Uzp(n, m, 1, dbl ? 3 : 2, whole);
                    n = even;
                    how = Whole.FpAdd;
                    break;
                }
            case Whole.FpMulEl:
            case Whole.FpMlaEl:
                {
                    // FMUL, FMLA, FMLS by one element of Vm: of doubles the index is H, of singles H:L
                    uint h = w >> 11 & 1, l = w >> 21 & 1;
                    m = dbl ? Vector128.Create(m.GetElement((int)h)) : Vector128.Create(m.AsUInt32().GetElement((int)(h << 1 | l))).AsUInt64();
                    second = (w & 1 << 14) != 0;
                    how = how == Whole.FpMulEl ? Whole.FpMul : Whole.FpMla;
                    break;
                }
        }
        return dbl ? FpLanes<double, ulong>(how, w, whole, sticky, second, n, m, pd) : FpLanes<float, uint>(how, w, whole, sticky, second, n, m, pd);
    }

    /// <summary>The lanes of singles or of doubles by the host's arithmetic; second: FSUB, FMLS, a minimum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FpLanes<T, TBits>(Whole how, uint w, bool whole, bool sticky, bool second, Vector128<ulong> n, Vector128<ulong> m, ulong* pd)
    {
        Vector128<T> a = n.As<ulong, T>(), b = m.As<ulong, T>(), r;
        if (!whole)
        {
            // (two singles: the lanes above them are of numbers that meet every condition, and their results are dropped)
            a = OnesAbove(a);
            b = OnesAbove(b);
        }
        bool u = (w & 1 << 29) != 0;
        switch (how)
        {
            case Whole.FpAdd:
                {
                    if (second) b = Negated<T, TBits>(b);
                    r = a + b;
                    if (!NormalOrZero<T, TBits>(r)) return false;
                    if (!sticky)
                    {
                        // (the sum's rounding error, exactly: IlTranslator.Rounded)
                        Vector128<T> bb = r - a;
                        if ((a - (r - bb)) + (b - bb) != Vector128<T>.Zero) return false;
                    }
                    break;
                }
            case Whole.FpMul:
                r = a * b;
                if (!Safe<T, TBits>(r)) return false;
                if (!sticky && MulAdd(a, b, Negated<T, TBits>(r)) != Vector128<T>.Zero) return false;
                break;
            case Whole.FpDiv:
                r = a / b;
                if (!Safe<T, TBits>(r) || !Safe<T, TBits>(a)) return false;
                if (!sticky && MulAdd(Negated<T, TBits>(r), b, a) != Vector128<T>.Zero) return false;
                break;
            case Whole.FpMla:
                {
                    // FMLA, FMLS: while IXC is set (IlTranslator.Fused's cases, as Fp_Fmadd has them)
                    if (!sticky) return false;
                    Vector128<T> c = Vector128.Load(pd).As<ulong, T>();
                    if (!whole) c = OnesAbove(c);
                    if (second) a = Negated<T, TBits>(a);
                    r = MulAdd(a, b, c);
                    if (!Safe<T, TBits>(a * b) || !NormalOrZero<T, TBits>(r)) return false;
                    if (Vector128.LessThan(c.As<T, TBits>() & FpBits<TBits>(0x7FFFFFFF, 0x7FFFFFFFFFFFFFFF), FpBits<TBits>(InfBits32, InfBits64)) != Vector128<TBits>.AllBitsSet) return false;
                    break;
                }
            case Whole.FpCmp:
                {
                    // FCMEQ; FCMGE, FCMGT (U; bit 23); FACGE, FACGT (the opcode's bit 0): a NaN is the helper's
                    if (!Ordered(a, b)) return false;
                    if ((w & 1 << 11) != 0) { a = Vector128.Abs(a); b = Vector128.Abs(b); }
                    r = !u ? Vector128.Equals(a, b) : second ? Vector128.GreaterThan(a, b) : Vector128.GreaterThanOrEqual(a, b);
                    break;
                }
            case Whole.FpMinMax:
                {
                    // FMAX, FMIN, FMAXNM, FMINNM of numbers: of two zeros the positive one is the greater
                    if (!Ordered(a, b)) return false;
                    Vector128<T> same = second ? a | b : a & b;
                    r = Vector128.ConditionalSelect(second ? Vector128.LessThan(a, b) : Vector128.GreaterThan(a, b), a,
                        Vector128.ConditionalSelect(second ? Vector128.GreaterThan(a, b) : Vector128.LessThan(a, b), b, same));
                    break;
                }
            case Whole.FpSqrt:
                // (the host's is IEEE 754's: of a number that is finite and has no sign it raises inexact at most)
                if (!sticky || Vector128.LessThan(a.As<T, TBits>(), FpBits<TBits>(InfBits32, InfBits64)) != Vector128<TBits>.AllBitsSet) return false;
                r = Vector128.Sqrt(a);
                break;
            default:
                {
                    // FCMGT, FCMGE (U), FCMEQ, FCMLE (U), FCMLT with zero (opcode 12, 13, 14)
                    if (!Ordered(a, a)) return false;
                    Vector128<T> zero = Vector128<T>.Zero;
                    r = ((w >> 12) & 31) switch
                    {
                        12 => u ? Vector128.GreaterThanOrEqual(a, zero) : Vector128.GreaterThan(a, zero),
                        13 => u ? Vector128.LessThanOrEqual(a, zero) : Vector128.Equals(a, zero),
                        _ => Vector128.LessThan(a, zero),
                    };
                    break;
                }
        }
        Vector128<ulong> bits = r.AsUInt64();
        if (!whole) bits = Lower(bits);
        bits.Store(pd);
        return true;
    }
}
