using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// A guest for the engine alone: pages of memory, a table that says which virtual page is which of them and what
/// the guest may do there, and the registers. There is no interpreter: a test plays it where the engine asks.
/// </summary>
internal sealed unsafe class TestMachine : IGuestPages, IDisposable
{
    public const ulong CodeAt = 0x40_0000, DataAt = 0x80_0000, StackTop = 0x90_0000;
    public const int CodePage = 0, DataPage = 4, StackPage = 5, StackPages = 4, SparePage = 10, Pages = 16;

    private readonly byte* _memory;
    private readonly Dictionary<ulong, (int Page, bool Write, bool Execute)> _map;
    private readonly bool _another;
    // (behind the pages: the registers of each CPU, which a virtual machine has to have in the guest's memory, and
    // whole pages of any host's)
    private const int RegisterPages = 16, HostPage = 1 << 16;
    private const ulong MemoryBytes = (Pages + RegisterPages) * 4096;
    // (and where a virtual machine walks the guest's page tables itself, behind those the tables, as the kernel has them:
    // include/kw_emu.h. The memory is a reservation of its own there, which the virtual machine is given whole)
    private static readonly bool s_tables = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private readonly ulong _bytes;
    private readonly ulong[] _nextTable = [MemoryBytes + 4096];
    private readonly int _cpu;
    public readonly byte* Regs; // struct kw_regs
    public readonly CpuEngine Engine;

    // Tests that count VM faults or page-table fills must enter the VM even
    // for a two-instruction slice. Both Windows and macOS can run it outside.
    internal static TestMachine WithoutStretches(CpuEngineOptions options)
    {
        long saved = CpuEngine.StretchMost;
        CpuEngine.StretchMost = 0;
        try { return new TestMachine(options); }
        finally { CpuEngine.StretchMost = saved; }
    }

    /// <summary>One more CPU of a machine: its memory and mappings, registers and an engine of its own.</summary>
    public TestMachine(TestMachine first, CpuEngineOptions options)
    {
        _memory = first._memory; _bytes = first._bytes; _map = first._map; _nextTable = first._nextTable; _another = true;
        _cpu = first._cpu + 1;
        Regs = _memory + (Pages + _cpu) * 4096;
        Engine = new CpuEngine(options, this);
        Engine.Flags = CpuEngine.FlagsFromNzcv(0);
        X(31) = StackTop - 2 * 4096;
    }

    public TestMachine(CpuEngineOptions? options = null, bool sv48 = false)
    {
        _bytes = MemoryBytes + (s_tables ? 100UL << 20 : sv48 ? HostPage : 0UL);
        _memory = s_tables ? (byte*)VirtualAlloc(0, (nuint)_bytes, 0x3000, 0x04) : (byte*)NativeMemory.AlignedAlloc((nuint)_bytes, HostPage);
        _map = [];
        if (!s_tables) new Span<byte>(_memory, (int)_bytes).Clear();
        Regs = _memory + Pages * 4096;
        Engine = new CpuEngine(options ?? new CpuEngineOptions(), this);
        Engine.Flags = CpuEngine.FlagsFromNzcv(0);
        // The programs where their offsets say, data, and a stack
        foreach (var (at, words) in Programs.Runs) words.CopyTo(new Span<uint>(_memory + CodePage * 4096 + at, words.Length));
        Map(CodeAt, CodePage, execute: true);
        Map(CodeAt + 4096, CodePage + 1, execute: true);
        Map(DataAt, DataPage, write: true);
        for (int i = 0; i < StackPages; i++) Map(StackTop - (ulong)(i + 1) * 4096, StackPage + i, write: true);
        X(31) = StackTop;
    }

    public (nint Address, ulong Bytes) Memory => ((nint)_memory, _bytes);
    public (ulong Root, ulong PhysicalBase)? Tables => _bytes > MemoryBytes ? (MemoryBytes, 0) : null;
    public byte* Page(int page) => _memory + page * 4096;

    public void Map(ulong address, int page, bool write = false, bool execute = false)
    {
        _map[address >> 12] = (page, write, execute);
        // (valid, for reads, the user's, accessed; for writes, and written to; for code)
        if (Tables.HasValue) *Entry(address) = (ulong)page << 10 | 0x53 | (write ? 0x84UL : 0) | (execute ? 8UL : 0);
    }

    public void Unmap(ulong address)
    {
        _map.Remove(address >> 12);
        if (Tables.HasValue) *Entry(address) = 0;
    }

    /// <summary>The entry of a page in the tables, which are made as far as they lead there.</summary>
    private ulong* Entry(ulong address, int stop = 0)
    {
        ulong table = MemoryBytes;
        for (int level = 3; level > stop; level--)
        {
            ulong* entry = (ulong*)(_memory + table) + ((address >> (12 + 9 * level)) & 511);
            if (*entry == 0) *entry = NewTable() >> 12 << 10 | 1;
            table = *entry >> 10 << 12;
        }
        return (ulong*)(_memory + table) + ((address >> (12 + 9 * stop)) & 511);
    }

    private ulong NewTable()
    {
        ulong at = _nextTable[0];
        _nextTable[0] += 4096;
        if (_nextTable[0] > _bytes) throw new InvalidOperationException("more page tables than the test machine has room for");
        return at;
    }

    // Replace the path to a leaf while leaving the old tables and all their entries intact.
    public void ReplaceTables(ulong address, int level)
    {
        for (; level > 0; level--)
        {
            ulong* link = Entry(address, level);
            ulong old = *link >> 10 << 12;
            ulong replacement = NewTable();
            Buffer.MemoryCopy(_memory + old, _memory + replacement, 4096, 4096);
            *link = replacement >> 12 << 10 | 1;
        }
    }

    [DllImport("kernel32.dll")] private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll")] private static extern int VirtualFree(nint address, nuint size, uint type);

    /// <summary>So many of the engine's next questions for a page of code find none: another CPU maps the page only then.</summary>
    public int MappedAfter;

    public byte* ResolveExec(ulong vpage)
    {
        if (MappedAfter > 0) { MappedAfter--; return null; }
        return _map.TryGetValue(vpage, out var m) && m.Execute ? Page(m.Page) : null;
    }

    public byte* ResolveData(ulong vpage, bool write) => _map.TryGetValue(vpage, out var m) && (m.Write || !write) ? Page(m.Page) : null;

    /// <summary>The host's address of a guest address that is mapped.</summary>
    public byte* At(ulong address) => Page(_map[address >> 12].Page) + (address & 0xFFF);

    /// <summary>X0..X30, and 31: SP.</summary>
    public ref ulong X(int n) => ref ((ulong*)Regs)[n];
    public ref ulong Pc => ref ((ulong*)Regs)[32];
    public ref uint Fpsr => ref *(uint*)(Regs + 272);
    /// <summary>A half of a V register: 0 the lower, 1 the upper.</summary>
    public ref ulong V(int n, int half = 0) => ref ((ulong*)(Regs + 288))[2 * n + half];
    public ref double D(int n) => ref *(double*)(Regs + 288 + 16 * n);
    public Span<byte> VBytes(int n) => new(Regs + 288 + 16 * n, 16);
    public uint Nzcv => CpuEngine.NzcvFromFlags(Engine.Flags) >> 28;

    /// <summary>
    /// Runs from pc within the budget, translating what is reached, until the engine has something to say but "no
    /// code here yet": the end of the budget, an instruction without a translation (every program ends in one), an
    /// instruction handed back.
    /// </summary>
    /// <summary>The budget of a run that names none.</summary>
    public long Budget = 1_000_000;

    public CpuExit Run(out long used) => Run(out used, Budget);

    public CpuExit Run(out long used, long budget)
    {
        long left = budget;
        while (true)
        {
            CpuExit exit = Engine.Run(Regs, ref left);
            if (exit == CpuExit.NoBlock)
            {
                TranslateResult made = Engine.Translate(Pc);
                if (made == TranslateResult.Native) continue;
                if (made == TranslateResult.Interpreted) exit = CpuExit.Unsupported;
            }
            used = budget - left;
            return exit;
        }
    }

    /// <summary>Runs a program of <see cref="Programs"/> to its end, which must be the undefined word it ends in.</summary>
    public long RunToEnd(int program)
    {
        Pc = CodeAt + (ulong)program;
        CpuExit exit = Run(out long used);
        Assert.Equal(CpuExit.Unsupported, exit);
        Assert.Equal(0u, Engine.ExitWord);
        return used;
    }

    public void Dispose()
    {
        Engine.Dispose();
        if (_another) return;
        if (s_tables) VirtualFree((nint)_memory, 0, 0x8000); else NativeMemory.AlignedFree(_memory);
    }
}
