using System.Text.Json;
using Rulidot.Devices;

namespace Rulidot.Host.Test;

public class BluetoothHostTests
{
    private const int Receive = 1, Room = 2, Change = 4;

    private sealed class Controller : IBluetoothController
    {
        public readonly List<string> Calls = [];
        public readonly List<byte[]> Packets = [];
        public BluetoothSink? Sink;
        public bool Full, Fails;
        public Action? OnOpen, OnDetach;
        public BluetoothBus Bus { get; init; } = BluetoothBus.Usb;

        public void Attach(BluetoothSink sink)
        {
            if (Fails) throw new IOException("no adapter");
            (Sink, _) = (sink, Log("attach"));
        }

        public string[] Seen()
        {
            lock (Calls) return [.. Calls];
        }

        public bool Send(ReadOnlySpan<byte> packet)
        {
            if (Full) return false;
            Packets.Add(packet.ToArray());
            return true;
        }

        public void Open()
        {
            Log("open");
            OnOpen?.Invoke();
        }

        public void Close() => Log("close");

        public void Detach()
        {
            OnDetach?.Invoke();
            Log("detach");
        }

        private int Log(string call)
        {
            lock (Calls) Calls.Add(call);
            return 0;
        }
    }

    // The driver's end: the services that rulidot_bt binds on CPU 0.
    private sealed class Driver
    {
        public readonly BluetoothHost Host;
        public readonly List<string> Log = [];
        public int Interrupts;
        /// <summary>What the kernel does with an interrupt. It runs on the thread that raised it.</summary>
        public Action? OnInterrupt;
        private readonly Func<string, Delegate> _resolve;

        public Driver(bool enabled = true)
        {
            Host = new BluetoothHost(enabled, irq =>
            {
                Assert.Equal(BluetoothHost.Irq, irq);
                Interlocked.Increment(ref Interrupts);
                OnInterrupt?.Invoke();
            }, Log.Add);
            var services = new KernelHostServices();
            Host.RegisterServices(services);
            Assert.Null(services.For("rulidot_bt", 1));
            _resolve = services.For("rulidot_bt", 0)!;
        }

        public int Init() => Assert.IsType<Func<int>>(_resolve("Init"))();
        public (int Id, int Events) Status()
        {
            int status = Assert.IsType<Func<int>>(_resolve("Status"))();
            return (status >>> 16, status & 0xffff);
        }
        public int Info(int id) => Assert.IsType<Func<int, int>>(_resolve("Info"))(id);
        public int Open(int id) => Assert.IsType<Func<int, int>>(_resolve("Open"))(id);
        public void Close(int id) => Assert.IsType<Action<int>>(_resolve("Close"))(id);
        public int Send(int id, ReadOnlySpan<byte> packet) => Assert.IsType<Func<int, ReadOnlySpan<byte>, int>>(_resolve("Send"))(id, packet);
        public int RxLength(int id) => Assert.IsType<Func<int, int>>(_resolve("RxLength"))(id);
        public int Take(int id, Span<byte> destination) => Assert.IsType<Func<int, Span<byte>, int>>(_resolve("Receive"))(id, destination);
        public void Unknown() => Assert.Throws<MissingMethodException>(() => _resolve("Reset"));
    }

    [Fact]
    public void AMachineWithoutTheDeviceAnswersNoDevice()
    {
        var driver = new Driver(enabled: false);
        Assert.Equal(-19, driver.Init());
        Assert.False(driver.Host.IsStarted);
        Assert.Null(driver.Host.SaveState());
        driver.Unknown();
    }

    [Fact]
    public void AControllerAttachedBeforeBootIsThereWhenTheDriverStarts()
    {
        var driver = new Driver();
        var controller = new Controller();
        driver.Host.Attach(controller);
        Assert.True(controller.Sink!.Packet([4, 14, 4, 1, 3, 12, 0]));
        Assert.Equal(0, driver.Interrupts); // Nobody listens yet.
        Assert.Equal(1, driver.Init());
        Assert.True(driver.Host.IsStarted);
        Assert.Equal((1, Change | Receive), driver.Status());
        Assert.Equal((1, 0), driver.Status()); // The read cleared the events.
        Assert.Equal((int)BluetoothBus.Usb, driver.Info(1));
        Assert.Equal(7, driver.RxLength(1));
        Assert.Same(controller, driver.Host.Controller);
    }

    [Fact]
    public void PacketsCrossInBothDirectionsAndOnlyForTheAttachedId()
    {
        var driver = new Driver();
        var controller = new Controller();
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(controller);
        Assert.Equal(1, driver.Interrupts);
        Assert.Equal((1, Change), driver.Status());

        Assert.Equal(0, driver.Open(1));
        Assert.True(driver.Host.IsOpen);
        Assert.Equal(0, driver.Send(1, [1, 3, 12, 0]));
        Assert.Equal(0, driver.Send(1, [1])); // Not a packet: taken and dropped.
        Assert.Equal(new byte[][] { [1, 3, 12, 0] }, controller.Packets);
        Assert.Equal(1, driver.Host.PacketsFromGuest);

        Assert.False(controller.Sink!.Packet([4]));
        Assert.True(controller.Sink.Packet([4, 14, 4, 1, 3, 12, 0]));
        Assert.True(controller.Sink.Packet([2, 1, 0, 1, 0, 9]));
        Assert.Equal(3, driver.Interrupts);
        Assert.Equal((1, Receive), driver.Status());
        Span<byte> buffer = stackalloc byte[16];
        Assert.Equal(7, driver.RxLength(1));
        Assert.Equal(7, driver.Take(1, buffer));
        Assert.True(buffer[..7].SequenceEqual<byte>([4, 14, 4, 1, 3, 12, 0]));
        Assert.Equal(6, driver.Take(1, [])); // An empty destination drops the packet.
        Assert.Equal(0, driver.RxLength(1));
        Assert.Equal(1, driver.Host.PacketsToGuest);

        // Another id is refused, whatever the call.
        Assert.True(controller.Sink.Packet([4, 19, 1, 0]));
        Assert.Equal(-19, driver.Info(2));
        Assert.Equal(-19, driver.Open(2));
        Assert.Equal(-19, driver.Send(2, [1, 3, 12, 0]));
        Assert.Equal(-19, driver.Send(0, [1]));
        Assert.Equal(0, driver.RxLength(2));
        Assert.Equal(0, driver.Take(2, buffer));
        driver.Close(2);
        Assert.True(driver.Host.IsOpen);
        driver.Close(1);
        Assert.False(driver.Host.IsOpen);
        Assert.Equal(["attach", "open", "close"], controller.Calls);
    }

    [Fact]
    public void AFullControllerRefusesAndSignalsRoomLater()
    {
        var driver = new Driver();
        var controller = new Controller { Full = true };
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(controller);
        driver.Status();
        Assert.Equal(-11, driver.Send(1, [1, 3, 12, 0]));
        Assert.Equal(0, driver.Host.PacketsFromGuest);
        controller.Full = false;
        controller.Sink!.Ready();
        Assert.Equal(2, driver.Interrupts);
        Assert.Equal((1, Room), driver.Status());
        Assert.Equal(0, driver.Send(1, [1, 3, 12, 0]));
        Assert.Single(controller.Packets);

        // The guest takes its time: the controller is told when nothing more is kept.
        for (int i = 0; i < BluetoothHost.ReceiveLimit; i++) Assert.True(controller.Sink.Packet([4, 19, 1, (byte)i]));
        Assert.False(controller.Sink.Packet([4, 19, 1, 0]));
        Assert.Equal(4, driver.Take(1, stackalloc byte[4]));
        Assert.True(controller.Sink.Packet([4, 19, 1, 0]));
    }

    [Fact]
    public void ReplacingAControllerGivesTheGuestANewIdAndEndsTheOldOne()
    {
        var driver = new Driver();
        Controller first = new(), second = new() { Bus = BluetoothBus.Uart };
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(first);
        driver.Host.Attach(first); // Attached already.
        Assert.Equal(["attach"], first.Calls);
        Assert.Equal(0, driver.Open(1));
        Assert.True(first.Sink!.Packet([4, 19, 1, 0]));

        driver.Host.Attach(second);
        Assert.Equal(["attach", "open", "detach"], first.Calls);
        Assert.Equal((2, Change), driver.Status());
        Assert.False(driver.Host.IsOpen);
        Assert.Equal(-19, driver.Send(1, [1, 3, 12, 0]));
        Assert.Equal(0, driver.RxLength(2)); // What the old one sent went with it.
        Assert.Equal((int)BluetoothBus.Uart, driver.Info(2));
        // The old controller's sink is cut off.
        Assert.False(first.Sink.Packet([4, 19, 1, 0]));
        first.Sink.Ready();
        first.Sink.Lost();
        Assert.Equal((2, 0), driver.Status());
        Assert.Same(second, driver.Host.Controller);

        driver.Host.Detach();
        driver.Host.Detach();
        Assert.Equal(["attach", "detach"], second.Calls);
        Assert.Equal((0, Change), driver.Status());
        Assert.Null(driver.Host.Controller);
        Assert.False(second.Sink!.Packet([4, 19, 1, 0]));
        Assert.Empty(driver.Log);
    }

    [Fact]
    public async Task ALostControllerLeavesTheGuestAtOnceAndIsEndedOffItsThread()
    {
        var driver = new Driver();
        var controller = new Controller();
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(controller);
        driver.Status();
        controller.Sink!.Lost("unplugged");
        Assert.Equal((0, Change), driver.Status());
        Assert.Null(driver.Host.Controller);
        Assert.Equal(-19, driver.Send(1, [1, 3, 12, 0]));
        Assert.Equal(["[bluetooth] unplugged"], driver.Log);
        var ct = TestContext.Current.CancellationToken;
        while (true)
        {
            lock (controller.Calls)
                if (controller.Calls.Contains("detach")) break;
            await Task.Delay(5, ct);
        }

        // A controller that cannot start leaves nothing attached, and the next one works.
        var broken = new Controller { Fails = true };
        Assert.Throws<IOException>(() => driver.Host.Attach(broken));
        Assert.Null(driver.Host.Controller);
        Assert.Equal((0, 0), driver.Status());
        var next = new Controller();
        driver.Host.Attach(next);
        Assert.Equal((2, Change), driver.Status());
    }

    // The kernel runs on its own thread and can be through the attach work and at the adapter's open before the
    // attaching thread is back from raising the interrupt. Linux does not try a refused open again.
    [Fact]
    public void TheKernelOpensAControllerBeforeItsAttachReturns()
    {
        var driver = new Driver();
        Controller first = new(), second = new();
        Assert.Equal(1, driver.Init());
        List<(int Id, int Events, int Bus, int Open, int Sent)> kernel = [];
        driver.OnInterrupt = () => Task.Run(() =>
        {
            var (id, events) = driver.Status();
            kernel.Add((id, events, driver.Info(id), driver.Open(id), driver.Send(id, [1, 3, 12, 0])));
        }, TestContext.Current.CancellationToken).Wait(TestContext.Current.CancellationToken);

        driver.Host.Attach(first);
        Assert.Equal([(1, Change, (int)BluetoothBus.Usb, 0, 0)], kernel);
        Assert.Equal(["attach", "open"], first.Seen());
        Assert.Single(first.Packets);
        Assert.True(driver.Host.IsOpen);

        // A replacement interrupts twice: for the controller that goes, whose id is refused from then on, and
        // for the one that comes.
        driver.Host.Attach(second);
        Assert.Equal([(0, Change, -19, -19, -19), (2, Change, (int)BluetoothBus.Usb, 0, 0)], kernel[1..]);
        Assert.Equal(["attach", "open", "detach"], first.Seen());
        Assert.Equal(["attach", "open"], second.Seen());
        Assert.Single(second.Packets);
        Assert.Empty(driver.Log);
    }

    // A call of the kernel's is never made to wait for a controller that another thread detaches, and the
    // detach waits for a call that is under way.
    [Fact]
    public async Task ADetachWaitsForTheKernelsCallAndTheKernelNeverWaitsForADetach()
    {
        var ct = TestContext.Current.CancellationToken;
        var driver = new Driver();
        using var entered = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        var slow = new Controller { OnOpen = () => { entered.Set(); leave.Wait(ct); } };
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(slow);
        var open = Task.Run(() => driver.Open(1), ct);
        entered.Wait(ct);
        var detach = Task.Run(driver.Host.Detach, ct);
        while (driver.Status().Id != 0) await Task.Delay(1, ct); // Unlinked: the guest is told at once.
        Assert.Equal(["attach", "open"], slow.Seen());
        Assert.False(detach.IsCompleted);
        leave.Set();
        Assert.Equal(0, await open);
        await detach;
        Assert.Equal(["attach", "open", "detach"], slow.Seen());

        // The other way around: the id is stale while the controller's Detach runs, and the kernel is refused.
        entered.Reset();
        leave.Reset();
        var ending = new Controller { OnDetach = () => { entered.Set(); leave.Wait(ct); } };
        driver.Host.Attach(ending);
        detach = Task.Run(driver.Host.Detach, ct);
        entered.Wait(ct);
        Assert.Equal(-19, driver.Open(2));
        Assert.Equal(-19, driver.Send(2, [1, 3, 12, 0]));
        leave.Set();
        await detach;
        Assert.Equal(["attach", "detach"], ending.Seen());
        Assert.Empty(ending.Packets);
    }

    // A controller that reports its loss is detached before the next attach, of it or of another: the thread
    // pool's call may come late, and the controller then gets it from the attach.
    [Fact]
    public async Task ALostControllerIsDetachedBeforeItIsAttachedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var driver = new Driver();
        var controller = new Controller();
        Assert.Equal(1, driver.Init());
        for (int round = 1; round <= 50; round++)
        {
            driver.Host.Attach(controller);
            Assert.Equal(0, driver.Open(round));
            controller.Sink!.Lost();
            Assert.Equal(-19, driver.Open(round));
        }
        driver.Host.Attach(controller);
        string[] expected = [.. Enumerable.Repeat<string[]>(["attach", "open", "detach"], 50).SelectMany(calls => calls), "attach"];
        Assert.Equal(expected, controller.Seen());

        // Lost and not attached again: the thread pool ends it.
        controller.Sink!.Lost();
        while (controller.Seen()[^1] != "detach") await Task.Delay(5, ct);
        driver.Host.Detach();
        Assert.Equal(51, controller.Seen().Count(call => call == "detach"));
    }

    [Fact]
    public void ARestoredMachinesControllerHasAnIdTheSnapshotsKernelNeverSaw()
    {
        var driver = new Driver();
        Assert.Equal(1, driver.Init());
        driver.Host.Attach(new Controller());
        driver.Host.Attach(new Controller());
        var saved = driver.Host.SaveState();
        Assert.Equal(new BluetoothSnapshot(Started: true, LastId: 2), saved);

        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json))
            new DeviceSnapshots { Bluetooth = saved, Vsock = new VsockSnapshot(false, 0, 0) }.Write(writer);
        using var document = JsonDocument.Parse(json.ToArray());
        Assert.Equal(2, document.RootElement.GetProperty("bluetooth").GetProperty("lastId").GetInt32());
        var read = DeviceSnapshots.Read(document.RootElement);
        Assert.Equal(saved, read.Bluetooth);
        Assert.Null(read.Mismatch(vsock: true, network: false, default, shm: false, balloon: false, sound: false, soundIn: false, input: false, framebuffer: false, bluetooth: true));
        Assert.Contains("has a Bluetooth device", read.Mismatch(vsock: true, network: false, default, shm: false));
        Assert.Contains("has no Bluetooth device", (read with { Bluetooth = null }).Mismatch(true, false, default, false, false, false, false, false, framebuffer: false, bluetooth: true));

        // The restored kernel does not start its driver again. A controller attached before the restore moves on.
        var restored = new Driver();
        var controller = new Controller();
        restored.Host.Attach(controller);
        restored.Host.RestoreState(read.Bluetooth!);
        Assert.True(restored.Host.IsStarted);
        Assert.Equal((3, Change), restored.Status());
        Assert.True(controller.Sink!.Packet([4, 19, 1, 0]));
        Assert.Equal(1, restored.Interrupts);

        restored.Host.Shutdown();
        Assert.Equal(["attach", "detach"], controller.Calls);
        Assert.Throws<ObjectDisposedException>(() => restored.Host.Attach(new Controller()));
        restored.Host.Detach();
    }
}
