// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual machine of the Windows Hypervisor Platform for the engine's generated code to run in
/// (<see cref="CpuEngineOptions.Hypervisor"/>, a prototype): one virtual processor in 64-bit mode at CPL 3, whose
/// page tables are the engine's to fill. The host's own memory is the machine's (each reservation that the
/// machine needs is mapped whole, at a guest-physical address of its own, and nothing is copied); the engine's code,
/// its state, a stack and the register files are at their host addresses (identity), and a guest page at
/// <see cref="GuestBase"/> plus its guest address, so that generated code reaches the guest's memory by
/// [R15 + address] with R15 = <see cref="GuestBase"/>, without a look into a TLB: the processor's own paging does
/// that, and a page that is not there yet is a page fault that comes back here (<see cref="Run"/>).
/// </summary>
/// <remarks>
/// <para>
/// The guest's addresses are of 48 bits. 4-level paging has 48 bits of canonical addresses, in two halves; the base
/// puts a guest address below 2^47 into the upper half and one above it into the lower half, where the host's own
/// are: the two meet only where the guest maps a page at 2^47 plus an address of the engine's, which is refused
/// (<see cref="MapGuest"/>). 5-level paging would give room for both, but the platform does not offer it to a
/// partition on the machines at hand.
/// </para>
/// <para>
/// What this is not: a sandbox. Guest code reaches every page of the machine's linear space through the base: an
/// address of 2^47 plus one of the engine's pages is that page, without a fault. A guest that means harm can write
/// the engine's state there. Bounds on the guest's addresses (a check of the address's top bits, as the TLB has
/// it) would close that and cost two instructions an access.
/// </para>
/// </remarks>
internal sealed unsafe partial class Hypervisor : IDisposable
{
    /// <summary>Added to a guest address (in R15) for the linear address of the guest's byte in the machine.</summary>
    public const ulong GuestBase = 0xFFFF_8000_0000_0000;

    // Page table entries: the bits used, and one of the bits the processor leaves to software, which marks the
    // engine's own pages (mapped at their host addresses)
    private const ulong PteP = 1, PteW = 2, PteU = 4, PteA = 0x20, PteD = 0x40, PteOwn = 0x200, PteNx = 1UL << 63, PteAddress = 0x000F_FFFF_FFFF_F000;
    private const uint MapRead = 1, MapWrite = 2, MapExecute = 4;
    private const int PortExit = 0x10;

    // Exit reasons (WHV_RUN_VP_EXIT_REASON) and exceptions (WHV_EXCEPTION_TYPE)
    public const uint ExitIoPort = 2, ExitException = 0x1002, ExitCanceled = 0x2001;
    public const int ExceptionPageFault = 14;

    // The machine's partition, shared by the engines of its CPUs, and this engine's virtual processor in it
    private nint _partition;
    private uint _vp = uint.MaxValue;
    private bool _joined;
    private readonly byte* _exit;
    private readonly uint* _names;
    private readonly ulong* _values; // 16 bytes a register
    private int _count;

    // The page tables: pages of a reservation that is the machine's from the start, committed as they are taken
    private byte* _tables;
    private ulong _tablesGpa;
    private const ulong TablesBytes = 1UL << 30;
    private ulong _tablesUsed, _tablesCommitted;
    private readonly Stack<ulong> _freeTables = new();
    private ulong _root;

    // Which of the 512 entries of the top table hold the engine's pages, and which the guest's
    private readonly bool[] _ownTop = new bool[512], _guestTop = new bool[512];
    // Guest pages mapped under an entry of the top table that holds the engine's pages too
    private readonly List<ulong> _sharedGuest = [];
    // The linear addresses at which each page of guest memory (by its host address) is mapped writable
    private readonly Dictionary<nint, List<ulong>> _writable = [];
    private bool _guestMapped, _flushPending;

    // What the CPUs of one machine share of it (NewShare): of the runtime's own types, since each CPU's engine is of
    // a load of the kernel's assembly of its own (CpuEnginePeers.Machine). A lock; the partition; the host's
    // reservations that are the machine's memory and where in guest-physical space each is; the next guest-physical
    // address; which virtual processors are taken (one for each CPU, made with the partition); how many engines
    // have one.
    private readonly object[] _share;
    private object ShareLock => _share[0];
    private StrongBox<nint> SharedPartition => (StrongBox<nint>)_share[1];
    private List<(nint Start, nint End, ulong Gpa)> Ranges => (List<(nint Start, nint End, ulong Gpa)>)_share[2];
    private StrongBox<ulong> NextGpa => (StrongBox<ulong>)_share[3];
    private StrongBox<bool[]?> Processors => (StrongBox<bool[]?>)_share[4];
    private StrongBox<int> Engines => (StrongBox<int>)_share[5];
    // The reservations this engine looked up (a copy, read without the lock), and those that are its own, which go
    // out of the machine with it while the others' engines go on
    private readonly List<(nint Start, nint End, ulong Gpa)> _known = [];
    private readonly List<nint> _private = [];

    /// <summary>What the engines of a machine's CPUs share of their virtual machine: the first CPU's makes it, the others are given it.</summary>
    public static object[] NewShare() => [new object(), new StrongBox<nint>(), new List<(nint Start, nint End, ulong Gpa)>(), new StrongBox<ulong>(1UL << 32), new StrongBox<bool[]?>(), new StrongBox<int>()];

    /// <summary>This engine's virtual processor: its index in the partition.</summary>
    public uint Processor => _vp;

    public long Runs, IoExits, PageFaults, Mapped, Unmapped, Clears, Flushes, Ticks;

    /// <summary>Whether this process can have such a machine: Windows on x64 with the platform's feature on.</summary>
    public static bool IsAvailable { get; } = Probe();

    private static bool Probe()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return false;
        try
        {
            uint present = 0, written;
            return WHvGetCapability(0, &present, 4, &written) >= 0 && present != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <param name="spin">
    /// The virtual processor never leaves the machine to say what generated code did (<see cref="Spinning"/>);
    /// otherwise every way out of generated code and every page fault is an exit, of microseconds each.
    /// </param>
    /// <param name="share">
    /// What the engines of the machine's other CPUs share of it (<see cref="NewShare"/>): the partition, made by the
    /// first of them, in which this engine takes a virtual processor of its own; null: a machine of one CPU.
    /// </param>
    /// <param name="processors">The partition's virtual processors, where this engine makes it: one for each CPU the machine may have.</param>
    public Hypervisor(bool spin = false, object[]? share = null, int processors = 1)
    {
        if (!IsAvailable) throw new PlatformNotSupportedException("the Windows Hypervisor Platform is not available (Windows on x64, with the feature turned on)");
        Spinning = spin;
        _share = share ?? NewShare();
        _exit = (byte*)NativeMemory.AlignedAlloc(256, 64);
        _names = (uint*)NativeMemory.Alloc(64 * sizeof(uint));
        _values = (ulong*)NativeMemory.AlignedAlloc(64 * 16, 16);
        try
        {
            Join(spin, Math.Max(processors, 1));
            Start(spin);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The machine's partition, made if this is the first of its CPUs' engines, and a virtual processor in it.</summary>
    private void Join(bool spin, int processors)
    {
        lock (ShareLock)
        {
            if (SharedPartition.Value == 0)
            {
                nint partition;
                Check(WHvCreatePartition(&partition), "WHvCreatePartition");
                try
                {
                    uint count = (uint)processors;
                    Check(WHvSetPartitionProperty(partition, 0x1fff, &count, 4), "the processor count");
                    ulong exits = 1UL << 2; // exceptions come back as exits
                    Check(WHvSetPartitionProperty(partition, 0x1, &exits, 8), "the extended exits");
                    // #DE, #BP, #UD, #DF, #GP, #PF, #AC, #XM: none of them is the machine's to handle, and only #PF is
                    // expected (spinning: a page fault is the machine's own, its handler asks the host by the mailbox)
                    ulong exceptions = 1UL << 0 | 1UL << 3 | 1UL << 6 | 1UL << 8 | 1UL << 13 | (spin ? 0 : 1UL << 14) | 1UL << 17 | 1UL << 19;
                    Check(WHvSetPartitionProperty(partition, 0x2, &exceptions, 8), "the exception exits");
                    Check(WHvSetupPartition(partition), "WHvSetupPartition");
                }
                catch
                {
                    WHvDeletePartition(partition);
                    throw;
                }
                SharedPartition.Value = partition;
                Processors.Value = new bool[processors];
            }
            _partition = SharedPartition.Value;
            bool[] taken = Processors.Value!;
            int vp = Array.IndexOf(taken, false);
            if (vp < 0) throw new InvalidOperationException($"the machine's {taken.Length} virtual processors are all taken");
            Check(WHvCreateVirtualProcessor(_partition, (uint)vp, 0), "WHvCreateVirtualProcessor");
            taken[vp] = true;
            _vp = (uint)vp;
            Engines.Value++;
            _joined = true;
        }
    }

    private void Start(bool spin)
    {
        _tables = (byte*)VirtualAlloc(0, (nuint)TablesBytes, MemReserve, PageReadWrite);
        if (_tables == null) throw new OutOfMemoryException("the page tables' reservation");
        // (the first memory mapped: where the process's memory is another partition's already, this fails)
        _tablesGpa = GpaOf(_tables);
        Private(_tables);
        _root = NewTable();

        Set(0x1C, 0x8001_0033);                                         // CR0: PG, WP, NE, ET, MP, PE
        Set(0x1E, _root);                                               // CR3
        Set(0x1F, 1UL << 5 | 1UL << 9 | 1UL << 10 | 1UL << 18);         // CR4: PAE, OSFXSR, OSXMMEXCPT, OSXSAVE
        Set(0x2001, 1UL << 8 | 1UL << 10 | 1UL << 11);                  // EFER: LME, LMA, NXE
        Set(0x27, 7);                                                   // XCR0: x87, SSE, AVX
        Set(0x2004, 0x0007_0406_0007_0406);                             // PAT: write-back
        Set(0x19, 0, 0x67UL | 0x28UL << 32 | 0x8BUL << 48);             // TR: a busy TSS, never read
        if (!spin)
        {
            // 64-bit mode at CPL 3: whatever generated code does that it should not (a privileged instruction) is
            // an exception, which comes back. No interrupts, no descriptor tables: nothing is delivered in the machine.
            Segment(0x13, 0x1B, 0xA0FB);                                // CS: 64-bit code, DPL 3
            foreach (uint s in (ReadOnlySpan<uint>)[0x14, 0x15, 0x12, 0x16, 0x17]) Segment(s, 0x23, 0xC0F3); // SS, DS, ES, FS, GS
            Set(0x11, 0x3002);                                          // RFLAGS: IOPL 3 (OUT is the way back)
            Commit();
            return;
        }
        StartSpinning();
    }

    // ---- guest-physical memory ----

    /// <summary>
    /// The guest-physical address of a byte of the host's: its reservation (VirtualAlloc's) is mapped whole the first
    /// time one of its bytes is asked for, committed or not; what is committed later is there as it is.
    /// </summary>
    public ulong GpaOf(void* host)
    {
        nint p = (nint)host;
        foreach (var (start, end, gpa) in _known)
            if (p >= start && p < end) return gpa + (ulong)(p - start);
        lock (ShareLock)
        {
            // (another CPU's engine may have mapped it: the kernel's memory, which they all use)
            foreach (var range in Ranges)
            {
                if (p < range.Start || p >= range.End) continue;
                _known.Add(range);
                return range.Gpa + (ulong)(p - range.Start);
            }
            MemoryInformation info;
            if (VirtualQuery(p, &info, (nuint)sizeof(MemoryInformation)) == 0 || info.State == MemFree)
                throw new InvalidOperationException($"no reservation of the host's at {p:x} for the machine's memory");
            nint at = info.AllocationBase, reservation = info.AllocationBase;
            while (VirtualQuery(at, &info, (nuint)sizeof(MemoryInformation)) != 0 && info.AllocationBase == reservation && info.State != MemFree)
                at += (nint)info.RegionSize;
            ulong size = (ulong)(at - reservation), gpaStart = NextGpa.Value;
            Check(WHvMapGpaRange(_partition, reservation, gpaStart, size, MapRead | MapWrite | MapExecute), $"WHvMapGpaRange of {size:N0} bytes at {reservation:x}");
            NextGpa.Value = (gpaStart + size + (2UL << 20) - 1) & ~((2UL << 20) - 1);
            Ranges.Add((reservation, at, gpaStart));
            _known.Add((reservation, at, gpaStart));
            return gpaStart + (ulong)(p - reservation);
        }
    }

    /// <summary>
    /// A reservation of this engine's own (its code, its state, its stack): taken out of the machine when the engine
    /// goes, while the machine's other CPUs go on in it (and the host may use the address for something else).
    /// </summary>
    public void Private(void* host)
    {
        GpaOf(host);
        foreach (var (start, end, _) in _known)
            if ((nint)host >= start && (nint)host < end) { _private.Add(start); return; }
    }

    // ---- page tables ----

    private ulong NewTable()
    {
        ulong gpa;
        if (_freeTables.Count != 0) gpa = _freeTables.Pop();
        else
        {
            if (_tablesUsed + 4096 > TablesBytes) throw new OutOfMemoryException("the machine's page tables");
            if (_tablesUsed + 4096 > _tablesCommitted)
            {
                if (VirtualAlloc((nint)(_tables + _tablesCommitted), 64 << 10, MemCommit, PageReadWrite) == 0) throw new OutOfMemoryException("the machine's page tables");
                _tablesCommitted += 64 << 10;
            }
            gpa = _tablesGpa + _tablesUsed;
            _tablesUsed += 4096;
        }
        NativeMemory.Clear(Table(gpa), 4096);
        return gpa;
    }

    private ulong* Table(ulong gpa) => (ulong*)(_tables + (gpa - _tablesGpa));

    /// <summary>The last level's entry of a linear address; null where a table on the way is not there and make is false.</summary>
    private ulong* Leaf(ulong linear, bool make)
    {
        ulong table = _root;
        for (int level = 3; level >= 1; level--)
        {
            ulong* t = Table(table);
            int index = (int)((linear >> (12 + 9 * level)) & 511);
            ulong e = t[index];
            if ((e & PteP) == 0)
            {
                if (!make) return null;
                e = t[index] = NewTable() | PteP | PteW | PteU | PteA;
            }
            table = e & PteAddress;
        }
        return Table(table) + ((linear >> 12) & 511);
    }

    /// <summary>Host memory of the engine's, at its own addresses in the machine.</summary>
    public void MapOwn(void* start, nuint bytes, bool write, bool execute)
    {
        ulong first = (ulong)start & ~0xFFFUL, end = ((ulong)start + bytes + 0xFFF) & ~0xFFFUL;
        for (ulong page = first; page < end; page += 4096)
        {
            int top = (int)(page >> 39) & 511;
            if (_guestTop[top]) throw new InvalidOperationException($"the engine's memory at {page:x} lies where guest pages are mapped");
            _ownTop[top] = true;
            ulong* leaf = Leaf(page, make: true);
            *leaf = GpaOf((void*)page) | PteP | PteU | PteA | PteD | PteOwn | (write ? PteW : 0) | (execute ? 0 : PteNx);
        }
    }

    /// <summary>Whether a page of the host's is mapped at its own address already.</summary>
    public bool IsOwnMapped(void* page)
    {
        ulong* leaf = Leaf((ulong)page & ~0xFFFUL, make: false);
        return leaf != null && (*leaf & (PteP | PteOwn)) == (PteP | PteOwn);
    }

    /// <summary>
    /// A guest page (its page number) at its place, as the page of guest memory at host, writable or not: a
    /// writable mapping stays so when the page is mapped again for reads. False: the engine's own memory is there.
    /// </summary>
    public bool MapGuest(ulong vpage, byte* host, bool write)
    {
        ulong linear = GuestBase + (vpage << 12);
        int top = (int)(linear >> 39) & 511;
        bool shared = _ownTop[top];
        ulong* leaf = Leaf(linear, make: true);
        ulong was = *leaf;
        if ((was & PteOwn) != 0) return false;
        ulong gpa = GpaOf(host);
        bool same = (was & PteP) != 0 && (was & PteAddress) == gpa;
        if (same && ((was & PteW) != 0 || !write)) return true;
        if ((was & PteP) != 0 && !same) _flushPending = true; // (another page there: the processor may know the old one)
        if (write || (same && (was & PteW) != 0))
        {
            if (!_writable.TryGetValue((nint)host, out List<ulong>? at)) _writable[(nint)host] = at = [];
            at.Add(linear);
        }
        *leaf = gpa | PteP | PteU | PteA | PteD | PteNx | (write ? PteW : 0);
        if (shared) _sharedGuest.Add(linear); else _guestTop[top] = true;
        _guestMapped = true;
        Mapped++;
        return true;
    }

    /// <summary>Whether a guest page is mapped, for writes too if write.</summary>
    public bool IsGuestMapped(ulong vpage, bool write)
    {
        ulong* leaf = Leaf(GuestBase + (vpage << 12), make: false);
        return leaf != null && (*leaf & PteP) != 0 && (*leaf & PteOwn) == 0 && (!write || (*leaf & PteW) != 0);
    }

    /// <summary>A guest page is not mapped any more.</summary>
    public void UnmapGuest(ulong vpage)
    {
        ulong* leaf = Leaf(GuestBase + (vpage << 12), make: false);
        if (leaf == null || (*leaf & PteP) == 0 || (*leaf & PteOwn) != 0) return;
        *leaf = 0;
        _flushPending = true;
        Unmapped++;
    }

    /// <summary>No guest page is mapped any more: the tables that held only guest pages go back to the pool.</summary>
    public void ClearGuest()
    {
        if (!_guestMapped) return;
        ulong* root = Table(_root);
        for (int i = 0; i < 512; i++)
        {
            if (!_guestTop[i]) continue;
            Free(root[i] & PteAddress, 2);
            root[i] = 0;
            _guestTop[i] = false;
        }
        foreach (ulong linear in _sharedGuest)
        {
            ulong* leaf = Leaf(linear, make: false);
            if (leaf != null && (*leaf & PteOwn) == 0) *leaf = 0;
        }
        _sharedGuest.Clear();
        _writable.Clear();
        _guestMapped = false;
        _flushPending = true;
        Clears++;

        void Free(ulong table, int level)
        {
            if (level > 0)
            {
                ulong* t = Table(table);
                for (int i = 0; i < 512; i++) if ((t[i] & PteP) != 0) Free(t[i] & PteAddress, level - 1);
            }
            _freeTables.Push(table);
        }
    }

    /// <summary>A page of guest memory (its host address) is mapped writable nowhere from now on: code was made from it.</summary>
    public void WriteProtect(byte* host)
    {
        if (!_writable.Remove((nint)host, out List<ulong>? at)) return;
        ulong gpa = GpaOf(host);
        foreach (ulong linear in at)
        {
            ulong* leaf = Leaf(linear, make: false);
            if (leaf == null || (*leaf & (PteP | PteW)) != (PteP | PteW) || (*leaf & PteAddress) != gpa) continue;
            *leaf &= ~PteW;
            _flushPending = true;
        }
    }

    // ---- the virtual processor ----

    /// <summary>What a run of the virtual processor came back with.</summary>
    public struct Exit
    {
        public uint Reason;
        public ulong Rip, Rflags;
        /// <summary>An I/O port exit: RAX.</summary>
        public ulong Rax;
        /// <summary>An exception: which, its error code, and its parameter (CR2 of a page fault).</summary>
        public int Exception;
        public uint ErrorCode;
        public ulong Address;
    }

    private void Set(uint name, ulong low, ulong high = 0)
    {
        _names[_count] = name;
        _values[2 * _count] = low;
        _values[2 * _count + 1] = high;
        _count++;
    }

    private void Segment(uint name, ushort selector, ushort attributes) => Set(name, 0, 0xFFFF_FFFFUL | (ulong)selector << 32 | (ulong)attributes << 48);

    private void Commit()
    {
        // (spinning, the machine's thread commits registers of its own, and the TLB is flushed by the mailbox's word)
        if (_flushPending && !Spinning)
        {
            Set(0x1E, _root); // CR3 again: the processor forgets every translation (no global pages here)
            _flushPending = false;
            Flushes++;
        }
        if (_count == 0) return;
        Check(WHvSetVirtualProcessorRegisters(_partition, _vp, _names, (uint)_count, _values), "WHvSetVirtualProcessorRegisters");
        _count = 0;
    }

    /// <summary>
    /// The registers of a call into generated code: RIP at a trampoline (`call r11`, then the port's OUT), the
    /// stack, the four arguments of Windows' convention and the function in R11.
    /// </summary>
    public void Call(ulong trampoline, ulong rsp, ulong function, ulong a0, ulong a1, ulong a2, ulong a3)
    {
        Set(0x10, trampoline);
        Set(0x04, rsp);
        Set(0x0B, function);
        Set(0x01, a0);
        Set(0x02, a1);
        Set(0x08, a2);
        Set(0x09, a3);
    }

    /// <summary>The virtual processor goes on at another address when it runs next.</summary>
    public void Jump(ulong rip) => Set(0x10, rip);

    /// <summary>Runs the virtual processor until it exits.</summary>
    public Exit Run()
    {
        Commit();
        long t = Stopwatch.GetTimestamp();
        Check(WHvRunVirtualProcessor(_partition, _vp, _exit, 224), "WHvRunVirtualProcessor");
        Ticks += Stopwatch.GetTimestamp() - t;
        Runs++;
        var e = new Exit { Reason = *(uint*)_exit, Rip = *(ulong*)(_exit + 32), Rflags = *(ulong*)(_exit + 40) };
        if (e.Reason == ExitIoPort)
        {
            IoExits++;
            e.Rax = *(ulong*)(_exit + 80);
        }
        else if (e.Reason == ExitException)
        {
            e.Exception = _exit[72];
            e.ErrorCode = *(uint*)(_exit + 76);
            e.Address = *(ulong*)(_exit + 80);
            if (e.Exception == ExceptionPageFault) PageFaults++;
        }
        return e;
    }

    /// <summary>The trampoline's bytes: call r11; out 0x10, al; int3.</summary>
    public static ReadOnlySpan<byte> Trampoline => [0x41, 0xFF, 0xD3, 0xE6, PortExit, 0xCC];

    /// <summary>What the machine did, for a log.</summary>
    public string Report() =>
        $"[host] cpu: the Windows Hypervisor Platform{(Spinning ? $" without exits: {Calls:N0} calls and {SpunFaults:N0} page faults by the mailbox, {Parks:N0} times the machine's thread slept, {HostSleeps:N0} times the host's ({Wakes:N0} woken by the machine);" : ":")} {Runs:N0} runs of the virtual processor in {Stopwatch.GetElapsedTime(0, Ticks).TotalMilliseconds:F0} ms "
        + $"({Stopwatch.GetElapsedTime(0, Ticks).TotalNanoseconds / Math.Max(1, Runs):F0} ns each), {IoExits:N0} ways out of generated code, {PageFaults:N0} page faults; "
        + $"{Mapped:N0} guest pages mapped, {Unmapped:N0} unmapped, {Clears:N0} times all, {Flushes:N0} flushes of the processor's TLB; "
        + $"{_tablesUsed / 4096:N0} pages of page tables ({_freeTables.Count:N0} free), virtual processor {_vp} of the machine, {_known.Count} reservations of the host's in use";

    /// <summary>
    /// The engine's virtual processor goes, and its own memory out of the machine; the machine goes with the last
    /// of its CPUs' engines. Before the engine frees what it mapped.
    /// </summary>
    public void Dispose()
    {
        StopSpinning();
        if (_joined)
        {
            lock (ShareLock)
            {
                WHvDeleteVirtualProcessor(_partition, _vp);
                Processors.Value![_vp] = false;
                if (--Engines.Value == 0)
                {
                    WHvDeletePartition(_partition);
                    SharedPartition.Value = 0;
                    Ranges.Clear();
                    NextGpa.Value = 1UL << 32;
                    Processors.Value = null;
                }
                else
                {
                    foreach (nint start in _private)
                    {
                        int i = Ranges.FindIndex(r => r.Start == start);
                        if (i < 0) continue;
                        WHvUnmapGpaRange(_partition, Ranges[i].Gpa, (ulong)(Ranges[i].End - Ranges[i].Start));
                        Ranges.RemoveAt(i);
                    }
                }
            }
            _joined = false;
            _partition = 0;
        }
        if (_tables != null) VirtualFree((nint)_tables, 0, MemRelease);
        if (_system != null) VirtualFree((nint)_system, 0, MemRelease);
        _tables = _system = null;
        NativeMemory.AlignedFree(_exit);
        NativeMemory.Free(_names);
        NativeMemory.AlignedFree(_values);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"the Windows Hypervisor Platform: {what} failed (0x{hr:x8})");
    }

    // ---- the platform's API and the host's memory ----

    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, MemFree = 0x10000, PageReadWrite = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    private const string Platform = "WinHvPlatform.dll";
    [LibraryImport(Platform)] private static partial int WHvGetCapability(uint code, void* buffer, uint size, uint* written);
    [LibraryImport(Platform)] private static partial int WHvCreatePartition(nint* partition);
    [LibraryImport(Platform)] private static partial int WHvSetupPartition(nint partition);
    [LibraryImport(Platform)] private static partial int WHvDeletePartition(nint partition);
    [LibraryImport(Platform)] private static partial int WHvSetPartitionProperty(nint partition, uint code, void* buffer, uint size);
    [LibraryImport(Platform)] private static partial int WHvMapGpaRange(nint partition, nint source, ulong gpa, ulong size, uint flags);
    [LibraryImport(Platform)] private static partial int WHvUnmapGpaRange(nint partition, ulong gpa, ulong size);
    [LibraryImport(Platform)] private static partial int WHvCreateVirtualProcessor(nint partition, uint index, uint flags);
    [LibraryImport(Platform)] private static partial int WHvDeleteVirtualProcessor(nint partition, uint index);
    [LibraryImport(Platform)] private static partial int WHvRunVirtualProcessor(nint partition, uint index, void* exit, uint size);
    [LibraryImport(Platform)] private static partial int WHvCancelRunVirtualProcessor(nint partition, uint index, uint flags);
    [LibraryImport(Platform)] private static partial int WHvSetVirtualProcessorRegisters(nint partition, uint index, uint* names, uint count, void* values);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int VirtualFree(nint address, nuint size, uint type);
    [LibraryImport("kernel32")] private static partial nuint VirtualQuery(nint address, MemoryInformation* info, nuint length);
}
