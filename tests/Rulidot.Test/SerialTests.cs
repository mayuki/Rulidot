using System.Text;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The guest's serial ports, /dev/ttyACM*, between the C# driver in the kernel (rulidot_serial) and the host's
/// <see cref="VirtualSerialPort"/>.
/// </summary>
public class SerialTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> Run(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-ec", BootedMachine.Script(command)], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        return result.StandardOutput;
    }

    private static async Task<string> Read(Stream stream, int count)
    {
        byte[] data = new byte[count];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(Limit);
        await stream.ReadExactlyAsync(data, limit.Token);
        return Encoding.Latin1.GetString(data);
    }

    private static async Task Until(Func<bool> condition, string failure)
    {
        long start = Environment.TickCount64;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 - start < Limit.TotalMilliseconds, failure);
            await Task.Delay(10, Token);
        }
    }

    // The guest takes an interrupt to see what the host did: ask until it has.
    private static async Task<string> Until(LinuxMachine machine, string command, Func<string, bool> condition)
    {
        long start = Environment.TickCount64;
        while (true)
        {
            string output = await Run(machine, command);
            if (condition(output)) return output;
            Assert.True(Environment.TickCount64 - start < Limit.TotalMilliseconds, $"{command}: {output}");
            await Task.Delay(20, Token);
        }
    }

    // How the restore test's reader ended: "eof" when its read found the end of the input, or failed with EIO, which
    // Linux answers to a read that the hangup meets on its way into the kernel. Anything else comes back with what
    // the reader and the kernel said.
    private static async Task<string> EndOfTheReader(LinuxMachine machine)
    {
        string done = await Until(machine, "cat /tmp/done 2> /dev/null || true", s => s.Length > 0);
        if (done == "eof 0\n") return "eof";
        string error = await Run(machine, "cat /tmp/err");
        if (done == "eof 1\n" && (error.Contains("I/O error", StringComparison.Ordinal) || error.Contains("Input/output error", StringComparison.Ordinal))) return "eof";
        return done + error + await Run(machine, "dmesg | tail -n 20");
    }

    private static Task<string> LineInfo(LinuxMachine machine, int line, Func<string, bool> condition)
        => Until(machine, $"grep '^{line}:' /proc/tty/driver/rulidot-serial", condition);

    [Fact]
    public async Task WithoutHostPortsTheDriverRegistersNoTty()
    {
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions { MemoryMiB = 128 });
        await machine.StartAsync(Token);
        Assert.Empty(machine.SerialPorts);
        await Run(machine, """
            test ! -e /dev/ttyACM0
            ! grep -F rulidot-serial /proc/tty/drivers /proc/interrupts
            dmesg | grep -F 'rulidot-serial: no host serial ports'
            """);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BytesSettingsSignalsAndErrorsCrossTheLine(int cpus)
    {
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions { Cpus = cpus, MemoryMiB = 128, SerialPorts = 2 });
        await machine.StartAsync(Token);
        Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
        Assert.Equal(2, machine.SerialPorts.Count);
        var (other, port) = (machine.SerialPorts[0], machine.SerialPorts[1]);
        Assert.Equal("/dev/ttyACM1", port.DevicePath);
        await Run(machine, """
            dmesg | grep -F 'rulidot-serial: 2 host serial port(s)'
            grep -F rulidot-serial /proc/interrupts
            grep -F rulidot-serial /proc/tty/drivers
            test -c /dev/ttyACM0
            test -c /dev/ttyACM1
            test ! -e /dev/ttyACM2
            """);
        Assert.Equal(cpus, machine.CpusStarted);

        // The line settings reach the host, and a close drops DTR (HUPCL).
        int changes = 0;
        other.Changed += _ => Interlocked.Increment(ref changes);
        await Run(machine, "stty -F /dev/ttyACM0 19200 cs7 parenb -parodd cstopb crtscts");
        Assert.Equal(new SerialSettings(19200, 7, 2, SerialParity.Even, true), other.Settings);
        await Until(() => !other.IsOpen && !other.DataTerminalReady, "the port stayed open, or kept DTR after its close");
        Assert.True(Volatile.Read(ref changes) >= 3, $"{changes} changes");
        Assert.False(port.IsOpen);

        // A program that holds the port open and copies what arrives to its output. (dd, which reads and writes:
        // busybox's cat uses sendfile, which keeps the output pipe's lock while it waits for the tty, and the
        // pipe's reader then gets a chunk only when the next one arrives.)
        await using var holder = await machine.SpawnAsync("sh", ["-c", BootedMachine.Script("""
            trap '' HUP
            exec 3<>/dev/ttyACM1
            stty raw -echo 115200 <&3
            echo ready
            dd bs=1024 <&3 2> /dev/null
            echo "eof $?"
            """)], cancellationToken: Token);
        Assert.Equal("ready\n", await Read(holder.StandardOutput, 6));
        Assert.True(port.IsOpen);
        // (another CPU leaves its signals to CPU 0: they arrive a moment later)
        await Until(() => port.DataTerminalReady && port.RequestToSend, "the open did not raise DTR and RTS");
        Assert.False(port.BreakAsserted);
        Assert.Equal(new SerialSettings(115200, 8, 1, SerialParity.None, false), port.Settings);

        // Bytes both ways. A second program shares the tty with the first.
        await port.Stream.WriteAsync("to the guest"u8.ToArray(), Token);
        Assert.Equal("to the guest", await Read(holder.StandardOutput, 12));
        Assert.Equal(12, port.BytesToGuest);
        await Run(machine, "printf 'to the host' > /dev/ttyACM1");
        Assert.Equal("to the host", await Read(port.Stream, 11));
        Assert.Equal(11, port.BytesFromGuest);
        Assert.True(port.IsOpen);
        Assert.Equal(0, other.BytesFromGuest + other.BytesToGuest);

        // More than either end keeps: each side waits for the other to read.
        string numbers = string.Concat(Enumerable.Range(1, 30000).Select(i => $"{i}\n"));
        var writing = Run(machine, "seq 1 30000 > /dev/ttyACM1");
        Assert.Equal(numbers, await Read(port.Stream, numbers.Length));
        await writing;
        byte[] letters = new byte[150_000];
        for (int i = 0; i < letters.Length; i++) letters[i] = (byte)('a' + i % 26);
        var sending = port.Stream.WriteAsync(letters, Token).AsTask();
        Assert.Equal(Encoding.Latin1.GetString(letters), await Read(holder.StandardOutput, letters.Length));
        await sending;

        // The modem's signals, as TIOCMGET reads them
        (port.ClearToSend, port.DataSetReady, port.RingIndicator) = (true, true, true);
        string info = await LineInfo(machine, 1, s => s.Contains("|RI", StringComparison.Ordinal));
        Assert.Contains(" RTS|CTS|DTR|DSR|RI", info);
        Assert.Contains($" tx:{11 + numbers.Length} rx:{12 + letters.Length} ", info);
        (port.CarrierDetect, port.RingIndicator) = (true, false);
        info = await LineInfo(machine, 1, s => s.Contains("|CD", StringComparison.Ordinal));
        Assert.Contains(" RTS|CTS|DTR|DSR|CD", info);
        Assert.DoesNotContain("|RI", info);
        // (the tty is CLOCAL: losing the carrier does not hang it up)
        port.CarrierDetect = false;
        await LineInfo(machine, 1, s => !s.Contains("|CD", StringComparison.Ordinal));
        Assert.True(port.IsOpen);

        // B0 drops DTR and RTS, a speed raises them again
        await Run(machine, "stty -F /dev/ttyACM1 0");
        await Until(() => !port.DataTerminalReady && !port.RequestToSend, "B0 did not drop DTR and RTS");
        Assert.True(port.IsOpen);
        await Run(machine, "stty -F /dev/ttyACM1 57600");
        await Until(() => port.DataTerminalReady && port.RequestToSend, "a speed did not raise DTR and RTS");
        Assert.Equal(57600, port.Settings.BaudRate);

        // Receive errors count. A raw tty reads a break and an overrun as a NUL each, as from a 8250, and
        // without INPCK nothing of the other two.
        port.SendBreak();
        port.ReportErrors(SerialLineErrors.Framing | SerialLineErrors.Parity | SerialLineErrors.Overrun);
        await port.Stream.WriteAsync("after"u8.ToArray(), Token);
        Assert.Equal("\0\0after", await Read(holder.StandardOutput, 7));
        Assert.Contains(" fe:1 pe:1 brk:1 oe:1 ", await LineInfo(machine, 1, s => s.Contains("oe:", StringComparison.Ordinal)));

        // An unplugged device hangs the tty up: the reader gets the end of the input
        port.HangUp();
        Assert.Equal("eof 0\n", await Read(holder.StandardOutput, 6));
        Assert.Equal(0, (await holder.Exited.WaitAsync(Limit, Token)).ExitCode);
        await Until(() => !port.IsOpen && !port.DataTerminalReady, "the port stayed open after its hangup");

        // Without a device the open fails, and with one again the port works as before
        port.IsAttached = false;
        var refused = await machine.ExecuteAsync("sh", ["-c", "cat /dev/ttyACM1"], cancellationToken: Token);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("No such device", refused.StandardError);
        Assert.False(port.IsOpen);
        port.IsAttached = true;
        await Run(machine, "printf again > /dev/ttyACM1");
        Assert.Equal("again", await Read(port.Stream, 5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARestoredMachineHangsUpThePortsThatWereOpenAndOpensThemAgain(int cpus)
    {
        var options = new LinuxMachineOptions { Cpus = cpus, MemoryMiB = 128, SerialPorts = 2 };
        KernelSnapshot snapshot;
        await using (var machine = LinuxMachine.Create(options))
        {
            await machine.StartAsync(Token);
            var port = machine.SerialPorts[1];
            // A reader of its own session, which outlives the command that starts it
            await Run(machine, """
                setsid sh -c 'trap "" HUP; exec 3<>/dev/ttyACM1; stty raw -echo 38400 <&3; cat <&3 > /tmp/got 2> /tmp/err; echo "eof $?" > /tmp/done' < /dev/null > /dev/null 2>&1 &
                """);
            await Until(() => port.IsOpen && port.Settings.BaudRate == 38400, "the guest did not open the port");
            await port.Stream.WriteAsync("before"u8.ToArray(), Token);
            // (the reader's shell makes the file after it has set the line up)
            await Until(machine, "cat /tmp/got 2> /dev/null || true", s => s == "before");
            await Run(machine, "test ! -e /tmp/done");
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            Assert.Equal(0, await port.Stream.ReadAsync(new byte[1], Token));
        }

        // The host's end is new: what was open in the snapshot has lost its device and hangs up. The reader's read
        // starts again while the tty's work hangs up, so it ends at the end of the input or, rarely, with EIO.
        await using (var restored = LinuxMachine.Create(options with { Restore = snapshot }))
        {
            await restored.StartAsync(Token);
            var port = restored.SerialPorts[1];
            Assert.Equal("eof", await EndOfTheReader(restored));
            Assert.Equal("before", await Run(restored, "cat /tmp/got"));
            Assert.False(port.IsOpen);

            await Run(restored, "printf again > /dev/ttyACM1");
            Assert.Equal("again", await Read(port.Stream, 5));
            var reading = Run(restored, "exec 3<>/dev/ttyACM1; stty raw -echo 9600 <&3; head -c 4 <&3");
            await Until(() => port.IsOpen && port.Settings.BaudRate == 9600, "the restored guest did not open the port");
            await port.Stream.WriteAsync("back"u8.ToArray(), Token);
            Assert.Equal("back", await reading);
        }

        // A machine with fewer ports than the snapshot's has the snapshot's ttys, the missing ones without a device.
        await using var fewer = LinuxMachine.Create(options with { SerialPorts = 1, Restore = snapshot });
        await fewer.StartAsync(Token);
        Assert.Single(fewer.SerialPorts);
        Assert.Equal("eof", await EndOfTheReader(fewer));
        var refused = await fewer.ExecuteAsync("sh", ["-c", "cat /dev/ttyACM1"], cancellationToken: Token);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("No such device", refused.StandardError);
        await Run(fewer, "stty -F /dev/ttyACM0 raw; printf first > /dev/ttyACM0");
        Assert.Equal("first", await Read(fewer.SerialPorts[0].Stream, 5));
    }
}
