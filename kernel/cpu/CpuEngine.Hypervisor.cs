// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;
using static Rulidot.GuestCpu.Asm;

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
    private nint[] _recHost = new nint[1 << 12]; // (they grow: a new engine has no large objects)
    private ulong[] _recPc = new ulong[1 << 12];
    private int[] _recInfo = new int[1 << 12];
    private int _recCount;
    private const int RecFlags = 1 << 15, RecMapShift = 16;

    // A guest fault that a block's way out is on its way to report
    private ulong _vmFaultPc;
    private int _vmFaultGive;
    private long _vmGuestFaults;
    // The host's time with the machine's page faults: from the fault in the mailbox (or at the exit) to the answer
    private long _vmAnswerTicks;

    /// <summary>Blocks reach guest memory at [R15 + address], with no look into the TLB: a fixed offset, or a virtual machine.</summary>
    internal bool Direct => Opt.FixedOffset || _vm is not null;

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
        vm.Private(_vmStack, VmStackBytes); vm.Private(_state, StateBytes); vm.Private(_code, (nuint)_codeBytes);
        vm.MapOwn(_vmStack, VmStackBytes, write: true, execute: false);
        vm.MapOwn(_state, StateBytes, write: true, execute: false);
        // The whole cache, committed or not: it is committed as it fills, and what is committed is there
        vm.MapOwn(_code, (nuint)_codeBytes, write: false, execute: true);
        // Guest calls push no further down than this
        *(nuint*)(_state + SSpFloor) = (nuint)_vmStack + (64 << 10);
    }

    // A second slot for a page displaced by another 4 GiB away, or old enough that the engine
    // would drop it on a switch. Both slots are checked against the guest's mappings on return.
    // Behind them a cache of translated blocks, indexed by page id as well as pc: two targets
    // that want the same jump cache entry need not displace one another here too.
    internal const int SVmSlots = StateSize;
    private const int SVmBlocks = SVmSlots + SlotCount * 4, VmBlockBytes = 16;
    private const uint VmHash = 0x9E3779B9;
    internal bool VmJumps => InVm && !Opt.NoChain;
    private nuint StateBytes => (nuint)(VmJumps ? SVmBlocks + JcSize * VmBlockBytes : StateSize);

    private ref uint VmSlot(int index) => ref *(uint*)(_state + SVmSlots + index * 4);

    private void CacheVmBlock(Block block)
    {
        uint id = block.Page.Id;
        uint index = ((id * VmHash ^ (uint)block.Pc) >> 2) & (JcSize - 1);
        byte* entry = _state + SVmBlocks + index * VmBlockBytes;
        *(ulong*)entry = block.Pc;
        *(uint*)(entry + 8) = id;
        *(uint*)(entry + 12) = (uint)((byte*)block.Entry - _code);
    }

    /// <summary>
    /// A miss of the inline jump cache. Try the block of each valid page in turn. RAX stays the full
    /// guest pc on a miss. An invalidated block has the usual jump out at its entry, and FlushCode
    /// clears the cache before any entry address is reused.
    /// </summary>
    private void EmitVmIndirect(int slots)
    {
        var a = A;
        a.MovRR(true, RCX, RAX);
        a.Shift(SHR, true, RCX, 12);
        a.AluI(AND, false, RCX, SlotCount - 1);
        a.MovRMIdx32(RCX, R13, RCX, 2, slots);
        a.Test(false, RCX, RCX);
        byte* empty = a.Jcc8(CcE);
        a.MovRI(RDX, VmHash);
        a.Imul(false, RDX, RCX);
        a.Alu(XOR, false, RDX, RAX);
        a.AluI(AND, false, RDX, (JcSize - 1) * 4);
        a.AluRMIdx(CMP, true, RAX, R13, RDX, 2, SVmBlocks);
        byte* otherPc = a.Jcc8(CcNE);
        a.AluRMIdx(CMP, false, RCX, R13, RDX, 2, SVmBlocks + 8);
        byte* otherPage = a.Jcc8(CcNE);
        a.MovRMIdx32(RDX, R13, RDX, 2, SVmBlocks + 12);
        if (slots == SSlots)
        {
            // Fill the inline cache too, so a repeated jump takes the short path next time.
            a.MovMR(false, R13, SScratch, RCX);
            a.LeaScaled(false, RCX, RAX, 3, 0);
            a.AluI(AND, false, RCX, (JcSize - 1) * JcEntry);
            a.LeaIdx(true, RCX, R13, RCX, 0, SJc);
            a.MovMR(true, RCX, 0, RAX);
            a.MovRM(false, RAX, R13, SScratch);
            a.MovMR(false, RCX, 16, RAX);
        }
        a.MovRI(RAX, (ulong)_code);
        a.Alu(ADD, true, RDX, RAX);
        if (slots == SSlots) a.MovMR(true, RCX, 8, RDX);
        a.JmpReg(RDX);
        a.Here8(empty);
        a.Here8(otherPc);
        a.Here8(otherPage);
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
        // (the kernel makes the page, and it is mapped before the instruction runs again: EnterVm)
        if (exit == CpuExit.Fault && FaultAddress >> 48 == 0) { _vmLastFault = FaultAddress; _vmLastFaultWrite = FaultWrite; }
        return on;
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
            vm.MapGuest(v, page, write: _pages.ResolveData(v, write: true) == page && !IsCodeSource(page));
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
            + $"the host answered the machine's page faults in {System.Diagnostics.Stopwatch.GetElapsedTime(0, _vmAnswerTicks).TotalMilliseconds:F0} ms"
            + (_vm.PlatformCounts() is { } counts ? "\n" + counts : "");
}
