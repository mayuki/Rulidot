// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;

namespace Rulidot.GuestCpu;

// The guest's code as it is, on the host's own processor (CpuEngineOptions.Hypervisor on macOS on Apple silicon, and on
// Windows on Arm, whose part is CpuEngine.UnchangedWindows.cs): the
// host's instruction set is the guest's, so in a virtual machine nothing is translated. The guest's code runs at EL0
// of a virtual processor (AppleProcessor), on the registers of struct kw_regs, and reaches its memory through page
// tables that are made here from the guest's as the guest comes to need them: the guest's are of another form (Sv48, as
// the kernel's architecture has them), which no processor of the host's reads.
//
// What ends a stretch of the guest's code is an exception. An SVC is the kernel's system call. An access to a page
// that the tables do not have is looked up in the guest's: the page is put into the tables and the access is made
// again, or it is the guest's fault, and the kernel's. Everything else is left to the engine's interpreter for one
// instruction, which knows what the kernel's contract has there: a word that is no instruction, a BRK, an access that
// must be aligned and is not, the registers that say what the CPU is, and the guest's counter. So does a budget of
// a few instructions (a debugger's single step is a budget of one), which only counting can keep to.
//
// What the processor has of the guest's code in its instruction cache is of the host's memory, and not of an address
// space, and the kernel writes code by its own mapping. A page that comes to be run is dropped from the cache first;
// the rest goes whenever the kernel flushes a mapping (it does after a write of its own into a page that is mapped, a
// debugger's) and whenever another address space is the CPU's: the one that comes back may have pages of the same
// memory at the same addresses and other code in them, with nothing said about it (a process that has the first
// table and the pages of one that has ended). The guest's own writes are the guest's to say, as on any processor, and
// its cache maintenance is the processor's.
//
// The budget is in instructions, and the processor counts none: a nanosecond of the guest's code is one, which is also
// what the guest's counter (CNTVCT_EL0) counts by its frequency.
public sealed unsafe partial class CpuEngine
{
    private AppleProcessor? _apple;

    /// <summary>Whether the guest's code runs unchanged in a virtual machine of the host's (and no blocks are made of it).</summary>
    internal bool RunsUnchanged => _apple is not null || _machine is not null;

    /// <summary>Whether a virtual machine of this host's hypervisor runs the guest's code unchanged, and not the engine's.</summary>
    internal static bool UnchangedHost => AppleHypervisor.IsHost || Arm64Machine.IsHost;

    /// <summary>The hypervisor that does, by its name.</summary>
    internal static string UnchangedPlatform => AppleHypervisor.IsHost ? "Hypervisor.framework" : "the Windows Hypervisor Platform";

    /// <summary>Why this process can have no virtual machine of the host's hypervisor for the guest's code or the engine's, or null.</summary>
    internal static string? WhyNoHypervisor()
        => AppleHypervisor.IsHost ? AppleHypervisor.WhyNot()
            : Arm64Machine.IsHost ? Arm64Machine.WhyNot()
            : HypervisorUnsupported;

    /// <summary>An address space's tables, made from the guest's.</summary>
    private sealed class Shadow
    {
        public ulong Key;
        public int Asid, Root;
        public readonly List<int> Tables = [], Leaves = []; // every table but the first; and of them, those of pages
        public long Used;
        public int Skip, Backoff; // (stretches) how many returns of the kernel's go to the machine straight; how many the next long stretch skips
    }

    private readonly Dictionary<ulong, Shadow> _shadows = [];
    private Shadow _shadow = null!;
    private long _shadowClock;
    private int _shadowsMost;
    private ulong _asidsFree;
    // By the number of a table of pages: which 2 MiB it is for, and which of its entries there are (a bit each)
    private ulong[] _leafRegion = null!;
    private ulong[] _leafHas = null!;
    private ulong _faultedAt = ulong.MaxValue;
    private PageRights _faultedFor;
    private int _sameAgain;
    private long _unchangedSystemCalls, _unchangedFaults, _unchangedAround, _unchangedAhead, _unchangedSingle, _unchangedRechecked, _unchangedGone, _unchangedCode, _unchangedDropped;

    // Fewer nanoseconds than this are counted as instructions, by the interpreter
    private const int LeastSlice = 256;
    private const int AroundPages = 16;

    // ESR_EL1: the exception's class, and what an abort says
    private const uint ClassSvc = 0x15, ClassInstructionAbort = 0x20, ClassDataAbort = 0x24;
    private const uint AbortWrite = 1 << 6, AbortCacheMaintenance = 1 << 8;

    /// <summary>The virtual processor, and what is kept of address spaces; where it cannot be had, why is kept, or thrown where it is required.</summary>
    private void StartUnchanged()
    {
        if (Opt.Peers is null) MakeUnchanged();
        else lock (Opt.Peers.Machine) MakeUnchanged(); // (one CPU after the other: whether all do is the first one's to find out)
    }

    private void MakeUnchanged()
    {
        // Every CPU of a machine has one or none has: a guest's write to code is the other engines' to see, which
        // keep what they made of it, and none sees those of a virtual machine's processor
        if (Opt.Peers is { } peers && !peers.AllUnchanged(out _vmRefused)) return;
        var memory = _pages.Memory;
        _stretchMost = StretchMost;
        bool stretches = _stretchMost > 0 && CanStretch(Opt);
        try
        {
            // (with several CPUs and stretches, the IC IVAU of the guest's code in the machine is to reach the other
            // engines, as one on the engine's code does)
            if (Arm64Machine.IsHost) MakeUnchangedWindows(trapsCacheMaintenance: stretches && Opt.Peers is not null);
            else _apple = new AppleProcessor((byte*)memory.Address, memory.Bytes, spins: !Opt.HypervisorEfficiency, trapsCacheMaintenance: stretches && Opt.Peers is not null);
        }
        catch (InvalidOperationException e) when (!Opt.HypervisorRequired && Opt.Peers?.NoneUnchanged(e.Message) != false)
        {
            _vmRefused = e.Message;
            return;
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException($"the guest's code cannot run in a virtual machine of the host's hypervisor, which {(Opt.HypervisorRequired ? "was required" : "another CPU of the machine does")}: {e.Message}", e);
        }
        Opt.Peers?.SomeUnchanged();
        _stretching = stretches;
        if (_machine is not null)
        {
            if (stretches) SwitchStretches(ulong.MaxValue);
            return;
        }
        // (the ASID 0 is the processor's, for no address space)
        _shadowsMost = Math.Clamp(Opt.Spaces, 1, (1 << AppleHypervisor.AsidBits) - 1);
        _asidsFree = (2UL << _shadowsMost) - 2;
        _leafRegion = new ulong[AppleProcessor.TableCount];
        _leafHas = new ulong[AppleProcessor.TableCount * 8];
        _shadow = NewShadow(ulong.MaxValue);
    }

    // ---- running ----

    // Stretches (docs/hypervisor-exits.md, B5): in the efficiency mode, from a return of the kernel's (a system call's,
    // a fault's) on, the guest's code runs on the engine's own machine code, up to RULIDOT_CPU_HVF_STRETCH instructions
    // on macOS and RULIDOT_CPU_WHP_STRETCH on Windows (16,384, and 65,536 on x64; 0: never); where it calls the kernel
    // again within them, the machine was not entered for it at all, and an exit is most of what a system call costs
    // otherwise. (On Windows on x64, where the machine runs the engine's code too: CpuEngine.HypervisorStretches.cs.) A
    // stretch that is longer goes on in the machine, and the next returns of its address space's go there straight, the
    // more of them the more such stretches come in a row. What the engine makes code of the machine may not write
    // (AppleProcessor.Watch.cs, Arm64Machine.Watch.cs): a store there all the same leaves the machine, and is to the
    // engine what a store of its own into its code is. Where that comes often (a guest's JIT that writes beside code
    // that the engine has made), stretches stop for a while.
    // (tests set it, for the engines they make next)
    internal static long StretchMost = long.TryParse(Environment.GetEnvironmentVariable(StretchKnob), out long most) ? most : StretchMostHere;
    // (x64: there a page that the machine's code comes to for the first time in an address space's turn is an exit, or
    // several, which a program that is soon over does not earn back: loops of starts of Debian's programs took 1,274 ms
    // with 65,536 for 1,625 with 16,384. With 262,144, a program that calls the kernel every 110,000 to 330,000
    // instructions is slower by a sixth to a third: docs/hypervisor-exits.md)
    private static long StretchMostHere => Arm64Machine.IsHost || !OperatingSystem.IsWindows() ? 16384 : 65536;
    /// <summary>The environment variable of the most instructions of a stretch, by the host.</summary>
    internal static string StretchKnob => OperatingSystem.IsWindows() ? "RULIDOT_CPU_WHP_STRETCH" : "RULIDOT_CPU_HVF_STRETCH";
    // On Windows, an optional limit on the size of an SMP machine that uses stretches.
    internal static int StretchCpusMost = OperatingSystem.IsWindows() && int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_STRETCH_CPUS"), out int cpus)
        ? cpus : int.MaxValue;
    internal static bool CanStretch(CpuEngineOptions options) =>
        options.HypervisorEfficiency && options.Backend == CpuBackend.Native && Supports(options.HostArchitecture)
        // (beside the engine's code in a machine, CpuEngine.HypervisorStretches.cs: on Windows, and where the engine runs everything itself)
        && (UnchangedHost || (OperatingSystem.IsWindows() && options.Complete))
        && (options.Peers is null || options.HypervisorProcessors <= StretchCpusMost);

    private const int StretchSkipMost = 64;
    // (stretches are counted by windows: where the machine wrote into the engine's code in more than one of eight of a
    // window's, a store costs more than a stretch saves, and the next returns go to the machine straight)
    private const int StretchWindow = 256, StretchPause = 4096;
    // (code that has no block yet ends the stretch, and the machine runs it, until stretches have come to it so often:
    // most of a program's start runs a few times, and a block costs some 0.4 µs an instruction to make, an exit 0.7 on
    // macOS. On Windows on Arm an exit is 25 µs, longer than most blocks take to make: none is left to the machine)
    private static readonly int StretchHot = Arm64Machine.IsHost ? 0 : 4;
    private readonly Block _cold = new();
    private long _stretchMost; // (StretchMost as it was when the engine was made)
    private bool _stretching, _cameBack;
    private int _windowStretches, _windowWritten, _paused;
    private long _stretches, _stretchesLong, _stretchesCold, _stretchesSkipped, _stretchInstructions, _writtenPages, _pauses;

    /// <summary>Whether stretches between the kernel's calls run on the engine's own code, outside the virtual machine.</summary>
    internal bool Stretching => _stretching || StretchesOnHost;

    /// <summary>Stretches run on the engine's code; of them, those that went on in the machine, for their length and at code not made yet; pages of code that the machine wrote into; pauses for that.</summary>
    internal (long Run, long Long, long Cold, long Written, long Pauses) StretchCounts => (_stretches, _stretchesLong, _stretchesCold, _writtenPages, _pauses);

    private CpuExit RunUnchanged(byte* regs, ref long budget)
    {
        if (!_stretching) return EnterMachine(regs, ref budget);
        if (_cameBack && Stretch(regs, ref budget, out CpuExit way))
        {
            _cameBack = way is CpuExit.Syscall or CpuExit.Fault;
            return way;
        }
        CpuExit exit = EnterMachine(regs, ref budget);
        _cameBack = exit is CpuExit.Syscall or CpuExit.Fault;
        return exit;
    }

    /// <summary>The guest's code in the virtual machine: Hypervisor.framework's, or the Windows Hypervisor Platform's (CpuEngine.UnchangedWindows.cs).</summary>
    private CpuExit EnterMachine(byte* regs, ref long budget) => _machine is not null ? RunInMachine(regs, ref budget) : RunMachine(regs, ref budget);

    /// <summary>A page of the guest's memory that the virtual machine may not write from now on (stretches).</summary>
    private void WatchInMachine(byte* page)
    {
        if (_machine is not null) _machine.Watch(page);
        else _apple!.Watch(page);
    }

    /// <summary>How often the guest's code was run in the virtual machine.</summary>
    internal long MachineEntries => _machine is not null ? _machine.Entries : _vm is not null ? _vm.Runs : _apple!.Entries;

    /// <summary>Pages of the guest's memory that the virtual machine was not to write and wrote all the same.</summary>
    internal long MachineWatchHits => _machine is not null ? _machine.WatchHits : _apple!.WatchHits;

    /// <summary>A stretch on the engine's code; false: it was not run, or not to its end, and the machine goes on.</summary>
    private bool Stretch(byte* regs, ref long budget, out CpuExit exit, long always = 0)
    {
        exit = CpuExit.Stop;
        if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
        if (_paused > 0)
        {
            // (the machine's stores of the pause are not the next window's)
            if (--_paused == 0) _windowWritten = 0;
            _stretchesSkipped++;
            return false;
        }
        Shadow s = _shadow;
        if (s.Skip > 0 && always == 0)
        {
            s.Skip--;
            _stretchesSkipped++;
            return false;
        }
        if (budget <= 0 || **(uint**)(_state + SIrq) != 0) return false;
        long most = Math.Min(budget, always != 0 ? always : _stretchMost), left = most, run = _runBudget;
        // (the guest's counter counts from the run's start, which had as many more as the run has more than the stretch)
        _runBudget -= budget - most;
        exit = RunBlocks(regs, ref left);
        _runBudget = run;
        budget -= most - left;
        _stretches++;
        _stretchInstructions += most - left;
        if (++_windowStretches == StretchWindow)
        {
            if (_windowWritten * 8 > StretchWindow)
            {
                _paused = StretchPause;
                _pauses++;
            }
            _windowStretches = _windowWritten = 0;
        }
        // (code that is not made yet: the machine runs it)
        if (exit == CpuExit.NoBlock)
        {
            _stretchesCold++;
            return false;
        }
        if (exit == CpuExit.Stop && left <= 0 && budget > 0)
        {
            _stretchesLong++;
            if (always != 0) return false; // (which says nothing of what comes after the kernel's returns)
            s.Backoff = Math.Min(s.Backoff * 2 + 1, StretchSkipMost);
            s.Skip = s.Backoff;
            return false;
        }
        if (exit is CpuExit.Syscall or CpuExit.Fault) s.Backoff >>= 1;
        return true;
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<nint> _written = new();
    private Action<nint>? _writtenTold;

    /// <summary><see cref="Written"/>, as the virtual processors tell it.</summary>
    private Action<nint> WrittenTold => _writtenTold ??= Written;

    /// <summary>
    /// From any thread: the machine has written into a page of its stage 2 (of 16 KiB on macOS, 4 KiB on Windows) that
    /// the engine had made code of. As of a store of its own, its pages in it are compared with their code before that runs again.
    /// </summary>
    internal void Written(nint page)
    {
        // (as many as announcements at most: a CPU that runs no guest code for long is told "every page" once its list is long)
        if (Interlocked.Increment(ref _writtenCount) <= AnnouncedMost) _written.Enqueue(page);
        else
        {
            Interlocked.Decrement(ref _writtenCount);
            Volatile.Write(ref _writtenAll, true);
        }
        Volatile.Write(ref *(int*)(_state + SPoll), 1);
    }

    private int _writtenCount;
    private bool _writtenAll;

    /// <summary>Whether a stretch is to leave code that has no block for the machine, as it has not come to it so often yet: it is counted.</summary>
    private static bool Cold(PageCode page, ulong pc)
    {
        if (StretchHot == 0) return false;
        byte[] arrivals = page.Arrivals ??= new byte[1024];
        ref byte n = ref arrivals[(int)(pc >> 2) & 0x3FF];
        if (n >= StretchHot) return false;
        n++;
        return true;
    }

    private void TakeWritten()
    {
        bool all = Interlocked.Exchange(ref _writtenAll, false);
        while (_written.TryDequeue(out nint written))
        {
            Interlocked.Decrement(ref _writtenCount);
            _windowWritten++;
            for (nint page = written, end = written + (_machine is not null ? Arm64Machine.WatchPageBytes : (nint)AppleHypervisor.PageSize); page < end; page += 4096)
                if (_bySource.ContainsKey(page)) { Unprotect((byte*)page); _writtenPages++; }
        }
        if (!all) return;
        _windowWritten += StretchWindow;
        foreach (nint page in _bySource.Keys.ToArray()) { Unprotect((byte*)page); _writtenPages++; }
    }

    private CpuExit RunMachine(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        AppleProcessor apple = _apple!;
        if (_faultedAt != ulong.MaxValue)
        {
            // The guest's fault that the kernel has answered since: the page is there now, and the access comes again
            if (FillUnchanged(_faultedAt, _faultedFor) == Filled.Yes) _unchangedAhead++;
            _faultedAt = ulong.MaxValue;
        }
        uint* interrupt = Opt.PollInterrupts ? *(uint**)(_state + SIrq) : null;
        while (true)
        {
            if (budget <= 0 || **(uint**)(_state + SIrq) != 0) return CpuExit.Stop;
            if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
            if (budget < LeastSlice || Opt.NoChain)
            {
                if (!Step(x, ref budget, budget, out CpuExit way)) return way;
                if (Opt.NoChain) return CpuExit.Block;
                continue;
            }
            *(uint*)(regs + 264) = NzcvFromFlags(Flags);
            apple.Run(regs, apple.SpaceOf(_shadow.Root, _shadow.Asid), (ulong)(budget / AppleHypervisor.NanosecondsPerTick) + 1, interrupt);
            Flags = FlagsFromNzcv(*(uint*)(regs + 264));
            _nativeExits++;
            budget -= Math.Clamp((long)(apple.Ran * AppleHypervisor.NanosecondsPerTick), 1, budget);
            if (apple.Kind == AppleProcessor.KindInterrupt) continue;

            uint syndrome = apple.Syndrome, kind = syndrome >> 26;
            if (kind == ClassSvc)
            {
                _unchangedSystemCalls++;
                return CpuExit.Syscall;
            }
            // (an abort by a translation, the access flag, or a permission: at the tables' levels 0 to 3; and an
            // address that is not one, level 0 of an address size)
            uint status = syndrome & 0x3F;
            if (kind is ClassInstructionAbort or ClassDataAbort && status < 0x10)
            {
                _unchangedFaults++;
                // FAR_EL1 may retain the tag. Shadow tables and Linux both use the untagged address.
                ulong address = kind == ClassDataAbort ? DataAddress(apple.Address) : apple.Address;
                // (cache maintenance is said to write, and asks for a page that may be read)
                PageRights need = kind == ClassInstructionAbort ? PageRights.Execute
                    : (syndrome & (AbortWrite | AbortCacheMaintenance)) == AbortWrite ? PageRights.Write : PageRights.Read;
                Filled filled = FillUnchanged(address, need);
                if (filled == Filled.No)
                {
                    FaultAddress = address;
                    FaultWrite = need == PageRights.Write;
                    FaultExec = need == PageRights.Execute;
                    _faults++;
                    _faultedAt = address;
                    _faultedFor = need;
                    return CpuExit.Fault;
                }
                if (filled == Filled.Yes) { _sameAgain = 0; continue; }
                // The entry is there already. The processor may not have seen it yet: once more; but not for ever
                if (++_sameAgain < 3) continue;
                _sameAgain = 0;
            }
            _unchangedSingle++;
            if (!Step(x, ref budget, 1, out CpuExit why)) return why;
        }
    }

    // ---- the tables ----

    private enum Filled { No, Yes, Same }

    private static bool IsCode(ulong entry) => entry != 0 && (entry & AppleProcessor.EntryUserNever) == 0;

    /// <summary>The entry of a page: what the guest's own tables let it do, but for running it, which is said only once it is asked for.</summary>
    private ulong EntryFor(byte* page, PageRights rights, bool code)
    {
        ulong entry = code ? 0 : AppleProcessor.EntryUserNever;
        // (a page that may be run and not read: the processor has that too)
        if ((rights & PageRights.Read) != 0) entry |= AppleProcessor.EntryUser;
        else if (!code) return 0;
        if ((rights & PageRights.Write) == 0) entry |= AppleProcessor.EntryReadOnly;
        return _apple!.EntryOf(page, entry);
    }

    /// <summary>
    /// The page at an address, as the guest's tables have it now, into the tables of the address space that is the
    /// CPU's. No: the guest's do not let it be accessed so.
    /// </summary>
    private Filled FillUnchanged(ulong address, PageRights need)
    {
        ulong vpage = address >> 12;
        if (vpage >> 36 != 0) return Filled.No;
        byte* page = _pages.Resolve(vpage, out PageRights rights);
        if (page == null || (rights & need) == 0) return Filled.No;
        AppleProcessor apple = _apple!;
        // (room for the tables that this may need; without it everything goes, which is said to be a few GiB in use)
        if (apple.TablesLeft < 4) DropShadows();
        Shadow s = _shadow;
        int leaf = LeafOf(s, vpage, make: true);
        ulong* entries = apple.Table(leaf);
        int at = (int)(vpage & 511);
        ulong old = entries[at];
        bool wasCode = IsCode(old) && AppleProcessor.SamePage(old, apple.EntryOf(page, 0));
        bool code = need == PageRights.Execute || (wasCode && (rights & PageRights.Execute) != 0);
        ulong entry = EntryFor(page, rights, code);
        if (entry == old) return Filled.Same;
        // Code that this address space runs here for the first time (since a flush): the instruction cache may still
        // have what the page was before
        if (code && !wasCode) { sys_icache_invalidate(page, 4096); _unchangedCode++; }
        Put(s, leaf, at, vpage, old, entry);
        _tlbFills++;
        if (need == PageRights.Execute) return Filled.Yes;
        // What is used next is mostly near: its pages with it, of the same table, as far as there is nothing of them yet
        for (ulong near = vpage & ~(AroundPages - 1UL), end = near + AroundPages; near < end; near++)
        {
            int n = (int)(near & 511);
            if (entries[n] != 0) continue;
            byte* other = _pages.Resolve(near, out PageRights may);
            if (other == null || (may & PageRights.Read) == 0) continue;
            entries[n] = EntryFor(other, may, code: false);
            _leafHas[leaf * 8 + (n >> 6)] |= 1UL << n;
            _unchangedAround++;
        }
        return Filled.Yes;
    }

    /// <summary>The table of pages for a page's 2 MiB, by its number; -1: there is none.</summary>
    private int LeafOf(Shadow s, ulong vpage, bool make)
    {
        AppleProcessor apple = _apple!;
        int table = s.Root;
        for (int level = 3; level > 0; level--)
        {
            ref ulong entry = ref apple.Table(table)[(vpage >> (9 * level)) & 511];
            if (entry == 0)
            {
                if (!make) return -1;
                table = apple.NewTable();
                s.Tables.Add(table);
                if (level == 1)
                {
                    s.Leaves.Add(table);
                    _leafRegion[table] = vpage >> 9;
                    Array.Clear(_leafHas, table * 8, 8);
                }
                entry = apple.EntryOf(table);
            }
            else table = apple.TableOf(entry);
        }
        return table;
    }

    /// <summary>An entry in place of another (0: none), and the processor forgets the one that was there.</summary>
    private void Put(Shadow s, int leaf, int at, ulong vpage, ulong old, ulong entry)
    {
        _apple!.Table(leaf)[at] = entry;
        ref ulong has = ref _leafHas[leaf * 8 + (at >> 6)];
        if (entry != 0) has |= 1UL << at; else has &= ~(1UL << at);
        if (old != 0) _apple.FlushPage(s.Asid, vpage);
    }

    // ---- address spaces ----

    private Shadow NewShadow(ulong key)
    {
        int asid = BitOperations.TrailingZeroCount(_asidsFree);
        _asidsFree &= _asidsFree - 1;
        return _shadows[key] = new Shadow { Key = key, Asid = asid, Root = _apple!.NewTable(), Used = ++_shadowClock };
    }

    /// <summary>An address space is forgotten: its tables and its ASID are another's to have.</summary>
    private void DropShadow(Shadow s)
    {
        ClearShadow(s);
        _apple!.FlushSpace(s.Asid);
        foreach (int table in s.Tables) _apple.FreeTable(table);
        _apple.FreeTable(s.Root);
        _asidsFree |= 1UL << s.Asid;
        _shadows.Remove(s.Key);
    }

    private void DropShadows()
    {
        _unchangedDropped++;
        ulong key = _shadow.Key;
        foreach (Shadow s in _shadows.Values.ToArray()) DropShadow(s);
        _shadow = NewShadow(key);
    }

    /// <summary>No page is the address space's any more. (Its tables stay: it is mostly about to fill them again.)</summary>
    private void ClearShadow(Shadow s)
    {
        AppleProcessor apple = _apple!;
        bool any = false;
        foreach (int leaf in s.Leaves)
        {
            ulong* entries = apple.Table(leaf);
            for (int word = 0; word < 8; word++)
            {
                ref ulong has = ref _leafHas[leaf * 8 + word];
                if (has == 0) continue;
                for (ulong left = has; left != 0; left &= left - 1) entries[word << 6 | BitOperations.TrailingZeroCount(left)] = 0;
                has = 0;
                any = true;
            }
        }
        if (any) apple.FlushSpace(s.Asid);
    }

    /// <summary>
    /// Another address space is the CPU's. Its tables are as they were when it was the CPU's last, and the kernel has
    /// not said what it changed in the guest's since (<see cref="SwitchSpace"/>): each entry is looked up again, and the
    /// processor forgets those that are other than they were. The rest it may still have in its TLB.
    /// </summary>
    private void SwitchUnchanged(ulong key)
    {
        if (_machine is not null)
        {
            if (_pages.Tables is not { } tables) throw new InvalidOperationException("the guest's page tables are not where a virtual machine can walk them");
            _machine.Space(tables.Root, tables.PhysicalBase);
            // (stretches: the machine's tables are made again from the kernel's, and a page of code mapped again comes
            // to the instruction cache as it is now, Arm64Shim.asm's abort_sync; the engine's code goes the same way)
            if (_stretching)
            {
                _codeTrustedAt = NextFlush();
                SwitchStretches(key);
            }
            return;
        }
        _faultedAt = ulong.MaxValue;
        _apple!.FlushCode();
        // (with stretches the engine's code of the guest's pages is what the machine's instruction cache is, and it goes
        // as that does: every page of it is compared with what it was made from before it runs again, CpuEngine.Refill)
        if (_stretching) _codeTrustedAt = NextFlush();
        if (_shadow.Key == key && Opt.Spaces > 0) { RecheckShadow(_shadow); return; }
        if (Opt.Spaces <= 0)
        {
            ClearShadow(_shadow);
            _shadows.Remove(_shadow.Key);
            _shadow.Key = key;
            _shadows[key] = _shadow;
            return;
        }
        if (_shadows.TryGetValue(key, out Shadow? known))
        {
            _shadow = known;
            known.Used = ++_shadowClock;
            RecheckShadow(known);
            return;
        }
        if (_shadows.Count >= _shadowsMost)
        {
            // (room: the one that was the CPU's longest ago goes)
            Shadow oldest = _shadow;
            foreach (Shadow s in _shadows.Values) if (s.Used < oldest.Used) oldest = s;
            DropShadow(oldest);
        }
        _shadow = NewShadow(key);
    }

    private void RecheckShadow(Shadow s)
    {
        AppleProcessor apple = _apple!;
        foreach (int leaf in s.Leaves)
        {
            ulong* entries = apple.Table(leaf);
            ulong first = _leafRegion[leaf] << 9;
            for (int word = 0; word < 8; word++)
            {
                for (ulong left = _leafHas[leaf * 8 + word]; left != 0; left &= left - 1)
                {
                    int at = word << 6 | BitOperations.TrailingZeroCount(left);
                    ulong vpage = first + (ulong)at, old = entries[at];
                    byte* page = _pages.Resolve(vpage, out PageRights rights);
                    // (another page than it was is not run before its code is asked for)
                    ulong entry = page == null ? 0
                        : EntryFor(page, rights, IsCode(old) && (rights & PageRights.Execute) != 0 && AppleProcessor.SamePage(old, apple.EntryOf(page, 0)));
                    if (entry == old) { _unchangedRechecked++; continue; }
                    Put(s, leaf, at, vpage, old, entry);
                    _unchangedGone++;
                }
            }
        }
    }

    /// <summary>Any mapping may have changed: those of the address space that is the CPU's go; the others are looked up when they are the CPU's again.</summary>
    private void FlushUnchanged()
    {
        if (_machine is not null) { _machine.Clear(); return; }
        ClearShadow(_shadow);
        _apple!.FlushCode();
    }

    /// <summary>
    /// The mappings of some pages may have changed, or the kernel has written there. (The second it may say of another
    /// address space's page, a debugger's, which is why the instruction cache goes whole. With several CPUs it goes on
    /// all of them: the processor's operation is for every one.)
    /// </summary>
    private void FlushUnchanged(ulong first, ulong last)
    {
        if (_machine is not null) { _machine.Flush(first << 12, (last + 1) << 12); return; }
        AppleProcessor apple = _apple!;
        apple.FlushCode();
        int leaf = -1, cleared = 0;
        for (ulong vpage = first; vpage <= last; vpage++)
        {
            if (vpage == first || (vpage & 511) == 0) leaf = LeafOf(_shadow, vpage, make: false);
            int at = (int)(vpage & 511);
            if (leaf >= 0 && apple.Table(leaf)[at] is not 0 and var old)
            {
                // (many pages: the processor forgets the address space sooner than them)
                if (++cleared == 33) apple.FlushSpace(_shadow.Asid);
                Put(_shadow, leaf, at, vpage, old, 0);
            }
        }
    }

    /// <summary>The virtual processor of Hypervisor.framework, where it runs the guest's code.</summary>
    internal AppleProcessor? Apple => _apple;

    private string UnchangedReport => _machine is not null ? _machine.Report() + $"; {_unchangedSingle:N0} instructions by the interpreter"
        + (_stretching ? $"; {_stretches:N0} stretches on the engine's code ({_stretchInstructions:N0} instructions, {_stretchesLong:N0} longer than {_stretchMost:N0}, {_stretchesSkipped:N0} returns straight to the machine, {_pauses:N0} pauses), {_machine.Watched:N0} pages made read-only in stage 2 and {_machine.WatchHits:N0} written all the same ({_writtenPages:N0} of code)" : "")
        : $"[host] cpu:the guest's code ran unchanged in a virtual machine of Hypervisor.framework ({(Opt.HypervisorEfficiency ? "efficiency" : "latency")}): "
        + (_apple!.Laned ? $"{_apple.LaneRuns:N0} runs by the threads' own processors (set up {_apple.LaneSetUps:N0} times, {AppleHypervisor.LanesMade:N0} made in the process, {_apple.LaneRefusals:N0} refused) and the rest handed over; " : "")
        + (_stretching ? $"{_stretches:N0} stretches on the engine's code ({_stretchInstructions:N0} instructions, {_stretchesLong:N0} longer than {_stretchMost:N0}, {_stretchesCold:N0} to code not made yet, {_stretchesSkipped:N0} returns straight to the machine, {_pauses:N0} pauses), {_apple.Watched:N0} pages of 16 KiB made read-only and {_apple.WatchHits:N0} written all the same ({_writtenPages:N0} of code); " : "")
        + $"{_apple.Entries:N0} entries for {_unchangedSystemCalls:N0} system calls, {_unchangedFaults:N0} faults ({_faults:N0} the guest's) and {_apple.Interrupts:N0} interrupts; {_unchangedSingle:N0} instructions by the interpreter; "
        + $"{_tlbFills:N0} pages mapped for an access, {_unchangedAround:N0} around them and {_unchangedAhead:N0} before the guest asked again, {_unchangedCode:N0} with code new to the instruction cache; "
        + $"{_unchangedRechecked:N0} looked up again with their address space and {_unchangedGone:N0} found changed, the tables dropped {_unchangedDropped:N0} times; "
        + $"the engine slept {_apple.EngineSleeps:N0} times and the processor {_apple.ProcessorSleeps:N0}, {_apple.Stops:N0} stops of the timer, {_apple.Kicks:N0} kicks";
}
