// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Rulidot.GuestCpu.AppleHypervisor;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual processor of Hypervisor.framework that runs the guest's own code at EL0 (CpuEngine.Unchanged.cs), and the
/// little code it has at EL1 (AppleProcessor.Code.cs): the thread it lives on, the page it and the engine hand work
/// to each other through (the box), and the memory its page tables are made in.
/// </summary>
/// <remarks>
/// <para>
/// The framework runs a virtual processor on the thread that made it and on no other, and a process has 64 of them.
/// The kernel's tasks are threads of the host each, so none of them can have the processor: it has a thread of its
/// own, and stays in the machine. Its code at EL1 waits for a word in the box, loads the guest's registers from where the
/// kernel has them (<c>struct kw_regs</c>), and goes to EL0; whatever ends that (a system call, a fault, the time that it
/// was given) stores them there again and writes a word for the engine. That round trip is a twentieth of a
/// microsecond; one by an exit and another thread's wakeup is ten.
/// </para>
/// <para>
/// Each side waits by spinning at first, and then sleeps: it says so in the box, looks once more, and the other wakes
/// it, the engine by a semaphore and the processor by an HVC, which its thread answers. The efficiency mode does
/// not spin (<see cref="CpuEngineOptions.HypervisorEfficiency"/>), and there a thread that runs the guest's code runs a
/// processor of its own instead, its lane, as far as the process has them (AppleProcessor.Lanes.cs).
/// </para>
/// </remarks>
internal sealed unsafe partial class AppleProcessor : IDisposable
{
    /// <summary>How many tables (of 4 KiB) there are for the address spaces: memory that is the host's once it is touched.</summary>
    public const int TableCount = 1 << 14;

    private const int CodeBytes = (int)PageSize, BoxBytes = (int)PageSize;
    private const ulong OwnBytes = CodeBytes + BoxBytes + (ulong)TableCount * 4096;
    /// <summary>Where the machine's physical addresses are for its code at EL1: all of them, each at its own from here on.</summary>
    private const ulong High = 0xFFFF_8000_0000_0000;
    private const ulong BlockBytes = 2UL << 20;

    // The box. The words of one writer are in lines of their own (of 128 bytes, which is what two cores hand to each other)
    private const int BoxGo = 0x00, BoxRegs = 0x08, BoxSpace = 0x10, BoxSlice = 0x18, BoxStop = 0x20, BoxOps = 0x28, BoxSpin = 0x30;
    private const int BoxClock = 0x38, BoxClockBias = 0x40;
    private const int BoxDone = 0x80, BoxKind = 0x88, BoxEsr = 0x90, BoxFar = 0x98, BoxEntered = 0xA0, BoxLeft = 0xA8, BoxEnd = 0xB0;
    private const int BoxProcessorSleeps = 0x100, BoxEngineSleeps = 0x180;
    private const int BoxAsids = 0x200, BoxPages = 0x400;
    private const int AsidsMost = 1 << AsidBits, PagesMost = 128;

    // What is to be done before the guest goes on (BoxOps), with how many ASIDs and pages are in the box behind it
    private const int OpCode = 1 << 0, OpAll = 1 << 1, OpQuit = 1 << 2, OpAsidShift = 8, OpPageShift = 16;

    // The HVCs of the code at EL1
    private const int CallPark = 1, CallWake = 2, CallInterrupt = 3, CallQuit = 4, CallFailed = 5;

    // For how long each side spins before it sleeps (RULIDOT_CPU_HVF_SPIN_US), how long before the end of a slice a
    // sleeping engine is woken, and how often a slice looks for an interrupt that another CPU raised
    // (RULIDOT_CPU_HVF_POLL_US), in ticks of the host's clock
    private static readonly ulong s_spin = Ticks("RULIDOT_CPU_HVF_SPIN_US", 50), s_early = Ticks("RULIDOT_CPU_HVF_EARLY_US", 15), s_poll = Ticks("RULIDOT_CPU_HVF_POLL_US", 30);

    private static ulong Ticks(string name, int otherwise)
        => (ulong)((int.TryParse(Environment.GetEnvironmentVariable(name), out int us) && us >= 0 ? us : otherwise) * 1000.0 / NanosecondsPerTick);

    private readonly byte* _own, _box, _memory;
    private readonly ulong _ownAt, _memoryAt, _memoryBytes, _spin;
    private readonly ulong* _tables;
    private readonly ulong _tablesAt;
    private readonly int _asids;
    private readonly nint _processorWake, _engineWake;
    private readonly Thread _thread;
    private readonly int _start;
    private readonly ulong _highRoot;
    private ulong _processor, _turn;
    private uint* _interrupt; // (for the processor's thread, while a slice runs)
    private volatile string? _failure;
    private bool _entered, _disposed;
    private readonly bool _trapsCacheMaintenance;

    // What waits to be done before the guest goes on: the ASIDs to flush (a bit each), the pages, and OpCode
    private ulong _flushAsids;
    private int _flushPages, _ops;

    /// <summary>Why the guest's code was left: 0, an exception (<see cref="Syndrome"/>, <see cref="Address"/>); 1, the time was up, or an interrupt.</summary>
    public const ulong KindException = 0, KindInterrupt = 1;

    public ulong Kind => *(ulong*)(_box + BoxKind);
    /// <summary>ESR_EL1 of the exception.</summary>
    public uint Syndrome => *(uint*)(_box + BoxEsr);
    /// <summary>FAR_EL1 of the exception.</summary>
    public ulong Address => *(ulong*)(_box + BoxFar);
    /// <summary>For how long the guest's code ran, in ticks.</summary>
    public ulong Ran => *(ulong*)(_box + BoxLeft) - *(ulong*)(_box + BoxEntered);

    public long Entries, EngineSleeps, ProcessorSleeps, Wakes, Stops, Kicks, Interrupts;

    /// <param name="memory">The guest's memory: whole pages of the host's. The registers are in it.</param>
    /// <param name="spins">Whether the two sides wait for each other by spinning first (the latency mode).</param>
    /// <param name="trapsCacheMaintenance">
    /// Whether EL0's cache maintenance (DC CVAU, IC IVAU and the others) is an exception, the engine's to run: where
    /// other CPUs' engines have code of the guest's that its IC IVAU is to reach (CpuEngine.Unchanged.cs, stretches).
    /// </param>
    public AppleProcessor(byte* memory, ulong memoryBytes, bool spins, bool trapsCacheMaintenance = false)
    {
        _trapsCacheMaintenance = trapsCacheMaintenance;
        if (memory == null || memoryBytes == 0) throw new InvalidOperationException("the guest's memory is not one range of the host's");
        Enter();
        _entered = true;
        try
        {
            _asids = -1;
            _asids = TakeAsids();
            _memoryBytes = memoryBytes;
            // (at a multiple of 2 MiB, for the blocks that the code at EL1 has it in)
            _memoryAt = Map(memory, memoryBytes, BlockBytes);
            _memory = memory;
            const int PROT_READ = 1, PROT_WRITE = 2, MAP_PRIVATE = 2, MAP_ANON = 0x1000;
            nint own = mmap(0, (nuint)OwnBytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
            if (own == -1) throw new OutOfMemoryException($"mmap of {OwnBytes} bytes failed ({Marshal.GetLastPInvokeError()})");
            _own = (byte*)own;
            _ownAt = Map(_own, OwnBytes, PageSize);
            _box = _own + CodeBytes;
            _tables = (ulong*)(_box + BoxBytes);
            _tablesAt = _ownAt + CodeBytes + BoxBytes;
            _spin = spins ? s_spin : 0;
            *(ulong*)(_box + BoxSpin) = _spin;

            _start = WriteCode(_own);
            sys_icache_invalidate(_own, CodeBytes);
            // The code at EL1 has the machine's physical addresses from High on: its own, the box and the guest's memory.
            // (Its entries are of its ASIDs, as everything is)
            _highRoot = PhysicalOf(NewTable());
            MapHigh(_ownAt, CodeBytes, EntryReadOnly | EntryUserNever);
            MapHigh(_ownAt + CodeBytes, BoxBytes, EntryUserNever | EntryNever);
            MapHigh(_memoryAt, memoryBytes, EntryUserNever | EntryNever);

            _processorWake = dispatch_semaphore_create(0);
            _engineWake = dispatch_semaphore_create(0);
            // (with lanes the processor's thread is there all the same: for a thread that the process has none for)
            _laned = !spins && LanesOn;
            _serial = Serial();
            var ready = new ManualResetEventSlim();
            string? refused = null;
            _thread = new Thread(() => Live(ready, ref refused)) { IsBackground = true, Name = "Rulidot guest CPU (virtual machine)" };
            _thread.Start();
            ready.Wait();
            if (refused is not null)
            {
                _thread.Join();
                _thread = null!;
                throw new InvalidOperationException(refused);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // ---- tables ----

    // A descriptor: a page (or, with bit 1 clear, a block), accessed, inner shareable, of its ASID alone; what EL0 and EL1 may do
    private const ulong EntryPage = 3, EntryBlock = 1, EntryCommon = 1UL << 10 | 3UL << 8 | 1UL << 11;
    public const ulong EntryUser = 1UL << 6, EntryReadOnly = 1UL << 7, EntryNever = 1UL << 53, EntryUserNever = 1UL << 54;
    private const ulong EntryAddress = 0xFFFF_FFFF_F000;

    private int _tablesUsed;
    private readonly Stack<int> _tablesFree = [];

    /// <summary>How many tables can still be had.</summary>
    public int TablesLeft => TableCount - _tablesUsed + _tablesFree.Count;

    /// <summary>A table with nothing in it, by its number.</summary>
    public int NewTable()
    {
        if (_tablesFree.Count != 0)
        {
            int table = _tablesFree.Pop();
            new Span<ulong>(Table(table), 512).Clear();
            return table;
        }
        if (_tablesUsed == TableCount) throw new InvalidOperationException("no table left for the machine's address spaces");
        return _tablesUsed++;
    }

    /// <summary>A table that no address space has any more. (Its ASID is to be flushed before the guest goes on.)</summary>
    public void FreeTable(int table) => _tablesFree.Push(table);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong* Table(int table) => _tables + (long)table * 512;

    private ulong PhysicalOf(int table) => _tablesAt + (ulong)table * 4096;

    /// <summary>The table that an entry of a table above leads to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TableOf(ulong entry) => (int)(((entry & EntryAddress) - _tablesAt) >> 12);

    /// <summary>The entry that leads to a table.</summary>
    public ulong EntryOf(int table) => PhysicalOf(table) | EntryPage;

    /// <summary>The entry of a page of the guest's memory, with what may be done there (<see cref="EntryUser"/> and so on).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong EntryOf(byte* page, ulong rights)
    {
        ulong offset = (ulong)(page - _memory);
        if (offset >= _memoryBytes) throw new InvalidOperationException("a page that is not of the guest's memory");
        return _memoryAt + offset | EntryPage | EntryCommon | EntryNever | rights;
    }

    /// <summary>Whether two entries are of one page.</summary>
    public static bool SamePage(ulong a, ulong b) => ((a ^ b) & EntryAddress) == 0;

    private void MapHigh(ulong at, ulong bytes, ulong rights)
    {
        for (ulong end = at + bytes; at < end;)
        {
            ulong va = High + at;
            bool block = at % BlockBytes == 0 && end - at >= BlockBytes;
            ulong* table = (ulong*)((byte*)_tables + (_highRoot - _tablesAt));
            for (int level = 3; level > (block ? 1 : 0); level--)
            {
                ref ulong entry = ref table[(va >> (12 + 9 * level)) & 511];
                if (entry == 0) entry = EntryOf(NewTable());
                table = Table(TableOf(entry));
            }
            table[(va >> (block ? 21 : 12)) & 511] = at | (block ? EntryBlock : EntryPage) | EntryCommon | rights;
            at += block ? BlockBytes : 4096;
        }
    }

    /// <summary>TTBR0_EL1 for an address space: its first table, and which of the processor's ASIDs it has.</summary>
    public ulong SpaceOf(int root, int asid) => PhysicalOf(root) | (ulong)(uint)(_asids + asid) << 48;

    // ---- what the processor is to forget ----

    /// <summary>A page of an address space whose entry was another: no translation of it is used from now on.</summary>
    public void FlushPage(int asid, ulong vpage)
    {
        if ((_flushAsids & 1UL << asid) != 0) return;
        if (_flushPages == PagesMost) { FlushSpace(asid); return; }
        ((ulong*)(_box + BoxPages))[_flushPages++] = (ulong)(uint)(_asids + asid) << 48 | vpage;
    }

    /// <summary>All of an address space's pages.</summary>
    public void FlushSpace(int asid) => _flushAsids |= 1UL << asid;

    /// <summary>The instruction cache, of everything.</summary>
    public void FlushCode() => _ops |= OpCode;

    // ---- running ----

    /// <summary>
    /// The guest's code with the registers at regs, in an address space (<see cref="SpaceOf"/>), for as many ticks at
    /// most: until it has something to say (<see cref="Kind"/>). With an interrupt's word, another CPU's write
    /// there ends it too.
    /// </summary>
    public void Run(byte* regs, ulong space, ulong ticks, uint* interrupt)
    {
        ulong offset = (ulong)(regs - _memory);
        if (offset >= _memoryBytes || _memoryBytes - offset < 800) throw new InvalidOperationException("registers that are not in the guest's memory");
        ulong* box = (ulong*)_box;
        box[BoxRegs / 8] = High + _memoryAt + offset;
        box[BoxSpace / 8] = space;
        box[BoxSlice / 8] = ticks;
        // (the first stop: to look for an interrupt; or to wake the engine in time for the end, if it sleeps by then)
        box[BoxStop / 8] = interrupt != null ? Math.Min(ticks, s_poll) : _spin != 0 && ticks > _spin + s_early ? ticks - s_early : ticks;
        Entries++;
        ulong* lane = _laned ? TakeLane() : null;
        if (lane != null)
        {
            LaneRuns++;
            ProcessorParked();
            Post(handOver: false);
            RunHere(lane, interrupt);
            return;
        }
        _interrupt = interrupt;
        Post(handOver: true);
        Await(interrupt);
    }

    /// <param name="handOver">Whether the processor's thread runs it (else the calling thread's own processor, a lane).</param>
    private void Post(bool handOver)
    {
        ulong* box = (ulong*)_box;
        int ops = _ops;
        if ((_flushAsids | (uint)_flushPages) != 0)
        {
            int asids = 0;
            for (ulong left = _flushAsids; left != 0; left &= left - 1)
                box[BoxAsids / 8 + asids++] = (ulong)(uint)(_asids + BitOperations.TrailingZeroCount(left)) << 48;
            ops |= asids << OpAsidShift | _flushPages << OpPageShift;
            _flushAsids = 0;
            _flushPages = 0;
        }
        _ops = 0;
        box[BoxOps / 8] = (uint)ops;
        ulong turn = ++_turn;
        if (handOver) Volatile.Write(ref _handedOver, turn);
        Volatile.Write(ref box[BoxGo / 8], turn);
        // (each side writes its word and then reads the other's, so one of them sees the other's)
        Interlocked.MemoryBarrier();
        // A lane's run wakes no thread. With lanes, the box's word that says that the processor sleeps is also a lane's,
        // which writes it as it parks and clears it as it goes on, while the processor's thread sleeps (lanes run only
        // then): that the thread sleeps is its own word too
        if (handOver && (Volatile.Read(ref box[BoxProcessorSleeps / 8]) != 0 || (_laned && Volatile.Read(ref _parked) != 0)))
            dispatch_semaphore_signal(_processorWake);
    }

    private void Await(uint* interrupt)
    {
        ref ulong done = ref *(ulong*)(_box + BoxDone);
        ref ulong sleeps = ref *(ulong*)(_box + BoxEngineSleeps);
        ulong turn = _turn, until = mach_absolute_time() + _spin;
        bool kicked = false;
        for (int n = 1; Volatile.Read(ref done) != turn; n++)
        {
            if (interrupt != null && !kicked && Volatile.Read(ref *interrupt) != 0)
            {
                // Another CPU wants this one: the guest's code is left as soon as the host gets to it
                kicked = true;
                Kick();
            }
            if (n % 16 != 0 || mach_absolute_time() < until) continue;
            if (_failure is not null) break;
            Volatile.Write(ref sleeps, 1);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref done) != turn && _failure is null)
            {
                EngineSleeps++;
                dispatch_semaphore_wait(_engineWake, ulong.MaxValue);
            }
            Volatile.Write(ref sleeps, 0);
            // (woken ahead of the end of a slice, it spins until it is there)
            until = mach_absolute_time() + _spin;
        }
        if (_failure is { } failure) throw new InvalidOperationException($"the guest's code in a virtual machine: {failure}");
    }

    private void Kick()
    {
        Kicks++;
        ulong processor = _processor;
        hv_vcpus_exit(&processor, 1);
    }

    // ---- the processor's thread ----

    private void Live(ManualResetEventSlim ready, ref string? refused)
    {
        ulong processor;
        Exit* exit;
        int result = hv_vcpu_create(&processor, &exit, 0);
        if (result != 0)
        {
            refused = unchecked((uint)result) == 0xFAE94005 ? "the process has as many virtual processors as macOS gives one (64)" : $"hv_vcpu_create failed ({unchecked((uint)result):x})";
            ready.Set();
            return;
        }
        _processor = processor;
        CountProcessor(1);
        SetUp(processor);
        ready.Set();

        // An interrupt that the guest's code is to be left by: pending until it is taken (the framework forgets it at
        // every exit). The timer masks itself when it ends, until its interrupt is taken
        bool interrupt = false, masked = false;
        while (true)
        {
            if (interrupt) hv_vcpu_set_pending_interrupt(processor, 0, 1);
            result = hv_vcpu_run(processor);
            if (result != 0) { Fail($"hv_vcpu_run failed ({unchecked((uint)result):x})"); break; }
            uint reason = exit->Reason;
            if (reason == ExitTimer)
            {
                masked = true;
                Stops++;
                ulong end = *(ulong*)(_box + BoxEnd), at;
                hv_vcpu_get_sys_reg(processor, CntvCval, &at);
                uint* word = _interrupt;
                if (at >= end || (word != null && Volatile.Read(ref *word) != 0)) { interrupt = true; continue; }
                // Not the end of the slice yet. An engine that sleeps is woken ahead of it
                ulong early = _spin != 0 ? s_early : 0;
                if (end - at <= early && Volatile.Read(ref *(ulong*)(_box + BoxEngineSleeps)) != 0) dispatch_semaphore_signal(_engineWake);
                ulong next = end - at > early ? end - early : end;
                hv_vcpu_set_sys_reg(processor, CntvCval, word == null ? next : Math.Min(next, at + s_poll));
                hv_vcpu_set_vtimer_mask(processor, 0);
                masked = false;
                continue;
            }
            if (reason == ExitCanceled) { interrupt = true; continue; }
            if (reason == ExitException && Written(exit->Syndrome, exit->PhysicalAddress)) continue;
            if (reason != ExitException || exit->Syndrome >> 26 != 0x16)
            {
                Fail($"an exit of reason {reason}, syndrome {exit->Syndrome:x}, address {exit->VirtualAddress:x} ({exit->PhysicalAddress:x})");
                break;
            }
            uint call = (uint)exit->Syndrome & 0xFFFF;
            if (call == CallPark)
            {
                if (!_laned)
                {
                    ProcessorSleeps++;
                    dispatch_semaphore_wait(_processorWake, ulong.MaxValue);
                    continue;
                }
                // With lanes the box's next run may be a lane's: the processor goes on only for one handed over to it
                // (a wakeup to spare, of a run that it saw before it slept, is none), and lanes run only while it sleeps
                Volatile.Write(ref _parked, 1);
                do
                {
                    ProcessorSleeps++;
                    dispatch_semaphore_wait(_processorWake, ulong.MaxValue);
                }
                while (!HandedOver());
                Volatile.Write(ref _parked, 0);
            }
            else if (call == CallWake)
            {
                Wakes++;
                dispatch_semaphore_signal(_engineWake);
            }
            else if (call == CallInterrupt)
            {
                Interrupts++;
                interrupt = false;
                if (masked) hv_vcpu_set_vtimer_mask(processor, 0);
                masked = false;
            }
            else if (call == CallQuit) break;
            else { Fail("an exception in the machine's own code"); break; }
        }
        hv_vcpu_destroy(processor);
        CountProcessor(-1);

        void Fail(string why)
        {
            ulong pc, esr, far, elr, failed = _processor;
            hv_vcpu_get_reg(failed, RegPc, &pc);
            hv_vcpu_get_sys_reg(failed, Esr, &esr);
            hv_vcpu_get_sys_reg(failed, Far, &far);
            hv_vcpu_get_sys_reg(failed, Elr, &elr);
            _failure = $"{why} at {pc:x} (ESR_EL1 {esr:x}, FAR_EL1 {far:x}, ELR_EL1 {elr:x})";
            Interlocked.MemoryBarrier();
            dispatch_semaphore_signal(_engineWake);
        }
    }

    private bool _counterUnavailable;

    // Published with BoxGo. A restored snapshot may change the bias on an existing CPU.
    public void SetClock(GuestClock? clock)
    {
        *(ulong*)(_box + BoxClock) = clock.HasValue && !_counterUnavailable ? 1UL : 0;
        *(long*)(_box + BoxClockBias) = clock is { } c ? unchecked(c.Offset - c.Start) : 0;
    }

    /// <summary>The processor as its code at EL1 starts: the MMU on, with the tables that it has from <see cref="High"/> on and an empty address space below.</summary>
    private void SetUp(ulong processor)
    {
        void Set(ushort register, ulong value)
        {
            int result = hv_vcpu_set_sys_reg(processor, register, value);
            if (result != 0) throw new InvalidOperationException($"hv_vcpu_set_sys_reg {register:x} failed ({unchecked((uint)result):x})");
        }
        // Both halves of 48 bits, tables of 4 KiB pages, cached and inner shareable as the host has the memory; ASIDs of 16 bits, TTBR0's
        const ulong Walks = 1UL << 8 | 1UL << 10 | 3UL << 12;
        ulong physical = AddressBits >= 40 ? 2UL : 1;
        Set(Mair, 0xFF);
        // Android tags user data pointers. Ignore their top byte only for TTBR0 data accesses.
        const ulong Tbi0 = 1UL << 37, Tbid0 = 1UL << 51;
        Set(Tcr, 16 | 16UL << 16 | Walks | Walks << 16 | 2UL << 30 | physical << 32 | 1UL << 36 | Tbi0 | Tbid0);
        Set(Ttbr1, _highRoot);
        Set(Ttbr0, SpaceOf(EmptySpace, 0));
        Set(Vbar, High + _ownAt);
        Set(Tpidr1, High + _ownAt + CodeBytes);
        Set(Cpacr, 3UL << 20);  // FP and vectors; no SVE, no SME
        // Trap EL0 reads. EL1 needs CNTVCT_EL0 in mach_absolute_time ticks.
        Set(CntKctl, 0);
        if (ClockScale != default && hv_vcpu_set_vtimer_offset(processor, 0) != 0)
        {
            // One box serves the shared processor and every lane. If any lane cannot
            // use host ticks, handle all counter reads in the engine as before.
            _counterUnavailable = true;
            SetClock(null);
        }
        Set(Tpidrro0, 0);
        Set(CntvCtl, 0);
        // The MMU, the caches; DC ZVA, CTR_EL0 and the cache maintenance of EL0 its own (but where it is the engine's to
        // see: UCI); no check of alignment but where the architecture always has one, WFI and WFE of EL0 trapped, no
        // pointer authentication
        Set(Sctlr, 0x30D0_0800 | 1 << 0 | 1 << 2 | 1 << 12 | 1 << 14 | 1 << 15 | (_trapsCacheMaintenance ? 0UL : 1 << 26));
        hv_vcpu_set_reg(processor, RegPc, High + _ownAt + (ulong)_start);
        hv_vcpu_set_reg(processor, RegCpsr, 0x3C5); // (EL1 with its own stack pointer, every interrupt masked)
        hv_vcpu_set_vtimer_mask(processor, 0);
    }

    private int _emptySpace = -1;
    private int EmptySpace => _emptySpace >= 0 ? _emptySpace : _emptySpace = NewTable();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_thread is { IsAlive: true })
        {
            // (the processor's code forgets every translation first: another may come to have the ASIDs, and the addresses)
            _ops = OpAll | OpQuit;
            Post(handOver: true);
            _thread.Join();
        }
        if (_processorWake != 0) dispatch_release(_processorWake);
        if (_engineWake != 0) dispatch_release(_engineWake);
        if (_ownAt != 0) Unmap(_own);
        if (_memoryAt != 0) Unmap(_memory);
        if (_own != null) munmap((nint)_own, (nuint)OwnBytes);
        if (_asids >= 0 && _entered) GiveAsids(_asids);
        if (_entered) Leave();
        _entered = false;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport("libc")]
    private static partial int munmap(nint addr, nuint length);

    [LibraryImport("libc")]
    private static partial void sys_icache_invalidate(void* start, nuint size);
}
