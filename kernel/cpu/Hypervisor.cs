// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual machine of the host's hypervisor for the engine's generated code to run in
/// (<see cref="CpuEngineOptions.Hypervisor"/>): the Windows Hypervisor Platform on Windows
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
/// What is here is of x64 and the same on every platform: the processor's mode, the machine's page tables, and
/// the code of the machine's own and the mailbox by which calls and page faults go between the host and the machine
/// (Hypervisor.Mailbox.cs). The platform's calls are its processor's (<see cref="WhpProcessor"/>,
/// <see cref="KvmProcessor"/>: the partition or VM that the machine's CPUs share, the host's memory in it, a virtual
/// processor's registers and runs), which know nothing of x64; what a platform's machine adds of x64 is how its
/// processor's registers are set and how its exits are read (Hypervisor.Whp.cs, Hypervisor.Kvm.cs).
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
    // engine's own pages (mapped at their host addresses); two more count how long a guest page was not used
    private const ulong PteP = 1, PteW = 2, PteU = 4, PteA = 0x20, PteD = 0x40, PteOwn = 0x200, PteAge = 0xC00, PteAgeOne = 0x400, PteNx = 1UL << 63, PteAddress = 0x000F_FFFF_FFFF_F000;

    /// <summary>The exception of a page fault.</summary>
    public const int ExceptionPageFault = 14;

    /// <summary>Which platform: the Windows Hypervisor Platform on Windows, KVM on Linux.</summary>
    public static string PlatformName => OperatingSystem.IsWindows() ? "the Windows Hypervisor Platform" : "KVM";

    /// <summary>With exits, a virtual processor for each thread that runs an engine (KVM before Linux 6.13: <see cref="KvmHypervisor.PerThread"/>).</summary>
    public static bool ProcessorPerThread => OperatingSystem.IsLinux() && KvmHypervisor.PerThread;

    /// <summary>A setting of the machine's, of the environment: RULIDOT_CPU_WHP or RULIDOT_CPU_KVM and the suffix, as RULIDOT_CPU_KVM_AROUND.</summary>
    public static string? Setting(string suffix) => Environment.GetEnvironmentVariable((OperatingSystem.IsWindows() ? "RULIDOT_CPU_WHP" : "RULIDOT_CPU_KVM") + suffix);

    /// <summary>
    /// Whether this process can have such a machine: Windows or Linux on x64, with the platform there and usable
    /// (asked the first time this is: KVM's /dev/kvm is opened then, and stays so).
    /// </summary>
    public static bool IsAvailable => Unavailable is null;

    /// <summary>Why this process cannot have such a machine, for a host's log (null: it can; <see cref="IsAvailable"/>).</summary>
    public static string? Unavailable => s_unavailable.Value;

    private static readonly Lazy<string?> s_unavailable = new(() => RuntimeInformation.ProcessArchitecture != Architecture.X64
        ? $"this process is {RuntimeInformation.ProcessArchitecture}: it is for Windows on x64 with the Windows Hypervisor Platform, Linux on x64 with KVM, and macOS on Apple silicon"
        : OperatingSystem.IsWindows() ? WhpProcessor.Unavailable
        : OperatingSystem.IsLinux() ? KvmProcessor.Unavailable
        : $"{RuntimeInformation.OSDescription} has neither the Windows Hypervisor Platform nor KVM: it is for Windows on x64 with the Windows Hypervisor Platform, Linux on x64 with KVM, and macOS on Apple silicon");

    /// <summary>
    /// The platform's machine, with a virtual processor for this engine: the Windows Hypervisor Platform's
    /// (<see cref="WhpHypervisor"/>) or KVM's (<see cref="KvmHypervisor"/>).
    /// </summary>
    /// <param name="spin">
    /// The virtual processor never leaves the machine to say what generated code did, on a thread of its own
    /// (<see cref="Spinning"/>, the latency mode); otherwise every way out of generated code and every page fault is
    /// an exit, of microseconds each (the efficiency mode).
    /// </param>
    /// <param name="share">
    /// What the engines of the machine's other CPUs share of it (<see cref="NewShare"/>): the partition or VM, made by
    /// the first of them, in which this engine takes a virtual processor of its own; null: a machine of one CPU.
    /// </param>
    /// <param name="processors">The virtual processors of the machine, where this engine makes it: one for each CPU the machine may have.</param>
    public static Hypervisor Create(bool spin, object[]? share, int processors)
        => OperatingSystem.IsWindows() ? new WhpHypervisor(spin, share, processors) : new KvmHypervisor(spin, share, processors);

    /// <summary>
    /// What the engines of a machine's CPUs share of their virtual machine: the first CPU's makes it, the others are
    /// given it (KVM's on Linux; elsewhere WHP's, whose first item macOS's CPUs take for whether they run the guest's
    /// code unchanged: CpuEnginePeers.AllUnchanged).
    /// </summary>
    public static object[] NewShare() => OperatingSystem.IsLinux() ? KvmProcessor.NewShare() : WhpProcessor.NewShare();

    // The page tables: pages of a reservation that is the machine's from the start, committed as they are taken
    private byte* _tables;
    private ulong _tablesGpa;
    private const ulong TablesBytes = 1UL << 30;
    private ulong _tablesUsed, _tablesCommitted;
    private readonly Stack<ulong> _freeTables = new();
    protected ulong _root;

    // The address space whose pages are in the tables now, and those that are away, by their keys (SwitchGuest)
    private GuestSpace _guest = new();
    private readonly Dictionary<ulong, GuestSpace> _away = [];
    private long _spaceClock;
    // Which entries of a last level's table of guest pages are pages: 512 bits for each table, by its number
    private ulong[] _has = [];
    // Tables that address spaces that are away may keep between them (64 MiB)
    private const ulong AwayTables = 1 << 14;
    // After so many turns of an address space each of its pages is asked whether it was used in them. One that was not
    // goes the fourth time, but the first time where it was mapped only since it lies near another. (To look a page up
    // again costs nanoseconds each turn, a page fault microseconds.)
    private const int SweepTurns = 16;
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

    private bool _keepMemory;

    /// <summary>This engine's virtual processor: its number in the machine.</summary>
    public abstract uint Processor { get; }

    /// <summary>Runs of the virtual processor (or processors), and the time in them (Stopwatch's ticks).</summary>
    public abstract long Runs { get; }
    public abstract long Ticks { get; }

    /// <summary>How many of the machine's ranges of the host's memory this engine has looked up.</summary>
    protected abstract int Reservations { get; }

    public long IoExits, PageFaults, Mapped, Unmapped, Clears, Flushes;
    // Address spaces that came back with their pages, the pages looked up again then, those found changed, and those let go unused
    public long Returns, Rechecked, Changed, Unused;

    /// <inheritdoc cref="Create"/>
    protected Hypervisor(bool spin) => Spinning = spin;

    /// <summary>
    /// The machine's page tables, its own page and the virtual processor's registers, once the platform's machine
    /// has a virtual processor for this engine (<see cref="Create"/>); what is made goes again if anything fails.
    /// </summary>
    protected void Open()
    {
        try
        {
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

    // ---- what a platform does ----

    /// <summary>The virtual processor's registers, as the machine's own page (<see cref="MakeSystem"/>) and the page tables have them.</summary>
    protected abstract void StartProcessor();

    /// <summary>The engine's virtual processor goes (the platform's processor), and the machine with the last of its CPUs'.</summary>
    protected abstract void DisposeProcessor();

    /// <summary>The platform's part of the report (<see cref="Report"/>), from "; " on, or "".</summary>
    protected virtual string ReportPlatform() => "";

    /// <summary>What the platform counted of its own, as a line for a host's log (KVM's statistics); null: nothing.</summary>
    public virtual string? PlatformCounts() => null;

    // ---- guest-physical memory ----

    /// <summary>
    /// The guest-physical address of a byte of the host's: the range of the host's that holds it is the machine's
    /// whole the first time one of its bytes is asked for (the platform's processor's), committed or not; what is
    /// committed later is there as it is.
    /// </summary>
    public abstract ulong GpaOf(void* host);

    /// <summary>The range of the host's memory that holds a byte and is one range of the machine's too, and the guest-physical address of its start.</summary>
    protected abstract (nint Start, nint End, ulong Gpa) RangeOf(void* host);

    /// <summary>
    /// Memory of this engine's own (its code, its state, its stack), of so many bytes, made the machine's: taken out
    /// of the machine when the engine goes, while the machine's other CPUs go on in it (and the host may use the
    /// address for something else). Before any of it is mapped otherwise.
    /// </summary>
    public abstract void Private(void* host, nuint bytes);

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

    /// <summary>
    /// The pages of one of the guest's address spaces, in tables of their own as far as they can be. The tables hang
    /// in the machine's while the address space is the CPU's (<see cref="SwitchGuest"/>), and are kept aside
    /// while another is.
    /// </summary>
    private sealed class GuestSpace
    {
        public ulong Key = ulong.MaxValue;
        public long Used;
        public int Turns;
        /// <summary>Where a table of guest pages alone hangs in one that leads to the engine's pages too: that entry, its level, and what it holds.</summary>
        public readonly List<(nint Slot, int Level, ulong Entry)> Branches = [];
        /// <summary>The last level's tables, each with the page number (of the linear address) of its first entry and the entry that leads to it.</summary>
        public readonly List<(ulong Table, ulong First, nint Slot)> Leaves = [];
        /// <summary>Guest pages in a last level's table that holds the engine's pages too: these are not kept aside.</summary>
        public readonly List<ulong> Shared = [];
        /// <summary>The linear addresses at which each page of guest memory (by its guest-physical address) is mapped writable.</summary>
        public readonly Dictionary<ulong, List<ulong>> Writable = [];
    }

    /// <summary>
    /// The last level's entry of a linear address of the engine's; null where a table on the way is not there and
    /// make is false. The entries that lead to the engine's pages are marked as its pages are (<see cref="PteOwn"/>).
    /// </summary>
    private ulong* OwnLeaf(ulong linear, bool make)
    {
        ulong table = _root;
        for (int level = 3; level >= 1; level--)
        {
            ulong* slot = Table(table) + ((linear >> (12 + 9 * level)) & 511);
            if ((*slot & PteP) != 0 && (*slot & PteOwn) == 0)
            {
                if (!make) return null;
                // Guest pages alone are there so far: they go, and come back beside the engine's
                ClearGuest();
            }
            if ((*slot & PteP) == 0)
            {
                if (!make) return null;
                *slot = NewTable() | PteP | PteW | PteU | PteA | PteOwn;
            }
            table = *slot & PteAddress;
        }
        return Table(table) + ((linear >> 12) & 511);
    }

    /// <summary>
    /// The last level's entry of a linear address for a page of the guest's; null where a table on the way is not
    /// there and make is false. Shared: its table holds pages of the engine's too.
    /// </summary>
    private ulong* GuestLeaf(ulong linear, bool make, out bool shared)
    {
        ulong table = _root;
        shared = true;
        for (int level = 3; level >= 1; level--)
        {
            ulong* slot = Table(table) + ((linear >> (12 + 9 * level)) & 511);
            if ((*slot & PteP) == 0)
            {
                if (!make) return null;
                ulong entry = NewTable() | PteP | PteW | PteU | PteA;
                *slot = entry;
                if (shared) _guest.Branches.Add(((nint)slot, level, entry));
                if (level == 1)
                {
                    int bits = TableNumber(entry & PteAddress) * 8;
                    if (bits + 8 > _has.Length) Array.Resize(ref _has, Math.Max(bits + 8, _has.Length * 2));
                    _has.AsSpan(bits, 8).Clear();
                    _guest.Leaves.Add((entry & PteAddress, linear >> 21 << 9, (nint)slot));
                }
            }
            if ((*slot & PteOwn) == 0) shared = false;
            table = *slot & PteAddress;
        }
        return Table(table) + ((linear >> 12) & 511);
    }

    private int TableNumber(ulong table) => (int)((table - _tablesGpa) >> 12);

    /// <summary>The bit of <see cref="_has"/> for an entry of a last level's table of guest pages.</summary>
    private ref ulong Has(ulong* leaf, out ulong bit)
    {
        long entry = ((byte*)leaf - _tables) >> 3;
        bit = 1UL << (int)(entry & 63);
        return ref _has[entry >> 6];
    }

    /// <summary>A guest page's entry is another from now on: at which addresses its page may be written is kept with it.</summary>
    private void SetGuest(ulong* leaf, ulong linear, ulong now)
    {
        ulong was = *leaf;
        bool could = (was & (PteP | PteW)) == (PteP | PteW), can = (now & (PteP | PteW)) == (PteP | PteW);
        if (could != can || ((was ^ now) & PteAddress) != 0)
        {
            if (could && _guest.Writable.TryGetValue(was & PteAddress, out List<ulong>? at))
            {
                at.Remove(linear);
                if (at.Count == 0) _guest.Writable.Remove(was & PteAddress);
            }
            if (can)
            {
                if (!_guest.Writable.TryGetValue(now & PteAddress, out at)) _guest.Writable[now & PteAddress] = at = new(1);
                at.Add(linear);
            }
        }
        *leaf = now;
    }

    /// <summary>Host memory of the engine's, at its own addresses in the machine.</summary>
    public void MapOwn(void* start, nuint bytes, bool write, bool execute)
    {
        ulong first = (ulong)start & ~0xFFFUL, end = ((ulong)start + bytes + 0xFFF) & ~0xFFFUL;
        for (ulong page = first; page < end; page += 4096)
        {
            ulong* leaf = OwnLeaf(page, make: true);
            if ((*leaf & (PteP | PteOwn)) == PteP) { SetGuest(leaf, page, 0); FlushLater(); } // (a guest page was there)
            *leaf = GpaOf((void*)page) | PteP | PteU | PteA | PteD | PteOwn | (write ? PteW : 0) | (execute ? 0 : PteNx);
        }
    }

    /// <summary>Whether a page of the host's is mapped at its own address already.</summary>
    public bool IsOwnMapped(void* page)
    {
        ulong* leaf = OwnLeaf((ulong)page & ~0xFFFUL, make: false);
        return leaf != null && (*leaf & (PteP | PteOwn)) == (PteP | PteOwn);
    }

    /// <summary>
    /// A guest page (its page number) at its place, as the page of guest memory at host, writable or not: a
    /// writable mapping stays so when the page is mapped again for reads. False: the engine's own memory is there.
    /// </summary>
    /// <param name="ahead">Nothing has asked for the page: it goes soon if nothing does (<see cref="Recheck"/>).</param>
    public bool MapGuest(ulong vpage, byte* host, bool write, bool ahead = false)
    {
        ulong linear = GuestBase + (vpage << 12);
        ulong* leaf = GuestLeaf(linear, make: true, out bool shared);
        ulong was = *leaf;
        if ((was & PteOwn) != 0) return false;
        ulong gpa = GpaOf(host);
        bool same = (was & PteP) != 0 && (was & PteAddress) == gpa;
        if (same && ((was & PteW) != 0 || !write)) return true;
        if ((was & PteP) != 0 && !same) FlushLater(); // (another page there: the processor may know the old one)
        ulong entry = GuestEntry(gpa, write);
        SetGuest(leaf, linear, ahead ? entry & ~PteA | PteAge : entry);
        if (shared) _guest.Shared.Add(linear); else Has(leaf, out ulong bit) |= bit;
        Mapped++;
        return true;
    }

    private static ulong GuestEntry(ulong gpa, bool write) => gpa | PteP | PteU | PteA | PteD | PteNx | (write ? PteW : 0);

    /// <summary>Whether a guest page is mapped, for writes too if write.</summary>
    public bool IsGuestMapped(ulong vpage, bool write)
    {
        ulong* leaf = GuestLeaf(GuestBase + (vpage << 12), make: false, out _);
        return leaf != null && (*leaf & PteP) != 0 && (*leaf & PteOwn) == 0 && (!write || (*leaf & PteW) != 0);
    }

    /// <summary>A guest page is not mapped any more.</summary>
    public void UnmapGuest(ulong vpage)
    {
        ulong linear = GuestBase + (vpage << 12);
        ulong* leaf = GuestLeaf(linear, make: false, out bool shared);
        if (leaf == null || (*leaf & PteP) == 0 || (*leaf & PteOwn) != 0) return;
        SetGuest(leaf, linear, 0);
        if (!shared) Has(leaf, out ulong bit) &= ~bit;
        FlushLater();
        Unmapped++;
    }

    /// <summary>
    /// No page of the address space at hand is mapped any more: its tables go back to the pool. (The address spaces
    /// that are away keep theirs: nothing of them is used before it is looked up again, <see cref="Recheck"/>.)
    /// </summary>
    public void ClearGuest()
    {
        if (_guest.Branches.Count == 0 && _guest.Shared.Count == 0) return;
        ulong key = _guest.Key;
        TakeOut(_guest);
        Drop(_guest);
        _guest = new GuestSpace { Key = key };
        Clears++;
    }

    /// <summary>
    /// The guest's pages are those of another address space from now on, by its key. What is mapped for the one that
    /// leaves is kept, in its own tables. True: this one's was kept when it left, and is in the machine's tables
    /// again, as it was then: every page is to be looked up before the machine runs (<see cref="Recheck"/>).
    /// </summary>
    /// <param name="most">The address spaces to keep, this one among them; 0: none, each begins with nothing mapped.</param>
    public bool SwitchGuest(ulong key, int most)
    {
        if (most <= 0)
        {
            ClearGuest();
            _guest.Key = key;
            return false;
        }
        if (_guest.Key == key) return true;
        TakeOut(_guest);
        if (_guest.Leaves.Count != 0 && _guest.Key != ulong.MaxValue)
        {
            _guest.Used = ++_spaceClock;
            _away[_guest.Key] = _guest;
        }
        else Drop(_guest);
        if (_away.Remove(key, out GuestSpace? back) && !PutBack(back))
        {
            Drop(back);
            back = null;
        }
        _guest = back ?? new GuestSpace { Key = key };
        while (_away.Count != 0 && (_away.Count >= most || _tablesUsed / 4096 - (ulong)_freeTables.Count > OwnTables + AwayTables))
        {
            // (room: the one that was the CPU's longest ago goes)
            GuestSpace? oldest = null;
            foreach (GuestSpace space in _away.Values) if (oldest is null || space.Used < oldest.Used) oldest = space;
            _away.Remove(oldest!.Key);
            Drop(oldest);
        }
        if (back is not null) Returns++;
        return back is not null;
    }

    // (what the engine's own memory takes: its cache of code is a gigabyte)
    private const ulong OwnTables = 1024;

    /// <summary>The address space's tables hang in the machine's no more.</summary>
    private void TakeOut(GuestSpace space)
    {
        foreach (ulong linear in space.Shared)
        {
            ulong* leaf = GuestLeaf(linear, make: false, out _);
            if (leaf != null && (*leaf & (PteP | PteOwn)) == PteP) SetGuest(leaf, linear, 0);
        }
        space.Shared.Clear();
        foreach (var (slot, _, _) in space.Branches) *(ulong*)slot = 0;
        FlushLater();
    }

    /// <summary>They hang there again; false: the engine's own memory has come to one of the places since.</summary>
    private bool PutBack(GuestSpace space)
    {
        foreach (var (slot, _, _) in space.Branches) if (*(ulong*)slot != 0) return false;
        foreach (var (slot, _, entry) in space.Branches) *(ulong*)slot = entry;
        return true;
    }

    /// <summary>The tables of an address space that hang nowhere go back to the pool.</summary>
    private void Drop(GuestSpace space)
    {
        foreach (var (_, level, entry) in space.Branches) Free(entry & PteAddress, level - 1);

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

    /// <summary>
    /// Each page of the address space that has come back, as the guest's page tables have it now: the kernel does not
    /// tell a CPU what it changes in an address space that is not the CPU's. A page that is another one, or is not
    /// there, or may not be written any more, is so in the machine too. Every <see cref="SweepTurns"/> turns the
    /// pages that are not used are found, and let go in the end: the processor sets a bit of the entry when it uses it.
    /// </summary>
    public void Recheck(CpuEngine engine)
    {
        List<(ulong Table, ulong First, nint Slot)> leaves = _guest.Leaves;
        bool sweep = ++_guest.Turns % SweepTurns == 0;
        FlushLater();
        (nint Start, nint End, ulong Gpa) range = default;
        ulong* pages = stackalloc ulong[512];
        for (int n = leaves.Count - 1; n >= 0; n--)
        {
            var (table, first, slot) = leaves[n];
            ulong* entries = Table(table);
            Span<ulong> has = _has.AsSpan(TableNumber(table) * 8, 8);
            ulong any = 0;
            engine.Pages.ResolveTable(unchecked((first << 12) - GuestBase) >> 12, has, pages);
            for (int word = 0; word < 8; word++)
            {
                for (ulong left = has[word]; left != 0; left &= left - 1)
                {
                    int index = word << 6 | BitOperations.TrailingZeroCount(left);
                    ulong was = entries[index], now = 0;
                    byte* page = (byte*)(pages[index] & ~0xFFFUL);
                    Rechecked++;
                    if ((pages[index] & (ulong)PageRights.Read) != 0)
                    {
                        if ((nint)page < range.Start || (nint)page >= range.End) range = RangeOf(page);
                        // (a store into a page of code comes by the engine)
                        now = GuestEntry(range.Gpa + (ulong)((nint)page - range.Start), (pages[index] & (ulong)PageRights.Write) != 0 && !engine.IsCodeSource(page));
                    }
                    if (((was ^ now) & ~(PteA | PteAge)) != 0) Changed++;
                    else if (!sweep) continue;
                    else if ((was & PteA) != 0) now &= ~PteA;
                    else if ((was & PteAge) != PteAge) now = (was & ~PteA) + PteAgeOne;
                    else { now = 0; Unused++; }
                    SetGuest(entries + index, first + (ulong)index << 12, now);
                    if (now == 0) has[word] &= ~(left & (0 - left));
                }
                any |= has[word];
            }
            if (any != 0) continue;
            // (a table of none: it goes, and with it the branch that it may be)
            *(ulong*)slot = 0;
            _freeTables.Push(table);
            leaves[n] = leaves[^1];
            leaves.RemoveAt(leaves.Count - 1);
            int branch = _guest.Branches.FindIndex(b => b.Slot == slot);
            if (branch >= 0) _guest.Branches.RemoveAt(branch);
        }
    }

    /// <summary>A page of guest memory (its host address) is mapped writable nowhere from now on: code was made from it.</summary>
    public void WriteProtect(byte* host)
    {
        ulong gpa = GpaOf(host);
        if (!_guest.Writable.Remove(gpa, out List<ulong>? at)) return;
        foreach (ulong linear in at)
        {
            ulong* leaf = GuestLeaf(linear, make: false, out _);
            if (leaf == null || (*leaf & (PteP | PteW | PteOwn)) != (PteP | PteW) || (*leaf & PteAddress) != gpa) continue;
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
        + $"{Returns:N0} times an address space came back with its pages ({_away.Count:N0} are away): {Rechecked:N0} looked up again, {Changed:N0} found changed, {Unused:N0} let go unused; "
        + $"{_tablesUsed / 4096:N0} pages of page tables ({_freeTables.Count:N0} free), virtual processor {Processor} of the machine, {Reservations} ranges of the host's in use"
        + ReportPlatform();

    /// <summary>
    /// The engine's virtual processor goes, and its own memory out of the machine; the machine goes with the last
    /// of its CPUs' engines. Before the engine frees what it mapped.
    /// </summary>
    public void Dispose()
    {
        // (a machine's thread that would not stop may still use the page tables and the machine's own page: they stay)
        _keepMemory |= !StopSpinning();
        DisposeProcessor();
        if (!_keepMemory)
        {
            if (_tables != null) FreeHost(_tables, (nuint)TablesBytes);
            if (_system != null) FreeHost(_system, SystemBytes);
        }
        _tables = _system = null;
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
    private const long OwnFirst = 0x1000_0000_0000, OwnLast = 0x2000_0000_0000, LargePage = 2 << 20;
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
        long room = ((long)bytes + LargePage - 1) & ~(LargePage - 1);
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
    protected const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04, PageExecuteReadWrite = 0x40;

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
