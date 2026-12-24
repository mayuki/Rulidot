using System.Buffers.Binary;
using System.Threading.Channels;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The rulidot-bt transport under Linux's own Bluetooth core, which sets up an attached controller with HCI
/// commands and takes its events.
/// </summary>
public class BluetoothTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const ushort Reset = 0x0c03, ReadLocalFeatures = 0x1003, ReadLocalVersion = 0x1001, ReadAddress = 0x1009;

    /// <summary>An LE controller that answers the commands of the kernel's setup and nothing else.</summary>
    private sealed class Adapter : IBluetoothController
    {
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        private BluetoothSink? _sink;

        /// <summary>Takes commands without answering them, as a controller that hangs does.</summary>
        public bool Silent { get; init; }
        public BluetoothBus Bus => BluetoothBus.Usb;
        public BluetoothSink Sink => _sink!;

        public void Attach(BluetoothSink sink)
        {
            _sink = sink;
            _events.Writer.TryWrite("attach");
        }

        public void Open() => _events.Writer.TryWrite("open");
        public void Close() => _events.Writer.TryWrite("close");
        public void Detach() => _events.Writer.TryWrite("detach");

        public bool Send(ReadOnlySpan<byte> packet)
        {
            if (packet[0] != 1 || packet.Length < 4 || packet[3] != packet.Length - 4)
            {
                _events.Writer.TryWrite($"unexpected {Convert.ToHexString(packet)}");
                return true;
            }
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(packet[1..]);
            _events.Writer.TryWrite($"command {opcode:x4}");
            if (!Silent) Answer(opcode);
            return true;
        }

        // Command Complete with one command credit, or Command Status "unknown HCI command".
        private void Answer(ushort opcode)
        {
            ReadOnlySpan<byte> result = opcode switch
            {
                Reset or 0x0c01 /* Set Event Mask */ or 0x2001 /* LE Set Event Mask */ => [0],
                // No BR/EDR, LE supported.
                ReadLocalFeatures => [0, 0, 0, 0, 0, 0x60, 0, 0, 0],
                // Bluetooth 5.0, by nobody.
                ReadLocalVersion => [0, 9, 0, 0, 9, 0xff, 0xff, 0, 0],
                ReadAddress => [0, 0x21, 0x43, 0x65, 0x87, 0xa9, 0xcb],
                0x1002 /* Read Local Supported Commands: none of the optional ones */ => new byte[65],
                0x2002 /* LE Read Buffer Size: 8 packets of 251 bytes */ => [0, 251, 0, 8],
                0x2003 /* LE Read Local Supported Features */ or 0x201c /* LE Read Supported States */ => new byte[9],
                _ => [],
            };
            byte[] packet = result.IsEmpty
                ? [4, 0x0f, 4, 1, 1, (byte)opcode, (byte)(opcode >> 8)]
                : [4, 0x0e, (byte)(3 + result.Length), 1, (byte)opcode, (byte)(opcode >> 8), .. result];
            Assert.True(_sink!.Packet(packet));
        }

        /// <summary>The controller's calls, in order, up to and including <paramref name="last"/>.</summary>
        public async Task<List<string>> UntilAsync(string last, TimeSpan? timeout = null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            limit.CancelAfter(timeout ?? BootedMachine.BootTimeout);
            List<string> seen = [];
            try
            {
                while (true)
                {
                    seen.Add(await _events.Reader.ReadAsync(limit.Token));
                    if (seen[^1] == last) return seen;
                }
            }
            catch (OperationCanceledException) when (!Token.IsCancellationRequested)
            {
                Assert.Fail($"The controller saw no \"{last}\" after: {string.Join(", ", seen)}");
                throw;
            }
        }
    }

    private static async Task<string> ReadAsync(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-c", command], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, $"{command}: {result.StandardOutput}{result.StandardError}");
        return result.StandardOutput;
    }

    // hci_register_dev and hci_unregister_dev run from a work item after the host's interrupt.
    private static async Task WaitForAsync(LinuxMachine machine, string test)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(BootedMachine.CommandTimeout);
        while (true)
        {
            var result = await machine.ExecuteAsync("sh", ["-c", test], cancellationToken: limit.Token);
            if (result.ExitCode == 0) return;
            await Task.Delay(20, limit.Token);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task TheGuestSetsUpAnAttachedControllerAndFollowsItsReplacement(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { EnableBluetooth = true, Cpus = cpus, UseKernelAssembly = saved });
        var bluetooth = Assert.IsType<BluetoothHost>(machine.Bluetooth);
        var first = new Adapter();
        bluetooth.Attach(first); // There at boot, as a dongle that was plugged in before.
        await machine.StartAsync(Token);

        // The kernel opens the adapter, sets it up and powers it off again, since nothing in the guest uses it.
        var setup = await first.UntilAsync("close");
        Assert.Equal(["attach", "open", $"command {Reset:x4}", $"command {ReadLocalFeatures:x4}", $"command {ReadLocalVersion:x4}", $"command {ReadAddress:x4}"], setup[..6]);
        Assert.DoesNotContain(setup, call => call.StartsWith("unexpected", StringComparison.Ordinal));
        Assert.Contains("command 2002", setup); // It took the controller for the LE one its features say it is.
        Assert.True(bluetooth.IsStarted);
        Assert.False(bluetooth.IsOpen);
        Assert.Equal(setup.Count - 3, bluetooth.PacketsFromGuest);
        Assert.Equal(bluetooth.PacketsFromGuest, bluetooth.PacketsToGuest);

        string log = await ReadAsync(machine, "dmesg | grep -e rulidot-bt -e 'Bluetooth: hci'; readlink /sys/class/bluetooth/hci0/device; grep -c rulidot-bt /proc/interrupts");
        Assert.Contains("rulidot-bt: host Bluetooth\n", log);
        Assert.Contains("rulidot-bt: controller attached as hci0\n", log);
        Assert.DoesNotContain("Bluetooth: hci0", log); // No command failed or timed out.
        Assert.EndsWith("/rulidot-bt\n1\n", log);
        Assert.Equal("1\n", await ReadAsync(machine, "ls /sys/class/bluetooth | wc -l"));

        // Unplugged: hci0 goes. Another controller: it comes back and is set up again.
        bluetooth.Detach();
        Assert.Equal(["detach"], await first.UntilAsync("detach"));
        await WaitForAsync(machine, "test ! -e /sys/class/bluetooth/hci0");
        var second = new Adapter();
        bluetooth.Attach(second);
        var again = await second.UntilAsync($"command {ReadAddress:x4}");
        Assert.Equal(["attach", "open", $"command {Reset:x4}"], again[..3]);
        await WaitForAsync(machine, "test -e /sys/class/bluetooth/hci0");

        // Replaced while the kernel uses it, and then lost.
        var third = new Adapter();
        bluetooth.Attach(third);
        Assert.Contains("detach", await second.UntilAsync("detach"));
        await third.UntilAsync("close");
        third.Sink.Lost("unplugged");
        await third.UntilAsync("detach");
        await WaitForAsync(machine, "test ! -e /sys/class/bluetooth/hci0");
        Assert.Null(bluetooth.Controller);
        Assert.Equal("3\n", await ReadAsync(machine, "dmesg | grep -c 'rulidot-bt: controller detached'"));
        Assert.Equal(cpus, machine.CpusStarted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AControllerThatHangsCanBeUnplugged(int cpus)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { EnableBluetooth = true, Cpus = cpus });
        var bluetooth = machine.Bluetooth!;
        await machine.StartAsync(Token);
        Assert.Equal("0\n", await ReadAsync(machine, "ls /sys/class/bluetooth | wc -l"));

        // The kernel waits for the answer to its first command. The detach does not wait with it.
        var silent = new Adapter { Silent = true };
        bluetooth.Attach(silent);
        Assert.Equal(["attach", "open", $"command {Reset:x4}"], await silent.UntilAsync($"command {Reset:x4}"));
        Assert.True(bluetooth.IsOpen);
        bluetooth.Detach();
        await WaitForAsync(machine, "test ! -e /sys/class/bluetooth/hci0");
        Assert.False(bluetooth.IsOpen);

        var adapter = new Adapter();
        bluetooth.Attach(adapter);
        await adapter.UntilAsync("close");
        Assert.Equal("", await ReadAsync(machine, "dmesg | grep 'rulidot-bt: controller not registered' || true"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RestoreReplacesTheGuestsAdapterWithWhatTheNewMachineHas(int cpus)
    {
        using var data = new MemoryStream();
        var before = new Adapter();
        await using (var machine = BootedMachine.CreateOrSkip(o => o with { EnableBluetooth = true, Cpus = cpus }))
        {
            machine.Bluetooth!.Attach(before);
            await machine.StartAsync(Token);
            await before.UntilAsync($"command {ReadAddress:x4}");
            await WaitForAsync(machine, "test -e /sys/class/bluetooth/hci0");
            var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            snapshot.WriteTo(data);
        }
        await before.UntilAsync("detach"); // The machine ended.
        data.Position = 0;
        var saved = KernelSnapshot.ReadFrom(data);
        Assert.Equal(new BluetoothSnapshot(Started: true, LastId: 1), saved.Devices.Bluetooth);
        await using (var mismatch = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Restore = saved }))
        {
            var error = await Assert.ThrowsAsync<SnapshotException>(() => mismatch.StartAsync(Token));
            Assert.Contains("Bluetooth", error.Message);
        }

        // The new host knows nothing of the old controller: the guest sees a detach and an attach.
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, EnableBluetooth = true, Restore = saved });
        var after = new Adapter();
        restored.Bluetooth!.Attach(after);
        await restored.StartAsync(Token);
        var setup = await after.UntilAsync("close");
        Assert.Equal(["attach", "open", $"command {Reset:x4}"], setup[..3]);
        string log = await ReadAsync(restored, "dmesg | grep rulidot-bt");
        Assert.EndsWith("rulidot-bt: controller detached\nrulidot-bt: controller attached as hci0\n", StripTimes(log));
        Assert.Equal(1, StripTimes(log).Split("rulidot-bt: host Bluetooth\n").Length - 1); // Restore ran no initcall.

        // A restored machine with no controller: the adapter of the snapshot only goes.
        await using var empty = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, EnableBluetooth = true, Restore = saved });
        await empty.StartAsync(Token);
        await WaitForAsync(empty, "test ! -e /sys/class/bluetooth/hci0");
    }

    private static string StripTimes(string dmesg) => string.Concat(dmesg.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line[(line.IndexOf("] ", StringComparison.Ordinal) + 2)..] + "\n"));

    [Fact]
    public async Task WithoutBluetoothTheKernelRegistersNothing()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(Token);
        Assert.Null(machine.Bluetooth);
        Assert.Equal("0\n0\n", await ReadAsync(machine, "ls /sys/class/bluetooth | wc -l; grep -c rulidot-bt /proc/interrupts || true"));
        Assert.Contains("rulidot-bt: no host Bluetooth", await ReadAsync(machine, "dmesg | grep rulidot-bt"));
    }
}
