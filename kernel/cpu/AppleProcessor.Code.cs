// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Rulidot.GuestCpu.AppleHypervisor;

namespace Rulidot.GuestCpu;

// The machine's own code, at EL1: the exception vectors, the loop that waits for the engine's word in the box, the way
// to the guest's code at EL0 and the way back. It calls nothing, has no stack, and keeps nothing but what is in the
// box: while the guest's code runs, EL1's stack pointer is where the guest's registers are stored.
internal sealed unsafe partial class AppleProcessor
{
    // Where struct kw_regs has the guest's registers
    private const int RegsSp = 248, RegsNzcv = 264, RegsFpcr = 268, RegsFpsr = 272, RegsTpidr = 280, RegsV = 288;

    private const uint DsbIsh = 0xD5033B9F, DsbIshst = 0xD5033A9F, DmbIsh = 0xD5033BBF, Isb = 0xD5033FDF, Eret = 0xD69F03E0;
    private const uint TlbiAll = 0xD508831F, TlbiPage = 0xD5088320, TlbiAsid = 0xD5088340, IcAll = 0xD508711F; // (all ...IS)
    private const int Lo = 3;

    private static uint Hvc(int call) => 0xD4000002 | (uint)call << 5;
    private static uint Ldar(int t, int n) => 0xC8DFFC00 | (uint)n << 5 | (uint)t;
    private static uint Stlr(int t, int n) => 0xC89FFC00 | (uint)n << 5 | (uint)t;

    // Registers of the system, as MRS and MSR have them (hv_sys_reg_t's numbers are the same fields)
    private static uint System(uint register) => register << 5;
    private static readonly uint s_spEl0 = System(0xC208), s_elr = System(Elr), s_spsr = System(Spsr), s_esr = System(Esr), s_far = System(Far),
        s_tpidr0 = System(0xDE82), s_tpidr1 = System(Tpidr1), s_ttbr0 = System(Ttbr0), s_counter = System(0xDF02),
        s_timer = System(CntvCtl), s_timerEnd = System(CntvCval);

    /// <summary>Writes the code (a page of the host's has room for it) and gives where it starts.</summary>
    private static int WriteCode(byte* at)
    {
        const int Sp = Arm64Asm.Sp, Zr = Arm64Asm.Zr, Box = 19, Turn = 20;
        var a = new Arm64Asm();
        List<nint> toLeave = [];

        // The vectors. From EL0: a synchronous exception, and an interrupt (the end of a slice, or the host's). All else
        // is an error of this code
        for (int vector = 0; vector < 16; vector++)
        {
            a.P = at + vector * 0x80;
            if (vector is 8 or 9 or 10)
            {
                a.Stp(0, 1, Sp, 0);
                a.MovI(0, vector == 8 ? KindException : KindInterrupt);
                toLeave.Add((nint)a.Branch(Arm64Asm.WordB));
            }
            else
            {
                a.Emit(Hvc(CallFailed));
                a.B(a.P);
            }
        }
        a.P = at + 0x800;

        // ---- the way out of the guest's code: its registers to where the kernel has them ----
        foreach (nint from in toLeave) a.Patch((byte*)from, a.P);
        for (int r = 2; r < 30; r += 2) a.Stp(r, r + 1, Sp, r * 8);
        a.Str(3, 30, Sp, 240);
        a.Mrs(1, s_esr);
        byte* resume = ClockScale != default ? ReadCounter() : null;
        a.Mrs(2, s_spEl0);
        a.Mrs(3, s_elr);
        a.Stp(2, 3, Sp, RegsSp);
        a.Mrs(4, s_spsr);
        a.AndI(true, 4, 4, 0xF0000000);
        a.Mrs(5, Arm64Asm.Fpcr);
        a.Mrs(6, Arm64Asm.Fpsr);
        a.Mrs(7, s_tpidr0);
        a.Str(2, 4, Sp, RegsNzcv);
        a.Str(2, 5, Sp, RegsFpcr);
        a.Str(2, 6, Sp, RegsFpsr);
        a.Str(3, 7, Sp, RegsTpidr);
        for (int v = 0; v < 32; v += 2) a.StpQ(v, v + 1, Sp, RegsV + 16 * v);
        // and what there is to say, to the box
        a.Mrs(Box, s_tpidr1);
        a.Mrs(2, s_far);
        a.Mrs(3, s_counter);
        a.Msr(s_timer, Zr);
        a.Str(3, 0, Box, BoxKind);
        a.Str(3, 1, Box, BoxEsr);
        a.Str(3, 2, Box, BoxFar);
        a.Str(3, 3, Box, BoxLeft);
        byte* noInterrupt = a.Branch(Arm64Asm.WordCbz(true, 0));
        a.Emit(Isb);
        a.Emit(Hvc(CallInterrupt)); // (the interrupt is taken: the thread lets go of it, and of the timer)
        a.Patch(noInterrupt, a.P);
        a.Ldr(3, Turn, Box, BoxGo);
        a.AddI(4, Box, BoxDone);
        a.Emit(Stlr(Turn, 4));
        a.Emit(DmbIsh);
        a.Ldr(3, 5, Box, BoxEngineSleeps);
        byte* engineWaits = a.Branch(Arm64Asm.WordCbz(true, 5));
        a.Emit(Hvc(CallWake));
        a.Patch(engineWaits, a.P);

        // ---- waiting for the engine's word ----
        byte* wait = a.P;
        a.Mrs(Box, s_tpidr1);
        a.Ldr(3, Turn, Box, BoxDone);
        a.Ldr(3, 3, Box, BoxSpin);
        a.Mrs(2, s_counter);
        a.AddRR(true, 2, 2, 3);
        byte* spin = a.P;
        a.Emit(Ldar(0, Box)); // (BoxGo)
        a.CmpRR(true, 0, Turn);
        byte* go = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Ne));
        a.Mrs(4, s_counter);
        a.CmpRR(true, 4, 2);
        a.Patch(a.Branch(Arm64Asm.WordBCond(Lo)), spin);
        // Long enough: it says that it sleeps, looks once more, and its thread does
        a.MovI(5, 1);
        a.Str(3, 5, Box, BoxProcessorSleeps);
        a.Emit(DmbIsh);
        a.Emit(Ldar(0, Box));
        a.CmpRR(true, 0, Turn);
        byte* awake = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Ne));
        a.Emit(Hvc(CallPark));
        a.Patch(awake, a.P);
        a.Str(3, Zr, Box, BoxProcessorSleeps);
        a.B(wait);

        // ---- what is to be forgotten first ----
        a.Patch(go, a.P);
        a.Ldr(3, 1, Box, BoxOps);
        byte* nothing = a.Branch(Arm64Asm.WordCbz(true, 1));
        a.Emit(DsbIshst);
        byte* noCode = a.Branch(Arm64Asm.WordTbz(1, 0));
        a.Emit(IcAll);
        a.Patch(noCode, a.P);
        byte* notAll = a.Branch(Arm64Asm.WordTbz(1, 1));
        a.Emit(TlbiAll);
        a.Patch(notAll, a.P);
        Each(OpAsidShift, 8, BoxAsids, TlbiAsid);
        Each(OpPageShift, 16, BoxPages, TlbiPage);
        a.Emit(DsbIsh);
        a.Emit(Isb);
        byte* stays = a.Branch(Arm64Asm.WordTbz(1, 2));
        a.Emit(Hvc(CallQuit));
        a.Patch(stays, a.P);
        a.Patch(nothing, a.P);

        // ---- the way to the guest's code ----
        a.Ldr(3, 0, Box, BoxRegs);
        a.Ldr(3, 1, Box, BoxSpace);
        a.Msr(s_ttbr0, 1);
        a.MovToSp(0);
        a.Ldp(2, 3, Sp, RegsSp);
        a.Msr(s_spEl0, 2);
        a.Msr(s_elr, 3);
        a.Ldr(2, 4, Sp, RegsNzcv);
        a.AndI(true, 4, 4, 0xF0000000); // (the flags, and of PSTATE nothing else: EL0, AArch64, interrupts on)
        a.Msr(s_spsr, 4);
        a.Ldr(2, 5, Sp, RegsFpcr);
        a.Ldr(2, 6, Sp, RegsFpsr);
        a.Msr(Arm64Asm.Fpcr, 5);
        a.Msr(Arm64Asm.Fpsr, 6);
        a.Ldr(3, 7, Sp, RegsTpidr);
        a.Msr(s_tpidr0, 7);
        for (int v = 0; v < 32; v += 2) a.LdpQ(v, v + 1, Sp, RegsV + 16 * v);
        // The time it has, from now on
        a.Ldr(3, 8, Box, BoxSlice);
        a.Ldr(3, 9, Box, BoxStop);
        a.MovI(10, 1);
        a.Mrs(11, s_counter);
        a.AddRR(true, 8, 11, 8);
        a.AddRR(true, 9, 11, 9);
        a.Str(3, 11, Box, BoxEntered);
        a.Str(3, 8, Box, BoxEnd);
        a.Msr(s_timerEnd, 9);
        a.Msr(s_timer, 10);
        if (resume != null) a.Patch(resume, a.P);
        for (int r = 2; r < 30; r += 2) a.Ldp(r, r + 1, Sp, r * 8);
        a.Ldr(3, 30, Sp, 240);
        a.Ldp(0, 1, Sp, 0);
        a.Emit(Eret);

        // ---- the start ----
        // (nothing that a processor before it has left is believed)
        int start = (int)(a.P - at);
        a.Emit(TlbiAll);
        a.Emit(DsbIsh);
        a.Emit(Isb);
        a.B(wait);
        if (a.P - at > CodeBytes) throw new InvalidOperationException("the machine's code is longer than its page");
        return start;

        // All integer registers have been saved. On a clock read, branch straight to
        // their restore. Otherwise fall through with x0 (kind) and x1 (ESR) intact.
        byte* ReadCounter()
        {
            // Only a synchronous MRS CNTVCT_EL0, with any Rt. Interrupts can have a stale ESR.
            byte* interrupt = a.Branch(Arm64Asm.WordCbz(true, 0, nonzero: true));
            a.AndI(false, 2, 1, 0xFFFFFC1F);
            a.MovI(3, 0x6234F801);
            a.CmpRR(false, 2, 3);
            byte* other = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Ne));
            a.Mrs(4, s_tpidr1);
            a.Ldp(2, 3, 4, BoxClock);
            byte* countInstructions = a.Branch(Arm64Asm.WordCbz(true, 2));

            // floor(ticks * numer / denom) + Offset - Start. Split off the remainder
            // before multiplying so that even a long host uptime cannot wrap the product.
            a.Mrs(4, s_counter);
            a.MovI(5, ClockScale.Denominator);
            a.MovI(6, ClockScale.Numerator);
            a.Emit(0x9AC50887); // udiv x7, x4, x5
            a.Emit(0x9B0590E4); // msub x4, x7, x5, x4
            a.Emit(0x9B067C84); // mul  x4, x4, x6
            a.Emit(0x9AC50884); // udiv x4, x4, x5
            a.Emit(0x9B0610E4); // madd x4, x7, x6, x4
            a.AddRR(true, 4, 4, 3);

            // Write the saved Rt, except XZR (slot 31 holds SP). Return under the same
            // slice timer, with EL0's flags, FP state and thread pointer still in place.
            a.Ubfx(1, 1, 5, 5);
            a.MovI(2, 31);
            a.CmpRR(true, 1, 2);
            byte* discard = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Eq));
            a.AddRR(true, 1, Zr, 1, 3);
            a.StrRR(3, 4, Sp, 1);
            a.Patch(discard, a.P);
            a.Mrs(2, s_elr);
            a.AddI(2, 2, 4);
            a.Msr(s_elr, 2);
            byte* back = a.Branch(Arm64Asm.WordB);
            a.Patch(interrupt, a.P);
            a.Patch(other, a.P);
            a.Patch(countInstructions, a.P);
            return back;
        }

        // A TLBI for each of the operands in the box, as many as the operations' word says
        void Each(int shift, int width, int list, uint tlbi)
        {
            a.Ubfx(2, 1, shift, width);
            byte* none = a.Branch(Arm64Asm.WordCbz(true, 2));
            a.AddI(3, Box, list);
            byte* next = a.P;
            a.Emit(0xF8408464); // ldr x4, [x3], #8
            a.Emit(tlbi | 4);
            a.AddI12(true, 2, 2, 1, sub: true);
            a.Patch(a.Branch(Arm64Asm.WordCbz(true, 2, nonzero: true)), next);
            a.Patch(none, a.P);
        }
    }
}
