// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fc = Rulidot.GuestCpu.Translator.Fc;

namespace Rulidot.GuestCpu;

/// <summary>What the engine makes a block of guest code into.</summary>
public enum CpuBackend
{
    /// <summary>x64 machine code, written by the engine itself (Translator.cs).</summary>
    Native,
    /// <summary>CIL in a dynamic method, which the runtime's JIT compiles (IlTranslator.cs).</summary>
    Il,
    /// <summary>
    /// No blocks: the engine's interpreter runs everything (CpuEngine.Interpreter.cs), for a process that can have
    /// neither machine code of the engine's nor dynamic methods. With <see cref="CpuEngineOptions.Complete"/>.
    /// </summary>
    None,
}

// The engine with blocks made as CIL (CpuEngineOptions.Backend): the same pages, slots, TLBs and jump cache; a
// block's method is called by the run loop and goes on into other blocks by tail calls through cells (16 bytes of
// unmanaged memory each: the code to go on at, and for a jump into another page the id of the page it was linked
// for), which the run loop fills as the machine code's jumps are patched.
public sealed unsafe partial class CpuEngine
{
    private IlTranslator? _il;

    /// <summary>
    /// The pairs of SHA256H and SHA256H2 made as one (IlTranslator.Sha256Pair; for the tests): in blocks made as CIL,
    /// and in x64 code for a host without the SHA extension.
    /// </summary>
    internal long Sha256Pairs => _il?.Sha256Pairs ?? _classes?.Sha256Pairs ?? 0;

    /// <summary>A jump of a block made as CIL: where it leads and its cell.</summary>
    internal readonly record struct IlSite(ulong Target, nint Cell, bool Across);

    private readonly List<IlSite> _ilSites = [];
    private readonly List<nint> _cellChunks = [];
    private int _cellChunk, _cellsUsed;
    private const int CellsPerChunk = 4096, CellBytes = 16;
    // Blocks unlinked: nothing refers to their code any more, but their methods are kept until the cache is emptied
    // (and counted in what the engine holds, IlHeld, till then)
    private readonly List<object> _graveyard = [];
    // What the engine's methods cost the host, about (IlTranslator.LastCost), the graveyard's too; and whether
    // another engine has asked it to empty its cache, the methods of all of them being as much as they may be
    private long _ilHeld;
    private volatile bool _ilFlushAsked;
    private ulong _lastMissPc = ulong.MaxValue, _lastMissAddress;
    // (diagnostics: RULIDOT_CPU_TIMES=1 times the blocks' code apart from the engine's own work between them)
    private static readonly bool s_times = Environment.GetEnvironmentVariable("RULIDOT_CPU_TIMES") == "1";
    internal long BlockTicks;

    /// <summary>Diagnostics: the ways out of blocks made as CIL, by reason.</summary>
    internal readonly long[] ExitsByReason = new long[16];

    // ---- code made when it is hot, compiled in the background (CpuEngineOptions.IlHot) ----

    private readonly ConcurrentQueue<(Block Block, nint Entry, int Generation)> _ilMade = new();
    // How many it holds, about: the run loop asks at every block it looks up, and the queue's own answer is a call
    private int _ilMadeCount;
    private int _ilGeneration;
    private long _ilStretches, _ilInstalled, _ilPendingHits;
    private readonly Block _notMade = new(); // (what LookupOrMake gives for code that is not made yet)
    // (diagnostics: RULIDOT_CPU_IL_STRETCH=n has the interpreter run at least n instructions of code not made yet)
    private static readonly int s_stretch = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_IL_STRETCH"), out int n) ? n : 0;

    /// <summary>
    /// In a page's counts (PageCode.Heat): a block of the page starts here. A count is four bits, a byte or two
    /// bytes (<see cref="_heatBits"/>), of which this is all of them. A count that has reached as much as makes a
    /// block is taken as this is, where there is no block yet (the interpreter goes back to the run loop, which
    /// makes it): so four bits count to 15, for a block that is made at the 16th arrival, and a byte to 255.
    /// </summary>
    private const int BlockThere = 0xFFFF;
    private int _hotLess1; // (a count of BlockThere is past it too)
    // The bits of a count: four where a block is made at the 16th arrival or before (machine code, at the
    // 8th: half a KiB a page of code, which was 2 KiB, 47 MiB of the heap of a compiler run), eight up to the
    // 256th (blocks made as CIL), else sixteen (code that is never to be hot, in tests).
    private int _heatBits = 8;

    /// <summary>A count of a page's counts.</summary>
    private int HeatAt(byte[] heat, int i) => _heatBits switch
    {
        4 => heat[i >> 1] >> ((i & 1) << 2) & 15,
        8 => heat[i],
        _ => Unsafe.As<byte, ushort>(ref heat[2 * i]),
    };

    private void SetHeat(byte[] heat, int i, int count)
    {
        if (_heatBits == 4)
        {
            int shift = (i & 1) << 2;
            heat[i >> 1] = (byte)(heat[i >> 1] & ~(15 << shift) | (count & 15) << shift);
        }
        else if (_heatBits == 8) heat[i] = (byte)count;
        else Unsafe.As<byte, ushort>(ref heat[2 * i]) = (ushort)count;
    }

    /// <summary>
    /// Code at pc that no block has been made for: counted, and made once it has been reached so often (to be
    /// compiled in the background); until then a stretch for the interpreter, to the first jump.
    /// </summary>
    private Block Heat(ulong pc, PageCode page)
    {
        byte[] counts = page.Heat ??= NewHeat(page);
        int i = (int)(pc >> 2) & 0x3FF, heat = HeatAt(counts, i);
        return heat >= _hotLess1 ? Make(pc, page, Form.Grouped) : Counted(pc, page, counts, i, heat);
    }

    /// <summary>Code at pc that is not hot yet, counted once more: a stretch for the interpreter.</summary>
    private Block Counted(ulong pc, PageCode page, byte[] counts, int at, int heat)
    {
        SetHeat(counts, at, heat + 1);
        _ilStretches++;
        _notMade.Pc = pc;
        _notMade.Page = page;
        _notMade.InterpCount = 0; // (found when it is asked for: CountOf; so is its first word, FirstWordOf: read here, it was a
                                  // line of guest code brought into the cache at every start of the interpreter, which mostly has the op)
        return _notMade;
    }

    private byte[] NewHeat(PageCode page)
    {
        byte[] heat = new byte[0x400 * _heatBits / 8];
        foreach (Block b in page.Blocks)
            if (b.Form == Form.Grouped) SetHeat(heat, (int)(b.Pc >> 2) & 0x3FF, BlockThere);
        return heat;
    }

    /// <summary>How many instructions from pc are a stretch for the interpreter: to the first jump, as a block's are.</summary>
    private int StretchAt(byte* source, ulong pc)
    {
        int n = 0;
        for (ulong p = pc, end = (pc | 0xFFF) + 1; p < end && n < Opt.MaxBlock; p += 4)
        {
            n++;
            if ((_classes!.ClassOf(*(uint*)(source + (p & 0xFFF))) & (Fc.Jump | Fc.End)) != 0) break;
        }
        return Math.Max(n, s_stretch);
    }

    /// <summary>How many instructions from a block's pc are the interpreter's, of a block without code.</summary>
    private int CountOf(Block b) => b.InterpCount != 0 ? b.InterpCount : b.InterpCount = StretchAt(b.Page.Source, b.Pc);

    /// <summary>A block's first instruction, as it was when the block was made: the first of its words in the arena.</summary>
    private uint FirstWordOf(Block b) => b == _notMade ? *(uint*)(b.Page.Source + (b.Pc & 0xFFF)) : Arena(b.SourceAt, 1)[0];

    /// <summary>
    /// Whether a block of the page at pc is worth a place in another's region: always where blocks are made the first
    /// time; else where it is made already, or its code has been reached a quarter as often as makes a block.
    /// </summary>
    internal bool Warm(PageCode page, ulong pc)
    {
        if (Opt.IlHot <= 0) return true;
        return page.HasBlock(Key(pc)) || page.Heat is { } heat && HeatAt(heat, (int)(pc >> 2) & 0x3FF) >= Opt.IlHot / 4;
    }

    // ---- the second tier: regions of what is entered most ----
    //
    // A block made when it is hot is a method of its own, without a region, which counts its entries: a region is
    // the code of its blocks again (and a block of straight-line code is in the region of every block that leads
    // to it), which the JIT costs three times as much for code that is warm only (in a session of Node.js 329 MB
    // of CIL for 105, the JIT's 117 s for 48, and the session 62 s for 40). Entered so often (IlTranslator.Promotes:
    // RULIDOT_CPU_IL_PROMOTE) its method leaves to ask for its region, which the JIT compiles in the background
    // and which then takes the place of its code: the cells and the jump cache that lead to it lead there.

    private long _ilPromoted;
    private static long IlCompilerWaitTicks => IlCompiler.WaitTicks;

    /// <summary>A counter of a method's entries, from the cells' chunks (gone with them when all code goes).</summary>
    private nint NewCounter()
    {
        if (_cellChunk == _cellChunks.Count) _cellChunks.Add((nint)NativeMemory.AllocZeroed(CellsPerChunk * CellBytes));
        nint cell = _cellChunks[_cellChunk] + _cellsUsed * CellBytes;
        if (++_cellsUsed == CellsPerChunk) { _cellChunk++; _cellsUsed = 0; }
        *(int*)cell = IlTranslator.PromoteAfter;
        return cell;
    }

    /// <summary>The block's region made in the background, to take the place of its code (once).</summary>
    private void Promote(Block b)
    {
        if (b.Promoted || b.Gone || _il is null) return;
        b.Promoted = true;
        if (_il.Translate(b.Pc, b.Page, b.Form, compile: false, promote: true) is not { } region) return;
        region.Replaces = b;
        region.Page = b.Page;
        region.Pc = b.Pc;
        region.Form = b.Form;
        _ilPromoted++;
        IlHolds(_il.LastCost);
        CompileLater(region);
    }

    /// <summary>A region compiled: its code takes the place of the block's, where the page still has the words it was made of.</summary>
    private void Install(Block b, Block region, nint entry)
    {
        if (b.Gone || entry == 0 || b.Entry == 0 || !Same(region, b.Page.Source)) return;
        // (and in the other pages of a region across pages)
        if (region.Others is { } others)
            foreach (var (page, at, count) in others)
            {
                ReadOnlySpan<uint> deps = Arena(at, 2 * count);
                for (int d = 0; d < deps.Length; d += 2)
                    if (*(uint*)(page.Source + deps[d]) != deps[d + 1]) return;
            }
        nint old = b.Entry;
        b.Entry = entry;
        if (b.Incoming is { } cells)
            foreach (nint cell in cells)
                if (*(nint*)cell == old) *(nint*)cell = entry;
        if (region.SelfCells is { } own)
        {
            foreach (nint cell in own) *(nint*)cell = entry;
            (b.Incoming ??= []).AddRange(own);
        }
        byte* jc = _state + SJc + (long)((b.Pc >> 2) & (JcSize - 1)) * JcEntry;
        if (*(nint*)(jc + 8) == old) *(nint*)(jc + 8) = entry;
        // (what the region rests on; the old code stays while a frame of it may wait on a call)
        b.DepsAt = region.DepsAt;
        b.DepsCount = region.DepsCount;
        if (b.Method is not null) _graveyard.Add(b.Method);
        b.Method = region.Method;
        // A region across pages: in each other page a block that stands for it, without code but with the words it
        // read there, which goes when the page is found changed, and the region with it (the page is protected
        // from stores by the engine as any page of code is)
        if (region.Others is { } shadowed)
            foreach (var (page, at, count) in shadowed)
            {
                var shadow = new Block { Page = page, Pc = page.Vpage << 12, Form = b.Form, DepsAt = at, DepsCount = count, Owner = b };
                (page.Shadows ??= []).Add(shadow);
                (b.Shadows ??= []).Add(shadow);
                if (AddCodeSource(page)) Protect(page.Source);
            }
    }

    /// <summary>A pending block's method to the JIT, on a thread of its own (<see cref="IlCompiler"/>).</summary>
    private void CompileLater(Block b)
    {
        var dm = (DynamicMethod)b.Method!;
        int generation = _ilGeneration;
        IlTranslator il = _il!;
        IlCompiler.Queue(b, () =>
        {
            // (a block gone meanwhile, or all code: nothing to compile)
            if (generation != _ilGeneration || (b.Replaces ?? b).Gone) return;
            nint entry;
            try { entry = il.Compile(dm); }
            catch (Exception) { entry = 0; } // (the interpreter's, then, as code without a translation)
            _ilMade.Enqueue((b, entry, generation));
            Interlocked.Increment(ref _ilMadeCount);
        });
    }

    /// <summary>The blocks the JIT has compiled meanwhile: their code is entered from now on.</summary>
    private void TakeMade()
    {
        while (_ilMade.TryDequeue(out var made))
        {
            Interlocked.Decrement(ref _ilMadeCount);
            Block b = made.Block;
            if (made.Generation != _ilGeneration) continue;
            if (b.Replaces is { } replaced) { Install(replaced, b, made.Entry); continue; }
            if (b.Gone) continue;
            b.Pending = false;
            if (made.Entry == 0) continue;
            b.Entry = made.Entry;
            if (b.SelfCells is { } cells)
            {
                foreach (nint cell in cells) *(nint*)cell = b.Entry;
                (b.Incoming ??= []).AddRange(cells);
                b.SelfCells = null;
            }
            _ilInstalled++;
        }
    }

    /// <summary>The way out for a block without code: the interpreter's for so many instructions.</summary>
    private CpuExit NotMade(Block b)
    {
        ExitCount = CountOf(b);
        ExitWord = FirstWordOf(b);
        if (b.Pending) { b.PendingHits++; _ilPendingHits++; return CpuExit.Interpret; }
        return b == _notMade ? CpuExit.Interpret : CpuExit.Unsupported;
    }

    /// <summary>
    /// The JIT's threads for blocks compiled in the background, for every engine of the process: all the cores but
    /// one, one to four (<c>RULIDOT_CPU_IL_THREADS</c>: another number). A JIT's compile is a millisecond of one core.
    /// </summary>
    private static class IlCompiler
    {
        // The compiles asked for, in order; a thread takes the one whose block has been reached most while it waited
        // (each time a way out to the interpreter), the first asked for of those (IL_JIT_ORDER=fifo: the first)
        private static readonly bool s_fifo = Environment.GetEnvironmentVariable("IL_JIT_ORDER") == "fifo";
        private static readonly List<(Block Block, Action Compile, long Queued)> s_jobs = Start();

        private static List<(Block, Action, long)> Start()
        {
            // (three on this study's host of four cores: Node.js's session took 39 s for 43 with two, 1 for 2 for the
            // shell's workloads' first round)
            int threads = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_IL_THREADS"), out int n) && n > 0 ? n : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
            for (int i = 0; i < threads; i++)
                new Thread(Work) { IsBackground = true, Name = "CIL blocks" }.Start();
            return [];
        }

        private static void Work()
        {
            while (true)
            {
                (Block Block, Action Compile, long Queued) job;
                lock (s_jobs)
                {
                    while (s_jobs.Count == 0) System.Threading.Monitor.Wait(s_jobs);
                    int best = 0;
                    if (!s_fifo)
                        for (int i = 1, most = Priority(s_jobs[0].Block); i < s_jobs.Count; i++)
                            if (Priority(s_jobs[i].Block) is var p && p > most) { best = i; most = p; }
                    job = s_jobs[best];
                    s_jobs.RemoveAt(best);
                }
                Interlocked.Add(ref WaitTicks, Stopwatch.GetTimestamp() - job.Queued);
                job.Compile();
            }
        }

        /// <summary>
        /// How much a compile is wanted: a block's ways out to the interpreter while it waited; a region (whose block
        /// has code) as much as a block reached as often as makes one.
        /// </summary>
        private static int Priority(Block b) => b.Replaces is not null ? RegionPriority : b.PendingHits;
        private const int RegionPriority = 128;

        public static void Queue(Block b, Action compile)
        {
            lock (s_jobs)
            {
                s_jobs.Add((b, compile, Stopwatch.GetTimestamp()));
                System.Threading.Monitor.Pulse(s_jobs);
            }
        }

        /// <summary>Diagnostics: how long the compiles waited for a thread of the JIT, together.</summary>
        public static long WaitTicks;
    }

    /// <summary>A new jump site of the block being made: its index (for the run loop) and its cell, empty.</summary>
    internal (int Site, nint Cell) NewIlSite(ulong target, bool across)
    {
        if (_cellChunk == _cellChunks.Count) _cellChunks.Add((nint)NativeMemory.AllocZeroed(CellsPerChunk * CellBytes));
        nint cell = _cellChunks[_cellChunk] + _cellsUsed * CellBytes;
        if (++_cellsUsed == CellsPerChunk) { _cellChunk++; _cellsUsed = 0; }
        _ilSites.Add(new IlSite(target, cell, across));
        return (_ilSites.Count - 1, cell);
    }

    /// <summary>The block with code at pc of the page being translated, if there is one (for a jump within the page).</summary>
    internal Block? BlockInPage(PageCode page, ulong pc)
        => page.TryGetBlock(Key(pc), out Block? b) && b.Entry != 0 ? b : null;

    /// <summary>The block with code at pc of another page and its page's id, if that page's slot is filled now.</summary>
    internal Block? BlockAcross(ulong pc, out uint pageId)
    {
        pageId = 0;
        ulong vpage = pc >> 12;
        int index = (int)(vpage & (SlotCount - 1));
        PageCode? page = PageOfId(Slot(index));
        if (page is null || page.Vpage != vpage || (pc & 3) != 0) return null;
        if (!page.TryGetBlock(Key(pc), out Block? b) || b.Entry == 0) return null;
        pageId = page.Id;
        return b;
    }

    // ---- what the methods of every engine of the process may cost the host ----
    //
    // A method is the CIL's bytes and its generator's while it waits for the JIT, the runtime's for the method and
    // the JIT's code: some KiB each, which the managed heap and the runtime's own memory hold until the method is
    // collected. A stress test's 16 minutes held 420,000 of them (and their blocks) for 3.9 GB of the managed heap
    // and as much again of the runtime's, against a limit of 2^18 blocks for each CPU: what is limited now is bytes,
    // for all the CPUs together, what they unlinked included, and what they let go of until the collector has had it.

    /// <summary>
    /// How much the methods of every engine may cost the host together, about: an eighth of the memory the
    /// runtime may use, 256 MiB to 4 GiB (<c>RULIDOT_CPU_IL_CACHE_MB</c>: so many MiB).
    /// </summary>
    internal static long IlCacheBytes { get; set; } = DefaultIlCacheBytes();

    private static long DefaultIlCacheBytes()
    {
        if (long.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_IL_CACHE_MB"), out long mb) && mb > 0) return mb << 20;
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Math.Clamp(total / 8, 256L << 20, 4L << 30);
    }

    // What the engines have let go of that the collector has not had yet; the engines with blocks made as CIL (not
    // kept alive by this: one that is collected without being disposed of goes from the list, its methods with it)
    private static long s_ilReleasing;
    // What the engines hold, all of them, as they count it: read where a block is looked for (every stretch of the
    // interpreter's, millions a second), so without a lock; made right by IlEngines where it says the limit is reached
    // (an engine collected without being disposed of leaves its count here till then)
    private static long s_ilHeldAll;
    private static readonly List<WeakReference<CpuEngine>> s_ilEngines = [];
    private static int s_ilCollecting;

    /// <summary>What the methods of every engine cost the host, about, with what is let go of and not collected yet.</summary>
    internal static long IlHeldAll => IlEngines(null, 0) + Volatile.Read(ref s_ilReleasing);

    /// <summary>What the engines have let go of that the collector has not had yet.</summary>
    internal static long IlReleasing => Volatile.Read(ref s_ilReleasing);

    /// <summary>What this engine's methods cost the host, about.</summary>
    internal long IlHeld => Volatile.Read(ref _ilHeld);

    /// <summary>
    /// What the methods of the engines with blocks made as CIL cost together, and how many engines there are; those
    /// that hold share or more but asker, asked to empty their caches (where asker is not null).
    /// </summary>
    private static long IlEngines(CpuEngine? asker, long share) => IlEngines(asker, share, out _);

    private static long IlEngines(CpuEngine? asker, long share, out int count)
    {
        long held = 0;
        count = 0;
        lock (s_ilEngines)
        {
            for (int i = s_ilEngines.Count - 1; i >= 0; i--)
            {
                if (!s_ilEngines[i].TryGetTarget(out CpuEngine? e)) { s_ilEngines.RemoveAt(i); continue; }
                long h = e.IlHeld;
                held += h;
                count++;
                if (asker is not null && e != asker && h >= share) e._ilFlushAsked = true;
            }
            // (the count as the engines have it now: an engine adds to both its own and this, without the lock, so
            // what one adds meanwhile may be in neither, or in both, until the next time)
            Volatile.Write(ref s_ilHeldAll, held);
        }
        return held;
    }

    /// <summary>
    /// Whether the engine empties its cache before it makes another block: where the methods of all the engines
    /// are as much as they may be and its own are its share of that, or another engine has asked it to, being
    /// one of those whose are (an engine that makes no blocks meanwhile, one in WFI, holds its own till then).
    /// </summary>
    private bool IlFull
    {
        get
        {
            if (_ilFlushAsked) return true;
            long most = IlCacheBytes, releasing = Volatile.Read(ref s_ilReleasing);
            if (Volatile.Read(ref s_ilHeldAll) + releasing < most) return false;
            if (IlEngines(null, 0, out int count) + releasing < most) return false;
            long share = most / Math.Max(1, count);
            IlEngines(this, share);
            return _ilHeld >= share;
        }
    }

    /// <summary>A method made: what it costs the host, counted.</summary>
    private void IlHolds(long bytes)
    {
        Volatile.Write(ref _ilHeld, _ilHeld + bytes);
        Interlocked.Add(ref s_ilHeldAll, bytes);
    }

    /// <summary>
    /// The engine's methods let go of: counted until the collector has had them, since the runtime frees a method's
    /// code only when its resolver has been finalized and then a scout of its, which takes collections of its own;
    /// those asked for here, where it is a sixteenth of the limit or more and the engine goes on (less, or an engine
    /// disposed of, is the collector's own business: three full collections at the end of a process held its exit
    /// up by more than a second, Node.js's script on four CPUs 1.7 s).
    /// </summary>
    private void IlLetGo(bool disposing = false)
    {
        long held = _ilHeld;
        if (held == 0) return;
        if (disposing || held < IlCacheBytes / 16)
        {
            Volatile.Write(ref _ilHeld, 0);
            Interlocked.Add(ref s_ilHeldAll, -held);
            return;
        }
        Interlocked.Add(ref s_ilReleasing, held);
        Volatile.Write(ref _ilHeld, 0);
        Interlocked.Add(ref s_ilHeldAll, -held);
        if (Interlocked.Exchange(ref s_ilCollecting, 1) == 0)
            new Thread(Collect) { IsBackground = true, Name = "CIL blocks let go of" }.Start();

        static void Collect()
        {
            while (true)
            {
                long releasing = Volatile.Read(ref s_ilReleasing);
                for (int i = 0; i < 3; i++)
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
                    GC.WaitForPendingFinalizers();
                }
                Interlocked.Add(ref s_ilReleasing, -releasing);
                Volatile.Write(ref s_ilCollecting, 0);
                // (let go of meanwhile, with no thread to collect it: this one again)
                if (Volatile.Read(ref s_ilReleasing) == 0 || Interlocked.Exchange(ref s_ilCollecting, 1) != 0) return;
            }
        }
    }

    private void StartIl()
    {
        lock (s_ilEngines) s_ilEngines.Add(new WeakReference<CpuEngine>(this));
    }

    /// <summary>A block made as CIL goes: every cell that leads to it is emptied, and its entry of the jump cache.</summary>
    private void UnlinkIl(Block b)
    {
        if (b.Incoming is { } cells)
            foreach (nint cell in cells)
                if (*(nint*)cell == b.Entry) *(nint*)cell = 0;
        byte* entry = _state + SJc + (long)((b.Pc >> 2) & (JcSize - 1)) * JcEntry;
        if (*(nint*)(entry + 8) == b.Entry) *(ulong*)entry = ulong.MaxValue;
        if (b.Method is not null) _graveyard.Add(b.Method);
    }

    private void FlushIl()
    {
        _ilSites.Clear();
        foreach (nint chunk in _cellChunks) NativeMemory.Clear((void*)chunk, CellsPerChunk * CellBytes);
        _cellChunk = _cellsUsed = 0;
        _graveyard.Clear();
        _ilFlushAsked = false;
        IlLetGo();
        _ilGeneration++; // (what is compiled meanwhile is of code that is gone)
    }

    private void DisposeIl()
    {
        if (_il is not null)
        {
            lock (s_ilEngines) s_ilEngines.RemoveAll(w => !w.TryGetTarget(out CpuEngine? e) || e == this);
            IlLetGo(disposing: true);
        }
        foreach (nint chunk in _cellChunks) NativeMemory.Free((void*)chunk);
        _cellChunks.Clear();
    }

    /// <summary>Links a cell to a block (the block's code is entered there from now on).</summary>
    private static void Link(nint cell, Block target)
    {
        if (*(nint*)cell == target.Entry) return;
        *(nint*)cell = target.Entry;
        (target.Incoming ??= []).Add(cell);
    }

    /// <summary>
    /// <see cref="Bounce"/> for an access within one page: the instruction alone on a window of the page's bytes
    /// around the access, which go back to the page afterwards. Gives the block's code, or 0 for the interpreter.
    /// </summary>
    private nint BounceOne(ulong pc, ulong address, int size, bool write)
    {
        ulong pageStart = address & ~0xFFFUL;
        ulong low = Math.Clamp(address - Math.Min(address - pageStart, (ulong)BounceBefore), pageStart, pageStart + 4096 - BounceBytes);
        byte* first = DataAddress(address) >> 48 == 0 ? _pages.ResolveData(DataAddress(address) >> 12, write) : null;
        if (first == null) return 0;
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return 0;
        if (!page.TryGetBlock(Key(pc, Form.Bounced), out Block? block))
        {
            if (CacheFull) return 0;
            block = Make(pc, page, Form.Bounced);
        }
        if (block.Entry == 0) return 0;
        if (write && IsCodeSource(first)) Unprotect(first);
        byte* window = _state + SBounce;
        first += low & 0xFFF;
        Buffer.MemoryCopy(first, window, BounceBytes, BounceBytes);
        new ReadOnlySpan<byte>(window, BounceBytes).CopyTo(_bounceWas);
        *(long*)(_state + SBounceAddend) = (long)window - (long)low;
        _bounced = true; _bounceWrite = write; _bounceFirst = first; _bounceSecond = null; _bounceHead = BounceBytes;
        return block.Entry;
    }

    /// <summary>A block made as CIL entered: with the guest registers its method takes as arguments (IlTranslator.PassedRegs).</summary>
    private int Enter(nint host, byte* regs, long budget)
    {
        ulong* x = (ulong*)regs;
        int[] p = IlTranslator.PassedRegs;
        return p.Length switch
        {
            0 => ((delegate*<byte*, byte*, long, int>)host)(regs, _state, budget),
            1 => ((delegate*<byte*, byte*, long, ulong, int>)host)(regs, _state, budget, x[p[0]]),
            2 => ((delegate*<byte*, byte*, long, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]]),
            3 => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]]),
            4 => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]], x[p[3]]),
            _ => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]], x[p[3]], x[p[4]]),
        };
    }

    /// <summary><see cref="RunBlocks"/> for blocks made as CIL: the same ways out, taken the same way.</summary>
    private CpuExit RunBlocksIl(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        ref ulong pc = ref x[32];
        if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
        while (true)
        {
            // (the engine alone: a slice ends where its budget does, or an interrupt waits)
            if (_whole && (budget <= 0 || **(uint**)(_state + SIrq) != 0)) return CpuExit.Stop;
            Block? block = LookupOrMake(pc);
            if (block is null)
            {
                if (!_whole) return CpuExit.NoBlock;
                if (NoCode(pc) is { } why) return why;
                continue;
            }
            if (block.Entry == 0)
            {
                // Code that is not made yet is the first tier's; an instruction that has no CIL is the interpreter's too
                CpuExit way;
                bool on = _whole && !(_own && (block.Pending || block == _notMade)) ? Step(x, ref budget, CountOf(block), out way) : RunOwn(block, x, ref budget, out way);
                if (!on) return way;
                if (Opt.NoChain) return CpuExit.Block;
                continue;
            }
            nint host = block.Entry;
        enter:
            *(nint*)(_state + SRetDepth) = 0; // (no frame of a guest call is left: their return addresses go)
            *(byte**)(_state + SRegs) = regs;
            long t0 = s_times ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            int reason = Enter(host, regs, budget);
            if (s_times) BlockTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            budget = *(long*)(_state + SBudget);
            if (_bounced) EndBounce();
            _nativeExits++;
            if ((uint)reason < (uint)ExitsByReason.Length) ExitsByReason[reason]++;
            if (reason != ExitTlbMiss) _lastMissPc = ulong.MaxValue;
            switch (reason)
            {
                case ExitLink:
                    {
                        _linkExits++;
                        IlSite site = _ilSites[*(int*)(_state + SInfo)];
                        pc = site.Target;
                        if (Opt.NoChain) return CpuExit.Block;
                        // Into another page: right as it is once the page's slot holds the page it was linked for
                        uint guard = *(uint*)(site.Cell + 8);
                        if (site.Across && guard != 0 && PageAt(site.Target >> 12) is { } there && there.Id == guard && *(nint*)site.Cell != 0)
                        {
                            host = *(nint*)site.Cell;
                            goto enter;
                        }
                        // (the engine alone: the loop's start says what there is at pc, and what to do without)
                        if (_whole && LookupOrMake(site.Target) is not { Entry: not 0 }) continue;
                        if (LookupOrMake(site.Target) is not { } target) return CpuExit.NoBlock;
                        if (target.Entry == 0)
                        {
                            if (!RunOwn(target, x, ref budget, out CpuExit way)) return way;
                            continue;
                        }
                        if (site.Across) *(uint*)(site.Cell + 8) = target.Page.Id;
                        Link(site.Cell, target);
                        host = target.Entry;
                        goto enter;
                    }
                case ExitPromote:
                    {
                        // Entered often enough for its region: asked for, and on in the code as it is
                        if (PageAt(pc >> 12) is { } p && p.TryGetBlock(Key(pc), out Block? hot) && hot.Entry != 0)
                        {
                            Promote(hot);
                            host = hot.Entry;
                            goto enter;
                        }
                        continue;
                    }
                case ExitIndirect:
                    {
                        _indirectMisses++;
                        if (Opt.NoChain) return CpuExit.Block;
                        byte* entry = _state + SJc + (long)((pc >> 2) & (JcSize - 1)) * JcEntry;
                        if (*(ulong*)entry == pc && PageAt(pc >> 12) is { } there && there.Id == *(uint*)(entry + 16) && *(ulong*)entry == pc)
                        {
                            host = *(nint*)(entry + 8);
                            goto enter;
                        }
                        if (_whole && LookupOrMake(pc) is not { Entry: not 0 }) continue;
                        if (LookupOrMake(pc) is not { } target) return CpuExit.NoBlock;
                        if (target.Entry == 0)
                        {
                            if (!RunOwn(target, x, ref budget, out CpuExit way)) return way;
                            continue;
                        }
                        *(ulong*)entry = pc;
                        *(nint*)(entry + 8) = target.Entry;
                        *(uint*)(entry + 16) = target.Page.Id;
                        host = target.Entry;
                        goto enter;
                    }
                case ExitTlbMiss:
                    {
                        // The instruction at pc has not run: with the TLB filled, on from it (a block that starts there)
                        ulong address = *(ulong*)(_state + SInfo2);
                        int info = *(int*)(_state + SInfo);
                        bool write = (info & 1) != 0;
                        int size = info >> 1;
                        bool onePage = (address & 0xFFF) + (ulong)size <= 0x1000;
                        _noPage = false;
                        // (the same miss again at once: what was filled did not stay, as for a store into the page of
                        // the block made to go on, which takes the page out of the write TLB: the interpreter's)
                        bool again = pc == _lastMissPc && address == _lastMissAddress;
                        if (onePage && !again && FillTlb(address, write))
                        {
                            _lastMissPc = pc; _lastMissAddress = address;
                            continue;
                        }
                        _lastMissPc = ulong.MaxValue;
                        if (onePage && _noPage)
                        {
                            FaultAddress = DataAddress(address);
                            FaultWrite = write;
                            FaultExec = false;
                            _faults++;
                            return CpuExit.Fault;
                        }
                        if (!onePage && size <= BounceBytes / 2 && Bounce(pc, address, size, write) is not 0 and var alone)
                        {
                            host = alone;
                            goto enter;
                        }
                        // A store into a page of code (its own, say), whose block to go on with takes the page out of
                        // the write TLB again as it is made: the instruction alone, on the engine's window
                        if (onePage && again && size <= BounceBytes / 2 && BounceOne(pc, address, size, write) is not 0 and var one)
                        {
                            host = one;
                            goto enter;
                        }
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
                case ExitCode:
                    CodeChanged(*(ulong*)(_state + SInfo2));
                    _codeAnnounced = true;
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitCounter:
                    CounterRead(x, budget);
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitHandBack:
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
                    if (*(int*)(_state + SPoll) != 0)
                    {
                        TakeAnnounced();
                        continue;
                    }
                    if (_whole && budget > 0 && **(uint**)(_state + SIrq) == 0)
                    {
                        // The budget does not cover the block: the slice's last instructions one by one, to its end
                        if (!Step(x, ref budget, budget, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                    return CpuExit.Stop;
                case ExitUnsupported:
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitReturn:
                    continue; // (a return to a frame that is not there: on at its pc)
                default:
                    throw new InvalidOperationException($"a block made as CIL left for reason {reason}");
            }
        }
    }
}
