using System.Buffers.Binary;
using Rulidot.Kernel.Modules.Bt;

namespace Rulidot.Kernel.Modules.Test;

public sealed unsafe class RulidotBtDriverTests : IDisposable
{
    // struct link of rulidot_bt.c lives at this address. Each skb is the address of its data,
    // with its length in the four bytes before it.
    private const int Link = 64, MemorySize = 1 << 20;
    private const int Change = 4, Room = 2;

    private readonly byte* _memory = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(MemorySize);
    private int _next = 4096;

    public void Dispose() => System.Runtime.InteropServices.NativeMemory.Free(_memory);

    private Span<byte> Memory => new(_memory, MemorySize);
    private long Registered => BinaryPrimitives.ReadInt64LittleEndian(Memory[Link..]);
    private long Device => BinaryPrimitives.ReadInt64LittleEndian(Memory[(Link + 8)..]);
    private int Id => BinaryPrimitives.ReadInt32LittleEndian(Memory[(Link + 16)..]);
    private int HostId => BinaryPrimitives.ReadInt32LittleEndian(Memory[(Link + 20)..]);
    private int TxFull => BinaryPrimitives.ReadInt32LittleEndian(Memory[(Link + 24)..]);

    private long Skb(ReadOnlySpan<byte> data)
    {
        int address = _next + 4;
        BinaryPrimitives.WriteInt32LittleEndian(Memory[_next..], data.Length);
        data.CopyTo(Memory[address..]);
        _next = (address + data.Length + 7) & ~7;
        return address;
    }

    // The simulated Linux side. Queue and state changes must happen under the lock.
    private sealed class Kernel(RulidotBtDriverTests test)
    {
        public readonly List<long> Tx = [];
        public readonly List<string> Log = [];
        public readonly List<int> RxDelays = [];
        public readonly List<byte[]> Delivered = [];
        public int Locks, Attaches, Kicks, Dropped, RxErrors, Sent, SendErrors;
        public int PrepareError, RequestError, RegisterError;
        public bool NoMemory, NoDevice;
        private int _depth;
        private long _nextDevice = 0x1000;

        private void Locked() => Assert.Equal(1, _depth);
        private void Unlocked() => Assert.Equal(0, _depth);

        public RulidotBtDriver Bind(Func<string, Delegate>? host)
        {
            var driver = BtProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["lock"] = new Action(() => { Unlocked(); _depth++; Locks++; }),
                ["unlock"] = new Action(() => { Locked(); _depth--; }),
                ["prepare"] = new Func<int>(() => { Log.Add("prepare"); return PrepareError; }),
                ["release"] = new Action(() => Log.Add("release")),
                ["request"] = new Func<int>(() => { Log.Add("request"); return RequestError; }),
                ["queue_attach"] = new Action(() => Attaches++),
                ["queue_rx"] = new Action<int>(RxDelays.Add),
                ["kick"] = new Action(() => { Locked(); Kicks++; }),
                ["create"] = new Func<int, int, long>((id, bus) =>
                {
                    Unlocked();
                    if (NoDevice) return 0;
                    Log.Add($"create {id} bus {bus}");
                    return _nextDevice += 0x100;
                }),
                ["register_dev"] = new Func<long, int>(hdev =>
                {
                    Unlocked();
                    // The power-on work may send at once: the device is current by now.
                    Assert.Equal(hdev, test.Device);
                    Assert.NotEqual(0, test.Id);
                    Log.Add($"register {hdev:x}");
                    return RegisterError;
                }),
                ["unregister_dev"] = new Action<long>(hdev =>
                {
                    Unlocked();
                    Assert.Equal(0, test.Device);
                    Assert.Equal(0, test.Registered);
                    Log.Add($"unregister {hdev:x}");
                }),
                ["free_dev"] = new Action<long>(hdev => { Unlocked(); Log.Add($"free {hdev:x}"); }),
                ["enqueue"] = new Action<long>(skb => { Locked(); Tx.Add(skb); }),
                ["peek"] = new Func<long>(() => { Locked(); return Tx.Count == 0 ? 0 : Tx[0]; }),
                ["sent"] = new Action<long, long, int>((hdev, skb, error) =>
                {
                    Locked();
                    Assert.Equal(test.Device, hdev);
                    Assert.Equal(Tx[0], skb);
                    Tx.RemoveAt(0);
                    if (error == 0) Sent++;
                    else SendErrors++;
                }),
                ["purge"] = new Action(() => { Locked(); Log.Add($"purge {Tx.Count}"); Tx.Clear(); }),
                ["alloc"] = new Func<int, long>(length => { Locked(); return NoMemory ? 0 : test.Skb(new byte[length]); }),
                ["data"] = new Func<long, long>(skb => skb),
                ["length"] = new Func<long, int>(skb => BinaryPrimitives.ReadInt32LittleEndian(test.Memory[(int)(skb - 4)..])),
                ["drop"] = new Action<long>(_ => Dropped++),
                ["deliver"] = new Action<long, long>((hdev, skb) =>
                {
                    Locked();
                    Assert.Equal(test.Device, hdev);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(test.Memory[(int)(skb - 4)..]);
                    Delivered.Add(test.Memory.Slice((int)skb, length).ToArray());
                }),
                ["rx_error"] = new Action<long>(hdev => { Locked(); Assert.Equal(test.Device, hdev); RxErrors++; }),
            };
            Delegate Resolve(string name) => exports[name[(BtProvider.ImportModule.Length + 1)..]];
            BtProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (host is not null) driver.BindHostServices(host);
            driver.Attach((nint)test._memory, MemorySize);
            return driver;
        }
    }

    // The simulated host: one attached controller by id, and the events its status read clears.
    private sealed class Host
    {
        public readonly Queue<byte[]> FromController = new();
        public readonly List<byte[]> Sent = [];
        public readonly List<string> Calls = [];
        public int Available = 1, Id, Events, Bus = 1, SendResult;

        public Delegate Resolve(string name) => name switch
        {
            "Init" => new Func<int>(() => Available),
            "Status" => new Func<int>(() =>
            {
                int status = Id << 16 | Events;
                Events = 0;
                return status;
            }),
            "Info" => new Func<int, int>(id => id == Id && id != 0 ? Bus : -19),
            "Open" => new Func<int, int>(id => { Calls.Add($"open {id}"); return id == Id ? 0 : -19; }),
            "Close" => new Action<int>(id => Calls.Add($"close {id}")),
            "Send" => new Func<int, ReadOnlySpan<byte>, int>((id, packet) =>
            {
                if (id != Id) return -19;
                if (SendResult == 0) Sent.Add(packet.ToArray());
                return SendResult;
            }),
            "RxLength" => new Func<int, int>(id => id == Id && FromController.TryPeek(out byte[]? packet) ? packet.Length : 0),
            "Receive" => new Func<int, Span<byte>, int>((id, destination) =>
            {
                if (id != Id || !FromController.TryDequeue(out byte[]? packet)) return 0;
                if (destination.Length >= packet.Length) packet.CopyTo(destination);
                return packet.Length;
            }),
            _ => throw new MissingMethodException(name),
        };
    }

    private (Kernel Linux, Host Host, RulidotBtDriver Driver) Attached(int id = 5)
    {
        var linux = new Kernel(this);
        var host = new Host { Id = id, Events = Change };
        var driver = linux.Bind(host.Resolve);
        Assert.Equal(0, driver.Init());
        driver.Follow(Link);
        Assert.Equal(id, Id);
        Assert.NotEqual(0, Registered);
        Assert.Equal(Registered, Device);
        linux.Log.Clear();
        return (linux, host, driver);
    }

    [Theory]
    [InlineData(0, 0, 0, -19, "")]
    [InlineData(-19, 0, 0, -19, "")]
    [InlineData(1, -12, 0, -12, "prepare")]
    [InlineData(1, 0, -16, -16, "prepare,request,release")]
    [InlineData(1, 0, 0, 0, "prepare,request")]
    public void InitNeedsTheHostDeviceAndUnwindsOnlyAcquiredResources(int available, int prepare, int request, int result, string log)
    {
        var linux = new Kernel(this) { PrepareError = prepare, RequestError = request };
        var host = new Host { Available = available };
        Assert.Equal(result, linux.Bind(host.Resolve).Init());
        Assert.Equal(log, string.Join(',', linux.Log));
        Assert.Equal(result == 0 ? 1 : 0, linux.Attaches); // A controller attached at boot.
    }

    [Fact]
    public void FollowRegistersWhatTheHostHasAttachedAndUnregistersWhatIsGone()
    {
        var linux = new Kernel(this);
        var host = new Host();
        var driver = linux.Bind(host.Resolve);
        Assert.Equal(0, driver.Init());
        driver.Follow(Link);
        Assert.Equal(["prepare", "request"], linux.Log);
        Assert.Equal((0L, 0L, 0), (Registered, Device, Id));

        (host.Id, host.Events) = (5, Change);
        driver.Service(Link, 1);
        Assert.Equal(2, linux.Attaches);
        driver.Follow(Link);
        long first = Registered;
        Assert.Equal((first, 5, 5), (Device, Id, HostId));
        Assert.Equal(["create 5 bus 1", $"register {first:x}"], linux.Log[2..]);

        // Replaced before the driver saw the detach: the old device goes and a new one comes.
        (host.Id, host.Events, host.Bus) = (6, Change, 3);
        driver.Follow(Link);
        long second = Registered;
        Assert.NotEqual(first, second);
        Assert.Equal((second, 6), (Device, Id));
        Assert.Equal(["purge 0", $"unregister {first:x}", "create 6 bus 3", $"register {second:x}"], linux.Log[4..]);

        (host.Id, host.Events) = (0, Change);
        driver.Follow(Link);
        Assert.Equal((0L, 0L, 0, 0), (Registered, Device, Id, HostId));
        Assert.Equal(["purge 0", $"unregister {second:x}"], linux.Log[8..]);
        Assert.Equal(2, linux.Attaches);
    }

    [Fact]
    public void AFailedAttachIsRetriedByTheHostsInterruptAndNotByTheWorkItems()
    {
        var linux = new Kernel(this) { RegisterError = -12 };
        var host = new Host { Id = 5, Events = Change };
        var driver = linux.Bind(host.Resolve);
        Assert.Equal(0, driver.Init());
        driver.Follow(Link);
        Assert.Equal((0L, 0L, 0, 5), (Registered, Device, Id, HostId));
        Assert.EndsWith("purge 0,free 1100", string.Join(',', linux.Log));
        Assert.Equal(1, linux.Attaches);
        driver.Service(Link, 0);
        Assert.Equal(1, linux.Attaches);
        driver.Service(Link, 1);
        Assert.Equal(2, linux.Attaches);

        linux.RegisterError = 0;
        linux.NoDevice = true; // hci_alloc_dev failed
        driver.Follow(Link);
        Assert.Equal(0, Registered);
        host.Bus = -19; // gone between the status and the question
        linux.NoDevice = false;
        int entries = linux.Log.Count;
        driver.Follow(Link);
        Assert.Equal(entries, linux.Log.Count);
    }

    [Fact]
    public void AnotherCpuQueuesForCpu0AndARefusedPacketKeepsTheOrder()
    {
        var (linux, host, primary) = Attached();
        var secondary = linux.Bind(host: null);
        long hdev = Device;
        long a = Skb([1, 3, 12, 0]), b = Skb([2, 1, 0, 1, 0, 9]), c = Skb([1, 5, 16, 0]);

        Assert.Equal(0, secondary.Transmit(Link, hdev, a, cpu: 1));
        Assert.Equal((1, 0), (linux.Kicks, host.Sent.Count));
        host.SendResult = -11;
        primary.Service(Link, 1);
        Assert.Equal(1, TxFull);
        Assert.Equal([a], linux.Tx);
        // Later packets wait behind the refused one, also on CPU 0.
        host.SendResult = 0;
        Assert.Equal(0, primary.Transmit(Link, hdev, b, cpu: 0));
        primary.Service(Link, 1);
        Assert.Equal([a, b], linux.Tx);
        Assert.Empty(host.Sent);

        host.Events = Room;
        primary.Service(Link, 1);
        Assert.Equal(0, TxFull);
        Assert.Empty(linux.Tx);
        Assert.Equal(0, primary.Transmit(Link, hdev, c, cpu: 0));
        Assert.Equal(3, linux.Sent);
        Assert.Equal(new byte[][] { [1, 3, 12, 0], [2, 1, 0, 1, 0, 9], [1, 5, 16, 0] }, host.Sent);
        Assert.Equal(1, linux.Attaches); // No change: the attach work stays idle.
    }

    [Fact]
    public void PacketsForAStaleDeviceAreRefusedAndCloseDropsOnlyItsOwnQueue()
    {
        var (linux, host, driver) = Attached();
        long hdev = Device, skb = Skb([1, 3, 12, 0]);
        // Refused, and left alone: hci_send_frame() frees the skb of a send that failed.
        Assert.Equal(-19, driver.Transmit(Link, hdev + 8, skb, cpu: 0));
        Assert.Equal(0, linux.Dropped);
        Assert.Empty(linux.Tx);

        host.SendResult = -11;
        Assert.Equal(0, driver.Transmit(Link, hdev, skb, cpu: 0));
        driver.Purge(Link, hdev + 8);
        Assert.Single(linux.Tx);
        driver.Purge(Link, hdev);
        Assert.Empty(linux.Tx);

        // The host refuses an id that is no longer attached: an error of the packet, not a wait.
        (host.SendResult, host.Events) = (0, Room);
        driver.Service(Link, 0);
        host.Id = 6;
        Assert.Equal(0, driver.Transmit(Link, hdev, skb, cpu: 0));
        Assert.Equal((1, 0), (linux.SendErrors, TxFull));

        Assert.Equal(0, driver.Up(6));
        Assert.Equal(-19, driver.Up(5));
        driver.Down(6);
        Assert.Equal(["open 6", "open 5", "close 6"], host.Calls);
    }

    [Fact]
    public void ReceiveKeepsAPacketItCannotAllocateAndCountsMalformedOnesAgainstTheBudget()
    {
        var (linux, host, driver) = Attached();
        host.FromController.Enqueue([4]);                      // too short for a packet
        host.FromController.Enqueue(new byte[1 + 4 + 65536]);  // longer than an ACL packet can be
        host.FromController.Enqueue([1, 3, 12, 0]);            // a command is not for the guest
        host.FromController.Enqueue([4, 14, 4, 1, 3, 12, 0]);
        for (int i = 0; i < 61; i++) host.FromController.Enqueue([2, 1, 0, 1, 0, (byte)i]);

        linux.NoMemory = true;
        host.Events = 1;
        driver.Service(Link, 1);
        Assert.Equal(2, linux.RxErrors);
        Assert.Equal([10], linux.RxDelays);
        Assert.Equal(63, host.FromController.Count);

        linux.NoMemory = false;
        driver.Service(Link, 0);
        Assert.Equal((3, 1), (linux.RxErrors, linux.Dropped));
        Assert.Equal(62, linux.Delivered.Count);
        Assert.Equal(new byte[] { 4, 14, 4, 1, 3, 12, 0 }, linux.Delivered[0]);
        Assert.Equal(new byte[] { 2, 1, 0, 1, 0, 60 }, linux.Delivered[^1]);
        Assert.Equal([10], linux.RxDelays);

        // A full budget leaves the rest to the work item.
        for (int i = 0; i < 65; i++) host.FromController.Enqueue([5, 1, 0, 1, 0, (byte)i]);
        driver.Service(Link, 1);
        Assert.Single(host.FromController);
        Assert.Equal([10, 0], linux.RxDelays);
        driver.Service(Link, 0);
        Assert.Empty(host.FromController);
        Assert.Equal(127, linux.Delivered.Count);
        Assert.Equal(1, linux.Attaches);
    }

    [Fact]
    public void ARestoredKernelReplacesItsDeviceEvenForTheSameId()
    {
        var (linux, host, driver) = Attached();
        long old = Registered, skb = Skb([1, 3, 12, 0]);
        host.SendResult = -11;
        Assert.Equal(0, driver.Transmit(Link, old, skb, cpu: 0));
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Service(Link, 1));

        // Fresh bindings and a host that knows nothing of the old controller. Restore does not run Init.
        var restoredHost = new Host { Id = 5 };
        var secondary = linux.Bind(host: null);
        var restored = linux.Bind(restoredHost.Resolve);
        secondary.Restored(Link);
        Assert.Equal((old, old, 0, 0), (Registered, Device, Id, TxFull));
        Assert.Empty(linux.Tx);
        Assert.Equal(2, linux.Attaches);
        // Nothing is sent or received for the stale device.
        restoredHost.FromController.Enqueue([4, 14, 4, 1, 3, 12, 0]);
        Assert.Equal(-19, restored.Transmit(Link, old, skb, cpu: 0));
        restored.Service(Link, 0);
        Assert.Empty(linux.Delivered);

        restored.Follow(Link);
        Assert.NotEqual(old, Registered);
        Assert.Equal((Registered, 5), (Device, Id));
        Assert.Equal(["purge 1", "purge 0", $"unregister {old:x}", "create 5 bus 1", $"register {Registered:x}"], linux.Log);
        Assert.Single(linux.Delivered);
    }

    [Fact]
    public void StateAndPacketsOutsideKernelMemoryAreRefused()
    {
        var (linux, host, driver) = Attached();
        Assert.Throws<InvalidOperationException>(() => driver.Service(MemorySize - 31, 1));
        Assert.Throws<InvalidOperationException>(() => driver.Follow((1L << 32) + Link));
        Assert.Throws<InvalidOperationException>(() => driver.Restored(0));
        // The lock is not taken before the state is known to be in memory.
        int locks = linux.Locks;
        Assert.Throws<InvalidOperationException>(() => driver.Purge(-8, Device));
        Assert.Equal(locks, linux.Locks);
        Assert.Empty(host.Sent);
    }
}
