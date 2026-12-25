// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>The guest's pages, as its page tables have them now. The engine asks and never keeps an answer past a flush.</summary>
public unsafe interface IGuestPages
{
    /// <summary>
    /// The host address of the 4 KiB page that the guest may execute at this virtual page now, or null. The address
    /// also names the page of guest memory: two virtual pages with one answer are one page.
    /// </summary>
    byte* ResolveExec(ulong vpage);

    /// <summary>The host address of the page that the guest may read (or write) at this virtual page without a fault now, or null.</summary>
    byte* ResolveData(ulong vpage, bool write);

    /// <summary>The host address of the page at this virtual page and all that the guest may do there now, or null: it may do nothing.</summary>
    byte* Resolve(ulong vpage, out PageRights rights)
    {
        byte* read = ResolveData(vpage, write: false), write = ResolveData(vpage, write: true), execute = ResolveExec(vpage);
        rights = (read != null ? PageRights.Read : 0) | (write != null ? PageRights.Write : 0) | (execute != null ? PageRights.Execute : 0);
        return read != null ? read : execute;
    }

    /// <summary>
    /// <see cref="Resolve"/> of many of the 512 virtual pages from first (a multiple of 512), those with a bit in
    /// wanted: each page's host address with its rights in the low bits, or 0, at its place in pages.
    /// </summary>
    void ResolveTable(ulong first, ReadOnlySpan<ulong> wanted, ulong* pages)
    {
        for (int i = 0; i < 512; i++)
        {
            if ((wanted[i >> 6] >> (i & 63) & 1) == 0) continue;
            byte* page = Resolve(first + (ulong)i, out PageRights rights);
            pages[i] = page == null ? 0 : (ulong)page | (ulong)rights;
        }
    }

    /// <summary>
    /// The guest's memory, where it is one range of the host's: every page above is in it, and so are the registers
    /// that <see cref="CpuEngine.Run"/> is given. What a virtual machine needs to know that runs the guest's code
    /// unchanged (<see cref="CpuEngineOptions.Hypervisor"/> on macOS): whole pages of the host's (16 KiB there).
    /// </summary>
    (nint Address, ulong Bytes) Memory => default;

    /// <summary>
    /// The next <see cref="ResolveData"/> or <see cref="ResolveExec"/> is for an access that the guest makes now
    /// (set, and cleared again, around that one call). Page tables that keep an accessed and a dirty bit for their
    /// owner may then give an entry that allows the access the bit it lacks (the accessed bit; for a store, the
    /// dirty bit), as hardware that keeps those bits does, where they would otherwise say "no page" and have the
    /// owner set the bit at a fault. A walk made for anything else (what an address space had in use, a look
    /// ahead) changes nothing.
    /// </summary>
    bool Accessing { set { } }

    /// <summary>
    /// The guest's page tables themselves, where they are in <see cref="Memory"/> in the form of the kernel's contract with
    /// its CPU (include/kw_emu.h, Sv48): the physical address of the first, and where in the memory physical address 0
    /// is. For a virtual machine that walks them itself (<see cref="CpuEngineOptions.Hypervisor"/> on Windows on Arm).
    /// </summary>
    (ulong Root, ulong PhysicalBase)? Tables => null;
}

/// <summary>What the guest may do with a page of its memory without a fault.</summary>
[Flags]
public enum PageRights
{
    Read = 1,
    Write = 2,
    Execute = 4,
}

/// <summary>Why <see cref="CpuEngine.Run"/> came back.</summary>
public enum CpuExit
{
    /// <summary>The budget does not cover the block at pc (or an interrupt is pending): the caller ends the slice.</summary>
    Stop,
    /// <summary>There is no code for pc yet: the caller interprets from there, or has it translated (<see cref="CpuEngine.Translate"/>).</summary>
    NoBlock,
    /// <summary>The instruction at pc must be interpreted: an access across a page boundary, or a case that the instruction itself leaves (a NaN, an atomic access that is not aligned).</summary>
    HandBack,
    /// <summary><see cref="CpuEngine.ExitCount"/> instructions from pc have no translation: the caller interprets them.</summary>
    Unsupported,
    /// <summary>
    /// The instruction at pc accesses a page that the guest may not access so now: the caller raises the fault
    /// (<see cref="CpuEngine.FaultAddress"/>, <see cref="CpuEngine.FaultWrite"/>). Nothing of the instruction has happened.
    /// </summary>
    Fault,
    /// <summary>With <see cref="CpuEngineOptions.NoChain"/>: one block has run.</summary>
    Block,
    /// <summary>With <see cref="CpuEngineOptions.SvcExits"/>: an SVC has retired; pc is behind it.</summary>
    Syscall,
    /// <summary>
    /// The code at pc is not made yet (<see cref="CpuEngineOptions.IlHot"/>): the caller interprets
    /// <see cref="CpuEngine.ExitCount"/> instructions from there.
    /// </summary>
    Interpret,
    /// <summary>
    /// With <see cref="CpuEngineOptions.Complete"/>: the word at pc (<see cref="CpuEngine.ExitWord"/>) is no
    /// instruction of the guest's CPU, or one that EL0 may not run. Nothing of it has happened.
    /// </summary>
    Illegal,
    /// <summary>With <see cref="CpuEngineOptions.Complete"/>: a BRK at pc (<see cref="CpuEngine.ExitWord"/>).</summary>
    Breakpoint,
    /// <summary>
    /// With <see cref="CpuEngineOptions.Complete"/>: the pc is not a multiple of four, or the instruction at pc
    /// makes an exclusive or acquire/release access that is not aligned to its size (<see cref="CpuEngine.FaultAddress"/>:
    /// the pc, or the access's address).
    /// </summary>
    Misaligned,
}

/// <summary>
/// A clock for the guest's counter (<see cref="CpuEngine.Clock"/>), by the runtime's <see cref="System.Diagnostics.Stopwatch"/>:
/// at any moment it reads floor((Stopwatch.GetTimestamp() - Start) × 10⁹ / Stopwatch.Frequency) + Offset nanoseconds.
/// Whoever reads the same Stopwatch by the same two numbers reads the same clock, to the nanosecond: a kernel's
/// host does, for the clock it gives the kernel, and tells the kernel's CPU the numbers.
/// </summary>
/// <param name="Start">A value of Stopwatch.GetTimestamp(): the clock counts from there.</param>
/// <param name="Offset">What the clock read then, in nanoseconds.</param>
public readonly record struct GuestClock(long Start, long Offset)
{
    private const long Second = 1_000_000_000;

    /// <summary>
    /// Stopwatch ticks as nanoseconds, rounded down, in 64-bit arithmetic (whole seconds and the rest apart, so that
    /// nothing overflows). The frequency is a constant to the JIT, and where a tick is a nanosecond nothing is left
    /// to compute.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Nanoseconds(long ticks) => Nanoseconds(ticks, System.Diagnostics.Stopwatch.Frequency);

    /// <summary>
    /// Ticks of a frequency as nanoseconds, rounded down: what a kernel's host computes for its clock too, which
    /// is why the two read the same clock (each is checked against the exact quotient by its own tests).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Nanoseconds(long ticks, long frequency)
    {
        if (frequency == Second) return ticks;
        (long seconds, long rest) = Math.DivRem(ticks, frequency);
        // (rest < frequency: the product fits below 9.2e9 ticks a second)
        return seconds * Second + (frequency <= long.MaxValue / Second ? rest * Second / frequency : (long)((Int128)rest * Second / frequency));
    }

    /// <summary>What the clock reads now.</summary>
    public long Now => Nanoseconds(System.Diagnostics.Stopwatch.GetTimestamp() - Start) + Offset;

    /// <summary>The two numbers as a host says them to a kernel's CPU, "start,offset" in decimal; null: not that.</summary>
    public static GuestClock? Parse(string text)
    {
        int comma = text.IndexOf(',');
        const System.Globalization.NumberStyles signed = System.Globalization.NumberStyles.AllowLeadingSign;
        return comma > 0 && long.TryParse(text.AsSpan(0, comma), signed, System.Globalization.CultureInfo.InvariantCulture, out long start)
            && long.TryParse(text.AsSpan(comma + 1), signed, System.Globalization.CultureInfo.InvariantCulture, out long offset) ? new(start, offset) : null;
    }
}

/// <summary>What <see cref="CpuEngine.Translate"/> made of a pc.</summary>
public enum TranslateResult
{
    /// <summary>Machine code: run it.</summary>
    Native,
    /// <summary>The instruction at pc has no translation: <see cref="CpuEngine.ExitCount"/> instructions from there are the interpreter's.</summary>
    Interpreted,
    /// <summary>The page is not executable now: the interpreter raises the fault.</summary>
    NotExecutable,
}

public sealed class CpuEngineOptions
{
    /// <summary>Guest memory at a fixed offset from the guest's addresses (for the stand-alone harness); null: a software TLB filled from <see cref="IGuestPages"/>.</summary>
    public nint FixedOffsetBase { get; init; }
    public bool FixedOffset { get; init; }
    /// <summary>
    /// Generated code runs in a virtual machine of the host's hypervisor (Hypervisor.cs: the Windows Hypervisor
    /// Platform on Windows, KVM on Linux), and reaches guest memory at [R15 + address] through the machine's page
    /// tables, which the engine fills from the guest's as it fills the TLB: no look into a TLB in generated code
    /// (CpuEngine.Hypervisor.cs). x64, machine code (KernelCpu's hypervisor). Several CPUs (<see cref="Peers"/>)
    /// share the machine: a virtual processor each in one partition (one VM). Where the machine cannot be had, the
    /// engine runs its code as ever.
    /// On macOS on Apple silicon (Hypervisor.framework) and on Windows on Arm it is the guest's own code that runs in a
    /// virtual machine, unchanged, and the engine makes no blocks (CpuEngine.Unchanged.cs): with
    /// <see cref="Complete"/>, and with <see cref="IGuestPages.Memory"/> (and <see cref="IGuestPages.Tables"/> on Windows).
    /// </summary>
    public bool Hypervisor { get; init; }
    /// <summary>With <see cref="Hypervisor"/>: a machine that cannot be had is an error, not the engine's code as ever.</summary>
    public bool HypervisorRequired { get; init; }
    /// <summary>
    /// With <see cref="Hypervisor"/>: every way out of generated code and every page fault is an exit (the
    /// efficiency mode); otherwise the virtual processor stays in the machine on a thread of its own and the two
    /// hand calls and faults to each other through memory (the latency mode, Hypervisor.Mailbox.cs). In the efficiency
    /// mode on macOS and on Windows what comes after a return of the kernel's runs outside the machine for a stretch
    /// (CpuEngine.Unchanged.cs, CpuEngine.HypervisorStretches.cs).
    /// </summary>
    public bool HypervisorEfficiency { get; init; }
    /// <summary>With <see cref="Hypervisor"/>: how many CPUs the machine may have, which is how many virtual processors its partition is made with.</summary>
    public int HypervisorProcessors { get; init; } = 1;
    /// <summary>Leave generated code after every block (lock-step checks).</summary>
    public bool NoChain { get; init; }
    /// <summary>Store NZCV after every instruction that sets it.</summary>
    public bool AlwaysSaveFlags { get; init; }
    /// <summary>Assume NZCV is dead across calls and returns.</summary>
    public bool AbiFlags { get; init; }
    /// <summary>
    /// A guest call is a host call, so that the host predicts the guest's returns. Off, generated code has no call
    /// of the host's at all. Where the host checks its returns against a shadow stack
    /// (<see cref="CpuEngine.ReturnsAreChecked"/>) it is off whatever this says.
    /// </summary>
    public bool CallRet { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_CALLRET") != "0";
    /// <summary>
    /// The engine's own entry and exit follow the Windows x64 calling convention (arguments in RCX, RDX, R8 and R9;
    /// RSI, RDI, XMM6 and XMM7, which generated code uses, kept for the caller). On Windows they do whatever this
    /// says: it is what the caller speaks. Elsewhere it is for testing: the entry is then reached through a few
    /// instructions that speak the caller's convention on one side and Windows' on the other, and that look at what
    /// must be kept (RSI, RDI, XMM6 to XMM15) when generated code comes back.
    /// </summary>
    public bool WindowsAbi { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_ABI") == "windows";
    /// <summary>
    /// Generated code counts the host instructions it runs (<see cref="CpuEngineStatistics.HostInstructions"/>):
    /// each stretch of a block adds how many its own code has, the ones written for what rarely happens apart.
    /// For measuring what a change to the translator gives: the count is the same from run to run of a program,
    /// which no time is on a host that others share. Off unless asked for (RULIDOT_CPU_COUNT=1): the counting is
    /// three instructions more for every stretch.
    /// </summary>
    public bool CountHostInstructions { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_COUNT") is "1" or "kinds";
    /// <summary>
    /// With <see cref="CountHostInstructions"/>, on the arm64 back end: the count by what the instructions are for
    /// (the guest's own, the looks into the TLB, addresses, guest registers that no host register holds, the
    /// budget, transfers, what is emulated): <see cref="CpuEngineStatistics.HostInstructionsOf"/>
    /// (RULIDOT_CPU_COUNT=kinds). It is three instructions more for every kind and stretch.
    /// </summary>
    public bool CountKinds { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_COUNT") == "kinds";
    /// <summary>
    /// On the arm64 back end, an access of two, four or eight bytes is looked for in the TLB as one at a multiple
    /// of its size, with an instruction less; one that is elsewhere takes a branch to a look that makes no such
    /// assumption (RULIDOT_CPU_ALIGNED=0: every look is of that kind).
    /// </summary>
    public bool AlignedLooks { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_ALIGNED") != "0";
    /// <summary>
    /// The guest registers that host registers hold are chosen again for each address space by what its code
    /// refers to (<see cref="Mapped"/> is where each starts): the code of a JavaScript engine wants other
    /// registers than a .NET runtime's, and one choice for both leaves a twentieth of the host instructions to
    /// moves to and from the register file. A change of the choice costs the address space's code, which is made
    /// again as it is reached, and pays for that only over billions of instructions: so the choice is looked at
    /// when an address space has run <see cref="AdaptInstructions"/> (and then after four times as many, and so
    /// on), by the blocks that the guest's slices of time ended at, which are the blocks that run. A new address
    /// space takes what those before it settled on, once <see cref="AdaptBlocks"/> of its blocks are of pages
    /// that only address spaces with one and the same choice have run.
    /// </summary>
    public bool AdaptRegisters { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_ADAPT") == "1";
    /// <summary>How many guest instructions an address space runs before its register map is looked at.</summary>
    public long AdaptInstructions { get; init; } = long.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_ADAPT_AFTER"), out long after) && after > 0 ? after : 8_000_000_000;
    /// <summary>How many blocks of a new address space must be of pages with a map to their name before it takes that map.</summary>
    public int AdaptBlocks { get; init; } = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_ADAPT_BLOCKS"), out int n) && n > 0 ? n : 32;
    /// <summary>An SVC ends the run with <see cref="CpuExit.Syscall"/>; false: it is an instruction without a translation.</summary>
    public bool SvcExits { get; init; }
    /// <summary>
    /// The engine runs every instruction itself (CpuEngine.Interpreter.cs behind its blocks) and raises what an
    /// instruction raises: <see cref="CpuEngine.Run"/> then comes back with <see cref="CpuExit.Stop"/> (the budget
    /// used up to the last instruction, or an interrupt pending), <see cref="CpuExit.Syscall"/>,
    /// <see cref="CpuExit.Fault"/> (of code too: <see cref="CpuEngine.FaultExec"/>), <see cref="CpuExit.Illegal"/>,
    /// <see cref="CpuExit.Breakpoint"/> or <see cref="CpuExit.Misaligned"/>, and with nothing that asks for
    /// another interpreter. Not with <see cref="FixedOffset"/>.
    /// </summary>
    public bool Complete { get; init; }
    /// <summary>Read the interrupt word at every block (several CPUs); false: only the budget ends a slice.</summary>
    public bool PollInterrupts { get; init; }
    /// <summary>
    /// A flush (<see cref="CpuEngine.FlushRange"/>, <see cref="CpuEngine.FlushAll"/>) is also the word of whoever
    /// owns the guest's memory that it may have written code there itself: a page of code whose address a flush
    /// has named is compared with what its blocks were made from before they run again. That is the contract of a
    /// kernel that has no other way to say it, and it costs a comparison of the page for every page of code in
    /// every new process, and for all of them after every fork. False: a flush speaks of mappings alone, and the
    /// owner says by <see cref="CpuEngine.ContentsChanged"/> which pages of its memory it has given other contents
    /// (the kernel's kw_flush_icache); the blocks of the others are what they were.
    /// </summary>
    public bool FlushesTellContents { get; init; } = true;
    /// <summary>
    /// The engines of the other CPUs on this memory, and this one's place among them; null: one CPU. With it an
    /// atomic instruction is one locked instruction of the host, a store-exclusive is a compare-and-swap against
    /// what its load-exclusive read, STLR, DSB and DMB (but for the kinds x64 keeps anyway) are full barriers, and an IC IVAU reaches every engine.
    /// </summary>
    public CpuEnginePeers? Peers { get; init; }
    /// <summary>Guest instructions per block at most.</summary>
    public int MaxBlock { get; init; } = 64;
    /// <summary>
    /// Guest registers held in host registers, the most wanted first (31 = SP); null: the engine's own choice for
    /// the host, which has nine or ten such registers on x64 and twenty-two on arm64.
    /// </summary>
    public int[]? Mapped { get; init; }
    /// <summary>
    /// The instruction set of the code the engine makes: the process's own, x64 or arm64. Arm64 where the process
    /// is not one (set here, or RULIDOT_CPU_HOST=arm64) is for testing the arm64 back end without an arm64
    /// machine: its code then runs on an emulated CPU (Unicorn, with libunicorn.so.2 on the library path), which
    /// is given the process's memory at its own addresses.
    /// </summary>
    public Architecture HostArchitecture { get; init; } = CpuEngine.DefaultHost;
    // The arm64 back end's code cache is regions that a B crosses, with veneers for the jumps that reach farther
    // (CpuEngine.Arm64.cs). Smaller ones, and a shorter reach than a B has, are for testing the veneers without
    // gigabytes of code (RULIDOT_CPU_ARM64_REGION_KB, RULIDOT_CPU_ARM64_REACH_KB).
    internal int Arm64RegionBytes { get; init; } = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_ARM64_REGION_KB"), out int kb) && kb > 0 ? kb << 10 : 1 << 26;
    internal int Arm64Reach { get; init; } = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_ARM64_REACH_KB"), out int kb) && kb > 0 ? kb << 10 : (1 << 27) - (1 << 21);
    /// <summary>
    /// x64: whether blocks use the host's SHA extension where it has one. Without it SHA-1 and SHA-256 are made of
    /// the host's other instructions, as on a CPU that has none; <c>RULIDOT_CPU_SHA=0</c> is that, to test and to time.
    /// </summary>
    internal bool HostSha { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_SHA") != "0";
    /// <summary>
    /// Entries of each data TLB, a power of two up to 65536. An entry is found by its page's number alone, so two
    /// pages in use can want the same one: with 16384 entries half of a compiler run's fills were for that.
    /// </summary>
    public int TlbEntries { get; init; } = 65536;
    /// <summary>Accesses through one base register checked together (Translator.Groups.cs).</summary>
    public bool AccessGroups { get; init; } = true;
    /// <summary>Bytes of address space for generated code.</summary>
    public int CodeCacheBytes { get; init; } = 1 << 30;
    /// <summary>
    /// Address spaces whose pages in use are remembered while another is the CPU's (<see cref="CpuEngine.SwitchSpace"/>);
    /// 0: every change of the address space starts with empty TLBs and slots.
    /// </summary>
    public int Spaces { get; init; } = 16;
    /// <summary>
    /// What blocks are made as: x64 machine code, or CIL that the runtime's JIT compiles (IlTranslator.cs;
    /// <c>RULIDOT_CPU_BACKEND=il</c>), for one CPU and integer code: FP and SIMD arithmetic is the interpreter's there.
    /// </summary>
    public CpuBackend Backend { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_BACKEND") switch { "il" => CpuBackend.Il, "none" => CpuBackend.None, _ => CpuBackend.Native };
    /// <summary>
    /// Blocks made as CIL: how often the code at a pc is reached before its block is made, which the runtime's JIT
    /// then compiles in the background; until then, and while it compiles, it is interpreted: by the engine itself
    /// (<see cref="IlInterpret"/>), or by the caller (<see cref="CpuExit.Interpret"/>). 0: a block is made the first
    /// time, and compiled before it runs. (65,534 at most: the counts are of 16 bits.)
    /// </summary>
    public int IlHot { get; init; }
    /// <summary>
    /// Blocks made as x64 machine code, by an engine that runs everything itself (<see cref="Complete"/>): how
    /// often the code at a pc is reached before its block is made; until then the engine's interpreter runs it
    /// (CpuEngine.Interpreter.cs). Much of what a guest runs, it runs a few times (a runtime starting, a method
    /// before it is compiled again), and a block is fifty bytes of code and stubs an instruction, with a block's
    /// record beside it, where the interpreter needs nothing a page. 0: a block is made the first time.
    /// (The kernel's host has 8, <c>RULIDOT_CPU_HOT</c>; not for arm64 code or in a virtual machine so far.)
    /// </summary>
    public int NativeHot { get; init; }
    /// <summary>
    /// Blocks made as CIL, with <see cref="IlHot"/>: code that has no block's code yet is interpreted by the engine
    /// itself where it is integer code, branches, loads and stores (CpuEngine.Interpreter.cs), and the caller's
    /// only from the first instruction that is not (<c>RULIDOT_CPU_IL_INTERP=0</c>: all of it the caller's).
    /// </summary>
    public bool IlInterpret { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_IL_INTERP") != "0";
    /// <summary>
    /// The engine's interpreter: of how many pages of code it keeps the decoded form
    /// (CpuEngine.Interpreter.Decode.cs; <c>RULIDOT_CPU_DECODED_PAGES</c>). A page's is 20 KiB of the host's
    /// memory from when its code is first interpreted (on Linux 32 KiB of one range in large pages, of which the
    /// page's ops touch 24); one page more than this takes the decoded form of a page
    /// the interpreter has not started in for longest, which is decoded again when it runs. 0: no decoded form,
    /// every instruction from its word (what the decoded forms must agree with). Less than 0: 2048 for an engine
    /// that makes no blocks, 512 for one whose interpreter stands behind its blocks.
    /// </summary>
    public int DecodedPages { get; init; } = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_DECODED_PAGES"), out int pages) && pages >= 0 ? pages : -1;

    /// <summary>
    /// The interpreter of an engine that makes no blocks: whether the forms that run most end each in their own
    /// jump by the next op's form (CpuEngine.Interpreter.Alone.g.cs), and not all in the one jump of the loop. A CPU
    /// that predicts one jump with many targets badly gains by it (Zen 3: a third fewer branches mispredicted in
    /// the shell's workload, and a sixth less time); <c>RULIDOT_CPU_OWN_JUMPS=0</c> is the one loop, to compare.
    /// </summary>
    public bool OwnJumps { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_OWN_JUMPS") != "0";

    /// <summary>
    /// The interpreter of an engine that makes no blocks, with <see cref="OwnJumps"/>: its forms as methods that
    /// end each in a jump to the next op's form (CpuEngine.Interpreter.Threaded.cs), where the runtime's JIT makes
    /// a jump of such a call (the engine asks, and runs its loop of one method where it does not);
    /// <c>RULIDOT_CPU_THREADED=0</c> is that loop, to compare.
    /// </summary>
    public bool Threaded { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_THREADED") != "0";
}

/// <summary>
/// The engines of the CPUs that share one memory (<see cref="CpuEngineOptions.Peers"/>). What one CPU's guest
/// announces as new code (IC IVAU), every other engine checks its code of that page against before it runs another
/// block: as on hardware, where the instruction reaches every CPU's cache.
/// </summary>
public sealed class CpuEnginePeers
{
    // What the CPUs share is made of the runtime's own types and of nothing of the engine's: each CPU of a machine
    // has the kernel's assembly, and the engine in it, loaded for itself, and one load's types are not another's.
    // The engines to tell are an array that is made anew, under the box's lock, when one comes or goes: telling
    // them takes neither a lock nor memory (a ConcurrentDictionary's keys were a copy of them all, made under all
    // of its locks, at every IC IVAU and kw_flush_icache of a page on a machine of several CPUs).
    private readonly StrongBox<Action<nint>[]> _told;
    private readonly Lock _pairs;
    private readonly object[] _machine;

    /// <param name="shared">Another CPU's <see cref="Shared"/>, of the machine this CPU is one more of; null: the first.</param>
    public CpuEnginePeers(object? shared = null)
    {
        if (shared is object[] { Length: 3 } parts && parts[0] is StrongBox<Action<nint>[]> told && parts[1] is Lock pairs
            && parts[2] is object[] machine)
        {
            _told = told;
            _pairs = pairs;
            _machine = machine;
        }
        else if (shared is not null) throw new ArgumentException("not what a CPU's engine shares with the others of its machine", nameof(shared));
        else
        {
            _told = new([]);
            _pairs = new();
            _machine = [.. GuestCpu.Hypervisor.NewShare(), null!]; // (and at its end, whether the CPUs run the guest's code unchanged)
        }
    }

    /// <summary>What the machine's other CPUs are made with.</summary>
#pragma warning disable CS9216 // (the lock goes as an object and is a Lock again before anything locks it: the constructor)
    public object Shared => new object[] { _told, _pairs, _machine };
#pragma warning restore CS9216

    /// <summary>
    /// What the CPUs' engines share of a virtual machine they run their code in (<see cref="CpuEngineOptions.Hypervisor"/>):
    /// one partition for the machine, with a virtual processor for each of them.
    /// </summary>
    internal object[] Machine => _machine;

    // Whether the CPUs run the guest's code unchanged (CpuEngine.Unchanged.cs), which all do or none: in the same
    // place, of the hypervisor that this host has. The first CPU decides, by whether it can; a string is why it cannot
    internal bool AllUnchanged(out string? not)
    {
        lock (_machine) not = _machine[^1] as string;
        return not is null;
    }

    /// <summary>A CPU cannot: whether none does then, since none does yet.</summary>
    internal bool NoneUnchanged(string why)
    {
        lock (_machine)
        {
            if (_machine[^1] is true) return false;
            _machine[^1] = why;
            return true;
        }
    }

    internal void SomeUnchanged()
    {
        lock (_machine) _machine[^1] = true;
    }

    /// <summary>
    /// A pair of 64-bit registers is compared and stored as one by no instruction that the runtime has: with several
    /// CPUs those go one at a time, which is atomic among themselves and not against a plain store in between.
    /// </summary>
    internal Lock Pairs => _pairs;

    internal void Add(CpuEngine engine)
    {
        lock (_told)
            if (Array.IndexOf(_told.Value!, engine.Told) < 0) Volatile.Write(ref _told.Value, [.. _told.Value!, engine.Told]);
    }

    internal void Remove(CpuEngine engine)
    {
        lock (_told) Volatile.Write(ref _told.Value, Array.FindAll(_told.Value!, tell => tell != engine.Told));
    }

    /// <summary>New code in a page of guest memory (its host address), announced on one engine's CPU.</summary>
    internal void Announce(CpuEngine from, nint page)
    {
        Action<nint> self = from.Told;
        foreach (Action<nint> tell in Volatile.Read(ref _told.Value!))
            if (tell != self) tell(page);
    }
}

/// <summary>Counters of an engine.</summary>
public readonly record struct CpuEngineStatistics(
    long Blocks, long Instructions, long CodeBytes, long StubBytes, TimeSpan TranslateTime, long NativeExits, long LinkExits,
    long IndirectMisses, long TlbFills, long HandBacks, long Invalidated, long PageRefills, long CacheFlushes, long Flushes, long Faults, long StoresIntoCode,
    long Announced = 0, long PagesChecked = 0, long TwoPageAccesses = 0, long Switches = 0, long BroughtBack = 0, TimeSpan SwitchTime = default,
    long HostInstructions = 0, long RegisterMaps = 0, long MapChanges = 0, long Veneers = 0,
    long CodeFlushes = 0, TimeSpan CodeFlushTime = default, long[]? HostInstructionsOf = null, long UnalignedLooks = 0,
    long IlBytes = 0, TimeSpan JitTime = default,
    long IlCompiledLater = 0, long IlStretches = 0, TimeSpan InBlocks = default, long IlPromoted = 0, TimeSpan JitWait = default, long IlPendingHits = 0,
    long OwnInstructions = 0, long OwnStretches = 0, long OwnLeftOver = 0, long OwnStepped = 0, long DecodedPages = 0)
{
    /// <summary>What the kinds of <see cref="HostInstructionsOf"/> are, in its order.</summary>
    public static readonly string[] KindNames = ["the guest's own", "looks into the TLB", "addresses", "registers in the engine's state", "the budget", "transfers", "emulated"];

    /// <summary>The counters of two engines together.</summary>
    public static CpuEngineStatistics operator +(CpuEngineStatistics a, CpuEngineStatistics b) => new(
        a.Blocks + b.Blocks, a.Instructions + b.Instructions, a.CodeBytes + b.CodeBytes, a.StubBytes + b.StubBytes, a.TranslateTime + b.TranslateTime,
        a.NativeExits + b.NativeExits, a.LinkExits + b.LinkExits, a.IndirectMisses + b.IndirectMisses, a.TlbFills + b.TlbFills, a.HandBacks + b.HandBacks,
        a.Invalidated + b.Invalidated, a.PageRefills + b.PageRefills, a.CacheFlushes + b.CacheFlushes, a.Flushes + b.Flushes, a.Faults + b.Faults,
        a.StoresIntoCode + b.StoresIntoCode, a.Announced + b.Announced, a.PagesChecked + b.PagesChecked, a.TwoPageAccesses + b.TwoPageAccesses,
        a.Switches + b.Switches, a.BroughtBack + b.BroughtBack, a.SwitchTime + b.SwitchTime, a.HostInstructions + b.HostInstructions,
        Math.Max(a.RegisterMaps, b.RegisterMaps), a.MapChanges + b.MapChanges, a.Veneers + b.Veneers,
        a.CodeFlushes + b.CodeFlushes, a.CodeFlushTime + b.CodeFlushTime,
        a.HostInstructionsOf is null ? b.HostInstructionsOf : b.HostInstructionsOf is null ? a.HostInstructionsOf : [.. a.HostInstructionsOf.Zip(b.HostInstructionsOf, (x, y) => x + y)],
        a.UnalignedLooks + b.UnalignedLooks, a.IlBytes + b.IlBytes, a.JitTime + b.JitTime,
        a.IlCompiledLater + b.IlCompiledLater, a.IlStretches + b.IlStretches, a.InBlocks + b.InBlocks, a.IlPromoted + b.IlPromoted,
        a.JitWait > b.JitWait ? a.JitWait : b.JitWait, a.IlPendingHits + b.IlPendingHits, // (the JIT's threads are the process's: the same for every engine)
        a.OwnInstructions + b.OwnInstructions, a.OwnStretches + b.OwnStretches, a.OwnLeftOver + b.OwnLeftOver, a.OwnStepped + b.OwnStepped, a.DecodedPages + b.DecodedPages);
}

/// <summary>
/// AArch64 user code as the host's machine code (x64, or arm64: CpuEngine.Arm64.cs): the code cache, the guest's pages as the engine knows them (a software TLB
/// for data, a slot per virtual page for code), and the loop that runs blocks and links them.
/// </summary>
/// <remarks>
/// The guest's registers are where the kernel has them (<c>struct kw_regs</c>: X0..X30, SP, pc, NZCV, ...), and
/// generated code works on that memory through R14. The engine's own state is behind R13, the instruction budget is
/// in R15 (R12 with a fixed offset, where R15 is the memory's base).
/// <para>
/// When is a block's code right? A block is made from one page of guest memory (the host address its virtual page
/// resolved to), and it may run while (a) its virtual page still resolves to that page and (b) the words it was made
/// from are what the page holds. A slot per virtual page says (a) holds: generated code enters a block of another
/// page only after comparing that page's slot (jumps within a page need nothing, whoever runs in a page came through
/// its slot), and a flush empties slots. (b) is checked when a slot is filled again, block by block, and when the
/// guest announces new code (IC IVAU). A store into a page that has blocks empties the page's slots first: the
/// write TLB never maps a page while a slot of it is filled, so such a store comes to the engine, and the next entry
/// into the page's code from elsewhere checks it. A block that fails is unlinked: its entry becomes a jump out.
/// </para>
/// </remarks>
public sealed unsafe partial class CpuEngine : IDisposable
{
    // (A slot is found by the low bits of its virtual page's number. With 65,536 of them half of the fills of a
    // compiler run were for two pages in use that wanted the same one: code lies 256 MiB apart often enough.)
    // (And 262,144 entries of the jump cache: with 65,536 half of its misses were for branches that wanted another's.)
    internal const int JcSize = 1 << 18, TlbSize = 65536, SlotCount = 1 << 20;

    // The guest's register file (struct kw_regs), from R14, which points 128 bytes into it.
    internal const int RegsBias = 128;
    internal static int Reg(int g) => g * 8 - RegsBias;
    internal const int OffPc = 256 - RegsBias, OffNzcv = 264 - RegsBias, OffFpcr = 268 - RegsBias, OffFpsr = 272 - RegsBias, OffTpidr = 280 - RegsBias;
    internal static int Vreg(int n) => 288 - RegsBias + 16 * n;
    internal const int FpsrQc = 1 << 27, FpsrIoc = 1, FpsrIxc = 1 << 4;
    // What MSR keeps of FPSR (QC, IDC, IXC, UFC, OFC, DZC, IOC) and of FPCR (AHP, DN, FZ, the rounding mode): kwemu's
    internal const int FpsrMask = 0x0800009F, FpcrMask = 0x07C00000;

    // The engine's state, from R13.
    internal const int SFlags = 0, SBudget = 8, SIrq = 16, SInfo = 24, SInfo2 = 32, SResume = 40, SSpBase = 48, SSpLimit = 56, SScratch = 64;
    // (blocks made as CIL, which have no miss sites: the register file that generated code runs on, for the code
    // after a guest call to take anew, so that nothing of the method lives across the call)
    internal const int SRegs = SResume;
    internal const int SExclAddr = 80, SExclSize = 88;   // the exclusive monitor: the address (all ones: closed) and the bytes
    internal const int SMxcsr = 92, SMxcsrClean = 96;    // MXCSR as generated code left it, and as it starts with
    // Several CPUs: a word another CPU's engine sets to have this one leave generated code at its next block; what
    // the load-exclusive read; a word to exchange with, for a barrier; a word that stays zero
    internal const int SPoll = 100, SExclValue = 104, SBarrier = 112, SZero = 120;
    internal const int SConst = 128, ConstCount = 504;    // 16-byte constants of generated code
    // The jump cache: an entry is a guest pc (all ones, or zero but in the first entry: none; EmptyAtZero), the code
    // for it, and the id of the page the code is of
    internal const int SGroup = SConst + ConstCount * 16, GroupSlots = 16; // what to add to an address, by group of accesses of the block that runs
    internal const int SSlots = SGroup + GroupSlots * 8, SJc = SSlots + SlotCount * 4, JcEntry = 32;
    // The data TLBs: an entry is the page's guest address (all ones, or zero but in the first and the last entry:
    // none; EmptyAtZero) and what to add to an address in it
    internal const int STlbR = SJc + JcSize * JcEntry, STlbW = STlbR + TlbSize * 16;
    // A window of guest memory for an access that lies in two pages (Bounce), and what to add to a guest address in it
    internal const int SBounce = STlbW + TlbSize * 16, BounceBytes = 128, BounceBefore = 32, SBounceAddend = SBounce + BounceBytes;
    internal const int SSpFloor = SBounceAddend + 8; // the lowest address of the host's stack that guest calls may push to (0: none known)
    internal const int SHost = SSpFloor + 8;    // the host instructions that generated code has counted itself running
    // Blocks made as CIL: the return addresses of the guest calls that are calls of the host (IlTranslator.CallTo)
    internal const int SRetDepth = SHost + 8, SRetStack = SRetDepth + 8, RetDepth = 512;
    // The clock that the guest's counter is (CpuEngine.Clock): where it starts, in the stopwatch's ticks, and what it
    // reads there, in nanoseconds; generated code that reads the counter itself computes with them (EmitStubs)
    internal const int SClock = SRetStack + RetDepth * 8;
    // (the interpreter's lap, CpuEngine.Interpreter.cs: here so that the forms as methods find it by the state)
    internal const int SLap = SClock + 16, LapBytes = 128;
    internal const int StateSize = SLap + LapBytes;

    internal const int ExitLink = 1, ExitIndirect = 2, ExitSyscall = 3, ExitBudget = 4, ExitUnsupported = 5, ExitTlbMiss = 6, ExitGone = 7, ExitHandBack = 8, ExitPlain = 9, ExitCode = 10, ExitBounce = 11,
        ExitNotKept = 12, // (from the entry that tests the Windows convention elsewhere: a register it keeps came back changed)
        ExitReturn = 13,  // (blocks made as CIL: a guest return to the block that called, IlTranslator.Return)
        ExitPromote = 14, // (blocks made as CIL: entered so often that its region is made, CpuEngine.Promote)
        ExitFault = 15,   // (in a virtual machine: a guest page fault, the instruction's record says where, CpuEngine.Hypervisor.cs)
        ExitCounter = 16; // (MRS CNTVCT_EL0 where the counter is a clock: the engine reads it, CpuEngine.CounterRead)
    internal const int MissOfGroup = 1 << 13;
    // A group's check for stores, made by a load: where the page may not be written, that is no fault of the
    // load's. The block goes on in its plain form then; from bit 24 of the site's word, how often that was so
    internal const int MissOfOthers = 1 << 14, MissFailedShift = 24, MissFailedMost = 4;

    /// <summary>
    /// What follows the call of a miss stub, for the engine to read: the access (bit 0: a store; bits 1 to 12: its
    /// bytes; <see cref="MissOfGroup"/>: it is a group's, made by the instruction for the group's range; from bit 16 (seven bits) the instructions to give back to the budget if
    /// the instruction does not run here), where the instruction's code starts (relative to this field's end), and
    /// the instruction's pc.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct MissSite
    {
        public int Info, Resume;
        public ulong Pc;
    }

    private static readonly int[] s_hostRegsX64 = [Asm.RBX, Asm.RSI, Asm.RDI, Asm.R8, Asm.R9, Asm.R10, Asm.R11, Asm.RBP, Asm.R12];
    private static readonly int[] s_mappedX64 = [31, 0, 1, 8, 9, 19, 20, 2, 10, 21];

    internal sealed class PageCode
    {
        public uint Id;
        public ulong Vpage;
        public byte* Source;
        public RegisterMap Map = null!; // the register map its blocks are made for
        public SourcePage Of = null!;
        // The page's blocks, in no order, and the places of the first BlockCount by where they start and their form
        // (Key: twelve bits): the engine looks a block up at every exit, and a page's own few are nearer than all of
        // them together. A place is found by the key in a table of open addressing, no more than half full, whose
        // entries are the key and the place (key << 16 | place + 1; 0: none). (A dictionary and a list of the blocks
        // were 30 MiB of a compiler run's heap, and as much again in the arrays that they had grown out of.)
        private Block[] _blocks = [];
        private uint[] _places = [];
        private int _shift; // (32 less the bits of the table's size)
        public int BlockCount;
        // The blocks that stand for a region of another page (made as CIL: CpuEngine.Install), which no key finds,
        public List<Block>? Shadows;
        // and (rarely there) the blocks of a key that were unlinked, every one: their entries jump to the block
        // that has the key now, which makes the next one's entry theirs again when it goes. The one block, as most
        // keys have, or a list of them
        public Dictionary<int, object>? Dead;
        // (CpuEngineOptions.IlHot and NativeHot) how often code not made yet was reached, by instruction of the page,
        // in four bits each, eight or sixteen, by how often that is to be (CpuEngine.BlockThere); BlockThere
        // where the page has a block (the engine's interpreter goes by it: CpuEngine.Interpreter.cs)
        public byte[]? Heat;
        public byte[]? Arrivals; // (stretches, CpuEngine.Unchanged.cs) how often a stretch came to code of the page that has no block, by instruction
        public byte Life;           // for how many turns of its address space its slot comes back unasked (CpuEngine.Asked),
        public ushort AskedAt;      // and the turn in which it was asked for last

        /// <summary>The blocks that a key finds, in no order (one that goes takes the place of the last).</summary>
        public ReadOnlySpan<Block> Blocks => new(_blocks, 0, BlockCount);

        /// <summary>All its blocks, those that stand for a region of another page too: what a store into the page is checked against.</summary>
        public int Count => BlockCount + (Shadows?.Count ?? 0);

        /// <summary>The block that starts at a key's place in its form.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBlock(int key, [NotNullWhen(true)] out Block? block) => (block = BlockAt(key)) is not null;

        /// <summary>The block that starts at a key's place in its form, or null.</summary>
        /// <remarks>
        /// The engine's most frequent question, some ten million times in a compiler run, so: the block is the
        /// result (given through an out parameter it was stored with a call of the runtime's, which cannot tell
        /// where the parameter points), and the table's entries are read without their bounds looked at, which the
        /// table's size and its shift keep them in (<see cref="Grow"/>; a place is one of the first BlockCount).
        /// </remarks>
        public Block? BlockAt(int key)
        {
            uint[] places = _places;
            if (places.Length == 0) return null;
            ref uint first = ref MemoryMarshal.GetArrayDataReference(places);
            for (int i = Home(key), mask = places.Length - 1; ; i = (i + 1) & mask)
            {
                uint entry = Unsafe.Add(ref first, i);
                if (entry == 0) return null;
                if (entry >> 16 == (uint)key) return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_blocks), (int)(entry & 0xFFFF) - 1);
            }
        }

        public bool HasBlock(int key) => BlockAt(key) is not null;

        /// <summary>A block at a key that has none.</summary>
        public void AddBlock(int key, Block block)
        {
            if ((BlockCount + 1) * 2 > _places.Length) Grow();
            if (BlockCount == _blocks.Length) Array.Resize(ref _blocks, Math.Max(4, BlockCount * 2));
            int i = Home(key);
            for (; _places[i] != 0; i = (i + 1) & (_places.Length - 1))
                if (_places[i] >> 16 == (uint)key) throw new InvalidOperationException($"the page has a block at {key:x} already");
            _blocks[BlockCount] = block;
            _places[i] = (uint)key << 16 | (uint)++BlockCount;
        }

        /// <summary>A block goes, by its key, where that is the block's: the last block takes its place.</summary>
        public bool RemoveBlock(Block block)
        {
            int key = block.Key, i = Find(key);
            if (i < 0 || _blocks[(int)(_places[i] & 0xFFFF) - 1] != block) return false;
            int place = (int)(_places[i] & 0xFFFF) - 1, last = --BlockCount;
            // (open addressing: what comes after the empty entry and belongs before it moves up)
            int mask = _places.Length - 1;
            for (int j = (i + 1) & mask; _places[j] != 0; j = (j + 1) & mask)
            {
                int home = Home((int)(_places[j] >> 16));
                if (((j - home) & mask) >= ((j - i) & mask))
                {
                    _places[i] = _places[j];
                    i = j;
                }
            }
            _places[i] = 0;
            if (place != last)
            {
                Block moved = _blocks[last];
                _blocks[place] = moved;
                int other = moved.Key;
                _places[Find(other)] = (uint)other << 16 | (uint)(place + 1);
            }
            _blocks[last] = null!;
            return true;
        }

        private int Home(int key) => (int)((uint)key * 0x9E3779B1u >> _shift);

        private int Find(int key)
        {
            if (_places.Length != 0)
                for (int i = Home(key); _places[i] != 0; i = (i + 1) & (_places.Length - 1))
                    if (_places[i] >> 16 == (uint)key) return i;
            return -1;
        }

        private void Grow()
        {
            uint[] old = _places;
            int size = Math.Max(8, old.Length * 2);
            _places = new uint[size];
            _shift = 32 - BitOperations.Log2((uint)size);
            foreach (uint entry in old)
            {
                if (entry == 0) continue;
                int i = Home((int)(entry >> 16));
                while (_places[i] != 0) i = (i + 1) & (size - 1);
                _places[i] = entry;
            }
        }
    }

    /// <summary>
    /// A page of guest memory that code was made from, at whatever virtual pages. Once its blocks have been checked
    /// twice the engine keeps the page as it was then: while the page still holds just that, no block needs a look.
    /// </summary>
    internal sealed class SourcePage
    {
        public readonly List<PageCode> Codes = [];
        public byte* Snapshot;      // the page as it was when its blocks were checked last, or null
        public bool SnapshotValid;  // every block of the page is made from what the snapshot holds
        public int Checks;
        public bool Protected;      // the page is among _codeSources: no write-TLB entry holds it
        public nint Ops;            // the interpreter's decoded form of the page's instructions (CpuEngine.Interpreter.Decode.cs), or 0
        public bool OpsAsked;       // and whether the interpreter has started in the page since the ops' turn to go came last
        public bool OpsOfSnapshot;  // every op is of the word that the snapshot holds at its place: a page that is what its snapshot holds needs no look at its ops
        public bool Compared;       // and every block made from it has been compared with it since it is,
        public uint ComparedAt;     // at this count of the kernel's flushes
        public RegisterMap? Liked;  // the register map of the address space that last settled on one while it ran this page's code
        public bool Contested;      // (address spaces have settled on different ones: every program's pages, a C library's)
    }

    /// <summary>
    /// The forms a block's code can have: with its accesses in groups (Translator.Groups.cs), with every access
    /// checked on its own, and one instruction alone whose memory is the engine's window (<see cref="Bounce"/>).
    /// </summary>
    internal enum Form : byte { Grouped, Plain, Bounced }

    internal sealed class Block
    {
        public PageCode Page = null!;
        public nint Entry;            // 0: no code, InterpCount instructions from Pc are the interpreter's
        // in the arena: Count words (InterpCount, without code), the first of which is the block's first
        // instruction (CpuEngine.FirstWordOf), then DepsCount pairs of (offset in the page, word)
        public int SourceAt, DepsAt;
        public ulong Refers;          // how often its code refers to each guest register: two bits each, 3 for three and more
        // Where it starts in its page and its form (the key its page finds it by: Key), and whether it is pending
        // and gone, in sixteen bits; its counts in sixteen each. All written by the engine's own thread only (the
        // JIT's threads read whether a block is gone). A block is 64 bytes so, and a compiler run has half a
        // million of them: it was 96 while its pc, its first word and the block of its pc before it were its own
        // (those are in its page, the arena, and its page's Dead) and its counts had 32 bits each.
        private ushort _bits, _count, _interpCount, _depsCount;
        private const int PendingBit = 1 << 12, GoneBit = 1 << 13;
        /// <summary>The key its page finds it by: its form, and its instruction in the page.</summary>
        public int Key => _bits & 0xFFF;
        public ulong Pc { get => Page.Vpage << 12 | (ulong)(_bits & 0x3FF) << 2; set => _bits = (ushort)(_bits & ~0x3FF | (int)(value >> 2) & 0x3FF); }
        public Form Form { get => (Form)(_bits >> 10 & 3); set => _bits = (ushort)(_bits & ~0xC00 | (int)value << 10); }
        /// <summary>(made as CIL) Not compiled yet: with the JIT, in the background,</summary>
        public bool Pending { get => (_bits & PendingBit) != 0; set => _bits = (ushort)(value ? _bits | PendingBit : _bits & ~PendingBit); }
        /// <summary>and unlinked meanwhile.</summary>
        public bool Gone { get => (_bits & GoneBit) != 0; set => _bits = (ushort)(value ? _bits | GoneBit : _bits & ~GoneBit); }
        public int Count { get => _count; set => _count = checked((ushort)value); }
        public int InterpCount { get => _interpCount; set => _interpCount = checked((ushort)value); }
        public int DepsCount { get => _depsCount; set => _depsCount = checked((ushort)value); }
        // What only blocks made as CIL have, and of those the few that are compiled in the background, are regions
        // or stand for one: beside the block, where there is any of it. A block of machine code has none.
        private Rare? _rare;
        private sealed class Rare
        {
            public object? Method;
            public List<nint>? Incoming, SelfCells;
            public int PendingHits;
            public bool Promoted;
            public Block? Replaces, Owner;
            public List<(PageCode Page, int DepsAt, int DepsCount)>? Others;
            public List<Block>? Shadows;
        }
        private Rare? RareFor(bool any) => any ? _rare ??= new Rare() : _rare;
        /// <summary>Made as CIL: its dynamic method (which keeps the code at Entry),</summary>
        public object? Method { get => _rare?.Method; set { if (RareFor(value is not null) is { } r) r.Method = value; } }
        /// <summary>and the cells that have been linked to it;</summary>
        public List<nint>? Incoming { get => _rare?.Incoming; set { if (RareFor(value is not null) is { } r) r.Incoming = value; } }
        /// <summary>while it waits for the JIT: how often it has been reached (and interpreted);</summary>
        public int PendingHits { get => _rare?.PendingHits ?? 0; set { if (RareFor(value != 0) is { } r) r.PendingHits = value; } }
        /// <summary>and its jumps to itself, to link once it is;</summary>
        public List<nint>? SelfCells { get => _rare?.SelfCells; set { if (RareFor(value is not null) is { } r) r.SelfCells = value; } }
        /// <summary>its region asked for (made as CIL, entries counted),</summary>
        public bool Promoted { get => _rare?.Promoted ?? false; set { if (RareFor(value) is { } r) r.Promoted = value; } }
        /// <summary>or, a region being made, the block whose code it is to replace;</summary>
        public Block? Replaces { get => _rare?.Replaces; set { if (RareFor(value is not null) is { } r) r.Replaces = value; } }
        /// <summary>a region across pages: what it rests on in others,</summary>
        public List<(PageCode Page, int DepsAt, int DepsCount)>? Others { get => _rare?.Others; set { if (RareFor(value is not null) is { } r) r.Others = value; } }
        /// <summary>and the blocks there that stand for it (no code, its words of that page),</summary>
        public List<Block>? Shadows { get => _rare?.Shadows; set { if (RareFor(value is not null) is { } r) r.Shadows = value; } }
        /// <summary>or such a block: the region it stands for.</summary>
        public Block? Owner { get => _rare?.Owner; set { if (RareFor(value is not null) is { } r) r.Owner = value; } }
    }

    /// <summary>
    /// A list that grows by chunks and is never copied: what generated code names by its index (a jump's site) is
    /// two million entries in a compiler run, and a list's one array was that much again whenever it doubled.
    /// </summary>
    internal sealed class Chunked<T> where T : struct
    {
        private const int Bits = 11; // (a chunk of sites is 32 KiB: not of the large object heap)
        private T[][] _chunks = new T[16][];
        public int Count { get; private set; }

        public T this[int index] => _chunks[index >> Bits][index & ((1 << Bits) - 1)];

        public void Add(T item)
        {
            int chunk = Count >> Bits;
            if (chunk == _chunks.Length) Array.Resize(ref _chunks, chunk * 2);
            (_chunks[chunk] ??= new T[1 << Bits])[Count++ & ((1 << Bits) - 1)] = item;
        }

        /// <summary>Empty, and (but for the first) its chunks the collector's.</summary>
        public void Clear()
        {
            Array.Clear(_chunks, 1, _chunks.Length - 1);
            Count = 0;
        }
    }

    /// <summary>
    /// A jump that leaves for a block of another page, or one that is not made yet: the jump to patch and the
    /// word that says which page it was linked for (or 0: none), both by where they are in the code cache
    /// (<see cref="AddSite"/>, <see cref="InCode"/>), and where the jump leads. 16 bytes, of which a compiler run
    /// has two thirds of a million: as addresses the two were 24.
    /// </summary>
    internal struct Site
    {
        public uint Patch, Guard;
        public ulong Target;
    }

    /// <summary>Where a block leaves for its plain form (Translator.Groups.cs): the jump to patch, by where it is in the code cache, and the pc to go on at.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PlainSite
    {
        public uint Patch;
        public ulong Pc;
    }

    /// <summary>A place in the code cache, by how far in it is (0: none).</summary>
    private byte* InCode(uint at) => at != 0 ? _code + at : null;

    private uint CodeAt(nint address) => address != 0 ? checked((uint)((byte*)address - _code)) : 0;

    /// <summary>A site for a jump that leaves (the jump to patch, the word of its guard or 0, its target): its index, which generated code names it by.</summary>
    internal int AddSite(nint patchAt, nint guardAt, ulong target)
    {
        Sites.Add(new Site { Patch = CodeAt(patchAt), Guard = CodeAt(guardAt), Target = target });
        return Sites.Count - 1;
    }

    /// <summary>A site where a block leaves for its plain form: its index.</summary>
    internal int AddPlainSite(nint patchAt, ulong pc)
    {
        PlainSites.Add(new PlainSite { Patch = CodeAt(patchAt), Pc = pc });
        return PlainSites.Count - 1;
    }

    internal readonly CpuEngineOptions Opt;
    /// <summary>
    /// Which guest registers the host's registers hold, with the ways into generated code and out of it that load
    /// and store just those. Blocks are made for one such choice and enter each other only within it: a page's
    /// code is made anew for every choice it runs under (<see cref="PageCode.Map"/>).
    /// </summary>
    internal sealed class RegisterMap
    {
        public int Id;
        public CodeSide Side = null!;              // where its code runs
        public uint Guests;                        // the guest registers held, as bits
        public readonly int[] Host = new int[32];  // by guest register: its host register, or -1 (in the register file)
        public byte* ExitCommon, ExitLinkCommon, ExitPlainCommon, IndirectMiss, TlbMiss, TlbMissJumped, FaultExit;
        public byte* CounterCall; // (x64: the counter by a call, where generated code reads it itself, CpuEngine.CounterCalls)
        // (arm64: the ways out are made once for each region of the cache, as a region's blocks come to need them)
        public Arm64Exits[] Exits = [];
        public bool[] HasExits = [];
        public delegate* unmanaged<byte*, byte*, byte*, byte*, int> Enter;
    }

    /// <summary>The map of the address space that is the CPU's now.</summary>
    internal RegisterMap Map = null!;
    private readonly List<RegisterMap> _maps = [];
    private RegisterMap? _mapWanted;
    private byte* _stubP, _stubEnd;
    private long _mapChanges;
    internal readonly Asm A = new();
    internal byte* ColdP;
    internal readonly Chunked<Site> Sites = new();
    // (arm64: by a site's index, the conditional branch that leads to its jump, which reaches less far, or 0. Not
    // in the site itself: x64 has none, and a compiler run two million sites)
    internal readonly Chunked<nint> SiteConds = new();
    internal readonly Chunked<PlainSite> PlainSites = new();
    internal PageCode? Translating;

    private readonly IGuestPages _pages;
    private readonly byte* _state, _code, _hotEnd, _codeEnd;
    private int _stateBytes;
    internal byte* State => _state;
    private readonly int _codeBytes;
    private byte* _hotStart, _coldStart;
    // A call with the runtime's transition out of managed code: generated code runs for as long as a slice lasts and
    // touches no managed memory, so a garbage collection must not wait for it (which SuppressGCTransition would have
    // it do: that is for calls of under a microsecond)
    private readonly bool _managed, _alone; // no machine code of the engine's own: blocks made as CIL, or no blocks at all
    private ITranslator _translator; // (the side's: Turn)
    private readonly Translator? _classes; // (the x64 translator, for what it knows of every instruction: not on arm64)
    // The page that each slot holds, or held last (an emptied slot is mostly given its page again): by the page's
    // id, which is the slot's own while it is filled. Address space whose words are touched where a slot is used,
    // a few pages of it (an array of the pages was 8 MiB of every CPU's heap, all of it in use once FlushCode had
    // cleared it). The pages by their ids, from _firstPageId on: FlushCode lets those before go.
    // The slot history shares its zeroed mapping with the TLB bookkeeping. After the slots come a head
    // per write chain, a next link and a chain number per entry, then age and life for reads and writes.
    private const int WriteChains = 1 << 16;
    private nuint HistoryBytes => (nuint)((SlotCount + WriteChains + 2 * Opt.TlbEntries) * sizeof(int) + 2 * sizeof(TlbAge) * Opt.TlbEntries);
    private readonly uint* _history;
    private readonly int* _writeFirst, _writeNext, _writeOn;
    private readonly TlbAge* _tlbAges;
    private PageCode[] _byId = new PageCode[256];
    private int _byIdCount;
    private uint _firstPageId = 1;

    private PageCode? PageOfId(uint id) => id >= _firstPageId ? _byId[(int)(id - _firstPageId)] : null;

    /// <summary>The page that a slot holds, or held last.</summary>
    private PageCode? SlotPage(int index) => PageOfId(_slotWas[index]);

    /// <summary>
    /// What code has to itself that runs in one place: the engine's code is made for the host itself or for a virtual
    /// machine of the host's hypervisor, and an engine whose machine leaves by exits has code of both kinds
    /// (CpuEngine.Hypervisor.cs, stretches). Code of one kind enters no other: it goes on where a slot holds the page it
    /// was made for, and the slots and the jump cache are each side's own, as the pages' blocks are
    /// (<see cref="PageCode.Map"/>). Everything else is the engine's, whatever runs: what a page's code was made from,
    /// which pages come by the engine for their stores, the TLB, the guest's registers, the cache that the code is in.
    /// </summary>
    internal sealed class CodeSide
    {
        public bool InVm;
        public ITranslator Translator = null!;
        public bool Tiered;                          // code is interpreted till it is hot (_tiered)
        public int SlotsAt, JumpsAt;                 // from R13: the slots, and the jump cache
        public uint* Slots, SlotWas;                 // the slots, and the page that each holds, or held last
        public byte* AgeSlot;                        // one plus the age while listed, zero when absent (and at the maximum age)
        public readonly List<int> FilledSlots = [];
    }

    private readonly CodeSide[] _sides;
    // The side whose code is made and run now (Turn), and what of it is asked for all the time
    private CodeSide _side;
    private uint* _slots, _slotWas;
    private byte* _ageSlot;
    private List<int> _filledSlots;
    internal int SlotsAt, JumpsAt;
    private readonly Dictionary<(ulong Vpage, nint Source, int Map), PageCode> _pageCodes = [];
    private readonly Dictionary<nint, SourcePage> _bySource = [];
    // The blocks' source words (ArenaAdd), in chunks: a place in it is its chunk's number and the place in the chunk.
    // (One array that doubled as it grew was copied whenever it did, 64 MiB of it at the end of a compiler run and as
    // much again in all the arrays before, and the large object heap kept the holes they left.)
    private const int ArenaChunkBits = 14; // (a chunk is 64 KiB: not of the large object heap)
    private readonly List<uint[]> _arena = [];
    private int _arenaUsed; // (in the last chunk)
    private uint _nextPageId = 1;
    private long _translatedBlocks, _translatedInsns, _translateTicks, _nativeExits, _linkExits, _indirectMisses, _tlbFills, _handBacks, _invalidated, _refills, _cacheFlushes, _flushes;

    /// <summary>After <see cref="CpuExit.Unsupported"/> or <see cref="TranslateResult.Interpreted"/>: how many instructions from pc are the interpreter's.</summary>
    public int ExitCount { get; private set; }
    /// <summary>After <see cref="CpuExit.Unsupported"/> or <see cref="TranslateResult.Interpreted"/>: the first of them.</summary>
    public uint ExitWord { get; private set; }
    /// <summary>After <see cref="CpuExit.Fault"/>: an address in the page that the access may not make.</summary>
    public ulong FaultAddress { get; private set; }
    /// <summary>After <see cref="CpuExit.Fault"/>: whether the access is a store (or an atomic instruction, which needs to write).</summary>
    public bool FaultWrite { get; private set; }
    /// <summary>Of a <see cref="CpuExit.Fault"/>: the page at pc is not one the guest may run code from.</summary>
    public bool FaultExec { get; private set; }

    /// <summary>
    /// Whether this process can have an engine that makes machine code: x64 code for Linux and for Windows (their
    /// two calling conventions at its entry, mmap or VirtualAlloc for its memory), which uses LZCNT, TZCNT and, for
    /// vectors and floating point, AVX2; arm64 code for those two and for macOS, where macOS lets the process run it.
    /// </summary>
    public static bool IsSupported => Supports(DefaultHost);

    /// <summary>
    /// Whether this process can have an engine whose blocks are made as CIL (<see cref="CpuBackend.Il"/>), on any
    /// architecture: a 64-bit runtime that compiles dynamic methods.
    /// </summary>
    public static bool IlSupported => Environment.Is64BitProcess && RuntimeFeature.IsDynamicCodeCompiled && IlTranslator.Available;

    /// <summary>
    /// Whether this process can have an engine that makes no blocks and interprets everything
    /// (<see cref="CpuBackend.None"/>): any 64-bit process.
    /// </summary>
    public static bool AloneSupported => Environment.Is64BitProcess;

    /// <summary>
    /// Whether an engine that makes no blocks runs its interpreter's forms as methods that jump to one another
    /// here (<see cref="CpuEngineOptions.Threaded"/>, CpuEngine.Interpreter.Threaded.cs): where the runtime's JIT
    /// makes a jump of a call that a method ends in. Asked of the runtime once.
    /// </summary>
    public static bool ThreadedSupported => AloneSupported && FormsJump();

    /// <summary>Why a process has no engine that makes code of the instruction set (<see cref="Supports"/>), for a message that says so.</summary>
    internal static string WhyNot(Architecture host) => MacOSForbids(host)
        ? "macOS lets this process run no code that is not signed, since its executable has a hardened runtime without the entitlement com.apple.security.cs.allow-unsigned-executable-memory. The dotnet command is such an executable; the application's own is not, unless it was signed so"
        : "it makes x64 code, with AVX2, LZCNT and BMI1, for Linux and Windows, and arm64 code for Linux, Windows and macOS";

    /// <summary>Whether this process can have an engine that makes code of the instruction set (<see cref="CpuEngineOptions.HostArchitecture"/>).</summary>
    public static bool Supports(Architecture host) => host switch
    {
        Architecture.X64 => RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
            && System.Runtime.Intrinsics.X86.Lzcnt.X64.IsSupported && System.Runtime.Intrinsics.X86.Bmi1.X64.IsSupported
            && System.Runtime.Intrinsics.X86.Avx2.IsSupported,
        // (arm64 code on its own CPU, or on an emulated one where there is a Unicorn to load)
        Architecture.Arm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || MacOSRunsUnsignedCode : Arm64Emulated.IsAvailable,
        _ => false,
    };

    /// <summary>
    /// Whether an engine of <see cref="DefaultHost"/> runs its code on an emulated CPU, not on the process's own:
    /// arm64 code asked for where the process is not arm64 (<see cref="CpuEngineOptions.HostArchitecture"/>).
    /// </summary>
    public static bool DefaultHostIsEmulated => DefaultHost != RuntimeInformation.ProcessArchitecture;

    /// <summary>The instruction set an engine makes code of unless its options say otherwise.</summary>
    public static Architecture DefaultHost { get; } = Environment.GetEnvironmentVariable("RULIDOT_CPU_HOST") switch
    {
        "arm64" => Architecture.Arm64,
        "x64" => Architecture.X64,
        _ => RuntimeInformation.ProcessArchitecture,
    };

    /// <summary>
    /// Whether the host checks every return against a shadow stack (Windows' hardware-enforced stack protection,
    /// which a .NET executable asks for since .NET 9 and has on CPUs with shadow stacks). Generated code then
    /// makes no calls of its own. A guest call made as a host call is paired with the guest's return only when the
    /// guest returns where it was called from, and what is on the stack when generated code is left is dropped:
    /// the shadow stack would keep all of it, and the return that leaves the engine would not be the one it
    /// expects. (In the compatibility mode, which is what the policy's first bit says, such a return in code that
    /// no module holds is not fatal. It is still an exception for Windows to judge, each time.)
    /// </summary>
    public static bool ReturnsAreChecked { get; } = OperatingSystem.IsWindows() && ShadowStackPolicy();

    /// <summary>Guest calls and returns as the host's own: what the options ask for, where the host allows it.</summary>
    internal bool CallRet => Opt.CallRet && (!ReturnsAreChecked || (_side.InVm && GuestCpu.Hypervisor.Setting("_CALLRET") != "0"));

    private int _stubCalls, _stubReturns;

    /// <summary>
    /// The calls and returns of the host's in the code of the blocks made so far. Without <see cref="CallRet"/>
    /// there are none: the one return that is left is the exit's, which meets the call that entered the engine.
    /// </summary>
    internal (int Calls, int Returns) HostCallsInBlocks => Arm ? (A64.Calls - _stubCalls, A64.Returns - _stubReturns) : (A.Calls - _stubCalls, A.Returns - _stubReturns);

    private static bool ShadowStackPolicy()
    {
        const int ProcessUserShadowStackPolicy = 15;
        uint flags = 0; // PROCESS_MITIGATION_USER_SHADOW_STACK_POLICY: bit 0 is EnableUserShadowStack
        try
        {
            return GetProcessMitigationPolicy(GetCurrentProcess(), ProcessUserShadowStackPolicy, &flags, sizeof(uint)) != 0 && (flags & 1) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false; // (a Windows before the policy: no shadow stacks either)
        }
    }

    public CpuEngine(CpuEngineOptions options, IGuestPages pages)
    {
        Opt = options;
        _pages = pages;
        // (the guest's code as it is, in a virtual machine: then what is made here is an engine that makes no blocks)
        if (options.Hypervisor && UnchangedHost) StartUnchanged();
        bool il = options.Backend == CpuBackend.Il && !RunsUnchanged;
        // (unchanged, an engine makes blocks only for the stretches between the kernel's calls)
        _alone = options.Backend == CpuBackend.None || (RunsUnchanged && !_stretching);
        _managed = il || _alone;
        if (_alone ? !AloneSupported : il ? !IlSupported : !Supports(options.HostArchitecture))
            throw new PlatformNotSupportedException(_alone ? "the guest CPU engine needs a 64-bit process" : il ? "blocks made as CIL need a 64-bit runtime that compiles dynamic methods" : $"the guest CPU engine can make no machine code in this process: {WhyNot(options.HostArchitecture)}");
        if (_alone && (!options.Complete || options.FixedOffset)) throw new ArgumentException("an engine that makes no blocks runs everything itself, on the TLB (Complete, and not FixedOffset)");
        // (blocks made as CIL, or none: no code of either instruction set)
        Arm = !_managed && options.HostArchitecture == Architecture.Arm64;
        if (options.TlbEntries is < 16 or > TlbSize || (options.TlbEntries & (options.TlbEntries - 1)) != 0) throw new ArgumentException("the TLB's entries: a power of two from 16 to 65536");
        _history = (uint*)MapMemory(HistoryBytes, exec: false, commit: true, large: false);
        _writeFirst = (int*)(_history + SlotCount);
        _writeNext = _writeFirst + WriteChains;
        _writeOn = _writeNext + Opt.TlbEntries;
        _tlbAges = (TlbAge*)(_writeOn + Opt.TlbEntries);
        StartSecond();
        _side = new CodeSide { SlotsAt = SSlots, JumpsAt = SJc, SlotWas = _history, AgeSlot = (byte*)NativeMemory.AllocZeroed(SlotCount) };
        _sides = [_side];
        _filledSlots = _side.FilledSlots;
        _stateBytes = StateSize;
        if (_managed)
        {
            // Blocks made as CIL: no machine code of the engine's own, so no cache for it and no ways in and out,
            // nothing of x64 or arm64 (CpuEngine.Il.cs). The one register map is a name for the pages' code.
            // As for _slotWas, map zeroed pages on demand. Clearing the entire state touched 14 MiB per CPU,
            // including an 8 MiB jump cache that the interpreter never uses (apart from EmptyAtZero).
            _state = (byte*)MapMemory(StateSize, exec: false, commit: true, large: false);
            Map = _lives.Map = new RegisterMap { Id = 0, Side = _side };
            Array.Fill(Map.Host, -1);
            _maps.Add(Map);
        }
        else
        {
            // (generated code in a virtual machine: the machine first, since what is made, the ways in and out too, is made for it)
            if (options.Hypervisor && !UnchangedHost) MakeHypervisor();
            _side.InVm = _vm is not null;
            if (_vm is not null && StretchMost > 0 && CanStretch(options)) _sides = [_side, NewHostSide()];
            // (x64 code that is not in a virtual machine can call the runtime's function for the stopwatch's ticks, where
            // there is one to call by System V's convention and generated code makes calls at all)
            _counterCall = !Arm && _vm is null && CallRet && !Opt.WindowsAbi && s_counterHelper != 0;
            _state = (byte*)MapMemory((nuint)_stateBytes, exec: false, commit: true, own: _vm is not null);
            if (PollShim) *(int**)(_state + A64CachePoll) = _cachePoll;
            _codeBytes = options.CodeCacheBytes;
            _code = OperatingSystem.IsMacOS() ? MapCodeMacOS((nuint)_codeBytes, out _toWritable) : (byte*)MapMemory((nuint)_codeBytes, exec: true, commit: !OperatingSystem.IsWindows(), own: _vm is not null);
            A64.ToWritable = _toWritable;
            _codeEnd = _code + _codeBytes;
            // (x64: a guest instruction is 28 bytes of code and 13 of stubs. arm64: what rarely runs is behind each
            // block's own code, within the reach of its branches, and there is no far part to speak of)
            _hotEnd = Arm ? _codeEnd - (1 << 17) : _code + _codeBytes / 16 * 11;
            if (Arm && RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            {
                // (the code's memory is given to the emulated CPU region by region, as blocks come to be written there)
                Emulated = new Arm64Emulated();
                Emulated.Map(_state, StateSize);
                Emulated.Map(_code, (nuint)Math.Min(StubBytes, _codeBytes / 64));
            }
            HotP = _code;
            ColdP = _hotEnd;
            // Windows charges memory when it is committed, used or not: there the cache is committed as it fills
            _hotCommitted = OperatingSystem.IsWindows() ? _code : _hotEnd;
            _coldCommitted = OperatingSystem.IsWindows() ? _hotEnd : _codeEnd;
            CommitCode();
            // The ways in and out, one set for each register map: the first now, the others as address spaces ask for them
            _stubP = HotP;
            _stubEnd = _stubP + Math.Min(StubBytes, _codeBytes / 64);
            if (!Arm)
            {
                // vzeroupper; ret (see _cleanUpper)
                _cleanUpper = (delegate* unmanaged[SuppressGCTransition]<void>)_stubP;
                new Span<byte>(_stubP, 64).Fill(0xCC);
                _stubP[0] = 0xC5; _stubP[1] = 0xF8; _stubP[2] = 0x77; _stubP[3] = 0xC3;
                HotP = _stubP += 64;
            }
            if (Arm) InitRegionsArm64();
            int[] mapped = options.Mapped ?? (Arm ? s_mappedArm64 : s_mappedX64);
            uint guests = 0;
            for (int i = 0; i < Math.Min(mapped.Length, HostRegisters); i++) guests |= 1u << mapped[i];
            foreach (CodeSide side in _sides) side.Slots = (uint*)(_state + side.SlotsAt);
            Map = _lives.Map = MapOf(guests, mapped)!;
            if (StretchesOnHost) MakeHostMap(mapped);
            HotP = Arm ? _stubEnd + PrefixBytes : _stubEnd;
            _hotStart = HotP;
            _coldStart = ColdP;
            // (generated code in a virtual machine: the engine's memory in it)
            if (_vm is not null) StartHypervisor();
        }
        // (blocks made as CIL take what an instruction does to NZCV and to control from the x64 translator's
        // classification, which makes no code for it)
        Translator? x64 = Arm ? null : new Translator(this);
        _translator = _side.Translator = Arm ? new Arm64Translator(this) : x64!;
        _classes = x64;
        _side.Slots = (uint*)(_state + SSlots);
        if (StretchesOnHost) StartStretchesOnHost();
        TurnTo(_side);
        if (il) { _il = new IlTranslator(this, x64!); StartIl(); }
        StartOwn();
        *(uint*)(_state + SMxcsrClean) = 0x1F80; // every exception masked, round to nearest, no flags
        EmptyAtZero();
        Monitor = null;
        InterruptWord = null;
        options.Peers?.Add(this);
        if (_stretching) { if (_machine is not null) _machine.Tell(WrittenTold); else _apple!.Tell(WrittenTold); }
    }

    /// <summary>
    /// The jump cache and the TLBs, empty in memory that is new and so zero. An entry is compared whole with the pc
    /// or the page asked for, which is zero only at the address 0, whose place is the first entry of each; and for
    /// the TLBs at the place of the last page, whose access may end in the first page, where its last byte's page
    /// (which the entry is compared with) is zero. Those three entries are all ones, which no pc or page is, and the
    /// rest stays as it is until an entry is filled: 10 MiB that every engine filled with ones when it was made (2.8 ms
    /// of kw_cpu_init; less of a boot, whose guest code gives the tables' memory its pages when it looks into them). A
    /// flush leaves all ones where it empties (<see cref="FlushCode"/>, <see cref="ClearTlb"/>), and what fills an entry
    /// tells either kind of empty one (<see cref="SetEntry"/>).
    /// </summary>
    private void EmptyAtZero()
    {
        foreach (CodeSide side in _sides) *(ulong*)(_state + side.JumpsAt) = ulong.MaxValue;
        foreach (int tlb in (ReadOnlySpan<int>)[STlbR, STlbW])
        {
            *(ulong*)(_state + tlb) = ulong.MaxValue;
            *(ulong*)(_state + tlb + (long)(Opt.TlbEntries - 1) * 16) = ulong.MaxValue;
        }
    }

    /// <summary>Where generated code is, for a profiler's samples: the address and the bytes.</summary>
    public (nint Address, long Bytes) CodeRange => _managed ? (0, 0) : ((nint)_code, _codeBytes);

    /// <summary>
    /// Diagnostics: the generated code as it is now (path.hot, path.cold: raw bytes from <see cref="CodeRange"/>'s
    /// start and from its middle) and the blocks (path.blocks: host address, guest pc, instructions), for a
    /// profiler's samples to be laid on.
    /// </summary>
    public void DumpCode(string path)
    {
        if (_managed) return; // (blocks made as CIL: the runtime has their code)
        File.WriteAllBytes(path + ".hot", new ReadOnlySpan<byte>(_code, (int)(HotP - _code)));
        File.WriteAllBytes(path + ".cold", new ReadOnlySpan<byte>(_hotEnd, (int)(ColdP - _hotEnd)));
        File.WriteAllLines(path + ".blocks", _pageCodes.Values.SelectMany(p => p.Blocks.ToArray()).Where(b => b.Entry != 0).OrderBy(b => b.Entry)
            .Select(b => $"{b.Entry:x} {b.Pc:x} {b.Count} {string.Join(",", Arena(b.SourceAt, b.Count).ToArray().Select(w => w.ToString("x8")))}"));
    }

    /// <summary>The host register that counts the instruction budget down.</summary>
    internal int BudgetReg => Direct ? Asm.R12 : Asm.R15;

    public CpuEngineStatistics Statistics => new(_translatedBlocks, _translatedInsns, HotP - _hotStart - _skipped, ColdP - _coldStart,
        Stopwatch.GetElapsedTime(0, _translateTicks), _nativeExits, _linkExits, _indirectMisses, _tlbFills, _handBacks, _invalidated, _refills, _cacheFlushes, _flushes, _faults, _unprotected, _announcedPages, _checks, _twoPages,
        _switches, _broughtBack, Stopwatch.GetElapsedTime(0, _switchTicks), *(long*)(_state + (Arm ? A64Host : SHost)), _maps.Count, _mapChanges, _veneersMade,
        _codeFlushes, Stopwatch.GetElapsedTime(0, _codeFlushTicks), HostInstructionsOf, Arm && Opt.CountKinds ? *(long*)(_state + A64Unaligned) : 0,
        _il?.IlBytes ?? 0, Stopwatch.GetElapsedTime(0, _il?.JitTicks ?? 0), _ilInstalled, _ilStretches, Stopwatch.GetElapsedTime(0, BlockTicks), _ilPromoted, Stopwatch.GetElapsedTime(0, IlCompilerWaitTicks), _ilPendingHits,
        _ownInstructions, _ownStretches, _ownLeftOver, _ownStepped, _decodedPages);

    // ---- NZCV, as generated code keeps it when it is not in the host's flags ----

    /// <summary>The stored form of NZCV: AH as LAHF gives it after a compare (so CF is the inverse of C), OF in bit 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort FlagsFromNzcv(uint nzcv)
    {
        uint n = nzcv >> 31, z = (nzcv >> 30) & 1, c = (nzcv >> 29) & 1, v = (nzcv >> 28) & 1;
        return (ushort)((n << 7 | z << 6 | 2 | (c ^ 1)) << 8 | v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint NzcvFromFlags(ushort flags)
    {
        uint ah = (uint)flags >> 8;
        return ((ah >> 7) & 1) << 31 | ((ah >> 6) & 1) << 30 | (~ah & 1) << 29 | ((uint)flags & 1) << 28;
    }

    /// <summary>
    /// NZCV in the engine's form. Generated code stores it only where something may read it: a value that nothing
    /// reads may be stale. (Blocks made as CIL keep it as four bits, N to V: this gives and takes the same form.)
    /// </summary>
    public ushort Flags
    {
        // (arm64: NZCV is the host's own while generated code runs, and is kept as it is in between)
        get => _managed ? FlagsFromNzcv(*(uint*)(_state + SFlags) << 28) : Arm ? FlagsFromNzcv(*(uint*)(_state + SFlags)) : *(ushort*)(_state + SFlags);
        set
        {
            if (_managed) *(uint*)(_state + SFlags) = NzcvFromFlags(value) >> 28;
            else if (Arm) *(uint*)(_state + SFlags) = NzcvFromFlags(value);
            else *(ushort*)(_state + SFlags) = value;
        }
    }

    /// <summary>
    /// The exclusive monitor of LDXR and STXR as generated code keeps it: the address it is open on and the bytes, or
    /// null when it is closed. One CPU: a store-exclusive passes when the monitor is open on exactly its bytes.
    /// </summary>
    public (ulong Address, int Bytes)? Monitor
    {
        get => *(ulong*)(_state + SExclAddr) == ulong.MaxValue ? null : (*(ulong*)(_state + SExclAddr), *(int*)(_state + SExclSize));
        set
        {
            *(ulong*)(_state + SExclAddr) = value?.Address ?? ulong.MaxValue;
            *(int*)(_state + SExclSize) = value?.Bytes ?? 0;
        }
    }

    /// <summary>
    /// Closes the monitor: what <c>Monitor = null</c> does, without a tuple that may be none made and handed over
    /// for it. The kernel closes the monitor on every way back to the guest, and so does every entry here, which
    /// made this a tenth of a system call's way through the engine (a value of 24 bytes written in two overlapping
    /// halves and read back in one, which the host's CPU has to wait for).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CloseMonitor()
    {
        *(ulong*)(_state + SExclAddr) = ulong.MaxValue;
        *(int*)(_state + SExclSize) = 0;
    }

    private bool _codeAnnounced;

    /// <summary>
    /// Whether generated code has run an IC IVAU since this was asked last. The engine has seen to its own code;
    /// whoever else keeps something made from the guest's code (the interpreter its decoded blocks) hears it here.
    /// </summary>
    public bool TakeCodeAnnounced()
    {
        bool announced = _codeAnnounced;
        _codeAnnounced = false;
        return announced;
    }

    /// <summary>With several CPUs: what the load-exclusive that opened the <see cref="Monitor"/> read, which its store-exclusive compares with.</summary>
    public ulong MonitorValue => *(ulong*)(_state + SExclValue);

    /// <summary>The word generated code reads for a pending interrupt (<see cref="CpuEngineOptions.PollInterrupts"/>); null: none.</summary>
    public uint* InterruptWord
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            *(uint**)(_state + SIrq) = value != null ? value : (uint*)(_state + SZero);
            if (Emulated is not null && value != null) Emulated.Map((byte*)value, sizeof(uint));
            // (in a virtual machine generated code reads it at its own address, with several CPUs at every block)
            if (_vm is not null && value != null && !_vm.IsOwnMapped(value)) _vm.MapOwn(value, sizeof(uint), write: false, execute: false);
        }
    }

    // ---- several CPUs ----

    private const int AnnouncedMost = 4096;
    private readonly System.Collections.Concurrent.ConcurrentQueue<nint> _announced = new();
    private readonly HashSet<nint> _announcedNow = [];
    private int _announcedCount;
    private bool _announcedAll;
    private long _announcedPages;

    /// <summary>
    /// From another CPU's thread: its guest announced new code in this page of guest memory. This engine checks its
    /// own code of the page before it runs another block (generated code reads the word at every block's start).
    /// A CPU that runs no guest code for long is told "every page" once its list is long.
    /// </summary>
    /// <summary><see cref="Announced"/>, as the other CPUs' engines call it (<see cref="CpuEnginePeers"/>).</summary>
    internal Action<nint> Told => _told ??= Announced;
    private Action<nint>? _told;

    internal void Announced(nint page)
    {
        if (Interlocked.Increment(ref _announcedCount) <= AnnouncedMost) _announced.Enqueue(page);
        else
        {
            Interlocked.Decrement(ref _announcedCount);
            Volatile.Write(ref _announcedAll, true);
        }
        Volatile.Write(ref *(int*)(_state + SPoll), 1);
    }

    /// <summary>
    /// What other CPUs announced. The word is cleared first, and the list is taken whole before a page is checked: an
    /// announcement that comes meanwhile sets the word again, and what was stored before an announcement that is
    /// taken here is in the page when it is checked.
    /// </summary>
    private void TakeAnnounced()
    {
        Volatile.Write(ref *(int*)(_state + SPoll), 0);
        // (stores of the virtual machine's into pages of code: as stores of the engine's own, CpuEngine.Unchanged.cs)
        if (_stretching) TakeWritten();
        bool all = Interlocked.Exchange(ref _announcedAll, false);
        while (_announced.TryDequeue(out nint page))
        {
            Interlocked.Decrement(ref _announcedCount);
            _announcedNow.Add(page);
        }
        if (all)
        {
            foreach (var (source, of) in _bySource) Validate(of, (byte*)source);
            _announcedPages += _bySource.Count;
        }
        else
        {
            foreach (nint page in _announcedNow) Revalidate((byte*)page);
            _announcedPages += _announcedNow.Count;
        }
        _announcedNow.Clear();
        _codeAnnounced = true;
    }

    // ---- stubs ----

    /// <summary>How much of the host's stack guest calls may take, at most.</summary>
    private const int CallStackBytes = 1 << 20;

    /// <summary>The host registers that hold guest registers: one fewer where one of them holds the memory's base.</summary>
    private int HostRegisters => Arm ? s_hostRegsArm64.Length : Direct ? s_hostRegsX64.Length - 1 : s_hostRegsX64.Length;

    /// <summary>The room for the ways in and out of all the register maps, ahead of the blocks' code.</summary>
    private const int StubBytes = 1 << 16;
    private const int MapsMost = 8;

    /// <summary>
    /// The map that holds just these guest registers (the first of them in the host registers that take the
    /// shortest instructions), made if there is none and room for one more; null: no room.
    /// </summary>
    private RegisterMap? MapOf(uint guests, ReadOnlySpan<int> order)
    {
        foreach (RegisterMap m in _maps) if (m.Guests == guests && m.Side == _side) return m;
        if (_maps.Count >= MapsMost || _stubEnd - _stubP < 2048) return null;
        var map = new RegisterMap { Id = _maps.Count, Side = _side, Guests = guests };
        Array.Fill(map.Host, -1);
        int next = 0;
        if (Arm)
        {
            // A guest register in the host register of its own number where that one is to be had: the word of
            // an instruction that names only such registers is copied as it is
            uint taken = 0;
            foreach (int h in s_hostRegsArm64)
                if ((guests >> h & 1) != 0 && h != 31) { map.Host[h] = h; taken |= 1u << h; }
            foreach (int g in order)
            {
                if ((guests >> g & 1) == 0 || map.Host[g] >= 0) continue;
                while (next < s_hostRegsArm64.Length && (taken >> s_hostRegsArm64[next] & 1) != 0) next++;
                if (next == s_hostRegsArm64.Length) break;
                map.Host[g] = s_hostRegsArm64[next++];
            }
        }
        else
        {
            foreach (int g in order)
                if ((guests >> g & 1) != 0 && map.Host[g] < 0 && next < HostRegisters) map.Host[g] = s_hostRegsX64[next++];
        }
        byte* hot = HotP;
        HotP = _stubP;
        (int calls, int returns) = Arm ? (A64.Calls, A64.Returns) : (A.Calls, A.Returns);
        if (Arm)
        {
            map.Exits = new Arm64Exits[Regions];
            map.HasExits = new bool[Regions];
        }
        map.Enter = (delegate* unmanaged<byte*, byte*, byte*, byte*, int>)(Arm ? EmitEnterArm64(map) : EmitStubs(map));
        _stubCalls += (Arm ? A64.Calls : A.Calls) - calls; _stubReturns += (Arm ? A64.Returns : A.Returns) - returns;
        CodeWritten(_stubP, HotP);
        _stubP = HotP;
        if (hot != null) HotP = hot;
        _maps.Add(map);
        return map;
    }

    private byte* EmitStubs(RegisterMap map)
    {
        var a = A;
        int rb = BudgetReg;
        int[] Map = map.Host;
        bool win = Opt.WindowsAbi || OperatingSystem.IsWindows();
        // What the caller has the engine keep, of what generated code uses: in Windows' convention RSI, RDI and the
        // vector registers from XMM6 as well (generated code uses XMM0 to XMM7)
        ReadOnlySpan<int> kept = win
            ? [Asm.RBX, Asm.RBP, Asm.RSI, Asm.RDI, Asm.R12, Asm.R13, Asm.R14, Asm.R15]
            : [Asm.RBX, Asm.RBP, Asm.R12, Asm.R13, Asm.R14, Asm.R15];
        int room = win ? 32 + 8 : 8; // (RSP a multiple of 16 while generated code runs; XMM6 and XMM7)

        // exit_common: EAX = the reason. The guest's registers go back to the register file.
        byte* ExitCommon = map.ExitCommon = a.P;
        for (int g = 0; g < 32; g++) if (Map[g] >= 0) a.MovMR(true, Asm.R14, Reg(g), Map[g]);
        a.MovMR(true, Asm.R13, SBudget, rb);
        a.Stmxcsr(Asm.R13, SMxcsr);               // the FP exceptions that generated code raised
        a.MovRM(true, Asm.RSP, Asm.R13, SSpBase); // whatever guest calls had pushed goes
        if (win)
        {
            a.VM(Asm.PF3, Asm.M0F, 0x6F, 6, 0, Asm.RSP, -1, 16);
            a.VM(Asm.PF3, Asm.M0F, 0x6F, 7, 0, Asm.RSP, -1, 32);
        }
        a.AluI(Asm.ADD, true, Asm.RSP, 16 + room);
        for (int i = kept.Length - 1; i >= 0; i--) a.Pop(kept[i]);
        a.Ret();

        map.ExitLinkCommon = a.P; // EAX = the site
        a.MovMR(false, Asm.R13, SInfo, Asm.RAX);
        a.MovRI(Asm.RAX, ExitLink);
        a.JmpTo(ExitCommon);

        map.ExitPlainCommon = a.P; // EAX = the site
        a.MovMR(false, Asm.R13, SInfo, Asm.RAX);
        a.MovRI(Asm.RAX, ExitPlain);
        a.JmpTo(ExitCommon);

        map.IndirectMiss = a.P; // RAX = the guest pc
        a.MovMR(true, Asm.R14, OffPc, Asm.RAX);
        a.MovRI(Asm.RAX, ExitIndirect);
        a.JmpTo(ExitCommon);

        // RAX = the guest address. Called, so that the return address says which access it is; where generated
        // code makes no calls (CallRet), jumped to with that address in RCX.
        map.TlbMiss = a.P;
        a.Pop(Asm.RCX);
        map.TlbMissJumped = a.P;
        a.MovMR(true, Asm.R13, SInfo2, Asm.RAX);
        a.MovMR(true, Asm.R13, SResume, Asm.RCX);
        a.MovRI(Asm.RAX, ExitTlbMiss);
        a.JmpTo(ExitCommon);

        if (_side.InVm)
        {
            // (in a virtual machine: where the machine goes on after a guest page fault, CpuEngine.Hypervisor.cs)
            map.FaultExit = a.P;
            a.MovRI(Asm.RAX, ExitFault);
            a.JmpTo(ExitCommon);
        }

        if (_counterCall)
        {
            // The counter, where it is a clock (CounterCalls): called by a block at MRS CNTVCT_EL0, RAX = what it reads;
            // the flags are gone. The runtime's own function for the stopwatch's ticks is called, by System V's
            // convention, which keeps RBX, RBP and R12 to R15 for its caller: the other registers that hold the
            // guest's are put by on the stack, which is at a multiple of 16 for the call with them, the return
            // address and eight bytes more. A tick is a nanosecond here (CounterHelper).
            ReadOnlySpan<int> changed = [Asm.RSI, Asm.RDI, Asm.R8, Asm.R9, Asm.R10, Asm.R11];
            map.CounterCall = a.P;
            foreach (int r in changed) a.Push(r);
            a.AluI(Asm.SUB, true, Asm.RSP, 8);
            a.MovRI(Asm.RAX, (ulong)s_counterHelper);
            a.CallReg(Asm.RAX);
            a.AluI(Asm.ADD, true, Asm.RSP, 8);
            for (int i = changed.Length - 1; i >= 0; i--) a.Pop(changed[i]);
            a.AluRM(Asm.SUB, true, Asm.RAX, Asm.R13, SClock);
            a.AluRM(Asm.ADD, true, Asm.RAX, Asm.R13, SClock + 8);
            a.Ret();
        }

        // The register file + bias, the engine's state, the code to run, the memory's base: in RDI, RSI, RDX and RCX,
        // or, in Windows' convention, in RCX, RDX, R8 and R9
        byte* enter = a.P;
        foreach (int r in kept) a.Push(r);
        a.AluI(Asm.SUB, true, Asm.RSP, room);
        if (win)
        {
            a.VM(Asm.PF3, Asm.M0F, 0x7F, 6, 0, Asm.RSP, -1, 0);
            a.VM(Asm.PF3, Asm.M0F, 0x7F, 7, 0, Asm.RSP, -1, 16);
            a.MovRR(true, Asm.R14, Asm.RCX);
            a.MovRR(true, Asm.R13, Asm.RDX);
            a.MovRR(true, Asm.RAX, Asm.R8);
            if (Direct) a.MovRR(true, Asm.R15, Asm.R9);
        }
        else
        {
            a.MovRR(true, Asm.R14, Asm.RDI);
            a.MovRR(true, Asm.R13, Asm.RSI);
            a.MovRR(true, Asm.RAX, Asm.RDX);
            if (Direct) a.MovRR(true, Asm.R15, Asm.RCX);
        }
        // The bottom of the stack of guest calls: an entry that no return address matches.
        a.PushImm(-1); a.PushImm(0);
        a.MovMR(true, Asm.R13, SSpBase, Asm.RSP);
        // How far down guest calls may push: so much from here, and no further than the floor of the thread's stack
        a.Lea(true, Asm.RCX, Asm.RSP, -CallStackBytes);
        a.AluRM(Asm.CMP, true, Asm.RCX, Asm.R13, SSpFloor);
        a.CmovRM(Asm.CcB, true, Asm.RCX, Asm.R13, SSpFloor);
        a.MovMR(true, Asm.R13, SSpLimit, Asm.RCX);
        for (int g = 0; g < 32; g++) if (Map[g] >= 0) a.MovRM(true, Map[g], Asm.R14, Reg(g));
        a.MovRM(true, rb, Asm.R13, SBudget);
        a.Ldmxcsr(Asm.R13, SMxcsrClean);
        // The host's code may leave the upper halves of the YMM registers in use (the runtime's own copies and
        // searches do). Generated code has instructions of 128 bits in both encodings, with VEX and without (the SHA
        // extension has no other), and while those halves are in use the CPU pays dearly for every change between
        // the two: SHA-256 took fifty times as long. Generated code never uses them, so they are clean until the host
        // runs again.
        a.Vzeroupper();
        a.JmpReg(Asm.RAX);
        while (((nint)a.P & 15) != 0) a.Int3();

        if (win && !OperatingSystem.IsWindows()) enter = EmitForeignEntry(enter);
        while (((nint)a.P & 63) != 0) a.Int3();
        return enter;
    }

    /// <summary>
    /// Windows' convention where the caller speaks another (a test of it, <see cref="CpuEngineOptions.WindowsAbi"/>):
    /// the caller's arguments go where the entry expects them, and what Windows' convention has the entry keep and
    /// the caller's own does not (RSI, RDI, XMM6 to XMM15) is given values that are looked for afterwards.
    /// </summary>
    private byte* EmitForeignEntry(byte* entry)
    {
        var a = A;
        int k6 = Constant(0x6A6A6A6A_6A6A6A6A, 0x66666666_A6A6A6A6), k7 = Constant(0x7B7B7B7B_7B7B7B7B, 0x77777777_B7B7B7B7);
        byte* foreign = a.P;
        a.Push(Asm.RBX);
        a.MovRR(true, Asm.RBX, Asm.RSI); // the engine's state, in a register that both conventions keep
        a.MovRR(true, Asm.R9, Asm.RCX);
        a.MovRR(true, Asm.R8, Asm.RDX);
        a.MovRR(true, Asm.RDX, Asm.RSI);
        a.MovRR(true, Asm.RCX, Asm.RDI);
        for (int x = 6; x < 16; x++) a.VM(Asm.PF3, Asm.M0F, 0x6F, x, 0, Asm.RBX, -1, (x & 1) == 0 ? k6 : k7);
        a.MovRM(true, Asm.RSI, Asm.RBX, k6);
        a.MovRM(true, Asm.RDI, Asm.RBX, k7);
        a.AluI(Asm.SUB, true, Asm.RSP, 32); // the room that Windows' callers leave above the return address
        a.CallTo(entry);
        a.AluI(Asm.ADD, true, Asm.RSP, 32);
        List<nint> changed = [];
        a.AluRM(Asm.CMP, true, Asm.RSI, Asm.RBX, k6); changed.Add((nint)a.Jcc(Asm.CcNE));
        a.AluRM(Asm.CMP, true, Asm.RDI, Asm.RBX, k7); changed.Add((nint)a.Jcc(Asm.CcNE));
        for (int x = 6; x < 16; x++)
        {
            a.VM(Asm.P66, Asm.M0F, 0xEF, 0, x, Asm.RBX, -1, (x & 1) == 0 ? k6 : k7); // vpxor xmm0, x, what it was given
            a.V(Asm.P66, Asm.M38, 0x17, 0, 0, 0);                                    // vptest xmm0, xmm0
            changed.Add((nint)a.Jcc(Asm.CcNE));
        }
        a.Pop(Asm.RBX);
        a.Ret();
        foreach (nint at in changed) Asm.Patch32((byte*)at, a.P);
        a.MovRI(Asm.RAX, ExitNotKept);
        a.Pop(Asm.RBX);
        a.Ret();
        return foreign;
    }

    // ---- running ----

    /// <summary>
    /// Runs generated code from the pc of the register file (<c>struct kw_regs</c>) for as long as there is some,
    /// within the budget, which is counted down by the instructions that retire.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CpuExit Run(byte* regs, ref long budget)
    {
        long before = _runBudget = budget;
        CpuExit exit;
        if (_machine is not null) exit = _stretching ? RunUnchanged(regs, ref budget) : RunInMachine(regs, ref budget);
        else if (_apple is not null) exit = RunUnchanged(regs, ref budget);
        else if (_alone) exit = RunAlone(regs, ref budget);
        else if (_il is not null) exit = RunBlocksIl(regs, ref budget);
        else
        {
            if (_cleanUpper != null) _cleanUpper();
            exit = StretchesOnHost ? RunWithStretches(regs, ref budget) : RunBlocks(regs, ref budget);
        }
        _lives.Ran += before - budget;
        return exit;
    }

    /// <summary>
    /// x64: an instruction (VZEROUPPER) that says that the upper halves of the host's vector registers are not in
    /// use, called before the way into generated code is taken.
    /// </summary>
    /// <remarks>
    /// The runtime's own code for vectors of 256 bits and more (a copy, a fill or a clearing of a few hundred
    /// bytes, which the kernel does all the time) can leave those halves in use when it returns. The next
    /// instruction of the old SSE encoding then has the CPU put them aside, and the next of the VEX encoding has
    /// it bring them back: a hundred nanoseconds together on the Xeons at hand, where neither instruction costs
    /// one otherwise (docs/process-start-performance.md). <see cref="RunBlocks"/> begins with such code, at every
    /// call: it calls generated code as an unmanaged function, and the runtime's set-up for that, in its native
    /// part, clears its frame with SSE instructions. That was half of what a system call of the guest cost.
    /// Generated code itself is entered through the same instruction (<see cref="EmitStubs"/>).
    /// </remarks>
    private readonly delegate* unmanaged[SuppressGCTransition]<void> _cleanUpper;

    /// <summary>
    /// With <see cref="CpuEngineOptions.Complete"/>: no block was found or made for pc. Null: there is one now, or
    /// will be (the cache was full, and is empty); else what the guest's jump there raises.
    /// </summary>
    private CpuExit? NoCode(ulong pc)
    {
        if (Translate(pc) != TranslateResult.NotExecutable) return null;
        FaultAddress = pc;
        if ((pc & 3) != 0) return CpuExit.Misaligned;
        FaultWrite = false;
        FaultExec = true;
        _faults++;
        return CpuExit.Fault;
    }

    /// <summary>The engine that makes no blocks (<see cref="CpuBackend.None"/>): its interpreter, from one page of code to the next.</summary>
    private CpuExit RunAlone(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        while (true)
        {
            if (budget <= 0 || **(uint**)(_state + SIrq) != 0) return CpuExit.Stop;
            if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
            if (!Step(x, ref budget, budget, out CpuExit way)) return way;
            if (Opt.NoChain) return CpuExit.Block;
        }
    }

    private CpuExit RunBlocks(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        ref ulong pc = ref x[32];
        TakeShimAnnouncement();
        if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
        if (_mapWanted is not null && _mapWanted.Side == _side) ChangeMap();
        if ((OperatingSystem.IsWindows() && !_side.InVm) || OperatingSystem.IsMacOS()) *(nuint*)(_state + SSpFloor) = StackFloor();
        while (true)
        {
            // (the engine alone: a slice ends where its budget does, or an interrupt waits)
            if (_whole && (budget <= 0 || **(uint**)(_state + SIrq) != 0)) return CpuExit.Stop;
            Block? block = LookupOrMake(pc);
            if (block == _cold) return CpuExit.NoBlock;
            if (block is null)
            {
                if (!_whole) return CpuExit.NoBlock;
                if (NoCode(pc) is { } why) return why;
                continue;
            }
            if (block.Entry == 0)
            {
                if (_whole)
                {
                    // Instructions without a translation: the interpreter's (and code that is not made yet, counted till it is hot)
                    if (!(block == _notMade ? Step(x, ref budget, budget, out CpuExit way, heat: true) : Step(x, ref budget, block.InterpCount, out way))) return way;
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                }
                ExitCount = block.InterpCount;
                ExitWord = FirstWordOf(block);
                return CpuExit.Unsupported;
            }
            nint host = block.Entry;
        enter:
            *(long*)(_state + SBudget) = budget;
            long had = budget;
            int reason = Arm ? EnterArm64(regs, host) : _side.InVm ? EnterVm(regs + RegsBias, host) : Map.Enter(regs + RegsBias, _state, (byte*)host, (byte*)Opt.FixedOffsetBase);
            budget = *(long*)(_state + SBudget);
            if (_bounced) EndBounce();
            // FPSR's cumulative flags: invalid, divide by zero, overflow, underflow, inexact, as the host's MXCSR has them
            uint raised = *(uint*)(_state + SMxcsr) & 0x3D;
            if (raised != 0) *(uint*)(regs + 272) |= (raised & 1) | (raised >> 1 & 0x1E);
            _nativeExits++;
            switch (reason)
            {
                case ExitLink:
                    {
                        _linkExits++;
                        int siteAt = *(int*)(_state + SInfo);
                        Site site = Sites[siteAt];
                        pc = site.Target;
                        if (Opt.NoChain || (_side.InVm && VmLeftTooOften(had - budget))) return CpuExit.Block;
                        // A jump into another page that was linked leaves again when that page's slot is empty (the
                        // address space has had its turn again, say), and is right as it is once the slot holds
                        // the page it was linked for: it goes on where it leads, with nothing looked up or written.
                        // (A block that is gone meanwhile has a jump out at its entry.)
                        byte* patchAt = InCode(site.Patch);
                        uint* guardAt = (uint*)InCode(site.Guard);
                        if (guardAt != null && *guardAt != 0 && PageAt(site.Target >> 12) is { } there && there.Id == *guardAt)
                        {
                            host = (nint)(Arm ? Arm64Asm.Target(patchAt) : Asm.Target(patchAt));
                            goto enter;
                        }
                        // (code counted till it is hot is counted where the loop starts, once)
                        if ((_tiered || _stretching ? Lookup(site.Target) : LookupOrMake(site.Target)) is { Entry: not 0 } target)
                        {
                            // (arm64: a jump that cannot be linked now, for want of a veneer, is not said to be)
                            bool linked = !Arm || LinkArm64(patchAt, SiteConds[siteAt], (byte*)target.Entry);
                            if (linked && guardAt != null) *Writable(guardAt) = target.Page.Id;
                            if (!Arm) Asm.Patch32(patchAt, (byte*)target.Entry);
                            host = target.Entry;
                            goto enter;
                        }
                        continue;
                    }
                case ExitIndirect:
                    {
                        _indirectMisses++;
                        if (Opt.NoChain || (_side.InVm && VmLeftTooOften(had - budget))) return CpuExit.Block;
                        byte* entry = _state + JumpsAt + (long)((pc >> 2) & (JcSize - 1)) * JcEntry;
                        // (The jump cache has the pc, and only its page's slot was empty: as for a linked jump)
                        if (*(ulong*)entry == pc && PageAt(pc >> 12) is { } there && there.Id == *(uint*)(entry + 16))
                        {
                            host = *(nint*)(entry + 8);
                            goto enter;
                        }
                        if ((_tiered || _stretching ? Lookup(pc) : LookupOrMake(pc)) is { Entry: not 0 } target)
                        {
                            *(ulong*)entry = pc;
                            *(nint*)(entry + 8) = target.Entry;
                            *(uint*)(entry + 16) = target.Page.Id;
                            host = target.Entry;
                            goto enter;
                        }
                        continue;
                    }
                case ExitTlbMiss:
                    {
                        ulong address = *(ulong*)(_state + SInfo2);
                        MissSite* site = *(MissSite**)(_state + SResume);
                        int info = site->Info;
                        bool write = (info & 1) != 0;
                        int size = (info >> 1) & 0xFFF;
                        _noPage = false;
                        if ((address & 0xFFF) + (ulong)size <= 0x1000 && FillTlb(address, write))
                        {
                            host = (nint)((byte*)site + 8 + site->Resume);
                            goto enter;
                        }
                        // Not here: the rest of the stretch that was charged has not run
                        pc = site->Pc;
                        budget += (info >> 16) & 0x7F;
                        if ((info & MissOfOthers) != 0)
                        {
                            // A load that checked for its group's stores: on in the form that checks each access
                            // for what it is. Where that keeps happening, without asking here first
                            if ((uint)info >> MissFailedShift < MissFailedMost) Writable(site)->Info = info + (1 << MissFailedShift);
                            else if (Arm)
                            {
                                // (the two instructions before the site go to the engine; behind it is the way on)
                                A64.WriteB((byte*)site - 8, (byte*)site + sizeof(MissSite));
                                CodeWritten((byte*)site - 8, (byte*)site - 4);
                            }
                            else
                            {
                                byte* call = (byte*)site - 5;
                                call[0] = 0xE9;
                                *(int*)(call + 1) = sizeof(MissSite);
                            }
                            host = EnterPlain(pc);
                            if (host == 0) continue;
                            goto enter;
                        }
                        if (_noPage && (address & 0xFFF) + (ulong)size <= 0x1000)
                        {
                            // One page, and the guest may not access it so: a fault, which needs no interpreter.
                            // (A group's range is checked by an instruction that makes such an access itself.)
                            FaultAddress = DataAddress(address);
                            FaultWrite = write;
                            FaultExec = false;
                            _faults++;
                            return CpuExit.Fault;
                        }
                        // In two pages: the instruction alone, on a copy of the bytes around the boundary
                        if ((info & MissOfGroup) == 0 && size <= BounceBytes / 2 && Bounce(pc, address, size, write) is not 0 and var alone)
                        {
                            host = alone;
                            goto enter;
                        }
                        // The interpreter's (of a group: its first access, and the block starts again behind it)
                        _handBacks++;
                        if (_whole)
                        {
                            if (!Step(x, ref budget, 1, out CpuExit way)) return way;
                            if (Opt.NoChain) return CpuExit.Block;
                            continue;
                        }
                        return CpuExit.HandBack;
                    }
                case ExitBounce:
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitPlain:
                    {
                        // A group's range is in two pages: on in the plain form, and by a jump from now on
                        PlainSite site = PlainSites[*(int*)(_state + SInfo)];
                        pc = site.Pc;
                        host = EnterPlain(pc);
                        if (host == 0) continue;
                        if (Arm) BranchArm64(InCode(site.Patch), (byte*)host);
                        else Asm.Patch32(InCode(site.Patch), (byte*)host);
                        goto enter;
                    }
                case ExitCode:
                    // IC IVAU has retired: the guest announces new code at the address
                    CodeChanged(*(ulong*)(_state + SInfo2));
                    _codeAnnounced = true;
                    if (Opt.NoChain || (_side.InVm && VmLeftTooOften(had - budget))) return CpuExit.Block;
                    continue;
                case ExitCounter:
                    CounterRead(x, budget);
                    if (Opt.NoChain || (_side.InVm && VmLeftTooOften(had - budget))) return CpuExit.Block;
                    continue;
                case ExitHandBack:
                    // The instruction at pc found a case that is the interpreter's (a misaligned atomic access, say)
                    budget += *(int*)(_state + SInfo) >> 8;
                    _handBacks++;
                    if (_whole)
                    {
                        if (!Step(x, ref budget, 1, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                    return CpuExit.HandBack;
                case ExitSyscall:
                    return CpuExit.Syscall;
                case ExitBudget:
                    // (Or another CPU has something for this one: then on, unless the block still finds a reason to stop)
                    if (TakeShimAnnouncement()) continue;
                    if (*(int*)(_state + SPoll) != 0)
                    {
                        TakeAnnounced();
                        continue;
                    }
                    if (Opt.AdaptRegisters && !OnHostSide) Sample(pc);
                    if (_whole && budget > 0 && **(uint**)(_state + SIrq) == 0)
                    {
                        // The budget does not cover the block: the slice's last instructions one by one, to its end
                        if (!Step(x, ref budget, budget, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                    return CpuExit.Stop;
                case ExitUnsupported or ExitGone:
                    if (Opt.NoChain && reason == ExitUnsupported) return CpuExit.Block;
                    continue;
                case ExitFault:
                    {
                        // (in a virtual machine) An access that the guest may not make: pc at the instruction, what
                        // its stretch was charged for it and those after it given back, and the instruction by the
                        // engine's interpreter, which says what it is
                        pc = _vmFaultPc;
                        budget += _vmFaultGive;
                        if (!VmGuestFault(x, ref budget, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                case ExitNotKept:
                    throw new InvalidOperationException("generated code came back with RSI, RDI or a vector register from XMM6 changed, which Windows' calling convention has it keep");
                default:
                    throw new InvalidOperationException($"generated code left for reason {reason}");
            }
        }
    }

    // ---- an access in two pages ----

    private bool _bounced, _bounceWrite;
    private byte* _bounceFirst, _bounceSecond;
    private int _bounceHead;
    private long _twoPages;
    private readonly byte[] _bounceWas = new byte[BounceBytes];

    /// <summary>
    /// A load or store whose bytes lie in two pages has no host address: the two pages are wherever they are. Such
    /// an instruction runs alone (a block of its own, <see cref="Form.Bounced"/>) on a window of the engine's, into
    /// which the bytes around the page boundary are copied before; whatever the instruction changed in the window
    /// goes to the pages afterwards (<see cref="EndBounce"/>), byte by byte, so that nothing is written that the
    /// instruction did not write. Gives the block's code, or 0 when the interpreter must have the instruction: a
    /// page that the guest may not access so (the fault is the interpreter's to raise), or no translation.
    /// </summary>
    private nint Bounce(ulong pc, ulong address, int size, bool write)
    {
        ulong low = address - BounceBefore, boundary = (address | 0xFFF) + 1;
        if (address + (ulong)size <= boundary || low >> 12 != address >> 12) return 0;
        _pages.Accessing = true;
        byte* first = DataAddress(address) >> 48 == 0 ? _pages.ResolveData(DataAddress(address) >> 12, write) : null;
        _pages.Accessing = true;
        byte* second = DataAddress(boundary) >> 48 == 0 ? _pages.ResolveData(DataAddress(boundary) >> 12, write) : null;
        _pages.Accessing = false;
        if (first == null || second == null) return 0;
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return 0;
        if (!page.TryGetBlock(Key(pc, Form.Bounced), out Block? block))
        {
            if (CacheFull) return 0; // (the interpreter this once: the next block made empties the cache)
            block = Make(pc, page, Form.Bounced);
        }
        if (block.Entry == 0) return 0;
        if (write)
        {
            if (IsCodeSource(first)) Unprotect(first);
            if (IsCodeSource(second)) Unprotect(second);
        }
        byte* window = _state + SBounce;
        int head = (int)(boundary - low);
        first += low & 0xFFF;
        Buffer.MemoryCopy(first, window, head, head);
        Buffer.MemoryCopy(second, window + head, BounceBytes - head, BounceBytes - head);
        new ReadOnlySpan<byte>(window, BounceBytes).CopyTo(_bounceWas);
        *(long*)(_state + SBounceAddend) = (long)window - (long)low;
        // (where arm64's code reaches it: the same bytes are x64's constants)
        if (Arm) *(long*)(_state + A64BounceAddend) = (long)window - (long)low;
        _bounced = true; _bounceWrite = write; _bounceFirst = first; _bounceSecond = second; _bounceHead = head;
        _twoPages++;
        return block.Entry;
    }

    /// <summary>The window's changed bytes go to the two pages (see <see cref="Bounce"/>).</summary>
    private void EndBounce()
    {
        _bounced = false;
        if (!_bounceWrite) return;
        byte* window = _state + SBounce;
        for (int i = 0; i < BounceBytes; i++)
            if (window[i] != _bounceWas[i])
            {
                if (i < _bounceHead) _bounceFirst[i] = window[i]; else _bounceSecond[i - _bounceHead] = window[i];
            }
    }

    // ---- code by page ----

    // (inlined wherever it is asked: in the run loop, a method too large for the JIT to inline anything into unasked, it was a call)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Key(ulong pc, Form form = Form.Grouped) => (int)form << 10 | (int)(pc >> 2) & 0x3FF;

    /// <summary>The block at pc if its page may run now; fills the page's slot when it is empty.</summary>
    private Block? Lookup(ulong pc)
    {
        if ((pc & 3) != 0) return null;
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return null;
        // (code that is counted: where its count says that no block starts, none is looked for)
        if (page.Heat is { } counts && HeatAt(counts, (int)(pc >> 2) & 0x3FF) < _hotLess1) return null;
        return page.BlockAt(Key(pc));
    }

    /// <summary>
    /// The block at pc, made now if its page has none there yet: a jump that leaves generated code for a block
    /// that is not there goes on into it, linked, and does not leave a second time for the link. Null where a block
    /// cannot be had without the caller: no code is mapped there, or the cache is full (the caller's
    /// <see cref="Translate"/> empties it, between two runs).
    /// </summary>
    private Block? LookupOrMake(ulong pc)
    {
        if ((pc & 3) != 0) return null;
        if (_il is not null && Volatile.Read(ref _ilMadeCount) != 0) TakeMade();
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return null;
        // Code that is counted, which is most of what is asked for here while a program starts: where its count
        // says that no block starts and none is to be made yet, it is counted once more, with no look for a block
        // (a block's place in the counts says so: BlockThere)
        if (page.Heat is { } counts)
        {
            int at = (int)(pc >> 2) & 0x3FF, heat = HeatAt(counts, at);
            if (heat < _hotLess1) return Counted(pc, page, counts, at, heat);
        }
        if (page.BlockAt(Key(pc)) is { } block) return block;
        if (CacheFull) return null;
        // (in a stretch, code that has none yet is made once stretches have come to it so often: CpuEngine.Unchanged.cs)
        if (_stretching && Cold(page, pc)) return _cold;
        return _tiered ? Heat(pc, page) : Make(pc, page, Form.Grouped);
    }

    /// <summary>The page in the slot of vpage now, if one is (no slot filled to find it).</summary>
    internal PageCode? CurrentPage(ulong vpage)
    {
        int index = (int)(vpage & (SlotCount - 1));
        return PageOfId(Slot(index)) is { } page && page.Vpage == vpage ? page : null;
    }

    private PageCode? PageAt(ulong vpage)
    {
        int index = (int)(vpage & (SlotCount - 1));
        uint id = Slot(index);
        if (id != 0 && _byId[(int)(id - _firstPageId)] is var page && page.Vpage == vpage) return page;
        return Refill(vpage, index);
    }

    private ref uint Slot(int index) => ref _slots[index];

    /// <summary>The slot of a page's address on the side that the page's blocks are made for.</summary>
    private static ref uint SlotOf(PageCode page) => ref page.Map.Side.Slots[page.Vpage & (SlotCount - 1)];

    /// <summary>Where the slot of a virtual page is, for generated code that cannot reach it from the state's start.</summary>
    internal nint SlotAddress(ulong vpage) => (nint)(_slots + (vpage & (SlotCount - 1)));

    /// <summary>Asks where the virtual page is now, and checks the blocks made from that page against what it holds.</summary>
    private PageCode? Refill(ulong vpage, int index)
    {
        _refills++;
        Slot(index) = 0;
        _pages.Accessing = true;
        byte* source = vpage >> 36 == 0 ? _pages.ResolveExec(vpage) : null;
        _pages.Accessing = false;
        if (source == null) return null;
        // (the slot's own page of before, nearly every time: an address space that had its turn again)
        PageCode? page = SlotPage(index);
        if ((page is null || page.Vpage != vpage || page.Source != source || page.Map != Map) && !_pageCodes.TryGetValue((vpage, (nint)source, Map.Id), out page))
        {
            if (!_bySource.TryGetValue((nint)source, out SourcePage? of)) _bySource[(nint)source] = of = new SourcePage();
            // (the page is known, from another address or another map: its blocks are those addresses' and none
            // of this one's, but the interpreter's ops are the page's. The kernel may have given the page other
            // code since, with no flush of this address, which had no mapping: they are compared with it now)
            else if (of.Ops != 0 && !(of.OpsOfSnapshot && Unchanged(of, source)))
            {
                CheckOps(of, source);
                of.OpsOfSnapshot = false; // (compared with the page as it is, which its snapshot need not be)
            }
            page = new PageCode { Id = _nextPageId++, Vpage = vpage, Source = source, Of = of, Map = Map };
            if (_byIdCount == _byId.Length) Array.Resize(ref _byId, _byIdCount * 2);
            _byId[_byIdCount++] = page;
            _pageCodes.Add((vpage, (nint)source, Map.Id), page);
            of.Codes.Add(page);
        }
        else
        {
            // The page's blocks may run again. They were compared with the page, and no store has come to it by
            // the engine since (it is in no write TLB), nor the kernel's word that it wrote there itself: then
            // they are what they were. Else they are compared now, and stores into the page come by the engine
            // again. The kernel's word is ContentsChanged, which ends "compared"; or, of a kernel that has no
            // such word (CpuEngineOptions.FlushesTellContents), any flush that named this address.
            SourcePage of = page.Of;
            if (!of.Compared || of.ComparedAt < _codeTrustedAt || (Opt.FlushesTellContents && (of.ComparedAt < _flushedAllAt || of.ComparedAt < _flushedAt[vpage & 0xFFFF])))
            {
                // (with stretches: read-only in the virtual machine before it is compared, so that no store of another
                // CPU's comes in between unseen)
                if (_stretching && (page.Count != 0 || of.Ops != 0)) WatchInMachine(source);
                Validate(of, source);
                if ((page.Count != 0 || of.Ops != 0) && AddCodeSource(page)) Protect(source);
                of.Compared = of.Protected;
            }
        }
        Slot(index) = _slotWas[index] = page.Id;
        if (_ageSlot[index] == 0) _filledSlots.Add(index);
        _ageSlot[index] = 1;
        page.Life = Asked(page.Life, (ushort)(_lives.Turn - page.AskedAt), Math.Max(SpaceTurnsFirst, 4), CodeTurnsWorth);
        page.AskedAt = (ushort)_lives.Turn;
        return page;
    }

    /// <summary>
    /// Checks every block made from a page of guest memory against what the page holds now. With a snapshot that is
    /// one comparison of the page; when it differs (or there is none yet) the blocks are looked at one by one, and
    /// against a new snapshot, so that the snapshot is what the blocks that stay were made from.
    /// </summary>
    /// <remarks>
    /// The interpreter's ops of the page (CpuEngine.Interpreter.Decode.cs) are checked with its blocks. Op by op
    /// that is a thousand comparisons, and a page's slot is filled, and the page compared, in every process that
    /// runs its code: a shell that starts a program a thousand times a second had a tenth of its time in them. So
    /// the ops are known by the snapshot too (<see cref="SourcePage.OpsOfSnapshot"/>: each is of the word that the
    /// snapshot has at its place, which the decoder ends where it makes an op of another), and a page that is what
    /// its snapshot holds needs no look at them.
    /// </remarks>
    private void Validate(SourcePage of, byte* source)
    {
        if (of.SnapshotValid && Unchanged(of, source))
        {
            if (of.Ops != 0 && !of.OpsOfSnapshot)
            {
                CheckOps(of, of.Snapshot);
                of.OpsOfSnapshot = true;
            }
            of.ComparedAt = _flushClock;
            return;
        }
        _checks++;
        if (of.Snapshot == null && ++of.Checks >= 2) of.Snapshot = (byte*)NativeMemory.Alloc(4096);
        byte* from = source;
        if (of.Snapshot != null)
        {
            Buffer.MemoryCopy(source, of.Snapshot, 4096, 4096);
            from = of.Snapshot;
        }
        if (of.Ops != 0) CheckOps(of, from);
        of.OpsOfSnapshot = of.Snapshot != null;
        foreach (PageCode p in of.Codes) Check(p, from);
        of.SnapshotValid = of.Snapshot != null;
        of.ComparedAt = _flushClock;
    }

    /// <summary>Whether a page of guest memory holds what its snapshot holds (false: it has none).</summary>
    private static bool Unchanged(SourcePage of, byte* source)
        => of.Snapshot != null && new ReadOnlySpan<byte>(of.Snapshot, 4096).SequenceEqual(new ReadOnlySpan<byte>(source, 4096));

    /// <summary>Unlinks the blocks of a page whose code, or what they read beside it, is not what the page (as it is at from) holds.</summary>
    private void Check(PageCode page, byte* from)
    {
        // (a block that goes is the last one's place: that one has been looked at. One that goes with another, a
        // region's across pages, is of another page)
        for (int i = page.BlockCount - 1; i >= 0; i--)
            if (i < page.BlockCount && page.Blocks[i] is var b && !Same(b, from)) Invalidate(b);
        if (page.Shadows is { } shadows)
            for (int i = shadows.Count - 1; i >= 0; i--)
                if (i < shadows.Count && !Same(shadows[i], from)) Invalidate(shadows[i]);
    }

    /// <summary>Whether a block's source words, and what it read beside them, are what a page (as it is at from) holds.</summary>
    private bool Same(Block b, byte* from)
    {
        int words = b.Entry != 0 || b.Pending ? b.Count : b.InterpCount;
        if (!new ReadOnlySpan<uint>(from + (b.Pc & 0xFFF), words).SequenceEqual(Arena(b.SourceAt, words))) return false;
        ReadOnlySpan<uint> deps = Arena(b.DepsAt, 2 * b.DepsCount);
        for (int d = 0; d < deps.Length; d += 2)
            if (*(uint*)(from + deps[d]) != deps[d + 1]) return false;
        return true;
    }

    private void Invalidate(Block b)
    {
        _invalidated++;
        PageCode page = b.Page;
        if (b.Owner is null)
        {
            page.RemoveBlock(b);
            if (b.Form == Form.Grouped && page.Heat is { } heat) SetHeat(heat, (int)(b.Pc >> 2) & 0x3FF, 0);
        }
        else page.Shadows!.Remove(b);
        // (a region across pages goes with what it read of another page, and its shadows there with it)
        if (b.Owner is { Gone: false } owner && owner.Page.TryGetBlock(Key(owner.Pc, owner.Form), out Block? there) && there == owner) Invalidate(owner);
        if (b.Shadows is { } shadows)
            foreach (Block shadow in shadows)
                if (shadow.Page.Shadows?.Remove(shadow) == true) shadow.Gone = true;
        if (_il is not null) b.Gone = true;
        if (b.Entry != 0 && _il is not null) UnlinkIl(b);
        else if (b.Entry != 0)
        {
            // Its entry becomes a jump out; a block made for this pc later takes the jump over.
            CommitCode();
            if (Arm) GoneArm64(b);
            else
            {
                byte* hot = A.P;
                A.P = ColdP;
                byte* gone = A.P;
                A.MovRI(Asm.RAX, b.Pc);
                A.MovMR(true, Asm.R14, OffPc, Asm.RAX);
                A.MovRI(Asm.RAX, ExitGone);
                A.JmpTo(page.Map.ExitCommon);
                ColdP = A.P;
                A.P = (byte*)b.Entry;
                A.JmpTo(gone);
                A.P = hot;
            }
            int key = Key(b.Pc, b.Form);
            if (!(page.Dead ??= []).TryGetValue(key, out object? before)) page.Dead[key] = b;
            else if (before is Block one) page.Dead[key] = new List<Block> { one, b };
            else ((List<Block>)before).Add(b);
        }
        if (page.Count == 0 && page.Of.Ops == 0 && !HasBlocks((nint)page.Source))
        {
            _codeSources.Remove((nint)page.Source);
            page.Of.Protected = page.Of.Compared = false;
        }
    }

    private static bool HasOtherBlocks(PageCode page)
    {
        foreach (PageCode p in page.Of.Codes)
            if (p.Count > (p == page ? 1 : 0)) return true;
        return false;
    }

    private bool HasBlocks(nint source)
    {
        if (_bySource.TryGetValue(source, out SourcePage? of))
            foreach (PageCode p in of.Codes) if (p.Count != 0) return true;
        return false;
    }

    /// <summary>
    /// A store into a page that code was translated from. The store is the guest's to make as any other; what must
    /// not happen is that the page's code runs on without being checked against it. So the page's slots are emptied:
    /// whoever enters its code from another page fills a slot first, which checks every block and takes the page out
    /// of the write TLB again. (Code that stores into its own page and jumps on within the page is not checked
    /// before it announces the change, IC IVAU, as hardware asks.)
    /// </summary>
    private void Unprotect(byte* source)
    {
        if (_bySource.TryGetValue((nint)source, out SourcePage? of))
        {
            of.Protected = of.Compared = false;
            foreach (PageCode p in of.Codes)
                if (SlotOf(p) == p.Id) SlotOf(p) = 0;
        }
        _codeSources.Remove((nint)source);
        _unprotected++;
    }

    private long _checks;
    // The kernel's flushes, counted: when everything was flushed last, and each address (by the end of its page's
    // number) in a range. A page of code compared before that is compared again when its slot is filled.
    private uint _flushClock = 1, _flushedAllAt;
    // (stretches, CpuEngine.Unchanged.cs: a page of code compared before this count is compared again, whatever it is)
    private uint _codeTrustedAt;
    private readonly uint* _flushedAt = (uint*)NativeMemory.AllocZeroed(1 << 16, sizeof(uint)); // (the host's memory, as a side's AgeSlot is)

    /// <summary>
    /// The count of the kernel's next flush. A machine that faults a hundred thousand pages a second has counted
    /// through 32 bits in half a day; before the count starts again nothing may go by an older one: every page of
    /// code is compared when its slot is next filled, and what the address spaces that are away had is not brought
    /// back.
    /// </summary>
    private uint NextFlush()
    {
        if (_flushClock == uint.MaxValue)
        {
            foreach (SourcePage of in _bySource.Values) of.Compared = false;
            NativeMemory.Clear(_flushedAt, (1 << 16) * sizeof(uint));
            foreach (Space space in _spaces.Values) space.LeftAt = 0;
            _flushClock = _flushedAllAt = 1;
            _codeTrustedAt = 0;
        }
        return ++_flushClock;
    }

    /// <summary>(Tests: the count of the kernel's flushes, to have it near its end.)</summary>
    internal uint FlushCount { get => _flushClock; set => _flushClock = value; }
    private readonly List<int> _filledRead = [], _filledWrite = [];
    private bool _noPage;
    private long _faults, _unprotected;

    private readonly HashSet<nint> _codeSources = [];

    /// <summary>
    /// Makes code for the block at pc (the pc of the register file), or finds that its first instruction has no
    /// translation.
    /// </summary>
    public TranslateResult Translate(ulong pc)
    {
        if ((pc & 3) != 0) return TranslateResult.NotExecutable;
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return TranslateResult.NotExecutable;
        if (page.TryGetBlock(Key(pc), out Block? block))
        {
            // (a block with code, whose page another CPU has mapped since the run loop found it missing: it has no
            // instructions of the interpreter's to count, and on arm64 nothing to count them by, _classes)
            if (block.Entry != 0) return TranslateResult.Native;
            ExitCount = CountOf(block); ExitWord = FirstWordOf(block);
            return TranslateResult.Interpreted;
        }
        if (CacheFull)
        {
            FlushCode();
            page = PageAt(pc >> 12);
            if (page is null) return TranslateResult.NotExecutable;
        }
        block = _tiered ? Heat(pc, page) : Make(pc, page, Form.Grouped);
        if (block.Entry == 0)
        {
            ExitCount = CountOf(block); ExitWord = FirstWordOf(block);
            return TranslateResult.Interpreted;
        }
        return TranslateResult.Native;
    }

    private bool CacheFull => !_alone && (_il is not null ? IlFull : _hotEnd - HotP < 1 << 16 || _codeEnd - ColdP < 1 << 16 || (Arm && !RoomArm64));

    private byte* _hotCommitted, _coldCommitted;

    /// <summary>
    /// Room for the code of the next block in both parts of the cache (Windows: the cache is reserved, and
    /// committed some MiB ahead of what is written; elsewhere it is all there from the start).
    /// </summary>
    private void CommitCode()
    {
        const int ahead = 1 << 18, step = 4 << 20;
        // (more than one step where the next block is written far on: the arm64 back end's next region)
        while (_hotCommitted - HotP < ahead && _hotCommitted < _hotEnd) Commit(ref _hotCommitted, _hotEnd);
        if (_coldCommitted - ColdP < ahead && _coldCommitted < _codeEnd) Commit(ref _coldCommitted, _codeEnd);

        static void Commit(ref byte* committed, byte* end)
        {
            nuint size = (nuint)Math.Min(step, end - committed);
            if (VirtualAlloc((nint)committed, size, MemCommit, PageExecuteReadWrite) == 0)
                throw new OutOfMemoryException($"VirtualAlloc could not commit {size} bytes for generated code ({Marshal.GetLastPInvokeError()})");
            committed += size;
        }
    }

    /// <summary>The entry of a block that was unlinked jumps to the block of its pc now.</summary>
    private void JumpOn(Block dead, Block block)
    {
        // (arm64: out of reach and without a veneer, the old entry stays the way out it is)
        if (Arm) BranchArm64((byte*)dead.Entry, (byte*)block.Entry);
        else Asm.Patch32((byte*)dead.Entry + 1, (byte*)block.Entry);
    }

    private Block Make(ulong pc, PageCode page, Form form)
    {
        // (with stretches: read-only in the virtual machine before the page is read, so that no store of another CPU's
        // comes in between unseen)
        if (_stretching) WatchInMachine(page.Source);
        if (_il is null)
        {
            if (Arm) StepRegionArm64();
            CommitCode();
        }
        long t0 = Stopwatch.GetTimestamp();
        Translating = page;
        // (a block made as CIL of code that has been reached often, CpuEngineOptions.IlHot, is compiled in the background)
        bool later = _il is not null && Opt.IlHot > 0 && form != Form.Bounced;
        // (and without a region, entries counted till it is worth one: CpuEngine.Promote)
        nint counter = later && IlTranslator.Promotes ? NewCounter() : 0;
        byte* from = HotP;
        Block block = _il is not null ? _il.Translate(pc, page, form, compile: !later, counter: counter)! : _translator.Translate(pc, page, form);
        if (_il is null) CodeWritten(from, HotP);
        _translateTicks += Stopwatch.GetTimestamp() - t0;
        block.Page = page;
        block.Pc = pc;
        block.Form = form;
        // (made from something else than the page's snapshot holds: the page has changed, and its blocks need a look)
        if (page.Of.SnapshotValid && !Same(block, page.Of.Snapshot)) page.Of.SnapshotValid = false;
        page.AddBlock(Key(pc, form), block);
        if (form == Form.Grouped && page.Heat is { } heat) SetHeat(heat, (int)(pc >> 2) & 0x3FF, BlockThere);
        if (block.Entry == 0 && !block.Pending) return block;
        _translatedBlocks++;
        _translatedInsns += block.Count;
        if (_il is not null) IlHolds(_il.LastCost);
        if (Opt.AdaptRegisters && form == Form.Grouped && _il is null && !OnHostSide)
        {
            History seen = _lives;
            seen.Blocks++;
            if (seen.Made.Count < 4096 && (seen.Made.Count == 0 || seen.Made[^1] != page.Of)) seen.Made.Add(page.Of);
            if (!seen.Voted)
            {
                // A new address space mostly runs what others ran before it (a program started again, a browser's
                // next process): the map they settled on for its own pages is likely to be right for it, and is
                // taken while there is little code to make again. Pages that every program runs say nothing.
                if (page.Of is { Liked: { } liked, Contested: false } && ++seen.Votes[liked.Id] == Opt.AdaptBlocks)
                {
                    seen.Voted = true;
                    if (liked != Map) _mapWanted = liked;
                }
                else if (seen.Blocks >= Opt.AdaptBlocks * 256) seen.Voted = true; // (a program of its own)
            }
        }
        if (page.Dead is not null && page.Dead.TryGetValue(Key(pc, form), out object? dead))
        {
            if (dead is Block one) JumpOn(one, block);
            else foreach (Block d in (List<Block>)dead) JumpOn(d, block);
        }
        // From now on a store into this page must come by the engine: no write-TLB entry may map it.
        if (AddCodeSource(page))
        {
            Protect(page.Source);
            // What else was made from the page, at whatever address, was made before the stores that came while
            // no one watched: this block does not vouch for it
            if (HasOtherBlocks(page)) Validate(page.Of, page.Source);
            page.Of.Compared = true;
            page.Of.ComparedAt = _flushClock;
        }
        if (block.Pending) CompileLater(block);
        return block;
    }

    /// <summary>
    /// A slice of the guest's time is over, at the block that would have run next: slices end after so many
    /// instructions, so the blocks they end at are the blocks that run, as often as they run. What those blocks
    /// refer to is what the address space's register map is chosen by. (What its code refers to as it is made
    /// says something else: a runtime's own code is made once and left, the code it compiles runs.)
    /// </summary>
    private void Sample(ulong pc)
    {
        History seen = _lives;
        if (Lookup(pc) is { Entry: not 0 } block)
        {
            ulong refers = block.Refers;
            for (int g = 0; refers != 0; g++, refers >>= 2) seen.Refers[g] += (long)(refers & 3);
            seen.Samples++;
        }
        if (seen.LookAt == 0) seen.LookAt = Opt.AdaptInstructions;
        if (seen.Ran >= seen.LookAt && seen.Samples >= 64) ConsiderMap(seen);
    }

    /// <summary>
    /// Looks at what the blocks made for the address space refer to: if another choice of registers would hold
    /// clearly more of the references than the one in use, it is wanted, and taken when the next run begins
    /// (<see cref="ChangeMap"/>). A map that there is already is taken where it is nearly as good as the best
    /// one: every map has its own copy of the code that runs under it. A change costs the code made so far, which
    /// is made again as it is reached: so the next look is after four times as many instructions as the address
    /// space has run until now, and each change asks for more than the one before.
    /// </summary>
    private void ConsiderMap(History seen)
    {
        seen.LookAt = seen.Ran * 4;
        long[] refers = seen.Refers;
        long all = 0;
        for (int g = 0; g < 32; g++) all += refers[g];
        // The registers referred to most, as many as there are host registers for
        Span<int> best = stackalloc int[HostRegisters];
        uint bestSet = 0;
        long bestHeld = 0;
        for (int n = 0; n < best.Length; n++)
        {
            int top = -1;
            for (int g = 0; g < 32; g++)
                if ((bestSet >> g & 1) == 0 && (top < 0 || refers[g] > refers[top])) top = g;
            best[n] = top; bestSet |= 1u << top; bestHeld += refers[top];
        }
        RegisterMap now = _mapWanted ?? Map, near = now;
        long nearHeld = Held(now);
        foreach (RegisterMap m in _maps)
            if (m.Side == _side && Held(m) > nearHeld) { near = m; nearHeld = Held(m); }
        RegisterMap? wanted = null;
        if ((bestHeld - nearHeld) * 100 > all * 2) wanted = MapOf(bestSet, best);
        wanted ??= near;
        if (wanted != now && (Held(wanted) - Held(now)) * 100 > all * (5 + 2 * seen.Changes))
        {
            _mapWanted = wanted;
            seen.Changes++;
            now = wanted;
        }
        // The pages it ran lately say so to the address spaces that come
        foreach (SourcePage of in seen.Made)
        {
            if (of.Liked is { } was && was != now) of.Contested = true;
            of.Liked = now;
        }
        seen.Made.Clear();

        long Held(RegisterMap m)
        {
            long sum = 0;
            for (int g = 0; g < 32; g++) if ((m.Guests >> g & 1) != 0) sum += refers[g];
            return sum;
        }
    }

    /// <summary>
    /// Between two runs: the address space goes on under another register map. The guest's registers are all in
    /// the register file then, and nothing of generated code is in flight. Its slots are emptied, so that no
    /// block made for the map before is entered: the pages' code for this map is found, or made, as it is reached.
    /// </summary>
    private void ChangeMap()
    {
        Map = _lives.Map = _mapWanted!;
        _mapWanted = null;
        _mapChanges++;
        ClearSlots(_side);
    }

    /// <summary>The code of the plain form of the block at pc, made if there is none; 0 when the cache had to be emptied for it.</summary>
    private nint EnterPlain(ulong pc)
    {
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return 0;
        if (page.TryGetBlock(Key(pc, Form.Plain), out Block? block)) return block.Entry;
        if (CacheFull) { FlushCode(); return 0; }
        return Make(pc, page, Form.Plain).Entry;
    }

    private readonly Dictionary<(ulong, ulong), int> _constants = [];

    /// <summary>Where generated code finds a 16-byte constant, from R13.</summary>
    internal int Constant(ulong low, ulong high)
    {
        if (_constants.TryGetValue((low, high), out int at)) return at;
        if (_constants.Count == ConstCount) throw new InvalidOperationException("no room for another constant");
        at = SConst + _constants.Count * 16;
        *(ulong*)(_state + at) = low; *(ulong*)(_state + at + 8) = high;
        _constants.Add((low, high), at);
        return at;
    }

    /// <summary>Whether the instruction has a translation (for the harness).</summary>
    internal bool CanTranslate(uint word) => _il?.Supported(word) ?? _translator.Supported(word);

    // ---- the optional parts of the instruction set ----

    /// <summary>
    /// The parts of the instruction set beyond ARMv8.0-A with FP and AdvSIMD that a CPU may be told to leave out,
    /// a bit each: the bits of the kernel's contract (KW_ISA_*, which are the kernel's AT_HWCAP features). PMULL is
    /// the one of 64-bit elements; the atomics are CAS, CASP, SWP and the LD&lt;op&gt;.
    /// </summary>
    public const ulong IsaAes = 1 << 0, IsaPmull = 1 << 1, IsaSha1 = 1 << 2, IsaSha2 = 1 << 3, IsaCrc32 = 1 << 4, IsaLse = 1 << 5,
        IsaSha512 = 1 << 6, IsaSha3 = 1 << 7, IsaAll = 0xFF;

    private ulong _isaOff; // (what is left out: nothing, but for a kernel that says so)

    /// <summary>The optional parts that this CPU runs: every one, until <see cref="SetIsa"/> says otherwise.</summary>
    public ulong Isa => IsaAll & ~_isaOff;

    /// <summary>
    /// Runs the parts in isa that there are and no other: an instruction of a part that is left out is no
    /// instruction of this CPU's (<see cref="CpuExit.Illegal"/>, as any word that is none). SHA-512 goes with
    /// SHA-256 and not without it. What is translated goes, since it was made for the parts as they were: not
    /// while the engine runs. The parts that are run now.
    /// </summary>
    public ulong SetIsa(ulong isa)
    {
        isa &= IsaAll;
        if ((isa & IsaSha2) == 0) isa &= ~IsaSha512;
        if (isa != Isa)
        {
            _isaOff = IsaAll & ~isa;
            if (!_alone) FlushCode();
        }
        return isa;
    }

    /// <summary>Whether a word is an instruction of a part that this CPU leaves out.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool LeftOut(uint w) => _isaOff != 0 && (IsaOf(w) & _isaOff) != 0;

    /// <summary>The optional part a word is an instruction of, or 0.</summary>
    internal static ulong IsaOf(uint w)
    {
        // CRC32B/H/W/X and CRC32CB/H/W/X: sf 0 0 11010110 Rm 010 C sz Rn Rd
        if ((w & 0x7FE0E000) == 0x1AC04000) return IsaCrc32;
        // CAS (size 0010001 L 1 Rs o0 11111 Rn Rt), CASP (0 sz 0010000 L 1 Rs o0 11111 Rn Rt), and the atomic
        // memory operations (size 111 0 00 A R 1 Rs o3 opc 00 Rn Rt) but LDAPR, which is among their encodings
        if ((w & 0x3FA07C00) == 0x08A07C00 || (w & 0xBFA07C00) == 0x08207C00) return IsaLse;
        if ((w & 0x3F200C00) == 0x38200000) return (w & 0x3FFFFC00) == 0x38BFC000 ? 0 : IsaLse;
        return ((w >> 25) & 7) == 7 ? IlTranslator.IsaOfCrypto(w) : 0;
    }

    /// <summary>A place for a block's source words and what it read beside them, for <see cref="Check"/>.</summary>
    internal int ArenaAdd(ReadOnlySpan<uint> words)
    {
        if (words.IsEmpty) return 0;
        // (what is added lies in one chunk; more words than a chunk has, which no block comes near, are a chunk of their own)
        if (_arena.Count == 0 || _arenaUsed + words.Length > _arena[^1].Length)
        {
            _arena.Add(new uint[Math.Max(1 << ArenaChunkBits, words.Length)]);
            _arenaUsed = 0;
        }
        words.CopyTo(_arena[^1].AsSpan(_arenaUsed));
        _arenaUsed += words.Length;
        return (_arena.Count - 1) << ArenaChunkBits | (_arenaUsed - words.Length);
    }

    /// <summary>Words that <see cref="ArenaAdd"/> was given, by the place it gave for them.</summary>
    private ReadOnlySpan<uint> Arena(int at, int count) => _arena[at >> ArenaChunkBits].AsSpan(at & ((1 << ArenaChunkBits) - 1), count);

    /// <summary>The code of a block of the page being translated, if there is one (for a jump within the page).</summary>
    internal nint EntryInPage(PageCode page, ulong pc)
        => page.TryGetBlock(Key(pc), out Block? b) ? b.Entry : 0;

    /// <summary>The code of a block of another page and its page's id, if that page's slot is filled now.</summary>
    internal nint EntryAcross(ulong pc, out uint pageId)
    {
        pageId = 0;
        ulong vpage = pc >> 12;
        int index = (int)(vpage & (SlotCount - 1));
        PageCode? page = PageOfId(Slot(index));
        if (page is null || page.Vpage != vpage || (pc & 3) != 0) return 0;
        if (!page.TryGetBlock(Key(pc), out Block? b) || b.Entry == 0) return 0;
        pageId = page.Id;
        return b.Entry;
    }

    /// <summary>Everything translated goes, for a CPU that starts anew. Not while the engine runs.</summary>
    public void ForgetCode()
    {
        if (!_alone) FlushCode();
    }

    /// <summary>Everything translated goes: the cache is full.</summary>
    private void FlushCode()
    {
        _cacheFlushes++;
        _recCount = 0; // (in a virtual machine: the records of the blocks' instructions)
        HotP = _hotStart;
        ColdP = _coldStart;
        if (Arm) ResetRegionsArm64();
        FreeSnapshots();
        _pageCodes.Clear(); _bySource.Clear(); _codeSources.Clear();
        ForgetOps();
        Array.Clear(_codeHas);
        ForgetSpaces();
        _lives.Made.Clear();
        foreach (Space space in _spaces.Values) space.Lives.Made.Clear();
        Sites.Clear(); SiteConds.Clear(); PlainSites.Clear();
        if (_arena.Count > 1) _arena.RemoveRange(1, _arena.Count - 1);
        _arenaUsed = 0;
        // (the pages go, and a slot's page of before is none: the ids go on from where they are)
        Array.Clear(_byId, 0, _byIdCount);
        _byIdCount = 0;
        _firstPageId = _nextPageId;
        ClearSlots();
        foreach (CodeSide side in _sides) new Span<byte>(_state + side.JumpsAt, JcSize * JcEntry).Fill(0xFF);
        ClearTlb();
        if (_il is not null) FlushIl();
    }

    // ---- what the guest's page tables say, and when they change ----

    // Linux on arm64 has the processor ignore the top byte of a data address of a program's (TBI0: Android's heap,
    // HWASan and others keep a tag there). Bits 55 to 48 are part of the address still, and so is all of a pc.
    internal const ulong DataAddressBits = 0x00FF_FFFF_FFFF_FFFFUL;

    /// <summary>A data address without its tag: what the page tables are asked for, and what the kernel is told of a fault.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong DataAddress(ulong address) => address & DataAddressBits;

    private bool FillTlb(ulong address, bool write)
    {
        // The TLB is looked into with the address as it is, so an entry's page has the tag, and what is added to it
        // takes the tag off. The guest's page tables, and what is known of the page, go by the address without it.
        ulong vpage = address >> 12, untagged = DataAddress(address) >> 12;
        // (put out of its place by another page, and nothing else since: in again, without a walk)
        if (s_second != 0 && BackIn(vpage, write)) return true;
        _pages.Accessing = true;
        byte* page = untagged >> 36 == 0 ? _pages.ResolveData(untagged, write) : null;
        _pages.Accessing = false;
        if (page == null) { _noPage = true; return false; }
        if (vpage != untagged) _tagged = true;
        if (write && IsCodeSource(page)) Unprotect(page);
        byte life = _lives.Ask(untagged);
        SetEntry(write, vpage, page, 0, life);
        // The other kind of access to the page is likely to follow
        if (write) SetEntry(false, vpage, page, 0, life);
        else if (_pages.ResolveData(untagged, write: true) == page && !IsCodeSource(page)) SetEntry(true, vpage, page, 0, life);
        _tlbFills++;
        return true;
    }

    /// <summary>
    /// A TLB entry for the page; age: for how many turns of its address space it has not been asked for, of the
    /// life that it is given (<see cref="Asked"/>).
    /// </summary>
    private void SetEntry(bool write, ulong vpage, byte* page, byte age, byte life)
    {
        int i = (int)(vpage & (ulong)(Opt.TlbEntries - 1));
        ulong* entry = (ulong*)(_state + (write ? STlbW : STlbR) + i * 16);
        // (an empty entry, listed for the flushes: all ones, or zero anywhere but in the first, where zero is the
        // page at the address 0, filled; EmptyAtZero)
        if (entry[0] == ulong.MaxValue || entry[0] == 0 && i != 0) (write ? _filledWrite : _filledRead).Add(i);
        else if (s_second != 0 && entry[0] != vpage << 12) PutOut(write, entry, i);
        if (s_second != 0) DropSecond(write, vpage);
        entry[0] = vpage << 12;
        entry[1] = (ulong)page - (vpage << 12);
        (write ? WriteAges : ReadAges)[i] = new TlbAge { Age = age, Life = life };
        if (write) Chain(i, Bit(page));
        Emulated?.Touch(page);
        if (_vm is not null && !_vmBehind) VmMap(vpage, page, write);
    }

    // The pages of guest memory that have been among _codeSources, a bit each by the page's number (so a set bit
    // says "maybe"): a fill asks it before it asks _codeSources itself, which nearly every time spares the question.
    private readonly ulong[] _codeHas = new ulong[1 << 10];

    // The write TLB's entries by the page each is for, so that Protect finds a page's without looking at them all:
    // a chain for every value of the same bits of a page's number (pages that share them share a chain, and
    // Protect compares). An entry is put on its page's chain when it is filled and stays there, also after it is
    // flushed by itself, until its place is filled for a page of another chain or the write TLB is emptied; so
    // every entry that holds a page is on that page's chain. Each is an entry's index plus one, 0 for none.
    private Span<int> WriteFirst => new(_writeFirst, WriteChains);    // by the page's bits: the chain's first entry
    private Span<int> WriteNext => new(_writeNext, Opt.TlbEntries);   // by entry: the one after it on its chain
    private Span<int> WriteOn => new(_writeOn, Opt.TlbEntries);       // by entry: the chain it is on, as the page's bits plus one

    private void Chain(int index, int bit) => ChainAt(_writeFirst, _writeNext, _writeOn, index, bit);

    // (static, by the tables themselves: the interpreter's forms put an entry back in its place too, LeftMissW)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ChainAt(int* first, int* next, int* onOf, int index, int bit)
    {
        int on = onOf[index] - 1;
        if (on == bit) return;
        if (on >= 0)
        {
            // (off the chain of the page that the place held before: found from the chain's start, which is a few
            // entries at most)
            int* link = &first[on];
            while (*link != index + 1) link = &next[*link - 1];
            *link = next[index];
        }
        next[index] = first[bit];
        first[bit] = index + 1;
        onOf[index] = bit + 1;
    }

    /// <summary>The write TLB is being emptied (its filled entries are still listed): no entry is on a chain.</summary>
    private void Unchain()
    {
        if (_filledWrite.Count < Opt.TlbEntries / 8)
        {
            // (every entry on a chain is listed: it was filled since the TLB was last empty)
            foreach (int i in _filledWrite)
            {
                int on = WriteOn[i];
                if (on == 0) continue;
                WriteFirst[on - 1] = 0;
                WriteOn[i] = 0;
            }
        }
        else
        {
            WriteFirst.Clear();
            WriteOn.Clear();
        }
    }

    private static int Bit(byte* page) => (int)((nuint)page >> 12) & (WriteChains - 1);

    internal bool IsCodeSource(byte* page) => (_codeHas[Bit(page) >> 6] & 1UL << (Bit(page) & 63)) != 0 && _codeSources.Contains((nint)page);

    /// <summary>From now on stores into the page that this code was made from come by the engine; false: they did already.</summary>
    private bool AddCodeSource(PageCode page)
    {
        if (!_codeSources.Add((nint)page.Source)) return false;
        page.Of.Protected = true;
        _codeHas[Bit(page.Source) >> 6] |= 1UL << (Bit(page.Source) & 63);
        return true;
    }

    /// <summary>Code was made from the page (or may run again): no entry of the write TLB may hold the page from now on.</summary>
    private void Protect(byte* source)
    {
        // (the machine's page tables keep what the write TLB has let go of since: they are asked whatever it says)
        _vm?.WriteProtect(source);
        // (the guest's code unchanged, with stretches on the engine's: the virtual machine may not write there either)
        if (_stretching) WatchInMachine(source);
        // (the entries on the page's chain, which are the few for pages with the same bits in their numbers)
        for (int at = WriteFirst[Bit(source)]; at != 0; at = WriteNext[at - 1])
        {
            ulong* entry = (ulong*)(_state + STlbW + (long)(at - 1) * 16);
            if (entry[0] != ulong.MaxValue && entry[0] + entry[1] == (ulong)source) entry[0] = ulong.MaxValue;
        }
        if (s_second != 0) ProtectSecond(source);
    }

    private void ClearTlb(bool read = true)
    {
        if (read) Clear(STlbR, _filledRead);
        Unchain();
        Clear(STlbW, _filledWrite);
        if (s_second != 0)
        {
            if (read) ClearSecond(false);
            ClearSecond(true);
        }

        void Clear(int tlb, List<int> filled)
        {
            // Entry by entry when few are filled: the kernel flushes often
            if (filled.Count < Opt.TlbEntries / 8)
                foreach (int i in filled) *(ulong*)(_state + tlb + (long)i * 16) = ulong.MaxValue;
            else
                for (long i = 0; i < Opt.TlbEntries; i++) *(ulong*)(_state + tlb + i * 16) = ulong.MaxValue;
            filled.Clear();
        }
    }

    /// <summary>Any mapping of the address space may have changed, or anything of the others'.</summary>
    public void FlushAll()
    {
        VmClear();
        if (RunsUnchanged) FlushUnchanged();
        ForgetMappings();
    }

    private void ForgetMappings()
    {
        _flushes++;
        // (what the address spaces that are away had in use is forgotten by this count: SwitchSpace)
        _flushedAllAt = NextFlush();
        ClearTlb();
        ClearSlots();
    }

    // ---- the address spaces that take turns ----

    /// <summary>
    /// What an address space had in the TLBs and the slots when it was the CPU's last: the pages, each with the
    /// number of turns for which it has not been asked for.
    /// </summary>
    private sealed class Space
    {
        public readonly List<ulong> Read = [], Write = []; // page number << 16 | the turns it is given << 8 | turns
        public readonly List<(PageCode Page, byte Turns)> Code = [];
        public long Used;
        public uint LeftAt; // the count of the kernel's flushes when it left: what was flushed since does not come back
        public History Lives = new();
    }

    /// <summary>
    /// What an address space's pages of data have shown of themselves: for how many turns each is brought back
    /// without being asked for, and when it was asked for last (<see cref="Asked"/>). By a hash of the page's
    /// number, with some bits of it to tell whose the entry is: a hint, which may be another page's now and then.
    /// </summary>
    private sealed class History
    {
        public const int Size = 1 << 14;
        public readonly byte[] Life = new byte[Size];
        public readonly ushort[] Tag = new ushort[Size], AskedAt = new ushort[Size];
        public int Turn; // how many turns the address space has had
        // The address space's code: how often its blocks refer to each guest register, how many blocks that is of,
        // and the register map chosen by it (null: the engine's first)
        public readonly long[] Refers = new long[32];
        public int Blocks, Changes, Samples;
        public long Ran, LookAt; // the guest instructions it has run, and when its map is looked at next
        public RegisterMap? Map;
        // The pages whose code was made for it since its map was looked at last, and (while it is new) which maps
        // the address spaces before it settled on for such pages
        public readonly List<SourcePage> Made = [];
        public readonly int[] Votes = new int[MapsMost];
        public bool Voted;

        public void Clear()
        {
            Array.Clear(Life); Array.Clear(Tag); Turn = 0;
            Array.Clear(Refers); Blocks = Changes = Samples = 0; Ran = LookAt = 0; Map = null;
            Made.Clear(); Array.Clear(Votes); Voted = false;
        }

        /// <summary>The page is asked for, in this turn: the turns it is given from now on.</summary>
        public byte Ask(ulong vpage)
        {
            ulong mixed = vpage * 0x9E3779B97F4A7C15;
            int h = (int)(mixed >> 50);
            ushort tag = (ushort)(mixed >> 32);
            byte life = Asked(Tag[h] == tag ? Life[h] : (byte)0, (ushort)(Turn - AskedAt[h]), SpaceTurnsFirst, DataTurnsWorth);
            Life[h] = life;
            Tag[h] = tag;
            AskedAt[h] = (ushort)Turn;
            return life;
        }
    }

    private static int FromEnvironment(string name, int otherwise) => int.TryParse(Environment.GetEnvironmentVariable(name), out int n) ? n : otherwise;
    private static readonly int SpaceEntries = FromEnvironment("RULIDOT_CPU_SPACE_ENTRIES", 4096); // of each kind, for one address space
    // For how many turns a page is brought back without being asked for: at first, and at most (see Asked)
    private static readonly int SpaceTurnsFirst = Math.Clamp(FromEnvironment("RULIDOT_CPU_SPACE_FIRST", 2), 1, 255);
    private static readonly int SpaceTurns = Math.Clamp(FromEnvironment("RULIDOT_CPU_SPACE_TURNS", 64), SpaceTurnsFirst, 255);
    // Bringing a page back costs a walk of the page tables every turn, asking for it a way out of generated code
    // when it is used: four times as much for a page of data, and a dozen times for a page of code, where it is
    // a jump that leaves and nothing of what it needs is in the host's caches. A page asked for after fewer turns
    // than that without it is worth bringing back.
    private const int DataTurnsWorth = 4, CodeTurnsWorth = 12;

    private History _lives = new();

    /// <summary>
    /// The guest asked for a page: by an access that the TLB had no entry for, or by a jump into a page whose slot
    /// was empty. That is all the engine sees of a page's use, and when a page comes back with its address space
    /// it is not seen at all. So a page is let go after as many turns as it is given, and what happens then says
    /// how it is used. Asked for within the few turns that asking costs as much as bringing it back all the
    /// while: it is worth bringing back, and is given twice as many turns, so that it is asked for ever more
    /// rarely. Asked for later than that, or for the first time: it may be used once, and is given a few. (Asked
    /// for before it was let go, because a flush took it: that says nothing.)
    /// </summary>
    /// <param name="life">The turns it had; 0: it is not known.</param>
    /// <param name="since">The turns since it was asked for last.</param>
    private static byte Asked(byte life, int since, int first, int worth)
    {
        if (life == 0) return (byte)first;
        int without = since - life - 1;
        return without < 0 ? life : without < worth ? (byte)Math.Min(life * 2, SpaceTurns) : (byte)first;
    }

    private readonly Dictionary<ulong, Space> _spaces = [];
    private readonly Stack<Space> _spareSpaces = [];
    private ulong _space = ulong.MaxValue;
    // Age and lifetime are set and saved together for each TLB entry.
    private struct TlbAge
    {
        public byte Age, Life;
    }
    private Span<TlbAge> ReadAges => new(_tlbAges, Opt.TlbEntries);
    private Span<TlbAge> WriteAges => new(_tlbAges + Opt.TlbEntries, Opt.TlbEntries);
    private long _switches, _broughtBack, _spaceClock, _switchTicks;

    /// <summary>
    /// What the address spaces that are away had in use is forgotten (the pages of code are gone); what their pages
    /// have shown of themselves is not.
    /// </summary>
    /// <remarks>
    /// A flush of the kernel's forgets nothing here: it is counted, and an address space that returns brings back
    /// only what no flush has named since it left (<see cref="Space.LeftAt"/>, <see cref="Return"/>). A shell that
    /// starts programs has the kernel flush everything at every fork and at every exit, and each such flush cleared
    /// a table of 128 KiB here, by which a flush of a range found the remembered pages of code it named, and which
    /// that flush then searched every remembered address space for: a twelfth of a loop of forks.
    /// </remarks>
    private void ForgetSpaces()
    {
        foreach (Space space in _spaces.Values) { space.Read.Clear(); space.Write.Clear(); space.Code.Clear(); }
    }

    private void Spare(Space space)
    {
        space.Read.Clear(); space.Write.Clear(); space.Code.Clear();
        _spareSpaces.Push(space);
    }

    /// <summary>
    /// Another address space is the CPU's from now on (the kernel's kw_set_pgd), named by a key that is its alone
    /// while it lives; the guest's pages are already those of the new one. A browser is processes that take
    /// turns, hundreds of times a second, and each turn began with empty TLBs and slots: every page touched again
    /// was a way out of generated code, a walk of the page tables and, for a page of code, a comparison with what
    /// its blocks were made from. So the pages an address space had in use are remembered when it leaves, and
    /// brought back when it returns.
    /// </summary>
    /// <remarks>
    /// Nothing is taken on trust about the mappings: the kernel does not tell a CPU what it changes in an address
    /// space that is not the CPU's at the time, so every page brought back is looked up in the page tables again,
    /// as a miss would have. What is not repeated is the comparison of a page of code with its snapshot, where the
    /// page is still the one the blocks were made from and no store has come to it by the engine since it was last
    /// compared. Such a page changes without the engine's knowledge only by a store of the kernel's or of another
    /// CPU, which is the case that hardware, too, leaves to the IC IVAU (or to the flush of the mapping, which
    /// empties the slot here as before).
    /// </remarks>
    public void SwitchSpace(ulong key)
    {
        // (the machine's page tables are kept for each address space, and looked up again now: Hypervisor.Recheck)
        if (_vm is not null) VmSwitch(key);
        if (RunsUnchanged) SwitchUnchanged(key);
        if (StretchesOnHost) SwitchStretches(key);
        _switches++;
        if (Opt.Spaces <= 0 || _pages is null)
        {
            ClearTlb();
            ClearSlots();
            _space = key;
            return;
        }
        long start = Stopwatch.GetTimestamp();
        Leave();
        _space = key;
        if (_spaces.Remove(key, out Space? space))
        {
            (_lives, space.Lives) = (space.Lives, _lives);
            _lives.Turn++;
            Map = MapOn(_side);
            // (everything flushed since it left: any of its mappings may have changed, and nothing comes back)
            if (space.LeftAt >= _flushedAllAt) Return(space);
            Spare(space);
        }
        else
        {
            _lives.Clear(); // (an address space that is not known: nothing has been seen of its pages)
            Map = MapOn(_side);
        }
        _mapWanted = null;
        _switchTicks += Stopwatch.GetTimestamp() - start;
    }

    /// <summary>The register map that the address space's code of a side is made for now.</summary>
    private RegisterMap MapOn(CodeSide side) => side == _sides[0] ? _lives.Map ?? _maps[0] : _hostMap!;

    /// <summary>The TLBs and slots as they are go to the memory of the address space that leaves, and are emptied.</summary>
    private void Leave()
    {
        Space? space = null;
        int filledSlots = 0;
        foreach (CodeSide side in _sides) filledSlots += side.FilledSlots.Count;
        if (_space != ulong.MaxValue && _filledRead.Count + _filledWrite.Count + filledSlots != 0)
        {
            if (_spaces.Count >= Opt.Spaces)
            {
                // (room: the one that was the CPU's longest ago goes)
                ulong oldest = 0; long used = long.MaxValue;
                foreach (var (k, v) in _spaces) if (v.Used < used) { used = v.Used; oldest = k; }
                if (_spaces.Remove(oldest, out Space? gone)) Spare(gone);
            }
            space = _spareSpaces.Count != 0 ? _spareSpaces.Pop() : new Space();
            space.Used = ++_spaceClock;
            space.LeftAt = _flushClock;
            _spaces[_space] = space;
        }
        // (code in a machine that keeps its page tables does not use the TLBs: the interpreter alone does, which fills them
        // as it goes, without a way out of the machine)
        Space? pages = _vm is null || StretchesOnHost || VmSpaces == 0 ? space : null;
        // (the pages put out by another come back first, and are put out again by the same)
        if (s_second != 0) ClearSecond(false, pages?.Read);
        Take(STlbR, _filledRead, ReadAges, pages?.Read);
        Unchain();
        if (s_second != 0) ClearSecond(true, pages?.Write);
        Take(STlbW, _filledWrite, WriteAges, pages?.Write);
        foreach (CodeSide side in _sides)
        {
            foreach (int index in side.FilledSlots)
            {
                uint id = side.Slots[index];
                byte turns = unchecked((byte)(side.AgeSlot[index] - 1));
                side.AgeSlot[index] = 0;
                if (id == 0) continue;
                side.Slots[index] = 0;
                if (space is null || space.Code.Count >= SpaceEntries * _sides.Length || PageOfId(id) is not { } page || turns >= page.Life) continue;
                space.Code.Add((page, turns));
            }
            side.FilledSlots.Clear();
        }
        // What the pages of this address space have shown of themselves goes with it
        if (space is not null) (space.Lives, _lives) = (_lives, space.Lives);

        void Take(int tlb, List<int> filled, Span<TlbAge> ages, List<ulong>? list)
        {
            foreach (int i in filled)
            {
                ulong* entry = (ulong*)(_state + tlb + (long)i * 16);
                if (entry[0] == ulong.MaxValue) continue; // (flushed since, or listed twice)
                if (list is not null)
                {
                    TlbAge a = ages[i];
                    // (a list's entry has no room for a tag: such a page is asked for again)
                    if (entry[0] >> 48 == 0 && a.Age < a.Life && list.Count < SpaceEntries) list.Add(entry[0] >> 12 << 16 | (ulong)a.Life << 8 | a.Age);
                }
                entry[0] = ulong.MaxValue;
            }
            filled.Clear();
        }
    }

    /// <summary>
    /// The pages an address space had in use, as its page tables have them now. Whether a page brought back is
    /// used again cannot be seen (that is the point of bringing it back), so each one is counted a turn older, and
    /// a page that has not been asked for in as many turns as it is given (<see cref="Asked"/>) is not brought
    /// back: if it is still in use it is asked for once more, young again and given twice as many; if not, it is
    /// gone.
    /// </summary>
    private void Return(Space space)
    {
        foreach (ulong entry in space.Write)
        {
            // (a store into a page of code must come by the engine, when it comes: not ahead of time)
            ulong vpage = entry >> 16;
            byte* page = _pages.ResolveData(vpage, write: true);
            if (page == null) continue;
            byte age = (byte)((byte)entry + 1), life = (byte)(entry >> 8);
            if (!IsCodeSource(page)) { SetEntry(true, vpage, page, age, life); _broughtBack++; }
            // A page that may be written may be read: its entry for reads comes with this walk (below it is
            // found to be there, and keeps the turns that the list has for it)
            SetEntry(false, vpage, page, age, life);
        }
        foreach (ulong entry in space.Read)
        {
            ulong vpage = entry >> 16;
            byte age = (byte)((byte)entry + 1), life = (byte)(entry >> 8);
            int i = (int)(vpage & (ulong)(Opt.TlbEntries - 1));
            if (*(ulong*)(_state + STlbR + i * 16) == vpage << 12) { ReadAges[i] = new TlbAge { Age = age, Life = life }; _broughtBack++; continue; }
            byte* page = _pages.ResolveData(vpage, write: false);
            if (page != null) { SetEntry(false, vpage, page, age, life); _broughtBack++; }
        }
        foreach (var (page, turns) in space.Code)
        {
            int index = (int)(page.Vpage & (SlotCount - 1));
            CodeSide side = page.Map.Side;
            // The kernel flushes on the CPU at hand also for a write of its own into another address space's pages
            // (a debugger's): a page of code whose address a flush has named since its address space left is not
            // brought back, and is compared when its slot is filled (by the end of its page's number, as there)
            if (_flushedAt[page.Vpage & 0xFFFF] > space.LeftAt) continue;
            if (page.Map != MapOn(side) || side.Slots[index] != 0 || _pages.ResolveExec(page.Vpage) != page.Source) continue;
            // Compared with its blocks, and no store by the engine since: or the slot stays empty, and whoever
            // enters the page fills it as ever. (With stretches, compared since the address space came back, which
            // none has been)
            if (page.Count != 0 && (!page.Of.Compared || page.Of.ComparedAt < _codeTrustedAt)) continue;
            side.Slots[index] = side.SlotWas[index] = page.Id;
            // An age of 255 wraps to zero. It cannot survive Leave, and if refilled before
            // then it may be listed twice, as Leave tolerates.
            side.AgeSlot[index] = unchecked((byte)(turns + 2));
            side.FilledSlots.Add(index);
            _broughtBack++;
        }
    }

    private void ClearSlots()
    {
        foreach (CodeSide side in _sides) ClearSlots(side);
    }

    private static void ClearSlots(CodeSide side)
    {
        if (side.FilledSlots.Count < SlotCount / 16)
            foreach (int index in side.FilledSlots)
            {
                side.Slots[index] = 0;
                side.AgeSlot[index] = 0;
            }
        else
        {
            new Span<uint>(side.Slots, SlotCount).Clear();
            new Span<byte>(side.AgeSlot, SlotCount).Clear();
        }
        side.FilledSlots.Clear();
    }

    /// <summary>The mappings of [start, end) may have changed (or what the pages hold, by the kernel's doing).</summary>
    public void FlushRange(ulong start, ulong end)
    {
        ulong first = start >> 12, last = (end - 1) >> 12;
        if (end <= start) return;
        if (last - first >= 1024)
        {
            // (the machine's tables have what there is of a range, however large it is: the rest of them stays)
            if (_machine is null) FlushAll(); else { _machine.Flush(start & ~0xFFFUL, end); ForgetMappings(); }
            return;
        }
        // The kernel flushes on the CPU at hand also for a write of its own into another address space's pages (a
        // debugger's): no remembered page of code in the range is brought back without being compared (Return goes
        // by this count), and none has its slot filled without
        if (RunsUnchanged) FlushUnchanged(first, last);
        uint now = NextFlush();
        for (ulong vpage = first; vpage <= last; vpage++)
        {
            _flushedAt[vpage & 0xFFFF] = now;
            long i = (long)(vpage & (ulong)(Opt.TlbEntries - 1));
            // (they stay in the lists of filled entries, where one more index does no harm)
            if (DataAddress(*(ulong*)(_state + STlbR + i * 16)) == vpage << 12) *(ulong*)(_state + STlbR + i * 16) = ulong.MaxValue;
            if (DataAddress(*(ulong*)(_state + STlbW + i * 16)) == vpage << 12) *(ulong*)(_state + STlbW + i * 16) = ulong.MaxValue;
            if (s_second != 0) FlushSecond(vpage);
            if (!_vmBehind) _vm?.UnmapGuest(vpage);
            int index = (int)(vpage & (SlotCount - 1));
            foreach (CodeSide side in _sides)
                if (PageOfId(side.SlotWas[index]) is { } page && page.Vpage == vpage) side.Slots[index] = 0;
        }
    }

    /// <summary>The guest stored into this page of translated code, or announced new code in it: its blocks are checked now.</summary>
    public void Revalidate(byte* page)
    {
        if (_bySource.TryGetValue((nint)page, out SourcePage? of)) Validate(of, page);
    }

    /// <summary>IC IVAU: the guest announces new code at this address, to every CPU.</summary>
    public void CodeChanged(ulong address)
    {
        ulong vpage = DataAddress(address) >> 12; // (cache maintenance is by data address)
        byte* page = vpage >> 36 == 0 ? _pages.ResolveExec(vpage) : null;
        if (page != null)
        {
            Revalidate(page);
            if (_apple is not null) sys_icache_invalidate(page, 4096); // (a single step's: the page's code runs unchanged next)
            Opt.Peers?.Announce(this, (nint)page);
        }
        int index = (int)(vpage & (SlotCount - 1));
        foreach (CodeSide side in _sides)
            if (PageOfId(side.SlotWas[index]) is { } p && p.Vpage == vpage && p.Source != page) side.Slots[index] = 0;
    }

    /// <summary>
    /// Whoever owns the guest's memory has given this page of it other contents than it had, by writes of its own
    /// (a page it freed and has made another's; a debugger's write into code), or may have: what was made from the
    /// page is compared with it before it runs again, on every CPU. (The kernel's kw_flush_icache. A kernel says it
    /// when it maps a page for execution whose contents it has made since it last said so, as arm64's kernel
    /// decides what its instruction cache has not seen: PG_dcache_clean.) Code of the page that is running goes on
    /// until it leaves the page, as after a store of another CPU's: what hardware leaves to IC IVAU.
    /// </summary>
    public void ContentsChanged(byte* page)
    {
        _contentsChanged++;
        if (RunsUnchanged)
        {
            // (the guest's code as it is, in a virtual machine: what the processor has of the page's code goes. On
            // Windows on Arm the machine walks the guest's tables itself, and all it holds goes: not run yet there)
            if (_machine is not null) _machine.Clear(); else _apple!.FlushCode();
            // (and with stretches, what the engine has made of it)
            if (!_stretching) return;
        }
        if (_bySource.TryGetValue((nint)page, out SourcePage? of))
        {
            of.Compared = false;
            foreach (PageCode p in of.Codes)
                if (SlotOf(p) == p.Id) SlotOf(p) = 0;
        }
        Opt.Peers?.Announce(this, (nint)page);
    }

    private long _contentsChanged;
    /// <summary>How often <see cref="ContentsChanged"/> was said of a page.</summary>
    public long ContentsChangedCount => _contentsChanged;

    private void FreeSnapshots()
    {
        foreach (SourcePage of in _bySource.Values)
            if (of.Snapshot != null) { NativeMemory.Free(of.Snapshot); of.Snapshot = null; of.SnapshotValid = of.OpsOfSnapshot = false; }
    }

    public void Dispose()
    {
        FreeSecond();
        Opt.Peers?.Remove(this);
        foreach (CodeSide side in _sides) NativeMemory.Free(side.AgeSlot);
        NativeMemory.Free(_flushedAt);
        FreeSnapshots();
        FreeOwn();
        DisposeIl();
        Emulated?.Dispose();
        if (_stretching) { _apple?.Untell(WrittenTold); _machine?.Untell(WrittenTold); }
        _apple?.Dispose();
        _machine?.Dispose();
        if (_vm is not null)
        {
            _vm.Dispose();
            UnmapMemory((nint)_vmStack, VmStackBytes);
        }
        if (StretchesOnHost) UnmapMemory((nint)_sides[1].SlotWas, HostHistoryBytes);
        UnmapMemory((nint)_history, HistoryBytes);
        UnmapMemory((nint)_state, (nuint)_stateBytes);
        if (_managed) return;
        UnmapMemory((nint)_code, (nuint)_codeBytes);
        if (_toWritable != 0) UnmapMemory((nint)_code + _toWritable, (nuint)_codeBytes);
    }

    // ---- the host's memory and stack ----

    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04, PageExecuteReadWrite = 0x40;

    /// <summary>
    /// Memory of the host's that reads as zero. Without commit it is address space only, to be committed in parts
    /// (Windows; elsewhere memory is there once it is touched, and nothing is to be done). Own: memory that a virtual
    /// machine maps at its own address, which on Linux goes where the guest's pages do not (Hypervisor.AllocateOwn).
    /// Large: in large pages where Linux has them (memory that is used all over); else in pages of 4 KiB, of which
    /// only those touched are there.
    /// </summary>
    private static nint MapMemory(nuint size, bool exec, bool commit, bool own = false, bool large = true)
    {
        if (OperatingSystem.IsWindows())
        {
            // (No large pages here: Windows gives them to those who hold the privilege to lock memory, all at once)
            nint q = VirtualAlloc(0, size, MemReserve | (commit ? MemCommit : 0), exec ? PageExecuteReadWrite : PageReadWrite);
            if (q == 0) throw new OutOfMemoryException($"VirtualAlloc of {size} bytes failed ({Marshal.GetLastPInvokeError()})");
            return q;
        }
        if (OperatingSystem.IsMacOS()) return MapMemoryMacOS(size); // (never to run: that is MapCodeMacOS)
        const int PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4, MAP_PRIVATE = 2, MAP_ANONYMOUS = 0x20, MAP_NORESERVE = 0x4000;
        const int MADV_HUGEPAGE = 14;
        if (!large)
        {
            nint small = mmap(0, size, PROT_READ | PROT_WRITE | (exec ? PROT_EXEC : 0), MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
            return small != -1 ? small : throw new OutOfMemoryException($"mmap of {size} bytes failed ({Marshal.GetLastPInvokeError()})");
        }
        nint aligned = own ? (nint)GuestCpu.Hypervisor.AllocateOwn(size, exec) : 0;
        if (aligned == 0)
        {
            // Two more MiB, to start at a multiple of 2 MiB: the code and the tables are worth large pages
            nint p = mmap(0, size + (2 << 20), PROT_READ | PROT_WRITE | (exec ? PROT_EXEC : 0), MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
            if (p == -1) throw new OutOfMemoryException($"mmap of {size} bytes failed ({Marshal.GetLastPInvokeError()})");
            aligned = (p + (2 << 20) - 1) & ~(nint)((2 << 20) - 1);
            if (aligned != p) munmap(p, (nuint)(aligned - p));
        }
        if (Environment.GetEnvironmentVariable("RULIDOT_CPU_HUGEPAGES") != "0") madvise(aligned, size, MADV_HUGEPAGE);
        return aligned;
    }

    private static void UnmapMemory(nint address, nuint size)
    {
        if (OperatingSystem.IsWindows()) VirtualFree(address, 0, MemRelease);
        else munmap(address, size);
    }

    [ThreadStatic]
    private static nuint t_stackFloor;

    /// <summary>
    /// Windows and macOS: the lowest address of this thread's stack that guest calls may push to. The stack ends
    /// where it was reserved to, however much of it the thread has used so far, and past its end is an exception
    /// that nothing in generated code can take. (On Linux the engine is run on stacks that have the megabyte to spare.)
    /// </summary>
    private static nuint StackFloor()
    {
        const int kept = 128 << 10; // (what is left below the floor: for whatever else comes to run on this stack)
        if (t_stackFloor == 0)
        {
            nuint low;
            if (OperatingSystem.IsMacOS()) low = StackEndMacOS();
            else GetCurrentThreadStackLimits(out low, out _);
            t_stackFloor = low + kept;
        }
        return t_stackFloor;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport("libc")]
    private static partial int munmap(nint addr, nuint length);

    [LibraryImport("libc")]
    private static partial int madvise(nint addr, nuint length, int advice);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int VirtualFree(nint address, nuint size, uint freeType);

    [LibraryImport("kernel32")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int GetProcessMitigationPolicy(nint process, int policy, void* buffer, nuint length);

    [LibraryImport("kernel32")]
    private static partial void GetCurrentThreadStackLimits(out nuint lowLimit, out nuint highLimit);
}
