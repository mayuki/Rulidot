// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;

namespace Rulidot.GuestCpu;

// The scalar floating point that programs run most, as decoded forms of the interpreter's loop
// (CpuEngine.Interpreter.cs, the kinds from Kind.FaddS on): the host's arithmetic where its result is A64's and
// FPSR stays what it is, and the Vector form's helper (RareVector: ScalarFp, FpFused, Simd) for everything else.
//
// A form here never writes FPSR. What it runs itself is what IlTranslator.Arith, Fused, Compare, IntToFp and
// ToInteger make with the host's arithmetic today, under the same conditions (FPCR zero: rounding to nearest, no
// flush to zero, no default NaN; no NaN and no infinity among the operands; a result that is a normal number, or a
// zero that is exact), and of those only the cases that raise no flag that is not raised already: the operation is
// exact, or FPSR has IXC, which stays set once it is (99.96% of the scalar FP of Node.js's script runs with IXC
// set; an awk script that counts in doubles never sets it, and all of its sums are exact). An inexact operation
// while IXC is clear is the helper's, which sets it. Each form says whether it ran its instruction (a comparison: the flags,
// or 0); if not, nothing is done, and the instruction is the helper's.
public sealed unsafe partial class CpuEngine
{
    /// <summary>Not by the host: nothing was done, and the instruction is the Vector form's (its word is the op's Imm).</summary>
    private const uint FpNo = 0x80000000;

    // The bits of 2^-100 and 2^-900, IlTranslator's SafeSingle and SafeDouble: a product or a quotient from there
    // on has an error that a fused multiply-add gives exactly, and is far from tiny
    private const uint SafeBits32 = 0x0D800000, InfBits32 = 0x7F800000, MinBits32 = 0x00800000;
    private const ulong SafeBits64 = 0x07B0000000000000, InfBits64 = 0x7FF0000000000000, MinBits64 = 0x0010000000000000;
    private const ulong FpsrIxcAbove = (ulong)FpsrIxc << 32;

    /// <summary>FPCR, and FPSR above it (struct kw_regs has them side by side).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FpcrFpsr(ulong* x) => *(ulong*)((byte*)x + KFpcr);

    /// <summary>FPCR is zero and FPSR has IXC: an inexact result changes nothing in FPSR.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FpSticky(ulong* x) => (FpcrFpsr(x) & (FpsrIxcAbove | uint.MaxValue)) == FpsrIxcAbove;

    /// <summary>A V register (<see cref="V"/>, of a register's number that has no sign to extend).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong* Vn(ulong* x, nuint t) => (ulong*)((byte*)x + KV + (t << 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetLow(ulong* x, nuint d, ulong value)
    {
        ulong* v = Vn(x, d);
        v[0] = value;
        v[1] = 0;
    }

    /// <summary>A sum's result is a normal number or a zero (then its operands were finite, and a zero is exact).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NormalOrZero(uint bits)
    {
        uint t = (bits & 0x7FFFFFFF) - MinBits32;
        return t < InfBits32 - MinBits32 || t == 0xFF800000; // (0 - MinBits32: a zero)
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NormalOrZero(ulong bits)
    {
        ulong t = (bits & 0x7FFFFFFFFFFFFFFF) - MinBits64;
        return t < InfBits64 - MinBits64 || t == 0xFFF0000000000000;
    }

    // ---- FADD, FSUB, FMUL, FDIV ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FaddS(Op* op, ulong* x)
    {
        float a = *(float*)Vn(x, op->B), b = *(float*)Vn(x, op->C), r = a + b;
        uint bits = BitConverter.SingleToUInt32Bits(r);
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || !NormalOrZero(bits)) return false;
        if ((fp & FpsrIxcAbove) == 0 && IlTranslator.Rounded(a, b, r)) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FsubS(Op* op, ulong* x)
    {
        float a = *(float*)Vn(x, op->B), b = *(float*)Vn(x, op->C), r = a - b;
        uint bits = BitConverter.SingleToUInt32Bits(r);
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || !NormalOrZero(bits)) return false;
        if ((fp & FpsrIxcAbove) == 0 && IlTranslator.Rounded(a, -b, r)) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FmulS(Op* op, ulong* x)
    {
        float a = *(float*)Vn(x, op->B), b = *(float*)Vn(x, op->C), r = a * b;
        uint bits = BitConverter.SingleToUInt32Bits(r);
        ulong fp = FpcrFpsr(x);
        // (a product that is finite and not zero has finite factors; a zero is the helper's: exact, or an underflow)
        if ((uint)fp != 0 || (bits & 0x7FFFFFFF) - SafeBits32 >= InfBits32 - SafeBits32) return false;
        if ((fp & FpsrIxcAbove) == 0 && MathF.FusedMultiplyAdd(a, b, -r) != 0) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FaddD(Op* op, ulong* x)
    {
        double a = *(double*)Vn(x, op->B), b = *(double*)Vn(x, op->C), r = a + b;
        ulong bits = BitConverter.DoubleToUInt64Bits(r);
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || !NormalOrZero(bits)) return false;
        if ((fp & FpsrIxcAbove) == 0 && IlTranslator.Rounded(a, b, r)) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FsubD(Op* op, ulong* x)
    {
        double a = *(double*)Vn(x, op->B), b = *(double*)Vn(x, op->C), r = a - b;
        ulong bits = BitConverter.DoubleToUInt64Bits(r);
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || !NormalOrZero(bits)) return false;
        if ((fp & FpsrIxcAbove) == 0 && IlTranslator.Rounded(a, -b, r)) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_FmulD(Op* op, ulong* x)
    {
        double a = *(double*)Vn(x, op->B), b = *(double*)Vn(x, op->C), r = a * b;
        ulong bits = BitConverter.DoubleToUInt64Bits(r);
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || (bits & 0x7FFFFFFFFFFFFFFF) - SafeBits64 >= InfBits64 - SafeBits64) return false;
        if ((fp & FpsrIxcAbove) == 0 && Math.FusedMultiplyAdd(a, b, -r) != 0) return false;
        SetLow(x, op->A, bits);
        return true;
    }

    /// <summary>FDIV of singles and of doubles (bit 22 of the word, which is Imm).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_Fdiv(Op* op, ulong* x)
    {
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0) return false;
        // (a quotient that is finite and not zero has a finite dividend and a finite divisor that is not zero)
        if (((uint)op->Imm & 1 << 22) != 0)
        {
            double a = *(double*)Vn(x, op->B), b = *(double*)Vn(x, op->C), r = a / b;
            ulong bits = BitConverter.DoubleToUInt64Bits(r);
            if ((bits & 0x7FFFFFFFFFFFFFFF) - SafeBits64 >= InfBits64 - SafeBits64 || (BitConverter.DoubleToUInt64Bits(a) & 0x7FFFFFFFFFFFFFFF) < SafeBits64) return false;
            if ((fp & FpsrIxcAbove) == 0 && Math.FusedMultiplyAdd(-r, b, a) != 0) return false;
            SetLow(x, op->A, bits);
        }
        else
        {
            float a = *(float*)Vn(x, op->B), b = *(float*)Vn(x, op->C), r = a / b;
            uint bits = BitConverter.SingleToUInt32Bits(r);
            if ((bits & 0x7FFFFFFF) - SafeBits32 >= InfBits32 - SafeBits32 || (BitConverter.SingleToUInt32Bits(a) & 0x7FFFFFFF) < SafeBits32) return false;
            if ((fp & FpsrIxcAbove) == 0 && MathF.FusedMultiplyAdd(-r, b, a) != 0) return false;
            SetLow(x, op->A, bits);
        }
        return true;
    }

    // ---- FCMP and FCMPE (they differ for a NaN, which is the helper's), with a register and with zero ----
    // The flags (less 8, equal 6, greater 2), or 0: not by the host. Without a branch on the order, which the
    // B.cond that follows branches on.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fp_FcmpS(Op* op, ulong* x)
    {
        float a = *(float*)Vn(x, op->B), b = *(float*)Vn(x, op->C);
        uint made = (a < b ? 8u : 0) | (a == b ? 6u : 0) | (a > b ? 2u : 0);
        return *(uint*)((byte*)x + KFpcr) == 0 ? made : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fp_FcmpD(Op* op, ulong* x)
    {
        double a = *(double*)Vn(x, op->B), b = *(double*)Vn(x, op->C);
        uint made = (a < b ? 8u : 0) | (a == b ? 6u : 0) | (a > b ? 2u : 0);
        return *(uint*)((byte*)x + KFpcr) == 0 ? made : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fp_FcmpZ(Op* op, ulong* x)
    {
        double a = ((uint)op->Imm & 1 << 22) != 0 ? *(double*)Vn(x, op->B) : *(float*)Vn(x, op->B);
        uint made = (a < 0 ? 8u : 0) | (a == 0 ? 6u : 0) | (a > 0 ? 2u : 0);
        return *(uint*)((byte*)x + KFpcr) == 0 ? made : 0;
    }

    // ---- bits: FMOV of an immediate and of a register, FABS, FNEG, FCSEL, FMOV to a register's upper half ----
    // (nothing of FPCR's is in them, and nothing of FPSR's comes of them)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fp_FmovImm(Op* op, ulong* x)
    {
        SetLow(x, op->A, (ulong)op->Imm);
    }

    /// <summary>FMOV of a register, FABS and FNEG: V[A] = V[B]'s low half AND Imm, and for FNEG its sign (C: 64 and the bit's place) the other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fp_FpBits(Op* op, ulong* x)
    {
        SetLow(x, op->A, (Vn(x, op->B)[0] & (ulong)op->Imm) ^ (ulong)(op->C >> 6) << (op->C & 63));
    }

    /// <summary>FCSEL: Imm's low 16 bits are the values of NZCV the condition holds for, a bit each; above them the bits of a single or a double.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fp_Fcsel(Op* op, ulong* x, uint f)
    {
        SetLow(x, op->A, Vn(x, ((op->Imm >> (int)f) & 1) != 0 ? op->B : op->C)[0] & (ulong)(op->Imm >> 16));
    }

    /// <summary>FMOV Vd.D[1], Xn.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fp_FmovHiX(Op* op, ulong* x)
    {
        Vn(x, op->A)[1] = x[op->B];
    }

    // ---- FSQRT (the host's is IEEE 754's: rounded once; of a number that is not negative it raises inexact at most) ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_Fsqrt(Op* op, ulong* x)
    {
        if (!FpSticky(x)) return false;
        if (((uint)op->Imm & 1 << 22) != 0)
        {
            double a = *(double*)Vn(x, op->B);
            if (!(a >= 0 && a <= double.MaxValue)) return false;
            SetLow(x, op->A, BitConverter.DoubleToUInt64Bits(Math.Sqrt(a)));
        }
        else
        {
            float a = *(float*)Vn(x, op->B);
            if (!(a >= 0 && a <= float.MaxValue)) return false;
            SetLow(x, op->A, BitConverter.SingleToUInt32Bits(MathF.Sqrt(a)));
        }
        return true;
    }

    // ---- FMADD, FMSUB, FNMADD, FNMSUB: the signs by the word (FpFused), then IlTranslator.Fused's cases while IXC is set ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_Fmadd(Op* op, ulong* x)
    {
        uint w = (uint)op->Imm;
        if (!FpSticky(x)) return false;
        // (a product that is finite and far from tiny has finite factors; one that is zero is the helper's)
        if ((w & 1 << 22) != 0)
        {
            ulong n = Vn(x, op->B)[0] ^ (ulong)(((w >> 21) ^ (w >> 15)) & 1) << 63, c = Vn(x, (w >> 10) & 31)[0] ^ (ulong)((w >> 21) & 1) << 63;
            double a = BitConverter.UInt64BitsToDouble(n), b = *(double*)Vn(x, op->C), d = BitConverter.UInt64BitsToDouble(c);
            double p = a * b, r = Math.FusedMultiplyAdd(a, b, d);
            ulong bits = BitConverter.DoubleToUInt64Bits(r);
            if ((c & 0x7FFFFFFFFFFFFFFF) >= InfBits64 || (BitConverter.DoubleToUInt64Bits(p) & 0x7FFFFFFFFFFFFFFF) - SafeBits64 >= InfBits64 - SafeBits64 || !NormalOrZero(bits)) return false;
            SetLow(x, op->A, bits);
        }
        else
        {
            uint n = (uint)Vn(x, op->B)[0] ^ (((w >> 21) ^ (w >> 15)) & 1) << 31, c = (uint)Vn(x, (w >> 10) & 31)[0] ^ ((w >> 21) & 1) << 31;
            float a = BitConverter.UInt32BitsToSingle(n), b = *(float*)Vn(x, op->C), d = BitConverter.UInt32BitsToSingle(c);
            float p = a * b, r = MathF.FusedMultiplyAdd(a, b, d);
            uint bits = BitConverter.SingleToUInt32Bits(r);
            if ((c & 0x7FFFFFFF) >= InfBits32 || (BitConverter.SingleToUInt32Bits(p) & 0x7FFFFFFF) - SafeBits32 >= InfBits32 - SafeBits32 || !NormalOrZero(bits)) return false;
            SetLow(x, op->A, bits);
        }
        return true;
    }

    // ---- integers to numbers: the host's conversion of a signed integer of 64 bits rounds once ----

    /// <summary>UCVTF Sd, Sn (the scalar of AdvSIMD): the low 32 bits of V[B], unsigned, to a single.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_UcvtfSS(Op* op, ulong* x)
    {
        long v = (uint)Vn(x, op->B)[0];
        float r = v;
        ulong fp = FpcrFpsr(x);
        if ((uint)fp != 0 || ((fp & FpsrIxcAbove) == 0 && (long)r != v)) return false;
        SetLow(x, op->A, BitConverter.SingleToUInt32Bits(r));
        return true;
    }

    /// <summary>
    /// SCVTF and UCVTF but those of an unsigned integer of 64 bits (and UCVTF Sd, Sn); C: bit 0 to a double, bit 1
    /// unsigned, bit 2 of 64 bits, bit 3 from V[B] (the scalar of AdvSIMD) and not from X[B].
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_CvtIF(Op* op, ulong* x)
    {
        int how = op->C;
        long v = (long)((how & 8) != 0 ? Vn(x, op->B)[0] : x[op->B]);
        if ((how & 4) == 0) v = (how & 2) != 0 ? (uint)v : (int)v;
        ulong fp = FpcrFpsr(x), bits;
        if ((uint)fp != 0) return false;
        bool sticky = (fp & FpsrIxcAbove) != 0;
        if ((how & 1) != 0)
        {
            // (32 bits are exact in a double; whether 64 are is the helper's to say)
            if (!sticky && (how & 4) != 0) return false;
            bits = BitConverter.DoubleToUInt64Bits(v);
        }
        else
        {
            float r = v;
            if (!sticky && ((how & 4) != 0 || (long)r != v)) return false;
            bits = BitConverter.SingleToUInt32Bits(r);
        }
        SetLow(x, op->A, bits);
        return true;
    }

    /// <summary>
    /// FCVTZS and FCVTZU to X[A], but to an unsigned integer of 64 bits: of a number inside the range (C: bit 0 a
    /// double, bit 1 unsigned, bit 2 to 64 bits). A NaN and a number outside the range raise IOC: the helper's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fp_Fcvtz(Op* op, ulong* x)
    {
        int how = op->C;
        double d = (how & 1) != 0 ? *(double*)Vn(x, op->B) : *(float*)Vn(x, op->B);
        ulong fp = FpcrFpsr(x), r;
        if ((uint)fp != 0) return false;
        if ((how & 4) != 0)
        {
            if (!(d >= -9223372036854775808.0 && d < 9223372036854775808.0)) return false;
            r = (ulong)(long)d;
        }
        else if ((how & 2) != 0)
        {
            if (!(d > -1.0 && d < 4294967296.0)) return false;
            r = (uint)(long)d;
        }
        else
        {
            if (!(d > -2147483649.0 && d < 2147483648.0)) return false;
            r = (uint)(int)d;
        }
        if ((fp & FpsrIxcAbove) == 0 && Math.Truncate(d) != d) return false;
        x[op->A] = r;
        return true;
    }

    /// <summary>
    /// The forms above by their kind (the flags, or <see cref="FpNo"/>), for the loops that are one method (<see cref="Loop"/>, LoopAlone): one call
    /// there for all of them, as the Vector form's helper is, so that the other forms of those loops are compiled
    /// as they were. The forms as methods have each its own code (tests/Rulidot.GuestCpu.Test/LoopSourceTests.cs).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint FpForm(Op* op, ulong* x, uint f)
    {
        switch ((Kind)op->Kind)
        {
            case Kind.FaddS: return Fp_FaddS(op, x) ? f : FpNo;
            case Kind.FsubS: return Fp_FsubS(op, x) ? f : FpNo;
            case Kind.FmulS: return Fp_FmulS(op, x) ? f : FpNo;
            case Kind.FaddD: return Fp_FaddD(op, x) ? f : FpNo;
            case Kind.FsubD: return Fp_FsubD(op, x) ? f : FpNo;
            case Kind.FmulD: return Fp_FmulD(op, x) ? f : FpNo;
            case Kind.Fdiv: return Fp_Fdiv(op, x) ? f : FpNo;
            case Kind.FcmpS: { uint made = Fp_FcmpS(op, x); return made != 0 ? made : FpNo; }
            case Kind.FcmpD: { uint made = Fp_FcmpD(op, x); return made != 0 ? made : FpNo; }
            case Kind.FcmpZ: { uint made = Fp_FcmpZ(op, x); return made != 0 ? made : FpNo; }
            case Kind.FmovImm: Fp_FmovImm(op, x); return f;
            case Kind.FpBits: Fp_FpBits(op, x); return f;
            case Kind.Fcsel: Fp_Fcsel(op, x, f); return f;
            case Kind.FmovHiX: Fp_FmovHiX(op, x); return f;
            case Kind.Fsqrt: return Fp_Fsqrt(op, x) ? f : FpNo;
            case Kind.Fmadd: return Fp_Fmadd(op, x) ? f : FpNo;
            case Kind.UcvtfSS: return Fp_UcvtfSS(op, x) ? f : FpNo;
            case Kind.CvtIF: return Fp_CvtIF(op, x) ? f : FpNo;
            case Kind.Fcvtz: return Fp_Fcvtz(op, x) ? f : FpNo;
            default: return FpNo;
        }
    }

    /// <summary>Whether the decoder makes the forms of this file (RULIDOT_CPU_FP_FORMS=0: none, every such word is the Vector form's).</summary>
    private static readonly bool s_fpForms = Environment.GetEnvironmentVariable("RULIDOT_CPU_FP_FORMS") != "0";

    /// <summary>
    /// The form of a scalar floating-point word that has one here, or <see cref="Kind.None"/>. The conditions are
    /// ScalarFp's, FpFused's and Simd's for the same words: a word that is no instruction there has no form here.
    /// A form that may leave its instruction to the helper keeps the word in Imm, as <see cref="Kind.Vector"/> does.
    /// </summary>
    private static Kind FpKind(Op* op, uint w)
    {
        if (!s_fpForms) return Kind.None;
        int type = (int)(w >> 22) & 3, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        bool sf = (int)w < 0, dbl = type == 1;
        op->Imm = w;
        if ((w & 0xFF000000) == 0x1F000000) return type > 1 ? Kind.None : Kind.Fmadd;
        if ((w & 0xDFBFFC00) == 0x5E21D800)
        {
            // SCVTF and UCVTF of AdvSIMD's scalars: 01 U 11110 0 sz 10000 11101 10 Rn Rd
            bool unsigned = (w & 1 << 29) != 0, wide = (w & 1 << 22) != 0;
            if (unsigned && !wide) return Kind.UcvtfSS;
            if (unsigned) return Kind.None;
            op->C = (byte)(8 | (wide ? 4 | 1 : 0));
            return Kind.CvtIF;
        }
        if ((w & 0x7F200000) != 0x1E200000) return Kind.None;
        switch ((w >> 10) & 3)
        {
            case 1:
                return Kind.None;
            case 2:
                if (sf || type > 1) return Kind.None;
                return ((w >> 12) & 15) switch
                {
                    0 => dbl ? Kind.FmulD : Kind.FmulS,
                    1 => Kind.Fdiv,
                    2 => dbl ? Kind.FaddD : Kind.FaddS,
                    3 => dbl ? Kind.FsubD : Kind.FsubS,
                    _ => Kind.None,
                };
            case 3:
                if (sf || type > 1) return Kind.None;
                op->Imm = (dbl ? -1L : 0xFFFFFFFFL) << 16 | CondMask((w >> 12) & 15);
                return Kind.Fcsel;
        }
        if ((w & 1 << 12) != 0)
        {
            if (sf || type > 1 || (w & 0x3E0) != 0) return Kind.None;
            op->Imm = (long)IlTranslator.FpImm((int)(w >> 13) & 0xFF, dbl);
            return Kind.FmovImm;
        }
        if ((w & 1 << 13) != 0)
        {
            if (sf || type > 1 || (w & 0xC007) != 0) return Kind.None;
            return (w & 1 << 3) != 0 ? Kind.FcmpZ : dbl ? Kind.FcmpD : Kind.FcmpS;
        }
        if ((w & 1 << 14) != 0)
        {
            if (sf || type > 1) return Kind.None;
            switch ((w >> 15) & 63)
            {
                case 0: op->Imm = dbl ? -1L : 0xFFFFFFFFL; op->C = 0; return Kind.FpBits;
                case 1: op->Imm = dbl ? 0x7FFFFFFFFFFFFFFF : 0x7FFFFFFFL; op->C = 0; return Kind.FpBits;
                case 2: op->Imm = dbl ? -1L : 0xFFFFFFFFL; op->C = (byte)(64 | (dbl ? 63 : 31)); return Kind.FpBits;
                case 3: return Kind.Fsqrt;
                default: return Kind.None;
            }
        }
        {
            if ((w & 1 << 15) != 0) return Kind.None;
            int how = (int)(w >> 16) & 31;
            if ((how & 7) >= 6)
            {
                // FMOV: of the zero register to a scalar, and of X to a register's upper half (the others are forms already)
                bool toVector = (how & 1) != 0;
                if (how >> 3 == 1 && sf && type == 2) return toVector && rn != 31 ? Kind.FmovHiX : Kind.None;
                if (how >> 3 != 0 || type != (sf ? 1 : 0) || !toVector || rn != 31) return Kind.None;
                op->Imm = 0;
                return Kind.FmovImm;
            }
            if (type > 1) return Kind.None;
            bool unsigned = (how & 1) != 0;
            if ((how & 7) is 2 or 3)
            {
                if (how >> 3 != 0 || rn == 31 || (unsigned && sf)) return Kind.None;
                op->C = (byte)((dbl ? 1 : 0) | (unsigned ? 2 : 0) | (sf ? 4 : 0));
                return Kind.CvtIF;
            }
            if (how is not (0b11000 or 0b11001) || rd == 31 || (unsigned && sf)) return Kind.None;
            op->C = (byte)((dbl ? 1 : 0) | (unsigned ? 2 : 0) | (sf ? 4 : 0));
            return Kind.Fcvtz;
        }
    }
}
