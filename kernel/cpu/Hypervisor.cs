// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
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
    // engine's own pages (mapped at their host addresses)
    private const ulong PteP = 1, PteW = 2, PteU = 4, PteA = 0x20, PteD = 0x40, PteOwn = 0x200, PteNx = 1UL << 63, PteAddress = 0x000F_FFFF_FFFF_F000;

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

    // A root always keeps the engine's own mappings, even after eviction: a processor may still be in
    // the mailbox loop on that root when the host selects another. Only paths to guest pages are private.
    private sealed class GuestTables(ulong root)
    {
        public readonly ulong Root = root;
        public ulong Key = ulong.MaxValue;
        public long Used;
        public bool Dirty;
        // Including pages mapped ahead of a fault and pages displaced from the engine's software TLB.
        public readonly Dictionary<ulong, (nint Host, nint Leaf)> Pages = [];
        public readonly Dictionary<nint, List<ulong>> Writable = [];
    }

    private ulong _ownRoot;
    private readonly List<GuestTables> _roots = [];
    private GuestTables _current = null!;
    protected ulong _root => _current.Root;
    private long _turn, _reused, _retained;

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
            _ownRoot = NewTable();
            _current = NewRoot();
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
        // Cached roots must not exhaust the pool while a different space runs.
        if (_freeTables.Count == 0 && _tablesUsed == TablesBytes)
            foreach (GuestTables tables in _roots)
            {
                if (tables != _current) Clear(tables);
                if (_freeTables.Count != 0) break;
            }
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

    private GuestTables NewRoot()
    {
        var tables = new GuestTables(NewTable());
        NativeMemory.Copy(Table(_ownRoot), Table(tables.Root), 4096);
        _roots.Add(tables);
        return tables;
    }

    /// <summary>
    /// Change CR3 before the next call. The kernel need not announce changes to an inactive space, even
    /// reuse of the key: keep a leaf only if the guest still grants the same access to the same page.
    /// A check does not set the guest's accessed or dirty bit. WriteProtect reaches inactive roots too.
    /// </summary>
    public void SwitchSpace(ulong key, int spaces, IGuestPages pages)
    {
        GuestTables oldest = _current;
        foreach (GuestTables tables in _roots)
        {
            if (tables.Key == key && tables.Used != 0)
            {
                _current = tables;
                tables.Used = ++_turn;
                FlushLater();
                _reused++;
                foreach (var (vpage, mapping) in tables.Pages)
                {
                    bool write = (*(ulong*)mapping.Leaf & PteW) != 0;
                    if (pages.ResolveData(vpage, write) == (byte*)mapping.Host) _retained++;
                    else Remove(tables, vpage, mapping);
                }
                return;
            }
            if (tables.Used < oldest.Used) oldest = tables;
        }
        _current = oldest.Used == 0 || _roots.Count >= spaces ? oldest : NewRoot();
        Clear(_current);
        _current.Key = key;
        _current.Used = ++_turn;
        FlushLater();
    }

    /// <summary>
    /// The last level's entry. PteOwn above the leaves marks a subtree shared with the engine's own root.
    /// Copy only the tables on a new guest mapping's path where the two share part of the linear address.
    /// </summary>
    private ulong* Leaf(ulong linear, bool make, bool own = false)
    {
        ulong table = own ? _ownRoot : _root;
        for (int level = 3; level >= 1; level--)
        {
            ref ulong entry = ref Table(table)[(linear >> (12 + 9 * level)) & 511];
            if ((entry & PteP) == 0 || (make && !own && (entry & PteOwn) != 0))
            {
                if (!make) return null;
                ulong next = NewTable();
                if ((entry & PteOwn) != 0)
                {
                    NativeMemory.Copy(Table(entry & PteAddress), Table(next), 4096);
                    FlushLater(); // the processor may have cached the path through the shared table
                }
                entry = next | PteP | PteW | PteU | PteA | (own ? PteOwn : 0);
            }
            table = entry & PteAddress;
        }
        return Table(table) + ((linear >> 12) & 511);
    }

    /// <summary>
    /// Host memory at its own address, including register files first seen after a switch. Install the
    /// mapping in the common tree, then follow any private paths as far as they go before sharing it.
    /// </summary>
    public void MapOwn(void* start, nuint bytes, bool write, bool execute)
    {
        ulong first = (ulong)start & ~0xFFFUL, end = ((ulong)start + bytes + 0xFFF) & ~0xFFFUL;
        for (ulong page = first; page < end; page += 4096)
        {
            ulong* leaf = Leaf(page, make: true, own: true);
            *leaf = GpaOf((void*)page) | PteP | PteU | PteA | PteD | PteOwn | (write ? PteW : 0) | (execute ? 0 : PteNx);
            foreach (GuestTables tables in _roots)
            {
                ulong from = _ownRoot, to = tables.Root;
                for (int level = 3; level >= 0; level--)
                {
                    int i = (int)(page >> (12 + 9 * level)) & 511;
                    ref ulong entry = ref Table(to)[i];
                    if (entry == 0) { entry = Table(from)[i]; break; }
                    if ((entry & PteOwn) != 0)
                    {
                        if (level == 0) entry = *leaf;
                        break;
                    }
                    if (level == 0)
                    {
                        if (tables == _current) throw new InvalidOperationException($"the engine's memory at {page:x} lies where a guest page is mapped");
                        // A page of an inactive space may already have gone. Do not let its cached
                        // mapping prevent the current space from acquiring a register file.
                        ulong vpage = (page - GuestBase) >> 12;
                        Remove(tables, vpage, tables.Pages[vpage]);
                        entry = *leaf;
                        break;
                    }
                    to = entry & PteAddress;
                    from = Table(from)[i] & PteAddress;
                }
            }
        }
    }

    /// <summary>Whether a page of the host's is mapped at its own address already.</summary>
    public bool IsOwnMapped(void* page)
    {
        ulong* leaf = Leaf((ulong)page, make: false);
        return leaf != null && (*leaf & PteOwn) != 0;
    }

    /// <summary>A writable mapping stays so when mapped again for reads. False: the engine's memory is there.</summary>
    public bool MapGuest(ulong vpage, byte* host, bool write)
    {
        ulong* leaf = Leaf(GuestBase + (vpage << 12), make: true);
        ulong was = *leaf;
        if ((was & PteOwn) != 0) return false;
        ulong gpa = GpaOf(host);
        if ((was & PteP) != 0)
        {
            if ((was & PteAddress) != gpa) UnmapGuest(vpage);
            else if ((was & PteW) != 0 || !write) return true;
        }
        if (write)
        {
            if (!_current.Writable.TryGetValue((nint)host, out var at)) _current.Writable[(nint)host] = at = [];
            at.Add(vpage);
        }
        *leaf = gpa | PteP | PteU | PteA | PteD | PteNx | (write ? PteW : 0);
        _current.Dirty = true;
        _current.Pages[vpage] = ((nint)host, (nint)leaf);
        Mapped++;
        return true;
    }

    /// <summary>Whether a guest page is mapped, for writes too if write.</summary>
    public bool IsGuestMapped(ulong vpage, bool write)
    {
        ulong* leaf = Leaf(GuestBase + (vpage << 12), make: false);
        return leaf != null && (*leaf & (PteP | PteOwn)) == PteP && (!write || (*leaf & PteW) != 0);
    }

    /// <summary>A range flush removes the current mapping. Inactive roots are checked on return.</summary>
    public void UnmapGuest(ulong vpage)
    {
        if (!_current.Pages.TryGetValue(vpage, out var mapping)) return;
        Remove(_current, vpage, mapping);
        FlushLater();
    }

    private void Remove(GuestTables tables, ulong vpage, (nint Host, nint Leaf) mapping)
    {
        ulong* leaf = (ulong*)mapping.Leaf;
        if ((*leaf & PteW) != 0)
        {
            var at = tables.Writable[mapping.Host];
            at.Remove(vpage);
            if (at.Count == 0) tables.Writable.Remove(mapping.Host);
        }
        *leaf = 0;
        tables.Pages.Remove(vpage);
        Unmapped++;
    }

    /// <summary>A full flush may name any address space.</summary>
    public void ClearGuest()
    {
        if (_current.Dirty) FlushLater();
        foreach (GuestTables tables in _roots) Clear(tables);
    }

    private void Clear(GuestTables tables)
    {
        if (!tables.Dirty) return;
        Release(tables.Root, 3, Table(_ownRoot));
        tables.Dirty = false;
        tables.Pages.Clear();
        tables.Writable.Clear();
        Clears++;

        // A processor may still be fetching the loop through this root, even after eviction. Keep
        // every path to engine memory in place, including private copies on a mixed path. Subtrees
        // containing only guest mappings can go back to the pool without visiting their leaves.
        void Release(ulong table, int level, ulong* own)
        {
            if (level != 0 || own != null)
            {
                ulong* entries = Table(table);
                for (int i = 0; i < 512; i++)
                {
                    ulong entry = entries[i];
                    if (entry == 0 || (entry & PteOwn) != 0) continue;
                    ulong* shared = level > 0 && own != null && own[i] != 0 ? Table(own[i] & PteAddress) : null;
                    if (shared == null) entries[i] = 0;
                    if (level > 0) Release(entry & PteAddress, level - 1, shared);
                }
            }
            if (own == null) _freeTables.Push(table);
        }
    }

    /// <summary>No alias of this page may be writable once code has been made from it.</summary>
    public void WriteProtect(byte* host)
    {
        foreach (GuestTables tables in _roots)
        {
            if (!tables.Writable.Remove((nint)host, out var at)) continue;
            foreach (ulong vpage in at) *(ulong*)tables.Pages[vpage].Leaf &= ~PteW;
            if (tables == _current) FlushLater();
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
        + $"{_roots.Count} roots, {_reused:N0} returns retaining {_retained:N0} mappings; "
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
