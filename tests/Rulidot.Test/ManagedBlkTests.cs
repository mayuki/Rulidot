using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

public class ManagedBlkTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> Run(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-ec", BootedMachine.Script(command)],
            new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        return result.StandardOutput;
    }

    /// <summary>
    /// A disk in memory that a snapshot can keep. A deferred one completes each request on another thread,
    /// so the request ends with the block interrupt.
    /// </summary>
    private sealed class TestDisk(string name, int capacity, bool deferred) : IBlockDevice, ISnapshotBlockDevice
    {
        private readonly byte[] _content = new byte[capacity];
        private readonly Lock _lock = new();
        private long _generation;
        private bool _sealed = true;
        public long Deferred, Discards;

        public long Capacity => _content.Length;
        public bool IsReadOnly => false;
        public BlockDeviceFeatures Features => deferred ? BlockDeviceFeatures.Flush | BlockDeviceFeatures.Discard : BlockDeviceFeatures.None;

        public async ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Later();
            lock (_lock) _content.AsSpan((int)offset, buffer.Length).CopyTo(buffer.Span);
        }

        public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Later();
            lock (_lock) buffer.Span.CopyTo(Changed().AsSpan((int)offset));
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken = default) => await Later();

        public async ValueTask DiscardAsync(long offset, long length, CancellationToken cancellationToken = default)
        {
            await Later();
            Interlocked.Increment(ref Discards);
            lock (_lock) Changed().AsSpan((int)offset, (int)length).Clear();
        }

        private async ValueTask Later()
        {
            if (!deferred) return;
            Interlocked.Increment(ref Deferred);
            await Task.Yield();
        }

        private byte[] Changed()
        {
            if (_sealed) (_sealed, _generation) = (false, _generation + 1);
            return _content;
        }

        public DiskSnapshotState GetSnapshotState()
        {
            lock (_lock) return new DiskSnapshotState(name, $"test {name} size={Capacity}", _generation);
        }

        public DiskSnapshotState Seal()
        {
            lock (_lock) _sealed = true;
            return GetSnapshotState();
        }

        public void Dispose() { }
    }

    private const string Fill = """
        for d in wda wdb; do
          (
            dd if=/dev/urandom of=/tmp/$d bs=64k count=48 2>/dev/null
            dd if=/tmp/$d of=/dev/$d bs=64k 2>/dev/null
            dd if=/tmp/$d of=/dev/$d bs=4k seek=1024 count=256 conv=notrunc 2>/dev/null
          ) &
        done
        wait
        sync
        """;

    private const string Check = """
        echo 3 > /proc/sys/vm/drop_caches
        for d in wda wdb; do
          (dd if=/dev/$d bs=64k count=48 2>/dev/null | cmp - /tmp/$d) &
          (dd if=/dev/$d bs=4k skip=1024 count=256 2>/dev/null | cmp -n 1048576 - /tmp/$d) &
          wait
        done
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DisksServeEveryCpuAtOnceAndWithTheInterruptAndAfterRestore(int cpus)
    {
        var options = new LinuxMachineOptions { Cpus = cpus, MemoryMiB = 128 };
        using var direct = new TestDisk("direct", 8 << 20, deferred: false);
        using var deferred = new TestDisk("deferred", 8 << 20, deferred: true);
        KernelSnapshot snapshot;
        await using (var machine = LinuxMachine.Create(options with { Disks = [direct, deferred] }))
        {
            await machine.StartAsync(Token);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
            string said = await Run(machine, $$"""
                grep -F 'rulidot-blk' /proc/interrupts > /dev/null
                grep -F 'rulidot-blk' /proc/devices > /dev/null
                test "$(cat /sys/block/wda/size)" = 16384
                test "$(cat /sys/block/wda/queue/discard_max_bytes)" = 0
                test "$(cat /sys/block/wdb/queue/discard_max_bytes)" != 0
                dmesg | grep -F 'rulidot-blk: wd'
                {{Fill}}
                {{Check}}
                """);
            Assert.Contains("rulidot-blk: wda: 8 MiB\n", said);
            Assert.Contains("rulidot-blk: wdb: 8 MiB, flush, discard\n", said);
            Assert.Equal(cpus, machine.CpusStarted);
            Assert.Equal(0, Interlocked.Read(ref direct.Deferred));
            Assert.True(Interlocked.Read(ref deferred.Deferred) > 16, $"{deferred.Deferred} deferred requests");
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        // The restored kernel has its disks and requests in its memory. The driver gets fresh bindings and no Init.
        long before = Interlocked.Read(ref deferred.Deferred);
        await using var restored = LinuxMachine.Create(options with { Disks = [direct, deferred], Restore = snapshot });
        await restored.StartAsync(Token);
        await Run(restored, $$"""
            {{Check}}
            {{Fill}}
            {{Check}}
            busybox blkdiscard /dev/wdb
            test "$(head -c 1048576 /dev/wdb | tr -d '\0' | wc -c)" = 0
            """);
        Assert.True(Interlocked.Read(ref deferred.Deferred) > before);
        Assert.True(Interlocked.Read(ref deferred.Discards) > 0);
    }
}
