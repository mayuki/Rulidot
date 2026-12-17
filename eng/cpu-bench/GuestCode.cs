using System.Runtime.InteropServices;
using Rulidot.GuestCpu;

namespace CpuBench;

/// <summary>
/// Guest memory for the engine alone: pages of AArch64 code, made here, at consecutive virtual pages, which the
/// guest may run, read and write, and a page of data. Each block of the code is eight instructions: arithmetic, a
/// load and a store through one base register, a compare and a conditional branch over one instruction, and an
/// unconditional branch to the next block, so that a block ends there (128 blocks a page).
/// </summary>
internal sealed unsafe class GuestCode : IGuestPages, IDisposable
{
    public const ulong CodeAt = 0x40_0000;
    public const int BlockWords = 8, BlocksPerPage = 4096 / 4 / BlockWords;

    private readonly byte* _memory;
    private readonly int _pages;

    public GuestCode(int pages)
    {
        _pages = pages;
        _memory = (byte*)NativeMemory.AlignedAlloc((nuint)(pages + 1) * 4096, 4096);
        for (int p = 0; p < pages; p++)
        {
            uint* words = (uint*)Page(p);
            for (int b = 0; b < BlocksPerPage; b++)
            {
                uint* w = words + b * BlockWords;
                w[0] = 0x91000400;                      // ADD X0, X0, #1
                w[1] = 0xF9400441;                      // LDR X1, [X2, #8]
                w[2] = 0x91000C21 | (uint)(p & 0xFF) << 10; // ADD X1, X1, #(3 | the page's number): pages differ
                w[3] = 0xF9000841;                      // STR X1, [X2, #16]
                w[4] = 0xF100147F;                      // CMP X3, #5
                w[5] = 0x54000041;                      // B.NE +8
                w[6] = 0x91000484;                      // ADD X4, X4, #1
                w[7] = 0x14000001;                      // B +4: the next block
            }
        }
        new Span<byte>(Page(pages), 4096).Clear();
    }

    public int Pages => _pages;

    /// <summary>The host address of a page of the code (or, at <see cref="Pages"/>, of the data).</summary>
    public byte* Page(int page) => _memory + (long)page * 4096;

    /// <summary>The guest address of a block.</summary>
    public static ulong BlockAt(int page, int block) => CodeAt + (ulong)page * 4096 + (ulong)block * BlockWords * 4;

    public byte* ResolveExec(ulong vpage)
    {
        long page = (long)vpage - (long)(CodeAt >> 12);
        return page >= 0 && page < _pages ? Page((int)page) : null;
    }

    public byte* ResolveData(ulong vpage, bool write)
    {
        long page = (long)vpage - (long)(CodeAt >> 12);
        return page >= 0 && page <= _pages ? Page((int)page) : null;
    }

    /// <summary>An engine as the kernel's host has one (KernelCpu): x64 code of hot code only, the engine running everything.</summary>
    public CpuEngine NewEngine(int hot, CpuEnginePeers? peers = null, int cacheBytes = 1 << 30) => new(new CpuEngineOptions
    {
        SvcExits = true,
        Complete = true,
        FlushesTellContents = false,
        NativeHot = hot,
        Peers = peers,
        PollInterrupts = peers is not null,
        CodeCacheBytes = cacheBytes,
        Backend = CpuBackend.Native,
    }, this);

    public void Dispose() => NativeMemory.AlignedFree(_memory);
}
