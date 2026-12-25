// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;

namespace Rulidot.GuestCpu;

/// <summary>
/// On an arm64 host, a virtual machine of the Windows Hypervisor Platform that the guest's own code runs in, unchanged,
/// at EL0: nothing is translated. One guest CPU is one virtual processor (<see cref="WhpProcessor"/>), in the partition
/// that the CPUs of a machine share. A small program at EL1, the shim (Arm64Shim.asm), starts the guest's code when the
/// kernel's CPU asks for it and stops it at a system call, at a page fault that is the kernel's to answer, and at the
/// end of a slice (docs/guest-cpu-engine.md, "The guest's code unchanged on Windows on Arm"; CpuEngine.UnchangedWindows.cs is the engine's part).
/// </summary>
/// <remarks>
/// <para>
/// <b>Memory.</b> The kernel's memory, which is the guest's physical memory, is the partition's as a whole, and nothing is
/// copied. The kernel keeps the guest's page tables in its own format (include/kw_emu.h) and calls the CPU at its
/// flushes. The machine's tables are made from them page by page: the shim takes the guest's page fault, walks the
/// kernel's tables, and writes a descriptor for the page if the kernel allows the access, without a word to the host.
/// They are of one address space at a time, and what the kernel flushes is taken out of them here
/// (<see cref="Flush"/>). A processor's tables are its own, and it invalidates its own TLB alone: a broadcast (TLBI ...IS)
/// waits for every processor of the partition that has run and is stopped, until that one runs again.
/// </para>
/// <para>
/// <b>Calls.</b> The kernel's thread and the processor hand each other the guest's registers (struct kw_regs, in the
/// kernel's memory) and a page of words, the box. An exit of the platform's costs 25 µs on Arm, and reading or writing
/// a register 12, so in the latency mode there is none: the processor stays in the machine on a thread of its own, and
/// each side waits for the other by looking at a word. A processor that has had no call for long leaves the machine,
/// and its thread sleeps. In the efficiency mode the processor runs on the kernel's thread, and every call is an exit.
/// </para>
/// <para>
/// <b>Slices.</b> The contract counts a slice in instructions, which no hardware counts for us. Here a slice is time, by
/// the ticks of the virtual timer that the guest's code sees (<see cref="Run"/>), and ends at one. No clock is read for a
/// call: reading one takes a third as long as the hand-over itself.
/// </para>
/// <para>
/// What the shim cannot answer and the kernel has no event for (a read of an ID register, an undefined instruction, BRK)
/// comes back as <see cref="Reason.Other"/>, for the engine's interpreter to run, which raises what the contract says.
/// </para>
/// </remarks>
internal sealed unsafe partial class Arm64Machine : IDisposable
{
    /// <summary>Why the guest's code stopped (Arm64Shim.asm, R_*).</summary>
    public enum Reason : long { Syscall = 1, Fault = 2, Slice = 3, Other = 4, Populate = 5, Tables = 6 }

    // The box (Arm64Shim.asm, B_*), as offsets in it
    private const int State = 0x000, HostSleeps = 0x080, Regs = 0x100, Ttbr0 = 0x108, FlushPages = 0x118, Slice = 0x120, Tick = 0x128, IrqWord = 0x130,
        KernelTable = 0x138, KernelPhys = 0x140, KernelLimit = 0x148, KernelDescriptor = 0x150, LastTable = 0x160, PopulatedMap = 0x168, Park = 0x170,
        Esr = 0x180, Far = 0x188, Sync = 0x220, NextTable = 0x228, GicD = 0x230, GicR = 0x238, Spi = 0x240, Frequency = 0x248, Fills = 0x250, Around = 0x258,
        TablesMade = 0x260, TicksSeen = 0x268, CacheWords = 0x270, CacheEnd = 0x278, Bad = 0x280, Scratch = 0x300, FlushList = 0x400;
    private const int FlushMost = 384;                              // operands that fit behind FlushList
    private const long Go = 1, Done = 2;                            // the state's low byte; above it what to flush, or why and after how many ticks
    private const ulong CallPark = 1, CallWake = 2;                 // (H_*; 3: an exception at EL1)

    // Where the shim has guest-physical memory, and what is where below the host's reservations
    private const ulong Physical = 0xFFFF_0000_0000_0000;
    private const ulong GicDistributor = 0x0800_0000, GicIts = 0x0808_0000, GicRedistributors = 0x080A_0000, GicRedistributorBytes = 0x2_0000;
    private const int TimerInterrupt = 27, PmuInterrupt = 23, FirstSpi = 32;

    // Descriptors of stage 1 (4 KiB pages). MAIR_EL1: attribute 0 is normal write-back memory, 1 Device-nGnRE
    private const ulong Valid = 1, TableOrPage = 2, Normal = 0, Device = 1UL << 2, Shareable = 3UL << 8, Accessed = 1UL << 10, NotGlobal = 1UL << 11,
        NotAtEl1 = 1UL << 53, NotAtEl0 = 1UL << 54, AddressBits = 0x0000_FFFF_FFFF_F000;

    // WHV_REGISTER_NAME on Arm64
    private const uint RegPc = 0x00020022, RegPstate = 0x00020023, RegSpEl1 = 0x00020021, RegSctlr = 0x00040002, RegCpacr = 0x00040004, RegTtbr0 = 0x00040005,
        RegTtbr1 = 0x00040006, RegTcr = 0x00040007, RegMair = 0x0004000B, RegVbar = 0x0004000C, RegTpidrEl1 = 0x0004000E, RegCntkctl = 0x00058008,
        RegGicrBase = 0x00063000, RegActivity = 0x00000004;

    // SCTLR_EL1: the MMU and the caches on (M, C, I); EL0 may use DC ZVA, CTR_EL0 and cache maintenance (DZE, UCT, UCI);
    // WFI and WFE at EL0 are taken (they are nothing here); the bits that read as one, EIS and EOS among them. (Without
    // UCI and UCT the shim handles EL0's cache maintenance and reads of CTR_EL0, or hands them to the engine.)
    private const ulong SctlrValue = 0x3050_0800UL | 1 | 1 << 2 | 1 << 3 | 1 << 12 | 1 << 14 | 1 << 15 | 1 << 23 | 1 << 26;
    private const ulong SctlrUci = 1 << 26, SctlrUct = 1 << 15;
    // TCR_EL1: 48 bits of addresses in either half, 4 KiB pages, walks of inner shareable write-back memory, ASIDs of 16
    // bits out of TTBR0_EL1, 40 bits of physical addresses. Android tags data pointers: with TBI0 and TBID0 a data
    // access of EL0's ignores the top byte of its address (the shim takes it off FAR_EL1, abort_address), a pc's stays.
    private const ulong Tbi0 = 1UL << 37, Tbid0 = 1UL << 51;
    private const ulong TcrValue = 16UL | 1UL << 8 | 1UL << 10 | 3UL << 12 | 16UL << 16 | 1UL << 24 | 1UL << 26 | 3UL << 28 | 2UL << 30 | 2UL << 32 | 1UL << 36 | Tbi0 | Tbid0;
    private const ulong El1 = 0x3C5;                                // PSTATE: EL1 on SP_EL1, D, A, I and F masked

    // This processor's own memory: the shim, the box, the tables of the physical map, the map of what stage 2 has, the
    // guest's tables
    private const int ShimBytes = 0x2000, BoxAt = 0x2000, PhysicalL0At = 0x3000, PhysicalL1At = 0x4000, PopulatedAt = 0x1_0000;
    private const int PoolBytes = 16 << 20, PoolStep = 1 << 20;     // (stage 2 is given the tables' memory in steps)
    private const int ChunkShift = 16;                              // and the guest's in 64 KiB

    private readonly WhpProcessor _cpu;
    private readonly bool _stays;                                   // the latency mode
    private readonly byte* _own, _box, _pool, _memory;
    private readonly nuint _ownBytes;
    private readonly ulong _ownGpa, _poolGpa, _memoryGpa, _memoryBytes;
    private ulong _limit, _root;
    private ulong _poolGiven;                                       // how much of the tables' memory stage 2 has been given
    private uint _asid;
    private bool _used, _flushAll;                                  // the tables have been used since they were empty; what the next call flushes
    private int _flushCount;
    private bool _disposed;
    private ulong* _regsAsked;                                      // what the box has of the last call, which is mostly the next one's too
    private uint* _pendingAsked;
    private ulong _sliceAsked;

    private Thread? _thread;
    private Arm64Placement? _placement;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly AutoResetEvent _hostWake = new(false);
    private volatile bool _quit;
    private volatile string? _failure;
    private int _parked;

    private long _calls, _syscalls, _faults, _slices, _others, _populated, _tablesFull, _kicks, _parks, _hostSleeps, _spaces, _flushes, _flushedPages, _entries;

    /// <summary>How often the guest's code was run in the machine (<see cref="Run"/>).</summary>
    public long Entries => _entries;

    /// <summary>Set by any processor's shim at IC IVAU. Null unless several CPUs share stretches.</summary>
    public int* CachePoll { get; }

    /// <summary>Whether this processor can handle DC CVAU and IC IVAU in the shim (both IDC and DIC).</summary>
    public bool CacheInShim => CachePoll != null && Word(Sync) == 0;

    /// <summary>
    /// How much time an instruction of a slice is here, in picoseconds (RULIDOT_CPU_WHP_SLICE_PS): the kernel's slice of
    /// 200,000 instructions is 200 µs, two ticks, and the 1,000 that it takes off a slice for each system call 1 µs. In the
    /// efficiency mode it is ten times that, since the end of a slice is an exit and a run again, of 40 µs.
    /// </summary>
    private readonly long _picoseconds;

    /// <summary>
    /// How long the kernel's thread looks for the guest's code to stop before it sleeps, in µs (RULIDOT_CPU_WHP_SPIN_US;
    /// less than 0: it never sleeps). To be woken costs an exit and more, so it is longer than a slice.
    /// </summary>
    private static readonly long s_spin = Number("RULIDOT_CPU_WHP_SPIN_US", 1000, -1);

    /// <summary>How long the processor waits in the machine for a call before it leaves it, in µs (RULIDOT_CPU_WHP_PARK_US).</summary>
    private static readonly long s_park = Number("RULIDOT_CPU_WHP_PARK_US", 500, 0);

    /// <summary>
    /// How often the virtual timer interrupts the guest's code, in µs (RULIDOT_CPU_WHP_TICK_US): a slice ends at such a
    /// tick, and the word of pending interrupts is looked at. A tick takes two microseconds of the guest's. (In the
    /// efficiency mode every ms: that mode has the platform's own work at every tick, too.)
    /// </summary>
    private readonly long _tick;

    /// <summary>
    /// In the latency mode, the threads of both sides ask Windows not to slow them to save power, which it does to
    /// processes that it takes for background work (RULIDOT_CPU_WHP_QOS=0: they do not). A core that waits is a waste
    /// either way, and at a lower clock the other one waits for it for longer.
    /// </summary>
    private static readonly bool s_highQos = Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_QOS") != "0";

    private static long Number(string name, long otherwise, long least) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), out long n) ? Math.Max(n, least) : otherwise;

    /// <summary>Whether this is the host for it: an arm64 process on Windows.</summary>
    public static bool IsHost { get; } = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private static readonly string? s_whyNot = Probe();

    /// <summary>Why this process can have no such machine, or null.</summary>
    public static string? WhyNot() => s_whyNot;

    private static string? Probe()
    {
        if (!IsHost) return "it is for Windows on Arm";
        if (!WhpProcessor.IsAvailable) return "the Windows Hypervisor Platform is not turned on (Windows features)";
        ulong features = 0;                                         // WHvCapabilityCodeFeatures: Arm64Support
        return WhpProcessor.GetCapability(0x0001, &features, 8) && (features & 1UL << 11) != 0 ? null : "the Windows Hypervisor Platform is for Arm64 from Windows 11 24H2 on";
    }

    /// <param name="share">What the machine's other CPUs share of the partition (<see cref="WhpProcessor.NewShare"/>); null: a machine of one CPU.</param>
    /// <param name="processors">How many CPUs the machine may have.</param>
    /// <param name="efficiency">The processor runs on the kernel's thread, and every call is an exit.</param>
    /// <param name="memory">The kernel's memory, all of which is the machine's.</param>
    /// <param name="trapsCacheMaintenance">
    /// Whether the shim takes EL0's cache maintenance and reads of CTR_EL0 so that IC IVAU reaches all engines.
    /// </param>
    public Arm64Machine(object[]? share, int processors, bool efficiency, byte* memory, ulong bytes, bool trapsCacheMaintenance = false)
    {
        if (s_whyNot is not null) throw new InvalidOperationException(s_whyNot);
        if (memory == null || bytes == 0) throw new InvalidOperationException("the guest's memory is not one range of the host's");
        if (processors > 16) throw new InvalidOperationException($"a virtual machine of {processors} processors: 16 at most");
        _stays = !efficiency;
        _picoseconds = Number("RULIDOT_CPU_WHP_SLICE_PS", efficiency ? 10_000 : 1000, 1);
        _tick = Number("RULIDOT_CPU_WHP_TICK_US", efficiency ? 1000 : 100, 5);
        _instructionsInTick = Math.Max(1, _tick * 1_000_000 / _picoseconds);
        _memory = memory;
        _memoryBytes = bytes;
        nuint map = (nuint)(bytes >> ChunkShift) + 1, poolAt = (nuint)((PopulatedAt + map + 0xFFFF) & ~(nuint)0xFFFF);
        _cpu = new WhpProcessor(share, processors, Configure);
        try
        {
            _ownBytes = poolAt + PoolBytes;
            _own = (byte*)VirtualAlloc(0, _ownBytes, MemReserve | MemCommit, PageReadWrite);
            if (_own == null) throw new OutOfMemoryException($"VirtualAlloc of {_ownBytes} bytes failed ({Marshal.GetLastPInvokeError()})");
            _box = _own + BoxAt;
            _pool = _own + poolAt;
            _ownGpa = _cpu.GpaOf(_own);
            _cpu.Private(_own);
            _poolGpa = _ownGpa + poolAt;
            _memoryGpa = _cpu.GpaOf(memory);
            if (trapsCacheMaintenance)
            {
                byte* words = _cpu.CacheNotifications();
                CachePoll = (int*)words + _cpu.Index;
                Word(CacheWords) = Physical + _cpu.GpaOf(words);
                Word(CacheEnd) = Word(CacheWords) + (ulong)processors * sizeof(int);
            }
            Populate(_ownGpa, poolAt);
            GiveTables(PoolStep);
            Start(processors);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The partition's properties: HVC #1 is an exit, and a GICv3, which the platform asks for on Arm (as QEMU has it).</summary>
    private static void Configure(nint partition)
    {
        const ulong hypercallExit = 1UL << 5;
        ulong exits = 0;
        if (!WhpProcessor.GetCapability(0x0002, &exits, 8) || (exits & hypercallExit) == 0)
            throw new InvalidOperationException("the Windows Hypervisor Platform offers no exits for HVC here");
        exits = hypercallExit;
        WhpProcessor.SetProperty(partition, 0x0001, &exits, 8, "the extended exits");
        byte* ic = stackalloc byte[64];                             // WHV_ARM64_IC_PARAMETERS
        new Span<byte>(ic, 64).Clear();
        *(uint*)ic = 1;                                             // GICv3
        *(ulong*)(ic + 8) = GicDistributor;
        *(ulong*)(ic + 16) = GicIts;
        *(uint*)(ic + 32) = TimerInterrupt;
        *(uint*)(ic + 36) = PmuInterrupt;
        WhpProcessor.SetProperty(partition, 0x1012, ic, 64, "the interrupt controller");
    }

    private void Start(int processors)
    {
        Arm64Shim.Code.CopyTo(new Span<byte>(_own, ShimBytes));
        FlushInstructionCache(GetCurrentProcess(), _own, ShimBytes);
        // The physical map: blocks of 1 GiB, the first of them the GIC's
        ulong* l0 = (ulong*)(_own + PhysicalL0At), l1 = (ulong*)(_own + PhysicalL1At);
        l0[0] = (_ownGpa + PhysicalL1At) | Valid | TableOrPage;
        l1[0] = Valid | Device | Accessed | NotAtEl1 | NotAtEl0;
        for (ulong i = 1; i < 512; i++) l1[i] = i << 30 | Valid | Normal | Shareable | Accessed | NotAtEl0;

        ulong box = Physical + _ownGpa + BoxAt;
        Word(GicD) = Physical + GicDistributor;
        Word(GicR) = Physical + GicRedistributors + _cpu.Index * GicRedistributorBytes;
        Word(Spi) = FirstSpi + _cpu.Index;
        Word(PopulatedMap) = Physical + _ownGpa + PopulatedAt;
        // (a look at the word takes two or three nanoseconds, with the YIELD behind it)
        Word(Park) = (ulong)Math.Max(1, s_park * 400);
        // (in the efficiency mode the host is always asleep when a call is done: the processor leaves the machine)
        *(int*)(_box + HostSleeps) = _stays ? 0 : 1;
        Empty();

        _cpu.Set(RegGicrBase, GicRedistributors + _cpu.Index * GicRedistributorBytes);
        _cpu.Commit();
        // (the processors after the first start suspended)
        if (_cpu.Get(RegActivity) != 0) _cpu.Set(RegActivity, 0);
        // (and CTR_EL0 is the engine's then: this host's says DIC, and a guest that read it here would make no IC IVAU at
        // all, which is what is to reach the other engines)
        _cpu.Set(RegSctlr, CachePoll != null ? SctlrValue & ~(SctlrUci | SctlrUct) : SctlrValue);
        _cpu.Set(RegTcr, TcrValue);
        _cpu.Set(RegMair, 0x04FF);
        _cpu.Set(RegTtbr0, Word(Ttbr0));
        _cpu.Set(RegTtbr1, _ownGpa + PhysicalL0At);
        _cpu.Set(RegVbar, Physical + _ownGpa + Arm64Shim.vectors);
        _cpu.Set(RegCpacr, 3UL << 20);                              // FP and AdvSIMD for both
        _cpu.Set(RegCntkctl, 0);                                    // (the guest's counter is the engine's to answer: its instructions, or the clock it was given)
        _cpu.Set(RegTpidrEl1, box);
        _cpu.Set(RegSpEl1, box + Scratch);
        _cpu.Set(RegPstate, El1);
        _cpu.Set(RegPc, Physical + _ownGpa + Arm64Shim.shim_start);
        _cpu.Commit();
        if (_stays)
        {
            _placement = Arm64Placement.Make(processors);
            _thread = new Thread(Stay) { IsBackground = true, Name = "Rulidot guest CPU (virtual machine)" };
            _thread.Start();
            long until = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (Volatile.Read(ref *(long*)(_box + State)) != Done)
            {
                if (_failure is { } failure) throw new InvalidOperationException(failure);
                if (Stopwatch.GetTimestamp() > until) throw new InvalidOperationException("the virtual machine of the guest's code did not start in 10 s");
                Thread.Sleep(0);
            }
        }
        else
        {
            byte* exit = _cpu.Run();                                // (as far as the loop, which finds no call)
            if (Call(exit) != CallPark) throw new InvalidOperationException("the virtual machine of the guest's code did not start");
            _cpu.Set(RegPc, *(ulong*)(exit + 24) + 4);
        }
        long frequency = (long)Word(Frequency);                     // (of CNTVCT_EL0, in a second)
        if (frequency <= 0) throw new InvalidOperationException("the virtual machine's counter says no frequency");
        Word(Tick) = (ulong)(_tick * frequency / 1_000_000);
        // (the counter's ticks as nanoseconds, in lowest terms: 625 for 12 at 19.2 MHz)
        long common = (long)System.Numerics.BigInteger.GreatestCommonDivisor(frequency, 1_000_000_000);
        Word(ClockDenominator) = (ulong)(frequency / common);
        Word(ClockNumerator) = (ulong)(1_000_000_000 / common);
    }

    // ---- the guest's counter where it is a clock: read in the machine ----

    // The box's words for it (Arm64Shim.asm, B_CLOCK*)
    private const int Clock = 0x2C0, ClockBias = 0x2C8, ClockDenominator = 0x2D0, ClockNumerator = 0x2D8, ClockRaw = 0x2E0, ClockReads = 0x2E8, ClockLast = 0x2F0;
    private const long AskCounter = 3 << 8;                         // (go_asked: the processor's counter, and none of the guest's code)
    private const int ClockSamples = 64;                            // at most, where the bias is found anew
    private const long ClockLook = 16, ClockGap = 1000;             // ms: how often the bias is looked at, and a time without a call after which it is found anew
    private const int ClockSoon = 16;                               // looks at the calls after that, in the latency mode

    private GuestClock? _clock;
    private bool _clockOn;
    private long _clockSeen, _leftAt, _clockFound, _clockLooks, _clockNearer;
    private int _clockSoon;

    /// <summary>
    /// The clock that the guest's counter is (CpuEngine.Clock: the kernel's, by the host's Stopwatch), which the guest
    /// reads all the time (the vDSO, at every clock_gettime); null: none, or one that the engine alone answers. A read
    /// left the machine for the engine, 25 to 40 µs in the efficiency mode, and a quarter of all that Android's start
    /// left it for. The shim answers it now, by the processor's own counter: the hardware's, as the host's Stopwatch
    /// is, less what the hypervisor takes off for the partition. What that is the host cannot ask, so it is found
    /// before the next call (<see cref="LookAtClock(long, long)"/>).
    /// </summary>
    public void SetClock(GuestClock? clock)
    {
        _clock = clock;
        _clockOn = clock is not null;
        Word(Clock) = 0;
        // (a clock that is set again may read less than before: a snapshot restored)
        Word(ClockLast) = 0;
        _clockSeen = 0;
        _clockSoon = 0;
    }

    /// <summary>Reads of the guest's counter that the shim answered.</summary>
    public long ClockReadsInMachine => (long)Word(ClockReads);

    /// <summary>
    /// Before a call: a look at what the shim has of the clock, every 16 ms of the system's ticks (which cost a read of
    /// memory), and at each of the first calls after it was found anew in the latency mode.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LookAtClock()
    {
        long now = Environment.TickCount64, since = now - _clockSeen;
        if (since >= ClockLook || _clockSoon != 0) LookAtClock(now, since);
    }

    /// <summary>
    /// What the clock reads where the processor's counter is zero (the bias), found or looked at again. The shim reads
    /// its counter and comes back at once (<see cref="SampleClock"/>), and the host has read its clock before and reads
    /// it after: the true bias lies between the two differences, which are as far apart as the read took. The shim is
    /// given the upper one, the least that was seen of it: the clock that it tells is then never behind the host's,
    /// which is the kernel's, and ahead by no more than the way back from the machine takes. Measured against the
    /// host's clock when a call came back: not ahead of that in the latency mode; in the efficiency mode ahead of it
    /// in one read of forty, by 0.1 µs as a rule and by 4 to 6 µs at the most. It must not be behind: the kernel's
    /// vDSO has the guest subtract what the kernel last read from what the guest reads.
    /// <para>
    /// A look is one more read: a lesser upper difference is taken, and a lower one above what the shim has says that
    /// the counter is not where it was by the host's clock, so the bias is found anew. So it is after a second
    /// without a call: the host may have slept meanwhile (the system's tick count goes on then, and the hypervisor is
    /// not known to have the partition's counter do so). The reads after a rest take a hundred times as long as
    /// others, for milliseconds (the threads' cores have to wake): those go on until one is as quick as a call is.
    /// What they leave, the next calls bring nearer: looks at each of them in the latency mode, where a look is
    /// half a microsecond, and <see cref="ClockLeft"/> in the efficiency mode.
    /// </para>
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LookAtClock(long now, long since)
    {
        _clockSeen = now;
        GuestClock clock = _clock!.Value;
        if (since < ClockGap && Word(Clock) != 0)
        {
            if (_clockSoon != 0) _clockSoon--;
            _clockLooks++;
            (long least, long most) = SampleClock(clock);
            long has = (long)Word(ClockBias);
            if (least <= has)
            {
                if (most + ClockTick < has) Word(ClockBias) = (ulong)(most + ClockTick);
                return;
            }
        }
        long found = long.MaxValue, quick = _stays ? 2_000 : 60_000;
        for (int i = 0; i < ClockSamples; i++)
        {
            (long least, long most) = SampleClock(clock);
            found = Math.Min(found, most);
            if (i >= 3 && most - least <= quick) break;
        }
        Word(ClockBias) = (ulong)(found + ClockTick);
        Volatile.Write(ref Word(Clock), 1);
        _clockSoon = _stays ? ClockSoon : 0;
        _clockFound++;
    }

    // (the host's clock reads the start of its tick, of 100 ns on Windows: a tick more, and the shim's is not behind)
    private static readonly long ClockTick = GuestClock.Nanoseconds(1) + 1;

    /// <summary>The clock less the processor's counter as nanoseconds, by the host's clock before the counter was read and after.</summary>
    private (long Least, long Most) SampleClock(GuestClock clock)
    {
        long before = Stopwatch.GetTimestamp(), after;
        if (_stays)
        {
            Ask(Go | AskCounter, null);
            after = Stopwatch.GetTimestamp();
        }
        else
        {
            Enter(Go | AskCounter);
            after = _leftAt;
        }
        long counted = Counted(Word(ClockRaw));
        return (GuestClock.Nanoseconds(before - clock.Start) + clock.Offset - counted, GuestClock.Nanoseconds(after - clock.Start) + clock.Offset - counted);
    }

    /// <summary>
    /// The efficiency mode, after every call: the host's clock as the machine was left (56 ns to read, where leaving
    /// takes 25 µs and more) against the counter that the shim read last, for the guest or for a look. That read was
    /// before, so the difference is an upper one too, and a lesser one is taken: a call that comes back just after the
    /// guest has read its clock is as near as can be told, and nearer than a look, whose exit takes up to 8 µs longer
    /// than one after the guest's code (measured). With these the clock that the guest has read is not ahead of the
    /// host's once the host runs again, which is when the kernel reads its own. (The latency mode has no clock read
    /// for a call: a look there is as near as a call.)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClockLeft()
    {
        if (Word(Clock) == 0) return;
        GuestClock clock = _clock.GetValueOrDefault();
        long most = GuestClock.Nanoseconds(_leftAt - clock.Start) + clock.Offset - Counted(Word(ClockRaw)) + ClockTick;
        if (most < (long)Word(ClockBias))
        {
            Word(ClockBias) = (ulong)most;
            _clockNearer++;
        }
    }

    /// <summary>The counter's ticks as nanoseconds, as the shim computes them.</summary>
    private long Counted(ulong counter)
    {
        ulong denominator = Word(ClockDenominator), numerator = Word(ClockNumerator);
        (ulong whole, ulong rest) = Math.DivRem(counter, denominator);
        return (long)(whole * numerator + rest * numerator / denominator);
    }

    /// <summary>
    /// What the engine reads of the clock (a stretch on its own code, the interpreter), given the host's: no less than
    /// that, and more than the last read in the machine, which may be ahead of it (<see cref="LookAtClock(long, long)"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Later(long clock)
    {
        if (!_clockOn) return (ulong)clock;
        ulong last = Word(ClockLast) + 1, value = (ulong)clock > last ? (ulong)clock : last;
        Word(ClockLast) = value;
        return value;
    }

    private ref ulong Word(int at) => ref *(ulong*)(_box + at);

    /// <summary>The host's address of a page of this processor's tables.</summary>
    private ulong* Table(ulong gpa) => (ulong*)(_pool + (gpa - _poolGpa));

    // ---- what stage 2 has ----

    /// <summary>
    /// Gives the hypervisor a range of guest-physical memory before the guest touches it. A page that it has not been
    /// given costs 17 µs at its first access, with no exit to tell of it, and 1 µs in a range of sixteen or more.
    /// Where that is refused (memory of the kernel's that is only reserved) nothing is lost but that time.
    /// </summary>
    private void Populate(ulong gpa, ulong bytes)
    {
        ulong* range = stackalloc ulong[2] { gpa, bytes };
        uint* how = stackalloc uint[2] { 0, 1 };                    // WHV_ADVISE_GPA_RANGE_POPULATE: no flags, for writes
        WHvAdviseGpaRange(_cpu.Partition, range, 1, 0, how, 8);
    }

    private void GiveTables(ulong upTo)
    {
        Populate(_poolGpa + _poolGiven, upTo - _poolGiven);
        _poolGiven = upTo;
    }

    // ---- the guest's address space ----

    /// <summary>Another address space is the guest's: the kernel's tables for it, by their physical address, and where physical address 0 is.</summary>
    public void Space(ulong root, ulong physicalBase)
    {
        _spaces++;
        ulong phys = _memoryGpa + physicalBase;
        _limit = _memoryBytes - physicalBase;
        Word(KernelPhys) = Physical + phys;
        Word(KernelTable) = Physical + phys + root;
        Word(KernelLimit) = _limit;
        Word(KernelDescriptor) = phys | Valid | TableOrPage | Normal | Shareable | Accessed | NotGlobal | NotAtEl1;
        Clear();
    }

    /// <summary>Nothing that is known of the guest's pages is right any more.</summary>
    public void Clear()
    {
        if (_used) Empty();
    }

    /// <summary>
    /// The tables from the start, under an ASID that the TLB has nothing of: a processor's ASIDs are its own (the CPUs of
    /// a machine are processors of one partition, and their tables differ), and when it has had them all its TLB is
    /// emptied.
    /// </summary>
    private void Empty()
    {
        // (as many of the tables' pages as the last address space took are there for the next)
        ulong taken = Word(NextTable) == 0 ? 0 : Word(NextTable) - _poolGpa;
        if (taken + PoolStep / 2 > _poolGiven && _poolGiven < PoolBytes) GiveTables(_poolGiven + PoolStep);
        if (++_asid >= 1 << 12) { _asid = 1; _flushAll = true; }
        _root = _poolGpa;
        NativeMemory.Clear(Table(_root), 4096);
        Word(Ttbr0) = (ulong)(_asid << 4 | _cpu.Index) << 48 | _root;
        Word(NextTable) = _poolGpa + 4096;
        Word(LastTable) = _poolGpa + PoolBytes;
        _flushCount = 0;                                            // (of the ASID before)
        _used = false;
    }

    /// <summary>The kernel has changed its entries for [start, end): the machine's go, and are made again when the guest asks for the pages.</summary>
    public void Flush(ulong start, ulong end)
    {
        if (!_used || end <= start) return;
        _flushes++;
        ulong asid = Word(Ttbr0) & 0xFFFF_0000_0000_0000;
        end = Math.Min(end, 1UL << 48);
        for (ulong va = start & ~0xFFFUL; va < end;)
        {
            ulong table = _root;
            int level = 0;
            for (; level < 3; level++)
            {
                ulong entry = Table(table)[(va >> (39 - 9 * level)) & 511];
                if ((entry & Valid) == 0) break;
                table = entry & AddressBits;
            }
            if (level < 3)
            {
                // Nothing of 512 GiB, 1 GiB or 2 MiB
                ulong span = 1UL << (39 - 9 * level);
                va = (va & ~(span - 1)) + span;
                continue;
            }
            ulong* entries = Table(table);
            ulong stop = Math.Min(end, (va & ~0x1F_FFFFUL) + 0x20_0000);
            for (; va < stop; va += 4096)
            {
                ref ulong entry = ref entries[(va >> 12) & 511];
                if ((entry & Valid) == 0) continue;
                entry = 0;
                _flushedPages++;
                if (_flushCount < FlushMost) ((ulong*)(_box + FlushList))[_flushCount++] = asid | va >> 12;
                else _flushAll = true;
            }
        }
    }

    // ---- calls ----

    private readonly long _instructionsInTick;

    /// <summary>ESR_EL1 and FAR_EL1 of the last stop, if it was none for a system call.</summary>
    public ulong Syndrome => Word(Esr);
    public ulong Address => Word(Far);

    /// <summary>
    /// Runs the guest's code from the registers at regs (struct kw_regs, in the kernel's memory) until something of its
    /// own ends it, or the tick of the timer that is nearest to a budget of instructions, or the next one when an
    /// interrupt waits; the registers are there again then.
    /// </summary>
    /// <param name="pending">The word by which an interrupt waits for the guest's CPU; null: none does.</param>
    /// <param name="ran">
    /// The instructions that the guest's code is said to have run: as many as a tick is for each that came while it ran
    /// (or while the kernel ran before it, whose tick waits for it), and one where none did.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Reason Run(ulong* regs, uint* pending, long budget, out long ran)
    {
        _entries++;
        if (_clockOn) LookAtClock();
        if (regs != _regsAsked)
        {
            _regsAsked = regs;
            Word(Regs) = Physical + _memoryGpa + (ulong)((byte*)regs - _memory);
        }
        if (pending != _pendingAsked)
        {
            _pendingAsked = pending;
            Word(IrqWord) = pending == null ? 0 : Physical + _memoryGpa + (ulong)((byte*)pending - _memory);
        }
        // (the tick that is nearest to the budget's end)
        long left = Math.Max(1, (budget + _instructionsInTick / 2) / _instructionsInTick), seen = 0;
        ulong pc = regs[32];
        int still = 0;
        while (true)
        {
            if ((ulong)left != _sliceAsked) Word(Slice) = _sliceAsked = (ulong)left;
            long go = Go;
            if (_flushAll) go |= 1 << 8;
            else if (_flushCount != 0)
            {
                go |= 2 << 8;
                Word(FlushPages) = (ulong)_flushCount;
            }
            _flushAll = false;
            _flushCount = 0;
            _used = true;
            _calls++;
            long done = _stays ? Ask(go, pending) : Enter(go);
            if (_clockOn && !_stays) ClockLeft();
            var reason = (Reason)(done >> 8 & 0xFF);
            long ticks = done >> 16;
            if (ticks != 0)
            {
                seen += ticks;
                left = Math.Max(1, left - ticks);
                _placement?.Ticked(ticks);
            }
            switch (reason)
            {
                case Reason.Populate:
                    GiveChunk(Word(Far) >> ChunkShift);
                    continue;
                case Reason.Tables:
                    _tablesFull++;
                    Empty();
                    continue;
                case Reason.Syscall: _syscalls++; break;
                case Reason.Fault: _faults++; break;
                case Reason.Other: _others++; break;
                default:
                    // A slice that has not come to its first instruction goes on, and what it has seen is none of the
                    // guest's: the ticks have come while that was brought in, or before the guest's code was there at
                    // all. (A loop that happens to be where it began gets a tick more, and one that stays there ends
                    // all the same)
                    if (regs[32] == pc && still < 3 && (pending == null || *pending == 0))
                    {
                        still++;
                        seen = 0;
                        continue;
                    }
                    _slices++;
                    break;
            }
            ran = Math.Max(1, seen * _instructionsInTick);
            return reason;
        }
    }

    /// <summary>64 KiB of the guest's physical memory, which a page that it uses now is in, for stage 2.</summary>
    private void GiveChunk(ulong chunk)
    {
        _populated++;
        ulong at = chunk << ChunkShift, bytes = Math.Min(1UL << ChunkShift, _limit - at);
        Populate(Word(KernelPhys) - Physical + at, bytes);
        _own[PopulatedAt + chunk] = 1;
    }

    /// <summary>The latency mode: the processor, which waits in the machine, is told by the word, and its answer waited for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long Ask(long go, uint* pending)
    {
        if (!t_highQos) HighQos();
        _placement?.Here();
        long* state = (long*)(_box + State);
        Volatile.Write(ref *state, go);
        // (each side writes its word and then reads the other's, with a barrier between: one of them sees the other)
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _parked) != 0) _wake.Set();
        bool called = false;
        for (int spun = 1; ; spun++)
        {
            long done = Volatile.Read(ref *state);
            if ((done & 0xFF) == Done) return done;
            if (!called && pending != null && Volatile.Read(ref *pending) != 0)
            {
                called = true;
                CallBack();
            }
            if (spun % 1024 == 0 && Wait(spun)) spun = 0;
            if (ArmBase.IsSupported) ArmBase.Yield();
        }
    }

    private long _waitUntil;

    /// <summary>The guest's code runs for longer than a call: whether it failed is looked at, and after a time the thread sleeps. True: it has slept.</summary>
    private bool Wait(int spun)
    {
        if (_failure is { } failure) throw new InvalidOperationException(failure);
        long now = Stopwatch.GetTimestamp();
        if (spun == 1024) _waitUntil = s_spin < 0 ? long.MaxValue : now + s_spin * Stopwatch.Frequency / 1_000_000;
        // (another thread that is for this core alone goes first: it may be the one that is waited for)
        if (now < _waitUntil) { Thread.Yield(); return false; }
        int* sleeps = (int*)(_box + HostSleeps);
        Volatile.Write(ref *sleeps, 1);
        Interlocked.MemoryBarrier();
        if ((Volatile.Read(ref *(long*)(_box + State)) & 0xFF) != Done && _failure is null)
        {
            _hostSleeps++;
            _hostWake.WaitOne();
        }
        Volatile.Write(ref *sleeps, 0);
        return true;
    }

    /// <summary>An interrupt waits for the guest's CPU: its processor is called out of the guest's code, by the SPI that is its own.</summary>
    private void CallBack()
    {
        _kicks++;
        var interrupt = new InterruptControl { Control = 1UL << 34, RequestedVector = FirstSpi + _cpu.Index }; // (fixed, asserted)
        if (WHvRequestInterrupt(_cpu.Partition, &interrupt, (uint)sizeof(InterruptControl)) < 0) return; // (the slice's ticks see the word)
        interrupt.Control = 0;
        WHvRequestInterrupt(_cpu.Partition, &interrupt, (uint)sizeof(InterruptControl));
    }

    /// <summary>The processor's thread in the latency mode: it runs the processor, and sleeps while that has no call for long.</summary>
    private void Stay()
    {
        HighQos();
        _placement?.Processor();
        long* state = (long*)(_box + State);
        try
        {
            while (!_quit)
            {
                byte* exit = _cpu.Run();
                ulong call = Call(exit);
                if (call == CallWake) _hostWake.Set();
                else if (call == CallPark)
                {
                    // (its next run starts behind the HVC, and is told so before the thread sleeps: that takes 12 µs)
                    _cpu.Set(RegPc, *(ulong*)(exit + 24) + 4);
                    _cpu.Commit();
                    _parks++;
                    Volatile.Write(ref _parked, 1);
                    Interlocked.MemoryBarrier();
                    if ((Volatile.Read(ref *state) & 0xFF) != Go && !_quit) _wake.Wait();
                    _wake.Reset();
                    Volatile.Write(ref _parked, 0);
                    continue;
                }
                else if (call == 0) continue;                       // (a cancel)
                _cpu.Set(RegPc, *(ulong*)(exit + 24) + 4);
            }
        }
        catch (InvalidOperationException e)
        {
            _failure = e.Message;
            _hostWake.Set();
        }
    }

    /// <summary>The efficiency mode: the processor runs on this thread until it has done the call.</summary>
    private long Enter(long go)
    {
        Volatile.Write(ref *(long*)(_box + State), go);
        int strays = 0;
        while (true)
        {
            byte* exit = _cpu.Run();
            if (_clockOn) _leftAt = Stopwatch.GetTimestamp();       // (for the clock, before anything else takes time)
            // (a store into a page that the engine has made code of: Arm64Machine.Watch.cs)
            if (*(uint*)exit is 0x80000000 or 0x80000001 && Written(exit, ref strays)) continue;
            ulong call = Call(exit);
            if (call == 0) continue;
            _cpu.Set(RegPc, *(ulong*)(exit + 24) + 4);
            if (call == CallWake) return Volatile.Read(ref *(long*)(_box + State));
        }
    }

    /// <summary>What the shim says by an exit (Arm64Shim.asm, H_*); 0: the run was cancelled. Anything else is a failure.</summary>
    private ulong Call(byte* exit)
    {
        // WHV_RUN_VP_EXIT_CONTEXT on Arm64: the reason; the pc at 24; for a hypercall its immediate at 40 and X0 at 48
        uint reason = *(uint*)exit;
        if (reason == 0xFFFFFFFF) return 0;                         // WHvRunVpExitReasonCanceled
        ulong pc = *(ulong*)(exit + 24);
        if (reason == 0x80000050 && *(ushort*)(exit + 40) == 1 && *(ulong*)(exit + 48) is var x0 and (CallPark or CallWake)) return x0;
        if (reason == 0x80000050)
            throw new InvalidOperationException($"the virtual machine of the guest's code: exception {Word(Bad)} at EL1, ESR {Word(Bad + 8):x} at {Where(Word(Bad + 16))}, FAR {Word(Bad + 24):x}, SPSR {Word(Bad + 32):x}");
        string access = reason is 0x80000000 or 0x80000001 ? $", an access of {*(ulong*)(exit + 64):x} (at {*(ulong*)(exit + 56):x})" : "";
        throw new InvalidOperationException($"the virtual machine of the guest's code: exit {reason:x} at {Where(pc)}{access}");
    }

    private string Where(ulong pc)
    {
        ulong shim = Physical + _ownGpa;
        if (pc < shim || pc >= shim + (ulong)Arm64Shim.Code.Length) return $"{pc:x}";
        int offset = (int)(pc - shim);
        var (at, name) = Arm64Shim.Labels.Last(l => l.Offset <= offset);
        return $"{name}+{offset - at:x}";
    }

    [ThreadStatic] private static bool t_highQos;

    private static void HighQos()
    {
        if (t_highQos || !s_highQos) return;
        t_highQos = true;
        uint* state = stackalloc uint[3] { 1, 1, 0 };               // THREAD_POWER_THROTTLING_STATE: version 1, the execution speed, not throttled
        SetThreadInformation(GetCurrentThread(), 3, state, 12);     // ThreadPowerThrottling
    }

    public string Report() =>
        $"[host] cpu: the guest's code ran unchanged in a virtual machine of the Windows Hypervisor Platform (processor {_cpu.Index}, {(_stays ? "latency" : "efficiency")}): {_calls:N0} calls, " +
        $"{_syscalls:N0} system calls, {_faults:N0} faults of the kernel's, {_slices:N0} ends of slices, {_others:N0} other exceptions, {_populated:N0} times 64 KiB given to stage 2, {_tablesFull:N0} times no room for tables; " +
        $"in the machine {Word(Fills):N0} faults answered, {Word(Around):N0} pages mapped beside them, {Word(TablesMade):N0} tables, {Word(TicksSeen):N0} ticks; " +
        $"{_spaces:N0} address spaces taken, {_flushes:N0} flushes of {_flushedPages:N0} pages; {_kicks:N0} calls back, {(_placement is null ? "" : _placement + ", ")}{_parks:N0} times out of the machine for want of calls, {_hostSleeps:N0} sleeps of the kernel's thread; " +
        $"{_cpu.Runs:N0} runs of the platform's" +
        (_clockOn ? $"; {Word(ClockReads):N0} reads of the clock answered in the machine, by what the counter is to the host's clock, found {_clockFound:N0} times, looked at {_clockLooks:N0} times and brought nearer {_clockNearer:N0} times as the machine was left" : "");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_thread is not null)
        {
            _quit = true;
            _wake.Set();
            // (a cancel ends the run that is on, or the next one: again until the thread has seen it)
            while (!_thread.Join(1)) _cpu.Cancel();
        }
        _placement?.Dispose();
        _cpu.Dispose();
        if (_own != null) VirtualFree((nint)_own, 0, MemRelease);
        _wake.Dispose();
        _hostWake.Dispose();
    }

    // ---- the platform's API and the host's ----

    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04;

    /// <summary>WHV_INTERRUPT_CONTROL on Arm64: the INTID is RequestedVector; asserted is bit 34 of Control.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct InterruptControl
    {
        public ulong TargetPartition, Control, DestinationAddress;
        public uint RequestedVector, Reserved;
    }

    private const string Platform = "WinHvPlatform.dll";
    [LibraryImport(Platform)] private static partial int WHvRequestInterrupt(nint partition, InterruptControl* interrupt, uint size);
    [LibraryImport(Platform)] private static partial int WHvAdviseGpaRange(nint partition, ulong* ranges, uint count, uint advice, void* buffer, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int VirtualFree(nint address, nuint size, uint type);
    [LibraryImport("kernel32")] private static partial int FlushInstructionCache(nint process, void* address, nuint size);
    [LibraryImport("kernel32")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
    [LibraryImport("kernel32")] private static partial int SetThreadInformation(nint thread, int kind, void* information, uint size);
}
