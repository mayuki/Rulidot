using BenchmarkDotNet.Attributes;
using Rulidot.GuestCpu;

namespace CpuBench;

/// <summary>An engine made and let go: what it costs before it has made any code.</summary>
[MemoryDiagnoser]
public class NewEngine
{
    private GuestCode _code = null!;

    [GlobalSetup] public void Setup() => _code = new GuestCode(pages: 1);
    [GlobalCleanup] public void Cleanup() => _code.Dispose();

    [Benchmark]
    public void MakeAndDispose()
    {
        using CpuEngine e = _code.NewEngine(hot: 8);
    }
}

/// <summary>
/// Blocks made, all of a guest's code: 1,024 pages of 128 blocks. Hot = 0 makes each block the first time it is
/// asked for; Hot = 8 counts each in its page's counts and makes it the eighth time, as the kernel's host does
/// (CpuEngineOptions.NativeHot).
/// </summary>
[MemoryDiagnoser]
public class MakeBlocks
{
    private GuestCode _code = null!;

    [Params(0, 8)] public int Hot;

    [GlobalSetup] public void Setup() => _code = new GuestCode(pages: 1024);
    [GlobalCleanup] public void Cleanup() => _code.Dispose();

    [Benchmark]
    public long MakeAll()
    {
        using CpuEngine e = _code.NewEngine(Hot);
        int asks = Math.Max(Hot, 1);
        for (int p = 0; p < _code.Pages; p++)
            for (int b = 0; b < GuestCode.BlocksPerPage; b++)
            {
                ulong pc = GuestCode.BlockAt(p, b);
                for (int i = 0; i < asks; i++) e.Translate(pc);
            }
        return e.Statistics.Blocks;
    }
}

/// <summary>Blocks found again (as at every way out of generated code): the page's slot, then the block of the page at the pc.</summary>
[MemoryDiagnoser]
public class FindBlocks
{
    private GuestCode _code = null!;
    private CpuEngine _engine = null!;

    [GlobalSetup]
    public void Setup()
    {
        _code = new GuestCode(pages: 256);
        _engine = _code.NewEngine(hot: 0);
        for (int p = 0; p < _code.Pages; p++)
            for (int b = 0; b < GuestCode.BlocksPerPage; b++) _engine.Translate(GuestCode.BlockAt(p, b));
    }

    [GlobalCleanup] public void Cleanup() { _engine.Dispose(); _code.Dispose(); }

    [Benchmark(OperationsPerInvoke = 256 * GuestCode.BlocksPerPage)]
    public int FindAll()
    {
        int found = 0;
        for (int p = 0; p < _code.Pages; p++)
            for (int b = 0; b < GuestCode.BlocksPerPage; b++)
                if (_engine.Translate(GuestCode.BlockAt(p, b)) == TranslateResult.Native) found++;
        return found;
    }
}

/// <summary>
/// Code that changes: in each of 64 pages one word of a block changes, the page is checked (its blocks compared
/// with it, the one unlinked), the word changes back, the page is checked again, and the block is made anew. The
/// block is another one each time, round the page: a block made where one was unlinked has its predecessors' entries
/// jump to it, all of them, and one pc unlinked again and again would measure how many there have been.
/// </summary>
[MemoryDiagnoser]
public unsafe class ChangedCode
{
    private const int Pages = 64;
    private GuestCode _code = null!;
    private CpuEngine _engine = null!;

    [GlobalSetup]
    public void Setup()
    {
        _code = new GuestCode(pages: Pages);
        _engine = _code.NewEngine(hot: 0);
        for (int p = 0; p < _code.Pages; p++)
            for (int b = 0; b < GuestCode.BlocksPerPage; b++) _engine.Translate(GuestCode.BlockAt(p, b));
    }

    [GlobalCleanup] public void Cleanup() { _engine.Dispose(); _code.Dispose(); }

    private int _round;

    [Benchmark(OperationsPerInvoke = Pages)]
    public void ChangeAndBack()
    {
        int round = _round++;
        for (int p = 0; p < Pages; p++)
        {
            byte* page = _code.Page(p);
            int block = (p * 37 + round) % GuestCode.BlocksPerPage;
            uint* word = (uint*)page + block * GuestCode.BlockWords + 6;
            uint was = *word;
            *word = 0x91000884; // ADD X4, X4, #2
            _engine.Revalidate(page);
            *word = was;
            _engine.Revalidate(page);
            _engine.Translate(GuestCode.BlockAt(p, block));
        }
    }
}

/// <summary>
/// New code announced by one CPU of several (IC IVAU, the kernel's kw_flush_icache): the page checked on this CPU,
/// and every other CPU's engine told of it (CpuEnginePeers).
/// </summary>
[MemoryDiagnoser]
public class AnnounceCode
{
    private GuestCode _code = null!;
    private CpuEngine[] _engines = [];

    [Params(2, 8)] public int Cpus;

    [GlobalSetup]
    public void Setup()
    {
        _code = new GuestCode(pages: 16);
        var first = new CpuEnginePeers();
        _engines = new CpuEngine[Cpus];
        for (int i = 0; i < Cpus; i++)
            _engines[i] = _code.NewEngine(hot: 0, i == 0 ? first : new CpuEnginePeers(first.Shared), cacheBytes: 16 << 20);
        for (int p = 0; p < _code.Pages; p++) _engines[0].Translate(GuestCode.BlockAt(p, 0));
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (CpuEngine e in _engines) e.Dispose();
        _code.Dispose();
    }

    [Benchmark(OperationsPerInvoke = 16)]
    public void CodeChanged()
    {
        for (int p = 0; p < 16; p++) _engines[0].CodeChanged(GuestCode.BlockAt(p, 0));
    }
}

/// <summary>The interpreter on already decoded code, and the cost of changing a single instruction.</summary>
[MemoryDiagnoser]
public unsafe class Interpreter
{
    private const int Pages = 32;
    // X3 is zero, so B.NE skips one instruction of every eight.
    private const int Instructions = Pages * GuestCode.BlocksPerPage * (GuestCode.BlockWords - 1);
    private readonly CpuEngineOptions _options = new() { Backend = CpuBackend.None, Complete = true, SvcExits = true };
    private GuestCode _code = null!;
    private CpuEngine _engine = null!;
    private ulong* _x;

    [GlobalSetup]
    public void Setup()
    {
        _code = new GuestCode(Pages);
        _engine = new CpuEngine(_options, _code);
        // The register file follows the two words accessed by the guest, in the zeroed data page.
        _x = (ulong*)(_code.Page(Pages) + 64);
        _x[2] = GuestCode.BlockAt(Pages, 0);
        if (Run() != (ulong)(Pages * GuestCode.BlocksPerPage) || _x[32] != _x[2])
            throw new InvalidOperationException("The interpreter did not run all the blocks.");
    }

    [GlobalCleanup] public void Cleanup() { _engine.Dispose(); _code.Dispose(); }

    [Benchmark]
    public void MakeAndDispose()
    {
        using var engine = new CpuEngine(_options, _code);
    }

    [Benchmark(OperationsPerInvoke = Instructions)]
    public ulong Run()
    {
        _x[32] = GuestCode.CodeAt;
        long left = Instructions;
        _engine.Run((byte*)_x, ref left);
        return _x[0];
    }

    [Benchmark]
    public ulong ChangeAndRun()
    {
        uint* word = (uint*)_code.Page(0);
        *word ^= 3u << 10; // ADD X0, X0, #1 or #2
        _engine.Revalidate((byte*)word);
        _x[32] = GuestCode.CodeAt;
        long left = 1;
        _engine.Run((byte*)_x, ref left);
        return _x[0];
    }
}
