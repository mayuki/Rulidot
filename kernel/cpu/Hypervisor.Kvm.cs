// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;

namespace Rulidot.GuestCpu;

/// <summary>
/// The machine of KVM (<see cref="Hypervisor"/>): a VM of /dev/kvm, with a virtual processor for each of the
/// machine's CPUs (<see cref="KvmProcessor"/>, KVM's calls), on Linux on x64.
/// </summary>
/// <remarks>
/// <para>
/// KVM differs from the Windows Hypervisor Platform where the machine meets the host:
/// </para>
/// <list type="bullet">
/// <item>An exception in the machine is the machine's: KVM delivers it by the machine's IDT and tells the host
/// nothing (an exception it cannot deliver shuts the machine down). So calls and page faults always go by the
/// mailbox (Hypervisor.Mailbox.cs), whose loop and handler run at CPL 0; with exits (not
/// <see cref="Hypervisor.Spinning"/>, the efficiency mode) the processor runs on the host's thread, and the machine
/// tells it of every call's end and every page fault by an exit (the OUT of the host's wakeup, which it always makes
/// then). The host reads and writes no register per call: what a call is and what it did is in the mailbox. A
/// general protection fault (an access at a guest address of more than 48 bits) goes to the page fault's handler,
/// marked; the other exceptions have handlers that write which it was to the mailbox and halt.</item>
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
    // struct kvm_regs, kvm_sregs, kvm_xcrs (x86-64)
    private const int RegsSize = 144, SregsSize = 312, XcrsSize = 392;

    /// <summary>
    /// A virtual processor of the engine's: the one it was given (the first), or, with exits where a change of the
    /// thread that runs one is costly (<see cref="PerThread"/>), one for each thread that runs the engine.
    /// </summary>
    private sealed class Lane(KvmProcessor cpu)
    {
        public KvmProcessor Cpu { get; } = cpu;
        /// <summary>The thread that it is the lane of (0: none yet).</summary>
        public int Thread;
        /// <summary>How many flushes had been asked for (<see cref="Hypervisor._flushesAsked"/>) when it last flushed its TLB.</summary>
        public long Flushed = -1;
        public long Used;
    }

    // The lane that runs now (the first, but with lanes), the lanes by their threads, all of them (the first first)
    private Lane _lane;
    private readonly Dictionary<int, Lane> _lanes = [];
    private readonly List<Lane> _allLanes = [];
    private readonly object[] _share;
    private readonly int _processors;
    private long _laneClock;
    private bool _noMoreVcpus;
    public long Interrupted;
    public int LaneTakeovers;
    // (lanes beyond these: the one used longest ago goes to the next thread, at the cost of one grace period)
    private const int MaxLanes = 32;

    /// <summary>
    /// With exits, a virtual processor for each thread that runs the engine (its lane), and so each run always by the
    /// same thread: KVM before Linux 6.13 waits for a grace period of RCU (<see cref="KvmProcessor.ThreadChangeWaits"/>)
    /// whenever a virtual processor is run by another thread than the last, and the threads that run the engine are
    /// the kernel's tasks', which change with the guest's tasks. A thread's lane flushes its TLB before it runs if a
    /// flush was asked for since it last did. RULIDOT_CPU_KVM_LANES=1 or 0 says so either way.
    /// </summary>
    internal static bool PerThread { get; } = Setting("_LANES") switch
    {
        "1" => true,
        "0" => false,
        _ => KvmProcessor.ThreadChangeWaits,
    };

    /// <summary>With exits, the mailbox serves calls and page faults just the same (the exceptions are the machine's own).</summary>
    public override bool Mailbox => true;

    /// <inheritdoc cref="Hypervisor.Create"/>
    public KvmHypervisor(bool spin, object[]? share, int processors) : base(spin)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"KVM is not available: {why}");
        _share = share ?? KvmProcessor.NewShare();
        _processors = processors;
        _lane = new Lane(new KvmProcessor(_share, processors));
        _allLanes.Add(_lane);
        Open();
    }

    private KvmProcessor First => _allLanes[0].Cpu;

    public override ulong GpaOf(void* host) => First.GpaOf(host);
    protected override (nint Start, nint End, ulong Gpa) RangeOf(void* host) => First.RangeOf(host);
    public override void Private(void* host, nuint bytes) => First.Private(host, bytes);

    public override uint Processor => First.Index;
    public override long Runs => _allLanes.Sum(lane => lane.Cpu.Runs);
    public override long Ticks => _allLanes.Sum(lane => lane.Cpu.Ticks);
    protected override int Reservations => First.Reservations;

    // (the lanes beyond the first go back to the VM before it, for the machine's next engines' lanes; the VM goes with
    // the last of its processors)
    protected override void DisposeProcessor()
    {
        for (int i = _allLanes.Count - 1; i >= 0; i--) _allLanes[i].Cpu.Dispose();
    }

    protected override void StartProcessor()
    {
        Start(First);
        // With exits the machine always wakes the host (an exit) when a call is done or faults: the host waits
        // in KVM_RUN then. And whatever the processor knew of another engine's tables goes before the first call.
        *(int*)(_box + BoxHostSleeps) = Spinning ? 0 : 1;
        FlushLater();
    }

    /// <summary>A virtual processor's registers: at the loop in this engine's own page, with its tables.</summary>
    private void Start(KvmProcessor cpu)
    {
        // (a processor that another engine ran: the I/O it left the host at is completed before its registers change)
        if (cpu.Reused) cpu.Settle();

        // 64-bit mode at CPL 0, with no interrupts: the GDT's segments, the IDT of the machine's own page, the page tables
        byte* s = stackalloc byte[SregsSize];
        KvmProcessor.Check(cpu.Ioctl(KvmProcessor.GetSregs, s), "KVM_GET_SREGS");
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
        KvmProcessor.Check(cpu.Ioctl(KvmProcessor.SetSregs, s), "KVM_SET_SREGS");

        // At the loop, with RBX at the mailbox (the loop takes its stack from a call)
        byte* r = stackalloc byte[RegsSize];
        new Span<byte>(r, RegsSize).Clear();
        *(ulong*)(r + 8) = (ulong)_box;                                 // RBX
        *(ulong*)(r + 48) = (ulong)_box + 4096;                         // RSP
        *(ulong*)(r + 128) = _loop;                                     // RIP
        *(ulong*)(r + 136) = 0x2;                                       // RFLAGS: no interrupts
        KvmProcessor.Check(cpu.Ioctl(KvmProcessor.SetRegs, r), "KVM_SET_REGS");

        if (KvmProcessor.HasXcrs)
        {
            // XCR0: x87, SSE, AVX
            byte* x = stackalloc byte[XcrsSize];
            new Span<byte>(x, XcrsSize).Clear();
            *(uint*)x = 1;
            *(ulong*)(x + 16) = 7;
            KvmProcessor.Check(cpu.Ioctl(KvmProcessor.SetXcrs, x), "KVM_SET_XCRS");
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
        KvmProcessor cpu;
        try
        {
            cpu = new KvmProcessor(_share, _processors, extra: true);
        }
        catch (InvalidOperationException)
        {
            _noMoreVcpus = true;
            return null;
        }
        var lane = new Lane(cpu);
        _allLanes.Add(lane);
        Start(cpu);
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
        KvmProcessor cpu = _lane.Cpu;
        int errno = cpu.Run();
        if (errno != 0)
        {
            if (errno is KvmProcessor.Eintr or KvmProcessor.Eagain)
            {
                Interrupted++;
                return Stop.Interrupted;
            }
            return Fail($"KVM_RUN failed (errno {errno}{(errno == KvmProcessor.Efault ? ": the machine reached memory of the host's that is not there" : "")})");
        }
        byte* run = cpu.Exit;
        uint reason = *(uint*)(run + KvmProcessor.RunExitReason);
        byte* data = run + KvmProcessor.RunData;
        switch (reason)
        {
            // (KVM leaves RIP at the OUT and goes on behind it when it runs next, unless RIP is set meanwhile)
            case KvmProcessor.ExitIo when data[0] == 1 && *(ushort*)(data + 2) is PortPark or PortWake:
                IoExits++;
                return *(ushort*)(data + 2) == PortPark ? Stop.Park : Stop.Wake;
            case KvmProcessor.ExitIntr:
                Interrupted++;
                return Stop.Interrupted;
            case KvmProcessor.ExitHlt:
                return Stop.Halted;
            case KvmProcessor.ExitShutdown:
                return Fail("the machine shut down (an exception it could not take, as a fault on its own stack)");
            case KvmProcessor.ExitFailEntry:
                return Fail($"the processor did not enter the machine (reason {*(ulong*)data:x})");
            case KvmProcessor.ExitInternalError:
                return Fail($"KVM's internal error {*(uint*)data}");
            case KvmProcessor.ExitMmio:
                return Fail($"an access to guest-physical {*(ulong*)data:x}, where the machine has no memory");
            case KvmProcessor.ExitMemoryFault:
                return Fail($"an access to guest-physical {*(ulong*)(data + 8):x}, which KVM could not give memory of the host's");
            case KvmProcessor.ExitIo:
                return Fail($"an I/O exit at port {*(ushort*)(data + 2):x}");
            default:
                return Fail($"exit {reason}");
        }

        Stop Fail(string what)
        {
            byte* r = stackalloc byte[RegsSize];
            _failureRip = cpu.Ioctl(KvmProcessor.GetRegs, r) == 0 ? *(ulong*)(r + 128) : 0;
            _failure = $"{what} at {_failureRip:x}";
            return Stop.Failed;
        }
    }

    // (a thread that waits in the machine's loop parks by itself within some hundred microseconds; one that waits for
    // the host's word on a page fault is sent to the HLT by Hypervisor.StopSpinning)

    /// <summary>
    /// The first logical processor of each of the host's cores (<see cref="KvmProcessor.FirstOfEachCore"/>); null: not
    /// known. The machine's threads keep to them, as WhpHypervisor's do. RULIDOT_CPU_KVM_CORES=0: anywhere.
    /// </summary>
    private static readonly byte[]? s_firstOfEachCore = Setting("_CORES") == "0" ? null : KvmProcessor.FirstOfEachCore();

    protected override void KeepToCores()
    {
        if (s_firstOfEachCore is not null) KvmProcessor.KeepThreadTo(s_firstOfEachCore);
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
            if (lane.Cpu.Statistics() is { } of)
                foreach ((string name, ulong value) in of) processors[name] = processors.GetValueOrDefault(name) + value;
        Dictionary<string, ulong>? vm = First.VmStatistics();
        if (processors.Count == 0 && vm is null) return null;
        static string List(Dictionary<string, ulong> counts)
            => string.Join(", ", counts.Where(c => c.Value != 0).Select(c => $"{c.Key} {c.Value:N0}"));
        return $"[host] cpu: KVM's own counts: of the virtual processors {List(processors)}; of the VM {(vm is null ? "none" : List(vm))}";
    }

    protected override string ReportPlatform()
    {
        long changes = _allLanes.Sum(lane => lane.Cpu.ThreadChanges), changeTicks = _allLanes.Sum(lane => lane.Cpu.ThreadChangeTicks);
        return $"; {Interrupted:N0} runs cut short (signals), a processor run by another thread than the time before {changes:N0} times (those runs: {Stopwatch.GetElapsedTime(0, changeTicks).TotalMilliseconds:F0} ms)"
            + (PerThread && !Spinning ? $", {_allLanes.Count} virtual processors, one for each thread that ran the engine ({LaneTakeovers:N0} times one taken over by another thread)" : "")
            + $", {First.Slots} memory slots in the machine";
    }
}
