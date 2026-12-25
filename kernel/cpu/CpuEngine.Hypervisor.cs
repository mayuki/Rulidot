// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

// Generated code in a virtual machine of the host's hypervisor (CpuEngineOptions.Hypervisor, Hypervisor.cs: the
// Windows Hypervisor Platform, KVM): blocks reach guest memory at [R15 + address], as with a fixed offset, and the
// machine's page tables, which the engine fills from the guest's, are what the TLB is otherwise. A page that is not
// in them is a page fault of the machine's, which comes back here: the engine looks the page up as a miss of the TLB
// would
// (FillTlb, which maps it in the machine too) and the instruction runs again. A page the guest may not access so is
// the guest's fault: the block leaves where the instruction began, as a miss would have, by the way out that the
// instruction's record says (NoteInstruction), and the engine's interpreter runs the instruction (VmGuestFault).
public sealed unsafe partial class CpuEngine
{
    private Hypervisor? _vm;
    private byte* _vmStack;
    private const int VmStackBytes = CallStackBytes + (256 << 10);
    private ulong _vmStackTop;

    // What the translator noted of each guest instruction of the blocks in the hot part of the cache, in the order of
    // their code: where its code starts, its pc, and (Info) the instructions of its stretch to give back to the budget
    // from it on, whether NZCV is in the host's flags alone there, and the register map of its block
    private nint[] _recHost = [];
    private ulong[] _recPc = [];
    private int[] _recInfo = [];
    private int _recCount;
    private const int RecFlags = 1 << 15, RecMapShift = 16;

    // A guest fault that a block's way out is on its way to report
    private ulong _vmFaultPc;
    private int _vmFaultGive;
    private long _vmGuestFaults;
    // The host's time with the machine's page faults: from the fault in the mailbox (or at the exit) to the answer
    private long _vmAnswerTicks;

    /// <summary>Blocks as they are made now reach guest memory at [R15 + address], with no look into the TLB: a fixed offset, or a virtual machine.</summary>
    internal bool Direct => Opt.FixedOffset || _side.InVm;

    /// <summary>Whether generated code runs in a virtual machine (<see cref="CpuEngineOptions.Hypervisor"/>, where the engine could have one).</summary>
    internal bool InVm => _vm is not null;

    /// <summary>Why the engine has no virtual machine though it was asked for one, or null.</summary>
    private string? _vmRefused;

    /// <summary>Whether this process can run the engine's code in a virtual machine (<see cref="CpuEngineOptions.Hypervisor"/>).</summary>
    public static bool HypervisorSupported => HypervisorUnsupported is null;

    /// <summary>Why this process cannot run the engine's code in a virtual machine, for a host's log (null: it can).</summary>
    public static string? HypervisorUnsupported => Hypervisor.Unavailable
        ?? (Supports(Architecture.X64) ? null : "the engine's x64 code needs a processor with LZCNT, BMI1 and AVX2");

    /// <summary>
    /// The machine, made before anything of generated code is (which is made for it). The CPUs of a machine share
    /// one, each with a virtual processor of its own (<see cref="CpuEnginePeers.Machine"/>). The Windows Hypervisor
    /// Platform gives the memory of a process to one partition at a time: an engine whose process has another
    /// machine's partition (another machine of Rulidot's, in the same process) has none there, and runs its code as
    /// ever. KVM has no such limit.
    /// </summary>
    private void MakeHypervisor()
    {
        if (Arm || _managed || Opt.FixedOffset)
            throw new ArgumentException("generated code in a virtual machine: x64 code, on the TLB's pages");
        try
        {
            // (the latency mode: without exits, the machine's processor on a thread of its own, Hypervisor.Mailbox.cs)
            _vm = Hypervisor.Create(spin: !Opt.HypervisorEfficiency, Opt.Peers?.Machine, Opt.HypervisorProcessors);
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

    /// <summary>The machine's memory: the engine's own at its own addresses, a stack.</summary>
    private void StartHypervisor()
    {
        Hypervisor vm = _vm!;
        _vmStack = (byte*)MapMemory(VmStackBytes, exec: false, commit: true, own: true);
        // (the call's arguments' room above the return address, and the stack a multiple of 16 before the call)
        _vmStackTop = ((ulong)_vmStack + VmStackBytes - 64) & ~15UL;
        // (this engine's own memory leaves the machine with it, where other CPUs' engines go on in the machine)
        vm.Private(_vmStack, VmStackBytes); vm.Private(_state, StateSize); vm.Private(_code, (nuint)_codeBytes);
        vm.MapOwn(_vmStack, VmStackBytes, write: true, execute: false);
        vm.MapOwn(_state, StateSize, write: true, execute: false);
        // The whole cache, committed or not: it is committed as it fills, and what is committed is there
        vm.MapOwn(_code, (nuint)_codeBytes, write: false, execute: true);
        *(nuint*)(_state + SSpFloor) = VmStackFloor;
    }

    /// <summary>Guest calls in the machine push no further down than this.</summary>
    private nuint VmStackFloor => (nuint)_vmStack + (64 << 10);

    /// <summary>The translator's note of a guest instruction whose code starts here (blocks in a virtual machine).</summary>
    internal void NoteInstruction(byte* host, ulong pc, int giveBack, bool flagsInHost, int map)
    {
        if (_recCount == _recHost.Length)
        {
            // An interpreter has no such records. Allocate the first 80 KiB with the first instruction.
            int size = _recCount == 0 ? 1 << 12 : _recCount * 2;
            Array.Resize(ref _recHost, size);
            Array.Resize(ref _recPc, size);
            Array.Resize(ref _recInfo, size);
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
        if (_vmBehind) VmCatchUp();
        if (_vmLastFault != ulong.MaxValue)
        {
            if (FillTlb(_vmLastFault, _vmLastFaultWrite)) { _vmPrefilled++; VmFaultAround(_vmLastFault >> 12); }
            _vmLastFault = ulong.MaxValue;
        }
        // (by the mailbox, or by an exit: Hypervisor.Call and Await say which)
        vm.Call((ulong)Map.Enter, _vmStackTop, (ulong)regs, (ulong)_state, (ulong)host, Hypervisor.GuestBase);
        ulong lastFault = ulong.MaxValue, lastRip = 0;
        while (true)
        {
            Hypervisor.Fault f;
            try
            {
                // (the call returns, or its page fault waits for the answer: in the machine's handler, or at the exit)
                if (vm.Await(out ulong rax, out f)) return (int)rax;
            }
            catch (HypervisorException e)
            {
                throw new InvalidOperationException(e.Message + Where(e.Rip), e);
            }
            long answer = System.Diagnostics.Stopwatch.GetTimestamp();
            ulong linear = f.Address, rip = f.Rip, rflags = f.Rflags;
            uint error = f.ErrorCode;
            // The guest's address: the linear one less the base, which wraps for the upper half of 48 bits. (A
            // general protection fault has none: an access at a guest address of more than 48 bits, the guest's.)
            ulong address = unchecked(linear - Hypervisor.GuestBase);
            bool general = (error & Hypervisor.ErrorGeneral) != 0, write = (error & 2) != 0;
            if (!general && (error & 0x10) != 0)
                throw new InvalidOperationException($"generated code in the virtual machine: an instruction fetch faulted at {linear:x}{Where(rip)}");
            if (!general && (error & 0x8) != 0)
                throw new InvalidOperationException($"generated code in the virtual machine: a reserved bit in the machine's page tables for {linear:x}{Where(rip)}");
            if (!general && address >> 48 == 0 && FillTlb(address, write))
            {
                // (FillTlb has mapped the page in the machine too, by SetEntry; the instruction runs again)
                if (!vm.IsGuestMapped(address >> 12, write))
                    throw new InvalidOperationException($"the guest's page at {address:x} cannot be mapped in the virtual machine: the engine's memory is at {linear:x}");
                if (linear == lastFault && rip == lastRip)
                    throw new InvalidOperationException($"a page fault at {linear:x} came again after its page was mapped{Where(rip)}");
                lastFault = linear; lastRip = rip;
                VmFaultAround(address >> 12);
                _vmAnswerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - answer;
                vm.Resume();
                continue;
            }
            // The guest's own fault: the block leaves where the instruction began, and the engine's interpreter
            // runs it again (VmGuestFault)
            int r = RecordAt(rip);
            if (r < 0)
                throw new InvalidOperationException(general
                    ? $"a general protection fault in generated code that is no block's instruction{Where(rip)}"
                    : $"a guest page fault at {address:x} in generated code that is no block's instruction{Where(rip)}");
            int info = _recInfo[r];
            _vmFaultPc = _recPc[r];
            _vmFaultGive = info & (RecFlags - 1);
            // NZCV in the host's flags alone: in its stored form, as LAHF and SETO make it (the way out leaves it)
            if ((info & RecFlags) != 0) *(ushort*)(_state + SFlags) = (ushort)((rflags & 0xFF) << 8 | (rflags >> 11 & 1));
            _vmAnswerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - answer;
            vm.Redirect((ulong)_maps[info >> RecMapShift].FaultExit);
            lastFault = ulong.MaxValue;
        }
    }

    /// <summary>
    /// A guest fault in the machine (<see cref="ExitFault"/>, the register file at the instruction): the instruction
    /// again, by the engine's interpreter, which finds what generated code outside a machine finds where an access
    /// cannot be filled (ExitTlbMiss): a fault in one page, at the address of the access (which a page fault's CR2
    /// is not where the access lies in two pages, and which a general protection fault does not give), an access in
    /// two pages for the caller's interpreter (<see cref="CpuExit.HandBack"/>), or, where the page has come since,
    /// the instruction done. True: on at the pc it left.
    /// </summary>
    private bool VmGuestFault(ulong* x, ref long budget, out CpuExit exit)
    {
        _vmGuestFaults++;
        bool on;
        if (_whole)
        {
            // (Step: the caller's interpreter for an access in two pages, as after a block's hand back)
            on = Step(x, ref budget, 1, out exit);
        }
        else if (PageAt(x[32] >> 12) is not { } page)
        {
            _handBacks++;
            exit = CpuExit.HandBack;
            on = false;
        }
        else
        {
            _stepBudget = budget;
            int ran = Interpret(x, page, 1, null, out Left left);
            budget -= ran;
            _ownInstructions += ran;
            (on, exit) = left switch
            {
                Left.Done => (true, CpuExit.Block),
                Left.Fault => (false, CpuExit.Fault),
                Left.NotOwn => (false, CpuExit.HandBack),
                Left.Syscall => (false, CpuExit.Syscall),
                _ => (false, Raised(left, _leftWord)),
            };
            if (left == Left.Fault) _faults++;
            if (left == Left.NotOwn) _handBacks++;
        }
        // (the first access at a tagged address that the machine could not make, _tagged: code made from now on can)
        if (_tagged && !TakesTagsOff)
        {
            TakesTagsOff = true;
            FlushCode();
        }
        // (the kernel makes the page, and it is mapped before the instruction runs again: EnterVm)
        if (exit == CpuExit.Fault && FaultAddress >> 48 == 0) { _vmLastFault = FaultAddress; _vmLastFaultWrite = FaultWrite; }
        return on;
    }

    /// <summary>
    /// Whether code made for the machine takes the tag off a data address (<see cref="DataAddress"/>) before it makes
    /// the access. The machine's processor does not ignore the byte: a tagged address is a general protection fault
    /// there. The AND is up to a tenth of the time of code that does little else than load, and few programs have
    /// tags. So code is made without it until an access at a tagged address comes here (and is made by the
    /// interpreter, <see cref="VmGuestFault"/>), and all of it anew, with the AND, from then on.
    /// </summary>
    internal bool TakesTagsOff { get; private set; }

    // An access at a tagged address has found its page (FillTlb)
    private bool _tagged;

    private string Where(ulong rip)
    {
        int r = RecordAt(rip);
        return r < 0 ? "" : $" (guest pc {_recPc[r]:x})";
    }

    // ---- the machine's page tables, kept with the TLB ----

    /// <summary>
    /// The machine's page tables have nothing of the guest's any more. Where code runs outside the machine too
    /// (CpuEngine.HypervisorStretches.cs), they are left as they are until it is entered next, and nothing is mapped or
    /// unmapped there meanwhile: an address space's turn is often over without that, and making the tables anew for it
    /// was a fifth to two fifths of the time of two processes that answer each other over a pipe or a socket.
    /// </summary>
    private void VmClear()
    {
        if (StretchesOnHost) _vmBehind = true;
        else _vm?.ClearGuest();
    }

    /// <summary>The machine's page tables as the TLB is, before the machine runs (and what they had of the address space before, <see cref="VmSpaces"/>).</summary>
    private void VmCatchUp()
    {
        _vmBehind = false;
        SwitchVm(_space);
        Take(STlbR, _filledRead, write: false);
        Take(STlbW, _filledWrite, write: true);

        void Take(int tlb, List<int> filled, bool write)
        {
            foreach (int i in filled)
            {
                ulong* entry = (ulong*)(_state + tlb + (long)i * 16);
                // (flushed since, or never filled: SetEntry)
                if (entry[0] == ulong.MaxValue || entry[0] == 0 && i != 0) continue;
                VmMap(entry[0] >> 12, (byte*)(entry[0] + entry[1]), write);
            }
        }
    }

    private bool _vmBehind;

    // RULIDOT_CPU_WHP_SPACES, RULIDOT_CPU_KVM_SPACES; negative: not set
    private static readonly int s_vmSpaces = int.TryParse(Hypervisor.Setting("_SPACES"), out int spaces) ? Math.Max(0, spaces) : -1;
    private const int VmSpacesKept = 64;
    private long _vmSwitchTicks;

    /// <summary>
    /// The address spaces, the CPU's among them, whose pages the machine keeps in tables of their own while another is
    /// the CPU's; 0: none, and each begins its turn with nothing mapped but what the TLB brings back. (Android has
    /// some dozens of processes that take turns.) Where code runs outside the machine too, few turns enter it and
    /// what they save by this has not been measured: none there, unless the setting says so.
    /// </summary>
    private int VmSpaces => Opt.Spaces <= 0 || _pages is null ? 0 : s_vmSpaces >= 0 ? s_vmSpaces : StretchesOnHost ? 0 : VmSpacesKept;

    /// <summary>Another address space is the CPU's.</summary>
    private void VmSwitch(ulong key)
    {
        if (StretchesOnHost) _vmBehind = true; // (VmCatchUp)
        else SwitchVm(key);
    }

    /// <summary>The machine's page tables are the address space's: what they had of it when it left is checked, not mapped again by page faults.</summary>
    private void SwitchVm(ulong key)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_vm!.SwitchGuest(key, VmSpaces)) _vm.Recheck(this);
        _vmSwitchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
    }

    /// <summary>The guest's pages, for the machine's look at them (<see cref="Hypervisor.Recheck"/>).</summary>
    internal IGuestPages Pages => _pages;

    /// <summary>A TLB entry was set: the page is mapped in the machine too, until a flush; once, at its address without a tag.</summary>
    private void VmMap(ulong vpage, byte* page, bool write) => _vm!.MapGuest(DataAddress(vpage << 12) >> 12, page, write);

    /// <summary>
    /// Pages after one that was just mapped for a page fault, as the guest's page tables have them: a page fault of
    /// the machine's costs microseconds where a TLB fill costs a fraction of one, and what is used next is mostly
    /// the next page (RULIDOT_CPU_WHP_AROUND, RULIDOT_CPU_KVM_AROUND pages; 0: none).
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
            vm.MapGuest(v, page, write: _pages.ResolveData(v, write: true) == page && !IsCodeSource(page), ahead: true);
            _vmAround++;
        }
    }

    private static readonly int s_vmAround = int.TryParse(Hypervisor.Setting("_AROUND"), out int around) ? around : 15;
    private long _vmAround, _vmPrefilled;
    // The guest's last fault: the kernel has made the page by the time the instruction runs again, which is when
    // it is mapped, before the machine runs (and not by another page fault)
    private ulong _vmLastFault = ulong.MaxValue;
    private bool _vmLastFaultWrite;

    public string? HypervisorReport => RunsUnchanged ? UnchangedReport : _vm is null
        ? _vmRefused is null ? null : $"[host] cpu: no virtual machine for generated code, which runs as ever: {_vmRefused}"
        : _vm.Report() + $"; {_vmGuestFaults:N0} guest faults, {_vmPrefilled:N0} of their pages mapped before the guest ran again, {_vmAround:N0} pages mapped around page faults; "
            + $"the host answered the machine's page faults in {System.Diagnostics.Stopwatch.GetElapsedTime(0, _vmAnswerTicks).TotalMilliseconds:F0} ms and changed its address space in {System.Diagnostics.Stopwatch.GetElapsedTime(0, _vmSwitchTicks).TotalMilliseconds:F0} ms"
            + StretchReport
            + (_vm.PlatformCounts() is { } counts ? "\n" + counts : "");
}
