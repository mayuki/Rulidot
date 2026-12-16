using System.Diagnostics;
using static WhpArm64.Machine;
using static WhpArm64.Native;

namespace WhpArm64;

/// <summary>A virtual processor of a <see cref="Machine"/>: its mailbox, its registers and its runs to an exit.</summary>
internal sealed unsafe class Vcpu : IDisposable
{
    public readonly uint Index;
    public readonly ulong* Mailbox;
    private readonly Machine _m;
    private readonly ulong _el1StackTop;
    private readonly byte* _exit;

    private long _deadline;
    private volatile bool _timedOut;
    private volatile bool _disposed;

    public Vcpu(Machine m, uint index)
    {
        _m = m;
        Index = index;
        ulong mailbox = MailboxOff + index * 0x1000UL;
        Mailbox = (ulong*)(m.Ram + mailbox);
        Mailbox[Mb.DoneVa] = DoneGpa;
        Mailbox[Mb.ExitVa] = ExitGpa;
        Mailbox[Mb.ReportVa] = ReportGpa;
        Mailbox[Mb.GicdVa] = GicdGpa;
        Mailbox[Mb.GicrVa] = GicrGpa + index * GicrSize;
        Mailbox[Mb.FBase] = RamGpa + FaultOff;
        Mailbox[Mb.FSize] = FaultSize;
        Mailbox[Mb.FL3] = m.LeafVa(RamGpa + FaultOff);
        Mailbox[Mb.FAttr] = FaultPage;
        _el1StackTop = RamGpa + El1StackTopOff - index * StackSize;

        Check(WHvCreateVirtualProcessor(m.Partition, index, 0), "WHvCreateVirtualProcessor");
        _exit = (byte*)VirtualAlloc(null, 4096, MemCommit | MemReserve, PageReadWrite);
        string who = index == 0 ? "" : $"processor {index}: ";
        if (m.GicConfigured)
        {
            int hr = TrySet((GicrBaseGpa, GicrGpa + index * GicrSize));
            if (hr < 0) m.Notes.Add($"{who}GicrBaseGpa refused: 0x{hr:x8}");
        }
        ulong activity = TryGet(InternalActivityState, out int ahr);
        if (ahr < 0) m.Notes.Add($"{who}InternalActivityState unreadable: 0x{ahr:x8}");
        else if (activity != 0)
        {
            m.Notes.Add($"{who}the processor started suspended (InternalActivityState 0x{activity:x}): cleared");
            Set((InternalActivityState, 0));
        }
        Set((SctlrEl1, Sctlr), (TcrEl1, Tcr), (MairEl1, Mair), (Ttbr0El1, m.Root), (Ttbr1El1, 0),
            (VbarEl1, RamGpa + Guest.vectors), (CpacrEl1, 3UL << 20), (CntkctlEl1, 2),
            (TpidrEl1, RamGpa + mailbox), (SpEl0, RamGpa + El0StackTopOff - index * StackSize), (SpEl1, _el1StackTop),
            (Pstate, El1h));
        new Thread(Watch) { IsBackground = true, Name = "watchdog" }.Start();
    }

    // ---------------------------------------------------------------------------------------------------------
    // Registers

    public void Set(params (uint Name, ulong Value)[] regs)
    {
        int hr = TrySet(regs);
        Check(hr, "WHvSetVirtualProcessorRegisters " + string.Join(' ', regs.Select(r => r.Name.ToString("x"))));
    }

    public int TrySet(params (uint Name, ulong Value)[] regs)
    {
        uint* names = stackalloc uint[regs.Length];
        ulong* values = stackalloc ulong[regs.Length * 2];
        for (int i = 0; i < regs.Length; i++)
        {
            names[i] = regs[i].Name;
            values[2 * i] = regs[i].Value;
            values[2 * i + 1] = 0;
        }
        return WHvSetVirtualProcessorRegisters(_m.Partition, Index, names, (uint)regs.Length, values);
    }

    public ulong Get(uint name)
    {
        ulong v = TryGet(name, out int hr);
        Check(hr, $"WHvGetVirtualProcessorRegisters {name:x}");
        return v;
    }

    public ulong TryGet(uint name, out int hr)
    {
        ulong* value = stackalloc ulong[2];
        hr = WHvGetVirtualProcessorRegisters(_m.Partition, Index, &name, 1, value);
        return value[0];
    }

    /// <summary>The one register write an exit needs to step over an instruction.</summary>
    public void SetPc(ulong pc)
    {
        uint name = Pc;
        ulong* value = stackalloc ulong[2];
        value[0] = pc;
        value[1] = 0;
        Check(WHvSetVirtualProcessorRegisters(_m.Partition, Index, &name, 1, value), "set PC");
    }

    /// <summary>Starts an entry point of guest.asm at EL1 with X0-X3.</summary>
    public void Start(int entry, ulong x0 = 0, ulong x1 = 0, ulong x2 = 0, ulong x3 = 0) =>
        Set((Pc, RamGpa + (ulong)entry), (Pstate, El1h), (SpEl1, _el1StackTop), (X0, x0), (X0 + 1, x1),
            (X0 + 2, x2), (X0 + 3, x3));

    // ---------------------------------------------------------------------------------------------------------
    // Runs

    public readonly record struct Exit(uint Reason, ulong Pc, ulong Cpsr, ulong Gpa, ulong Gva, ulong Syndrome,
        byte Access, ushort Immediate, ulong X0, ulong X1, ulong X2)
    {
        public bool IsMemory => Reason is ExitUnmappedGpa or ExitGpaIntercept;
    }

    public Exit Run()
    {
        Check(WHvRunVirtualProcessor(_m.Partition, Index, _exit, ExitContextSize), "WHvRunVirtualProcessor");
        uint reason = *(uint*)_exit;
        // WHV_INTERCEPT_MESSAGE_HEADER at 16: Pc at 24, Cpsr at 32. Memory: Gva 56, Gpa 64, Syndrome 72.
        // Hypercall: Immediate at 40, X0.. at 48.
        bool memory = reason is ExitUnmappedGpa or ExitGpaIntercept;
        bool hypercall = reason == ExitHypercall;
        return new Exit(reason, *(ulong*)(_exit + 24), *(ulong*)(_exit + 32),
            memory ? *(ulong*)(_exit + 64) : 0, memory ? *(ulong*)(_exit + 56) : 0, memory ? *(ulong*)(_exit + 72) : 0,
            _exit[21], hypercall ? *(ushort*)(_exit + 40) : (ushort)0,
            hypercall ? *(ulong*)(_exit + 48) : 0, hypercall ? *(ulong*)(_exit + 56) : 0, hypercall ? *(ulong*)(_exit + 64) : 0);
    }

    /// <summary>
    /// Runs until the guest writes to the "done" page. An exit <paramref name="onExit"/> takes (returns true for) is
    /// passed over; a report of an unexpected exception, a timeout or any other exit throws.
    /// </summary>
    public void RunToDone(Func<Exit, bool>? onExit = null, double seconds = 30)
    {
        Deadline(seconds);
        try
        {
            while (true)
            {
                var e = Run();
                if (e.IsMemory && e.Gpa == DoneGpa) return;
                if (e.IsMemory && e.Gpa == ReportGpa) throw new GuestException(DescribeUnexpected());
                if (e.Reason == ExitCanceled)
                {
                    if (_timedOut) throw new TimeoutException($"processor {Index} stopped after {seconds} s at {Where(Get(Pc))}");
                    continue;   // a cancel left from when the processor was not running
                }
                if (onExit is not null && onExit(e)) continue;
                throw new GuestException($"exit {Describe(e)}");
            }
        }
        finally
        {
            Deadline(0);
        }
    }

    /// <summary>Stops the virtual processor if it is still running after so many seconds (0: never).</summary>
    public void Deadline(double seconds)
    {
        _timedOut = false;
        Volatile.Write(ref _deadline, seconds <= 0 ? 0 : Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency));
    }

    public bool TimedOut => _timedOut;

    private void Watch()
    {
        while (!_disposed)
        {
            Thread.Sleep(50);
            long d = Volatile.Read(ref _deadline);
            if (d != 0 && Stopwatch.GetTimestamp() > d)
            {
                Volatile.Write(ref _deadline, 0);
                _timedOut = true;
                WHvCancelRunVirtualProcessor(_m.Partition, Index, 0);
            }
        }
    }

    public void Cancel() => Check(WHvCancelRunVirtualProcessor(_m.Partition, Index, 0), "WHvCancelRunVirtualProcessor");

    /// <summary>Runs to done once, through any cancel left over.</summary>
    public void Settle()
    {
        Start(Guest.done);
        RunToDone(seconds: 5);
    }

    private string DescribeUnexpected()
    {
        ulong esr = Mailbox[Mb.Esr];
        string[] vectors = ["EL1t sync", "EL1t IRQ", "EL1t FIQ", "EL1t SError", "EL1h sync", "EL1h IRQ", "EL1h FIQ",
            "EL1h SError", "EL0 sync", "EL0 IRQ", "EL0 FIQ", "EL0 SError", "EL0 (AArch32) sync", "AArch32 IRQ",
            "AArch32 FIQ", "AArch32 SError"];
        ulong v = Mailbox[Mb.Vec];
        return $"unexpected exception on processor {Index} ({(v < 16 ? vectors[v] : v.ToString())}): {Esr(esr)} at {Where(Mailbox[Mb.Elr])}, " +
            $"FAR 0x{Mailbox[Mb.Far]:x}, SPSR 0x{Mailbox[Mb.Spsr]:x}";
    }

    public void Dispose()
    {
        _disposed = true;
        if (_exit != null) VirtualFree(_exit, 0, MemRelease);
    }
}
