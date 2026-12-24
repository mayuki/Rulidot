using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The guest's USB host controller (rulidot-usb) with a device of the host's: an FTDI serial adapter in C#, which
/// the kernel's own ftdi_sio driver binds as /dev/ttyUSB0. Whatever the guest writes comes back in upper case.
/// </summary>
public class UsbTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class SerialAdapter(UsbSpeed speed = UsbSpeed.Full)
        : StandardUsbDevice(speed, DeviceDescriptor(speed), ConfigurationDescriptor(speed), "Rulidot", "Loopback serial", "RL000001")
    {
        private readonly Lock _lock = new();
        private readonly List<UsbTransfer> _reads = [];
        private readonly Queue<byte> _toGuest = new();
        private int _received, _resets, _cancelled;

        /// <summary>Bytes the guest wrote to the serial port.</summary>
        public int Received => Volatile.Read(ref _received);
        public int Resets => Volatile.Read(ref _resets);
        public int Cancelled => Volatile.Read(ref _cancelled);

        /// <summary>Bulk IN transfers the guest waits on: its serial port is open.</summary>
        public int Reads
        {
            get
            {
                lock (_lock) return _reads.Count;
            }
        }

        // An FT232B: bcdDevice 4.00 with a serial number. A SuperSpeed one does not exist, but usbcore asks only the descriptors.
        private static byte[] DeviceDescriptor(UsbSpeed speed) =>
        [
            18, 1, 0x00, (byte)(speed == UsbSpeed.Super ? 3 : 2), 0, 0, 0, (byte)(speed == UsbSpeed.Super ? 9 : 8),
            0x03, 0x04, 0x01, 0x60, 0x00, 0x04, 1, 2, 3, 1,
        ];

        private static byte[] ConfigurationDescriptor(UsbSpeed speed)
        {
            int packet = speed switch { UsbSpeed.Super => 1024, UsbSpeed.High => 512, _ => 64 };
            byte[] companion = speed == UsbSpeed.Super ? [6, 0x30, 0, 0, 0, 0] : [];
            byte[] body =
            [
                9, 4, 0, 0, 2, 0xff, 0xff, 0xff, 2,
                7, 5, 0x81, 2, (byte)packet, (byte)(packet >> 8), 0, .. companion,
                7, 5, 0x02, 2, (byte)packet, (byte)(packet >> 8), 0, .. companion,
            ];
            return [9, 2, (byte)(9 + body.Length), 0, 1, 1, 0, 0x80, 45, .. body];
        }

        // A SuperSpeed device has a BOS descriptor: the USB 2.0 extension and the SuperSpeed capability.
        protected override ReadOnlyMemory<byte>? Descriptor(int type, int index) => type == 0x0f && Speed == UsbSpeed.Super
            ? new byte[] { 5, 0x0f, 22, 0, 2, 7, 0x10, 2, 0, 0, 0, 0, 10, 0x10, 3, 0, 0x0e, 0, 3, 0, 0, 0 }
            : base.Descriptor(type, index);

        // FTDI's vendor requests: the driver sets the line and reads the latency timer and the modem status.
        protected override void Control(UsbTransfer transfer)
        {
            if (!transfer.IsIn) transfer.Complete();
            else if (transfer.Setup.Span[1] == 0x05) transfer.Complete([0x01, 0x60]); // transmitter empty
            else if (transfer.Setup.Span[1] == 0x0a) transfer.Complete([16]);
            else transfer.Stall();
        }

        protected override void Transfer(UsbTransfer transfer)
        {
            lock (_lock)
            {
                if (transfer.IsIn)
                {
                    Assert.Equal((0x81, UsbTransferType.Bulk), (transfer.Endpoint, transfer.Type));
                    _reads.Add(transfer);
                }
                else
                {
                    Assert.Equal((0x02, UsbTransferType.Bulk), (transfer.Endpoint, transfer.Type));
                    foreach (byte b in transfer.Data.Span) _toGuest.Enqueue((byte)char.ToUpperInvariant((char)b));
                    Interlocked.Add(ref _received, transfer.Length);
                    transfer.Complete();
                }
                // Every packet of an FTDI chip starts with the modem and the line status.
                while (_toGuest.Count > 0 && _reads.Count > 0)
                {
                    var read = _reads[0];
                    _reads.RemoveAt(0);
                    List<byte> bytes = [];
                    while (_toGuest.Count > 0 && bytes.Count + 2 < read.Length)
                    {
                        bytes.AddRange([0x01, 0x60]);
                        for (int room = Math.Min(read.MaxPacketSize, read.Length - bytes.Count + 2) - 2; room > 0 && _toGuest.Count > 0; room--)
                            bytes.Add(_toGuest.Dequeue());
                    }
                    Assert.True(read.Complete([.. bytes]));
                }
            }
        }

        public override void Cancel(UsbTransfer transfer)
        {
            lock (_lock) _reads.Remove(transfer);
            Interlocked.Increment(ref _cancelled);
        }

        public override void Reset()
        {
            base.Reset();
            Interlocked.Increment(ref _resets);
        }
    }

    private static async Task<string> ShellAsync(LinuxMachine machine, string script)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(BootedMachine.CommandTimeout);
        var result = await machine.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], cancellationToken: timeout.Token);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.StandardOutput}{result.StandardError}");
        return result.StandardOutput;
    }

    // Waits for a device at a place of the bus (or for it to go) and reads what usbcore learned of it.
    private static Task<string> DeviceAsync(LinuxMachine machine, string place, bool present = true) => ShellAsync(machine, $$"""
        d=/sys/bus/usb/devices/{{place}}
        for i in $(seq 150); do
            if [ {{(present ? "-e $d:1.0/ttyUSB0 -a -c /dev/ttyUSB0" : "! -e $d -a ! -e /dev/ttyUSB0")}} ]; then
                {{(present ? "cat $d/idVendor $d/idProduct $d/speed $d/manufacturer $d/product $d/serial $d/bNumInterfaces; basename $(readlink $d:1.0/driver)" : "echo gone")}}
                exit 0
            fi
            sleep 0.1
        done
        ls /sys/bus/usb/devices /dev; dmesg | tail -n 30
        exit 1
        """);

    private static string Described(int speed) => $"0403\n6001\n{speed}\nRulidot\nLoopback serial\nRL000001\n 1\nftdi_sio\n";

    // The guest writes to the serial port and reads the answer through the same open file.
    private static Task<string> ExchangeAsync(LinuxMachine machine, string send, int count) => ShellAsync(machine, $"""
        stty -F /dev/ttyUSB0 raw -echo 115200 || exit 1
        exec 3<>/dev/ttyUSB0 || exit 1
        {send} >&3
        head -c {count} <&3
        """);

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task GuestDriverBindsAHostDeviceAndCarriesBytesBothWays(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { UsbPorts = 2, Cpus = cpus, UseKernelAssembly = saved });
        var usb = Assert.IsType<UsbController>(machine.Usb);
        Assert.Equal(2, usb.Ports);
        var device = new SerialAdapter();
        Assert.Equal(1, usb.Attach(device)); // on the port before the kernel boots
        await machine.StartAsync(Token);

        Assert.Equal(Described(12), await DeviceAsync(machine, "1-1"));
        Assert.True(usb.Started);
        Assert.True(device.Resets > 0);
        Assert.True(device is { Address: > 0, Configuration: 1 });
        // Two root hubs of one controller, with the same ports.
        Assert.Equal("Rulidot host USB\n480\n2\nRulidot host USB\n5000\n2\nrulidot-usb\n", await ShellAsync(machine, """
            cd /sys/bus/usb/devices
            cat usb1/product usb1/speed usb1/maxchild usb2/product usb2/speed usb2/maxchild
            basename $(readlink usb1/../driver)
            """));

        Assert.Equal("HELLO, USB", await ExchangeAsync(machine, "printf 'Hello, usb'", 10));
        Assert.Equal(10, device.Received);
        // More than the driver's write buffers and one packet hold.
        Assert.Equal(new string('R', 3000), await ExchangeAsync(machine, "head -c 3000 /dev/zero | tr '\\0' r", 3000));
        Assert.Equal(3010, device.Received);
        // The port is closed: usbcore withdrew the reads that waited.
        Assert.Equal(0, device.Reads);
        Assert.True(device.Cancelled > 0);
        Assert.Equal(0, usb.PendingTransfers);

        // Unplugged, and plugged into the other port.
        Assert.True(usb.Detach(device));
        Assert.Equal("gone\n", await DeviceAsync(machine, "1-1", present: false));
        Assert.Equal(2, usb.Attach(device, port: 2));
        Assert.Equal(Described(12), await DeviceAsync(machine, "1-2"));
        Assert.Equal("AGAIN", await ExchangeAsync(machine, "printf again", 5));
        Assert.Equal(cpus, machine.CpusStarted);
    }

    [Fact]
    public async Task DevicesAreOnTheRootHubOfTheirSpeed()
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { UsbPorts = 8, Cpus = 2 });
        await machine.StartAsync(Token);
        var usb = Assert.IsType<UsbController>(machine.Usb);
        // The root hubs are there without a device. One that comes later raises the controller's interrupt.
        Assert.Equal("8\n8\n", await ShellAsync(machine, "cat /sys/bus/usb/devices/usb1/maxchild /sys/bus/usb/devices/usb2/maxchild"));

        var super = new SerialAdapter(UsbSpeed.Super);
        var high = new SerialAdapter(UsbSpeed.High);
        Assert.Equal(8, usb.Attach(super, port: 8));
        Assert.Equal(Described(5000), await DeviceAsync(machine, "2-8"));
        Assert.Equal("SUPER", await ExchangeAsync(machine, "printf super", 5));
        Assert.True(usb.Detach(8));
        Assert.Equal("gone\n", await DeviceAsync(machine, "2-8", present: false));

        // The same port, now on the other root hub.
        Assert.Equal(8, usb.Attach(high, port: 8));
        Assert.Equal(Described(480), await DeviceAsync(machine, "1-8"));
        Assert.Equal(new string('H', 2000), await ExchangeAsync(machine, "head -c 2000 /dev/zero | tr '\\0' h", 2000));
        Assert.Equal((5, 2000), (super.Received, high.Received));
    }

    [Fact]
    public async Task WithoutPortsTheKernelRegistersNoUsbBus()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(Token);
        Assert.Null(machine.Usb);
        Assert.Equal("0\n", await ShellAsync(machine, "ls /sys/bus/usb/devices | wc -l; ! dmesg | grep -i 'rulidot-usb'"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RestoreGivesTheUrbsBackAndFindsTheNewMachinesDevices(int cpus)
    {
        using var data = new MemoryStream();
        await using (var machine = BootedMachine.CreateOrSkip(o => o with { UsbPorts = 2, Cpus = cpus }))
        {
            var device = new SerialAdapter();
            machine.Usb!.Attach(device);
            await machine.StartAsync(Token);
            await DeviceAsync(machine, "1-1");
            // A program that waits on the serial port: its reads are URBs the host has.
            await ShellAsync(machine, "stty -F /dev/ttyUSB0 raw -echo; setsid cat /dev/ttyUSB0 </dev/null >/dev/null 2>&1 & echo $! >/tmp/reader");
            using var opened = CancellationTokenSource.CreateLinkedTokenSource(Token);
            opened.CancelAfter(BootedMachine.CommandTimeout);
            while (device.Reads == 0) await Task.Delay(5, opened.Token);
            Assert.True(machine.Usb.PendingTransfers > 0);
            var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            snapshot.WriteTo(data);
        }
        data.Position = 0;
        var saved = KernelSnapshot.ReadFrom(data);
        Assert.Equal(new UsbSnapshot(Started: true, Ports: 2), saved.Devices.Usb);
        await using (var none = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Restore = saved }))
        {
            var error = await Assert.ThrowsAsync<SnapshotException>(() => none.StartAsync(Token));
            Assert.Contains("USB controller", error.Message);
        }
        await using (var other = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, UsbPorts = 4, Restore = saved }))
        {
            var error = await Assert.ThrowsAsync<SnapshotException>(() => other.StartAsync(Token));
            Assert.Contains("2 ports", error.Message);
        }

        // The new machine has its own device, in the other port. The one in the snapshot is gone.
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, UsbPorts = 2, Restore = saved });
        var replacement = new SerialAdapter(UsbSpeed.High);
        Assert.Equal(2, restored.Usb!.Attach(replacement, port: 2));
        await restored.StartAsync(Token);
        Assert.Equal(Described(480), await DeviceAsync(restored, "1-2"));
        Assert.Equal("gone\n", await ShellAsync(restored, """
            for i in $(seq 150); do
                if ! kill -0 $(cat /tmp/reader) 2>/dev/null && [ ! -e /sys/bus/usb/devices/1-1 ]; then echo gone; exit 0; fi
                sleep 0.1
            done
            exit 1
            """));
        Assert.Equal("RESTORED", await ExchangeAsync(restored, "printf restored", 8));
        Assert.Equal(0, restored.Usb.PendingTransfers);
    }
}
