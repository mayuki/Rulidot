// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Rulidot.GuestCpu.Asm;

namespace Rulidot.GuestCpu;

// SHA-256 and SHA-1 where the host has no SHA extension (Intel's servers before Ice Lake, its desktops before
// Rocket Lake). The rounds are the algorithm's own on general registers, the schedule's steps shifts of vectors.
// Each instruction was the interpreter's there before, which generated code was left and entered again for:
// SHA-256 took twice as long as with the interpreter alone.
internal unsafe sealed partial class Translator
{
    // ---- host registers lent by the guest's ----

    // Rounds work on more values than the scratch registers hold. The guest registers that live in the ones below go
    // to their places in the register file meanwhile, and come back after: nothing between leaves generated code.
    private static ReadOnlySpan<int> Lent => [RBP, R11, R10, R9, R8, RDI];

    private void Borrow(int count)
    {
        foreach (int h in Lent[..count])
            if (Array.IndexOf(_map, h) is >= 0 and int g) a.MovMR(true, R14, CpuEngine.Reg(g), h);
    }

    private void GiveBack(int count)
    {
        foreach (int h in Lent[..count])
            if (Array.IndexOf(_map, h) is >= 0 and int g) a.MovRM(true, h, R14, CpuEngine.Reg(g));
    }

    // ---- SHA-256 ----

    /// <summary>The pairs of SHA256H and SHA256H2 made as one (for the tests).</summary>
    public long Sha256Pairs;

    /// <summary>
    /// SHA256H and SHA256H2 at i and i + 1, in either order, where they are a pair on the same words
    /// (<see cref="IlTranslator.Sha256Pair"/>): the rounds that both are, once, and both results.
    /// </summary>
    private bool Sha256Together(int i)
    {
        if (_sha || !_bmi2 || !IlTranslator.Sha256Pair(_insn.AsSpan(0, _count), i, out int abcd, out int efgh, out int wk)) return false;
        int d = (int)_insn[i] & 31, d2 = (int)_insn[i + 1] & 31;
        bool first = (_insn[i] & 0x1000) == 0; // (SHA256H comes first)
        Sha256Rounds(abcd, efgh, wk, first ? d : d2, first ? d2 : d);
        Sha256Pairs++;
        return true;
    }

    /// <summary>
    /// Four rounds of SHA-256 from V[abcd], V[efgh] and V[wk] (the schedule's words with the constants added), and
    /// the halves of the state that are wanted, to V[toAbcd] and V[toEfgh] (-1: not wanted).
    /// </summary>
    /// <remarks>
    /// A round makes one new word of each half and has no more use for the last of each. So the oldest words are
    /// operands in the register file, and a new one goes where the word that its round used up is (or is in the
    /// copy that the result goes to): rounds 0 to 3 use up, and fill, the words 3 to 0. In registers are the other
    /// three of each half; which one has which changes with every round, here and not in the code. The words are
    /// read as the rounds before have written them, one by one: a store that is on its way to memory gives a load
    /// all of what it reads or makes it wait, and a vector is four of these stores.
    /// </remarks>
    private void Sha256Rounds(int abcd, int efgh, int wk, int toAbcd, int toEfgh)
    {
        bool abcdWanted = toAbcd >= 0, efghWanted = toEfgh >= 0;
        int lent = abcdWanted ? 6 : 3; // (efgh alone rests on the words of abcd as they are, not on the new ones)
        int x = Vr(abcd), y = Vr(efgh);
        // (wk in a register that is written before its last word is read: from a vector register)
        bool copied = wk == toAbcd || wk == toEfgh;
        if (copied) Ld(X0, wk);
        Borrow(lent);
        int e = Lent[0], f = Lent[1], g = Lent[2], first = Lent[3], b = Lent[4], bc = Lent[5], t = RAX, u = RCX, v = RDX;
        a.MovRM(false, e, R14, y); a.MovRM(false, f, R14, y + 4); a.MovRM(false, g, R14, y + 8);
        if (abcdWanted)
        {
            a.MovRM(false, first, R14, x); a.MovRM(false, b, R14, x + 4);
            a.MovRR(false, bc, b); a.AluRM(XOR, false, bc, R14, x + 8);
        }
        for (int i = 0; i < 4; i++)
        {
            int last = 12 - 4 * i;
            // t = h + wk + Ch(e, f, g) + Sigma1(e); Ch's two parts have no bit in common, so they are added one by one,
            // and what every round waits for, e, goes into the sum last
            if (copied) a.VI(P66, M3A, 0x16, X0, 0, t, i); else a.MovRM(false, t, R14, Vr(wk) + 4 * i);
            a.AluRM(ADD, false, t, R14, y + last);
            a.V(P0, M38, 0xF2, g, e, g); // andn
            a.Alu(ADD, false, t, g);
            a.MovRR(false, g, f); a.Alu(AND, false, g, e);
            a.Alu(ADD, false, t, g);
            Sigma32(u, v, e, 6, 11, 25);
            a.Alu(ADD, false, t, u);
            if (efghWanted || i < 3)
            {
                // the new e: d + t
                a.MovRM(false, g, R14, x + last);
                a.Alu(ADD, false, g, t);
                if (efghWanted) a.MovMR(false, R14, Vr(toEfgh) + last, g);
            }
            (e, f, g) = (g, e, f);
            if (!abcdWanted) continue;
            // the new a: t + Maj(a, b, c) + Sigma0(a), with Maj as ((a ^ b) & (b ^ c)) ^ b, whose a ^ b is the next round's b ^ c
            a.MovRR(false, u, first); a.Alu(XOR, false, u, b);
            a.Alu(AND, false, bc, u); a.Alu(XOR, false, bc, b);
            a.Alu(ADD, false, bc, t);
            Sigma32(t, v, first, 2, 13, 22);
            a.Alu(ADD, false, bc, t);
            a.MovMR(false, R14, Vr(toAbcd) + last, bc);
            (first, b, bc, u) = (bc, first, u, b);
        }
        GiveBack(lent);
    }

    /// <summary>dst = the 32 bits of src turned right by each of three amounts, the three combined. t is used.</summary>
    private void Sigma32(int dst, int t, int src, int one, int two, int three)
    {
        a.Rorx(dst, src, one, w: false);
        a.Rorx(t, src, two, w: false);
        a.Alu(XOR, false, dst, t);
        a.Rorx(t, src, three, w: false);
        a.Alu(XOR, false, dst, t);
    }

    /// <summary>SHA256SU0: to each word of Vd the small sigma0 of the word after it (after the last, Vn's first).</summary>
    private void Sha256Schedule0(int rd, int rn)
    {
        Ld(X0, rd); Ld(X1, rn);
        a.VI(P66, M3A, 0x0F, X1, X1, X0, 4);
        ShiftImm(2, 2, X2, X1, 3);
        foreach (int by in (ReadOnlySpan<int>)[7, 18])
        {
            ShiftImm(2, 2, X3, X1, by); a.V(P66, M0F, 0xEF, X2, X2, X3);
            ShiftImm(6, 2, X3, X1, 32 - by); a.V(P66, M0F, 0xEF, X2, X2, X3);
        }
        a.V(P66, M0F, 0xFE, X0, X0, X2);
        St(rd, X0);
    }

    /// <summary>
    /// SHA256SU1: to each word of Vd the word of Vn and Vm seven before the one it becomes, and the small sigma1 of the
    /// one two before: Vm's last two for the first two words, and these for the last two.
    /// </summary>
    private void Sha256Schedule1(int rd, int rn, int rm)
    {
        const ulong Even = 0x0B0A0908_03020100, None = 0x80808080_80808080;
        Ld(X1, rm);
        a.VMI(P66, M3A, 0x0F, X0, X1, R14, -1, Vr(rn), 4);
        Op(P66, M0F, 0xFE, X0, X0, rd);
        // (a word twice in a half turns there by a shift of the half, whose lower word is the result)
        a.VI(P66, M0F, 0x70, X1, 0, X1, 0xFA);
        Turns();
        OpC(P66, M38, 0x00, X2, X2, Even, None);
        a.V(P66, M0F, 0xFE, X0, X0, X2);
        a.VI(P66, M0F, 0x70, X1, 0, X0, 0x50);
        Turns();
        OpC(P66, M38, 0x00, X2, X2, None, Even);
        a.V(P66, M0F, 0xFE, X0, X0, X2);
        St(rd, X0);

        void Turns()
        {
            ShiftImm(2, 2, X2, X1, 10);
            ShiftImm(2, 3, X3, X1, 17); a.V(P66, M0F, 0xEF, X2, X2, X3);
            ShiftImm(2, 3, X3, X1, 19); a.V(P66, M0F, 0xEF, X2, X2, X3);
        }
    }

    // ---- SHA-1 ----

    /// <summary>SHA1C, SHA1P, SHA1M (opcode 0, 1, 2): four rounds on a, b, c, d in Vd and e in Vn's first word, with Vm's words.</summary>
    private void Sha1Rounds(int opcode, int rd, int rn, int rm)
    {
        const int Count = 4;
        Borrow(Count);
        Span<int> s = [Lent[0], Lent[1], Lent[2], Lent[3], RAX]; // a to e
        for (int k = 0; k < 4; k++) a.MovRM(false, s[k], R14, Vr(rd) + 4 * k);
        a.MovRM(false, s[4], R14, Vr(rn));
        for (int i = 0; i < 4; i++)
        {
            int e = s[4], b = s[1], c = s[2], d = s[3];
            a.AluRM(ADD, false, e, R14, Vr(rm) + 4 * i);
            a.MovRR(false, RCX, c);
            a.Alu(XOR, false, RCX, d);
            switch (opcode)
            {
                case 0: a.Alu(AND, false, RCX, b); a.Alu(XOR, false, RCX, d); break; // b chooses c or d
                case 1: a.Alu(XOR, false, RCX, b); break;
                default:
                    // the majority: what c and d agree on, and b where they do not (no bit in common, so added one by one)
                    a.Alu(AND, false, RCX, b);
                    a.MovRR(false, RDX, c); a.Alu(AND, false, RDX, d);
                    a.Alu(ADD, false, e, RDX);
                    break;
            }
            a.Alu(ADD, false, e, RCX);
            a.Rorx(RCX, s[0], 27, w: false);
            a.Alu(ADD, false, e, RCX);
            a.Rorx(b, b, 2, w: false);
            (s[0], s[1], s[2], s[3], s[4]) = (e, s[0], b, c, d);
        }
        for (int k = 0; k < 4; k++) a.MovMR(false, R14, Vr(rd) + 4 * k, s[k]);
        GiveBack(Count);
    }
}
