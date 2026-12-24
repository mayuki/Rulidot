using System.Buffers.Binary;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The rulidot-blk request protocol, driven the way the driver drives it.</summary>
public sealed class BlockHostTests : IDisposable
{
    private const int OpRead = 0, OpWrite = 1, OpFlush = 2;
    private const ulong Req = 0x1000, Buf1 = 0x4000, Buf2 = 0x8000;
    private readonly LinearMemory _memory = LinearMemory.Allocate(1);
    private readonly List<int> _irqs = [];
    private readonly List<string> _log = [];

    private BlockHost Create(params IBlockDevice[] disks)
        => new(disks, () => _memory, irq => { lock (_irqs) _irqs.Add(irq); }, _log.Add);

    /// <summary>struct rblk_req: disk u32, op u32, sector u64, bytes u64, count u32, reserved u32, parts[] { address u64, length u64 }.</summary>
    private void Request(int dev, int op, long sector, params (ulong Addr, int Length)[] segments)
    {
        _memory.WriteU32(Req, (uint)dev);
        _memory.WriteU32(Req + 4, (uint)op);
        _memory.WriteU64(Req + 8, (ulong)sector);
        _memory.WriteU64(Req + 16, (ulong)segments.Sum(s => s.Length));
        _memory.WriteU32(Req + 24, (uint)segments.Length);
        _memory.WriteU32(Req + 28, 0xDEAD);
        for (int i = 0; i < segments.Length; i++)
        {
            _memory.WriteU64(Req + 32 + 16 * (ulong)i, segments[i].Addr);
            _memory.WriteU64(Req + 40 + 16 * (ulong)i, (ulong)segments[i].Length);
        }
    }

    [Fact]
    public void InfoDescribesTheDisks()
    {
        using var disk = new MemoryBlockDevice(1 << 20, readOnly: true);
        var host = Create(disk);
        Span<byte> info = stackalloc byte[16];
        Assert.Equal(0, host.Info(0, info));
        Assert.Equal(1L << 20, BinaryPrimitives.ReadInt64LittleEndian(info));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(info[8..]) & 1); // read-only
        Assert.Equal(512, BinaryPrimitives.ReadInt32LittleEndian(info[12..]));
        Assert.Equal(-19, host.Info(1, info)); // ENODEV
    }

    [Fact]
    public void SynchronousRequestsScatterAndGather()
    {
        using var disk = new MemoryBlockDevice(1 << 20);
        var host = Create(disk);
        _memory.Write(Buf1, Enumerable.Repeat((byte)0xAA, 512).ToArray());
        _memory.Write(Buf2, Enumerable.Repeat((byte)0xBB, 1024).ToArray());
        Request(0, OpWrite, 8, (Buf1, 512), (Buf2, 1024));
        Assert.Equal(0, host.Submit((long)Req));

        _memory.Write(Buf1, new byte[1536]);
        Request(0, OpRead, 8, (Buf1, 1536));
        Assert.Equal(0, host.Submit((long)Req));
        Assert.Equal([.. Enumerable.Repeat((byte)0xAA, 512), .. Enumerable.Repeat((byte)0xBB, 1024)], _memory.GetSpan(Buf1, 1536).ToArray());

        Request(0, OpFlush, 0);
        Assert.Equal(0, host.Submit((long)Req));
        Assert.Empty(_irqs); // synchronous completions need no IRQ
        Assert.Equal(default, host.Reap());
    }

    [Fact]
    public void ErrorsAreReturnedAsNegativeErrno()
    {
        using var ro = new MemoryBlockDevice(4096, readOnly: true);
        var host = Create(ro);
        Request(0, OpWrite, 0, (Buf1, 512));
        Assert.Equal(-30, host.Submit((long)Req)); // EROFS
        Request(0, OpRead, 8, (Buf1, 512));
        Assert.Equal(-5, host.Submit((long)Req));  // EIO: past the end
        Request(3, OpRead, 0, (Buf1, 512));
        Assert.Equal(-19, host.Submit((long)Req)); // ENODEV
        Request(0, 99, 0);
        Assert.Equal(-95, host.Submit((long)Req)); // EOPNOTSUPP
    }

    /// <summary>A disk whose reads complete when the test says so.</summary>
    private sealed class SlowDisk : IBlockDevice
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Capacity => 1 << 20;
        public bool IsReadOnly => false;
        public BlockDeviceFeatures Features => BlockDeviceFeatures.None;

        public async ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Gate.Task;
            buffer.Span.Fill(0x5A);
        }

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("broken disk");

        public void Dispose() { }
    }

    [Fact]
    public void AsynchronousRequestsCompleteThroughTheIrq()
    {
        var disk = new SlowDisk();
        var host = Create(disk);
        Request(0, OpRead, 0, (Buf1, 512));
        Assert.Equal(1, host.Submit((long)Req)); // in flight
        Assert.Equal(default, host.Reap());
        Assert.Equal(1, host.InFlight);

        // The IRQ is raised once the request is done and queued, after it is no longer in flight: the kernel reaps
        // when the IRQ comes, and so does the test
        disk.Gate.SetResult();
        Assert.True(SpinWait.SpinUntil(() => { lock (_irqs) return _irqs.Count > 0; }, TimeSpan.FromSeconds(10)));
        Assert.Equal(0, host.InFlight);
        Assert.True(host.Busy); // done and not reaped yet: a snapshot would lose it
        Assert.Equal(((long)Req, 0), host.Reap());
        Assert.False(host.Busy);
        Assert.Equal(0xDEADu, _memory.ReadU32(Req + 28)); // the host writes nothing into the request
        Assert.Equal(0x5A, _memory.ReadU8(Buf1 + 100));
        lock (_irqs) Assert.Equal([BlockHost.Irq], _irqs);

        Request(0, OpWrite, 0, (Buf1, 512));
        Assert.Equal(-5, host.Submit((long)Req)); // a failing device is EIO
        Assert.Contains(_log, l => l.Contains("broken disk"));
    }

    [Fact]
    public async Task BlockServicesBelongToOneMachineAndItsPrimaryCpu()
    {
        using var disk = new MemoryBlockDevice(1 << 20);
        var services = new KernelHostServices();
        var other = new KernelHostServices();
        Create(disk).RegisterServices(services);
        Create().RegisterServices(other);
        Assert.Null(services.For("rulidot_blk", 1));
        var resolve = services.For("rulidot_blk", 0);
        Assert.NotNull(resolve);
        Assert.Throws<MissingMethodException>(() => resolve("Close"));
        byte[] info = new byte[16];
        Assert.Equal(0, Assert.IsType<Func<int, Span<byte>, int>>(resolve("Info"))(0, info));
        Assert.Equal(-19, Assert.IsType<Func<int, Span<byte>, int>>(other.For("rulidot_blk", 0)!("Info"))(0, info));
        _memory.Write(Buf1, Enumerable.Repeat((byte)0xC3, 512).ToArray());
        Request(0, OpWrite, 2, (Buf1, 512));
        Assert.Equal(0, Assert.IsType<Func<long, int>>(resolve("Submit"))((long)Req));
        Assert.Equal(default, Assert.IsType<Func<(long, int)>>(resolve("Reap"))());
        byte[] written = new byte[512];
        await disk.ReadAsync(1024, written, TestContext.Current.CancellationToken);
        Assert.All(written, b => Assert.Equal(0xC3, b));
    }

    public void Dispose() => _memory.Dispose();
}
