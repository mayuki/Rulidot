// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual processor of KVM, in the VM that the CPUs of one machine share: KVM's calls, whatever runs on the
/// processor, as <see cref="WhpProcessor"/> has the Windows Hypervisor Platform's. The first CPU's makes the VM, and
/// each CPU takes a virtual processor of its own: a new one, or one that an earlier CPU's left (KVM takes none out
/// of a VM before the VM goes: <see cref="Reused"/>). A CPU may take more than its own (<see cref="KvmProcessor(object[], int, bool)"/>'s
/// extra). The host's memory is the VM's as it is asked for (<see cref="GpaOf"/>): a memory slot for each range of
/// the process's addresses, at a guest-physical address of its own, and what the process has there (committed,
/// given back to the system, mapped again) is what the machine sees, page by page, with nothing copied.
/// </summary>
/// <remarks>
/// <para>
/// What the CPUs of a machine share of the VM (<see cref="NewShare"/>) goes from one CPU's engine to the next as the
/// runtime's own types alone, since each CPU's engine is of a load of the kernel's assembly of its own
/// (CpuEnginePeers.Machine). A process may have as many VMs as it likes.
/// </para>
/// <para>
/// Nothing of the engine's is used here. A processor's registers are the caller's to set (their structs are the
/// instruction set's: <see cref="Ioctl"/>); but x86's KVM wants a processor's CPUID set before it runs, which is
/// the host's as KVM gives it (KVM_GET_SUPPORTED_CPUID), and that is set here.
/// </para>
/// </remarks>
internal sealed unsafe partial class KvmProcessor : IDisposable
{
    // ioctls (x86-64's numbers) and capabilities
    private const nuint KvmGetApiVersion = 0xAE00, KvmCreateVm = 0xAE01, KvmCheckExtension = 0xAE03, KvmGetVcpuMmapSize = 0xAE04,
        KvmGetSupportedCpuid = 0xC008AE05, KvmCreateVcpu = 0xAE41, KvmSetUserMemoryRegion = 0x4020AE46, KvmSetTssAddr = 0xAE47,
        KvmRun = 0xAE80, KvmSetCpuid2 = 0x4008AE90, KvmGetStatsFd = 0xAECE;
    private const int CapUserMemory = 3, CapNrMemslots = 10, CapXcrs = 56, CapImmediateExit = 136;

    /// <summary>A virtual processor's registers (x86-64): struct kvm_regs, kvm_sregs and kvm_xcrs, got and set by <see cref="Ioctl"/>.</summary>
    public const nuint GetRegs = 0x8090AE81, SetRegs = 0x4090AE82, GetSregs = 0x8138AE83, SetSregs = 0x4138AE84, SetXcrs = 0x4188AEA7;

    /// <summary>Exit reasons (KVM_EXIT_*), in struct kvm_run (<see cref="Exit"/>) at <see cref="RunExitReason"/>; what each says is at <see cref="RunData"/>.</summary>
    public const uint ExitIo = 2, ExitHlt = 5, ExitMmio = 6, ExitShutdown = 8, ExitFailEntry = 9, ExitIntr = 10, ExitInternalError = 17, ExitMemoryFault = 39;
    public const int RunExitReason = 8, RunData = 32;
    private const int RunImmediateExit = 1;

    /// <summary>What KVM_RUN fails with (<see cref="Run"/>): cut short by a signal, or to be run again; a memory of the host's that is not there.</summary>
    public const int Eintr = 4, Eagain = 11, Efault = 14;
    private const int Eperm = 1, Enoent = 2, Enxio = 6, E2big = 7, Eacces = 13, Enodev = 19;

    // /dev/kvm, and what is learned of it once
    private static int s_kvm = -1, s_runBytes, s_slots, s_physicalBits;
    private static byte[]? s_cpuid;   // KVM_GET_SUPPORTED_CPUID's answer: struct kvm_cpuid2 with its entries
    private static bool s_xcrs, s_immediateExit;

    // What the CPUs of one machine share: a lock; the VM (its descriptor; 0: none); the process's ranges that are the
    // VM's memory, where in guest-physical space each is and its slot; the next guest-physical address; which of the
    // CPUs' own virtual processors are taken; how many processors the VM has in use; the CPUs' own processors (each
    // one's descriptor, -1 where it is not made yet, and its struct kvm_run); the next memory slot, and the slots
    // given back; the processors beyond the CPUs' own that were given back, and the next one's number.
    private readonly object[] _share;
    private object ShareLock => _share[0];
    private StrongBox<int> SharedVm => (StrongBox<int>)_share[1];
    private List<(nint Start, nint End, ulong Gpa, int Slot)> Ranges => (List<(nint Start, nint End, ulong Gpa, int Slot)>)_share[2];
    private StrongBox<ulong> NextGpa => (StrongBox<ulong>)_share[3];
    private StrongBox<bool[]?> Taken => (StrongBox<bool[]?>)_share[4];
    private StrongBox<int> Members => (StrongBox<int>)_share[5];
    private StrongBox<(int Fd, nint Run)[]?> Cpus => (StrongBox<(int Fd, nint Run)[]?>)_share[6];
    private StrongBox<int> NextSlot => (StrongBox<int>)_share[7];
    private Stack<int> FreeSlots => (Stack<int>)_share[8];
    private Stack<(int Fd, nint Run, uint Id)> Spare => (Stack<(int Fd, nint Run, uint Id)>)_share[9];
    private StrongBox<int> NextExtra => (StrongBox<int>)_share[10];

    /// <summary>What the CPUs of a machine share of their VM: the first CPU's makes it, the others are given it.</summary>
    public static object[] NewShare() =>
    [
        new object(), new StrongBox<int>(), new List<(nint Start, nint End, ulong Gpa, int Slot)>(), new StrongBox<ulong>(FirstGpa),
        new StrongBox<bool[]?>(), new StrongBox<int>(), new StrongBox<(int Fd, nint Run)[]?>(), new StrongBox<int>(), new Stack<int>(),
        new Stack<(int Fd, nint Run, uint Id)>(), new StrongBox<int>(),
    ];

    /// <summary>Where the host's ranges go in guest-physical space, from the first on, each at the same offset within 2 MiB as its host address.</summary>
    private const ulong FirstGpa = 1UL << 32, LargePage = 2UL << 20;

    // The ranges this processor looked up (a copy, read without the lock), and those that are its CPU's own, which
    // leave the VM with it while the other CPUs go on
    private readonly List<(nint Start, nint End, ulong Gpa, int Slot)> _known = [];
    private readonly List<nint> _private = [];
    private readonly bool _extra;
    private bool _joined, _disposed;
    private int _ranOn;

    /// <summary>The VM's descriptor.</summary>
    public int Vm { get; private set; }

    /// <summary>This virtual processor's descriptor.</summary>
    public int Fd { get; private set; } = -1;

    /// <summary>Its struct kvm_run: how its last run ended (<see cref="RunExitReason"/>, <see cref="RunData"/>).</summary>
    public byte* Exit { get; private set; }

    /// <summary>Its number in the VM: the CPU's, or, beyond the CPUs', an extra one's.</summary>
    public uint Index { get; private set; } = uint.MaxValue;

    /// <summary>
    /// The processor was run before, by a CPU that has gone: what it was left at (an I/O exit's completion) is done by
    /// <see cref="Settle"/> before its registers are set.
    /// </summary>
    public bool Reused { get; private set; }

    /// <summary>
    /// Runs and the time in them (Stopwatch's ticks); runs by another thread than the one before, and the time in
    /// those (KVM notes which thread runs a processor, and before Linux 6.13 waits for a grace period of RCU when it changes).
    /// </summary>
    public long Runs, Ticks, ThreadChanges, ThreadChangeTicks;

    /// <summary>How many of the VM's ranges this processor has looked up.</summary>
    public int Reservations => _known.Count;

    /// <summary>How many memory slots the VM has.</summary>
    public int Slots
    {
        get
        {
            lock (ShareLock) return Ranges.Count;
        }
    }

    /// <summary>Whether a processor's XCR0 can be set (KVM_SET_XCRS).</summary>
    public static bool HasXcrs => s_xcrs;

    /// <summary>Whether this process can have a VM: Linux, with /dev/kvm there and usable.</summary>
    public static bool IsAvailable => Unavailable is null;

    /// <summary>Why this process cannot have a VM, for a host's log; null: it can (asked the first time this is: /dev/kvm is opened then, and stays so).</summary>
    public static string? Unavailable => s_unavailable.Value;

    private static readonly Lazy<string?> s_unavailable = new(Probe);

    /// <summary>
    /// Whether KVM_RUN by another thread than the last waits for a grace period of RCU (synchronize_rcu: milliseconds,
    /// and more in a virtual machine of a cloud's), as before Linux 6.13 (Sean Christopherson's "KVM: Protect vCPU's
    /// "last run PID" with rwlock, not RCU").
    /// </summary>
    public static bool ThreadChangeWaits { get; } = KernelBefore(6, 13);

    /// <param name="share">
    /// What the machine's other CPUs share of the VM (<see cref="NewShare"/>): made by the first of them, in which
    /// this one takes a virtual processor of its own; null: a machine of one CPU.
    /// </param>
    /// <param name="processors">The CPUs the machine may have, where this makes the VM: a virtual processor each, made as they are taken.</param>
    /// <param name="extra">
    /// A processor beyond the CPUs' own, for one of them to run as well: one that another gave back, or a new one.
    /// Where KVM makes no more, this fails (<see cref="InvalidOperationException"/>).
    /// </param>
    public KvmProcessor(object[]? share, int processors, bool extra = false)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"KVM is not available: {why}");
        _share = share ?? NewShare();
        _extra = extra;
        try
        {
            Join(Math.Max(processors, 1));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The machine's VM, made if this is the first of its CPUs, and a virtual processor in it.</summary>
    private void Join(int processors)
    {
        lock (ShareLock)
        {
            bool made = false;
            if (SharedVm.Value == 0)
            {
                SharedVm.Value = CreateVm();
                Taken.Value = new bool[processors];
                Cpus.Value = Enumerable.Repeat((-1, (nint)0), processors).ToArray();
                NextExtra.Value = processors;
                made = true;
            }
            Vm = SharedVm.Value;
            try
            {
                (int Fd, nint Run) taken;
                if (_extra)
                {
                    if (Spare.TryPop(out var spare))
                    {
                        taken = (spare.Fd, spare.Run);
                        Index = spare.Id;
                        Reused = true;
                    }
                    else
                    {
                        taken = MakeVcpu((uint)NextExtra.Value);
                        Index = (uint)NextExtra.Value++;
                    }
                }
                else
                {
                    bool[] cpus = Taken.Value!;
                    int index = Array.IndexOf(cpus, false);
                    if (index < 0) throw new InvalidOperationException($"the machine's {cpus.Length} virtual processors are all taken");
                    (int Fd, nint Run)[] own = Cpus.Value!;
                    if (own[index].Fd < 0) own[index] = MakeVcpu((uint)index);
                    else Reused = true;
                    taken = own[index];
                    cpus[index] = true;
                    Index = (uint)index;
                }
                Fd = taken.Fd;
                Exit = (byte*)taken.Run;
            }
            catch when (made)
            {
                // (the VM that this made, with nothing in it)
                close(Vm);
                Reset();
                Vm = 0;
                throw;
            }
            Members.Value++;
            _joined = true;
        }
    }

    private static int CreateVm()
    {
        // (KVM_CREATE_VM may be cut short by a signal, as the runtime's to suspend a thread: made again then, as QEMU does)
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
            // (a descriptor of 0 would read as no VM in the share)
            int moved = fcntl(vm, FDupFdCloExec, 1);
            close(vm);
            if (moved < 0) throw new InvalidOperationException("KVM: the VM's descriptor");
            vm = moved;
        }
        // (Intel's processors want three pages of guest-physical space for a TSS of real mode, which a VM here never
        // has; below 4 GiB, where none of its memory is)
        ioctl(vm, KvmSetTssAddr, unchecked((nint)0xFFFB_D000));
        return vm;
    }

    /// <summary>A virtual processor of the VM (under the share's lock), with its struct kvm_run and the host's CPUID (x86).</summary>
    private (int Fd, nint Run) MakeVcpu(uint id)
    {
        int fd = ioctl(Vm, KvmCreateVcpu, (nint)id);
        if (fd < 0) throw new InvalidOperationException($"KVM: KVM_CREATE_VCPU failed (errno {Marshal.GetLastPInvokeError()})");
        nint run = mmap(0, (nuint)s_runBytes, ProtRead | ProtWrite, MapShared, fd, 0);
        string? why = run == -1 ? $"the virtual processor's struct kvm_run (errno {Marshal.GetLastPInvokeError()})" : null;
        if (why is null && s_cpuid is not null)
            fixed (byte* cpuid = s_cpuid)
                if (ioctl(fd, KvmSetCpuid2, (nint)cpuid) < 0) why = $"KVM_SET_CPUID2 failed (errno {Marshal.GetLastPInvokeError()})";
        if (why is null) return (fd, run);
        if (run != -1) munmap(run, (nuint)s_runBytes);
        close(fd);
        throw new InvalidOperationException($"KVM: {why}");
    }

    // ---- guest-physical memory ----

    /// <summary>
    /// The guest-physical address of a byte of the host's: the mapping of the process's that holds it
    /// (/proc/self/maps) is the VM's whole the first time one of its bytes is asked for, at an address a multiple of
    /// 2 MiB apart from the host's, so that the host's large pages can be the machine's.
    /// </summary>
    public ulong GpaOf(void* host) => GpaOf(host, 0, out _);

    /// <summary>The range of the host's memory that holds a byte and is one range of the machine's too, and where that begins (<see cref="GpaOf"/>).</summary>
    public (nint Start, nint End, ulong Gpa) RangeOf(void* host)
    {
        GpaOf(host);
        foreach (var range in _known)
            if ((nint)host >= range.Start && (nint)host < range.End) return (range.Start, range.End, range.Gpa);
        throw new InvalidOperationException($"no range of the machine's memory at {(nint)host:x}");
    }

    private ulong GpaOf(void* host, nuint bytes, out bool made)
    {
        made = false;
        nint p = (nint)host;
        foreach (var (start, end, gpa, _) in _known)
            if (p >= start && p < end) return gpa + (ulong)(p - start);
        lock (ShareLock)
        {
            // (another CPU may have mapped it: the kernel's memory, which they all use)
            foreach (var range in Ranges)
            {
                if (p < range.Start || p >= range.End) continue;
                _known.Add(range);
                return range.Gpa + (ulong)(p - range.Start);
            }
            (nint first, nint last) = Reservation(p, bytes);
            // What is the VM's already stays as it is: the range is what lies between those around the address (a
            // mapping of the process's may have grown into its neighbour, or been one with it, since the neighbour
            // was mapped)
            foreach (var r in Ranges)
            {
                if (r.End <= p && r.End > first) first = r.End;
                if (r.Start > p && r.Start < last) last = r.Start;
            }
            ulong size = (ulong)(last - first);
            ulong gpaStart = ((NextGpa.Value + LargePage - 1) & ~(LargePage - 1)) + ((ulong)first & (LargePage - 1));
            int slot = MapRange(first, gpaStart, size);
            NextGpa.Value = (gpaStart + size + LargePage - 1) & ~(LargePage - 1);
            var mapped = (first, last, gpaStart, slot);
            Ranges.Add(mapped);
            _known.Add(mapped);
            made = true;
            return gpaStart + (ulong)(p - first);
        }
    }

    /// <summary>
    /// Memory of this CPU's own (its code, its state, its stack), of so many bytes, made the VM's: taken out of the VM
    /// when the processor goes, while the machine's other CPUs go on in it (and the host may use the address for
    /// something else). Before any of it is mapped otherwise; where it lies in a range that is the VM's already
    /// (another's, or of the process's mapping), it stays as it is.
    /// </summary>
    public void Private(void* host, nuint bytes)
    {
        GpaOf(host, bytes, out bool made);
        if (made) _private.Add(_known[^1].Start);
    }

    /// <summary>The host's range that holds an address: given its size, that memory; else the mapping of the process's that holds it.</summary>
    private static (nint Start, nint End) Reservation(nint address, nuint bytes)
    {
        if (bytes != 0) return (address & ~(nint)0xFFF, (address + (nint)bytes + 0xFFF) & ~(nint)0xFFF);
        // (a range of the process's addresses with the same protection and kind, which may have grown into its
        // neighbours: what of them is the VM's already, stays so)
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

    /// <summary>A memory slot of the VM (under the share's lock): so many bytes of the process's at a guest-physical address.</summary>
    private int MapRange(nint start, ulong gpa, ulong size)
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
        return ioctl(Vm, KvmSetUserMemoryRegion, (nint)region);
    }

    // ---- the processor ----

    /// <summary>An ioctl of this processor's (its registers, as the instruction set has them): what it returns, less than 0 where it failed.</summary>
    public int Ioctl(nuint request, void* argument) => ioctl(Fd, request, (nint)argument);

    /// <summary>A result of <see cref="Ioctl"/>: an exception where it failed.</summary>
    public static void Check(int result, string what)
    {
        if (result < 0) throw new InvalidOperationException($"KVM: {what} failed (errno {Marshal.GetLastPInvokeError()})");
    }

    /// <summary>
    /// A processor that was run before (<see cref="Reused"/>): the I/O it was left at is completed, by a run that
    /// returns at once (immediate_exit), before its registers are set.
    /// </summary>
    public void Settle()
    {
        if (!s_immediateExit) return;
        Exit[RunImmediateExit] = 1;
        ioctl(Fd, KvmRun, 0);
        Exit[RunImmediateExit] = 0;
        _ranOn = Environment.CurrentManagedThreadId;
    }

    /// <summary>
    /// Runs the processor until it exits: 0, with how in <see cref="Exit"/>; or what KVM_RUN failed with (errno:
    /// <see cref="Eintr"/> and <see cref="Eagain"/> where it was cut short, and the processor is to be run again).
    /// </summary>
    public int Run()
    {
        int thread = Environment.CurrentManagedThreadId;
        bool changed = thread != _ranOn && _ranOn != 0;
        _ranOn = thread;
        long t = Stopwatch.GetTimestamp();
        int result = ioctl(Fd, KvmRun, 0);
        int errno = result < 0 ? Marshal.GetLastPInvokeError() : 0;
        long spent = Stopwatch.GetTimestamp() - t;
        Ticks += spent;
        Runs++;
        if (changed)
        {
            ThreadChanges++;
            ThreadChangeTicks += spent;
        }
        return errno;
    }

    /// <summary>
    /// The processor goes back to the VM, for the next CPU (KVM takes none out of a VM before the VM goes), and its
    /// CPU's own memory out of the VM; the VM goes with the last of the machine's processors.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_joined) return;
        lock (ShareLock)
        {
            if (_extra) Spare.Push((Fd, (nint)Exit, Index));
            else Taken.Value![Index] = false;
            if (--Members.Value == 0)
            {
                foreach ((int fd, nint run) in Cpus.Value!)
                {
                    if (fd < 0) continue;
                    munmap(run, (nuint)s_runBytes);
                    close(fd);
                }
                foreach ((int fd, nint run, _) in Spare)
                {
                    munmap(run, (nuint)s_runBytes);
                    close(fd);
                }
                close(Vm);
                Reset();
            }
            else
            {
                foreach (nint start in _private)
                {
                    int i = Ranges.FindIndex(r => r.Start == start);
                    if (i < 0) continue;
                    if (SetSlot(Ranges[i].Slot, Ranges[i].Gpa, 0, 0) == 0) FreeSlots.Push(Ranges[i].Slot);
                    Ranges.RemoveAt(i);
                }
            }
        }
        _joined = false;
        Fd = -1;
        Exit = null;
        Vm = 0;
    }

    /// <summary>The share as it was before the VM was made (under its lock).</summary>
    private void Reset()
    {
        SharedVm.Value = 0;
        Ranges.Clear();
        NextGpa.Value = FirstGpa;
        Taken.Value = null;
        Cpus.Value = null;
        NextSlot.Value = 0;
        FreeSlots.Clear();
        Spare.Clear();
        NextExtra.Value = 0;
    }

    // ---- what KVM counts ----

    /// <summary>KVM's own counts of this processor (its binary statistics, KVM_GET_STATS_FD, from Linux 5.14): those that add up; null: none to read.</summary>
    public Dictionary<string, ulong>? Statistics() => Fd >= 0 ? Statistics(Fd, cumulativeOnly: true) : null;

    /// <summary>KVM's own counts of the VM, of every kind (those that add up, and gauges as the pages it maps by size); null: none to read.</summary>
    public Dictionary<string, ulong>? VmStatistics() => Vm != 0 ? Statistics(Vm, cumulativeOnly: false) : null;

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

    // ---- /dev/kvm ----

    /// <summary>Whether this process can have a VM: Linux with /dev/kvm there and usable. Null if so, else why not, for a host's log.</summary>
    private static string? Probe()
    {
        if (!OperatingSystem.IsLinux()) return "KVM is Linux's";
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
            byte[]? cpuid = null;
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && (cpuid = SupportedCpuid(fd)) is null) return Failed("KVM_GET_SUPPORTED_CPUID failed");
            s_kvm = fd;
            s_runBytes = run;
            s_cpuid = cpuid;
            s_xcrs = ioctl(fd, KvmCheckExtension, CapXcrs) > 0;
            s_immediateExit = ioctl(fd, KvmCheckExtension, CapImmediateExit) > 0;
            int slots = ioctl(fd, KvmCheckExtension, CapNrMemslots);
            s_slots = slots > 0 ? slots : 32;
            s_physicalBits = cpuid is not null ? PhysicalBits(cpuid) : 64;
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

    /// <summary>The guest-physical addresses a processor's page tables can name: CPUID 0x80000008's, as KVM gives it.</summary>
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

    /// <summary>Whether the running kernel's version is before major.minor (/proc/sys/kernel/osrelease, as "6.8.0-90-generic"); not known: false.</summary>
    private static bool KernelBefore(int major, int minor)
    {
        if (!OperatingSystem.IsLinux()) return false;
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

    // ---- the threads that run processors ----

    /// <summary>
    /// The first logical processor of each of the host's cores that this process may run on, as an affinity mask
    /// (cpu_set_t); null: not known, or fewer than two cores. A processor runs on the thread that runs it, and two of
    /// them on the two logical processors of one core compute slower each (Hypervisor.Mailbox.cs).
    /// </summary>
    public static byte[]? FirstOfEachCore()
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

    /// <summary>The calling thread keeps to the logical processors of a mask (<see cref="FirstOfEachCore"/>).</summary>
    public static void KeepThreadTo(byte[] mask)
    {
        fixed (byte* p = mask) sched_setaffinity(0, (nuint)mask.Length, p);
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
