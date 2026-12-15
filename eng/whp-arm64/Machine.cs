using System.Diagnostics;
using static WhpArm64.Native;

namespace WhpArm64;

/// <summary>
/// A partition of one virtual processor that runs guest.asm: its memory, the stage 1 tables the guest's EL1 uses
/// (every address the same as virtual and as guest physical), its system registers and the runs to an exit.
/// </summary>
internal sealed unsafe class Machine : IDisposable
{
    // Guest physical (and virtual) addresses
    public const ulong RamGpa = 0x4000_0000, RamSize = 0x0600_0000;
    public const ulong CodeOff = 0, MailboxOff = 0x1_0000, El1StackTopOff = 0x2_0000, El0StackTopOff = 0x3_0000;
    public const ulong TablesOff = 0x10_0000, TablesSize = 0x10_0000;
    public const ulong FaultOff = 0x20_0000, FaultSize = 0x10_0000;
    public const ulong BufferOff = 0x200_0000, BufferSize = 0x400_0000;
    // Not in the partition: a write to one is an exit
    public const ulong ExitGpa = 0x1000_0000, DoneGpa = 0x1000_1000, ReportGpa = 0x1000_2000;
    // In the partition one page at a time, as the guest reads them
    public const ulong S2Gpa = 0x2000_0000, S2Size = 0x10_0000;
    // The GICv3 the partition emulates (where QEMU's virt machine has it)
    public const ulong GicdGpa = 0x0800_0000, GitsGpa = 0x0808_0000, GicrGpa = 0x080A_0000;

    // Stage 1 descriptors (4 KiB granule): MAIR_EL1 attribute 0 is normal write-back memory, 1 is Device-nGnRE
    private const ulong Normal = 0UL << 2 | 3UL << 8 | 1UL << 10, Device = 1UL << 2 | 1UL << 10;
    private const ulong El1Rw = 0, BothRw = 1UL << 6, BothRo = 3UL << 6, Pxn = 1UL << 53, Uxn = 1UL << 54;
    public const ulong FaultPage = Normal | BothRw | Pxn | Uxn | 3;

    // SCTLR_EL1: M C SA SA0 SED I DZE UCT nTWI nTWE SPAN UCI and the bits that read as one
    public const ulong Sctlr = 0x30500800UL | 1 | 1 << 2 | 1 << 3 | 1 << 4 | 1 << 8 | 1 << 12 | 1 << 14 | 1 << 15
        | 1 << 16 | 1 << 18 | 1 << 23 | 1 << 26;
    // TCR_EL1: 48-bit TTBR0 walks of 4 KiB pages, inner shareable write-back; no TTBR1 walks; 40-bit IPS
    public const ulong Tcr = 16UL | 1UL << 8 | 1UL << 10 | 3UL << 12 | 16UL << 16 | 1UL << 23 | 1UL << 24 | 1UL << 26
        | 3UL << 28 | 2UL << 30 | 2UL << 32;
    public const ulong Mair = 0x04FF;
    public const ulong El1h = 0x3C5;   // PSTATE: EL1 with SP_EL1, D A I F masked

    public readonly nint Partition;
    public readonly byte* Ram;
    public readonly byte* S2;
    public readonly ulong* Mailbox;
    public readonly ulong Root;
    public readonly List<string> Notes = [];
    public bool HypercallExits { get; }
    public bool GicConfigured { get; }
    private readonly byte* _exit;
    private ulong _nextTable;
    private readonly bool[] _s2Mapped = new bool[S2Size / 4096];

    private long _deadline;
    private volatile bool _timedOut;
    private readonly Thread _watchdog;
    private volatile bool _disposed;

    public Machine()
    {
        nint p;
        Check(WHvCreatePartition(&p), "WHvCreatePartition");
        Partition = p;
        try
        {
            uint one = 1;
            Check(WHvSetPartitionProperty(p, PropProcessorCount, &one, 4), "ProcessorCount");

            ulong exits = 0;
            uint written;
            if (WHvGetCapability(CapExtendedVmExits, &exits, 8, &written) >= 0 && (exits & HypercallExit) != 0)
            {
                ulong want = HypercallExit;
                int hr = WHvSetPartitionProperty(p, PropExtendedVmExits, &want, 8);
                HypercallExits = hr >= 0;
                if (hr < 0) Notes.Add($"ExtendedVmExits.HypercallExit refused: 0x{hr:x8}");
            }
            else Notes.Add($"the extended exits offered do not include HypercallExit (0x{exits:x})");

            // WHV_ARM64_IC_PARAMETERS: GICv3, as QEMU sets it (it must be set before WHvSetupPartition)
            byte* ic = stackalloc byte[64];
            new Span<byte>(ic, 64).Clear();
            *(uint*)ic = 1;                           // WHvArm64IcEmulationModeGicV3
            *(ulong*)(ic + 8) = GicdGpa;
            *(ulong*)(ic + 16) = GitsGpa;
            *(uint*)(ic + 28) = 0;                    // GicLpiIntIdBits
            *(uint*)(ic + 32) = 27;                   // the virtual timer's PPI (INTID)
            *(uint*)(ic + 36) = 23;                   // the PMU's
            int icHr = WHvSetPartitionProperty(p, PropArm64IcParameters, ic, 64);
            GicConfigured = icHr >= 0;
            if (icHr < 0) Notes.Add($"Arm64IcParameters (GICv3) refused: 0x{icHr:x8}");

            Check(WHvSetupPartition(p), "WHvSetupPartition");

            Ram = (byte*)VirtualAlloc(null, (nuint)RamSize, MemCommit | MemReserve, PageReadWrite);
            S2 = (byte*)VirtualAlloc(null, (nuint)S2Size, MemCommit | MemReserve, PageReadWrite);
            if (Ram == null || S2 == null) throw new OutOfMemoryException("VirtualAlloc");
            new Span<byte>(S2, (int)S2Size).Fill(0x5A);   // committed, so a map does not wait for the host's own faults
            Check(WHvMapGpaRange(p, Ram, RamGpa, RamSize, MapRead | MapWrite | MapExecute), "WHvMapGpaRange (memory)");

            Guest.Code.CopyTo(new Span<byte>(Ram + CodeOff, 0x1_0000));
            FlushInstructionCache(GetCurrentProcess(), Ram, 0x1_0000);
            Mailbox = (ulong*)(Ram + MailboxOff);

            _nextTable = RamGpa + TablesOff;
            Root = NewTable();
            Map(RamGpa + CodeOff, 0x1_0000, Normal | BothRo);                       // EL1 and EL0 run it
            Map(RamGpa + MailboxOff, 0x1000, Normal | El1Rw | Pxn | Uxn);
            Map(RamGpa + MailboxOff + 0x1000, El1StackTopOff - MailboxOff - 0x1000, Normal | El1Rw | Pxn | Uxn);
            Map(RamGpa + El1StackTopOff, El0StackTopOff - El1StackTopOff, Normal | BothRw | Pxn | Uxn);
            Map(RamGpa + TablesOff, TablesSize, Normal | El1Rw | Pxn | Uxn);
            Map(RamGpa + FaultOff, FaultSize, Normal | BothRw | Pxn | Uxn);
            Map(RamGpa + BufferOff, BufferSize, Normal | BothRw | Pxn | Uxn);
            Map(ExitGpa, 0x3000, Device | El1Rw | Pxn | Uxn);
            Map(S2Gpa, S2Size, Normal | El1Rw | Pxn | Uxn);
            Map(GicdGpa, 0x1_0000, Device | El1Rw | Pxn | Uxn);
            Map(GicrGpa, 0x2_0000, Device | El1Rw | Pxn | Uxn);

            Mailbox[Mb.DoneVa] = DoneGpa;
            Mailbox[Mb.ExitVa] = ExitGpa;
            Mailbox[Mb.ReportVa] = ReportGpa;
            Mailbox[Mb.GicdVa] = GicdGpa;
            Mailbox[Mb.GicrVa] = GicrGpa;
            Mailbox[Mb.FBase] = RamGpa + FaultOff;
            Mailbox[Mb.FSize] = FaultSize;
            Mailbox[Mb.FL3] = (ulong)((byte*)Leaf(RamGpa + FaultOff) - Ram) + RamGpa;
            Mailbox[Mb.FAttr] = FaultPage;

            Check(WHvCreateVirtualProcessor(p, 0, 0), "WHvCreateVirtualProcessor");
            _exit = (byte*)VirtualAlloc(null, 4096, MemCommit | MemReserve, PageReadWrite);

            if (GicConfigured)
            {
                int hr = TrySet((GicrBaseGpa, GicrGpa));
                if (hr < 0) Notes.Add($"GicrBaseGpa refused: 0x{hr:x8}");
            }
            ulong activity = TryGet(InternalActivityState, out int ahr);
            if (ahr < 0) Notes.Add($"InternalActivityState unreadable: 0x{ahr:x8}");
            else if (activity != 0)
            {
                Notes.Add($"the processor started suspended (InternalActivityState 0x{activity:x}): cleared");
                Set((InternalActivityState, 0));
            }
            Set((SctlrEl1, Sctlr), (TcrEl1, Tcr), (MairEl1, Mair), (Ttbr0El1, Root), (Ttbr1El1, 0),
                (VbarEl1, RamGpa + Guest.vectors), (CpacrEl1, 3UL << 20), (CntkctlEl1, 2),
                (TpidrEl1, RamGpa + MailboxOff), (SpEl0, RamGpa + El0StackTopOff), (SpEl1, RamGpa + El1StackTopOff),
                (Pstate, El1h));
        }
        catch
        {
            Dispose();
            throw;
        }
        _watchdog = new Thread(Watch) { IsBackground = true, Name = "watchdog" };
        _watchdog.Start();
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stage 1

    private ulong NewTable()
    {
        ulong t = _nextTable;
        _nextTable += 4096;
        if (_nextTable > RamGpa + TablesOff + TablesSize) throw new InvalidOperationException("out of page tables");
        new Span<byte>(Ram + (t - RamGpa), 4096).Clear();
        return t;
    }

    private ulong* Leaf(ulong va)
    {
        ulong table = Root;
        for (int level = 0; level < 3; level++)
        {
            ulong* e = (ulong*)(Ram + (table - RamGpa)) + ((va >> (39 - 9 * level)) & 511);
            if ((*e & 3) == 0) *e = NewTable() | 3;
            table = *e & 0x0000_FFFF_FFFF_F000;
        }
        return (ulong*)(Ram + (table - RamGpa)) + ((va >> 12) & 511);
    }

    private void Map(ulong va, ulong size, ulong attributes)
    {
        for (ulong o = 0; o < size; o += 4096) *Leaf(va + o) = (va + o) | attributes | 3;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stage 2 pages mapped one at a time

    public bool IsS2(ulong gpa) => gpa >= S2Gpa && gpa < S2Gpa + S2Size;

    public void MapS2(ulong gpa)
    {
        ulong page = (gpa - S2Gpa) & ~0xFFFUL;
        Check(WHvMapGpaRange(Partition, S2 + page, S2Gpa + page, 4096, MapRead | MapWrite), "WHvMapGpaRange (one page)");
        _s2Mapped[page >> 12] = true;
    }

    /// <summary>Unmaps what <see cref="MapS2"/> mapped, a page at a time; returns how many.</summary>
    public int UnmapS2()
    {
        int n = 0;
        for (int i = 0; i < _s2Mapped.Length; i++)
        {
            if (!_s2Mapped[i]) continue;
            Check(WHvUnmapGpaRange(Partition, S2Gpa + (ulong)i * 4096, 4096), "WHvUnmapGpaRange");
            _s2Mapped[i] = false;
            n++;
        }
        return n;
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
        return WHvSetVirtualProcessorRegisters(Partition, 0, names, (uint)regs.Length, values);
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
        hr = WHvGetVirtualProcessorRegisters(Partition, 0, &name, 1, value);
        return value[0];
    }

    /// <summary>The one register write an exit needs to step over an instruction.</summary>
    public void SetPc(ulong pc)
    {
        uint name = Pc;
        ulong* value = stackalloc ulong[2];
        value[0] = pc;
        value[1] = 0;
        Check(WHvSetVirtualProcessorRegisters(Partition, 0, &name, 1, value), "set PC");
    }

    /// <summary>Starts an entry point of guest.asm at EL1 with X0-X3.</summary>
    public void Start(int entry, ulong x0 = 0, ulong x1 = 0, ulong x2 = 0, ulong x3 = 0) =>
        Set((Pc, RamGpa + (ulong)entry), (Pstate, El1h), (SpEl1, RamGpa + El1StackTopOff), (X0, x0), (X0 + 1, x1),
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
        Check(WHvRunVirtualProcessor(Partition, 0, _exit, ExitContextSize), "WHvRunVirtualProcessor");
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
                    if (_timedOut) throw new TimeoutException($"stopped after {seconds} s at {Where(Get(Pc))}");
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
                WHvCancelRunVirtualProcessor(Partition, 0, 0);
            }
        }
    }

    public void Cancel() => Check(WHvCancelRunVirtualProcessor(Partition, 0, 0), "WHvCancelRunVirtualProcessor");

    /// <summary>Runs to done once, through any cancel left over.</summary>
    public void Settle()
    {
        Start(Guest.done);
        RunToDone(seconds: 5);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Telling what happened

    public static string Where(ulong va)
    {
        if (va < RamGpa + CodeOff || va >= RamGpa + CodeOff + (ulong)Guest.Code.Length) return $"0x{va:x}";
        int off = (int)(va - RamGpa - CodeOff);
        var best = Guest.Labels.Where(l => l.Offset <= off).MaxBy(l => l.Offset);
        return off == best.Offset ? best.Name : $"{best.Name}+0x{off - best.Offset:x}";
    }

    public static string Describe(Exit e)
    {
        string reason = e.Reason switch
        {
            ExitUnmappedGpa => "UnmappedGpa",
            ExitGpaIntercept => "GpaIntercept",
            ExitUnrecoverableException => "UnrecoverableException",
            ExitInvalidVpRegisterValue => "InvalidVpRegisterValue",
            ExitUnsupportedFeature => "UnsupportedFeature",
            ExitRegisterIntercept => "RegisterIntercept",
            ExitArm64Reset => "Arm64Reset",
            ExitHypercall => "Hypercall",
            ExitCanceled => "Canceled",
            ExitSynicSintDeliverable => "SynicSintDeliverable",
            _ => $"0x{e.Reason:x8}",
        };
        string s = $"{reason} at {Where(e.Pc)} (CPSR 0x{e.Cpsr:x})";
        if (e.IsMemory) s += $", {(e.Access == 1 ? "write" : e.Access == 2 ? "fetch" : "read")} of GPA 0x{e.Gpa:x} (VA 0x{e.Gva:x}, syndrome 0x{e.Syndrome:x})";
        if (e.Reason == ExitHypercall) s += $", immediate {e.Immediate}, X0 0x{e.X0:x} X1 0x{e.X1:x}";
        return s;
    }

    public string DescribeUnexpected()
    {
        ulong esr = Mailbox[Mb.Esr];
        string[] vectors = ["EL1t sync", "EL1t IRQ", "EL1t FIQ", "EL1t SError", "EL1h sync", "EL1h IRQ", "EL1h FIQ",
            "EL1h SError", "EL0 sync", "EL0 IRQ", "EL0 FIQ", "EL0 SError", "EL0 (AArch32) sync", "AArch32 IRQ",
            "AArch32 FIQ", "AArch32 SError"];
        ulong v = Mailbox[Mb.Vec];
        return $"unexpected exception ({(v < 16 ? vectors[v] : v.ToString())}): {Esr(esr)} at {Where(Mailbox[Mb.Elr])}, " +
            $"FAR 0x{Mailbox[Mb.Far]:x}, SPSR 0x{Mailbox[Mb.Spsr]:x}";
    }

    public static string Esr(ulong esr)
    {
        ulong ec = esr >> 26;
        string name = ec switch
        {
            0x00 => "unknown reason (an undefined instruction)",
            0x01 => "WFI or WFE",
            0x07 => "SIMD or floating point",
            0x15 => "SVC",
            0x16 => "HVC",
            0x17 => "SMC",
            0x18 => "system register access",
            0x20 => "instruction abort from EL0",
            0x21 => "instruction abort at EL1",
            0x22 => "PC alignment",
            0x24 => "data abort from EL0",
            0x25 => "data abort at EL1",
            0x26 => "SP alignment",
            0x2F => "SError",
            0x3C => "BRK",
            _ => "?",
        };
        return $"EC 0x{ec:x2} {name}, ISS 0x{esr & 0x1FFFFFF:x}";
    }

    public void Dispose()
    {
        _disposed = true;
        if (Partition != 0) WHvDeletePartition(Partition);
        if (Ram != null) VirtualFree(Ram, 0, MemRelease);
        if (S2 != null) VirtualFree(S2, 0, MemRelease);
        if (_exit != null) VirtualFree(_exit, 0, MemRelease);
    }
}

/// <summary>The mailbox's words (guest.asm, MB_*), as indexes of <see cref="Machine.Mailbox"/>.</summary>
internal static class Mb
{
    public const int State = 0x000 / 8, Sys = 0x008 / 8, Spinning = 0x010 / 8, Skip = 0x018 / 8, DoneVa = 0x020 / 8,
        ExitVa = 0x028 / 8, ReportVa = 0x030 / 8, Vec = 0x038 / 8, Esr = 0x040 / 8, Elr = 0x048 / 8, Far = 0x050 / 8,
        Spsr = 0x058 / 8, ProbeEsr = 0x060 / 8, FBase = 0x068 / 8, FSize = 0x070 / 8, FL3 = 0x078 / 8,
        FAttr = 0x080 / 8, FCount = 0x088 / 8, GicdVa = 0x090 / 8, GicrVa = 0x098 / 8, IrqInterval = 0x0A0 / 8,
        IrqLimit = 0x0A8 / 8, IrqCount = 0x0B0 / 8, IrqLat = 0x0B8 / 8, IrqMax = 0x0C0 / 8, IrqOther = 0x0C8 / 8,
        T0 = 0x0D0 / 8, T1 = 0x0D8 / 8, R0 = 0x200 / 8;
}

internal sealed class GuestException(string message) : Exception(message);
