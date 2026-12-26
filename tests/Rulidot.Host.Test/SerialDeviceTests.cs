using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>The host's serial ports, against the calls of the rulidot-serial driver.</summary>
public class SerialDeviceTests
{
    private const int Cts = 1, Dsr = 2, Dcd = 4, Ri = 8, Attached = 1 << 4, TxEmpty = 1 << 5;
    private const int EventRx = 1 << 8, EventTx = 1 << 9, EventSignals = 1 << 11, EventHangup = 1 << 12;
    private const int EventBreak = 1 << 16, EventFrame = 1 << 17, EventParity = 1 << 18, EventOverrun = 1 << 19;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Guest
    {
        public readonly SerialDevice Device;
        public readonly KernelHostServices Services = new();
        public int Interrupts;

        public Guest(int ports = 2)
        {
            Device = new SerialDevice(ports, irq =>
            {
                Assert.Equal(12, irq);
                Interlocked.Increment(ref Interrupts);
            });
            Device.RegisterServices(Services);
        }

        public VirtualSerialPort Port(int index) => Device.Ports[index];
    }

    [Fact]
    public void TheDriverFindsEveryServiceWithItsTypeOnCpu0Alone()
    {
        var guest = new Guest();
        var resolve = guest.Services.For("rulidot_serial", 0);
        Assert.NotNull(resolve);
        Assert.Null(guest.Services.For("rulidot_serial", 1));
        Assert.IsType<Func<int>>(resolve("Init"));
        Assert.IsType<Func<int, int>>(resolve("Open"));
        Assert.IsType<Action<int>>(resolve("Close"));
        Assert.IsType<Action<int, int, int>>(resolve("Configure"));
        Assert.IsType<Func<int, ReadOnlySpan<byte>, int>>(resolve("Write"));
        Assert.IsType<Func<int, Span<byte>, int>>(resolve("Read"));
        Assert.IsType<Action<int, int>>(resolve("SetSignals"));
        Assert.IsType<Func<int, int>>(resolve("Status"));
        Assert.Throws<MissingMethodException>(() => resolve("Flush"));
        Assert.Equal(2, guest.Device.Init());
        Assert.Equal(0, new Guest(ports: 0).Device.Init());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialDevice(5, _ => { }));
    }

    [Fact]
    public void APortTheMachineHasNotAnswersAsOneWithNothingAttached()
    {
        // A restored kernel may have more ports than its new machine.
        var device = new Guest(ports: 1).Device;
        foreach (int line in (int[])[1, 3, -1, 400])
        {
            Assert.Equal(-19, device.Open(line));
            Assert.Equal(3, device.Write(line, "abc"u8)); // Taken and dropped, so the tty drains.
            Assert.Equal(0, device.Read(line, new byte[8]));
            Assert.Equal(0, device.Status(line));
            device.Configure(line, 9600, 8);
            device.SetSignals(line, 3);
            device.Close(line);
        }
    }

    [Fact]
    public async Task BytesGoBothWaysAndTheGuestsOutlastItsClose()
    {
        var guest = new Guest();
        var port = guest.Port(1);
        Assert.Equal("/dev/ttyACM1", port.DevicePath);
        Assert.False(port.IsOpen);
        await port.Stream.WriteAsync("lost"u8.ToArray(), Token); // Nobody listens yet.
        Assert.Equal(0, guest.Interrupts);

        int changes = 0;
        port.Changed += _ => changes++;
        Assert.Equal(0, guest.Device.Open(1));
        Assert.True(port.IsOpen);
        Assert.Equal(Attached | TxEmpty, guest.Device.Status(1));
        Assert.Equal(0, guest.Device.Read(1, new byte[8]));

        await port.Stream.WriteAsync("hello "u8.ToArray(), Token);
        port.Stream.Write("world"u8);
        Assert.Equal(1, guest.Interrupts); // The event was still set: its interrupt is on the way.
        Assert.Equal(Attached | TxEmpty | EventRx, guest.Device.Status(1));
        Assert.Equal(Attached | TxEmpty, guest.Device.Status(1));
        byte[] taken = new byte[8];
        Assert.Equal(8, guest.Device.Read(1, taken));
        Assert.Equal("hello wo"u8.ToArray(), taken);
        Assert.Equal(3, guest.Device.Read(1, taken));
        Assert.Equal("rld"u8.ToArray(), taken[..3]);
        Assert.Equal(0, guest.Device.Read(1, taken));
        Assert.Equal(11, port.BytesToGuest);

        var reading = port.Stream.ReadAsync(new byte[16], Token);
        Assert.False(reading.IsCompleted);
        Assert.Equal(4, guest.Device.Write(1, "ping"u8));
        Assert.Equal(4, await reading);
        Assert.Equal(2, guest.Device.Write(1, "ab"u8));
        guest.Device.Close(1);
        Assert.False(port.IsOpen);
        Assert.Equal(2, changes);
        byte[] late = new byte[4];
        Assert.Equal(2, port.Stream.Read(late)); // What the guest sent is on the line.
        Assert.Equal("ab"u8.ToArray(), late[..2]);
        Assert.Equal(6, port.BytesFromGuest);
        Assert.Equal(2, guest.Device.Write(1, "zz"u8)); // A write outside a session is dropped.
        Assert.Equal(6, port.BytesFromGuest);

        guest.Device.Close();
        Assert.Equal(0, await port.Stream.ReadAsync(new byte[4], Token));
        Assert.Equal(-19, guest.Device.Open(1));
    }

    [Fact]
    public async Task AFullLineHoldsTheGuestUntilHalfOfItIsRead()
    {
        var guest = new Guest();
        var port = guest.Port(0);
        Assert.Equal(0, guest.Device.Open(0));
        byte[] chunk = new byte[40_000];
        Random.Shared.NextBytes(chunk);
        Assert.Equal(40_000, guest.Device.Write(0, chunk));
        Assert.Equal(VirtualSerialPort.FromGuestCapacity - 40_000, guest.Device.Write(0, chunk));
        Assert.Equal(0, guest.Device.Write(0, chunk));
        Assert.Equal(Attached | TxEmpty, guest.Device.Status(0));

        byte[] read = new byte[30_000];
        Assert.Equal(30_000, await port.Stream.ReadAsync(read, Token));
        Assert.Equal(chunk[..30_000], read);
        Assert.Equal(0, guest.Interrupts); // 35,536 bytes still wait.
        Assert.Equal(10_000, await port.Stream.ReadAsync(read.AsMemory(0, 10_000), Token));
        Assert.Equal(chunk[30_000..], read[..10_000]);
        Assert.Equal(1, guest.Interrupts);
        Assert.Equal(Attached | TxEmpty | EventTx, guest.Device.Status(0));
        // The ring wraps.
        Assert.Equal(40_000, guest.Device.Write(0, chunk));
        byte[] rest = new byte[VirtualSerialPort.FromGuestCapacity];
        int n = 0;
        while (n < 65_536) n += port.Stream.Read(rest, n, rest.Length - n);
        Assert.Equal(chunk[..25_536], rest[..25_536]);
        Assert.Equal(chunk, rest[25_536..]);
        Assert.Equal(1, guest.Interrupts); // No write was cut short since.
    }

    [Fact]
    public async Task AFullGuestHoldsTheHostsWritesUntilItReadsOrGoesAway()
    {
        var guest = new Guest();
        var port = guest.Port(0);
        Assert.Equal(0, guest.Device.Open(0));
        byte[] data = new byte[VirtualSerialPort.ToGuestCapacity + 1000];
        Random.Shared.NextBytes(data);
        var writing = port.Stream.WriteAsync(data, Token).AsTask();
        Assert.False(writing.IsCompleted);
        byte[] taken = new byte[512];
        var all = new List<byte>();
        while (all.Count < data.Length)
        {
            int n = guest.Device.Read(0, taken);
            all.AddRange(taken.AsSpan(0, n));
            if (n == 0) await Task.Delay(1, Token);
        }
        await writing.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(data, all);

        // A guest that closes takes nothing more: the writer goes on, and its bytes are lost.
        writing = port.Stream.WriteAsync(data, Token).AsTask();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var cancelled = port.Stream.WriteAsync(data, cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(writing.IsCompleted);
        guest.Device.Close(0);
        await writing.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(0, guest.Device.Open(0));
        Assert.Equal(0, guest.Device.Read(0, taken));
    }

    [Fact]
    public void SignalsSettingsAndErrorsReachTheOtherEnd()
    {
        var guest = new Guest();
        var port = guest.Port(0);
        port.CarrierDetect = true; // Levels are there for the open, without an interrupt.
        port.ReportErrors(SerialLineErrors.Parity);
        Assert.Equal(0, guest.Interrupts);
        Assert.Equal(0, guest.Device.Open(0));
        Assert.Equal(Attached | TxEmpty | Dcd, guest.Device.Status(0));

        port.ClearToSend = true;
        port.ClearToSend = true;
        port.DataSetReady = true;
        port.RingIndicator = true;
        port.CarrierDetect = false;
        Assert.Equal(1, guest.Interrupts);
        Assert.Equal(Attached | TxEmpty | Cts | Dsr | Ri | EventSignals, guest.Device.Status(0));
        Assert.True(port.ClearToSend && port.DataSetReady && port.RingIndicator && !port.CarrierDetect);
        port.SendBreak();
        port.ReportErrors(SerialLineErrors.Framing | SerialLineErrors.Parity | SerialLineErrors.Overrun);
        port.ReportErrors(SerialLineErrors.None);
        Assert.Equal(3, guest.Interrupts);
        Assert.Equal(Attached | TxEmpty | Cts | Dsr | Ri | EventBreak | EventFrame | EventParity | EventOverrun, guest.Device.Status(0));

        var seen = new List<(SerialSettings, bool, bool, bool)>();
        port.Changed += p => seen.Add((p.Settings, p.DataTerminalReady, p.RequestToSend, p.BreakAsserted));
        Assert.Equal(new SerialSettings(9600, 8, 1, SerialParity.None, false), port.Settings);
        guest.Device.Configure(0, 115200, 7 | 0x10 | 0x40 | 0x80);
        guest.Device.Configure(0, 115200, 7 | 0x10 | 0x40 | 0x80);
        guest.Device.SetSignals(0, 3);
        guest.Device.SetSignals(0, 3);
        guest.Device.SetSignals(0, 5);
        guest.Device.Configure(0, 0, 5 | 0x20); // B0 keeps the rate.
        var fast = new SerialSettings(115200, 7, 2, SerialParity.Even, true);
        Assert.Equal([(fast, false, false, false), (fast, true, true, false), (fast, true, false, true),
            (new SerialSettings(115200, 5, 1, SerialParity.Odd, false), true, false, true)], seen);
    }

    [Fact]
    public async Task AHangupEndsTheSessionAndADetachedPortRefusesTheNext()
    {
        var guest = new Guest();
        var port = guest.Port(0);
        Assert.Equal(0, guest.Device.Open(0));
        await port.Stream.WriteAsync(new byte[VirtualSerialPort.ToGuestCapacity], Token);
        var writing = port.Stream.WriteAsync("more"u8.ToArray(), Token).AsTask();
        Assert.False(writing.IsCompleted);
        Assert.Equal(Attached | TxEmpty | EventRx, guest.Device.Status(0));

        port.IsAttached = false;
        await writing.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(port.IsOpen);
        Assert.Equal(2, guest.Interrupts);
        Assert.Equal(TxEmpty | EventHangup, guest.Device.Status(0));
        Assert.Equal(0, guest.Device.Read(0, new byte[8])); // What was on its way is gone.
        Assert.Equal(5, guest.Device.Write(0, "after"u8)); // The session's later writes are dropped.
        Assert.Equal(0, port.BytesFromGuest);
        port.HangUp();
        port.SendBreak();
        port.ClearToSend = true;
        Assert.Equal(2, guest.Interrupts);
        guest.Device.Close(0);
        Assert.Equal(-19, guest.Device.Open(0));

        port.IsAttached = true;
        Assert.Equal(0, guest.Device.Open(0));
        Assert.True(port.IsOpen);
        Assert.Equal(Attached | TxEmpty | Cts, guest.Device.Status(0));
        port.HangUp();
        Assert.False(port.IsOpen);
        Assert.Equal(Attached | TxEmpty | Cts | EventHangup, guest.Device.Status(0));
    }
}
