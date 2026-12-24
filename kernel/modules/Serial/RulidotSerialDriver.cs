// SPDX-License-Identifier: GPL-2.0-only
// Serial port driver based on unkernel drivers/tty/serial/kwserial.c, Copyright (C) 2026 Pooya Parsa.
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_serial=Rulidot.Kernel.Modules.Serial.SerialProvider")]

namespace Rulidot.Kernel.Modules.Serial;

public static class SerialProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_serial";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotSerialDriver Open() => new();

    // The linker checks the same delegate signatures the driver uses at runtime.
    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// One port's words, in Linux memory (struct state of rulidot_serial.c). Every CPU's driver and a
/// restored snapshot find them there. Read and written under the port's lock.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PortState
{
    internal const int RxOffset = 32, RxChunk = 512, Size = RxOffset + RxChunk;

    /// <summary>The levels of the last status read (<see cref="SerialStatus.Levels"/>).</summary>
    internal uint Levels;
    /// <summary>DTR and RTS as Linux last set them (<see cref="SerialSignals"/>).</summary>
    internal uint Signals;
    internal PortFlags Flags;
    /// <summary>The host's answer to the last open, if it failed. Linux's tty open reads it.</summary>
    internal int OpenError;
    /// <summary>The receive events the tty wants, and those it drops (<see cref="SerialStatus"/> event bits).</summary>
    internal uint Report, Ignore;
    /// <summary>The address of the transmit FIFO's linear bytes, written by tx_pending.</summary>
    internal ulong Tx;

    internal readonly bool Has(PortFlags flags) => (Flags & flags) != 0;
}

[Flags]
internal enum PortFlags : uint
{
    /// <summary>Between startup and shutdown.</summary>
    Open = 1 << 0,
    /// <summary>Hung up: nothing more until shutdown.</summary>
    Hung = 1 << 1,
    Break = 1 << 2,
    /// <summary>The host took less than offered: wait for its room event.</summary>
    TxFull = 1 << 3,
    /// <summary>The host has received bytes that were not read to the end.</summary>
    RxPending = 1 << 4,
    /// <summary>The port is on its way down.</summary>
    RxStopped = 1 << 5,
    /// <summary>The line discipline is full.</summary>
    Throttled = 1 << 6,
    /// <summary>The signals were set on another CPU, for CPU 0 to send.</summary>
    SignalsDirty = 1 << 7,
}

/// <summary>
/// The guest's serial ports, /dev/ttyACM0 to ttyACM3 on serial_core. One driver instance per kernel
/// CPU. Every port operation is a host call on CPU 0, and the host raises one interrupt for all
/// ports. No per-boot pointers are cached, so a restored driver runs without Init.
/// </summary>
public sealed class RulidotSerialDriver
{
    private const int MaxPorts = 4;
    // Reads of the host per interrupt, and the wait before the tty has room again.
    private const int RxBudget = 128, RetryMilliseconds = 10;
    private const int Enodev = 19;
    // In PortState.Ignore only: CREAD is off, received bytes are dropped.
    private const uint IgnoreRx = SerialStatus.EventRx;
    private const int EventBreak = 0, EventParity = 1, EventFrame = 2, EventOverrun = 3;
    private const int ReportNone = 0, ReportPlain = 1, ReportFlagged = 2;

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private SerialHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(SerialProvider.ImportModule, _exports!, null));
    private SerialHostServices Host => _host ?? throw new InvalidOperationException("Serial services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int>(Init),
        [nameof(Interrupt)] = new Action(Interrupt),
        [nameof(Restored)] = new Action(Restored),
        [nameof(Startup)] = new Func<long, int, int>(Startup),
        [nameof(Shutdown)] = new Action<long, int>(Shutdown),
        [nameof(Configure)] = new Action<long, int, int, int>(Configure),
        [nameof(Break)] = new Action<long, int, int>(Break),
        [nameof(TxEmpty)] = new Func<long, int, int>(TxEmpty),
        [nameof(SetSignals)] = new Action<long, int, int, int>(SetSignals),
        [nameof(StartTx)] = new Action<long, int, int>(StartTx),
        [nameof(StopRx)] = new Action<long>(StopRx),
        [nameof(Throttle)] = new Action<long, int, int, int>(Throttle),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new SerialHostServices(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe Span<byte> Buffer(long address, int length)
    {
        if (_memory == 0 || address <= 0 || length < 0 || (ulong)address > _size || _size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Serial buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    private ref PortState State(long address) => ref MemoryMarshal.AsRef<PortState>(Buffer(address, PortState.Size));

    /// <summary>The number of ports registered, or a negative errno. Without host ports nothing is allocated.</summary>
    public int Init()
    {
        int ports = Math.Min(Host.Init(), MaxPorts);
        if (ports <= 0) return -Enodev;
        var api = Api;
        int error = api.Prepare(ports);
        if (error != 0) return error;
        bool driver = false, irq = false;
        int added = 0;
        try
        {
            error = api.RegisterDriver();
            if (error != 0) return error;
            driver = true;
            error = api.Request();
            if (error != 0) return error;
            irq = true;
            // The ports before one that fails stay. Linux reports the failure.
            while (added < ports && (error = api.Add(added)) == 0) added++;
            if (added == 0) return error;
            api.Notify();
            return added;
        }
        finally
        {
            if (added == 0)
            {
                if (irq) api.Unrequest();
                if (driver) api.UnregisterDriver();
                api.Release();
            }
        }
    }

    /// <summary>The host's interrupt, and the retry after a full tty buffer or a used-up read budget. CPU 0.</summary>
    public void Interrupt()
    {
        var api = Api;
        int count = api.Count();
        for (int line = 0; line < count; line++)
        {
            long state = api.State(line);
            long irq = api.Lock(line);
            try { Service(api, ref State(state), state, line, first: false); }
            finally { api.Unlock(line, irq); }
        }
    }

    /// <summary>
    /// A snapshot was restored. The new host has none of the ports open, so every port that was
    /// open hangs up: its users see EOF and EIO and open it again. Every other task is parked.
    /// The tty's work does the hangup once they run again, as for an unplugged device: Linux
    /// cannot shut a port down here, because serial_core waits for an RCU grace period then
    /// (synchronize_irq) and the kernel threads that end one are still parked.
    /// </summary>
    public void Restored()
    {
        var api = Api;
        int count = api.Count();
        for (int line = 0; line < count; line++)
        {
            ref var s = ref State(api.State(line));
            long irq = api.Lock(line);
            try
            {
                if ((s.Flags & (PortFlags.Open | PortFlags.Hung)) != PortFlags.Open) continue;
                s.Flags |= PortFlags.Hung;
                api.Hangup(line);
            }
            finally { api.Unlock(line, irq); }
        }
    }

    // Linux runs the next five in process context, on CPU 0 as a whole.

    public int Startup(long state, int line)
    {
        var api = Api;
        ref var s = ref State(state);
        long irq = api.Lock(line);
        try
        {
            int error = Host.Open(line);
            s.OpenError = error;
            if (error != 0) return error;
            s.Flags = PortFlags.Open;
            Service(api, ref s, state, line, first: true);
            return 0;
        }
        finally { api.Unlock(line, irq); }
    }

    public void Shutdown(long state, int line)
    {
        var api = Api;
        ref var s = ref State(state);
        long irq = api.Lock(line);
        try
        {
            // HUPCL dropped DTR and RTS just before, maybe on another CPU: the host sees that before the close.
            if (s.Has(PortFlags.SignalsDirty)) SendSignals(ref s, line);
            s.Flags &= ~PortFlags.Open;
            Host.Close(line);
        }
        finally { api.Unlock(line, irq); }
    }

    public void Configure(long state, int line, int baud, int mode)
    {
        var api = Api;
        ref var s = ref State(state);
        uint m = (uint)mode;
        // Which receive events reach the tty, as 8250 does it.
        uint report = SerialStatus.EventOverrun, ignore = 0;
        if ((m & SerialMode.Inpck) != 0) report |= SerialStatus.EventFrame | SerialStatus.EventParity;
        if ((m & (SerialMode.Ignbrk | SerialMode.Brkint | SerialMode.Parmrk)) != 0) report |= SerialStatus.EventBreak;
        if ((m & SerialMode.Ignpar) != 0) ignore |= SerialStatus.EventFrame | SerialStatus.EventParity;
        if ((m & SerialMode.Ignbrk) != 0)
        {
            ignore |= SerialStatus.EventBreak;
            if ((m & SerialMode.Ignpar) != 0) ignore |= SerialStatus.EventOverrun;
        }
        if ((m & SerialMode.Cread) == 0) ignore |= IgnoreRx;
        long irq = api.Lock(line);
        try
        {
            (s.Report, s.Ignore) = (report, ignore);
            if (s.Has(PortFlags.Open)) Host.Configure(line, baud, (int)(m & SerialMode.Line));
        }
        finally { api.Unlock(line, irq); }
    }

    public void Break(long state, int line, int on)
    {
        var api = Api;
        ref var s = ref State(state);
        long irq = api.Lock(line);
        try
        {
            s.Flags = on != 0 ? s.Flags | PortFlags.Break : s.Flags & ~PortFlags.Break;
            SendSignals(ref s, line);
        }
        finally { api.Unlock(line, irq); }
    }

    /// <summary>Whether the host's transmit queue has drained too. tcdrain polls it.</summary>
    public int TxEmpty(long state, int line)
    {
        var api = Api;
        ref var s = ref State(state);
        long irq = api.Lock(line);
        try
        {
            Service(api, ref s, state, line, first: false);
            return (s.Flags & (PortFlags.Open | PortFlags.Hung)) != PortFlags.Open
                || (api.TxIdle(line) != 0 && (s.Levels & SerialStatus.TxEmpty) != 0) ? 1 : 0;
        }
        finally { api.Unlock(line, irq); }
    }

    // Linux calls the next three under the port's lock, maybe in atomic context on any CPU.
    // Another CPU leaves its work to the interrupt handler on CPU 0.

    public void SetSignals(long state, int line, int signals, int cpu)
    {
        ref var s = ref State(state);
        s.Signals = (uint)signals;
        if (!s.Has(PortFlags.Open)) return;
        if (cpu == 0) SendSignals(ref s, line);
        else
        {
            s.Flags |= PortFlags.SignalsDirty;
            Api.Kick();
        }
    }

    public void StartTx(long state, int line, int cpu)
    {
        var api = Api;
        if (cpu == 0) Transmit(api, Host, ref State(state), line);
        else api.Kick();
    }

    public void StopRx(long state) => State(state).Flags |= PortFlags.RxStopped;

    /// <summary>While the line discipline is full the driver stops reading the host, which keeps the bytes.</summary>
    public void Throttle(long state, int line, int on, int cpu)
    {
        var api = Api;
        ref var s = ref State(state);
        long irq = api.Lock(line);
        try
        {
            if (on != 0) s.Flags |= PortFlags.Throttled;
            else
            {
                s.Flags &= ~PortFlags.Throttled;
                if (cpu == 0) Service(api, ref s, state, line, first: false);
                else api.Kick();
            }
        }
        finally { api.Unlock(line, irq); }
    }

    // The callers below hold the port's lock, on the host's CPU.

    private void SendSignals(ref PortState s, int line)
    {
        s.Flags &= ~PortFlags.SignalsDirty;
        // (a port that hung up takes them too: the host's end shows what the tty set last)
        if (!s.Has(PortFlags.Open)) return;
        uint signals = s.Signals & (SerialSignals.Dtr | SerialSignals.Rts);
        if (s.Has(PortFlags.Break)) signals |= SerialSignals.Break;
        Host.SetSignals(line, (int)signals);
    }

    // Read the status and act on it: signals, hangup, errors, data in and out.
    private void Service(Linux api, ref PortState s, long state, int line, bool first)
    {
        if (!s.Has(PortFlags.Open)) return;
        var host = Host;
        if (s.Has(PortFlags.SignalsDirty)) SendSignals(ref s, line);
        uint status = (uint)host.Status(line);
        uint changed = first ? 0 : (status ^ s.Levels) & SerialStatus.Inputs;
        s.Levels = status & SerialStatus.Levels;
        if (s.Has(PortFlags.Hung)) return;
        if ((status & SerialStatus.EventHangup) != 0)
        {
            s.Flags |= PortFlags.Hung;
            api.Hangup(line);
            return;
        }
        if (changed != 0) api.ModemChanged(line, (int)changed, (int)(status & SerialStatus.Inputs));
        bool queued = false;
        if ((status & SerialStatus.EventErrors) != 0) queued = ReceiveErrors(api, in s, line, status);
        if ((status & SerialStatus.EventRx) != 0) s.Flags |= PortFlags.RxPending;
        if ((s.Flags & (PortFlags.RxPending | PortFlags.Throttled | PortFlags.RxStopped)) == PortFlags.RxPending)
            queued |= Receive(api, host, ref s, state, line);
        if ((status & SerialStatus.EventTx) != 0) s.Flags &= ~PortFlags.TxFull;
        Transmit(api, host, ref s, line);
        if (queued) api.RxFlip(line);
    }

    // The receive errors of one status read come before its data: the host cannot place them
    // in the byte stream. Returns whether any went to the tty.
    private static bool ReceiveErrors(Linux api, in PortState s, int line, uint status)
    {
        uint report = s.Report & ~s.Ignore;
        int queued = 0;
        // A break reads as a NUL unless it is flagged (BRKINT, PARMRK) or ignored.
        if ((status & SerialStatus.EventBreak) != 0)
            queued |= api.RxEvent(line, EventBreak, (s.Ignore & SerialStatus.EventBreak) != 0 ? ReportNone
                : (report & SerialStatus.EventBreak) != 0 ? ReportFlagged : ReportPlain);
        // The host does not hand over the bad character. With INPCK a flagged NUL takes its place.
        if ((status & SerialStatus.EventParity) != 0)
            queued |= api.RxEvent(line, EventParity, (report & SerialStatus.EventParity) != 0 ? ReportFlagged : ReportNone);
        if ((status & SerialStatus.EventFrame) != 0)
            queued |= api.RxEvent(line, EventFrame, (report & SerialStatus.EventFrame) != 0 ? ReportFlagged : ReportNone);
        if ((status & SerialStatus.EventOverrun) != 0)
            queued |= api.RxEvent(line, EventOverrun, (report & SerialStatus.EventOverrun) != 0 ? ReportFlagged : ReportNone);
        return queued != 0;
    }

    // Take the received bytes from the host. Returns whether any went to the tty.
    private bool Receive(Linux api, SerialHostServices host, ref PortState s, long state, int line)
    {
        bool drop = (s.Ignore & IgnoreRx) != 0, queued = false;
        for (int i = 0; i < RxBudget; i++)
        {
            int room = PortState.RxChunk;
            if (!drop)
            {
                room = Math.Min(room, api.RxRoom(line));
                if (room <= 0)
                {
                    api.Retry(RetryMilliseconds); // The host keeps the bytes.
                    return queued;
                }
            }
            int n = host.Read(line, Buffer(state + PortState.RxOffset, room));
            if (n <= 0)
            {
                s.Flags &= ~PortFlags.RxPending;
                return queued;
            }
            api.RxPush(line, Math.Min(n, room), drop ? 1 : 0);
            queued |= !drop;
        }
        api.Retry(0); // More may be waiting: let others run first.
        return queued;
    }

    // Hand the XON/XOFF character and the transmit FIFO's bytes to the host, which takes what
    // it has room for. The rest follows its room event.
    private void Transmit(Linux api, SerialHostServices host, ref PortState s, int line)
    {
        if ((s.Flags & (PortFlags.Open | PortFlags.Hung | PortFlags.TxFull)) != PortFlags.Open) return;
        long x = api.XChar(line);
        if (x != 0)
        {
            if (host.Write(line, Buffer(x, 1)) != 1)
            {
                s.Flags |= PortFlags.TxFull;
                return;
            }
            api.XCharSent(line);
        }
        bool sent = false;
        int length;
        while ((length = api.TxPending(line)) > 0)
        {
            int n = host.Write(line, Buffer((long)s.Tx, length));
            if (n > 0)
            {
                api.TxAdvance(line, Math.Min(n, length));
                sent = true;
            }
            if (n < length)
            {
                s.Flags |= PortFlags.TxFull;
                break;
            }
        }
        if (sent) api.TxWakeup(line);
    }
}
