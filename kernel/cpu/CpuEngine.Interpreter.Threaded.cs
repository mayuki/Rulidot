// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

// The interpreter's loop as no loop: each form of an instruction is a method of its own, which ends in a call of
// the next op's form, whose code the op itself says where to find (Op.Form: how far it is from FormsBase). The
// runtime's JIT makes a jump of a call that a method ends in, where the method it calls takes no more room for
// its arguments than the method itself was given (they all take the same), so that a form's code is its few
// instructions, a load of the next op's form, an addition and a jump there: no jump table of a switch with its
// check of the range, and nothing of the other forms in the registers.
//
// What an interpreter costs is the jumps by the next op's form that the host does not predict: a third of them
// in real programs, each some twenty cycles, of which the way from the op to the jump's target is a part. Here
// that way is a load of the op's place, a load of the base it is counted from (independent of the first: the
// lap's, by the state) and an addition; in the loops of one method (CpuEngine.Interpreter.cs,
// CpuEngine.Interpreter.Alone.g.cs) it is two loads, an addition and the bounds of a table, and the forms share
// what registers the method has.
//
// The base and GoOn's code are read from the lap (Lap.Forms, Lap.GoOn), which LoopThreaded fills from the static
// fields that hold them, and never by a form from those fields. The runtime's JIT compiles a form once the type is
// initialized, and has a static readonly field as a constant; code compiled ahead of time (Native AOT, where the
// kernel is linked into the executable) reads such a field from the type's statics behind a check that its
// static constructor has run, and the call into the runtime that the check makes, rarely as it is taken, made
// every form save six registers and restore them before its jump: 207 bytes of code for an ADD where the JIT
// made 78, and the interpreter a third to a half slower there than with the JIT. By the lap (and by the jump of
// RawCalliHelper, below) the form is 71 bytes there, and the interpreter as fast as with the JIT
// (docs/architecture.md, Start-up: The interpreter's forms compiled ahead of time).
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
// Where a form's code is: the address that the runtime gives for a method is of a few instructions of its own
// that jump to the code (CodeOf), and a jump from form to form by them was two for the host to predict. So an
// op is given the place of the code itself, which a form has once it is compiled: the decoder asks for it
// (FormOf), and has the form compiled where it is not yet. They all are, usually: CompileLoops has them
// compiled on another thread while the kernel boots.
//
// The arguments are four: the op, the engine's state, NZCV and the count. Four is what Windows on x64 has
// registers for, and an argument on the stack is one that every form loads and stores again before its jump,
// whether it has a use for it or not (with six arguments, two of them so, the forms were slower there than the
// loop of one method in what branches and calls most). So the guest's registers and the lap are found by the
// state: the lap is in it (SLap), and where the registers are is a word of it (SRegs), which a form loads.
public sealed unsafe partial class CpuEngine
{
    /// <summary>A form's method (for what asks the runtime about one: <see cref="CompileLoops"/>).</summary>
    private delegate Why FormCode(Op* op, byte* state, uint f, int left);

    /// <summary>How many instructions the forms run at most before they come back to <see cref="LoopThreaded"/>.</summary>
    private const int FormsMost = 8192;

    /// <summary>
    /// Where the forms' code is counted from (<see cref="Op.Form"/>): the address the runtime gives for the form
    /// of an op that is not decoded yet (<see cref="Kind.None"/>), so that an op that is all zeros is one of those.
    /// </summary>
    private static readonly nint s_formsBase = (nint)(delegate*<Op*, byte*, uint, int, Why>)&Form_None;

    /// <summary>
    /// By <see cref="Kind"/> (a byte: 256 of them, and a kind without a form is run from its word): where the
    /// form's code is, from <see cref="s_formsBase"/>, and behind those, a byte each, whether that is the code
    /// itself yet (<see cref="FormOf"/>). Null: the forms' code is too far apart for an op to say where it is.
    /// </summary>
    private static readonly int* s_formAt = NewFormPlaces();

    /// <summary><see cref="GoOn"/>'s code: found here by the forms, since it can be told where the code itself is.</summary>
    private static readonly nint* s_goOn = NewGoOn();

    private static int* NewFormPlaces()
    {
        nint* forms = stackalloc nint[256];
        for (int i = 0; i < 256; i++) forms[i] = (nint)(delegate*<Op*, byte*, uint, int, Why>)&LeftSlow;
        FillForms(forms);
        int* at = (int*)NativeMemory.AllocZeroed(256, sizeof(int) + 1);
        for (int i = 0; i < 256; i++)
        {
            long from = forms[i] - s_formsBase;
            if (from != (int)from)
            {
                NativeMemory.Free(at);
                return null;
            }
            at[i] = (int)from;
        }
        return at;
    }

    private static nint* NewGoOn()
    {
        nint* goOn = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
        *goOn = (nint)(delegate*<Op*, byte*, uint, int, Why>)&GoOn;
        return goOn;
    }

    /// <summary>
    /// Where the code of a kind's form is, for an op of that kind: the code itself, for which the form is compiled
    /// now if it is not yet (once a kind; nearly always it is, on another thread: <see cref="CompileLoops"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FormOf(Kind kind) => ((byte*)(s_formAt + 256))[(int)kind] != 0 ? s_formAt[(int)kind] : FindForm(kind);

    private static FormCode?[]? s_formCodes;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FindForm(Kind kind)
    {
        // (compiled ahead of time, the place a form has from its address is its code's: and a delegate's method is
        // found by a table that the runtime makes of every method whose address the executable takes, some 5 ms)
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            try
            {
                FormCode?[]? codes = s_formCodes;
                if (codes is null)
                {
                    codes = new FormCode?[256];
                    foreach (var (of, code) in FormMethods()) codes[(int)of] = code;
                    s_formCodes = codes;
                }
                RuntimeMethodHandle form = (codes[(int)kind] ?? LeftSlow).Method.MethodHandle;
                RuntimeHelpers.PrepareMethod(form);
                long from = CodeOf(form.GetFunctionPointer()) - s_formsBase;
                if (from == (int)from) s_formAt[(int)kind] = (int)from;
            }
            catch (Exception)
            {
                // (a runtime that prepares nothing, or tells nothing of a method: the place the form had is right as it is)
            }
        }
        ((byte*)(s_formAt + 256))[(int)kind] = 1;
        return s_formAt[(int)kind];
    }

    /// <summary>
    /// The lap of the forms: in the engine's state (<see cref="SLap"/>), where <see cref="Interpret"/> has it,
    /// so that a form finds it by the state with nothing loaded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Lap* LapOf(byte* state) => (Lap*)(state + SLap);

    /// <summary>On at an op: its form (counted from the lap's <see cref="Lap.Forms"/>, not from <see cref="s_formsBase"/>: above).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Why NextForm(Op* op, byte* state, uint f, int left)
        => RawCalliHelper.Jump(LapOf(state)->Forms + op->Form, op, state, f, left);

    /// <summary><see cref="GoOn"/>, as the forms reach it (the lap's <see cref="Lap.GoOn"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Why Go(Op* op, byte* state, uint f, int left)
        => RawCalliHelper.Jump(LapOf(state)->GoOn, op, state, f, left);

    /// <summary>
    /// The call of a form by where its code is, named for the ahead-of-time compiler (Native AOT). There a call
    /// through a function pointer first looks whether the pointer is a "fat" one (that of a method with a generic
    /// context, which is called otherwise), and the form kept the op on its stack across that branch, in a frame
    /// of its own: a store, a load and a frame made and taken down for every guest instruction. The compiler
    /// leaves the look out of the methods of a type named RawCalliHelper, which is how the framework's own code
    /// asks for a plain call (ILCompiler's Compilation.IsFatPointerCandidate: by the type's name alone). A form is a
    /// static method that is not generic, and its pointer is never fat, so the look is one that would never find
    /// one; should a compiler not know the name, the look is back and nothing else is changed. The runtime's JIT
    /// has no fat pointers, and nothing to do with the name.
    /// </summary>
    private static class RawCalliHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Why Jump(nint code, Op* op, byte* state, uint f, int left)
            => ((delegate*<Op*, byte*, uint, int, Why>)code)(op, state, f, left);
    }

    /// <summary>What the forms find in the lap and not in static fields: where their code is counted from, and GoOn's code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LapForForms(Lap* lap)
    {
        lap->Forms = s_formsBase;
        // (GoOn's own code once CompileForms has found it, which is later than the first laps may be)
        lap->GoOn = *s_goOn;
    }

    /// <summary>
    /// The interpreter's loop for an engine that makes no blocks, by forms that jump to one another: as
    /// <see cref="LoopAlone"/>, and where <see cref="FormsJump"/> says that they do.
    /// </summary>
    [JitOnly]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why LoopThreaded(ulong* x, byte* state, Lap* lap)
    {
        // (the forms find both by the state: the lap is in it, FormLap, and the registers are named there)
        *(ulong**)(state + SRegs) = x;
        LapForForms(lap);
        int run = Math.Min(lap->Left, FormsMost), held = lap->Left - run;
        Why why;
        if (lap->Jump)
        {
            // (the instruction at At has run, from its word, and branched to Target)
            lap->Jump = false;
            why = GoOn((Op*)lap->Target, state, lap->F, run - 1);
        }
        else why = NextForm((Op*)(lap->ToOp + ((nint)lap->At << 2)), state, lap->F, run);
        while (true)
        {
            int left = lap->Left;
            lap->Left = left + held;
            // The forms came back because they had run all they were given, of which there is more: on at the pc
            // they left (which may be where the run loop must look: GoOn says)
            if (why != Why.Done || left != 0 || held == 0) return why;
            run = Math.Min(held, FormsMost);
            held -= run;
            why = GoOn((Op*)lap->Target, state, lap->F, run);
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
    [JitOnly]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why GoOn(Op* pc, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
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
        return NextForm((Op*)(toOp + ((nint)(source + (target & 0xFFF)) << 2)), state, f, left);

    back:
        // (where the instruction is that the stretch ended at, nobody asks: the pc is what is gone on at)
        lap->Target = target;
        lap->Left = left;
        lap->F = f;
        return Why.Done;
    }

    /// <summary>The op after a page's last: nothing has run here, and the pc is the next page's first.</summary>
    [JitOnly]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why PageEnded(Op* op, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
        return Go((Op*)((nint)AtOf(op, lap->ToOp) + lap->ToPc), state, f, left);
    }

    /// <summary>Back to <see cref="Interpret"/> at op, which has not run: the instructions asked for have, or something waits for the run loop.</summary>
    [JitOnly]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Why LeftDone(Op* op, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
        byte* at = AtOf(op, lap->ToOp);
        lap->Target = (ulong)((nint)at + lap->ToPc);
        lap->At = at;
        lap->Left = left;
        lap->F = f;
        return Why.Done;
    }

    /// <summary>Back to <see cref="Interpret"/>: the instruction at op is to run from its word.</summary>
    [JitOnly]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Why LeftSlow(Op* op, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
        lap->At = AtOf(op, lap->ToOp);
        lap->Left = left;
        lap->F = f;
        return Why.Slow;
    }

    /// <summary>Back to <see cref="Interpret"/>: the instruction at op has no decoded form yet.</summary>
    [JitOnly]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Why LeftDecode(Op* op, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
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
                try { they = s_formAt != null && AskForms(); }
                catch (Exception) { they = false; }
                Volatile.Write(ref s_formsJump, they ? 1 : -1);
            }
            return s_formsJump > 0;
        }
    }

    private static bool AskForms()
    {
        // A form that says where the stack is: alone, and behind a row of NOPs (which jump to it, or call it)
        const int Row = 64;
        long asked = (nint)(delegate*<Op*, byte*, uint, int, Why>)&FormAsked - s_formsBase;
        if (asked != (int)asked) return false;
        Op* ops = NewOps(forms: false);
        // (a state of which only the lap's place is used)
        byte* state = (byte*)NativeMemory.Alloc((nuint)(SLap + sizeof(Lap)));
        try
        {
            LapForForms(LapOf(state));
            ops[0].Form = (int)asked;
            nint alone = Asked(ops, state);
            for (int i = 0; i < Row; i++)
            {
                ops[i].Kind = (byte)Kind.Nop;
                ops[i].Form = s_formAt[(int)Kind.Nop];
            }
            ops[Row].Form = (int)asked;
            nint behind = Asked(ops, state);
            return alone != 0 && alone == behind;
        }
        finally
        {
            NativeMemory.AlignedFree(ops);
            NativeMemory.Free(state);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Asked(Op* ops, byte* state)
    {
        LapOf(state)->Target = 0;
        NextForm(ops, state, 0, 1 << 20);
        return (nint)LapOf(state)->Target;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Why FormAsked(Op* op, byte* state, uint f, int left)
    {
        Lap* lap = LapOf(state);
        byte here = 0;
        lap->Target = (ulong)(nint)(&here);
        return Why.Done;
    }

    /// <summary>
    /// The forms' methods compiled ahead of their first run (each is compiled once, with every optimization), the
    /// ones that run most first, so that the decoder finds where each one's code is (<see cref="FormOf"/>).
    /// </summary>
    private static void CompileForms()
    {
        foreach (var (kind, _) in FormMethods()) FormOf(kind);
        FormOf(Kind.Slow);
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            // Compiled ahead of time: nothing is to be compiled, and the address the runtime gives is the code's. A
            // delegate's method is found by a table of every method whose address the executable takes, which the
            // runtime makes the first time it is asked (some 5 ms, of a machine's start)
            *s_goOn = CodeOf((nint)(delegate*<Op*, byte*, uint, int, Why>)&GoOn);
            return;
        }
        RuntimeMethodHandle goOn = new FormCode(GoOn).Method.MethodHandle;
        RuntimeHelpers.PrepareMethod(goOn);
        *s_goOn = CodeOf(goOn.GetFunctionPointer());
        RuntimeHelpers.PrepareMethod(new FormCode(PageEnded).Method.MethodHandle);
        RuntimeHelpers.PrepareMethod(new FormCode(LeftDone).Method.MethodHandle);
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
    /// The forms are compiled once (<see cref="MethodImplOptions.AggressiveOptimization"/>, and never ahead of time:
    /// <see cref="JitOnlyAttribute"/>), so their code stays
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
