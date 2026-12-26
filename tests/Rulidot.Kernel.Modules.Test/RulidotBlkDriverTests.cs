using System.Buffers.Binary;
using Rulidot.Kernel.Modules.Blk;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotBlkDriverTests
{
    // Check every Linux delegate against the same ABI as the linker. The two CPU instances share
    // this simulated kernel's list and disks, but only the primary has a host binding.
    private sealed class Kernel
    {
        public readonly List<(long Size, int Flags, int BlockSize)> Disks = [];
        public readonly Dictionary<long, int> Pending = [];
        public readonly Queue<(long Request, int Status)> Done = new();
        public readonly List<long> Submitted = [], Waiting = [];
        public readonly List<(long Request, int Status)> Ended = [];
        public readonly List<string> Calls = [];
        public int Kicks, IrqDepth, MajorError, RequestError, TagsError, DiskError, AddError;
        public bool NoMemory;

        public RulidotBlkDriver Bind(bool primary = true)
        {
            var driver = BlkProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["register_major"] = new Func<int>(() => MajorError != 0 ? MajorError : 254),
                ["unregister_major"] = new Action<int>(major => Calls.Add($"unregister {major}")),
                ["request"] = new Func<int>(() => RequestError),
                ["unrequest"] = new Action(() => Calls.Add("unrequest")),
                ["alloc"] = new Func<int, int, long>((index, depth) =>
                {
                    Assert.Equal(32, depth);
                    return NoMemory ? 0 : 100 + index;
                }),
                ["release"] = new Action<long>(disk => Calls.Add($"release {disk}")),
                ["alloc_tags"] = new Func<long, int>(_ => TagsError),
                ["free_tags"] = new Action<long>(disk => Calls.Add($"free_tags {disk}")),
                ["alloc_disk"] = new Func<long, int, int, int>((disk, blockSize, flags) =>
                {
                    if (DiskError == 0) Calls.Add($"alloc_disk {disk} {blockSize} {flags}");
                    return DiskError;
                }),
                ["put_disk"] = new Action<long>(disk => Calls.Add($"put_disk {disk}")),
                ["add_disk"] = new Func<long, int, long, int, int>((disk, major, size, flags) =>
                {
                    if (AddError == 0) Calls.Add($"add_disk {disk} {major} {size} {flags}");
                    return AddError;
                }),
                ["end"] = new Action<long, int>((request, status) => Ended.Add((request, status))),
                ["enqueue"] = new Action<long>(Waiting.Add),
                ["dequeue"] = new Func<long>(() =>
                {
                    Assert.True(IrqDepth > 0, "The list is taken with interrupts off");
                    if (Waiting.Count == 0) return 0;
                    long request = Waiting[0];
                    Waiting.RemoveAt(0);
                    return request;
                }),
                ["waiting"] = new Func<int>(() => Waiting.Count != 0 ? 1 : 0),
                ["kick"] = new Action(() => Kicks++),
                ["irq_save"] = new Func<long>(() => IrqDepth++),
                ["irq_restore"] = new Action<long>(flags => Assert.Equal(--IrqDepth, flags)),
            };
            Delegate Resolve(string name) => exports[name[(BlkProvider.ImportModule.Length + 1)..]];
            BlkProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Host);
            return driver;
        }

        internal Delegate Host(string name) => name switch
        {
            "Info" => new Func<int, Span<byte>, int>((index, info) =>
            {
                Assert.Equal(RulidotBlkDriver.InfoSize, info.Length);
                Assert.False(info.ContainsAnyExcept((byte)0));
                if (index >= Disks.Count) return -19;
                BinaryPrimitives.WriteInt64LittleEndian(info, Disks[index].Size);
                BinaryPrimitives.WriteInt32LittleEndian(info[8..], Disks[index].Flags);
                BinaryPrimitives.WriteInt32LittleEndian(info[12..], Disks[index].BlockSize);
                return 0;
            }),
            "Submit" => new Func<long, int>(request =>
            {
                Submitted.Add(request);
                return Pending.GetValueOrDefault(request);
            }),
            "Reap" => new Func<(long, int)>(() => Done.TryDequeue(out var done) ? done : default),
            _ => throw new MissingMethodException(name),
        };
    }

    [Fact]
    public void InitAddsTheHostsDisksInOrderAndSkipsEmptySlots()
    {
        var k = new Kernel();
        k.Disks.AddRange([(3 << 20, 1, 0), (0, 0, 0), (1L << 33, 6, 4096)]);
        Assert.Equal(0, k.Bind().Init(16));
        Assert.Equal(
        [
            "alloc_disk 100 512 1", "add_disk 100 254 3145728 1",
            "alloc_disk 102 4096 6", "add_disk 102 254 8589934592 6",
        ], k.Calls);
    }

    [Fact]
    public void InitStopsAtTheLimitAndReturnsRegistrationErrors()
    {
        var k = new Kernel();
        k.Disks.AddRange([(512, 0, 512), (512, 0, 512), (512, 0, 512)]);
        Assert.Equal(0, k.Bind().Init(2));
        Assert.Equal(2, k.Calls.Count(c => c.StartsWith("add_disk", StringComparison.Ordinal)));

        k = new Kernel { MajorError = -16 };
        Assert.Equal(-16, k.Bind().Init(16));
        Assert.Empty(k.Calls);

        k = new Kernel { RequestError = -12 };
        k.Disks.Add((512, 0, 512));
        Assert.Equal(-12, k.Bind().Init(16));
        Assert.Equal(["unregister 254"], k.Calls);
    }

    [Theory]
    [InlineData(true, 0, 0, 0, "")]
    [InlineData(false, -12, 0, 0, "release 100")]
    [InlineData(false, 0, -22, 0, "free_tags 100,release 100")]
    [InlineData(false, 0, 0, -17, "alloc_disk 100 512 0,put_disk 100,free_tags 100,release 100")]
    public void ADiskThatLinuxRefusesReleasesOnlyWhatItAcquiredAndLeavesTheOthers(bool noMemory, int tags, int disk, int add, string calls)
    {
        var k = new Kernel { NoMemory = noMemory, TagsError = tags, DiskError = disk, AddError = add };
        k.Disks.Add((512, 0, 512));
        Assert.Equal(0, k.Bind().Init(16));
        Assert.Equal(calls, string.Join(',', k.Calls));
    }

    [Fact]
    public void ARequestEndsAtOnceOrWithTheInterrupt()
    {
        var k = new Kernel();
        var driver = k.Bind();
        k.Pending[2] = 1;
        k.Pending[3] = -30;
        foreach (long request in (long[])[1, 2, 3]) driver.Queue(request, -1);
        Assert.Equal([1L, 2L, 3L], k.Submitted);
        Assert.Equal([(1L, 0), (3L, -30)], k.Ended);
        Assert.Equal(0, driver.Interrupt()); // not ours
        k.Done.Enqueue((2, -5));
        Assert.Equal(1, driver.Interrupt());
        Assert.Equal((2L, -5), k.Ended[^1]);
        Assert.Equal(0, k.Kicks);
        Assert.Equal(0, k.IrqDepth);
    }

    [Fact]
    public void AnotherCpuDefersToThePrimaryWhichSubmitsInOrder()
    {
        var k = new Kernel();
        var primary = k.Bind();
        var secondary = k.Bind(primary: false);
        secondary.Queue(1, 1);
        secondary.Queue(2, 3);
        Assert.Equal(2, k.Kicks);
        Assert.Empty(k.Submitted);
        // CPU 0 submits its own request behind those that wait.
        k.Pending[2] = 1;
        primary.Queue(3, 0);
        Assert.Equal([1L, 2L, 3L], k.Submitted);
        Assert.Equal([(1L, 0), (3L, 0)], k.Ended);
        secondary.Queue(4, 1);
        k.Done.Enqueue((2, 0));
        Assert.Equal(1, primary.Interrupt());
        Assert.Equal([1L, 2L, 3L, 4L], k.Submitted);
        Assert.Equal([(1L, 0), (3L, 0), (4L, 0), (2L, 0)], k.Ended);
        secondary.Queue(5, 1);
        Assert.Equal(1, primary.Interrupt()); // raised by the other CPU alone
        Assert.Equal(5, k.Submitted[^1]);
        Assert.Empty(k.Waiting);
        Assert.Equal(0, k.IrqDepth);
    }

    [Fact]
    public void OnlyThePrimaryReachesTheHostAndRestoreUsesFreshServices()
    {
        var k = new Kernel();
        var secondary = k.Bind(primary: false);
        Assert.Throws<InvalidOperationException>(() => secondary.Queue(1, 0));
        Assert.Throws<InvalidOperationException>(() => secondary.Interrupt());
        var driver = k.Bind();
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Queue(1, -1));
        // A restored kernel has its disks and runs no Init.
        var restored = k.Bind();
        restored.Queue(7, -1);
        Assert.Equal([(7L, 0)], k.Ended);
        Assert.Empty(k.Calls);
    }
}
