using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rulidot.Kernel.Modules.Serial;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotSerialDriverTests
{
    // The status word and the driver's flags, as the host and Linux see them.
    private const int Cts = 1, Dsr = 2, Dcd = 4, Ri = 8, Attached = 1 << 4, TxEmpty = 1 << 5;
    private const int EventRx = 1 << 8, EventTx = 1 << 9, EventSignals = 1 << 11, EventHangup = 1 << 12;
    private const int EventBreak = 1 << 16, EventFrame = 1 << 17, EventParity = 1 << 18, EventOverrun = 1 << 19;
    private const uint Open = 1, Hung = 2, TxFull = 8, RxPending = 16, RxStopped = 32, Throttled = 64, SignalsDirty = 128;
    private const int Inpck = 1 << 8, Ignbrk = 1 << 9, Brkint = 1 << 10, Ignpar = 1 << 12, Cread = 1 << 13;

    /// <summary>
    /// Linux and the host for the driver. Every Linux delegate is checked against the same ABI as the linker.
    /// The CPUs' driver instances share this kernel memory, but only the primary has a host binding.
    /// </summary>
    private sealed class Machine
    {
        private const int StateBase = 64, StateStride = 1024, RxOffset = 32, XCharBase = 8, Fifo = 3200;
        private readonly byte[] _memory = GC.AllocateArray<byte>(8192, pinned: true);
        public readonly List<string> Linux = [];
        public readonly List<string> Host = [];
        public readonly Queue<byte[]> FromHost = new();
        public readonly List<byte> ToHost = [], ToTty = [];
        public readonly List<int> Retries = [];
        public int HostPorts = 2, Registered, Locked, Kicks, Flips, Wakeups;
        public int PrepareError, RegisterError, RequestError, AddError = 0, AddFailsAt = -1, OpenError;
        public int Status = Attached | TxEmpty, HostRoom = int.MaxValue, TtyRoom = int.MaxValue;
        public byte[] Fifo0 = [];
        public bool TxStopped;

        public Span<byte> State(int line) => _memory.AsSpan(StateBase + line * StateStride, RxOffset + 512);
        public uint Levels(int line) => BinaryPrimitives.ReadUInt32LittleEndian(State(line));
        public uint Flags(int line) => BinaryPrimitives.ReadUInt32LittleEndian(State(line)[8..]);
        public int OpenErrorOf(int line) => BinaryPrimitives.ReadInt32LittleEndian(State(line)[12..]);
        public long Address(int line) => StateBase + line * StateStride;
        public ref byte XChar(int line) => ref _memory[XCharBase + line];

        public RulidotSerialDriver Bind(bool primary = true)
        {
            var driver = SerialProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["prepare"] = new Func<int, int>(ports => { Linux.Add($"prepare {ports}"); return PrepareError; }),
                ["release"] = new Action(() => Linux.Add("release")),
                ["register_driver"] = new Func<int>(() => { Linux.Add("driver"); return RegisterError; }),
                ["unregister_driver"] = new Action(() => Linux.Add("undriver")),
                ["request"] = new Func<int>(() => { Linux.Add("irq"); return RequestError; }),
                ["unrequest"] = new Action(() => Linux.Add("unirq")),
                ["add"] = new Func<int, int>(line =>
                {
                    if (line == AddFailsAt) return AddError;
                    Registered = line + 1;
                    return 0;
                }),
                ["notify"] = new Action(() => Linux.Add("notify")),
                ["count"] = new Func<int>(() => Registered),
                ["state"] = new Func<int, long>(Address),
                ["lock"] = new Func<int, long>(line => { Assert.Equal(0, Locked++); return 0x55 + line; }),
                ["unlock"] = new Action<int, long>((line, flags) => { Assert.Equal(0x55 + line, flags); Assert.Equal(0, --Locked); }),
                ["kick"] = new Action(() => Kicks++),
                ["retry"] = new Action<int>(Retries.Add),
                ["hangup"] = new Action<int>(line => Linux.Add($"hangup {line}")),
                ["modem_changed"] = new Action<int, int, int>((line, changed, levels) => Linux.Add($"modem {line} {changed} {levels}")),
                ["rx_event"] = new Func<int, int, int, int>((line, kind, report) => { Linux.Add($"event {kind} {report}"); return report == 0 ? 0 : 1; }),
                ["rx_room"] = new Func<int, int>(_ => TtyRoom),
                ["rx_push"] = new Action<int, int, int>((line, count, drop) =>
                {
                    if (drop == 0) ToTty.AddRange(State(line).Slice(RxOffset, count));
                    else Linux.Add($"dropped {count}");
                }),
                ["rx_flip"] = new Action<int>(_ => Flips++),
                ["x_char"] = new Func<int, long>(line => XChar(line) != 0 ? XCharBase + line : 0),
                ["x_char_sent"] = new Action<int>(line => XChar(line) = 0),
                ["tx_pending"] = new Func<int, int>(line =>
                {
                    if (TxStopped) return 0;
                    Fifo0.CopyTo(_memory.AsSpan(Fifo));
                    BinaryPrimitives.WriteUInt64LittleEndian(State(line)[24..], Fifo);
                    return Fifo0.Length;
                }),
                ["tx_advance"] = new Action<int, int>((_, count) => Fifo0 = Fifo0[count..]),
                ["tx_wakeup"] = new Action<int>(_ => Wakeups++),
                ["tx_idle"] = new Func<int, int>(line => XChar(line) == 0 && Fifo0.Length == 0 ? 1 : 0),
            };
            Delegate Resolve(string name) => exports[name[(SerialProvider.ImportModule.Length + 1)..]];
            SerialProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Services);
            driver.Attach(Marshal.UnsafeAddrOfPinnedArrayElement(_memory, 0), (ulong)_memory.Length);
            return driver;
        }

        public Delegate Services(string name) => name switch
        {
            "Init" => new Func<int>(() => HostPorts),
            "Open" => new Func<int, int>(line => { Host.Add($"open {line}"); return OpenError; }),
            "Close" => new Action<int>(line => Host.Add($"close {line}")),
            "Configure" => new Action<int, int, int>((line, baud, settings) => Host.Add($"configure {baud} {settings:x}")),
            "Write" => new Func<int, ReadOnlySpan<byte>, int>((line, data) =>
            {
                // (start_tx comes with the port's lock held by serial_core, which this Linux does not count)
                int n = Math.Min(data.Length, HostRoom);
                ToHost.AddRange(data[..n]);
                HostRoom -= n;
                return n;
            }),
            "Read" => new Func<int, Span<byte>, int>((line, destination) =>
            {
                Assert.Equal(1, Locked);
                if (!FromHost.TryDequeue(out byte[]? chunk)) return 0;
                Assert.True(chunk.Length <= destination.Length);
                chunk.CopyTo(destination);
                return chunk.Length;
            }),
            "SetSignals" => new Action<int, int>((line, signals) => Host.Add($"signals {signals}")),
            "Status" => new Func<int, int>(line =>
            {
                int status = Status;
                Status &= Cts | Dsr | Dcd | Ri | Attached | TxEmpty;
                return status;
            }),
            _ => throw new MissingMethodException(name),
        };

        public RulidotSerialDriver Started(int line = 0)
        {
            var driver = Bind();
            Assert.Equal(HostPorts, driver.Init());
            Assert.Equal(0, driver.Startup(Address(line), line));
            Linux.Clear();
            Host.Clear();
            return driver;
        }
    }

    [Theory]
    [InlineData(-12, 0, 0, -1, -12, "prepare 2")]
    [InlineData(0, -16, 0, -1, -16, "prepare 2,driver,release")]
    [InlineData(0, 0, -16, -1, -16, "prepare 2,driver,irq,undriver,release")]
    [InlineData(0, 0, 0, 0, -28, "prepare 2,driver,irq,unirq,undriver,release")]
    [InlineData(0, 0, 0, 1, 1, "prepare 2,driver,irq,notify")]
    [InlineData(0, 0, 0, -1, 2, "prepare 2,driver,irq,notify")]
    public void InitUnwindsOnlyAcquiredResourcesAndKeepsThePortsBeforeAFailure(int prepare, int register, int request, int failingPort, int result, string calls)
    {
        var m = new Machine { PrepareError = prepare, RegisterError = register, RequestError = request, AddFailsAt = failingPort, AddError = -28 };
        Assert.Equal(result, m.Bind().Init());
        Assert.Equal(calls, string.Join(',', m.Linux));
        Assert.Equal(Math.Max(result, 0), m.Registered);
    }

    [Fact]
    public void ADeviceWithoutPortsNeedsNoLinuxCallsAndTheHostsPortsAreCapped()
    {
        var driver = SerialProvider.Open();
        var m = new Machine { HostPorts = 0 };
        driver.BindHostServices(m.Services);
        Assert.Equal(-19, driver.Init());
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Init());
        m.HostPorts = 9;
        Assert.Equal(4, m.Bind().Init());
        Assert.Equal("prepare 4", m.Linux[0]);
    }

    [Fact]
    public void StartupOpensThePortAndKeepsTheHostsRefusalForTheTtysOpen()
    {
        var m = new Machine { OpenError = -19, Status = Attached | TxEmpty | Dcd | EventRx };
        var driver = m.Bind();
        Assert.Equal(-19, driver.Startup(m.Address(1), 1));
        Assert.Equal(-19, m.OpenErrorOf(1));
        Assert.Equal(0u, m.Flags(1) & Open);
        driver.Interrupt(); // Nothing is registered, and a closed port is not served.
        Assert.Equal(["open 1"], m.Host);

        m.OpenError = 0;
        m.FromHost.Enqueue("hi"u8.ToArray());
        Assert.Equal(0, driver.Startup(m.Address(1), 1));
        Assert.Equal(0, m.OpenErrorOf(1));
        Assert.Equal(Open, m.Flags(1));
        Assert.Equal((uint)(Attached | TxEmpty | Dcd), m.Levels(1));
        Assert.Equal("hi"u8.ToArray(), m.ToTty); // The first service takes what the host already has.
        Assert.Empty(m.Linux); // The levels at the open are no change.
        Assert.Equal(1, m.Flips);
        Assert.Equal(0, m.Locked);
    }

    [Fact]
    public void OutputStopsAtAShortWriteAndGoesOnAfterTheRoomEvent()
    {
        var m = new Machine();
        var driver = m.Started();
        m.Fifo0 = "hello world"u8.ToArray();
        m.HostRoom = 5;
        m.XChar(0) = 0x13;
        driver.StartTx(m.Address(0), 0, 0);
        Assert.Equal((byte[])[0x13, .. "hell"u8], m.ToHost); // XOFF goes ahead of the FIFO.
        Assert.Equal(0, m.XChar(0));
        Assert.Equal(Open | TxFull, m.Flags(0));
        Assert.Equal(1, m.Wakeups);
        Assert.Equal(0, driver.TxEmpty(m.Address(0), 0));

        m.HostRoom = 100;
        driver.StartTx(m.Address(0), 0, 0); // Nothing is offered until the host has room.
        Assert.Equal(5, m.ToHost.Count);
        m.Status |= EventTx;
        driver.Interrupt();
        Assert.Equal((byte[])[0x13, .. "hello world"u8], m.ToHost);
        Assert.Equal(Open, m.Flags(0));
        Assert.Equal(1, driver.TxEmpty(m.Address(0), 0));
        m.Status &= ~TxEmpty; // The host still holds bytes.
        Assert.Equal(0, driver.TxEmpty(m.Address(0), 0));

        m.Fifo0 = "x"u8.ToArray();
        m.TxStopped = true; // Flow control: the FIFO stays.
        driver.StartTx(m.Address(0), 0, 0);
        m.XChar(0) = 0x11;
        m.HostRoom = 0;
        driver.StartTx(m.Address(0), 0, 0); // Not even XON fits.
        Assert.Equal(0x11, m.XChar(0));
        Assert.Equal(12, m.ToHost.Count);
        Assert.Equal(Open | TxFull, m.Flags(0));
    }

    [Fact]
    public void InputWaitsForTheTtyAndTheLineDisciplineAndYieldsAfterItsBudget()
    {
        var m = new Machine { TtyRoom = 0 };
        var driver = m.Started();
        m.FromHost.Enqueue("abc"u8.ToArray());
        m.Status |= EventRx;
        driver.Interrupt();
        Assert.Empty(m.ToTty);
        Assert.Equal([10], m.Retries); // The host keeps the bytes.
        Assert.Equal(Open | RxPending, m.Flags(0));

        m.TtyRoom = 3;
        driver.Throttle(m.Address(0), 0, 1, 0);
        driver.Interrupt();
        Assert.Empty(m.ToTty);
        Assert.Equal(Open | RxPending | Throttled, m.Flags(0));
        driver.Throttle(m.Address(0), 0, 0, 0);
        Assert.Equal("abc"u8.ToArray(), m.ToTty);
        Assert.Equal(Open, m.Flags(0));
        Assert.Equal(1, m.Flips);

        for (int i = 0; i < 130; i++) m.FromHost.Enqueue([(byte)i]);
        m.Status |= EventRx;
        driver.Interrupt();
        Assert.Equal(3 + 128, m.ToTty.Count);
        Assert.Equal([10, 0], m.Retries); // More may be waiting: let others run first.
        driver.Interrupt();
        Assert.Equal(3 + 130, m.ToTty.Count);
        Assert.Equal(Open, m.Flags(0));

        driver.StopRx(m.Address(0)); // The port is on its way down.
        m.FromHost.Enqueue("late"u8.ToArray());
        m.Status |= EventRx;
        driver.Interrupt();
        Assert.Equal(3 + 130, m.ToTty.Count);
        Assert.Equal(Open | RxPending | RxStopped, m.Flags(0));
    }

    [Theory]
    [InlineData(Cread, "event 0 1,event 1 0,event 2 0,event 3 2", false)]
    [InlineData(Cread | Inpck | Brkint, "event 0 2,event 1 2,event 2 2,event 3 2", false)]
    [InlineData(Cread | Inpck | Ignpar, "event 0 1,event 1 0,event 2 0,event 3 2", false)]
    [InlineData(Cread | Ignbrk | Ignpar, "event 0 0,event 1 0,event 2 0,event 3 0", false)]
    [InlineData(0, "event 0 1,event 1 0,event 2 0,event 3 2,dropped 3", true)]
    public void ReceiveErrorsComeBeforeTheDataAndFollowTermios(int mode, string calls, bool dropped)
    {
        var m = new Machine();
        var driver = m.Started();
        driver.Configure(m.Address(0), 0, 115200, mode | 8 | 0x80);
        Assert.Equal(["configure 115200 88"], m.Host); // The tty's wishes stay in the driver.
        m.FromHost.Enqueue("abc"u8.ToArray());
        m.Status |= EventRx | EventBreak | EventFrame | EventParity | EventOverrun;
        driver.Interrupt();
        Assert.Equal(calls, string.Join(',', m.Linux));
        Assert.Equal(dropped ? [] : "abc"u8.ToArray(), m.ToTty);
        Assert.Equal(1, m.Flips);
    }

    [Fact]
    public void ModemSignalsAreReportedPerEdgeAndSentWholeEveryTime()
    {
        var m = new Machine { Status = Attached | TxEmpty | Cts };
        var driver = m.Started();
        m.Status |= Dcd | EventSignals;
        driver.Interrupt();
        m.Status = Attached | TxEmpty | Dcd | Ri | EventSignals;
        driver.Interrupt();
        driver.Interrupt();
        Assert.Equal([$"modem 0 {Dcd} {Cts | Dcd}", $"modem 0 {Cts | Ri} {Dcd | Ri}"], m.Linux);

        driver.SetSignals(m.Address(0), 0, 3, 0);
        driver.Break(m.Address(0), 0, 1);
        driver.SetSignals(m.Address(0), 0, 1, 0);
        driver.Break(m.Address(0), 0, 0);
        Assert.Equal(["signals 3", "signals 7", "signals 5", "signals 1"], m.Host);
        driver.SetSignals(m.Address(1), 1, 3, 0); // Kept for the port's open.
        Assert.Equal(4, m.Host.Count);
    }

    [Fact]
    public void AnotherCpuLeavesTheHostToCpu0()
    {
        var m = new Machine();
        var primary = m.Started();
        var secondary = m.Bind(primary: false);
        m.Fifo0 = "data"u8.ToArray();
        secondary.SetSignals(m.Address(0), 0, 2, 1);
        secondary.StartTx(m.Address(0), 0, 1);
        secondary.Throttle(m.Address(0), 0, 1, 1);
        secondary.Throttle(m.Address(0), 0, 0, 1);
        Assert.Equal(3, m.Kicks);
        Assert.Empty(m.Host);
        Assert.Empty(m.ToHost);
        Assert.Equal(Open | SignalsDirty, m.Flags(0));
        primary.Interrupt();
        Assert.Equal(["signals 2"], m.Host);
        Assert.Equal("data"u8.ToArray(), m.ToHost);
        Assert.Equal(Open, m.Flags(0));
        // The signals another CPU drops for a close reach the host before the close does.
        secondary.SetSignals(m.Address(0), 0, 0, 1);
        primary.Shutdown(m.Address(0), 0);
        Assert.Equal(["signals 2", "signals 0", "close 0"], m.Host);
        Assert.Equal(0u, m.Flags(0));
        Assert.Equal(0, m.Locked);
    }

    [Fact]
    public void AHangupEndsTheSessionUntilShutdownAndARestoreHangsUpOpenPorts()
    {
        var m = new Machine();
        var driver = m.Started();
        m.Fifo0 = "lost"u8.ToArray();
        m.FromHost.Enqueue("lost"u8.ToArray());
        m.Status |= EventHangup | EventRx | EventTx;
        driver.Interrupt();
        Assert.Equal(["hangup 0"], m.Linux);
        Assert.Equal(Open | Hung, m.Flags(0));
        driver.Interrupt();
        driver.StartTx(m.Address(0), 0, 0);
        driver.SetSignals(m.Address(0), 0, 0, 0); // HUPCL. The host's end shows what the tty set last.
        Assert.Equal(1, driver.TxEmpty(m.Address(0), 0)); // Nothing more will leave: the tty may close.
        Assert.Empty(m.ToHost);
        Assert.Empty(m.ToTty);
        Assert.Equal(["signals 0"], m.Host);
        driver.Shutdown(m.Address(0), 0);
        Assert.Equal(["signals 0", "close 0"], m.Host);
        Assert.Equal(Hung, m.Flags(0));

        Assert.Equal(0, driver.Startup(m.Address(0), 0));
        Assert.Equal(0, driver.Startup(m.Address(1), 1));
        driver.Shutdown(m.Address(1), 1);
        m.Linux.Clear();
        driver.Close();
        // The restored machine's driver is new, and so is its host. Only Linux remembers the ports.
        var restored = m.Bind();
        restored.Restored();
        restored.Restored();
        Assert.Equal(["hangup 0"], m.Linux);
        Assert.Equal(Open | Hung, m.Flags(0));
        Assert.Equal(0u, m.Flags(1));
        Assert.Equal(0, m.Locked);
    }

    [Fact]
    public void StateOutsideKernelMemoryIsRefused()
    {
        var m = new Machine();
        var driver = m.Started();
        Assert.Throws<InvalidOperationException>(() => driver.StopRx(0));
        Assert.Throws<InvalidOperationException>(() => driver.StopRx((1L << 32) + m.Address(0)));
        Assert.Throws<InvalidOperationException>(() => driver.StopRx(8192 - 543));
        driver.StopRx(8192 - 544);
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.StopRx(m.Address(0)));
    }
}
