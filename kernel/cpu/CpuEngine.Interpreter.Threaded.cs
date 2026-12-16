// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

// The interpreter's loop as no loop: each form of an instruction is a method of its own, which ends in a call of
// the next op's form, found by the op's kind in a table. The runtime's JIT makes a jump of a call that a method
// ends in, where the method it calls takes no more room for its arguments than the method itself was given (they
// all take the same), so that a form's code is its few instructions, a load of the next form's address and a jump
// there: no jump table of a switch with its check of the range, and nothing of the other forms in the registers.
//
// What an interpreter costs is the jumps by the next op's form that the host does not predict: a third of them
// in real programs, each some twenty cycles, of which the way from the op to the jump's target is a part. Here
// that way is two loads; in the loops of one method (CpuEngine.Interpreter.cs, CpuEngine.Interpreter.Alone.g.cs)
// it is two loads, an addition and the bounds of a table, and the forms share what registers the method has.
//
// The forms' methods are made from the loop itself (CpuEngine.Interpreter.Threaded.g.cs, by
// tests/Rulidot.GuestCpu.Test/LoopSourceTests.cs), so that they are no other forms than the loop's. What the
// loop's forms share is here: where a stretch ends (GoOn: the loop's `taken`, `other` and `on`), a page's end,
// and the ways back to Interpret.
//
// A jump in a call's place is the JIT's choice and no promise of the runtime's: where it is not made (code that
// is not optimized, a runtime that interprets, another JIT) every instruction would be a frame on the stack. So
// the engine asks first (FormsJump: whether a row of forms leaves the stack where it was), and runs the loop of
// one method where they do not. And the forms never run more than FormsMost instructions without coming back
// to LoopThreaded: that bounds the stack where one form should end in a call after all, and it is where the
// runtime can stop the thread (for a garbage collection), which in a row of jumps it cannot.
//
// The arguments, in the order that keeps the most used in registers where there are only four for them
// (Windows on x64: the op, the registers, NZCV and the count; the engine's state and the lap are then read from
// the stack by the forms that want them).
public sealed unsafe partial class CpuEngine
{
    /// <summary>A form's method (for what asks the runtime about one: <see cref="CompileLoops"/>).</summary>
    private delegate Why FormCode(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap);

    /// <summary>How many instructions the forms run at most before they come back to <see cref="LoopThreaded"/>.</summary>
    private const int FormsMost = 8192;

    /// <summary>
    /// The forms' code by <see cref="Kind"/> (256 of them: a kind is a byte, and one without a form is run from
    /// its word), and behind them <see cref="GoOn"/>'s (<see cref="GoOnAt"/>): what the forms jump to is found
    /// here, because the table can be told where the code itself is (<see cref="CodeOf"/>).
    /// </summary>
    private static readonly nint* s_forms = NewForms();

    private const int GoOnAt = 256;

    private static nint* NewForms()
    {
        nint* forms = (nint*)NativeMemory.Alloc(GoOnAt + 1, (nuint)sizeof(nint));
        for (int i = 0; i < 256; i++) forms[i] = (nint)(delegate*<Op*, ulong*, uint, int, byte*, Lap*, Why>)&LeftSlow;
        FillForms(forms);
        forms[GoOnAt] = (nint)(delegate*<Op*, ulong*, uint, int, byte*, Lap*, Why>)&GoOn;
        return forms;
    }

    /// <summary>On at an op: its form.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Why NextForm(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
        => ((delegate*<Op*, ulong*, uint, int, byte*, Lap*, Why>)s_forms[op->Kind])(op, x, f, left, state, lap);

    /// <summary><see cref="GoOn"/>, as the forms reach it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Why Go(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
        => ((delegate*<Op*, ulong*, uint, int, byte*, Lap*, Why>)s_forms[GoOnAt])(op, x, f, left, state, lap);

    /// <summary>
    /// The interpreter's loop for an engine that makes no blocks, by forms that jump to one another: as
    /// <see cref="LoopAlone"/>, and where <see cref="FormsJump"/> says that they do.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why LoopThreaded(ulong* x, byte* state, Lap* lap)
    {
        int run = Math.Min(lap->Left, FormsMost), held = lap->Left - run;
        Why why;
        if (lap->Jump)
        {
            // (the instruction at At has run, from its word, and branched to Target)
            lap->Jump = false;
            why = GoOn((Op*)lap->Target, x, lap->F, run - 1, state, lap);
        }
        else why = NextForm((Op*)(lap->ToOp + ((nint)lap->At << 2)), x, lap->F, run, state, lap);
        while (true)
        {
            int left = lap->Left;
            lap->Left = left + held;
            // The forms came back because they had run all they were given, of which there is more: on at the pc
            // they left (which may be where the run loop must look: GoOn says)
            if (why != Why.Done || left != 0 || held == 0) return why;
            run = Math.Min(held, FormsMost);
            held -= run;
            why = GoOn((Op*)lap->Target, x, lap->F, run, state, lap);
        }
    }

    /// <summary>
    /// A stretch has ended, and its last instruction is counted: on at a pc, where that is in a page the loop
    /// goes on in (this one, or one it has been in that the engine still has where it was) and nothing waits for
    /// the run loop. (The loop's `taken`, `other` and `on`.)
    /// </summary>
    /// <param name="pc">
    /// The pc, in the argument that is the op everywhere else: it is in a register so, and the way from a
    /// branch's target to the form there, which the host waits for when it has not predicted that form, does not
    /// lead through memory.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why GoOn(Op* pc, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        ulong target = (ulong)pc;
        byte* source = lap->Source;
        nint toOp = lap->ToOp;
        if (left <= 0 || (target & 3) != 0) goto back;
        if (((target ^ (ulong)((nint)source + lap->ToPc)) & ~0xFFFUL) != 0)
        {
            // Another page: where the loop has been in it and the engine still has it at that address
            Reached* pages = lap->Pages;
            if (pages == null) goto back;
            ulong vpage = target >> 12;
            Reached* r = pages + (vpage & (ReachedPages - 1));
            uint id = *(uint*)(state + SSlots + (long)(vpage & (SlotCount - 1)) * 4);
            if (id == 0 || r->Id != id || r->Vpage != vpage) goto back;
            if (**(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto back;
            source = r->Source;
            toOp = r->ToOp;
            lap->Source = source;
            lap->ToOp = toOp;
            lap->ToPc = (nint)(target & ~0xFFFUL) - (nint)source;
        }
        else if (**(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto back;
        lap->More++;
        return NextForm((Op*)(toOp + ((nint)(source + (target & 0xFFF)) << 2)), x, f, left, state, lap);

    back:
        // (where the instruction is that the stretch ended at, nobody asks: the pc is what is gone on at)
        lap->Target = target;
        lap->Left = left;
        lap->F = f;
        return Why.Done;
    }

    /// <summary>The op after a page's last: nothing has run here, and the pc is the next page's first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why PageEnded(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        return Go((Op*)((nint)AtOf(op, lap->ToOp) + lap->ToPc), x, f, left, state, lap);
    }

    /// <summary>Back to <see cref="Interpret"/> at op, which has not run: the instructions asked for have, or something waits for the run loop.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Why LeftDone(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        byte* at = AtOf(op, lap->ToOp);
        lap->Target = (ulong)((nint)at + lap->ToPc);
        lap->At = at;
        lap->Left = left;
        lap->F = f;
        return Why.Done;
    }

    /// <summary>Back to <see cref="Interpret"/>: the instruction at op is to run from its word.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Why LeftSlow(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        lap->At = AtOf(op, lap->ToOp);
        lap->Left = left;
        lap->F = f;
        return Why.Slow;
    }

    /// <summary>Back to <see cref="Interpret"/>: the instruction at op has no decoded form yet.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Why LeftDecode(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        lap->At = AtOf(op, lap->ToOp);
        lap->Left = left;
        lap->F = f;
        return Why.Decode;
    }

    // ---- whether the forms jump ----

    private static readonly Lock s_formsAsked = new();
    private static int s_formsJump; // (0: not asked yet; 1: they do; -1: they do not)

    /// <summary>
    /// Whether a form's call of the next op's form is a jump here: asked of a row of forms once, by where the
    /// stack is behind them.
    /// </summary>
    private static bool FormsJump()
    {
        int jump = Volatile.Read(ref s_formsJump);
        if (jump != 0) return jump > 0;
        lock (s_formsAsked)
        {
            if (s_formsJump == 0)
            {
                bool they;
                try { they = AskForms(); }
                catch (Exception) { they = false; }
                Volatile.Write(ref s_formsJump, they ? 1 : -1);
            }
            return s_formsJump > 0;
        }
    }

    /// <summary>The kind of no instruction that <see cref="AskForms"/> gives a form of its own while it asks.</summary>
    private const int AskKind = 255;

    private static bool AskForms()
    {
        // A form that says where the stack is: alone, and behind a row of NOPs (which jump to it, or call it)
        const int Row = 64;
        Op* ops = NewOps();
        nint had = s_forms[AskKind];
        try
        {
            s_forms[AskKind] = (nint)(delegate*<Op*, ulong*, uint, int, byte*, Lap*, Why>)&FormAsked;
            Lap lap = default;
            ops[0].Kind = AskKind;
            nint alone = Asked(ops, &lap);
            for (int i = 0; i < Row; i++) ops[i].Kind = (byte)Kind.Nop;
            ops[Row].Kind = AskKind;
            nint behind = Asked(ops, &lap);
            return alone != 0 && alone == behind;
        }
        finally
        {
            s_forms[AskKind] = had;
            NativeMemory.AlignedFree(ops);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Asked(Op* ops, Lap* lap)
    {
        lap->Target = 0;
        NextForm(ops, null, 0, 1 << 20, null, lap);
        return (nint)lap->Target;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Why FormAsked(Op* op, ulong* x, uint f, int left, byte* state, Lap* lap)
    {
        byte here = 0;
        lap->Target = (ulong)(nint)(&here);
        return Why.Done;
    }

    /// <summary>
    /// The forms' methods compiled ahead of their first run (each is compiled once, with every optimization), and
    /// the table told where each one's code is.
    /// </summary>
    private static void CompileForms()
    {
        foreach (var (kind, code) in FormMethods())
        {
            RuntimeMethodHandle form = code.Method.MethodHandle;
            RuntimeHelpers.PrepareMethod(form);
            s_forms[(int)kind] = CodeOf(form.GetFunctionPointer());
        }
        RuntimeMethodHandle goOn = new FormCode(GoOn).Method.MethodHandle;
        RuntimeHelpers.PrepareMethod(goOn);
        s_forms[GoOnAt] = CodeOf(goOn.GetFunctionPointer());
        RuntimeHelpers.PrepareMethod(new FormCode(PageEnded).Method.MethodHandle);
        RuntimeHelpers.PrepareMethod(new LoopCode(LoopThreaded).Method.MethodHandle);
    }

    /// <summary>
    /// Where a method's code is, by the address that the runtime gives for the method (which it must, for a
    /// method that it may compile again: the address is of a few instructions of its own that jump to the code
    /// there is now). A jump from form to form that goes by them is two jumps, and the host has both to predict:
    /// in a row of forms that it predicts, a third more time. So where those instructions are a jump through a
    /// place in memory that holds the code's address (which is what they are in CoreCLR, on x64 and on arm64),
    /// and the method has been compiled, the answer is that address; anywhere else, the address as it was given,
    /// which is right as it is.
    /// </summary>
    /// <remarks>
    /// The forms are compiled once (<see cref="MethodImplOptions.AggressiveOptimization"/>), so their code stays
    /// where it is. Should the runtime compile one again all the same (a profiler that asks for it), the code of
    /// before is still code of the method.
    /// </remarks>
    private static nint CodeOf(nint method)
    {
        byte* at = (byte*)method;
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64:
                // jmp [rip + d]
                if (at[0] == 0xFF && at[1] == 0x25)
                {
                    nint code = *(nint*)(at + 6 + *(int*)(at + 2));
                    // (not compiled yet: the jump is to what follows it, which has the method compiled)
                    if (code != (nint)(at + 6) && code != 0) return code;
                }
                break;
            case Architecture.Arm64:
                {
                    // ldr xN, a place by its distance from here; br xN
                    uint load = *(uint*)at, jump = *(uint*)(at + 4);
                    if ((load & 0xFF000000) == 0x58000000 && jump == (0xD61F0000 | (load & 31) << 5))
                    {
                        nint code = *(nint*)(at + ((long)((int)(load << 8) >> 13) << 2));
                        if (code != (nint)(at + 8) && code != 0) return code;
                    }
                    break;
                }
        }
        return method;
    }
}
