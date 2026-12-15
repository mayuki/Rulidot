// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Rulidot.GuestCpu;

/// <summary>
/// The machine of KVM (<see cref="Hypervisor"/>): a VM of /dev/kvm, with a virtual processor for each of the
/// machine's CPUs, on Linux on x64.
/// </summary>
/// <remarks>
/// <para>
/// KVM differs from the Windows Hypervisor Platform where the machine meets the host:
/// </para>
/// <list type="bullet">
/// <item>An exception in the machine is the machine's: KVM delivers it by the machine's IDT and tells the host
/// nothing (an exception it cannot deliver shuts the machine down). So calls and page faults always go by the
/// mailbox (Hypervisor.Mailbox.cs), whose loop and handler run at CPL 0; with exits (not
/// <see cref="Hypervisor.Spinning"/>) the processor runs on the host's thread, and the machine tells it of every
/// call's end and every page fault by an exit (the OUT of the host's wakeup, which it always makes then). The host
/// reads and writes no register per call: what a call is and what it did is in the mailbox. A general protection
/// fault (an access at a guest address of more than 48 bits) goes to the page fault's handler, marked; the other
/// exceptions have handlers that write which it was to the mailbox and halt.</item>
/// <item>Memory is the process's own as KVM finds it by address: a memory slot is a range of the process's
/// addresses at a guest-physical address, and what is there (committed, given back to the system, mapped again)
/// is what the machine sees, page by page, as the process does. A range is the engine's own allocation, given
/// with its size, or the mapping of the process's that holds an address (/proc/self/maps): the kernel's memory,
/// the register files.</item>
/// <item>A VM has no limit of one for a process: every machine of a process has its own.</item>
/// <item>A virtual processor cannot be taken out of a VM: one that an engine leaves stays, and the next engine of
/// the machine takes it over (its registers set again).</item>
/// <item>With exits the threads that run an engine are the kernel's tasks', which change with the guest's, and KVM
/// before Linux 6.13 waits for a grace period of RCU whenever a virtual processor is run by another thread than the
/// last: there each thread has a virtual processor of its own, its lane (<see cref="PerThread"/>).</item>
/// </list>
/// </remarks>
internal sealed unsafe partial class KvmHypervisor : Hypervisor
{
    // ioctls (x86-64) and capabilities
    private const nuint KvmGetApiVersion = 0xAE00, KvmCreateVm = 0xAE01, KvmCheckExtension = 0xAE03, KvmGetVcpuMmapSize = 0xAE04,
        KvmGetSupportedCpuid = 0xC008AE05, KvmCreateVcpu = 0xAE41, KvmSetUserMemoryRegion = 0x4020AE46, KvmSetTssAddr = 0xAE47,
        KvmRun = 0xAE80, KvmGetRegs = 0x8090AE81, KvmSetRegs = 0x4090AE82, KvmGetSregs = 0x8138AE83, KvmSetSregs = 0x4138AE84,
        KvmSetCpuid2 = 0x4008AE90, KvmSetXcrs = 0x4188AEA7, KvmGetStatsFd = 0xAECE;
    private const int CapUserMemory = 3, CapNrMemslots = 10, CapXcrs = 56, CapImmediateExit = 136;

    // Exit reasons (KVM_EXIT_*), and the parts of struct kvm_run that are read: the reason, and its union
    private const uint ExitIo = 2, ExitHlt = 5, ExitMmio = 6, ExitShutdown = 8, ExitFailEntry = 9, ExitIntr = 10, ExitInternalError = 17, ExitMemoryFault = 39;
    private const int RunImmediateExit = 1, RunExitReason = 8, RunData = 32;
    private const int RegsSize = 144, SregsSize = 312, XcrsSize = 392;
    private const int Eperm = 1, Enoent = 2, Eintr = 4, Enxio = 6, E2big = 7, Eagain = 11, Eacces = 13, Efault = 14, Enodev = 19;

    // /dev/kvm, what is learned of it once, and of the host's processor
    private static int s_kvm = -1, s_runBytes, s_slots, s_physicalBits;
    private static byte[]? s_cpuid;   // KVM_GET_SUPPORTED_CPUID's answer: struct kvm_cpuid2 with its entries
    private static bool s_xcrs, s_immediateExit;

    // This engine's virtual processor: its descriptor, and its struct kvm_run (the lane's that runs now)
    private int _vcpu = -1;
    private byte* _run;
    private bool _reused;
    public long Interrupted, ThreadChanges, ThreadChangeTicks;

    /// <summary>
    /// A virtual processor of the engine's: the one it was given (the first), or, with exits where a change of the
    /// thread that runs one is costly (<see cref="PerThread"/>), one for each thread that runs the engine.
    /// </summary>
    private sealed class Lane
    {
        public int Vcpu;
        public nint Run;
        /// <summary>The thread that it is the lane of (0: none yet).</summary>
        public int Thread;
        /// <summary>The thread that ran it last: KVM's vcpu->pid.</summary>
        public int RanOn;
        /// <summary>How many flushes had been asked for (<see cref="Hypervisor._flushesAsked"/>) when it last flushed its TLB.</summary>
        public long Flushed = -1;
        public long Used;
    }

    private Lane _lane = new();
    private readonly Dictionary<int, Lane> _lanes = [];
    private readonly List<Lane> _allLanes = [];
    private long _laneClock;
    private bool _noMoreVcpus;
    public int Lanes, LaneTakeovers;
    // (lanes beyond these: the one used longest ago goes to the next thread, at the cost of one grace period)
    private const int MaxLanes = 32;

    /// <summary>
    /// With exits, a virtual processor for each thread that runs the engine (its lane), and so each run always by the
    /// same thread: KVM before Linux 6.13 waits for a grace period of RCU (synchronize_rcu: milliseconds, and more in a
    /// virtual machine of a cloud's) whenever a virtual processor is run by another thread than the last, and the
    /// threads that run the engine are the kernel's tasks', which change with the guest's tasks. A thread's lane
    /// flushes its TLB before it runs if a flush was asked for since it last did. RULIDOT_CPU_KVM_LANES=1 or 0 says
    /// so either way.
    /// </summary>
    internal static bool PerThread { get; } = Setting("_LANES") switch
    {
        "1" => true,
        "0" => false,
        _ => KernelBefore(6, 13),
    };

    // What KVM keeps of a machine besides (Hypervisor.PlatformShare, made with the VM; of the runtime's own types): the
    // virtual processors' descriptors (-1: not made yet) and their struct kvm_run; the next memory slot, and slots
    // given back
    private object[] Kvm => (object[])PlatformShare.Value!;
    private int[] Vcpus => (int[])Kvm[0];
    private nint[] RunsOf => (nint[])Kvm[1];
    private StrongBox<int> NextSlot => (StrongBox<int>)Kvm[2];
    private Stack<int> FreeSlots => (Stack<int>)Kvm[3];
    // (and the virtual processors beyond the CPUs' own: those of lanes that engines left, and the next one's number)
    private Stack<(int Vcpu, nint Run)> SpareVcpus => (Stack<(int, nint)>)Kvm[4];
    private StrongBox<int> NextVcpu => (StrongBox<int>)Kvm[5];

    /// <summary>With exits, the mailbox serves calls and page faults just the same (the exceptions are the machine's own).</summary>
    public override bool Mailbox => true;

    /// <summary>Whether the running kernel's version is before major.minor (/proc/sys/kernel/osrelease, as "6.8.0-90-generic"); not known: false.</summary>
    private static bool KernelBefore(int major, int minor)
    {
        try
        {
            string[] parts = File.ReadAllText("/proc/sys/kernel/osrelease").Trim().Split('.', '-');
            return parts.Length >= 2 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out int a) && int.TryParse(parts[1], CultureInfo.InvariantCulture, out int b)
                && (a < major || a == major && b < minor);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether this process can have such a machine: Linux on x64 with /dev/kvm there and usable. Null if so, else
    /// why not, for a host's log.
    /// </summary>
    internal static string? Probe()
    {
        try
        {
            int fd = open("/dev/kvm", ORdWr | OCloExec);
            if (fd < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                return $"/dev/kvm cannot be opened: {Marshal.GetPInvokeErrorMessage(error)}" + error switch
                {
                    Eacces or Eperm => " (to use KVM a user is in the group of /dev/kvm, kvm as a rule: sudo usermod -aG kvm $USER, then log in again)",
                    Enoent or Enxio or Enodev => " (KVM is not loaded: the module kvm_intel or kvm_amd, which needs virtualization on in the firmware"
                        + " or, in a virtual machine, nested virtualization)",
                    _ => "",
                };
            }
            // (what failed, with the error; /dev/kvm closed)
            string Failed(string what, bool error = true)
            {
                string why = error ? $": {Marshal.GetLastPInvokeErrorMessage()}" : "";
                close(fd);
                return what + why;
            }
            int version = ioctl(fd, KvmGetApiVersion, 0);
            if (version != 12) return Failed($"KVM's API is version {version}, not 12", error: version < 0);
            if (ioctl(fd, KvmCheckExtension, CapUserMemory) <= 0) return Failed("KVM has no KVM_CAP_USER_MEMORY", error: false);
            int run = ioctl(fd, KvmGetVcpuMmapSize, 0);
            if (run <= 0) return Failed("KVM_GET_VCPU_MMAP_SIZE failed", error: run < 0);
            if (SupportedCpuid(fd) is not { } cpuid) return Failed("KVM_GET_SUPPORTED_CPUID failed");
            s_kvm = fd;
            s_runBytes = run;
            s_cpuid = cpuid;
            s_xcrs = ioctl(fd, KvmCheckExtension, CapXcrs) > 0;
            s_immediateExit = ioctl(fd, KvmCheckExtension, CapImmediateExit) > 0;
            int slots = ioctl(fd, KvmCheckExtension, CapNrMemslots);
            s_slots = slots > 0 ? slots : 32;
            s_physicalBits = PhysicalBits(cpuid);
            return null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return $"libc cannot be called: {e.Message}";
        }
    }

    /// <summary>KVM_GET_SUPPORTED_CPUID: what a virtual processor of this host can be, which each one is made as.</summary>
    private static byte[]? SupportedCpuid(int fd)
    {
        for (int entries = 128; entries <= 4096; entries *= 2)
        {
            byte[] buffer = new byte[8 + entries * 40];
            fixed (byte* p = buffer)
            {
                *(uint*)p = (uint)entries;
                if (ioctl(fd, KvmGetSupportedCpuid, (nint)p) == 0) return buffer[..(8 + (int)*(uint*)p * 40)];
                if (Marshal.GetLastPInvokeError() != E2big) return null;
            }
        }
        return null;
    }

    /// <summary>The guest-physical addresses the machine's page tables can name: CPUID 0x80000008's, as KVM gives it.</summary>
    private static int PhysicalBits(byte[] cpuid)
    {
        fixed (byte* p = cpuid)
        {
            uint count = *(uint*)p;
            for (uint i = 0; i < count; i++)
            {
                byte* entry = p + 8 + i * 40;
                if (*(uint*)entry == 0x8000_0008) return (int)(*(uint*)(entry + 12) & 0xFF);
            }
        }
        return X86Base.IsSupported && (uint)X86Base.CpuId(unchecked((int)0x8000_0000), 0).Eax >= 0x8000_0008
            ? X86Base.CpuId(unchecked((int)0x8000_0008), 0).Eax & 0xFF : 36;
    }

    /// <inheritdoc cref="Hypervisor(bool, object[])"/>
    /// <param name="processors">The VM's virtual processors at most, where this engine makes it: one for each CPU the machine may have.</param>
    public KvmHypervisor(bool spin, object[]? share, int processors) : base(spin, share)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"KVM is not available: {why}");
        Open(processors);
    }

    protected override nint CreateMachine(int processors)
    {
        // (KVM_CREATE_VM may be cut short by a signal, as the runtime's to suspend a thread: made again then)
        int vm, errno;
        do
        {
            vm = ioctl(s_kvm, KvmCreateVm, 0);
            errno = vm < 0 ? Marshal.GetLastPInvokeError() : 0;
        }
        while (errno == Eintr);
        if (vm < 0) throw new InvalidOperationException($"KVM: KVM_CREATE_VM failed (errno {errno})");
        if (vm == 0)
        {
            // (a descriptor of 0 would read as no machine in the share)
            int moved = fcntl(vm, FDupFdCloExec, 1);
            close(vm);
            if (moved < 0) throw new InvalidOperationException("KVM: the VM's descriptor");
            vm = moved;
        }
        // (Intel's processors want three pages of guest-physical space for a TSS of real mode, which this machine
        // never has; below 4 GiB, where none of its memory is)
        ioctl(vm, KvmSetTssAddr, unchecked((nint)0xFFFB_D000));
        PlatformShare.Value = new object[]
        {
            Enumerable.Repeat(-1, processors).ToArray(), new nint[processors], new StrongBox<int>(), new Stack<int>(),
            new Stack<(int, nint)>(), new StrongBox<int>(processors),
        };
        return vm;
    }

    protected override void CreateProcessor(uint index)
    {
        int[] vcpus = Vcpus;
        if (vcpus[index] < 0)
        {
            if (MakeVcpu(index, out int fd, out nint run) is { } why) throw new InvalidOperationException($"KVM: {why}");
            vcpus[index] = fd;
            RunsOf[index] = run;
        }
        else _reused = true;
        _vcpu = vcpus[index];
        _run = (byte*)RunsOf[index];
        _lane = new Lane { Vcpu = _vcpu, Run = (nint)_run };
        _allLanes.Add(_lane);
        Lanes = 1;
    }

    /// <summary>A virtual processor of the VM (under the share's lock), with its struct kvm_run and the host's CPUID; null if made, else why not.</summary>
    private string? MakeVcpu(uint id, out int fd, out nint run)
    {
        run = 0;
        fd = ioctl((int)_partition, KvmCreateVcpu, (nint)id);
        if (fd < 0) return $"KVM_CREATE_VCPU failed (errno {Marshal.GetLastPInvokeError()})";
        run = mmap(0, (nuint)s_runBytes, ProtRead | ProtWrite, MapShared, fd, 0);
        string? why = run == -1 ? $"the virtual processor's struct kvm_run (errno {Marshal.GetLastPInvokeError()})" : null;
        fixed (byte* cpuid = s_cpuid)
            if (why is null && ioctl(fd, KvmSetCpuid2, (nint)cpuid) < 0) why = $"KVM_SET_CPUID2 failed (errno {Marshal.GetLastPInvokeError()})";
        if (why is null) return null;
        if (run != -1 && run != 0) munmap(run, (nuint)s_runBytes);
        close(fd);
        return why;
    }

    protected override void StartProcessor()
    {
        Start(_vcpu, _run, _reused);
        // With exits the machine always wakes the host (an exit) when a call is done or faults: the host waits
        // in KVM_RUN then. And whatever the processor knew of another engine's tables goes before the first call.
        *(int*)(_box + BoxHostSleeps) = Spinning ? 0 : 1;
        FlushLater();
    }

    /// <summary>A virtual processor's registers: at the loop in this engine's own page, with its tables.</summary>
    private void Start(int vcpu, byte* run, bool reused)
    {
        if (reused && s_immediateExit)
        {
            // (a processor that another engine ran: the I/O it left the host at is completed before its registers change)
            run[RunImmediateExit] = 1;
            ioctl(vcpu, KvmRun, 0);
            run[RunImmediateExit] = 0;
        }

        // 64-bit mode at CPL 0, with no interrupts: the GDT's segments, the IDT of the machine's own page, the page tables
        byte* s = stackalloc byte[SregsSize];
        Check(ioctl(vcpu, KvmGetSregs, (nint)s), "KVM_GET_SREGS");
        Segment(s + 0, SelectorCode, type: 11, db: 0, l: 1);           // CS: 64-bit code
        foreach (int at in (ReadOnlySpan<int>)[24, 48, 72, 96, 120])     // DS, ES, FS, GS, SS
            Segment(s + at, SelectorData, type: 3, db: 1, l: 0);
        Segment(s + 144, 0x28, type: 11, db: 0, l: 0, limit: 0x67, system: true); // TR: a busy TSS, never read
        new Span<byte>(s + 168, 24).Clear();                            // LDTR: none
        *(ushort*)(s + 168 + 14) = 2; s[168 + 22] = 1;
        *(ulong*)(s + 192) = (ulong)(_system + SystemGdt); *(ushort*)(s + 200) = GdtLimit;
        *(ulong*)(s + 208) = (ulong)(_system + SystemIdt); *(ushort*)(s + 216) = IdtLimit;
        *(ulong*)(s + 224) = 0x8001_0033;                               // CR0: PG, WP, NE, ET, MP, PE
        *(ulong*)(s + 232) = 0;                                         // CR2
        *(ulong*)(s + 240) = _root;                                     // CR3
        *(ulong*)(s + 248) = 1UL << 5 | 1UL << 9 | 1UL << 10 | 1UL << 18; // CR4: PAE, OSFXSR, OSXMMEXCPT, OSXSAVE
        *(ulong*)(s + 256) = 0;                                         // CR8
        *(ulong*)(s + 264) = 1UL << 8 | 1UL << 10 | 1UL << 11;          // EFER: LME, LMA, NXE
        new Span<byte>(s + 280, 32).Clear();                            // no interrupt pending
        Check(ioctl(vcpu, KvmSetSregs, (nint)s), "KVM_SET_SREGS");

        // At the loop, with RBX at the mailbox (the loop takes its stack from a call)
        byte* r = stackalloc byte[RegsSize];
        new Span<byte>(r, RegsSize).Clear();
        *(ulong*)(r + 8) = (ulong)_box;                                 // RBX
        *(ulong*)(r + 48) = (ulong)_box + 4096;                         // RSP
        *(ulong*)(r + 128) = _loop;                                     // RIP
        *(ulong*)(r + 136) = 0x2;                                       // RFLAGS: no interrupts
        Check(ioctl(vcpu, KvmSetRegs, (nint)r), "KVM_SET_REGS");

        if (s_xcrs)
        {
            // XCR0: x87, SSE, AVX
            byte* x = stackalloc byte[XcrsSize];
            new Span<byte>(x, XcrsSize).Clear();
            *(uint*)x = 1;
            *(ulong*)(x + 16) = 7;
            Check(ioctl(vcpu, KvmSetXcrs, (nint)x), "KVM_SET_XCRS");
        }
    }

    /// <summary>A segment of struct kvm_segment: flat, present, DPL 0.</summary>
    private static void Segment(byte* at, ushort selector, byte type, byte db, byte l, uint limit = 0xFFFF_FFFF, bool system = false)
    {
        new Span<byte>(at, 24).Clear();
        *(uint*)(at + 8) = limit;
        *(ushort*)(at + 12) = selector;
        at[14] = type;
        at[15] = 1;                     // present
        at[17] = db;
        at[18] = (byte)(system ? 0 : 1); // a code or data segment
        at[19] = l;
        at[20] = (byte)(limit == 0xFFFF_FFFF ? 1 : 0); // granularity of pages
    }

    // ---- guest-physical memory ----

    protected override (nint Start, nint End) Reservation(nint address, nuint bytes)
    {
        if (bytes != 0) return (address & ~(nint)0xFFF, (address + (nint)bytes + 0xFFF) & ~(nint)0xFFF);
        // The mapping of the process's that holds the address (a range of its addresses with the same protection
        // and kind, which may have grown into its neighbours: what of them is the machine's already, stays so)
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            int dash = line.IndexOf('-'), space = line.IndexOf(' ');
            if (dash <= 0 || space <= dash) continue;
            ulong start = ulong.Parse(line.AsSpan(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            ulong end = ulong.Parse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if ((ulong)address >= start && (ulong)address < end) return ((nint)start, (nint)end);
        }
        throw new InvalidOperationException($"no mapping of the process's at {address:x} for the machine's memory");
    }

    protected override int MapRange(nint start, ulong gpa, ulong size)
    {
        if (s_physicalBits < 64 && gpa + size > 1UL << s_physicalBits)
            throw new InvalidOperationException($"KVM: the machine's guest-physical addresses are full ({s_physicalBits} bits) with {size:N0} bytes more at {start:x}");
        int slot = FreeSlots.Count != 0 ? FreeSlots.Pop() : NextSlot.Value++;
        if (slot >= s_slots) throw new InvalidOperationException($"KVM: the machine's {s_slots} memory slots are all taken");
        if (SetSlot(slot, gpa, size, start) < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            FreeSlots.Push(slot);
            throw new InvalidOperationException($"KVM: KVM_SET_USER_MEMORY_REGION of {size:N0} bytes at {start:x} failed (errno {errno})");
        }
        return slot;
    }

    protected override void UnmapRange((nint Start, nint End, ulong Gpa, int Slot) range)
    {
        if (SetSlot(range.Slot, range.Gpa, 0, 0) == 0) FreeSlots.Push(range.Slot);
    }

    /// <summary>KVM_SET_USER_MEMORY_REGION: a slot of so many bytes of the process's at a guest-physical address, or none (size 0).</summary>
    private int SetSlot(int slot, ulong gpa, ulong size, nint host)
    {
        // struct kvm_userspace_memory_region: slot, flags, guest_phys_addr, memory_size, userspace_addr
        ulong* region = stackalloc ulong[4];
        *(uint*)region = (uint)slot;
        *((uint*)region + 1) = 0;
        region[1] = gpa;
        region[2] = size;
        region[3] = (ulong)host;
        return ioctl((int)_partition, KvmSetUserMemoryRegion, (nint)region);
    }

    // (KVM has no way to take a virtual processor out of a VM: it stays for the next engine of the machine, and
    // those of lanes beyond the first for the next engines' lanes)
    protected override void LeaveProcessor()
    {
        foreach (Lane lane in _allLanes.Skip(1)) SpareVcpus.Push((lane.Vcpu, lane.Run));
        _allLanes.Clear();
        _lanes.Clear();
        _vcpu = -1;
        _run = null;
    }

    protected override void DeleteMachine()
    {
        int[] vcpus = Vcpus;
        nint[] runs = RunsOf;
        for (int i = 0; i < vcpus.Length; i++)
        {
            if (vcpus[i] < 0) continue;
            munmap(runs[i], (nuint)s_runBytes);
            close(vcpus[i]);
        }
        foreach ((int vcpu, nint run) in SpareVcpus)
        {
            munmap(run, (nuint)s_runBytes);
            close(vcpu);
        }
        close((int)_partition);
    }

    // ---- the virtual processor ----

    public override void Call(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3)
    {
        if (!PerThread || Spinning)
        {
            Post(function, rsp, a0, a1, a2, a3);
            return;
        }
        // (the calling thread's lane makes the call, and its page faults: a flush asked for since it last flushed is its)
        TakeLane();
        _flushPending = _lane.Flushed != _flushesAsked;
        Post(function, rsp, a0, a1, a2, a3);
        _lane.Flushed = _flushesAsked;
    }

    /// <summary>The calling thread's lane becomes the virtual processor that runs (<see cref="PerThread"/>): its own, a new one, or the one used longest ago.</summary>
    private void TakeLane()
    {
        int thread = Environment.CurrentManagedThreadId;
        Lane lane = _lane;
        if (lane.Thread != thread)
        {
            if (!_lanes.TryGetValue(thread, out lane!))
            {
                lane = _lane.Thread == 0 ? _lane : NewLane() ?? Oldest();
                if (lane.Thread != 0)
                {
                    _lanes.Remove(lane.Thread);
                    LaneTakeovers++;
                }
                lane.Thread = thread;
                _lanes[thread] = lane;
            }
            _lane = lane;
            _vcpu = lane.Vcpu;
            _run = (byte*)lane.Run;
        }
        lane.Used = ++_laneClock;
    }

    /// <summary>
    /// A lane for the calling thread: a virtual processor that an engine of the machine left, or a new one, at the
    /// loop of this engine's page; null: as many lanes as there may be, or KVM would make no more.
    /// </summary>
    private Lane? NewLane()
    {
        if (_allLanes.Count >= MaxLanes || _noMoreVcpus) return null;
        int vcpu;
        nint run;
        bool reused;
        lock (ShareLock)
        {
            if (SpareVcpus.TryPop(out (int Vcpu, nint Run) spare))
            {
                (vcpu, run) = spare;
                reused = true;
            }
            else
            {
                if (MakeVcpu((uint)NextVcpu.Value, out vcpu, out run) is not null)
                {
                    _noMoreVcpus = true;
                    return null;
                }
                NextVcpu.Value++;
                reused = false;
            }
        }
        var lane = new Lane { Vcpu = vcpu, Run = run };
        _allLanes.Add(lane);
        Lanes++;
        Start(vcpu, (byte*)run, reused);
        return lane;
    }

    /// <summary>The lane used longest ago, which the calling thread takes over (KVM_RUN by another thread than the last: a grace period, once).</summary>
    private Lane Oldest()
    {
        Lane oldest = _lane;
        foreach (Lane lane in _lanes.Values)
            if (lane.Used < oldest.Used) oldest = lane;
        return oldest;
    }

    public override bool Await(out ulong rax, out Fault fault)
    {
        if (Spinning) return AwaitSpinning(out rax, out fault);
        // With exits the processor runs here until the mailbox has the call's end or a page fault: the machine says
        // so by an exit, and whatever else it stops for (a signal to this thread) it is run again
        while (true)
        {
            if (Take(out rax, out fault) is { } done) return done;
            switch (RunProcessor())
            {
                case Stop.Failed:
                    Volatile.Write(ref *(int*)(_box + BoxState), StateFailed);
                    throw Failure();
                case Stop.Halted when Volatile.Read(ref *(int*)(_box + BoxState)) != StateFailed:
                    _failure ??= "it halted";
                    throw Failure();
            }
        }
    }

    public override void Resume()
    {
        LaneFlush();
        ResumeByMailbox();
        _lane.Flushed = _flushesAsked;
    }

    public override void Redirect(ulong rip)
    {
        LaneFlush();
        RedirectByMailbox(rip);
        _lane.Flushed = _flushesAsked;
    }

    // (the lane that faulted goes on, on its thread: with lanes, whether it flushes is by what it has seen)
    private void LaneFlush()
    {
        if (PerThread && !Spinning) _flushPending = _lane.Flushed != _flushesAsked;
    }

    protected override Stop RunProcessor()
    {
        // (KVM_RUN by another thread than the last costs more, before Linux 6.13 a grace period of RCU: counted)
        int thread = Environment.CurrentManagedThreadId;
        bool changed = thread != _lane.RanOn && _lane.RanOn != 0;
        _lane.RanOn = thread;
        long t = Stopwatch.GetTimestamp();
        int result = ioctl(_vcpu, KvmRun, 0);
        int errno = result < 0 ? Marshal.GetLastPInvokeError() : 0;
        long spent = Stopwatch.GetTimestamp() - t;
        Ticks += spent;
        if (changed)
        {
            ThreadChanges++;
            ThreadChangeTicks += spent;
        }
        Runs++;
        if (result < 0)
        {
            if (errno is Eintr or Eagain)
            {
                Interrupted++;
                return Stop.Interrupted;
            }
            return Fail($"KVM_RUN failed (errno {errno}{(errno == Efault ? ": the machine reached memory of the host's that is not there" : "")})");
        }
        uint reason = *(uint*)(_run + RunExitReason);
        switch (reason)
        {
            // (KVM leaves RIP at the OUT and goes on behind it when it runs next, unless RIP is set meanwhile)
            case ExitIo when _run[RunData] == 1 && *(ushort*)(_run + RunData + 2) is PortPark or PortWake:
                IoExits++;
                return *(ushort*)(_run + RunData + 2) == PortPark ? Stop.Park : Stop.Wake;
            case ExitIntr:
                Interrupted++;
                return Stop.Interrupted;
            case ExitHlt:
                return Stop.Halted;
            case ExitShutdown:
                return Fail("the machine shut down (an exception it could not take, as a fault on its own stack)");
            case ExitFailEntry:
                return Fail($"the processor did not enter the machine (reason {*(ulong*)(_run + RunData):x})");
            case ExitInternalError:
                return Fail($"KVM's internal error {*(uint*)(_run + RunData)}");
            case ExitMmio:
                return Fail($"an access to guest-physical {*(ulong*)(_run + RunData):x}, where the machine has no memory");
            case ExitMemoryFault:
                return Fail($"an access to guest-physical {*(ulong*)(_run + RunData + 8):x}, which KVM could not give memory of the host's");
            case ExitIo:
                return Fail($"an I/O exit at port {*(ushort*)(_run + RunData + 2):x}");
            default:
                return Fail($"exit {reason}");
        }

        Stop Fail(string what)
        {
            byte* r = stackalloc byte[RegsSize];
            _failureRip = ioctl(_vcpu, KvmGetRegs, (nint)r) == 0 ? *(ulong*)(r + 128) : 0;
            _failure = $"{what} at {_failureRip:x}";
            return Stop.Failed;
        }
    }

    // (a thread that waits in the machine's loop parks by itself within some hundred microseconds; one that waits for
    // the host's word on a page fault is sent to the HLT by Hypervisor.StopSpinning)

    /// <summary>
    /// The first logical processor of each of the host's cores that this process may run on, as an affinity mask
    /// (cpu_set_t); null: not known, or fewer than two. The machine's threads keep to them: the virtual processor
    /// runs on the thread that runs it, and two of them on the two logical processors of one core compute slower
    /// each (WhpHypervisor.KeepToCores). RULIDOT_CPU_KVM_CORES=0: anywhere.
    /// </summary>
    private static readonly byte[]? s_firstOfEachCore = Setting("_CORES") == "0" ? null : FirstOfEachCore();

    protected override void KeepToCores()
    {
        if (s_firstOfEachCore is null) return;
        fixed (byte* mask = s_firstOfEachCore) sched_setaffinity(0, (nuint)s_firstOfEachCore.Length, mask);
    }

    private static byte[]? FirstOfEachCore()
    {
        try
        {
            byte[] allowed = new byte[128];
            fixed (byte* p = allowed) if (sched_getaffinity(0, (nuint)allowed.Length, p) != 0) return null;
            byte[] mask = new byte[128];
            int count = 0;
            for (int cpu = 0; cpu < allowed.Length * 8; cpu++)
            {
                if ((allowed[cpu >> 3] >> (cpu & 7) & 1) == 0) continue;
                string path = $"/sys/devices/system/cpu/cpu{cpu}/topology/thread_siblings_list";
                if (!File.Exists(path)) return null;
                // "0,8" or "0-1": the lowest of the core's logical processors that this process may run on
                int first = int.MaxValue;
                foreach (string part in File.ReadAllText(path).Trim().Split(','))
                {
                    string[] bounds = part.Split('-');
                    int low = int.Parse(bounds[0], CultureInfo.InvariantCulture), high = bounds.Length > 1 ? int.Parse(bounds[1], CultureInfo.InvariantCulture) : low;
                    for (int sibling = low; sibling <= high && sibling < allowed.Length * 8; sibling++)
                        if ((allowed[sibling >> 3] >> (sibling & 7) & 1) != 0) { first = Math.Min(first, sibling); break; }
                }
                if (first != cpu) continue;
                mask[cpu >> 3] |= (byte)(1 << (cpu & 7));
                count++;
            }
            return count >= 2 ? mask : null;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// KVM's own counts (its binary statistics, KVM_GET_STATS_FD, from Linux 5.14): of this engine's virtual
    /// processors, summed, and of the VM, those that are not 0. What KVM does that the host does not see: the exits
    /// it takes itself, the faults of the machine's memory in its own paging (EPT, NPT: pf_taken, pf_fixed), the
    /// pages of the host's that it maps, by their size (pages_4k, pages_2m).
    /// </summary>
    public override string? PlatformCounts()
    {
        Dictionary<string, ulong> processors = [];
        foreach (Lane lane in _allLanes)
            if (Statistics(lane.Vcpu, cumulativeOnly: true) is { } of)
                foreach ((string name, ulong value) in of) processors[name] = processors.GetValueOrDefault(name) + value;
        Dictionary<string, ulong>? vm = _partition != 0 ? Statistics((int)_partition, cumulativeOnly: false) : null;
        if (processors.Count == 0 && vm is null) return null;
        static string List(Dictionary<string, ulong> counts)
            => string.Join(", ", counts.Where(c => c.Value != 0).Select(c => $"{c.Key} {c.Value:N0}"));
        return $"[host] cpu: KVM's own counts: of the virtual processors {List(processors)}; of the VM {(vm is null ? "none" : List(vm))}";
    }

    /// <summary>KVM's statistics of a VM or a virtual processor by name, those of one value each (not the histograms); null: none to read.</summary>
    private static Dictionary<string, ulong>? Statistics(int fd, bool cumulativeOnly)
    {
        int stats = ioctl(fd, KvmGetStatsFd, 0);
        if (stats < 0) return null;
        try
        {
            // struct kvm_stats_header: flags, name_size, num_desc, id_offset, desc_offset, data_offset
            uint* header = stackalloc uint[6];
            if (pread(stats, header, 24, 0) != 24) return null;
            int nameSize = (int)header[1], count = (int)header[2], descSize = 16 + nameSize;
            // struct kvm_stats_desc each: flags (its type in the low four bits: 0 cumulative, 1 instant, 2 peak, 3 and 4
            // histograms), exponent, size (how many values), offset (in the data), bucket_size, and its name
            byte[] descs = new byte[count * descSize];
            int dataBytes = 0;
            fixed (byte* d = descs)
            {
                if (pread(stats, d, (nuint)descs.Length, header[4]) != descs.Length) return null;
                for (int i = 0; i < count; i++)
                    dataBytes = Math.Max(dataBytes, (int)*(uint*)(d + i * descSize + 8) + 8 * *(ushort*)(d + i * descSize + 6));
            }
            byte[] data = new byte[dataBytes];
            Dictionary<string, ulong> counts = [];
            fixed (byte* d = descs)
            fixed (byte* v = data)
            {
                if (pread(stats, v, (nuint)dataBytes, header[5]) != dataBytes) return null;
                for (int i = 0; i < count; i++)
                {
                    byte* desc = d + i * descSize;
                    uint type = *(uint*)desc & 0xF;
                    if (*(ushort*)(desc + 6) != 1 || type > 2 || cumulativeOnly && type != 0) continue;
                    string name = Marshal.PtrToStringUTF8((nint)(desc + 16)) ?? "";
                    counts[name] = *(ulong*)(v + *(uint*)(desc + 8));
                }
            }
            return counts;
        }
        finally
        {
            close(stats);
        }
    }

    protected override string ReportPlatform()
    {
        int slots;
        lock (ShareLock) slots = Ranges.Count;
        return $"; {Interrupted:N0} runs cut short (signals), a processor run by another thread than the time before {ThreadChanges:N0} times (those runs: {Stopwatch.GetElapsedTime(0, ThreadChangeTicks).TotalMilliseconds:F0} ms)"
            + (PerThread && !Spinning ? $", {Lanes} virtual processors, one for each thread that ran the engine ({LaneTakeovers:N0} times one taken over by another thread)" : "")
            + $", {slots} memory slots in the machine";
    }

    private static void Check(int result, string what)
    {
        if (result < 0) throw new InvalidOperationException($"KVM: {what} failed (errno {Marshal.GetLastPInvokeError()})");
    }

    // ---- the system's calls ----

    private const int ORdWr = 2, OCloExec = 0x80000, FDupFdCloExec = 1030, ProtRead = 1, ProtWrite = 2, MapShared = 1;

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)] private static partial int open(string path, int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)] private static partial nint pread(int fd, void* buffer, nuint count, long offset);
    [LibraryImport("libc", SetLastError = true)] private static partial int fcntl(int fd, int command, int argument);
    [LibraryImport("libc", SetLastError = true)] private static partial int ioctl(int fd, nuint request, nint argument);
    [LibraryImport("libc", SetLastError = true)] private static partial nint mmap(nint address, nuint length, int protection, int flags, int fd, nint offset);
    [LibraryImport("libc")] private static partial int munmap(nint address, nuint length);
    [LibraryImport("libc", SetLastError = true)] private static partial int sched_setaffinity(int pid, nuint size, byte* mask);
    [LibraryImport("libc", SetLastError = true)] private static partial int sched_getaffinity(int pid, nuint size, byte* mask);
}
