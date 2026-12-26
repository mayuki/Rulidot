using Rulidot.Kernel.Modules.Virtio;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotVirtioDriverTests
{
    private const long Version1 = 1L << 32;
    private const long Device = 0x1000, Queues = 0x2000, Info = 0x3000;

    // Check every Linux delegate against the same ABI as the linker. The two CPU instances
    // share these simulated Linux objects, but only the primary has a host binding.
    private sealed class Transport
    {
        public readonly List<string> Log = [];
        public readonly Dictionary<int, int> Ids = new() { [0] = 16 };
        public readonly Dictionary<int, int> QueueSizes = new() { [0] = 256, [1] = 16 };
        public readonly Dictionary<int, long> Slots = [];
        public readonly List<long> Live = [];
        public HashSet<int> Unnamed = [];
        public long PlatformResult = 0x100;
        public bool NoMemory, NoRing;
        public int RegisterError, RequestError, QueueSetError, SetFeaturesError, Status;
        public long Offered = Version1 | 1;
        public byte[] Config = [1, 2, 3, 4];

        public RulidotVirtioDriver Bind(bool primary = true)
        {
            var driver = VirtioProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["platform"] = new Func<int, int, long>((index, bits) =>
                {
                    Log.Add($"platform {index} {bits}");
                    return PlatformResult;
                }),
                ["unplatform"] = new Action<long>(platform => Log.Add($"unplatform {platform:x}")),
                ["create"] = new Func<long, int, int, long>((platform, index, id) =>
                {
                    Log.Add($"create {platform:x} {index} {id}");
                    return NoMemory ? 0 : Device + index;
                }),
                ["register_device"] = new Func<long, int>(device =>
                {
                    Log.Add($"register {device:x}");
                    return RegisterError;
                }),
                ["put"] = new Action<long>(device => Log.Add($"put {device:x}")),
                ["report"] = new Action<int, int, int>((index, id, error) => Log.Add($"report {index} {id} {error}")),
                ["request"] = new Func<long, int>(device =>
                {
                    Log.Add($"request {device:x}");
                    return RequestError;
                }),
                ["unrequest"] = new Action<long>(device => Log.Add($"unrequest {device:x}")),
                ["queue_named"] = new Func<long, int, int>((info, slot) => info == Info && !Unnamed.Contains(slot) ? 1 : 0),
                ["queue_none"] = new Action<long, int>((queues, slot) =>
                {
                    Assert.Equal(Queues, queues);
                    Slots[slot] = 0;
                }),
                ["queue_create"] = new Func<long, long, long, int, int, int, long>((device, queues, info, slot, index, size) =>
                {
                    Assert.Equal((Queues, Info), (queues, info));
                    Log.Add($"queue {slot} {index} {size}");
                    if (NoRing) return Slots[slot] = 0;
                    long queue = 0x4000 + index;
                    Live.Add(queue);
                    return Slots[slot] = queue;
                }),
                // Linux may give a ring fewer entries than the host allows.
                ["queue_size"] = new Func<long, int>(queue => QueueSizes[(int)(queue - 0x4000)] / 2),
                ["queue_desc"] = new Func<long, long>(queue => queue << 8),
                ["queue_avail"] = new Func<long, long>(queue => (queue << 8) + 1),
                ["queue_used"] = new Func<long, long>(queue => (queue << 8) + 2),
                ["queue_first"] = new Func<long, long>(_ => Live.Count == 0 ? 0 : Live[0]),
                ["queue_index"] = new Func<long, int>(queue => (int)(queue - 0x4000)),
                ["queue_delete"] = new Action<long>(queue =>
                {
                    Assert.True(Live.Remove(queue));
                    Log.Add($"delete {queue - 0x4000}");
                }),
                ["defer"] = new Func<long, int, int>((device, queue) =>
                {
                    Log.Add($"defer {device:x} {queue}");
                    return queue < 64 ? 1 : 0;
                }),
                ["config_changed"] = new Action<long>(device => Log.Add($"config {device:x}")),
                ["rings"] = new Func<long, int, int>((device, irq) =>
                {
                    Log.Add($"rings {device:x} {irq}");
                    return 1;
                }),
            };
            Delegate Resolve(string name) => exports[name[(VirtioProvider.ImportModule.Length + 1)..]];
            VirtioProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Host);
            return driver;
        }

        internal Delegate Host(string name) => name switch
        {
            "Init" => new Func<int, int>(index => Ids.GetValueOrDefault(index)),
            "Features" => new Func<int, long>(_ => Offered),
            "SetFeatures" => new Func<int, long, int>((device, features) =>
            {
                Log.Add($"features {device} {features:x}");
                return SetFeaturesError;
            }),
            "ReadConfig" => new Action<int, int, Span<byte>>((_, offset, destination) => Config.AsSpan(offset, destination.Length).CopyTo(destination)),
            "WriteConfig" => new Action<int, int, ReadOnlySpan<byte>>((_, offset, data) => data.CopyTo(Config.AsSpan(offset))),
            "Status" => new Action<int, int>((device, status) => Log.Add($"status {device} {status}")),
            "QueueMax" => new Func<int, int, int>((_, queue) => QueueSizes.GetValueOrDefault(queue)),
            "QueueSet" => new Func<int, int, int, long, long, long, int>((device, queue, size, desc, avail, used) =>
            {
                Log.Add(size == 0 ? $"unset {device} {queue}" : $"set {device} {queue} {size} {desc:x} {avail:x} {used:x}");
                return size == 0 ? 0 : QueueSetError;
            }),
            "Notify" => new Action<int, int>((device, queue) => Log.Add($"notify {device} {queue}")),
            "Interrupt" => new Func<int, int>(device =>
            {
                Log.Add($"interrupt {device}");
                return Status;
            }),
            _ => throw new MissingMethodException(name),
        };
    }

    [Theory]
    [InlineData(-16L, false, 0, "platform 0 64,report 0 16 -16")]
    [InlineData(0L, false, 0, "platform 0 64,report 0 16 -12")]
    [InlineData(0x100L, true, 0, "platform 0 64,create 100 0 16,unplatform 100,report 0 16 -12")]
    [InlineData(0x100L, false, -17, "platform 0 64,create 100 0 16,register 1000,put 1000,unplatform 100,report 0 16 -17")]
    [InlineData(0x100L, false, 0, "platform 0 64,create 100 0 16,register 1000,report 0 16 0")]
    public void InitUnwindsOnlyAcquiredResources(long platform, bool noMemory, int register, string log)
    {
        var t = new Transport { PlatformResult = platform, NoMemory = noMemory, RegisterError = register };
        Assert.Equal(log.EndsWith(" 0", StringComparison.Ordinal) ? 1 : 0, t.Bind().Init(8));
        Assert.Equal(log, string.Join(',', t.Log));
    }

    [Fact]
    public void InitTakesTheHostsDevicesInOrderUpToTheFirstGapOrTheLimit()
    {
        var t = new Transport();
        t.Ids[1] = 0x524c0001;
        t.Ids[2] = 5;
        t.Ids[4] = 16; // past a gap
        Assert.Equal(3, t.Bind().Init(8));
        Assert.Equal(["report 0 16 0", "report 1 1380712449 0", "report 2 5 0"], t.Log.Where(l => l.StartsWith("report", StringComparison.Ordinal)));
        t.Log.Clear();
        Assert.Equal(2, t.Bind().Init(2));
        Assert.Equal(2, t.Log.Count(l => l.StartsWith("register", StringComparison.Ordinal)));
    }

    [Fact]
    public void AHostWithoutDevicesNeedsNoLinuxCallsAndRestoreUsesFreshServices()
    {
        var driver = VirtioProvider.Open();
        var transport = new Transport();
        transport.Ids.Clear();
        driver.BindHostServices(transport.Host);
        Assert.Equal(0, driver.Init(8)); // no exports are bound
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Features(0));
        Assert.Throws<InvalidOperationException>(() => transport.Bind(primary: false).Notify(Device, 0, 0, 0));
        var restored = transport.Bind();
        Assert.Equal(Version1 | 1, restored.Features(0));
        Assert.Equal(1, restored.Notify(Device, 0, 1, 0));
        Assert.Equal(["notify 0 1"], transport.Log);
    }

    [Fact]
    public void OnlyModernDevicesWhoseHostTakesTheFeaturesAreAccepted()
    {
        var t = new Transport();
        var driver = t.Bind();
        Assert.Equal(-22, driver.Accept(0, 1));
        Assert.Empty(t.Log);
        Assert.Equal(0, driver.Accept(0, Version1 | 1));
        t.SetFeaturesError = -19;
        Assert.Equal(-22, driver.Accept(1, Version1));
        Assert.Equal(["features 0 100000001", "features 1 100000000"], t.Log);
        driver.Status(0, 3);
        driver.Status(0, 0);
        Assert.Equal(["status 0 3", "status 0 0"], t.Log[2..]);
    }

    [Fact]
    public unsafe void ConfigChecksTheFullMemory64AddressAndBorrowsKernelMemory()
    {
        var t = new Transport();
        var driver = t.Bind();
        byte[] memory = new byte[16];
        fixed (byte* ptr = memory)
        {
            Assert.Throws<InvalidOperationException>(() => driver.Config(0, 0, 8, 2, 0)); // not attached
            driver.Attach((nint)ptr, (ulong)memory.Length);
            Assert.Throws<InvalidOperationException>(() => driver.Config(0, 0, (1L << 32) + 8, 2, 0));
            Assert.Throws<InvalidOperationException>(() => driver.Config(0, 0, 15, 2, 0)); // one byte left
            Assert.Throws<InvalidOperationException>(() => driver.Config(0, 0, 0, 2, 1)); // a null buffer
            Assert.Equal(-22, driver.Config(0, -1, 8, 2, 0));
            Assert.Equal(-22, driver.Config(0, 0, 8, 0, 0));
            Assert.Equal(new byte[16], memory);
            Assert.Equal(0, driver.Config(0, 1, 8, 3, 0));
            Assert.Equal([2, 3, 4], memory[8..11]);
            memory[14] = 9;
            memory[15] = 8;
            Assert.Equal(0, driver.Config(0, 2, 14, 2, 1));
            Assert.Equal([1, 2, 9, 8], t.Config);
            driver.Close();
            Assert.Throws<InvalidOperationException>(() => driver.Config(0, 0, 8, 2, 0));
        }
    }

    [Fact]
    public void QueuesWithANameAreNumberedInOrderAndTheHostGetsTheRingsLinuxMade()
    {
        var t = new Transport { Unnamed = [1] };
        var driver = t.Bind();
        Assert.Equal(0, driver.FindQueues(Device, 3, 3, Queues, Info));
        Assert.Equal(
        [
            "request 1000",
            "queue 0 0 256", "set 3 0 128 400000 400001 400002",
            "queue 2 1 16", "set 3 1 8 400100 400101 400102",
        ], t.Log);
        Assert.Equal((0x4000L, 0L, 0x4001L), (t.Slots[0], t.Slots[1], t.Slots[2]));
        t.Log.Clear();
        driver.DeleteQueues(Device, 3);
        // The host forgets a ring before Linux frees it. The interrupt goes last.
        Assert.Equal(["unset 3 0", "delete 0", "unset 3 1", "delete 1", "unrequest 1000"], t.Log);
        Assert.Empty(t.Live);
    }

    [Theory]
    [InlineData("irq", -16, "request 1000")]
    [InlineData("queue", -2, "request 1000,queue 0 0 256,set 3 0 128 400000 400001 400002,queue 1 1 16,set 3 1 8 400100 400101 400102,unset 3 0,delete 0,unset 3 1,delete 1,unrequest 1000")]
    [InlineData("ring", -12, "request 1000,queue 0 0 256,unrequest 1000")]
    [InlineData("host", -22, "request 1000,queue 0 0 256,set 3 0 128 400000 400001 400002,delete 0,unrequest 1000")]
    public void AFailedQueueTakesDownWhatWasMade(string failure, int error, string log)
    {
        var t = new Transport();
        switch (failure)
        {
            case "irq": t.RequestError = error; break;
            case "ring": t.NoRing = true; break;
            case "host": t.QueueSetError = error; break;
        }
        // The driver asks for a third queue, which the host does not have.
        Assert.Equal(error, t.Bind().FindQueues(Device, 3, failure == "queue" ? 3 : 1, Queues, Info));
        Assert.Equal(log, string.Join(',', t.Log));
        Assert.Empty(t.Live);
        if (failure is "ring" or "host") Assert.Equal(0, t.Slots[0]);
    }

    [Fact]
    public void SecondaryLeavesItsNotificationsForThePrimarysInterrupt()
    {
        var t = new Transport();
        var primary = t.Bind();
        var secondary = t.Bind(primary: false);
        Assert.Equal(1, secondary.Notify(Device, 2, 1, 1));
        Assert.Equal(0, secondary.Notify(Device, 2, 64, 3));
        Assert.Equal(1, primary.Notify(Device, 2, 0, 0));
        Assert.Equal(["defer 1000 1", "defer 1000 64", "notify 2 0"], t.Log);

        // The pending notifications go first, lowest queue first. Nothing else is claimed.
        t.Log.Clear();
        Assert.Equal(1, primary.Interrupt(Device, 2, 10, 0b1010 | (1L << 63)));
        Assert.Equal(["notify 2 1", "notify 2 3", "notify 2 63", "interrupt 2"], t.Log);
        t.Log.Clear();
        Assert.Equal(0, primary.Interrupt(Device, 2, 10, 0)); // another device's interrupt
        Assert.Equal(["interrupt 2"], t.Log);

        t.Log.Clear();
        t.Status = 1;
        Assert.Equal(1, primary.Interrupt(Device, 2, 10, 0));
        t.Status = 2;
        Assert.Equal(1, primary.Interrupt(Device, 2, 10, 0));
        t.Status = 3;
        Assert.Equal(1, primary.Interrupt(Device, 2, 10, 0));
        Assert.Equal(
        [
            "interrupt 2", "rings 1000 10",
            "interrupt 2", "config 1000",
            "interrupt 2", "config 1000", "rings 1000 10",
        ], t.Log);
        Assert.Throws<InvalidOperationException>(() => secondary.Interrupt(Device, 2, 10, 0));
    }
}
