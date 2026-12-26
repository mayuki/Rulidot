using System.Buffers;
using System.Buffers.Binary;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>
/// Host services for the rulidot-blk driver. The driver passes the address of a request that Linux described in
/// guest memory to <see cref="Submit"/>, which must not block. A request that completes synchronously returns its
/// status (0 or -errno). Otherwise Submit returns 1, and once the device finishes, the request is queued with its
/// status for <see cref="Reap"/> and the block IRQ is raised. The request's pages stay pinned until the driver
/// reaps it.
/// </summary>
internal sealed class BlockHost
{
    public const int Irq = 3;
    private const int MaxDevices = 16;
    private const int OpRead = 0, OpWrite = 1, OpFlush = 2, OpDiscard = 3, OpWriteZeroes = 4;
    private const int FlagReadOnly = 1;
    private const int EIO = 5, ENODEV = 19, EROFS = 30, EOPNOTSUPP = 95;
    // struct rblk_req (drivers/block/rulidot_blk.c): disk u32 @0, op u32 @4, sector u64 @8, bytes u64 @16,
    // count u32 @24, parts[] { address u64, length u64 } @32
    private const int ReqParts = 32;
    private const string Module = "rulidot_blk";

    private readonly IBlockDevice[] _disks;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Queue<(long Request, int Status)> _done = new();
    private int _inflight;

    public BlockHost(IReadOnlyList<IBlockDevice> disks, Func<LinearMemory> memory, Action<int> raiseIrq, Action<string> log)
    {
        if (disks.Count > MaxDevices) throw new ArgumentException($"at most {MaxDevices} disks", nameof(disks));
        _disks = [.. disks];
        _memory = memory;
        _raiseIrq = raiseIrq;
        _log = log;
    }

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Info) => new Func<int, Span<byte>, int>(Info),
        nameof(Submit) => new Func<long, int>(Submit),
        nameof(Reap) => new Func<(long, int)>(Reap),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    public long Reads, Writes, Flushes, Discards, AsyncRequests, BytesRead, BytesWritten;

    public int InFlight => Volatile.Read(ref _inflight);

    /// <summary>Requests in flight, or completed and not reaped yet, which a snapshot would lose.</summary>
    public bool Busy
    {
        get
        {
            lock (_lock) return Volatile.Read(ref _inflight) > 0 || _done.Count > 0;
        }
    }

    /// <summary>A disk for the driver's 16 bytes: size u64 @0, flags u32 @8, block size u32 @12. -ENODEV past the last disk.</summary>
    public int Info(int dev, Span<byte> info)
    {
        if ((uint)dev >= (uint)_disks.Length) return -ENODEV;
        var d = _disks[dev];
        int flags = (int)d.Features & ~FlagReadOnly;
        if (d.IsReadOnly) flags |= FlagReadOnly;
        BinaryPrimitives.WriteInt64LittleEndian(info, d.Capacity);
        BinaryPrimitives.WriteInt32LittleEndian(info[8..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(info[12..], d.BlockSize);
        return 0;
    }

    /// <summary>The next completed asynchronous request and its status (0 or -errno), or a zero address.</summary>
    public (long Request, int Status) Reap()
    {
        lock (_lock) return _done.TryDequeue(out var done) ? done : default;
    }

    /// <summary>Starts the request at this address in guest memory.</summary>
    public unsafe int Submit(long req)
    {
        var mem = _memory();
        ulong p = (ulong)req;
        int dev = (int)mem.ReadU32(p);
        int op = (int)mem.ReadU32(p + 4);
        long offset = (long)mem.ReadU64(p + 8) * 512;
        long bytes = (long)mem.ReadU64(p + 16);
        int segments = (int)mem.ReadU32(p + 24);
        if ((uint)dev >= (uint)_disks.Length) return -ENODEV;
        var disk = _disks[dev];
        if (op != OpFlush && (offset < 0 || bytes < 0 || offset + bytes > disk.Capacity)) return -EIO;
        if (op == OpWrite && disk.IsReadOnly) return -EROFS;

        Memory<byte>[] buffers = [];
        if (op is OpRead or OpWrite)
        {
            buffers = new Memory<byte>[segments];
            for (int i = 0; i < segments; i++)
            {
                ulong addr = mem.ReadU64(p + ReqParts + 16 * (ulong)i);
                int len = (int)mem.ReadU64(p + ReqParts + 16 * (ulong)i + 8);
                mem.GetSpan(addr, len); // bounds check
                buffers[i] = new GuestMemory(mem.Pointer + addr, len).Memory;
            }
        }

        long submitted = HostProfile.Now();
        var pending = Execute(disk, dev, op, offset, bytes, buffers);
        if (HostProfile.Enabled) HostProfile.BlockSubmitted(bytes, submitted, !pending.IsCompleted);
        if (pending.IsCompleted) return pending.Result;

        Interlocked.Increment(ref AsyncRequests);
        Interlocked.Increment(ref _inflight);
        _ = CompleteLater(pending, req);
        return 1;
    }

    private async Task CompleteLater(ValueTask<int> pending, long req)
    {
        int status = await pending.ConfigureAwait(false);
        // Queued and no longer in flight at once, as Busy sees it
        lock (_lock)
        {
            _done.Enqueue((req, status));
            Interlocked.Decrement(ref _inflight);
        }
        _raiseIrq(Irq);
    }

    private async ValueTask<int> Execute(IBlockDevice disk, int dev, int op, long offset, long bytes, Memory<byte>[] buffers)
    {
        try
        {
            switch (op)
            {
                case OpRead:
                    Interlocked.Increment(ref Reads);
                    Interlocked.Add(ref BytesRead, bytes);
                    foreach (var b in buffers)
                    {
                        await disk.ReadAsync(offset, b).ConfigureAwait(false);
                        offset += b.Length;
                    }
                    return 0;
                case OpWrite:
                    Interlocked.Increment(ref Writes);
                    Interlocked.Add(ref BytesWritten, bytes);
                    foreach (var b in buffers)
                    {
                        await disk.WriteAsync(offset, b).ConfigureAwait(false);
                        offset += b.Length;
                    }
                    return 0;
                case OpFlush:
                    Interlocked.Increment(ref Flushes);
                    await disk.FlushAsync().ConfigureAwait(false);
                    return 0;
                case OpDiscard:
                    Interlocked.Increment(ref Discards);
                    if (!disk.Features.HasFlag(BlockDeviceFeatures.Discard)) return -EOPNOTSUPP;
                    await disk.DiscardAsync(offset, bytes).ConfigureAwait(false);
                    return 0;
                case OpWriteZeroes:
                    if (!disk.Features.HasFlag(BlockDeviceFeatures.WriteZeroes)) return -EOPNOTSUPP;
                    await disk.WriteZeroesAsync(offset, bytes).ConfigureAwait(false);
                    return 0;
                default:
                    return -EOPNOTSUPP;
            }
        }
        catch (Exception ex)
        {
            _log($"[host] block: wd{(char)('a' + dev)} op {op} @{offset}+{bytes}: {ex.Message}");
            return -EIO;
        }
    }

    /// <summary>A <see cref="Memory{T}"/> over a range of guest memory.</summary>
    private sealed unsafe class GuestMemory(byte* pointer, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }
}
