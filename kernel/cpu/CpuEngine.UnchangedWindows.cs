// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;

namespace Rulidot.GuestCpu;

// The guest's code as it is on Windows on Arm (CpuEngine.Unchanged.cs says what that is, and has it for macOS): in a
// virtual machine of the Windows Hypervisor Platform (Arm64Machine). Two things are other than there. The tables that the
// processor has for the guest's memory are made in the machine, by its code at EL1, which walks the guest's own where
// they are (IGuestPages.Tables): an answer by the engine would be a way out of the machine's processor and back for
// every page. They are of one address space at a time, and empty when another one is the CPU's. And no clock is read
// for a stretch of the guest's code, which takes longer here than the hand-over: what it took is counted by the ticks of
// a timer in the machine.
public sealed unsafe partial class CpuEngine
{
    private Arm64Machine? _machine;

    /// <summary>The virtual machine's processor for this CPU (<see cref="MakeUnchanged"/> has asked whether it may have one).</summary>
    /// <param name="trapsCacheMaintenance">Whether the shim takes EL0's cache maintenance (with several CPUs and stretches).</param>
    private void MakeUnchangedWindows(bool trapsCacheMaintenance)
    {
        var memory = _pages.Memory;
        _machine = new Arm64Machine(Opt.Peers?.Machine, Opt.HypervisorProcessors, Opt.HypervisorEfficiency, (byte*)memory.Address, memory.Bytes, trapsCacheMaintenance);
        _cachePoll = _machine.CachePoll;
        if (_pages.Tables is { } tables) _machine.Space(tables.Root, tables.PhysicalBase);
        if (Opt.Peers is null) _machine.SetClock(_clock);
    }

    /// <summary>Reads of the guest's counter, where it is a clock, that the machine answered itself (Arm64Machine.SetClock).</summary>
    internal long MachineClockReads => _machine?.ClockReadsInMachine ?? 0;

    private int* _cachePoll;
    internal bool PollShim => _cachePoll != null;
    internal bool CacheInShim => _machine?.CacheInShim == true;

    // IC IVAU in the machine can cover many lines before this engine runs again. Take them together, as a change
    // of address space takes the code: every page, including all aliases, is checked on next use. Exchange before
    // checking so a concurrent announcement is either acquired here or still set at the next block.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TakeShimAnnouncement()
    {
        if (_cachePoll == null || Volatile.Read(ref *_cachePoll) == 0) return false;
        Interlocked.Exchange(ref *_cachePoll, 0);
        _codeTrustedAt = NextFlush();
        ClearSlots();
        _codeAnnounced = true;
        return true;
    }

    // (stretches, CpuEngine.Unchanged.cs: what is kept of each address space's, by its key; here the processor's tables
    // are of one address space at a time, and Shadow is no more than that)
    private void SwitchStretches(ulong key)
    {
        if (_shadows.TryGetValue(key, out Shadow? known)) { _shadow = known; return; }
        if (_shadows.Count >= 256) _shadows.Clear();
        _shadows[key] = _shadow = new Shadow { Key = key };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // (a system call is as long as this: not to be slow until the JIT comes back to it)
    private CpuExit RunInMachine(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        Arm64Machine machine = _machine!;
        uint* word = *(uint**)(_state + SIrq);
        // (the word that says that no interrupt waits where nobody has given one is the engine's, and not the guest's memory's)
        uint* interrupt = word == (uint*)(_state + SZero) ? null : word;
        while (true)
        {
            if (budget <= 0 || *word != 0) return CpuExit.Stop;
            if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
            if (budget < LeastSlice || Opt.NoChain)
            {
                if (!Step(x, ref budget, budget, out CpuExit way)) return way;
                if (Opt.NoChain) return CpuExit.Block;
                continue;
            }
            *(uint*)(regs + 264) = NzcvFromFlags(Flags);
            Arm64Machine.Reason reason = machine.Run(x, interrupt, budget, out long ran);
            Flags = FlagsFromNzcv(*(uint*)(regs + 264));
            _nativeExits++;
            if (reason == Arm64Machine.Reason.Syscall)
            {
                _unchangedSystemCalls++;
                budget -= Math.Min(ran, budget);
                return CpuExit.Syscall;
            }
            if (reason == Arm64Machine.Reason.Slice)
            {
                // (a slice that has ended at its tick is used up; one that an interrupt has ended is not)
                budget -= *word == 0 ? budget : Math.Min(ran, budget);
                continue;
            }
            budget -= Math.Min(ran, budget);
            if (reason == Arm64Machine.Reason.Fault)
            {
                // ESR_EL1, as in RunUnchanged: cache maintenance is said to write, and asks for a page that may be read
                uint syndrome = (uint)machine.Syndrome;
                // (FAR_EL1 has a data address's tag. Linux looks for the address without it; a pc's top byte is part of it.)
                FaultAddress = syndrome >> 26 == ClassInstructionAbort ? machine.Address : DataAddress(machine.Address);
                FaultExec = syndrome >> 26 == ClassInstructionAbort;
                FaultWrite = !FaultExec && (syndrome & (AbortWrite | AbortCacheMaintenance)) == AbortWrite;
                _faults++;
                return CpuExit.Fault;
            }
            // What the machine's code has no answer for is one instruction for the interpreter: in the next slice, where
            // this one has nothing left for it
            if (budget <= 0) continue;
            _unchangedSingle++;
            if (!Step(x, ref budget, 1, out CpuExit why)) return why;
        }
    }
}
