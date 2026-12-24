using System.Buffers.Binary;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The host's end of the rulidot-usb driver, against a scripted driver in kernel memory.</summary>
public class UsbControllerTests
{
    private const int Control = 0, Isochronous = 1, Bulk = 2;
    // Kernel addresses: transfer records, a setup packet, two buffers, a packet table and the completions.
    private const long Record = 0x100, Setup = 0x400, First = 0x500, Second = 0x600, Table = 0x700, Reaped = 0x800;

    private sealed class Device(UsbSpeed speed = UsbSpeed.High) : UsbDevice
    {
        public readonly List<UsbTransfer> Submitted = [], Cancelled = [];
        public int Resets;
        public Action<UsbTransfer>? OnSubmit;
        public override UsbSpeed Speed => speed;
        public override void Submit(UsbTransfer transfer)
        {
            Submitted.Add(transfer);
            OnSubmit?.Invoke(transfer);
        }
        public override void Cancel(UsbTransfer transfer) => Cancelled.Add(transfer);
        public override void Reset() => Resets++;
    }

    private sealed class Guest : IDisposable
    {
        public readonly LinearMemory Memory = LinearMemory.Allocate(1);
        public readonly List<int> Interrupts = [];
        public readonly List<string> Log = [];
        public readonly UsbController Usb;

        public Guest(int ports = 2, bool start = true)
        {
            Usb = new UsbController(ports, () => Memory, Interrupts.Add, Log.Add);
            if (start) Assert.Equal(ports, Usb.Init());
        }

        public void Dispose() => Memory.Dispose();

        // Writes a transfer record as the bindings do and submits it.
        public int Submit(int id, int slot, int endpoint, int type, int length, (long Address, int Length)[]? segments = null,
            byte[]? setup = null, int flags = 0, int packets = 0, long record = Record)
        {
            segments ??= length == 0 ? [] : [(First, length)];
            var x = Memory.GetSpan((ulong)record, 48 + segments.Length * 16);
            x.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(x, id);
            (x[4], x[5], x[6], x[7]) = ((byte)slot, (byte)endpoint, (byte)type, (byte)flags);
            BinaryPrimitives.WriteInt32LittleEndian(x[8..], length);
            BinaryPrimitives.WriteInt32LittleEndian(x[12..], segments.Length);
            BinaryPrimitives.WriteInt32LittleEndian(x[16..], 512);
            BinaryPrimitives.WriteInt32LittleEndian(x[20..], 4);
            BinaryPrimitives.WriteInt32LittleEndian(x[24..], packets);
            if (setup is not null)
            {
                Memory.Write((ulong)Setup, setup);
                BinaryPrimitives.WriteInt64LittleEndian(x[32..], Setup);
            }
            BinaryPrimitives.WriteInt64LittleEndian(x[40..], packets > 0 ? Table : 0);
            for (int i = 0; i < segments.Length; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(x[(48 + i * 16)..], segments[i].Address);
                BinaryPrimitives.WriteInt32LittleEndian(x[(48 + i * 16 + 8)..], segments[i].Length);
            }
            return Usb.Submit(record);
        }

        public (int Id, int Status, int Actual, int Errors)[] Reap(int max = 64)
        {
            int count = Usb.Reap(Reaped, max);
            var done = new (int, int, int, int)[count];
            for (int i = 0; i < count; i++)
            {
                var r = Memory.GetSpan((ulong)(Reaped + i * 16), 16);
                done[i] = (BinaryPrimitives.ReadInt32LittleEndian(r), BinaryPrimitives.ReadInt32LittleEndian(r[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(r[8..]), BinaryPrimitives.ReadInt32LittleEndian(r[12..]));
            }
            return done;
        }

        public byte[] Bytes(long address, int length) => Memory.GetSpan((ulong)address, length).ToArray();
    }

    [Fact]
    public void PortsReportTheirDeviceAndEachChangeOnce()
    {
        using var guest = new Guest(ports: 3, start: false);
        var usb = guest.Usb;
        var high = new Device();
        var super = new Device(UsbSpeed.Super);

        // Before the driver's probe nothing is raised, but the port remembers.
        Assert.Equal(2, usb.Attach(high, port: 2));
        Assert.Empty(guest.Interrupts);
        Assert.False(usb.Started);
        Assert.Equal(3, usb.Init());
        Assert.True(usb.Started);
        Assert.Equal(0b010, usb.Changed());
        Assert.Equal(0, usb.Changed());
        Assert.Equal(1 | 3 << 1 | 1 << 8, usb.Port(1));
        Assert.Equal(1 | 3 << 1, usb.Port(1));
        Assert.Equal(0, usb.Port(0));
        Assert.Equal(0, usb.Port(7));

        Assert.Equal(1, usb.Attach(super));
        Assert.Equal([13], guest.Interrupts);
        Assert.Equal(1 | 5 << 1 | 1 << 8, usb.Port(0));
        Assert.Same(super, usb[1]);
        Assert.Same(high, usb[2]);
        Assert.Null(usb[3]);

        Assert.Throws<InvalidOperationException>(() => usb.Attach(super, port: 3)); // attached already
        Assert.Throws<InvalidOperationException>(() => usb.Attach(new Device(), port: 2)); // taken
        Assert.Throws<ArgumentOutOfRangeException>(() => usb.Attach(new Device(), port: 4));
        Assert.Throws<ArgumentException>(() => usb.Attach(new Device((UsbSpeed)4)));
        Assert.Equal(3, usb.Attach(new Device()));
        Assert.Throws<InvalidOperationException>(() => usb.Attach(new Device())); // no port is free

        // A device that went and another that came before the driver looked: one change, the new device.
        Assert.True(usb.Detach(high));
        Assert.False(usb.Detach(high));
        Assert.Equal(2, usb.Attach(new Device(UsbSpeed.Full)));
        Assert.Equal(0b111, usb.Changed());
        Assert.Equal(1 | 2 << 1 | 1 << 8, usb.Port(1));

        Assert.Equal(1, usb.PortOp(0, 1));
        Assert.Equal(1, super.Resets);
        Assert.True(usb.Detach(1));
        Assert.Equal(-19, usb.PortOp(0, 1));
        Assert.Equal(-19, usb.PortOp(1, 2));
        Assert.Equal(-19, usb.PortOp(9, 1));
    }

    [Fact]
    public void AMachineWithoutPortsHasNoController()
    {
        using var guest = new Guest(ports: 0, start: false);
        Assert.Equal(-19, guest.Usb.Init());
        Assert.False(guest.Usb.Started);
        Assert.Null(guest.Usb.SaveState());
        Assert.Throws<ArgumentOutOfRangeException>(() => new UsbController(9, () => guest.Memory, _ => { }, _ => { }));
    }

    [Fact]
    public void AControlRequestCarriesItsSetupAndItsAnswerIsCutToTheBuffer()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device);
        guest.Interrupts.Clear();
        byte[] setup = [0x80, 6, 0, 1, 0, 0, 8, 0];
        guest.Memory.GetSpan((ulong)First, 16).Fill(0xee);

        Assert.Equal(0, guest.Submit(7, slot: 0, endpoint: 0, Control, length: 8, setup: setup));
        var transfer = Assert.Single(device.Submitted);
        Assert.Equal((1, 0, UsbTransferType.Control, true, 8, 512, 4), (transfer.Port, transfer.Endpoint, transfer.Type, transfer.IsIn, transfer.Length, transfer.MaxPacketSize, transfer.Interval));
        Assert.Equal(setup, transfer.Setup.ToArray());
        Assert.True(transfer.Data.IsEmpty);
        Assert.Equal(1, guest.Usb.PendingTransfers);
        Assert.Empty(guest.Reap());

        Assert.True(transfer.Complete([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]));
        Assert.False(transfer.Complete([9]));
        Assert.False(transfer.Stall());
        Assert.Equal([13], guest.Interrupts);
        Assert.Equal([(7, 0, 8, 0)], guest.Reap());
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 0xee], guest.Bytes(First, 9));
        Assert.Equal(0, guest.Usb.PendingTransfers);
        Assert.Empty(guest.Reap());
    }

    [Fact]
    public void OutDataIsGatheredFromTheSegmentsAtSubmitAndInDataScatteredAtReap()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device);
        guest.Memory.Write((ulong)First, "abc"u8);
        guest.Memory.Write((ulong)Second, "defgh"u8);

        Assert.Equal(0, guest.Submit(1, 0, 0x02, Bulk, length: 6, segments: [(First, 3), (Second, 5)], flags: 3));
        var output = device.Submitted[0];
        Assert.Equal("abcdef"u8.ToArray(), output.Data.ToArray());
        Assert.True(output is { IsIn: false, ZeroPacket: true, ShortNotOk: true, Endpoint: 2, Type: UsbTransferType.Bulk });
        guest.Memory.Write((ulong)First, "xyz"u8); // the URB's buffer is not read again
        Assert.Equal("abcdef"u8.ToArray(), output.Data.ToArray());
        Assert.True(output.Complete(4));

        // A control request with an OUT data stage.
        Assert.Equal(0, guest.Submit(2, 0, 0, Control, length: 2, segments: [(Second, 2)], setup: [0x21, 0x20, 0, 0, 0, 0, 2, 0]));
        Assert.Equal("de"u8.ToArray(), device.Submitted[1].Data.ToArray());
        Assert.True(device.Submitted[1].Complete());

        guest.Memory.GetSpan((ulong)First, 8).Clear();
        guest.Memory.GetSpan((ulong)Second, 8).Clear();
        Assert.Equal(0, guest.Submit(3, 0, 0x81, Bulk, length: 7, segments: [(First, 3), (Second, 4)]));
        Assert.True(device.Submitted[2].IsIn);
        Assert.True(device.Submitted[2].Complete("12345"u8));
        Assert.Equal([(1, 0, 4, 0), (2, 0, 2, 0)], guest.Reap(max: 2));
        Assert.Equal([0, 0, 0], guest.Bytes(First, 3)); // not written before its completion is reaped
        Assert.Equal([(3, 0, 5, 0)], guest.Reap());
        Assert.Equal("123\0"u8.ToArray(), guest.Bytes(First, 4));
        Assert.Equal("45\0"u8.ToArray(), guest.Bytes(Second, 3));
    }

    [Fact]
    public void IsochronousPacketsGetTheirOwnResults()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device);
        var table = guest.Memory.GetSpan((ulong)Table, 3 * 16);
        table.Clear();
        for (int i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table[(i * 16)..], i * 4);
            BinaryPrimitives.WriteInt32LittleEndian(table[(i * 16 + 4)..], 4);
        }
        guest.Memory.GetSpan((ulong)First, 12).Clear();

        Assert.Equal(0, guest.Submit(1, 0, 0x83, Isochronous, length: 12, packets: 3));
        var transfer = device.Submitted[0];
        Assert.Equal([new(0, 4), new(4, 4), new(8, 4)], transfer.Packets);
        // The second packet failed, and the third has no result at all.
        Assert.True(transfer.CompleteIsochronous([new(0, 3), new(-71, 0)], "ABC.EFGHIJKL"u8));
        Assert.Equal([(1, 0, 3, 2)], guest.Reap());
        Assert.Equal("ABC\0\0\0\0\0\0\0\0\0"u8.ToArray(), guest.Bytes(First, 12));
        table = guest.Memory.GetSpan((ulong)Table, 3 * 16);
        Assert.Equal((3, 0), (BinaryPrimitives.ReadInt32LittleEndian(table[8..]), BinaryPrimitives.ReadInt32LittleEndian(table[12..])));
        Assert.Equal((0, -71), (BinaryPrimitives.ReadInt32LittleEndian(table[24..]), BinaryPrimitives.ReadInt32LittleEndian(table[28..])));
        Assert.Equal((0, -71), (BinaryPrimitives.ReadInt32LittleEndian(table[40..]), BinaryPrimitives.ReadInt32LittleEndian(table[44..])));
    }

    [Fact]
    public void MalformedTransfersAndEmptyPortsAreRefused()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device, port: 2);
        Assert.Equal(-19, guest.Submit(1, slot: 0, 0x81, Bulk, 4)); // no device
        Assert.Equal(-19, guest.Submit(1, slot: 5, 0x81, Bulk, 4));
        Assert.Equal(-22, guest.Submit(1, 1, 0x81, type: 4, 4));
        Assert.Equal(-22, guest.Submit(1, 1, 0x81, Bulk, length: 9, segments: [(First, 4), (Second, 4)])); // less room than length
        Assert.Equal(-22, guest.Submit(1, 1, 0x81, Bulk, length: -1, segments: []));
        Assert.Equal(-22, guest.Submit(1, 1, 0, Control, 0)); // no setup packet
        Assert.Empty(device.Submitted);

        Assert.Equal(0, guest.Submit(1, 1, 0x81, Bulk, 4));
        Assert.Equal(-22, guest.Submit(1, 1, 0x81, Bulk, 4)); // the id is in use
        Assert.Single(device.Submitted);
        Assert.ThrowsAny<Exception>(() => guest.Usb.Submit(1L << 40));
    }

    [Fact]
    public void ACancelledTransferWritesNothingEvenWhenItWasFinished()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device);
        guest.Memory.GetSpan((ulong)First, 4).Clear();
        guest.Submit(1, 0, 0x81, Bulk, 4);
        guest.Submit(2, 0, 0x81, Bulk, 4);
        guest.Submit(3, 0, 0x81, Bulk, 4);

        guest.Usb.Cancel(1);
        Assert.Equal([device.Submitted[0]], device.Cancelled);
        Assert.False(device.Submitted[0].Complete("late"u8));

        // Finished, then withdrawn before the driver reaped it. The id is used again at once.
        Assert.True(device.Submitted[1].Complete("gone"u8));
        guest.Usb.Cancel(2);
        Assert.Single(device.Cancelled);
        Assert.Equal(0, guest.Submit(2, 0, 0x81, Bulk, 4));
        guest.Usb.Cancel(99);

        Assert.True(device.Submitted[2].Complete("kept"u8));
        Assert.Equal([(3, 0, 4, 0)], guest.Reap());
        Assert.Equal("kept"u8.ToArray(), guest.Bytes(First, 4));
        Assert.Equal(1, guest.Usb.PendingTransfers);
        Assert.True(device.Submitted[3].Stall());
        Assert.Equal([(2, -32, 0, 0)], guest.Reap());
    }

    [Fact]
    public void DetachEndsPendingTransfersAndKeepsFinishedOnes()
    {
        using var guest = new Guest();
        var device = new Device();
        var other = new Device();
        guest.Usb.Attach(device);
        guest.Usb.Attach(other);
        guest.Submit(1, 0, 0x81, Bulk, 4);
        guest.Submit(2, 0, 0x81, Bulk, 4);
        guest.Submit(3, 1, 0x81, Bulk, 4);
        Assert.True(device.Submitted[0].Complete("done"u8));
        guest.Interrupts.Clear();

        Assert.True(guest.Usb.Detach(1));
        Assert.Equal([13], guest.Interrupts);
        Assert.Equal([device.Submitted[1]], device.Cancelled);
        Assert.False(device.Submitted[1].Complete("late"u8));
        Assert.Equal([(1, 0, 4, 0), (2, -108, 0, 0)], guest.Reap());
        Assert.Equal(1, guest.Usb.PendingTransfers);
        Assert.Equal(-19, guest.Submit(4, 0, 0x81, Bulk, 4));
        Assert.True(other.Submitted[0].Fail(-71));
        Assert.Equal([(3, -71, 0, 0)], guest.Reap());
        Assert.Throws<ArgumentOutOfRangeException>(() => other.Submitted[0].Fail(0));
    }

    [Fact]
    public void ADeviceThatThrowsFailsItsTransferAndNotTheKernel()
    {
        using var guest = new Guest();
        var device = new Device { OnSubmit = _ => throw new InvalidOperationException("broken") };
        guest.Usb.Attach(device);
        Assert.Equal(0, guest.Submit(1, 0, 0x81, Bulk, 4));
        Assert.Equal([(1, -71, 0, 0)], guest.Reap());
        Assert.Contains("broken", Assert.Single(guest.Log));

        // A device may finish a transfer inside Submit.
        device.OnSubmit = transfer => transfer.Complete("now!"u8);
        Assert.Equal(0, guest.Submit(2, 0, 0x81, Bulk, 4));
        Assert.Equal([(2, 0, 4, 0)], guest.Reap());
    }

    [Fact]
    public void AClosedControllerRaisesAndFinishesNothing()
    {
        using var guest = new Guest();
        var device = new Device();
        guest.Usb.Attach(device);
        guest.Submit(1, 0, 0x81, Bulk, 4);
        guest.Interrupts.Clear();
        guest.Usb.Close();
        Assert.False(device.Submitted[0].Complete("late"u8));
        Assert.True(guest.Usb.Detach(device));
        Assert.Empty(guest.Interrupts);
        Assert.Equal(-19, guest.Submit(2, 0, 0x81, Bulk, 4));
        Assert.Empty(guest.Reap());
    }

    [Fact]
    public void ASnapshotKeepsOnlyWhetherTheDriverRegisteredAndThePortCount()
    {
        using var guest = new Guest(ports: 4);
        guest.Usb.Attach(new Device());
        var state = guest.Usb.SaveState();
        Assert.Equal(new UsbSnapshot(Started: true, Ports: 4), state);

        // The kernel in the snapshot does not probe again: an attach on the new machine must reach it.
        using var restored = new Guest(ports: 4, start: false);
        restored.Usb.RestoreState(state!);
        Assert.True(restored.Usb.Started);
        restored.Usb.Attach(new Device());
        Assert.Equal([13], restored.Interrupts);

        Assert.Null(UsbSnapshot.Mismatch(null, 0));
        Assert.Null(UsbSnapshot.Mismatch(state, 4));
        Assert.Contains("no USB controller", UsbSnapshot.Mismatch(null, 4));
        Assert.Contains("not given", UsbSnapshot.Mismatch(state, 0));
        Assert.Contains("4 ports", UsbSnapshot.Mismatch(state, 2));
    }

    private sealed class Serial() : StandardUsbDevice(UsbSpeed.Full,
        [18, 1, 0x00, 0x02, 0xff, 0, 0, 64, 0x34, 0x12, 0x78, 0x56, 0, 1, 1, 2, 0, 1],
        [9, 2, 18, 0, 1, 1, 0, 0x80, 50, 9, 4, 0, 0, 0, 0xff, 0, 0, 0],
        "Rulidot", "Test device")
    {
        public int Configurations;
        protected override void Configured() => Configurations++;
        protected override void Control(UsbTransfer transfer) => transfer.Complete([0x42]);
        protected override void Transfer(UsbTransfer transfer) => transfer.Complete(transfer.Data.Span);
    }

    [Fact]
    public void AStandardDeviceAnswersEnumerationFromItsDescriptors()
    {
        using var guest = new Guest();
        var device = new Serial();
        guest.Usb.Attach(device);
        int id = 0;

        byte[] Request(byte type, byte request, int value, int length, int index = 0)
        {
            guest.Memory.GetSpan((ulong)First, 64).Clear();
            byte[] setup = [type, request, (byte)value, (byte)(value >> 8), (byte)index, (byte)(index >> 8), (byte)length, 0];
            Assert.Equal(0, guest.Submit(++id, 0, 0, Control, length, setup: setup));
            var (reaped, status, actual, _) = Assert.Single(guest.Reap());
            Assert.Equal(id, reaped);
            return status == 0 ? guest.Bytes(First, actual) : [(byte)-status];
        }

        Assert.Equal([18, 1, 0x00, 0x02, 0xff, 0, 0, 64], Request(0x80, 6, 0x0100, 8));
        Assert.Equal(18, Request(0x80, 6, 0x0100, 64).Length);
        Assert.Empty(Request(0x00, 5, 9, 0));
        Assert.Equal(9, device.Address);
        Assert.Equal([9, 2, 18, 0, 1, 1, 0, 0x80, 50], Request(0x80, 6, 0x0200, 9));
        Assert.Equal([4, 3, 0x09, 0x04], Request(0x80, 6, 0x0300, 64));
        Assert.Equal([16, 3, .. "R\0u\0l\0i\0d\0o\0t\0"u8], Request(0x80, 6, 0x0301, 64, index: 0x0409));
        Assert.Equal(24, Request(0x80, 6, 0x0302, 64)[0]);
        Assert.Equal([32], Request(0x80, 6, 0x0303, 64)); // no such string: a stall
        Assert.Equal([32], Request(0x80, 6, 0x0600, 64)); // no device qualifier at full speed
        Assert.Equal([0], Request(0x80, 8, 0, 1));
        Assert.Empty(Request(0x00, 9, 1, 0));
        Assert.Equal((1, 1), (device.Configuration, device.Configurations));
        Assert.Equal([1], Request(0x80, 8, 0, 1));
        Assert.Equal([0, 0], Request(0x80, 0, 0, 2));
        Assert.Equal([0x42], Request(0xc0, 0x0a, 0, 1)); // a vendor request is the subclass's

        guest.Memory.Write((ulong)First, "ping"u8);
        Assert.Equal(0, guest.Submit(++id, 0, 0x02, Bulk, 4));
        Assert.Equal([(id, 0, 4, 0)], guest.Reap());

        Assert.Equal(1, guest.Usb.PortOp(0, 1));
        Assert.Equal((0, 0), (device.Address, device.Configuration));
        Assert.Throws<ArgumentException>(() => new BadDescriptor());
    }

    private sealed class BadDescriptor() : StandardUsbDevice(UsbSpeed.Full, new byte[17], [9, 2, 9, 0, 0, 1, 0, 0x80, 50]);

    [Fact]
    public void TheServicesBelongToCpu0Only()
    {
        using var guest = new Guest(ports: 1, start: false);
        var services = new KernelHostServices();
        guest.Usb.RegisterServices(services);
        var resolve = services.For("rulidot_usb", 0);
        Assert.NotNull(resolve);
        Assert.Null(services.For("rulidot_usb", 1));
        Assert.Equal(1, Assert.IsType<Func<int>>(resolve("Init"))());
        Assert.IsType<Func<int>>(resolve("Changed"));
        Assert.IsType<Func<int, int>>(resolve("Port"));
        Assert.IsType<Func<int, int, int>>(resolve("PortOp"));
        Assert.IsType<Func<long, int>>(resolve("Submit"));
        Assert.IsType<Action<int>>(resolve("Cancel"));
        Assert.IsType<Func<long, int, int>>(resolve("Reap"));
        Assert.Throws<MissingMethodException>(() => resolve("Other"));
    }
}
