// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

// Stretches between the kernel's calls (docs/hypervisor-exits.md, B5; CpuEngine.Unchanged.cs has them for macOS and
// Windows on Arm, and when one is run and when not) where the machine runs the engine's own x64 code
// (CpuEngine.Hypervisor.cs): on Windows, in the efficiency mode, from a return of the kernel's on the guest's code runs
// on the host itself, up to RULIDOT_CPU_WHP_STRETCH instructions, and the machine is entered for what is longer. What
// then leaves the machine again and again, as code that runs for the first time does, goes on on the host too
// (VmLeftTooOften).
//
// The machine's code is no code of the host's: it reaches the guest's memory through the machine's page tables, at
// addresses that are the upper half's, and runs on the machine's stack. So a page that runs in both places has blocks of
// two kinds, each of a register map of its side (CodeSide): the machine's as ever, and the host's as an engine without a
// machine makes them, on the TLB and with one more register of the guest's held. What is the engine's is right for both:
// a fill of the TLB maps the page in the machine too (or when that is entered next, VmClear) and a flush takes it from
// both; code is made of a page only once neither may write there unseen (Protect), and a store that comes all the same
// empties the page's slots on both sides (Unprotect). No store of the machine's is to be told by it, as on macOS and
// Windows on Arm: it is a page fault of the machine's, which this engine answers.
//
// The two take turns only where no code of either is running, between two runs of RunBlocks: the guest's registers and
// flags are in the register file and the engine's state then, in the same form.
public sealed unsafe partial class CpuEngine
{
    private RegisterMap? _hostMap;

    /// <summary>Whether the engine has code for the host itself beside that for its virtual machine.</summary>
    private bool StretchesOnHost => _sides.Length > 1;

    /// <summary>Whether the code made and run now is the host's of an engine that has both.</summary>
    private bool OnHostSide => _side != _sides[0];

    /// <summary>Whether the code that is made now is a virtual machine's.</summary>
    internal bool MakesForVm => _side.InVm;

    private const nuint HostHistoryBytes = SlotCount * sizeof(uint);

    /// <summary>The host's side: its slots and jump cache are behind the state that the machine has.</summary>
    private CodeSide NewHostSide()
    {
        int slots = StateSize, jumps = slots + SlotCount * sizeof(uint);
        _stateBytes = jumps + JcSize * JcEntry;
        return new CodeSide
        {
            SlotsAt = slots, JumpsAt = jumps,
            SlotWas = (uint*)MapMemory(HostHistoryBytes, exec: false, commit: true, large: false),
            AgeSlot = (byte*)NativeMemory.AllocZeroed(SlotCount),
        };
    }

    /// <summary>The host's side's register map, and the ways in and out of its code.</summary>
    private void MakeHostMap(int[] mapped)
    {
        CodeSide machine = _side;
        _side = _sides[1];
        uint guests = 0;
        for (int i = 0; i < Math.Min(mapped.Length, HostRegisters); i++) guests |= 1u << mapped[i];
        // (one map for every address space: a stretch is too short for its registers to matter as they do in the machine)
        _hostMap = MapOf(guests, mapped)!;
        _side = machine;
    }

    private void StartStretchesOnHost()
    {
        CodeSide machine = _side;
        _side = _sides[1];
        _side.Translator = new Translator(this); // (which asks once what its code is for)
        _side = machine;
        _stretchMost = _vmAway = StretchMost;
        SwitchStretches(ulong.MaxValue);
    }

    /// <summary>The code of this side is what is made and run from now on. (Not while any runs.)</summary>
    private void TurnTo(CodeSide side)
    {
        _side = side;
        _slots = side.Slots;
        _slotWas = side.SlotWas;
        _ageSlot = side.AgeSlot;
        _filledSlots = side.FilledSlots;
        SlotsAt = side.SlotsAt;
        JumpsAt = side.JumpsAt;
        _translator = side.Translator;
        _tiered = side.Tiered;
        if (!StretchesOnHost) return;
        Map = MapOn(side);
        // (how far down the guest's calls may go: the machine's stack, and else the thread's, by RunBlocks)
        if (side.InVm) *(nuint*)(_state + SSpFloor) = VmStackFloor;
    }

    private CpuExit RunWithStretches(byte* regs, ref long budget)
    {
        bool tooOften = false;
        while (true)
        {
            if (_cameBack || tooOften)
            {
                if (!OnHostSide) TurnTo(_sides[1]);
                long ran = _stretches;
                bool over = Stretch(regs, ref budget, out CpuExit way, always: tooOften ? _vmAway : 0);
                // (the page of the guest's last fault in the machine is mapped there before it goes on, EnterVm; but a
                // stretch has asked for it itself, and by the time the machine runs next it may be another address space's)
                if (_stretches != ran) _vmLastFault = ulong.MaxValue;
                if (over)
                {
                    _cameBack = way is CpuExit.Syscall or CpuExit.Fault;
                    return way;
                }
            }
            if (OnHostSide) TurnTo(_sides[0]);
            long had = budget;
            CpuExit exit = RunBlocks(regs, ref budget);
            tooOften = exit == CpuExit.Block && !Opt.NoChain;
            _cameBack = exit is CpuExit.Syscall or CpuExit.Fault;
            long inside = had - budget;
            if (!tooOften)
            {
                // (it ran for long: what exits there were came with that, and not in a row)
                if (inside >= VmShortRun) { _vmShortRuns = 0; _vmAway = Math.Max(_vmAway / 2, _stretchMost); }
                return exit;
            }
            // (longer each time that the machine had not even run as much as the last such stretch, and shorter else)
            _vmAway = inside < _vmAway ? Math.Min(_vmAway * 2, VmAwayMost) : Math.Max(_vmAway / 2, _stretchMost);
            _stretchesForExits++;
        }
    }

    // Code that runs for the first time leaves the machine for each jump that is not linked yet and for each page and
    // indirect jump that is not known yet, wherever the kernel's last return was: a runtime's start and its JIT are little
    // else. So does a program that reads the clock again and again, as each read of the counter is one (Redis reads it for
    // each command). An exit is as long as some 16,384 instructions there, so where VmShortRuns exits in a row came sooner than
    // that, a stretch goes on outside: of the length of the others at first, and up to VmAwayMost where that comes again
    // soon after it.
    private const int VmShortRun = 16384, VmShortRuns = 4;
    private const long VmAwayMost = 1 << 24;
    private long _vmAway;
    private int _vmShortRuns;
    private long _stretchesForExits;

    /// <summary>The machine was left after so many instructions, for the engine's sake: whether to go on outside it.</summary>
    private bool VmLeftTooOften(long instructions)
    {
        if (!StretchesOnHost) return false;
        if (instructions >= VmShortRun) { _vmShortRuns = 0; return false; }
        if (++_vmShortRuns < VmShortRuns) return false;
        _vmShortRuns = 0;
        return true;
    }

    private string StretchReport => !StretchesOnHost ? "" :
        $"; {_stretches:N0} stretches on the host's own code ({_stretchInstructions / Math.Max(1, _stretches):N0} instructions each), {_stretchesForExits:N0} of them for the machine's exits; {_stretchesLong:N0} went on in the machine, {_stretchesSkipped:N0} left to it at once";
}
