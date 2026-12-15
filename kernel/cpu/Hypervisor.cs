// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual machine of the host's hypervisor for the engine's generated code to run in
/// (<see cref="CpuEngineOptions.Hypervisor"/>, a prototype): the Windows Hypervisor Platform on Windows
/// (<see cref="WhpHypervisor"/>), KVM on Linux (<see cref="KvmHypervisor"/>). One virtual processor in 64-bit mode
/// for each of the machine's CPUs, whose page tables the engine fills. The host's own memory is the machine's (each
/// range of the host's that the machine needs is mapped whole, at a guest-physical address of its own, and nothing
/// is copied); the engine's code, its state, a stack and the register files are at their host addresses
/// (identity), and a guest page at <see cref="GuestBase"/> plus its guest address, so that generated code reaches
/// the guest's memory by [R15 + address] with R15 = <see cref="GuestBase"/>, without a look into a TLB: the
/// processor's own paging does that, and a page that is not there yet is a page fault that comes back here.
/// </summary>
/// <remarks>
/// <para>
/// What is here is the same on every platform: the machine's page tables, the host's memory in guest-physical
/// space, and the mailbox by which calls and page faults go between the host and the machine (Hypervisor.Mailbox.cs).
/// What a platform adds is how a machine, a virtual processor and a range of memory are made, how a processor's
/// registers are set and how it is run.
/// </para>
/// <para>
/// The guest's addresses are of 48 bits. 4-level paging has 48 bits of canonical addresses, in two halves; the base
/// puts a guest address below 2^47 into the upper half and one above it into the lower half, where the host's own
/// are: the two meet only where the guest maps a page at 2^47 plus an address of the engine's, which is refused
/// (<see cref="MapGuest"/>). An aarch64 Linux has its user space above 2^47 (programs at 0xAAAA..., the stack
/// and what is mapped below it at 0xFFFF...), which lands at 0x2AAA... and 0x7FFF... of the lower half: where a
/// Linux host maps its own memory too. The engine's own memory is put far from those there
/// (<see cref="AllocateOwn"/>). 5-level paging would give room for both, but WHP does not offer it to a partition on
/// the machines at hand.
/// </para>
/// <para>
/// What this is not: a sandbox. Guest code reaches every page of the machine's linear space through the base: an
/// address of 2^47 plus one of the engine's pages is that page, without a fault. A guest that means harm can write
/// the engine's state there. Bounds on the guest's addresses (a check of the address's top bits, as the TLB has
/// it) would close that and cost two instructions an access.
/// </para>
/// </remarks>
internal abstract unsafe partial class Hypervisor : IDisposable
{
    /// <summary>Added to a guest address (in R15) for the linear address of the guest's byte in the machine.</summary>
    public const ulong GuestBase = 0xFFFF_8000_0000_0000;

    // Page table entries: the bits used, and one of the bits the processor leaves to software, which marks the
    // engine's own pages (mapped at their host addresses)
    private const ulong PteP = 1, PteW = 2, PteU = 4, PteA = 0x20, PteD = 0x40, PteOwn = 0x200, PteNx = 1UL << 63, PteAddress = 0x000F_FFFF_FFFF_F000;

    /// <summary>The exception of a page fault.</summary>
    public const int ExceptionPageFault = 14;

    /// <summary>Which platform: the Windows Hypervisor Platform on Windows, KVM on Linux.</summary>
    public static string PlatformName => OperatingSystem.IsWindows() ? "the Windows Hypervisor Platform" : "KVM";

    /// <summary>
    /// The environment variable that asks for generated code in a virtual machine: RULIDOT_CPU_WHP on Windows,
    /// RULIDOT_CPU_KVM elsewhere. "1": with exits, "spin": without.
    /// </summary>
    public static string Variable => OperatingSystem.IsWindows() ? "RULIDOT_CPU_WHP" : "RULIDOT_CPU_KVM";

    /// <summary>With exits, a virtual processor for each thread that runs an engine (KVM before Linux 6.13: <see cref="KvmHypervisor.PerThread"/>).</summary>
    public static bool ProcessorPerThread => OperatingSystem.IsLinux() && KvmHypervisor.PerThread;

    /// <summary>A setting of the machine's: the variable (<see cref="Variable"/>) with the suffix, as RULIDOT_CPU_KVM_AROUND.</summary>
    public static string? Setting(string suffix = "") => Environment.GetEnvironmentVariable(Variable + suffix);

    /// <summary>
    /// Whether this process can have such a machine: Windows or Linux on x64, with the platform there and usable
    /// (asked the first time this is: KVM's /dev/kvm is opened then, and stays so).
    /// </summary>
    public static bool IsAvailable => Unavailable is null;

    /// <summary>Why this process cannot have such a machine, for a host's log (null: it can; <see cref="IsAvailable"/>).</summary>
    public static string? Unavailable => s_unavailable.Value;

    private static readonly Lazy<string?> s_unavailable = new(() => RuntimeInformation.ProcessArchitecture != Architecture.X64
        ? $"this process is {RuntimeInformation.ProcessArchitecture}, and the machine's code is x64"
        : OperatingSystem.IsWindows() ? WhpHypervisor.Probe()
        : OperatingSystem.IsLinux() ? KvmHypervisor.Probe()
        : $"{RuntimeInformation.OSDescription} has neither the Windows Hypervisor Platform nor KVM");

    /// <summary>The platform's machine (<see cref="Hypervisor(bool, object[])"/>).</summary>
    public static Hypervisor Create(bool spin, object[]? share, int processors)
        => OperatingSystem.IsWindows() ? new WhpHypervisor(spin, share, processors) : new KvmHypervisor(spin, share, processors);

    // The machine (a partition, a VM), shared by the engines of its CPUs, and this engine's virtual processor in it
    protected nint _partition;
    protected uint _vp = uint.MaxValue;
    private bool _joined;

    // The page tables: pages of a reservation that is the machine's from the start, committed as they are taken
    private byte* _tables;
    private ulong _tablesGpa;
    private const ulong TablesBytes = 1UL << 30;
    private ulong _tablesUsed, _tablesCommitted;
    private readonly Stack<ulong> _freeTables = new();
    protected ulong _root;

    // Which of the 512 entries of the top table hold the engine's pages, and which the guest's
    private readonly bool[] _ownTop = new bool[512], _guestTop = new bool[512];
    // Guest pages mapped under an entry of the top table that holds the engine's pages too
    private readonly List<ulong> _sharedGuest = [];
    // The linear addresses at which each page of guest memory (by its host address) is mapped writable
    private readonly Dictionary<nint, List<ulong>> _writable = [];
    private bool _guestMapped;
    /// <summary>A mapping was changed or taken away: the processor may know the old one until its TLB is flushed.</summary>
    protected bool _flushPending;

    /// <summary>
    /// How many times a flush was asked for (<see cref="FlushLater"/>): where an engine has several virtual
    /// processors (KVM's, one for each thread that runs it), each flushes before it runs if it has not since the last.
    /// </summary>
    protected long _flushesAsked;

    /// <summary>The processor's TLB is to be flushed before it runs generated code again (<see cref="_flushPending"/>).</summary>
    protected void FlushLater()
    {
        _flushPending = true;
        _flushesAsked++;
    }

    // What the CPUs of one machine share of it (NewShare): of the runtime's own types, since each CPU's engine is of
    // a load of the kernel's assembly of its own (CpuEnginePeers.Machine). A lock; the partition; the host's
    // ranges that are the machine's memory, where in guest-physical space each is and the platform's number for it;
    // the next guest-physical address; which virtual processors are taken (one for each CPU, made with the
    // partition); how many engines have one; and what the platform keeps of the machine besides (KvmHypervisor).
    private readonly object[] _share;
    protected object ShareLock => _share[0];
    private StrongBox<nint> SharedPartition => (StrongBox<nint>)_share[1];
    protected List<(nint Start, nint End, ulong Gpa, int Slot)> Ranges => (List<(nint Start, nint End, ulong Gpa, int Slot)>)_share[2];
    private StrongBox<ulong> NextGpa => (StrongBox<ulong>)_share[3];
    private StrongBox<bool[]?> Processors => (StrongBox<bool[]?>)_share[4];
    private StrongBox<int> Engines => (StrongBox<int>)_share[5];
    /// <summary>The platform's own of the machine (KVM: its virtual processors' descriptors, the memory slots), made with it and reset with it.</summary>
    protected StrongBox<object?> PlatformShare => (StrongBox<object?>)_share[6];
    // The ranges this engine looked up (a copy, read without the lock), and those that are its own, which go out of
    // the machine with it while the others' engines go on
    private readonly List<(nint Start, nint End, ulong Gpa, int Slot)> _known = [];
    private readonly List<nint> _private = [];
    private bool _keepMemory;

    /// <summary>What the engines of a machine's CPUs share of their virtual machine: the first CPU's makes it, the others are given it.</summary>
    public static object[] NewShare() => [new object(), new StrongBox<nint>(), new List<(nint Start, nint End, ulong Gpa, int Slot)>(), new StrongBox<ulong>(FirstGpa),
        new StrongBox<bool[]?>(), new StrongBox<int>(), new StrongBox<object?>()];

    private const ulong FirstGpa = 1UL << 32;

    /// <summary>This engine's virtual processor: its index in the partition.</summary>
    public uint Processor => _vp;

    public long Runs, IoExits, PageFaults, Mapped, Unmapped, Clears, Flushes, Ticks;

    /// <param name="spin">
    /// The virtual processor never leaves the machine to say what generated code did, on a thread of its own
    /// (<see cref="Spinning"/>); otherwise every way out of generated code and every page fault is an exit, of
    /// microseconds each.
    /// </param>
    /// <param name="share">
    /// What the engines of the machine's other CPUs share of it (<see cref="NewShare"/>): the partition, made by the
    /// first of them, in which this engine takes a virtual processor of its own; null: a machine of one CPU.
    /// </param>
    protected Hypervisor(bool spin, object[]? share)
    {
        Spinning = spin;
        _share = share ?? NewShare();
    }

    /// <summary>
    /// The machine, made if this is the first of its CPUs' engines, a virtual processor in it, its page tables,
    /// its own page and its registers; what is made goes again if anything fails.
    /// </summary>
    /// <param name="processors">The partition's virtual processors, where this engine makes it: one for each CPU the machine may have.</param>
    protected void Open(int processors)
    {
        try
        {
            Join(Math.Max(processors, 1));
            _tables = AllocateHost(TablesBytes, commit: false, exec: false);
            if (_tables == null) throw new OutOfMemoryException("the page tables' reservation");
            // (the first memory mapped: where the process's memory is another partition's already, WHP fails here)
            Private(_tables, (nuint)TablesBytes);
            _tablesGpa = GpaOf(_tables);
            _root = NewTable();
            MakeSystem();
            StartProcessor();
            if (Spinning) StartThread();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The machine, made if this is the first of its CPUs' engines, and a virtual processor in it.</summary>
    private void Join(int processors)
    {
        lock (ShareLock)
        {
            if (SharedPartition.Value == 0)
            {
                SharedPartition.Value = CreateMachine(processors);
                Processors.Value = new bool[processors];
            }
            _partition = SharedPartition.Value;
            bool[] taken = Processors.Value!;
            int vp = Array.IndexOf(taken, false);
            if (vp < 0) throw new InvalidOperationException($"the machine's {taken.Length} virtual processors are all taken");
            CreateProcessor((uint)vp);
            taken[vp] = true;
            _vp = (uint)vp;
            Engines.Value++;
            _joined = true;
        }
    }

    // ---- what a platform does ----

    /// <summary>The machine (under the share's lock): its handle, or its descriptor.</summary>
    protected abstract nint CreateMachine(int processors);

    /// <summary>This engine's virtual processor in the machine (under the share's lock).</summary>
    protected abstract void CreateProcessor(uint index);

    /// <summary>The virtual processor's registers, as the machine's own page (<see cref="MakeSystem"/>) and the page tables have them.</summary>
    protected abstract void StartProcessor();

    /// <summary>
    /// The host's range that holds an address, to be mapped whole: a reservation (Windows); or, given its size
    /// (bytes), the memory of the engine's own at the address, else the mapping of the process's that holds it (Linux).
    /// </summary>
    protected abstract (nint Start, nint End) Reservation(nint address, nuint bytes);

    /// <summary>A range of the host's memory at a guest-physical address (under the share's lock): the platform's number for it.</summary>
    protected abstract int MapRange(nint start, ulong gpa, ulong size);

    /// <summary>A range of the host's memory out of the machine (under the share's lock), while its other CPUs go on in it.</summary>
    protected abstract void UnmapRange((nint Start, nint End, ulong Gpa, int Slot) range);

    /// <summary>This engine's virtual processor goes (under the share's lock): out of the machine, or kept for the next engine.</summary>
    protected abstract void LeaveProcessor();

    /// <summary>The machine goes with the last of its CPUs' engines (under the share's lock).</summary>
    protected abstract void DeleteMachine();

    /// <summary>What a platform frees of its own when the engine goes.</summary>
    protected virtual void DisposePlatform() { }

    /// <summary>The platform's part of the report (<see cref="Report"/>), from "; " on, or "".</summary>
    protected virtual string ReportPlatform() => "";

    /// <summary>What the platform counted of its own, as a line for a host's log (KVM's statistics); null: nothing.</summary>
    public virtual string? PlatformCounts() => null;

    // ---- guest-physical memory ----

    /// <summary>
    /// The guest-physical address of a byte of the host's: the range of the host's that holds it is mapped whole the
    /// first time one of its bytes is asked for (<see cref="Reservation"/>), committed or not; what is committed
    /// later is there as it is.
    /// </summary>
    public ulong GpaOf(void* host) => GpaOf(host, 0, out _);

    private ulong GpaOf(void* host, nuint bytes, out bool made)
    {
        made = false;
        nint p = (nint)host;
        foreach (var (start, end, gpa, _) in _known)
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
            (nint first, nint last) = Reservation(p, bytes);
            // What is mapped already stays as it is: the range is what lies between those around the address (a
            // mapping of the process's may have grown into its neighbour, or been one with it, since the neighbour
            // was mapped; a reservation of Windows' never is)
            foreach (var r in Ranges)
            {
                if (r.End <= p && r.End > first) first = r.End;
                if (r.Start > p && r.Start < last) last = r.Start;
            }
            ulong size = (ulong)(last - first);
            // A multiple of 2 MiB apart from the host's address, so that the host's large pages can be the machine's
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

    private const ulong LargePage = 2UL << 20;

    /// <summary>
    /// Memory of this engine's own (its code, its state, its stack), of so many bytes, made the machine's: taken out
    /// of the machine when the engine goes, while the machine's other CPUs go on in it (and the host may use the
    /// address for something else). Before any of it is mapped otherwise; where it lies in a range that is the
    /// machine's already (another's, or of the process's mapping), it stays as it is.
    /// </summary>
    public void Private(void* host, nuint bytes)
    {
        GpaOf(host, bytes, out bool made);
        if (made) _private.Add(_known[^1].Start);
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
                if (!CommitHost(_tables + _tablesCommitted, 64 << 10)) throw new OutOfMemoryException("the machine's page tables");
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
        if ((was & PteP) != 0 && !same) FlushLater(); // (another page there: the processor may know the old one)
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
        FlushLater();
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
        FlushLater();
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
            FlushLater();
        }
    }

    // ---- the virtual processor ----

    /// <summary>
    /// A call of generated code at function (the host's convention: four arguments), on the stack at rsp, which the
    /// machine makes when it runs next (<see cref="Await"/>).
    /// </summary>
    public abstract void Call(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3);

    /// <summary>
    /// Waits for the call to return (true, with what it returned) or for a page fault in it (false), which the host
    /// answers by <see cref="Resume"/> or <see cref="Redirect"/> before it waits again.
    /// </summary>
    /// <exception cref="HypervisorException">The machine stopped otherwise: an exit or an exception that is not a page fault.</exception>
    public abstract bool Await(out ulong rax, out Fault fault);

    /// <summary>The faulting instruction runs again (its page is mapped now).</summary>
    public abstract void Resume();

    /// <summary>The machine goes on at rip, not at the faulting instruction.</summary>
    public abstract void Redirect(ulong rip);

    /// <summary>
    /// A page fault in the machine, or (<see cref="ErrorGeneral"/> in the error code) a general protection fault of
    /// generated code: an access at a guest address of more than 48 bits, whose linear address is not canonical.
    /// </summary>
    public struct Fault
    {
        public ulong Address, Rip, Rflags;
        public uint ErrorCode;
    }

    /// <summary>In <see cref="Fault.ErrorCode"/>: a general protection fault, not a page fault (its address is not known).</summary>
    public const uint ErrorGeneral = 0x8000_0000;

    /// <summary>The exception of a general protection fault.</summary>
    public const int ExceptionGeneral = 13;

    /// <summary>What the machine did, for a log.</summary>
    public string Report() =>
        $"[host] cpu: {PlatformName}{(Spinning ? $" without exits: {Calls:N0} calls and {SpunFaults:N0} page faults by the mailbox, {Parks:N0} times the machine's thread slept, {HostSleeps:N0} times the host's ({Wakes:N0} woken by the machine);" : Mailbox ? $" with exits: {Calls:N0} calls and {SpunFaults:N0} page faults by the mailbox;" : ":")} {Runs:N0} runs of the virtual processor in {Stopwatch.GetElapsedTime(0, Ticks).TotalMilliseconds:F0} ms "
        + $"({Stopwatch.GetElapsedTime(0, Ticks).TotalNanoseconds / Math.Max(1, Runs):F0} ns each), {IoExits:N0} ways out of generated code, {PageFaults:N0} page faults; "
        + $"{Mapped:N0} guest pages mapped, {Unmapped:N0} unmapped, {Clears:N0} times all, {Flushes:N0} flushes of the processor's TLB; "
        + $"{_tablesUsed / 4096:N0} pages of page tables ({_freeTables.Count:N0} free), virtual processor {_vp} of the machine, {_known.Count} ranges of the host's in use"
        + ReportPlatform();

    /// <summary>
    /// The engine's virtual processor goes, and its own memory out of the machine; the machine goes with the last
    /// of its CPUs' engines. Before the engine frees what it mapped.
    /// </summary>
    public void Dispose()
    {
        // (a machine's thread that would not stop may still use the page tables and the machine's own page: they stay)
        _keepMemory |= !StopSpinning();
        if (_joined)
        {
            lock (ShareLock)
            {
                LeaveProcessor();
                Processors.Value![_vp] = false;
                if (--Engines.Value == 0)
                {
                    DeleteMachine();
                    SharedPartition.Value = 0;
                    Ranges.Clear();
                    NextGpa.Value = FirstGpa;
                    Processors.Value = null;
                    PlatformShare.Value = null;
                }
                else
                {
                    foreach (nint start in _private)
                    {
                        int i = Ranges.FindIndex(r => r.Start == start);
                        if (i < 0) continue;
                        UnmapRange(Ranges[i]);
                        Ranges.RemoveAt(i);
                    }
                }
            }
            _joined = false;
            _partition = 0;
        }
        if (!_keepMemory)
        {
            if (_tables != null) FreeHost(_tables, (nuint)TablesBytes);
            if (_system != null) FreeHost(_system, SystemBytes);
        }
        _tables = _system = null;
        DisposePlatform();
    }

    // ---- the host's memory ----

    /// <summary>
    /// Memory of the host's that reads as zero: reserved only, to be committed in parts (<see cref="CommitHost"/>;
    /// Windows; elsewhere it is there once it is touched), or committed. At near, where the address space is free
    /// there (Linux), else anywhere.
    /// </summary>
    protected static byte* AllocateHost(ulong bytes, bool commit, bool exec, nint near = 0)
    {
        if (OperatingSystem.IsWindows())
            return (byte*)VirtualAlloc(0, (nuint)bytes, MemReserve | (commit ? MemCommit : 0), exec ? PageExecuteReadWrite : PageReadWrite);
        int flags = MapPrivate | MapAnonymous | MapNoReserve | (near != 0 ? MapFixedNoReplace : 0);
        nint p = mmap(near, (nuint)bytes, ProtRead | ProtWrite | (exec ? ProtExec : 0), flags, -1, 0);
        if (p == -1) return null;
        // (a kernel without MAP_FIXED_NOREPLACE takes the address as a hint, and may put the memory elsewhere)
        if (near != 0 && p != near) { munmap(p, (nuint)bytes); return null; }
        return (byte*)p;
    }

    /// <summary>Reserved memory committed (Windows; elsewhere nothing is to be done).</summary>
    protected static bool CommitHost(byte* at, nuint bytes)
        => !OperatingSystem.IsWindows() || VirtualAlloc((nint)at, bytes, MemCommit, PageReadWrite) != 0;

    protected static void FreeHost(byte* at, nuint bytes)
    {
        if (OperatingSystem.IsWindows()) VirtualFree((nint)at, 0, MemRelease);
        else munmap((nint)at, bytes);
    }

    // Where the engine's own memory goes on Linux: from 16 TiB up, where an aarch64 Linux's user space, which has
    // its programs at 0xAAAA... and its mappings at 0xFFFF... down, has nothing to put at 2^47 above it
    // (0x9000_0000_0000 up), and where a Linux host maps nothing of its own (its programs are at 0x55..., its
    // mappings at 0x7F... down)
    private const long OwnFirst = 0x1000_0000_0000, OwnLast = 0x2000_0000_0000;
    private static long s_ownNext = OwnFirst;

    /// <summary>
    /// Memory of the engine's own that the machine maps at the host's address (<see cref="MapOwn"/>), committed, at a
    /// multiple of 2 MiB: on Linux where the guest's addresses do not come to (<see cref="OwnFirst"/>), so that the
    /// guest's pages and the engine's do not meet in the machine's linear space; null where there is no room there
    /// (and the caller puts it anywhere). It is freed as memory of the size asked for (munmap). Each load of the
    /// kernel's assembly has its own count, and finds the addresses that another took taken.
    /// </summary>
    public static byte* AllocateOwn(nuint bytes, bool exec)
    {
        if (OperatingSystem.IsWindows()) return null;
        long room = ((long)bytes + (long)LargePage - 1) & ~((long)LargePage - 1);
        for (int tries = 0; tries < 256; tries++)
        {
            long at = Interlocked.Add(ref s_ownNext, room) - room;
            if (at + room > OwnLast) return null;
            byte* p = AllocateHost(bytes, commit: true, exec, (nint)at);
            if (p != null) return p;
        }
        return null;
    }

    private const int ProtRead = 1, ProtWrite = 2, ProtExec = 4, MapPrivate = 2, MapAnonymous = 0x20, MapNoReserve = 0x4000, MapFixedNoReplace = 0x100000;
    protected const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, MemFree = 0x10000, PageReadWrite = 0x04, PageExecuteReadWrite = 0x40;

    [LibraryImport("libc", SetLastError = true)] private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);
    [LibraryImport("libc")] private static partial int munmap(nint addr, nuint length);
    [LibraryImport("kernel32", SetLastError = true)] protected static partial nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
    [LibraryImport("kernel32", SetLastError = true)] protected static partial int VirtualFree(nint address, nuint size, uint type);
}

/// <summary>The virtual machine stopped otherwise than generated code can: what it did, and where (the host's address in generated code), if known.</summary>
internal sealed class HypervisorException(string message, ulong rip = 0) : InvalidOperationException(message)
{
    public ulong Rip { get; } = rip;
}
