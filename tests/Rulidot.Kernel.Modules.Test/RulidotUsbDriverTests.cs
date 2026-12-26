using System.Buffers.Binary;
using Rulidot.Kernel.Modules.Usb;

namespace Rulidot.Kernel.Modules.Test;

public unsafe class RulidotUsbDriverTests
{
    // Kernel addresses: struct ru_state, a root hub's buffer and the list of finished URBs.
    private const long State = 64, Buffer = 2048, Done = 4096;
    private const int Pending = 0, Inflight = 1, Cancelling = 2;
    private const int Connected = 1, Full = 2 << 1, High = 3 << 1, Super = 5 << 1, Change = 1 << 8, ResetEnded = 1 << 9;
    private const int GetPortStatus = 0xa300, SetPortFeature = 0x2303, ClearPortFeature = 0x2301, GetHubDescriptor = 0xa006,
        GetDescriptor = 0x8006;

    // Linux's side of the bindings and the host's controller. The CPUs share both, as they share
    // kernel memory, but only CPU 0 has the host.
    private sealed class Bus
    {
        public readonly byte[] Memory = GC.AllocateArray<byte>(8192, pinned: true);
        public readonly List<string> Calls = [];
        public readonly List<long>[] Lists = [[], [], []];
        public readonly Dictionary<long, int> Linked = [];
        public readonly List<(long Urb, int Status, long Done)> Finished = [];
        public readonly List<(long Urb, int Actual, int Errors)> Completed = [];
        public readonly List<int> Unknown = [];
        public int Kicks;
        public string? Fail;

        public int HostPorts = 2, Changed, SubmitError, ResetResult = 1;
        public readonly int[] Port = new int[8];
        public readonly List<long> Submitted = [];
        public readonly List<int> Cancelled = [], Resets = [];
        public readonly Queue<(int Id, int Status, int Actual, int Errors)> Completions = new();

        public static long Urb(int id) => id << 8;

        public uint Word(int slot, bool super) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Memory.AsSpan((int)State + 8 + slot * 16 + (super ? 4 : 0)));
        public uint Poll
        {
            get => BinaryPrimitives.ReadUInt32LittleEndian(Memory.AsSpan((int)State + 4));
            set => BinaryPrimitives.WriteUInt32LittleEndian(Memory.AsSpan((int)State + 4), value);
        }

        private int Call(string name)
        {
            Calls.Add(name);
            return Fail == name ? -12 : 0;
        }

        public RulidotUsbDriver Bind(bool primary = true)
        {
            var driver = UsbProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["prepare"] = new Func<int, int>(ports =>
                {
                    if (Fail != "prepare") BinaryPrimitives.WriteInt32LittleEndian(Memory.AsSpan((int)State), ports);
                    return Call("prepare");
                }),
                ["release"] = new Action(() => Call("release")),
                ["create"] = new Func<int, int>(super => Call($"create{super}")),
                ["add"] = new Func<int, int>(super => Call($"add{super}")),
                ["remove"] = new Action<int>(super => Call($"remove{super}")),
                ["put"] = new Action<int>(super => Call($"put{super}")),
                ["request"] = new Func<int>(() => Call("request")),
                ["unrequest"] = new Action(() => Call("unrequest")),
                ["watch"] = new Action(() => Call("watch")),
                ["resync"] = new Action(() => Call("resync")),
                ["kick"] = new Action(() => Kicks++),
                ["link"] = new Func<long, int>(urb =>
                {
                    if (Fail == "link") return -12;
                    Linked.Add(urb, Pending);
                    return 0;
                }),
                ["unlink"] = new Action<long>(urb => Assert.True(Linked.Remove(urb))),
                ["queue"] = new Action<long, int>((urb, list) =>
                {
                    foreach (var other in Lists) other.Remove(urb);
                    Lists[list].Add(urb);
                    Linked[urb] = list;
                }),
                ["first"] = new Func<int, long>(list => Lists[list].FirstOrDefault()),
                ["find"] = new Func<int, long>(id => Linked.ContainsKey(Urb(id)) ? Urb(id) : 0),
                ["where"] = new Func<long, int>(urb => Linked[urb]),
                ["id"] = new Func<long, int>(urb => (int)(urb >> 8)),
                ["transfer"] = new Func<long, long>(urb => urb + 8),
                ["complete"] = new Action<long, int, int>((urb, actual, errors) => Completed.Add((urb, actual, errors))),
                ["finish"] = new Action<long, int, long>((urb, status, done) =>
                {
                    Assert.True(Linked.Remove(urb));
                    foreach (var list in Lists) list.Remove(urb);
                    Finished.Add((urb, status, done));
                }),
                ["unknown"] = new Action<int>(Unknown.Add),
            };
            Delegate Resolve(string name) => exports[name[(UsbProvider.ImportModule.Length + 1)..]];
            UsbProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Host);
            fixed (byte* memory = Memory) driver.Attach((nint)memory, (ulong)Memory.Length); // pinned
            return driver;
        }

        internal Delegate Host(string name) => name switch
        {
            "Init" => new Func<int>(() => HostPorts),
            "Changed" => new Func<int>(() => Interlocked.Exchange(ref Changed, 0)),
            "Port" => new Func<int, int>(slot =>
            {
                int status = Port[slot];
                Port[slot] &= 0xff;
                return status;
            }),
            "PortOp" => new Func<int, int, int>((slot, operation) =>
            {
                Assert.Equal(1, operation);
                Resets.Add(slot);
                return ResetResult;
            }),
            "Submit" => new Func<long, int>(transfer =>
            {
                if (SubmitError != 0) return SubmitError;
                Submitted.Add(transfer - 8);
                return 0;
            }),
            "Cancel" => new Action<int>(Cancelled.Add),
            "Reap" => new Func<long, int, int>((address, max) =>
            {
                Assert.Equal(State + 136, address);
                int count = 0;
                for (; count < max && Completions.TryDequeue(out var c); count++)
                {
                    var record = Memory.AsSpan((int)address + count * 16, 16);
                    BinaryPrimitives.WriteInt32LittleEndian(record, c.Id);
                    BinaryPrimitives.WriteInt32LittleEndian(record[4..], c.Status);
                    BinaryPrimitives.WriteInt32LittleEndian(record[8..], c.Actual);
                    BinaryPrimitives.WriteInt32LittleEndian(record[12..], c.Errors);
                }
                return count;
            }),
            _ => throw new MissingMethodException(name),
        };

        // Boots the controller and brings a device on a port through the reset that enables it.
        public RulidotUsbDriver Start(int slot = 0, int speed = High)
        {
            var driver = Bind();
            Assert.Equal(0, driver.Init(State));
            Port[slot] = Connected | speed | Change;
            driver.Resync(State);
            bool super = speed == Super;
            Assert.Equal(0, driver.HubControl(State, super ? 1 : 0, SetPortFeature, 4, slot + 1, Buffer, 0, cpu: 0));
            Assert.NotEqual(0u, Word(slot, super) & 2); // enabled
            Poll = 0;
            return driver;
        }
    }

    [Theory]
    [InlineData(null, "prepare,create0,add0,create1,add1,request,watch,resync")]
    [InlineData("prepare", "prepare")]
    [InlineData("create0", "prepare,create0,release")]
    [InlineData("add0", "prepare,create0,add0,put0,release")]
    [InlineData("create1", "prepare,create0,add0,create1,remove0,put0,release")]
    [InlineData("add1", "prepare,create0,add0,create1,add1,put1,remove0,put0,release")]
    [InlineData("request", "prepare,create0,add0,create1,add1,request,remove1,put1,remove0,put0,release")]
    public void InitUnwindsOnlyWhatItAcquiredAndInReverse(string? fail, string calls)
    {
        var bus = new Bus { Fail = fail, HostPorts = 12 };
        Assert.Equal(fail is null ? 0 : -12, bus.Bind().Init(State));
        Assert.Equal(calls, string.Join(',', bus.Calls));
        if (fail is null) Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(bus.Memory.AsSpan((int)State))); // at most 8 ports
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -19)]
    [InlineData(false, 4)]
    public void AMachineWithoutUsbRegistersNothing(bool primary, int ports)
    {
        var bus = new Bus { HostPorts = ports };
        Assert.Equal(-19, bus.Bind(primary).Init(State));
        Assert.Empty(bus.Calls);
    }

    [Fact]
    public void ADeviceIsEnabledByTheResetOnItsOwnRootHub()
    {
        var bus = new Bus();
        var driver = bus.Bind();
        Assert.Equal(0, driver.Init(State));
        bus.Port[1] = Connected | High | Change;
        driver.Resync(State);
        Assert.Equal(3u, bus.Poll);
        Assert.Equal(0x0001_0001u, bus.Word(1, super: false));
        Assert.Equal(0u, bus.Word(1, super: true));
        Assert.Equal(-19, driver.Enqueue(State, Bus.Urb(1), 1, 0, 0, Done)); // not enabled yet

        Assert.Equal(1, driver.HubStatus(State, 0, Buffer));
        Assert.Equal(1 << 2, bus.Memory[Buffer]);
        Assert.Equal(0, driver.HubStatus(State, 1, Buffer));

        // The other root hub's reset ends at once without the device.
        Assert.Equal(0, driver.HubControl(State, 1, SetPortFeature, 4, 2, Buffer, 0, 0));
        Assert.Equal(0x0010_0200u, bus.Word(1, super: true));
        Assert.Empty(bus.Resets);

        Assert.Equal(0, driver.HubControl(State, 0, SetPortFeature, 4, 2, Buffer, 0, 0));
        Assert.Equal([1], bus.Resets);
        Assert.Equal(0x0011_0403u, bus.Word(1, super: false)); // connected, enabled, high speed; both changes
        Assert.Equal(0, driver.HubControl(State, 0, GetPortStatus, 0, 2, Buffer, 4, 0));
        Assert.Equal(0x0011_0403u, BinaryPrimitives.ReadUInt32LittleEndian(bus.Memory.AsSpan((int)Buffer)));
        Assert.Equal(0, driver.HubControl(State, 0, ClearPortFeature, 16, 2, Buffer, 0, 0));
        Assert.Equal(0, driver.HubControl(State, 0, ClearPortFeature, 20, 2, Buffer, 0, 0));
        Assert.Equal(0x0000_0403u, bus.Word(1, super: false));

        Assert.Equal(-19, driver.Enqueue(State, Bus.Urb(1), 1, 1, 0, Done)); // the other root hub
        Assert.Equal(-19, driver.Enqueue(State, Bus.Urb(1), 2, 0, 0, Done)); // no such port
        Assert.Equal(0, driver.Enqueue(State, Bus.Urb(1), 1, 0, 0, Done));
        Assert.Equal([Bus.Urb(1)], bus.Submitted);
        Assert.Equal([Bus.Urb(1)], bus.Lists[Inflight]);
    }

    [Fact]
    public void AResetTheHostFinishesLaterEnablesThePortFromTheInterrupt()
    {
        var bus = new Bus { ResetResult = 0 };
        var driver = bus.Bind();
        driver.Init(State);
        bus.Port[0] = Connected | Super | Change;
        driver.Resync(State);
        Assert.Equal(0x0001_0001u, bus.Word(0, super: true));
        Assert.Equal(-32, driver.HubControl(State, 0, SetPortFeature, 28, 1, Buffer, 0, 0)); // a warm reset is USB 3's
        Assert.Equal(0, driver.HubControl(State, 1, SetPortFeature, 28, 1, Buffer, 0, 0));
        Assert.Equal(0x0001_0211u, bus.Word(0, super: true)); // powered, connected, in reset
        bus.Poll = 0;
        driver.Interrupt(State, Done);
        Assert.Equal(0u, bus.Poll);

        bus.Port[0] |= ResetEnded;
        bus.Changed = 1;
        driver.Interrupt(State, Done);
        Assert.Equal(0x0011_0203u, bus.Word(0, super: true));
        Assert.Equal(3u, bus.Poll);
        Assert.Equal(0, driver.Enqueue(State, Bus.Urb(1), 0, 1, 0, Done));
    }

    [Fact]
    public void AFailedResetLeavesThePortDisabled()
    {
        var bus = new Bus { ResetResult = -19 };
        var driver = bus.Bind();
        driver.Init(State);
        bus.Port[0] = Connected | Full | Change;
        driver.Resync(State);
        driver.HubControl(State, 0, SetPortFeature, 4, 1, Buffer, 0, 0);
        Assert.Equal(0x0011_0001u, bus.Word(0, super: false));
        Assert.Equal(-19, driver.Enqueue(State, Bus.Urb(1), 0, 0, 0, Done));
    }

    [Fact]
    public void AnotherCpuLeavesTheHostToCpu0AndKeepsTheOrder()
    {
        var bus = new Bus();
        var primary = bus.Start();
        var secondary = bus.Bind(primary: false);

        Assert.Equal(0, secondary.Enqueue(State, Bus.Urb(1), 0, 0, 1, Done));
        Assert.Equal(1, bus.Kicks);
        Assert.Empty(bus.Submitted);
        // CPU 0's own URB goes behind the one that waits.
        Assert.Equal(0, primary.Enqueue(State, Bus.Urb(2), 0, 0, 0, Done));
        Assert.Equal([Bus.Urb(1), Bus.Urb(2)], bus.Submitted);
        Assert.Equal([Bus.Urb(1), Bus.Urb(2)], bus.Lists[Inflight]);
        Assert.Empty(bus.Lists[Pending]);

        // Unlinks: one that still waits, one the host has from another CPU, one from CPU 0.
        secondary.Enqueue(State, Bus.Urb(3), 0, 0, 1, Done);
        secondary.Dequeue(State, Bus.Urb(3), -2, 1, Done);
        Assert.Equal([(Bus.Urb(3), -2, Done)], bus.Finished);
        secondary.Dequeue(State, Bus.Urb(1), -2, 1, Done);
        Assert.Equal([Bus.Urb(1)], bus.Lists[Cancelling]);
        Assert.Equal(3, bus.Kicks);
        Assert.Empty(bus.Cancelled);
        primary.Dequeue(State, Bus.Urb(2), -104, 0, Done);
        Assert.Equal([2], bus.Cancelled);
        primary.Interrupt(State, Done);
        Assert.Equal([2, 1], bus.Cancelled);
        Assert.Equal([(Bus.Urb(3), -2, Done), (Bus.Urb(2), -104, Done), (Bus.Urb(1), -104, Done)], bus.Finished);
        Assert.Empty(bus.Linked);

        // A reset from another CPU waits for the interrupt too.
        Assert.Equal(0, secondary.HubControl(State, 0, SetPortFeature, 4, 1, Buffer, 0, 1));
        Assert.Equal(4, bus.Kicks);
        Assert.Equal([0], bus.Resets);
        Assert.Equal(-19, secondary.Enqueue(State, Bus.Urb(4), 0, 0, 1, Done));
        bus.Poll = 0;
        primary.Interrupt(State, Done);
        Assert.Equal([0, 0], bus.Resets);
        Assert.Equal(1u, bus.Poll);
        Assert.Equal(0, secondary.Enqueue(State, Bus.Urb(4), 0, 0, 1, Done));
    }

    [Fact]
    public void ARefusedUrbIsUnlinkedOrGivenBackWithTheError()
    {
        var bus = new Bus { SubmitError = -22 };
        var primary = bus.Start();
        Assert.Equal(-22, primary.Enqueue(State, Bus.Urb(1), 0, 0, 0, Done));
        Assert.Empty(bus.Linked);
        Assert.Empty(bus.Finished);

        // Queued by another CPU, it was accepted already: the error comes with the giveback.
        Assert.Equal(0, bus.Bind(primary: false).Enqueue(State, Bus.Urb(2), 0, 0, 1, Done));
        primary.Interrupt(State, Done);
        Assert.Equal([(Bus.Urb(2), -22, Done)], bus.Finished);

        bus.Fail = "link";
        Assert.Equal(-12, primary.Enqueue(State, Bus.Urb(3), 0, 0, 0, Done));
        Assert.Empty(bus.Linked);
    }

    [Fact]
    public void TheInterruptReapsEveryBatchAndSkipsWhatLinuxNoLongerHas()
    {
        var bus = new Bus();
        var driver = bus.Start();
        for (int id = 1; id <= 70; id++) Assert.Equal(0, driver.Enqueue(State, Bus.Urb(id), 0, 0, 0, Done));
        driver.Dequeue(State, Bus.Urb(5), -104, 0, Done);
        bus.Finished.Clear();
        for (int id = 1; id <= 70; id++) bus.Completions.Enqueue((id, id == 7 ? -32 : 0, id * 2, id == 9 ? 3 : 0));
        bus.Completions.Enqueue((500, 0, 0, 0));

        driver.Interrupt(State, Done);
        Assert.Empty(bus.Completions);
        Assert.Equal([5, 500], bus.Unknown);
        Assert.Equal(69, bus.Finished.Count);
        Assert.Equal((Bus.Urb(7), -32, Done), bus.Finished[5]);
        Assert.Equal((Bus.Urb(9), 18, 3), bus.Completed[7]);
        Assert.Empty(bus.Linked);
        Assert.Equal(0u, bus.Poll);
    }

    [Fact]
    public void ADisconnectionDisablesThePortOnTheRootHubThatHadTheDevice()
    {
        var bus = new Bus();
        var driver = bus.Start(slot: 1, speed: Super);
        Assert.Equal(0, driver.HubControl(State, 1, ClearPortFeature, 16, 2, Buffer, 0, 0));
        Assert.Equal(0, driver.HubControl(State, 1, ClearPortFeature, 20, 2, Buffer, 0, 0));
        Assert.Equal(0x0000_0203u, bus.Word(1, super: true));
        bus.Poll = 0;

        // A high speed device took its place before the interrupt ran.
        bus.Port[1] = Connected | High | Change;
        bus.Changed = 1 << 1;
        driver.Interrupt(State, Done);
        Assert.Equal(0x0001_0200u, bus.Word(1, super: true));
        Assert.Equal(0x0001_0001u, bus.Word(1, super: false));
        Assert.Equal(3u, bus.Poll);
        Assert.Equal(-19, driver.Enqueue(State, Bus.Urb(1), 1, 1, 0, Done));
        Assert.Equal(1, driver.HubStatus(State, 1, Buffer));
        Assert.Equal(1 << 2, bus.Memory[Buffer]);
    }

    [Fact]
    public void ARestoredSnapshotGivesEveryUrbBackAndReadsThePortsAgain()
    {
        var bus = new Bus();
        var before = bus.Start();
        var other = bus.Bind(primary: false);
        before.Enqueue(State, Bus.Urb(1), 0, 0, 0, Done);
        before.Enqueue(State, Bus.Urb(2), 0, 0, 0, Done);
        other.Dequeue(State, Bus.Urb(2), -104, 1, Done);
        other.Enqueue(State, Bus.Urb(3), 0, 0, 1, Done);
        before.Close();
        other.Close();
        Assert.Throws<NullReferenceException>(() => before.Interrupt(State, Done));

        // The notifier may run on any CPU: it needs no host. The new machine has no device yet.
        bus.Calls.Clear();
        bus.Port[0] = 0;
        var restored = bus.Bind(primary: false);
        restored.Restored(State, Done);
        Assert.Equal([(Bus.Urb(3), -108, Done), (Bus.Urb(1), -108, Done), (Bus.Urb(2), -108, Done)], bus.Finished);
        Assert.Equal(["resync"], bus.Calls);
        Assert.Equal(0x0001_0000u, bus.Word(0, super: false) & 0x0001_00ffu);
        Assert.Equal(-19, restored.Enqueue(State, Bus.Urb(4), 0, 0, 1, Done));
        Assert.Throws<InvalidOperationException>(() => restored.Resync(State));

        bus.Port[0] = Connected | Full | Change;
        var primary = bus.Bind();
        primary.Resync(State);
        Assert.Equal(0x0001_0001u, bus.Word(0, super: false) & 0x0001_00ffu);
    }

    [Fact]
    public void TheRootHubsDescribeThemselves()
    {
        var bus = new Bus { HostPorts = 8 };
        var driver = bus.Bind();
        driver.Init(State);
        var buffer = bus.Memory.AsSpan((int)Buffer, 16);

        Assert.Equal(0, driver.HubControl(State, 0, GetHubDescriptor, 0x2900, 0, Buffer, 15, 0));
        Assert.Equal([11, 0x29, 8, 1, 0, 0, 0, 0, 0, 0xff, 0xff, 0, 0, 0, 0], buffer[..15].ToArray());
        Assert.Equal(0, driver.HubControl(State, 1, GetHubDescriptor, 0x2a00, 0, Buffer, 12, 0));
        Assert.Equal([12, 0x2a, 8, 1, 0, 0, 0, 4, 0, 0, 0xff, 0xff], buffer[..12].ToArray());
        Assert.Equal(-32, driver.HubControl(State, 1, GetHubDescriptor, 0x2900, 0, Buffer, 12, 0));
        Assert.Equal(-32, driver.HubControl(State, 1, GetHubDescriptor, 0x2a00, 0, Buffer, 11, 0));

        Assert.Equal(15, driver.HubControl(State, 1, GetDescriptor, 0x0f00, 0, Buffer, 64, 0));
        Assert.Equal([5, 0x0f, 15, 0, 1, 10, 0x10, 3, 0, 8, 0, 3, 0, 0, 0], buffer[..15].ToArray());
        Assert.Equal(5, driver.HubControl(State, 1, GetDescriptor, 0x0f00, 0, Buffer, 5, 0));
        Assert.Equal(-32, driver.HubControl(State, 0, GetDescriptor, 0x0f00, 0, Buffer, 64, 0));

        // Nine bits of status changes take two bytes: bit 8 is the last port.
        bus.Port[7] = Connected | Full | Change;
        driver.Resync(State);
        Assert.Equal(2, driver.HubStatus(State, 0, Buffer));
        Assert.Equal([0, 1], buffer[..2].ToArray());
        Assert.Equal(-32, driver.HubControl(State, 0, GetPortStatus, 0, 9, Buffer, 4, 0));
        Assert.Equal(-32, driver.HubControl(State, 0, GetPortStatus, 0, 0, Buffer, 4, 0));
    }

    [Fact]
    public void BuffersOutsideKernelMemoryAreRefused()
    {
        var bus = new Bus();
        var driver = bus.Start();
        Assert.Throws<InvalidOperationException>(() => driver.HubStatus(State, 0, bus.Memory.Length));
        Assert.Throws<InvalidOperationException>(() => driver.HubStatus(State, 0, (1L << 32) + Buffer));
        Assert.Throws<InvalidOperationException>(() => driver.HubControl(bus.Memory.Length - 4, 0, GetPortStatus, 0, 1, Buffer, 4, 0));
        Assert.Throws<InvalidOperationException>(() => driver.Interrupt(bus.Memory.Length - 200, Done));
    }
}
