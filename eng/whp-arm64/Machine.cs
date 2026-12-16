using static WhpArm64.Native;

namespace WhpArm64;

/// <summary>
/// A partition of one virtual processor or two that runs guest.asm: its memory and the stage 1 tables the guest's EL1 uses
/// (every address the same as virtual and as guest physical). <see cref="Vcpu"/> is one of the processors.
/// </summary>
internal sealed unsafe class Machine : IDisposable
{
    // Guest physical (and virtual) addresses
    public const ulong RamGpa = 0x4000_0000, RamSize = 0x0600_0000;
    // Each processor has a mailbox page, and stacks that end below the first one's by its number
    public const ulong CodeOff = 0, MailboxOff = 0x1_0000, El1StackTopOff = 0x2_0000, El0StackTopOff = 0x3_0000;
    public const ulong StackSize = 0x4000;
    public const ulong TablesOff = 0x10_0000, TablesSize = 0x10_0000;
    public const ulong FaultOff = 0x20_0000, FaultSize = 0x10_0000;
    public const ulong BufferOff = 0x200_0000, BufferSize = 0x400_0000;
    // Not in the partition: a write to one is an exit
    public const ulong ExitGpa = 0x1000_0000, DoneGpa = 0x1000_1000, ReportGpa = 0x1000_2000;
    // In the partition one page at a time, as the guest reads them
    public const ulong S2Gpa = 0x2000_0000, S2Size = 0x10_0000;
    // The buffer again, through 2 MiB blocks in stage 1; and 64 MiB of the host's large pages, where it lets this
    // process have them, through blocks and through pages
    public const ulong BlockVa = 0x1_0000_0000, LargeGpa = 0x8000_0000, LargeBlockVa = 0x1_4000_0000;
    // The GICv3 the partition emulates (where QEMU's virt machine has it)
    public const ulong GicdGpa = 0x0800_0000, GitsGpa = 0x0808_0000, GicrGpa = 0x080A_0000, GicrSize = 0x2_0000;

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
    public readonly byte* Large;                        // null: no large pages
    public readonly string LargeNote;
    public readonly Vcpu First;
    public readonly Vcpu? Second;
    public readonly ulong Root;
    public readonly List<string> Notes = [];
    public bool HypercallExits { get; }
    public bool GicConfigured { get; }
    private ulong _nextTable;
    private readonly bool[] _s2Mapped = new bool[S2Size / 4096];

    public Machine(uint processors = 2)
    {
        nint p;
        Check(WHvCreatePartition(&p), "WHvCreatePartition");
        Partition = p;
        try
        {
            Check(WHvSetPartitionProperty(p, PropProcessorCount, &processors, 4), "ProcessorCount");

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
            Large = AllocateLarge((nuint)BufferSize, out LargeNote);
            if (Large != null) Check(WHvMapGpaRange(p, Large, LargeGpa, BufferSize, MapRead | MapWrite), "WHvMapGpaRange (large pages)");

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
            Map(GicrGpa, 2 * GicrSize, Device | El1Rw | Pxn | Uxn);
            MapBlocks(BlockVa, RamGpa + BufferOff, BufferSize, Normal | BothRw | Pxn | Uxn);
            if (Large != null)
            {
                Map(LargeGpa, BufferSize, Normal | BothRw | Pxn | Uxn);
                MapBlocks(LargeBlockVa, LargeGpa, BufferSize, Normal | BothRw | Pxn | Uxn);
            }

            First = new Vcpu(this, 0);
            if (processors > 1) Second = new Vcpu(this, 1);
        }
        catch
        {
            Dispose();
            throw;
        }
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

    /// <summary>Where the guest finds the level 3 descriptor of an address.</summary>
    public ulong LeafVa(ulong va) => (ulong)((byte*)Leaf(va) - Ram) + RamGpa;

    private ulong* Leaf(ulong va) => Entry(va, 3);

    private ulong* Entry(ulong va, int leaf)
    {
        ulong table = Root;
        for (int level = 0; level < leaf; level++)
        {
            ulong* e = (ulong*)(Ram + (table - RamGpa)) + ((va >> (39 - 9 * level)) & 511);
            if ((*e & 3) == 0) *e = NewTable() | 3;
            table = *e & 0x0000_FFFF_FFFF_F000;
        }
        return (ulong*)(Ram + (table - RamGpa)) + ((va >> (39 - 9 * leaf)) & 511);
    }

    private void Map(ulong va, ulong size, ulong attributes)
    {
        for (ulong o = 0; o < size; o += 4096) *Leaf(va + o) = (va + o) | attributes | 3;
    }

    private void MapBlocks(ulong va, ulong gpa, ulong size, ulong attributes)
    {
        for (ulong o = 0; o < size; o += 2 << 20) *Entry(va + o, 2) = (gpa + o) | attributes | 1;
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
    // Telling what happened

    public static string Where(ulong va)
    {
        if (va < RamGpa + CodeOff || va >= RamGpa + CodeOff + (ulong)Guest.Code.Length) return $"0x{va:x}";
        int off = (int)(va - RamGpa - CodeOff);
        var best = Guest.Labels.Where(l => l.Offset <= off).MaxBy(l => l.Offset);
        return off == best.Offset ? best.Name : $"{best.Name}+0x{off - best.Offset:x}";
    }

    public static string Describe(Vcpu.Exit e)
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
        First?.Dispose();
        Second?.Dispose();
        if (Partition != 0) WHvDeletePartition(Partition);
        if (Ram != null) VirtualFree(Ram, 0, MemRelease);
        if (S2 != null) VirtualFree(S2, 0, MemRelease);
        if (Large != null) VirtualFree(Large, 0, MemRelease);
    }
}

/// <summary>The mailbox's words (guest.asm, MB_*), as indexes of <see cref="Vcpu.Mailbox"/>.</summary>
internal static class Mb
{
    public const int State = 0x000 / 8, Sys = 0x008 / 8, Spinning = 0x010 / 8, Skip = 0x018 / 8, DoneVa = 0x020 / 8,
        ExitVa = 0x028 / 8, ReportVa = 0x030 / 8, Vec = 0x038 / 8, Esr = 0x040 / 8, Elr = 0x048 / 8, Far = 0x050 / 8,
        Spsr = 0x058 / 8, ProbeEsr = 0x060 / 8, FBase = 0x068 / 8, FSize = 0x070 / 8, FL3 = 0x078 / 8,
        FAttr = 0x080 / 8, FCount = 0x088 / 8, GicdVa = 0x090 / 8, GicrVa = 0x098 / 8, IrqInterval = 0x0A0 / 8,
        IrqLimit = 0x0A8 / 8, IrqCount = 0x0B0 / 8, IrqLat = 0x0B8 / 8, IrqMax = 0x0C0 / 8, IrqOther = 0x0C8 / 8,
        T0 = 0x0D0 / 8, T1 = 0x0D8 / 8, IrqLog = 0x0E0 / 8, Kicks = 0x0E8 / 8, KickQuit = 0x0F0 / 8, R0 = 0x200 / 8;
}

internal sealed class GuestException(string message) : Exception(message);
