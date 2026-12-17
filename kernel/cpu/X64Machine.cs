// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// The guest's x86-64 code, unchanged, on an x64 host without a hypervisor (docs/x64-native.md): a task that its
/// loader has made one of x86-64 (a UDF of <see cref="SwitchWord"/>) runs in a process of the host's that has the
/// pages of its address space (<see cref="X64Stub"/>), and the kernel sees an arm64 task all the same: its system
/// calls are made arm64's (<see cref="X64Syscalls"/>), its registers are kept in struct kw_regs where the kernel keeps
/// them across everything it does, and a signal's frame of arm64's is made one of x86-64's on the way into the
/// handler and back.
/// </summary>
/// <remarks>
/// <para>
/// struct kw_regs of an x86-64 task: x9 to x23 rax, rcx, rdx, rbx, rbp, rsi, rdi, r8 to r15 (their homes); sp rsp; pc
/// rip; tpidr_el0 the FS base; x27 rflags; x28 the GS base; x25 the system call that the kernel makes for it
/// (<see cref="SlotCall"/>); x26 the pc that the kernel was given back last (<see cref="SlotStopped"/>), by which a
/// restart of a system call and a signal's handler are told; _pad bit 0 that the task is one of x86-64, and above it
/// the task's number here, whose state of the processor's vector and x87 registers is kept here
/// (<see cref="TaskState"/>), not in struct kw_regs, which has no room for it. x0 to x5 and x8 are a system call's
/// for the kernel, x29 and x30 the kernel's at a signal. A fork copies all of it: a task whose number is another's,
/// whose registers are elsewhere, is a new one, with a copy of the other's state. An exec clears it.
/// </para>
/// <para>
/// The kernel's CPU walks the guest's page tables for the stub as it does for the engine, and the stub maps what it
/// is told: a page fault in the stub that the tables allow is a mapping, and one they do not is the guest's fault.
/// The kernel's flushes take mappings away; an address space that was away is looked up again when it comes back.
/// </para>
/// </remarks>
internal sealed unsafe class X64Machine : IDisposable
{
    /// <summary>UDF #0x8664: the loader's word that its task is one of x86-64 from now on (x0: rip, x1: rsp).</summary>
    public const uint SwitchWord = 0x0000_8664;

    // struct kw_regs, by 64-bit word
    public const int Pc = 32, Sp = 31, Tpidr = 35;
    private const int PadOffset = 276;
    private const int HomeBase = 9;
    public const int SlotScratch = 24, SlotCall = 25, SlotStopped = 26, SlotFlags = 27, SlotGs = 28;
    public const ulong NoCall = ulong.MaxValue;
    /// <summary>
    /// What the kernel's sp is below rsp: x86-64's red zone, which code may use below its stack pointer and which a
    /// signal's frame does not overwrite. The kernel puts its frame right below sp, as arm64 has none.
    /// </summary>
    public const ulong RedZone = 128;
    public const int Rax = 0, Rcx = 1, Rdx = 2, Rbx = 3, Rbp = 4, Rsi = 5, Rdi = 6, R8 = 7, R9 = 8, R10 = 9, R11 = 10, R12 = 11, R13 = 12, R14 = 13, R15 = 14;
    private static ReadOnlySpan<byte> GregOfHome => [13, 14, 12, 11, 10, 9, 8, 0, 1, 2, 3, 4, 5, 6, 7];

    // struct kw_cpu
    private const int CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, EventIllegal = 3, EventBreakpoint = 4, EventMisaligned = 5, EventInterrupt = 6;
    private const int AccessRead = 0, AccessWrite = 1, AccessExec = 2;

    // x86-64's ucontext: the general registers of uc_mcontext (REG_R8 ... REG_CR2), the FP state's pointer
    private const int UcFlags = 0, UcStack = 16, UcGregs = 40, UcFpstate = 40 + 23 * 8, UcReserved = UcFpstate + 8, UcSigmask = 296, UcSize = 304;
    private const int GRsp = 15, GRip = 16, GEfl = 17, GCsgsfs = 18, GErr = 19, GTrapno = 20, GOldmask = 21, GCr2 = 22;
    // The FP state's software bytes (fxsave's last 48): magic, the size with the magic at its end, features, the size of XSAVE's
    private const int FpMagicAt = 464, FpExtendedAt = 468, FpXstateAt = 480;
    private const uint FpMagic1 = 0x46505853, FpMagic2 = 0x46505845;

    private readonly IGuestPages _pages;
    private readonly byte* _mem;
    private readonly ulong _memSize;
    private readonly int _memoryFd;
    private readonly int _spinUs;
    private readonly long _spinTicks;
    private readonly int _most;

    private readonly Dictionary<ulong, X64Stub> _bySpace = [];
    private readonly List<X64Stub> _stubs = [];
    private X64Stub? _active;
    private long _clock;

    private readonly Dictionary<uint, TaskState> _tasks = [];
    private readonly Dictionary<long, uint> _taskOfRegs = [];
    private uint _nextTask;
    private byte[]? _cleanFp;

    private ulong _faultedAt = ulong.MaxValue;
    private int _faultedFor;

    private static readonly bool s_trace = Environment.GetEnvironmentVariable("RULIDOT_X64_TRACE") == "1";
    // (diagnostics: RULIDOT_X64_PROFILE=1 counts where the guest's code was at the end of each slice, for the report)
    private static readonly bool s_profile = Environment.GetEnvironmentVariable("RULIDOT_X64_PROFILE") == "1";
    private readonly Dictionary<ulong, long> _samples = [];
    // (diagnostics: RULIDOT_X64_SLICE=4 makes a slice four nanoseconds an instruction of the budget)
    private static readonly double s_sliceFactor = Environment.GetEnvironmentVariable("RULIDOT_X64_SLICE") is { Length: > 0 } f ? double.Parse(f, CultureInfo.InvariantCulture) : 1;

    // (counters)
    public long Runs, SystemCalls, Answered, Faults, Fills, Mapped, GuestFaults, Kicks, Signals, Rechecks, StubsStarted;
    public long TicksInGuest;
    private long OpsWaitTicks, OpsRuns, OpsCount;
    private long WaitTicks, HereTicks, _lastEvent, RecheckTicks, StartTicks, RechecksPages;

    /// <summary>The state of the processor of a task of x86-64's that struct kw_regs has no room for: the FP state (XSAVE's).</summary>
    private sealed class TaskState
    {
        public long Regs;
        public byte[]? Fp;      // null: a new process's
        public X64Stub? LiveOn; // the stub whose frame has it now, where it is newer than Fp
    }

    private X64Machine(IGuestPages pages, byte* mem, ulong memSize, int memoryFd)
    {
        _pages = pages;
        _mem = mem;
        _memSize = memSize;
        _memoryFd = memoryFd;
        _spinUs = Environment.GetEnvironmentVariable("RULIDOT_X64_SPIN_US") is { Length: > 0 } spin ? int.Parse(spin, CultureInfo.InvariantCulture) : 50;
        _spinTicks = _spinUs * Stopwatch.Frequency / 1_000_000;
        _most = Environment.GetEnvironmentVariable("RULIDOT_X64_STUBS") is { Length: > 0 } most ? int.Parse(most, CultureInfo.InvariantCulture) : 16;
    }

    /// <summary>A machine for the guest's x86-64 code on this memory, or null, and why not.</summary>
    public static X64Machine? TryCreate(IGuestPages pages, byte* mem, ulong memSize, out string? why)
    {
        why = null;
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            why = "the guest's x86-64 code runs unchanged only on Linux on x64";
            return null;
        }
        int fd = MemoryFile((nint)mem, memSize, out why);
        if (fd < 0) return null;
        return new X64Machine(pages, mem, memSize, fd);
    }

    /// <summary>
    /// The descriptor of the file in memory that the kernel's memory is (RULIDOT_X64_NATIVE=1 makes it one): the
    /// mapping that has the memory, by /proc/self/maps, and the descriptor of the same file, by /proc/self/fd.
    /// </summary>
    private static int MemoryFile(nint mem, ulong size, out string? why)
    {
        why = null;
        string? name = null;
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            string[] f = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
            string[] range = f[0].Split('-');
            ulong start = ulong.Parse(range[0], NumberStyles.HexNumber), end = ulong.Parse(range[1], NumberStyles.HexNumber);
            if ((ulong)mem < start || (ulong)mem >= end) continue;
            if (f.Length < 6 || !f[5].StartsWith("/memfd:", StringComparison.Ordinal) || ulong.Parse(f[2], NumberStyles.HexNumber) != (ulong)mem - start || end - (ulong)mem < size)
            {
                why = "the kernel's memory is not a file in memory of its own here (RULIDOT_X64_NATIVE=1 makes it one)";
                return -1;
            }
            name = f[5];
            break;
        }
        if (name is null)
        {
            why = "the kernel's memory is not in /proc/self/maps";
            return -1;
        }
        foreach (string entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            string? target;
            try { target = new FileInfo(entry).LinkTarget; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if (target == name && int.TryParse(Path.GetFileName(entry), out int fd)) return fd;
        }
        why = $"no descriptor of the kernel's memory ({name})";
        return -1;
    }

    public void Dispose()
    {
        foreach (X64Stub s in _stubs) s.Dispose();
        _stubs.Clear();
        _bySpace.Clear();
        _active = null;
    }

    // ---- struct kw_regs ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Home(ulong* regs, int register) => regs[HomeBase + register];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetHome(ulong* regs, int register, ulong value) => regs[HomeBase + register] = value;

    private static ref uint Pad(ulong* regs) => ref *(uint*)((byte*)regs + PadOffset);

    /// <summary>Whether the task of these registers is one of x86-64.</summary>
    public static bool IsX64(ulong* regs) => (Pad(regs) & 1) != 0;

    /// <summary>
    /// The loader's switch (<see cref="SwitchWord"/>): the task's registers are an x86-64 process's at its start, rip
    /// x0 and rsp x1, and its state of the processor a new process's.
    /// </summary>
    public void Begin(ulong* regs, long regsAddress)
    {
        ulong rip = regs[0], rsp = regs[1];
        for (int i = 0; i < 31; i++) regs[i] = 0;
        regs[Sp] = rsp - RedZone;
        regs[Pc] = rip;
        regs[Tpidr] = 0;
        regs[SlotCall] = NoCall;
        regs[SlotStopped] = rip;
        regs[SlotFlags] = 0x202;
        uint key = NewTask(regsAddress, null);
        Pad(regs) = 1 | key << 1;
        if (s_trace) Trace($"x86-64 from {rip:x}, rsp {rsp:x}, task {key}");
    }

    // ---- tasks ----

    private uint NewTask(long regsAddress, byte[]? fp)
    {
        // (the registers of a task that is gone, at the same place: it was that one)
        if (_taskOfRegs.Remove(regsAddress, out uint old) && _tasks.Remove(old, out TaskState? gone) && gone.LiveOn is { } s && s.Task == old) s.Task = 0;
        uint key = ++_nextTask & 0x7FFF_FFFF;
        if (key == 0) key = ++_nextTask & 0x7FFF_FFFF;
        _tasks[key] = new TaskState { Regs = regsAddress, Fp = fp };
        _taskOfRegs[regsAddress] = key;
        return key;
    }

    /// <summary>The task of these registers: the one of its number, or (a fork's child, a new thread) a new one with a copy of that one's state.</summary>
    private uint TaskOf(ulong* regs, long regsAddress, out TaskState task, out bool created)
    {
        uint key = Pad(regs) >> 1;
        created = false;
        if (_tasks.TryGetValue(key, out TaskState? known) && known.Regs == regsAddress)
        {
            task = known;
            return key;
        }
        created = true;
        byte[]? fp = known is null ? null : FpOf(key, known);
        uint made = NewTask(regsAddress, fp);
        Pad(regs) = 1 | made << 1;
        task = _tasks[made];
        if (s_trace) Trace($"task {made}, from {key}");
        return made;
    }

    /// <summary>A copy of a task's FP state, where it is now.</summary>
    private byte[]? FpOf(uint key, TaskState t)
    {
        if (t.LiveOn is { } s && s.Task == key)
        {
            byte* fp = FpArea(s, out int size);
            return new ReadOnlySpan<byte>(fp, size).ToArray();
        }
        return t.Fp is null ? null : (byte[])t.Fp.Clone();
    }

    /// <summary>The FP state of the frame that the stub waits in, and its size (XSAVE's, with the software bytes).</summary>
    private static byte* FpArea(X64Stub s, out int size)
    {
        byte* uc = s.Context;
        byte* fp = s.Local(*(ulong*)(uc + UcFpstate));
        size = *(uint*)(fp + FpMagicAt) == FpMagic1 ? (int)*(uint*)(fp + FpXstateAt) : 512;
        return fp;
    }

    /// <summary>The frame of the stub has the FP state of this task.</summary>
    private void TakeFp(X64Stub s, uint key, TaskState t)
    {
        if (s.Task == key) return;
        byte* fp = FpArea(s, out int size);
        if (s.Task != 0 && _tasks.TryGetValue(s.Task, out TaskState? before))
        {
            before.Fp = new ReadOnlySpan<byte>(fp, size).ToArray();
            before.LiveOn = null;
        }
        byte[] taken = t.Fp ?? _cleanFp!;
        taken.AsSpan(0, Math.Min(size, taken.Length)).CopyTo(new Span<byte>(fp, size));
        s.Task = key;
        t.LiveOn = s;
    }

    // ---- the stubs, one for each address space of the guest's that has x86-64 code ----

    private X64Stub StubFor(ulong space)
    {
        if (_active is { } active && active.Space == space) return active;
        if (_bySpace.TryGetValue(space, out X64Stub? s))
        {
            Recheck(s);
        }
        else
        {
            if (_stubs.Count < _most)
            {
                long t0 = Stopwatch.GetTimestamp();
                s = X64Stub.Start(_memoryFd, _spinUs);
                StartTicks += Stopwatch.GetTimestamp() - t0;
                StubsStarted++;
                _stubs.Add(s);
                _cleanFp ??= new ReadOnlySpan<byte>(FpArea(s, out int size), size).ToArray();
            }
            else
            {
                // (the one that was used longest ago)
                s = _stubs[0];
                foreach (X64Stub other in _stubs) if (other.Used < s.Used) s = other;
                if (s.Task != 0 && _tasks.TryGetValue(s.Task, out TaskState? t))
                {
                    t.Fp = FpOf(s.Task, t);
                    t.LiveOn = null;
                }
                s.Task = 0;
                _bySpace.Remove(s.Space);
                s.UnmapAll();
            }
            s.Space = space;
            _bySpace[space] = s;
        }
        s.Used = ++_clock;
        _active = s;
        return s;
    }

    /// <summary>Another address space is the CPU's: what the stubs have is looked up again when theirs comes back.</summary>
    public void Leave()
    {
        _active = null;
        _faultedAt = ulong.MaxValue;
    }

    /// <summary>The mappings of the address space that is the CPU's may all have changed.</summary>
    public void FlushAll()
    {
        if (_active is { } s && s.Mapped.Count != 0) { s.UnmapAll(); AllUnmaps++; }
    }

    /// <summary>The mappings of [start, end) may have changed: one munmap of the range, whatever the stub has in it (one system call of the host's is what such an operation costs most of all).</summary>
    public void FlushRange(ulong start, ulong end)
    {
        if (_active is not { } s || s.Mapped.Count == 0 || end <= start) return;
        ulong first = start >> 12, last = (Math.Min(end, X64Stub.AddressEnd) - 1) >> 12;
        if (first > last) return;
        if (last - first >= 4096 || !s.HasRoom(4))
        {
            s.UnmapAll();
            return;
        }
        bool any = false;
        for (ulong v = first; v <= last; v++) any |= s.Mapped.Remove(v);
        if (!any) return;
        // (around the stub's own range)
        ulong from = first << 12, to = (last + 1) << 12;
        if (from < X64Stub.RangeBase + X64Stub.RangeSize && to > X64Stub.RangeBase)
        {
            if (from < X64Stub.RangeBase) s.Operation(X64Stub.OpUnmap, from, X64Stub.RangeBase - from);
            if (to > X64Stub.RangeBase + X64Stub.RangeSize) s.Operation(X64Stub.OpUnmap, X64Stub.RangeBase + X64Stub.RangeSize, to - (X64Stub.RangeBase + X64Stub.RangeSize));
        }
        else s.Operation(X64Stub.OpUnmap, from, to - from);
        FlushUnmaps++;
    }

    /// <summary>Every page that the stub has, as the guest's tables have it now: what has changed goes (or is mapped as it is now).</summary>
    private void Recheck(X64Stub s)
    {
        Rechecks++;
        long t0 = s_profile ? Stopwatch.GetTimestamp() : 0;
        try { RecheckCore(s); }
        finally { if (s_profile) RecheckTicks += Stopwatch.GetTimestamp() - t0; }
    }

    private void RecheckCore(X64Stub s)
    {
        if (s.Mapped.Count == 0) return;
        if (s.Mapped.Count > 4 * 1920)
        {
            s.UnmapAll();
            return;
        }
        List<ulong>? gone = null;
        RechecksPages += s.Mapped.Count;
        foreach ((ulong vpage, ulong entry) in s.Mapped)
        {
            byte* page = _pages.Resolve(vpage, out PageRights rights);
            ulong now = page == null ? ulong.MaxValue : (ulong)(page - _mem) | (uint)Protection(rights);
            if (now == entry) continue;
            if (s_trace && (gone?.Count ?? 0) < 6) Trace($"recheck {s.Space:x}: page {vpage:x} was {entry:x}, is {now:x}");
            (gone ??= []).Add(vpage);
        }
        if (gone is null) return;
        // (the root table of an address space that has ended may be another's now: everything is other then, and
        // goes at once, as runs of pages do; what is still the same comes back as it is used)
        gone.Sort();
        int runs = 1;
        for (int i = 1; i < gone.Count; i++) if (gone[i] != gone[i - 1] + 1) runs++;
        if (runs > 8 || gone.Count * 4 > s.Mapped.Count * 3 || !s.HasRoom(runs))
        {
            s.UnmapAll();
            AllUnmaps++;
            return;
        }
        for (int i = 0; i < gone.Count;)
        {
            int j = i + 1;
            while (j < gone.Count && gone[j] == gone[j - 1] + 1) j++;
            foreach (ulong vpage in gone.GetRange(i, j - i)) s.Mapped.Remove(vpage);
            s.Operation(X64Stub.OpUnmap, gone[i] << 12, (ulong)(j - i) << 12);
            RecheckUnmaps++;
            i = j;
        }
    }

    private static int Protection(PageRights rights)
        => ((rights & PageRights.Read) != 0 ? X64Stub.ProtRead : 0) | ((rights & PageRights.Write) != 0 ? X64Stub.ProtWrite : 0) | ((rights & PageRights.Execute) != 0 ? X64Stub.ProtExec : 0);

    // (RULIDOT_X64_AROUND: how many pages a fault maps, the aligned group that has its page: 1, 4, 16...;
    // RULIDOT_X64_CONTIGUOUS=1: of them only those next to it in the kernel's memory too, which one mapping has)
    private static readonly int AroundPages = Environment.GetEnvironmentVariable("RULIDOT_X64_AROUND") is { Length: > 0 } around ? int.Parse(around, CultureInfo.InvariantCulture) : 16;
    private static readonly bool s_contiguousOnly = Environment.GetEnvironmentVariable("RULIDOT_X64_CONTIGUOUS") == "1";
    public long MapOps, RecheckUnmaps, FlushUnmaps, AllUnmaps;

    /// <summary>
    /// The page of an access that the stub has no mapping for, if the guest's tables allow the access (whose
    /// accessed bit, and a store's dirty bit, are set as hardware sets them), with the pages around it that they
    /// allow to be read. False: the guest's fault.
    /// </summary>
    private bool Fill(X64Stub s, ulong address, int access)
    {
        ulong vpage = address >> 12;
        if (address >= X64Stub.AddressEnd || (address >= X64Stub.RangeBase && address < X64Stub.RangeBase + X64Stub.RangeSize)) return false;
        _pages.Accessing = true;
        byte* allowed = access == AccessExec ? _pages.ResolveExec(vpage) : _pages.ResolveData(vpage, access == AccessWrite);
        _pages.Accessing = false;
        if (allowed == null) return false;
        if (!s.HasRoom(AroundPages + 2) || s.Mappings > 60000) s.UnmapAll();
        Fills++;
        // The page and those around it that are not mapped yet, in runs of pages that are next to each other in the memory too
        ulong from = vpage & ~(ulong)(AroundPages - 1), runV = 0, runOffset = 0, runPages = 0;
        int runProt = 0;
        for (ulong v = from; v < from + (ulong)AroundPages; v++)
        {
            ulong offset = 0;
            int prot = -1;
            if (v == vpage || !s.Mapped.ContainsKey(v))
            {
                if (v >= X64Stub.RangeBase >> 12 && v < (X64Stub.RangeBase + X64Stub.RangeSize) >> 12) prot = -1;
                else if (_pages.Resolve(v, out PageRights rights) is var page && page != null && (v == vpage || (rights & PageRights.Read) != 0))
                {
                    offset = (ulong)(page - _mem);
                    prot = Protection(rights);
                    s.Mapped[v] = offset | (uint)prot;
                    Mapped++;
                }
            }
            if (prot >= 0 && runPages != 0 && v == runV + runPages && offset == runOffset + (runPages << 12) && prot == runProt)
            {
                runPages++;
                continue;
            }
            if (runPages != 0 && (!s_contiguousOnly || (vpage >= runV && vpage < runV + runPages))) Map(s, runV, runPages, runProt, runOffset);
            else if (runPages != 0) foreach (ulong p in Unmapped(runV, runPages)) s.Mapped.Remove(p);
            runPages = 0;
            if (prot >= 0) { runV = v; runOffset = offset; runProt = prot; runPages = 1; }
        }
        if (runPages != 0 && (!s_contiguousOnly || (vpage >= runV && vpage < runV + runPages))) Map(s, runV, runPages, runProt, runOffset);
        else if (runPages != 0) foreach (ulong p in Unmapped(runV, runPages)) s.Mapped.Remove(p);
        return true;

        static IEnumerable<ulong> Unmapped(ulong from, ulong pages) { for (ulong p = 0; p < pages; p++) yield return from + p; }
    }

    // ---- running ----

    private void Map(X64Stub s, ulong vpage, ulong pages, int prot, ulong offset)
    {
        s.Operation(X64Stub.OpMap, vpage << 12, pages << 12, prot, offset);
        s.Mappings++;
        MapOps++;
    }

    /// <summary>kw_run of a task of x86-64's: its code runs in its address space's stub until an event of the kernel's, which is the result.</summary>
    public int Run(byte* cpu, ulong* regs, long regsAddress)
    {
        Runs++;
        uint key = TaskOf(regs, regsAddress, out TaskState task, out bool newTask);
        // What the kernel did since: a system call's result, a restart, a signal's handler
        ulong pc = regs[Pc], call = regs[SlotCall];
        if (call != NoCall)
        {
            if ((call >> 32) == RaiseCall)
            {
                // (a signal of an exception's that the kernel does not raise itself, with the si_code the host gave
                // it: getpid, gettid, then rt_tgsigqueueinfo of a siginfo in the scratch place; then on)
                regs[SlotCall] = NoCall;
                uint stage = (uint)call >> 24;
                if (pc == regs[SlotStopped] && stage < 3)
                {
                    if (stage == 1)
                    {
                        regs[SlotScratch] = regs[0]; // (the tgid)
                        regs[8] = 178; // gettid
                    }
                    else
                    {
                        ulong info = Scratch(regs, 128);
                        Span<byte> si = stackalloc byte[128];
                        si.Clear();
                        MemoryMarshal.Write(si, (int)(call & 0xFF));
                        MemoryMarshal.Write(si[8..], (int)(sbyte)(call >> 8));
                        MemoryMarshal.Write(si[16..], _raisedAt);
                        if (!WriteBytes(info, si)) { ScratchMissing(regs); regs[SlotCall] = call; return HandlerFault(cpu); }
                        regs[1] = regs[0]; // (the tid)
                        regs[0] = regs[SlotScratch];
                        regs[2] = call & 0xFF;
                        regs[3] = info;
                        regs[8] = 240; // rt_tgsigqueueinfo
                    }
                    regs[SlotCall] = (ulong)RaiseCall << 32 | (call & 0xFFFF) | (ulong)(stage + 1) << 24;
                    return Event(cpu, EventSyscall);
                }
                if (pc != regs[SlotStopped] && !EnterHandler(regs)) return HandlerFault(cpu);
            }
            else if (pc == regs[SlotStopped])
            {
                long result = X64Syscalls.Exit(this, regs);
                if (s_trace) Trace($"  = {result} ({(long)regs[0]})");
                regs[SlotCall] = NoCall;
                SetHome(regs, Rax, (ulong)result);
                SetHome(regs, Rcx, pc);
                SetHome(regs, R11, regs[SlotFlags]);
            }
            else if (pc == regs[SlotStopped] - 4)
            {
                // The kernel restarts it: the syscall instruction again (two bytes, where SVC is four)
                regs[SlotCall] = NoCall;
                regs[Pc] = regs[SlotStopped] - 2;
                SetHome(regs, Rax, regs[8] == X64Syscalls.KernelRestartSyscall ? X64Syscalls.RestartSyscall : (uint)call);
                if (s_trace) Trace("  restarted");
            }
            else if (!EnterHandler(regs))
            {
                return HandlerFault(cpu);
            }
            else
            {
                regs[SlotCall] = NoCall;
            }
        }
        else if (pc != regs[SlotStopped] && !EnterHandler(regs))
        {
            return HandlerFault(cpu);
        }
        if (newTask && regs[0] == 0 && call != NoCall && X64Syscalls.HadStack(this, regs, call))
        {
            // (a child of clone on a stack of its own: the kernel's sp is that stack, which is rsp)
            regs[Sp] -= RedZone;
        }

        X64Stub s = StubFor(*(ulong*)(cpu + CpuPgd));
        if (_faultedAt != ulong.MaxValue)
        {
            // (the guest's fault that the kernel has answered: the page is there now)
            Fill(s, _faultedAt, _faultedFor);
            _faultedAt = ulong.MaxValue;
        }
        TakeFp(s, key, task);
        uint* interrupt = *(ulong*)(cpu + CpuIrqPending) is var irq and not 0 ? (uint*)(_mem + irq) : null;
        long budget = *(long*)(cpu + CpuBudget);
        long start = Stopwatch.GetTimestamp();
        long deadline = start + (long)(budget * s_sliceFactor * (Stopwatch.Frequency / 1e9));
        int kind;
        bool failedBefore = false;
        while (true)
        {
            WriteFrame(s, regs);
            long posted = s_profile ? Stopwatch.GetTimestamp() : 0;
            int ops = s.Pending;
            s.Run();
            s.Wait(deadline, interrupt, _spinTicks);
            if (s_profile)
            {
                long now = Stopwatch.GetTimestamp();
                WaitTicks += now - posted;
                _lastEvent = now;
                if (ops > 0) { OpsWaitTicks += now - posted; OpsRuns++; OpsCount += ops; }
            }
            ReadFrame(s, regs);
            int ev = s.Event;
            byte* uc = s.Context;
            ulong* gregs = (ulong*)(uc + UcGregs);
            if (ev == X64Stub.SigSys)
            {
                SystemCalls++;
                if (s_trace) TraceCall(regs);
                if (X64Syscalls.Enter(this, regs, out long result))
                {
                    regs[SlotStopped] = regs[Pc];
                    kind = Event(cpu, EventSyscall);
                    break;
                }
                if (result == ScratchFault)
                {
                    // (the syscall instruction again, once the kernel has brought the page)
                    regs[Pc] -= 2;
                    regs[SlotStopped] = regs[Pc];
                    ulong page = _scratchFault;
                    _scratchFault = ulong.MaxValue;
                    _faultedAt = page;
                    _faultedFor = AccessWrite;
                    kind = Event(cpu, EventFault, AccessWrite, page);
                    break;
                }
                Answered++;
                if (s_profile) HereTicks += Stopwatch.GetTimestamp() - _lastEvent;
                if (s_trace) Trace($"  = {result} (here)");
                SetHome(regs, Rax, (ulong)result);
                SetHome(regs, Rcx, regs[Pc]);
                SetHome(regs, R11, regs[SlotFlags]);
                continue;
            }
            if (ev == X64Stub.SigSegv && gregs[GTrapno] == 14)
            {
                Faults++;
                ulong err = gregs[GErr], address = gregs[GCr2];
                int access = (err & 16) != 0 ? AccessExec : (err & 2) != 0 ? AccessWrite : AccessRead;
                if (Fill(s, address, access)) continue;
                GuestFaults++;
                if (s_trace) Trace($"fault at {address:x} ({access}), rip {regs[Pc]:x}");
                _faultedAt = address;
                _faultedFor = access;
                regs[SlotStopped] = regs[Pc];
                kind = Event(cpu, EventFault, access, address);
                break;
            }
            if (ev == X64Stub.SigKick)
            {
                Kicks++;
                if (s_profile) _samples[regs[Pc]] = _samples.GetValueOrDefault(regs[Pc]) + 1;
                if (interrupt != null && Volatile.Read(ref *interrupt) != 0) { regs[SlotStopped] = regs[Pc]; kind = Event(cpu, EventInterrupt); break; }
                if (Stopwatch.GetTimestamp() >= deadline) { regs[SlotStopped] = regs[Pc]; kind = Event(cpu, EventBudget); break; }
                continue;
            }
            if (ev == X64Stub.EventFailed)
            {
                // (a mapping the host refused: most likely more of them than a process may have. All go, and the
                // guest's code goes on; a second time in a row, the guest's fault)
                if (s_trace) Trace($"the stub's operation {s.Failed} failed: {s.Result}");
                if (!failedBefore)
                {
                    failedBefore = true;
                    s.UnmapAll();
                    continue;
                }
                regs[SlotStopped] = regs[Pc];
                kind = Event(cpu, EventFault, AccessRead, 0xFFFF_FFFF_FFFF_F000);
                break;
            }
            failedBefore = false;
            regs[SlotStopped] = regs[Pc];
            if (s_trace) Trace($"signal {ev} (code {s.Code}) at {regs[Pc]:x}, trap {gregs[GTrapno]}, address {s.Address:x}");
            switch (ev)
            {
                case X64Stub.SigIll:
                    kind = Event(cpu, EventIllegal, 0, regs[Pc], Read(regs[Pc], out uint word) ? word : 0);
                    break;
                case X64Stub.SigTrap:
                    kind = Event(cpu, EventBreakpoint, 0, regs[Pc], 0);
                    break;
                case X64Stub.SigBus:
                    kind = Event(cpu, EventMisaligned, 0, s.Address);
                    break;
                case X64Stub.SigFpe:
                    // The kernel raises no SIGFPE of its own: the task raises it, with the host's si_code (FPE_INTDIV...)
                    kind = Raise(cpu, regs, 8, s.Code, regs[Pc]);
                    break;
                default:
                    // #GP and the like: SIGSEGV, as x86-64's kernel has it (SI_KERNEL, no address)
                    kind = Raise(cpu, regs, 11, 0x80, 0);
                    break;
            }
            break;
        }
        long ran = (long)((Stopwatch.GetTimestamp() - start) * (1e9 / Stopwatch.Frequency));
        TicksInGuest += ran;
        *(long*)(cpu + CpuIcount) += ran;
        *(long*)(cpu + CpuBudget) = Math.Max(0, budget - ran);
        if (kind == EventSyscall && s_trace && regs[SlotCall] != SigreturnCall && (regs[SlotCall] >> 32) != RaiseCall) Trace($"  -> kernel {regs[8]}({(long)regs[0]:x}, {(long)regs[1]:x}, {(long)regs[2]:x}, {(long)regs[3]:x})");
        return kind;
    }

    private const uint RaiseCall = 11;
    private ulong _raisedAt;

    /// <summary>A signal that the task raises for itself, as the processor's exception would have it: getpid first (<see cref="Run"/> goes on with it).</summary>
    private int Raise(byte* cpu, ulong* regs, int signal, int code, ulong address)
    {
        _raisedAt = address;
        regs[SlotScratch] = address == 0 ? 0UL : 1UL;
        regs[8] = 172; // getpid
        regs[SlotCall] = (ulong)RaiseCall << 32 | (uint)(signal & 0xFF) | (uint)(byte)code << 8 | 1u << 24;
        return Event(cpu, EventSyscall);
    }

    /// <summary>A page of a signal's frame is not in memory yet: the kernel is to bring it, and the frame is made again (the registers stay the handler's).</summary>
    private int HandlerFault(byte* cpu)
    {
        ulong at = _scratchFault;
        _scratchFault = ulong.MaxValue;
        return Event(cpu, EventFault, AccessWrite, at);
    }
    private const ulong SigreturnCall = 0xFFFF_FFFF_0000_0000;

    private static int Event(byte* cpu, int kind, int access = 0, ulong address = 0, ulong word = 0)
    {
        *(uint*)(cpu + CpuEvKind) = (uint)kind;
        *(uint*)(cpu + CpuEvAccess) = (uint)access;
        *(ulong*)(cpu + CpuEvAddr) = address;
        *(ulong*)(cpu + CpuEvInsn) = word;
        return kind;
    }

    private static void WriteFrame(X64Stub s, ulong* regs)
    {
        // (only what differs: the frame is in memory that the stub's processor has in its caches, and each line
        // written here is one that goes over to it and back)
        ulong* g = (ulong*)(s.Context + UcGregs);
        ReadOnlySpan<byte> of = GregOfHome;
        for (int i = 0; i < 15; i++) Put(ref g[of[i]], regs[HomeBase + i]);
        Put(ref g[GRsp], regs[Sp] + RedZone);
        Put(ref g[GRip], regs[Pc]);
        Put(ref g[GEfl], regs[SlotFlags]);
        Put(ref s.FsBase, regs[Tpidr]);
        Put(ref s.GsBase, regs[SlotGs]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(ref ulong at, ulong value)
        {
            if (at != value) at = value;
        }
    }

    private static void ReadFrame(X64Stub s, ulong* regs)
    {
        ulong* g = (ulong*)(s.Context + UcGregs);
        ReadOnlySpan<byte> of = GregOfHome;
        for (int i = 0; i < 15; i++) regs[HomeBase + i] = g[of[i]];
        regs[Sp] = g[GRsp] - RedZone;
        regs[Pc] = g[GRip];
        regs[SlotFlags] = g[GEfl];
        regs[Tpidr] = s.FsBase;
        regs[SlotGs] = s.GsBase;
    }

    // ---- what the system calls need ----

    /// <summary>arch_prctl: the FS and GS bases are the task's registers' (tpidr_el0, x28).</summary>
    public long ArchPrctl(ulong* regs, long code, ulong address)
    {
        switch (code)
        {
            case 0x1001: regs[SlotGs] = address; return 0; // ARCH_SET_GS
            case 0x1002: regs[Tpidr] = address; return 0; // ARCH_SET_FS
            case 0x1003: return Write(address, regs[Tpidr]) ? 0 : -14; // ARCH_GET_FS
            case 0x1004: return Write(address, regs[SlotGs]) ? 0 : -14; // ARCH_GET_GS
            case 0x1011: return 1; // ARCH_GET_CPUID: CPUID does not fault
            case 0x1012: return address != 0 ? 0 : -19; // ARCH_SET_CPUID: and cannot be made to
            default: return -22;
        }
    }

    /// <summary>
    /// A place for what a system call needs in the guest's memory for the kernel: below the stack's red zone, as a
    /// signal's frame would be (4 KiB at most; the same place for the same stack pointer, on the way back too).
    /// </summary>
    public ulong Scratch(ulong* regs, ulong bytes) => (regs[Sp] - 4096) & ~63UL;

    /// <summary>A sentinel result: the scratch place is not in memory yet (the stack has not grown there).</summary>
    public const long ScratchFault = long.MinValue;
    private ulong _scratchFault = ulong.MaxValue;

    /// <summary>
    /// What a system call answers when it found no page for its scratch place: the kernel is to bring the page (a
    /// fault, for a write), and the syscall instruction runs again (<see cref="Run"/>).
    /// </summary>
    public long ScratchMissing(ulong* regs)
    {
        ulong at = Scratch(regs, 0);
        return ScratchMissingAt(DataPage(at >> 12, write: true) == null ? at & ~4095UL : (at + 4095) & ~4095UL);
    }

    private long ScratchMissingAt(ulong page)
    {
        _scratchFault = page;
        return ScratchFault;
    }

    private byte* DataPage(ulong vpage, bool write)
    {
        if (vpage >= X64Stub.AddressEnd >> 12) return null;
        _pages.Accessing = true;
        byte* p = _pages.ResolveData(vpage, write);
        _pages.Accessing = false;
        return p;
    }

    public bool ReadBytes(ulong address, Span<byte> into)
    {
        while (!into.IsEmpty)
        {
            byte* page = DataPage(address >> 12, write: false);
            if (page == null) return false;
            int at = (int)(address & 4095), n = Math.Min(into.Length, 4096 - at);
            new ReadOnlySpan<byte>(page + at, n).CopyTo(into);
            into = into[n..];
            address += (ulong)n;
        }
        return true;
    }

    public bool WriteBytes(ulong address, ReadOnlySpan<byte> from)
    {
        while (!from.IsEmpty)
        {
            byte* page = DataPage(address >> 12, write: true);
            if (page == null) return false;
            int at = (int)(address & 4095), n = Math.Min(from.Length, 4096 - at);
            from[..n].CopyTo(new Span<byte>(page + at, n));
            from = from[n..];
            address += (ulong)n;
        }
        return true;
    }

    public bool Read<T>(ulong address, out T value) where T : unmanaged
    {
        T v = default;
        bool ok = ReadBytes(address, new Span<byte>(&v, sizeof(T)));
        value = v;
        return ok;
    }

    public bool Write<T>(ulong address, T value) where T : unmanaged => WriteBytes(address, new ReadOnlySpan<byte>(&value, sizeof(T)));

    private readonly HashSet<long> _unknown = [];

    public void Unknown(long nr)
    {
        if (_unknown.Add(nr) && (s_trace || Environment.GetEnvironmentVariable("RULIDOT_X64_UNKNOWN") == "1"))
            Console.Error.WriteLine($"[x64] no system call {X64Syscalls.NameOf(nr)} ({nr}) yet");
    }

    // ---- signals ----

    // The kernel's arm64 frame (arch/wasm/kernel/signal.c): siginfo, then the ucontext, whose sigcontext has
    // fault_address, x0..x30, sp, pc, pstate and in __reserved an FPSIMD record and a terminator; 4,688 bytes, and a
    // frame record of 16 above it
    private const int A64Uc = 128, A64UcStack = A64Uc + 16, A64UcSigmask = A64Uc + 40, A64Fault = A64Uc + 176, A64Regs = A64Uc + 184,
        A64Sp = A64Uc + 432, A64Pc = A64Uc + 440, A64Pstate = A64Uc + 448, A64Reserved = A64Uc + 464, A64FrameSize = 4688, A64Above = 16;
    private const uint FpsimdMagic = 0x46508001;
    private const int FpsimdSize = 528;
    // The x86-64 frame: pretcode, the ucontext, the siginfo; the FP state above it (64-byte aligned). The reserved
    // words of its sigcontext keep a mark and the GS base, which an x86-64 frame has no place for.
    private const int XFrameUc = 8, XFrameInfo = 8 + UcSize, XFrameSize = XFrameInfo + 128;
    private const ulong FrameMark = 0x5844_4C52_3436_5838; // "8X64RLDX"

    /// <summary>
    /// The kernel has delivered a signal: the registers are its handler's, arm64's (x0 the signal, x30 the
    /// restorer, sp the frame, pc the handler), and the arm64 frame has the task's registers as they were (whose
    /// system call, if it was in one, is made what it came to: a result, or a restart). An x86-64 frame of those and
    /// of the task's FP state takes the arm64 frame's place, where x86-64's kernel would have put it (no more of a
    /// signal stack is taken than there), and the handler is entered as x86-64's is. The task's x86-64 sigreturn makes
    /// an arm64 frame again for the kernel's (<see cref="SignalReturn"/>).
    /// </summary>
    /// <returns>False: a page of the frame is not in memory yet (<see cref="_scratchFault"/>): the kernel's to bring, then this again.</returns>
    private bool EnterHandler(ulong* regs)
    {
        ulong frame = regs[Sp];
        Span<ulong> saved = stackalloc ulong[36];
        Span<byte> info = stackalloc byte[128];
        Span<byte> stack = stackalloc byte[24];
        if (!ReadBytes(frame + A64Regs, MemoryMarshal.AsBytes(saved[..31])) || !Read(frame + A64Sp, out saved[Sp]) || !Read(frame + A64Pc, out saved[Pc])
            || !ReadBytes(frame, info) || !ReadBytes(frame + A64UcStack, stack) || !Read(frame + A64UcSigmask, out ulong mask) || !Read(frame + A64Fault, out ulong faultAddress))
        {
            if (s_trace) Trace($"no arm64 frame at {frame:x} for the handler at {regs[Pc]:x}");
            _scratchFault = frame & ~4095UL;
            return false;
        }
        Signals++;
        // The task as it was: a system call it was in made what it came to (as on the way out of the kernel)
        fixed (ulong* was = saved)
        {
            ulong wasCall = was[SlotCall];
            if (wasCall != NoCall && (wasCall >> 32) != RaiseCall && wasCall != SigreturnCall)
            {
                if (was[Pc] == was[SlotStopped])
                {
                    long result = X64Syscalls.Exit(this, was);
                    SetHome(was, Rax, (ulong)result);
                    SetHome(was, Rcx, was[Pc]);
                    SetHome(was, R11, was[SlotFlags]);
                }
                else if (was[Pc] == was[SlotStopped] - 4)
                {
                    was[Pc] = was[SlotStopped] - 2;
                    SetHome(was, Rax, was[8] == X64Syscalls.KernelRestartSyscall ? X64Syscalls.RestartSyscall : (uint)wasCall);
                }
            }
        }

        // Where the arm64 frame and its frame record were, from the top: the FP state (64-byte aligned), then the
        // frame (with rsp + 8 16-byte aligned, as after a call)
        uint key = Pad(regs) >> 1;
        _tasks.TryGetValue(key, out TaskState? task);
        byte[] fp = (task is null ? null : FpOf(key, task)) ?? _cleanFp ?? new byte[512];
        int fpSize = fp.Length;
        int extended = fpSize >= 512 && BitConverter.ToUInt32(fp, FpMagicAt) == FpMagic1 ? (int)BitConverter.ToUInt32(fp, FpExtendedAt) : fpSize;
        ulong top = frame + A64FrameSize + A64Above;
        ulong fpAt = (top - (ulong)extended) & ~63UL;
        ulong xframe = ((fpAt - XFrameSize) & ~15UL) - 8;
        for (ulong p = xframe & ~4095UL; p < top; p += 4096)
        {
            if (DataPage(p >> 12, write: true) == null)
            {
                _scratchFault = p;
                return false;
            }
        }

        Span<byte> uc = stackalloc byte[UcSize];
        uc.Clear();
        Span<ulong> gregs = MemoryMarshal.Cast<byte, ulong>(uc[UcGregs..(UcGregs + 23 * 8)]);
        ReadOnlySpan<byte> of = GregOfHome;
        for (int i = 0; i < 15; i++) gregs[of[i]] = saved[HomeBase + i];
        gregs[GRsp] = saved[Sp] + RedZone;
        gregs[GRip] = saved[Pc];
        gregs[GEfl] = saved[SlotFlags];
        gregs[GCsgsfs] = 0x2B_0000_0000_0033; // (cs 0x33, ss 0x2b: what Linux has for user code)
        int signal = (int)regs[0];
        if (signal is 11 or 7) { gregs[GTrapno] = 14; gregs[GErr] = 4; gregs[GCr2] = faultAddress; }
        MemoryMarshal.Write(uc[UcFlags..], 0x7UL); // UC_FP_XSTATE | UC_SIGCONTEXT_SS | UC_STRICT_RESTORE_SS
        stack.CopyTo(uc[UcStack..]);
        MemoryMarshal.Write(uc[UcFpstate..], fpAt);
        MemoryMarshal.Write(uc[UcReserved..], saved[SlotGs]);
        MemoryMarshal.Write(uc[(UcReserved + 8)..], FrameMark);
        MemoryMarshal.Write(uc[UcSigmask..], mask);

        ulong restorer = regs[30], handler = regs[Pc];
        WriteBytes(fpAt, fp.AsSpan(0, Math.Min(fpSize, extended)));
        if (extended > fpSize) Write(fpAt + (ulong)fpSize, FpMagic2);
        Write(xframe, restorer); // pretcode: sa_restorer
        WriteBytes(xframe + XFrameUc, uc);
        WriteBytes(xframe + XFrameInfo, info);

        // The handler: rdi the signal, rsi the siginfo, rdx the ucontext, a new FP state, DF and TF clear
        for (int i = 0; i < 15; i++) regs[HomeBase + i] = 0;
        SetHome(regs, Rdi, (ulong)signal);
        SetHome(regs, Rsi, xframe + XFrameInfo);
        SetHome(regs, Rdx, xframe + XFrameUc);
        regs[Sp] = xframe - RedZone;
        regs[SlotFlags] = saved[SlotFlags] & ~0x10500UL;
        regs[SlotGs] = saved[SlotGs];
        regs[SlotCall] = NoCall;
        regs[SlotStopped] = handler;
        if (task is not null)
        {
            task.Fp = null; // (a new process's)
            if (task.LiveOn is { } s && s.Task == key) s.Task = 0;
            task.LiveOn = null;
        }
        if (s_trace) Trace($"signal {signal}: handler {handler:x}, frame {xframe:x} (arm64's was {frame:x}), from {saved[Pc]:x}");
        return true;
    }

    /// <summary>
    /// x86-64's rt_sigreturn: the registers of the frame (the handler's changes too) and its FP state are the task's
    /// again. An arm64 frame of them is made below the stack for the kernel's rt_sigreturn, which takes the signal
    /// mask and the alternate stack from it. True: the kernel's call (x8, sp) is set; false and
    /// <see cref="ScratchFault"/>: a page for the frame is not in memory yet.
    /// </summary>
    public bool SignalReturn(ulong* regs, out long result)
    {
        result = 0;
        ulong ucAt = regs[Sp] + RedZone; // (the handler's ret took pretcode)
        Span<byte> uc = stackalloc byte[UcSize];
        if (!ReadBytes(ucAt, uc) || MemoryMarshal.Read<ulong>(uc[(UcReserved + 8)..]) != FrameMark)
        {
            if (s_trace) Trace($"rt_sigreturn: no frame at {ucAt:x}");
            result = -14;
            return false;
        }
        ulong fpAt = MemoryMarshal.Read<ulong>(uc[UcFpstate..]);
        ReadOnlySpan<ulong> gregs = MemoryMarshal.Cast<byte, ulong>(uc[UcGregs..(UcGregs + 23 * 8)]);

        // The arm64 frame, below what is left of the stack
        ulong frame = (ucAt - 8 - RedZone - A64Above - A64FrameSize) & ~15UL;
        for (ulong p = frame & ~4095UL; p < frame + A64FrameSize; p += 4096)
        {
            if (DataPage(p >> 12, write: true) == null)
            {
                result = ScratchMissingAt(p);
                return false;
            }
        }
        Span<byte> a64 = stackalloc byte[A64Reserved + FpsimdSize + 8];
        a64.Clear();
        Span<ulong> x = MemoryMarshal.Cast<byte, ulong>(a64[A64Regs..(A64Regs + 31 * 8)]);
        ReadOnlySpan<byte> of = GregOfHome;
        for (int i = 0; i < 15; i++) x[HomeBase + i] = gregs[of[i]];
        // (the flags that user code may change)
        x[SlotFlags] = (regs[SlotFlags] & ~0x40DD5UL) | (gregs[GEfl] & 0x40DD5UL) | 0x202;
        x[SlotCall] = NoCall;
        x[SlotStopped] = gregs[GRip];
        x[SlotGs] = MemoryMarshal.Read<ulong>(uc[UcReserved..]);
        MemoryMarshal.Write(a64[A64Sp..], gregs[GRsp] - RedZone);
        MemoryMarshal.Write(a64[A64Pc..], gregs[GRip]);
        uc.Slice(UcStack, 24).CopyTo(a64[A64UcStack..]);
        MemoryMarshal.Write(a64[A64UcSigmask..], MemoryMarshal.Read<ulong>(uc[UcSigmask..]));
        MemoryMarshal.Write(a64[A64Reserved..], FpsimdMagic);
        MemoryMarshal.Write(a64[(A64Reserved + 4)..], (uint)FpsimdSize);
        WriteBytes(frame, a64);

        // The FP state of the frame is the task's again
        uint key = Pad(regs) >> 1;
        if (fpAt != 0 && _tasks.TryGetValue(key, out TaskState? task) && Read(fpAt + FpMagicAt, out uint magic))
        {
            int size = magic == FpMagic1 && Read(fpAt + FpXstateAt, out uint xsize) ? (int)xsize : 512;
            byte[] clean = _cleanFp ?? new byte[512];
            byte[] fp = (byte[])clean.Clone();
            if (size <= clean.Length && ReadBytes(fpAt, fp.AsSpan(0, size)))
            {
                // (the software bytes as this host's frames have them)
                if (clean.Length >= 512) clean.AsSpan(FpMagicAt, 48).CopyTo(fp.AsSpan(FpMagicAt));
                task.Fp = fp;
                if (task.LiveOn is { } s && s.Task == key) s.Task = 0;
                task.LiveOn = null;
            }
        }
        regs[Sp] = frame;
        regs[8] = 139; // rt_sigreturn
        regs[SlotCall] = SigreturnCall;
        if (s_trace) Trace($"rt_sigreturn to {gregs[GRip]:x}, rsp {gregs[GRsp]:x}");
        return true;
    }

    // ---- diagnostics ----

    private static void Trace(string line) => Console.Error.WriteLine($"[x64] {line}");

    private static void TraceCall(ulong* regs)
    {
        long nr = (long)Home(regs, Rax);
        Trace($"{X64Syscalls.NameOf(nr)}({(long)Home(regs, Rdi):x}, {(long)Home(regs, Rsi):x}, {(long)Home(regs, Rdx):x}, {(long)Home(regs, R10):x}) at {regs[Pc]:x}");
    }

    public string Report()
        => (s_profile ? $"[host] cpu: x86-64: {WaitTicks * 1e9 / Stopwatch.Frequency / Math.Max(1, SystemCalls + Faults + Kicks):F0} ns from a command to the event, {HereTicks * 1e9 / Stopwatch.Frequency / Math.Max(1, Answered):F0} ns to answer a call here; {RecheckTicks * 1e3 / Stopwatch.Frequency:F0} ms looking address spaces up again ({RechecksPages:N0} pages), {StartTicks * 1e3 / Stopwatch.Frequency:F0} ms starting processes; {OpsRuns:N0} runs with {OpsCount:N0} operations of the stub's first, {OpsWaitTicks * 1e3 / Stopwatch.Frequency:F0} ms to their next event, {_stubs.Sum(x => (double)x.OperationTicks) / 2.3e6:F0} ms of them in the stubs' operations (at 2.3 GHz); unmaps: {RecheckUnmaps:N0} by looking up again, {FlushUnmaps:N0} by flushes of ranges, {AllUnmaps:N0} flushes of all\n" : "") + (s_profile ? string.Join("", _samples.OrderByDescending(p => p.Value).Take(30).Select(p => $"[host] cpu: x86-64 at {p.Key:x}: {p.Value} slices\n")) : "") + $"[host] cpu: x86-64 code unchanged in {StubsStarted} processes: {TicksInGuest / 1e6:N0} ms in {Runs:N0} runs; {SystemCalls:N0} system calls ({Answered:N0} answered here), "
            + $"{Faults:N0} page faults ({Fills:N0} filled, {Mapped:N0} pages mapped by {MapOps:N0} mappings; {GuestFaults:N0} the guest's), {Signals:N0} signals, {Kicks:N0} kicks, {Rechecks:N0} address spaces looked up again";
}
