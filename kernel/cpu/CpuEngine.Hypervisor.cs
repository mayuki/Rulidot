// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

// Generated code in a virtual machine of the Windows Hypervisor Platform (CpuEngineOptions.Hypervisor; a prototype,
// Hypervisor.cs): blocks reach guest memory at [R15 + address], as with a fixed offset, and the machine's page
// tables, which the engine fills from the guest's, are what the TLB is otherwise. A page that is not in them is a
// page fault of the machine's, which comes back here: the engine looks the page up as a miss of the TLB would
// (FillTlb, which maps it in the machine too) and the instruction runs again. A page the guest may not access so is
// the guest's fault: the block leaves where the instruction began, as a miss would have, by the way out that the
// instruction's record says (NoteInstruction).
public sealed unsafe partial class CpuEngine
{
    private Hypervisor? _vm;
    private byte* _vmStack, _vmTrampoline;
    private const int VmStackBytes = CallStackBytes + (256 << 10);
    private ulong _vmStackTop;

    // What the translator noted of each guest instruction of the blocks in the hot part of the cache, in the order of
    // their code: where its code starts, its pc, and (Info) the instructions of its stretch to give back to the budget
    // from it on, whether NZCV is in the host's flags alone there, and the register map of its block
    private nint[] _recHost = new nint[1 << 16];
    private ulong[] _recPc = new ulong[1 << 16];
    private int[] _recInfo = new int[1 << 16];
    private int _recCount;
    private const int RecFlags = 1 << 15, RecMapShift = 16;

    // A guest fault that a block's way out is on its way to report
    private ulong _vmFaultPc;
    private int _vmFaultGive;
    private long _vmGuestFaults;

    /// <summary>Blocks reach guest memory at [R15 + address], with no look into the TLB: a fixed offset, or a virtual machine.</summary>
    internal bool Direct => Opt.FixedOffset || _vm is not null;

    /// <summary>Whether generated code runs in a virtual machine (<see cref="CpuEngineOptions.Hypervisor"/>, where the engine could have one).</summary>
    internal bool InVm => _vm is not null;

    /// <summary>Why the engine has no virtual machine though it was asked for one, or null.</summary>
    private string? _vmRefused;

    /// <summary>Whether this process can run the engine's code in a virtual machine (<see cref="CpuEngineOptions.Hypervisor"/>).</summary>
    public static bool HypervisorSupported => Hypervisor.IsAvailable && Supports(Architecture.X64);

    /// <summary>
    /// The machine, made before anything of generated code is (which is made for it). The platform gives the
    /// memory of a process to one partition at a time: the CPUs of a machine share one, each with a virtual
    /// processor of its own (<see cref="CpuEnginePeers.Machine"/>), and an engine whose process has another
    /// machine's partition (another machine of Rulidot's, in the same process) has none, and runs its code as ever.
    /// </summary>
    private void MakeHypervisor()
    {
        if (Arm || _managed || Opt.FixedOffset)
            throw new ArgumentException("generated code in a virtual machine: x64 code, on the TLB's pages");
        try
        {
            // (the latency mode: without exits, the machine's processor on a thread of its own, Hypervisor.Spin.cs)
            _vm = new Hypervisor(spin: !Opt.HypervisorEfficiency, Opt.Peers?.Machine, Opt.HypervisorProcessors);
        }
        catch (InvalidOperationException e) when (!Opt.HypervisorRequired)
        {
            _vmRefused = e.Message;
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException($"the guest CPU engine's code cannot run in a virtual machine of the host's hypervisor, which was required: {e.Message}", e);
        }
    }

    /// <summary>The machine's memory: the engine's own at its own addresses, the trampoline, a stack.</summary>
    private void StartHypervisor()
    {
        Hypervisor vm = _vm!;
        _vmTrampoline = (byte*)MapMemory(4096, exec: true, commit: true);
        Hypervisor.Trampoline.CopyTo(new Span<byte>(_vmTrampoline, 4096));
        _vmStack = (byte*)MapMemory(VmStackBytes, exec: false, commit: true);
        // (the call's arguments' room above the return address, and the stack a multiple of 16 before the call)
        _vmStackTop = ((ulong)_vmStack + VmStackBytes - 64) & ~15UL;
        vm.MapOwn(_vmTrampoline, 4096, write: false, execute: true);
        vm.MapOwn(_vmStack, VmStackBytes, write: true, execute: false);
        vm.MapOwn(_state, StateSize, write: true, execute: false);
        // The whole cache, committed or not: it is committed as it fills, and what is committed is there
        vm.MapOwn(_code, (nuint)_codeBytes, write: false, execute: true);
        // (this engine's own memory leaves the machine with it, where other CPUs' engines go on in the machine)
        vm.Private(_vmTrampoline); vm.Private(_vmStack); vm.Private(_state); vm.Private(_code);
        // Guest calls push no further down than this
        *(nuint*)(_state + SSpFloor) = (nuint)_vmStack + (64 << 10);
    }

    /// <summary>The translator's note of a guest instruction whose code starts here (blocks in a virtual machine).</summary>
    internal void NoteInstruction(byte* host, ulong pc, int giveBack, bool flagsInHost, int map)
    {
        if (_recCount == _recHost.Length)
        {
            Array.Resize(ref _recHost, _recCount * 2);
            Array.Resize(ref _recPc, _recCount * 2);
            Array.Resize(ref _recInfo, _recCount * 2);
        }
        if (_recCount != 0 && (nint)host < _recHost[_recCount - 1]) throw new InvalidOperationException("blocks' code out of order");
        _recHost[_recCount] = (nint)host;
        _recPc[_recCount] = pc;
        _recInfo[_recCount] = giveBack | (flagsInHost ? RecFlags : 0) | map << RecMapShift;
        _recCount++;
    }

    /// <summary>The record of the guest instruction whose code holds the host's address, or -1.</summary>
    private int RecordAt(ulong rip)
    {
        if (rip < (ulong)_hotStart || rip >= (ulong)HotP) return -1;
        int lo = 0, hi = _recCount - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if ((ulong)_recHost[mid] <= rip) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }

    /// <summary>
    /// Generated code from host (a block's entry), with the register file at regs (+ its bias), in the machine: until
    /// it leaves, which gives the reason as the way in does. Page faults of guest pages are looked up and the
    /// machine goes on; one that is the guest's leaves by the faulting block's map's way out (<see cref="ExitFault"/>).
    /// </summary>
    private int EnterVm(byte* regs, nint host)
    {
        Hypervisor vm = _vm!;
        // (the register file is the kernel's, and each thread has its own: its pages at their own addresses)
        byte* file = regs - RegsBias;
        if (!vm.IsOwnMapped(file) || !vm.IsOwnMapped(file + 799)) vm.MapOwn(file, 800, write: true, execute: false);
        if (_vmLastFault != ulong.MaxValue)
        {
            if (FillTlb(_vmLastFault, _vmLastFaultWrite)) { _vmPrefilled++; VmFaultAround(_vmLastFault >> 12); }
            _vmLastFault = ulong.MaxValue;
        }
        bool spinning = vm.Spinning;
        if (spinning) vm.Post((ulong)Map.Enter, _vmStackTop, (ulong)regs, (ulong)_state, (ulong)host, Hypervisor.GuestBase);
        else vm.Call((ulong)_vmTrampoline, _vmStackTop, (ulong)Map.Enter, (ulong)regs, (ulong)_state, (ulong)host, Hypervisor.GuestBase);
        ulong lastFault = ulong.MaxValue, lastRip = 0;
        while (true)
        {
            ulong linear, rip, rflags;
            uint error;
            if (spinning)
            {
                // (the call returns, or its page fault waits in the machine's handler for the answer)
                if (vm.Await(out ulong rax, out Hypervisor.Fault f)) return (int)rax;
                linear = f.Address; rip = f.Rip; rflags = f.Rflags; error = f.ErrorCode;
            }
            else
            {
                Hypervisor.Exit e = vm.Run();
                if (e.Reason == Hypervisor.ExitIoPort) return (int)e.Rax;
                if (e.Reason != Hypervisor.ExitException || e.Exception != Hypervisor.ExceptionPageFault)
                    throw new InvalidOperationException($"generated code in the virtual machine: exit {e.Reason:x}, exception {e.Exception} (error {e.ErrorCode:x}, {e.Address:x}) at {e.Rip:x}{Where(e.Rip)}");
                linear = e.Address; rip = e.Rip; rflags = e.Rflags; error = e.ErrorCode;
            }
            // The guest's address: the linear one less the base, which wraps for the upper half of 48 bits
            ulong address = unchecked(linear - Hypervisor.GuestBase);
            bool write = (error & 2) != 0;
            if ((error & 0x10) != 0)
                throw new InvalidOperationException($"generated code in the virtual machine: an instruction fetch faulted at {linear:x}{Where(rip)}");
            if (address >> 48 == 0 && FillTlb(address, write))
            {
                // (FillTlb has mapped the page in the machine too, by SetEntry; the instruction runs again)
                if (!vm.IsGuestMapped(address >> 12, write))
                    throw new InvalidOperationException($"the guest's page at {address:x} cannot be mapped in the virtual machine: the engine's memory is at {linear:x}");
                if (linear == lastFault && rip == lastRip)
                    throw new InvalidOperationException($"a page fault at {linear:x} came again after its page was mapped{Where(rip)}");
                lastFault = linear; lastRip = rip;
                VmFaultAround(address >> 12);
                if (spinning) vm.Resume();
                continue;
            }
            // The guest's own fault: the block leaves where the instruction began
            int r = RecordAt(rip);
            if (r < 0) throw new InvalidOperationException($"a guest page fault at {address:x} in generated code that is no block's instruction{Where(rip)}");
            int info = _recInfo[r];
            _vmFaultPc = _recPc[r];
            _vmFaultGive = info & (RecFlags - 1);
            FaultAddress = address;
            FaultWrite = write;
            FaultExec = false;
            if (address >> 48 == 0) { _vmLastFault = address; _vmLastFaultWrite = write; }
            // NZCV in the host's flags alone: in its stored form, as LAHF and SETO make it (the way out leaves it)
            if ((info & RecFlags) != 0) *(ushort*)(_state + SFlags) = (ushort)((rflags & 0xFF) << 8 | (rflags >> 11 & 1));
            ulong way = (ulong)_maps[info >> RecMapShift].FaultExit;
            if (spinning) vm.Redirect(way); else vm.Jump(way);
            lastFault = ulong.MaxValue;
        }
    }

    private string Where(ulong rip)
    {
        int r = RecordAt(rip);
        return r < 0 ? "" : $" (guest pc {_recPc[r]:x})";
    }

    // ---- the machine's page tables, kept with the TLB ----

    /// <summary>A TLB entry was set: the page is mapped in the machine too, until a flush.</summary>
    private void VmMap(ulong vpage, byte* page, bool write) => _vm!.MapGuest(vpage, page, write);

    /// <summary>
    /// Pages after one that was just mapped for a page fault, as the guest's page tables have them: a page fault of
    /// the machine's costs microseconds where a TLB fill costs a fraction of one, and what is used next is mostly
    /// the next page (RULIDOT_CPU_WHP_AROUND pages; 0: none).
    /// </summary>
    private void VmFaultAround(ulong vpage)
    {
        Hypervisor vm = _vm!;
        for (int n = 1; n <= s_vmAround && ((vpage + (ulong)n) & 511) != 0; n++)
        {
            ulong v = vpage + (ulong)n;
            if (vm.IsGuestMapped(v, write: false)) continue;
            byte* page = _pages.ResolveData(v, write: false);
            if (page == null) break;
            vm.MapGuest(v, page, write: _pages.ResolveData(v, write: true) == page && !IsCodeSource(page));
            _vmAround++;
        }
    }

    private static readonly int s_vmAround = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_AROUND"), out int around) ? around : 15;
    private long _vmAround, _vmPrefilled;
    // The guest's last fault: the kernel has made the page by the time the instruction runs again, which is when
    // it is mapped, before the machine runs (and not by another page fault)
    private ulong _vmLastFault = ulong.MaxValue;
    private bool _vmLastFaultWrite;

    public string? HypervisorReport => Unchanged ? UnchangedReport : _vm is null
        ? _vmRefused is null ? null : $"[host] cpu: no virtual machine for generated code, which runs as ever: {_vmRefused}"
        : _vm.Report() + $"; {_vmGuestFaults:N0} guest faults, {_vmPrefilled:N0} of their pages mapped before the guest ran again, {_vmAround:N0} pages mapped around page faults";
}
