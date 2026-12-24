// Based on unkernel's kwbt host implementation in js/core/bluetooth.ts (MIT, Copyright 2026 Pooya Parsa).
using Rulidot.Host;

namespace Rulidot.Devices;

/// <summary>The bus a Bluetooth controller reports to the guest's kernel (hdev->bus: sysfs, <c>btmgmt info</c>).</summary>
public enum BluetoothBus
{
    Virtual = 0,
    Usb = 1,
    Uart = 3,
    Sdio = 6,
    Virtio = 10,
}

/// <summary>
/// A Bluetooth controller behind the guest's hci0, at the HCI level: something that takes HCI packets from the
/// guest and gives HCI packets back. Every packet is H4: the packet type byte (1 command, 2 ACL, 3 SCO, 4 event,
/// 5 ISO), then the HCI packet. <see cref="BluetoothHost.Attach"/> attaches one to a machine.
/// </summary>
/// <remarks>
/// The host calls one method at a time. <see cref="Send"/>, <see cref="Open"/> and <see cref="Close"/> run on the
/// guest's kernel thread and must not block: a controller that has to wait does so on its own and answers when it
/// can. They must not call <see cref="BluetoothHost.Attach"/> or <see cref="BluetoothHost.Detach"/>.
/// </remarks>
public interface IBluetoothController
{
    /// <summary>The bus the guest's kernel reports for the adapter.</summary>
    BluetoothBus Bus => BluetoothBus.Virtual;

    /// <summary>Starts the controller. Its packets for the guest go to <paramref name="sink"/>, from any thread.</summary>
    void Attach(BluetoothSink sink);

    /// <summary>
    /// A packet from the guest, in order. The span is the guest's memory and is valid only during the call. False
    /// when the controller has no room: the guest keeps the packet and offers it again after
    /// <see cref="BluetoothSink.Ready"/>.
    /// </summary>
    bool Send(ReadOnlySpan<byte> packet);

    /// <summary>The guest's kernel opened the adapter (power on, or its own setup).</summary>
    void Open() { }

    /// <summary>The guest's kernel closed the adapter.</summary>
    void Close() { }

    /// <summary>Ends the controller. It calls its sink no more.</summary>
    void Detach();
}

/// <summary>Where an attached controller sends its packets for the guest. Callable from any thread. Nothing here blocks.</summary>
public sealed class BluetoothSink
{
    private readonly BluetoothHost _host;

    internal BluetoothSink(BluetoothHost host) => _host = host;

    /// <summary>
    /// A packet for the guest: the type byte (4 event, 2 ACL, 3 SCO, 5 ISO), then the packet. It is copied. False
    /// when it was not taken: the controller is no longer attached, the packet is shorter than two bytes, or
    /// <see cref="BluetoothHost.ReceiveLimit"/> packets already wait for the guest.
    /// </summary>
    public bool Packet(ReadOnlySpan<byte> packet) => _host.FromController(this, packet);

    /// <summary>The controller has room again after its <see cref="IBluetoothController.Send"/> returned false.</summary>
    public void Ready() => _host.Room(this);

    /// <summary>
    /// The controller is gone (unplugged, its stream ended, a fatal error). The guest's adapter goes at once, and
    /// the host calls <see cref="IBluetoothController.Detach"/> from the thread pool.
    /// </summary>
    public void Lost(string? reason = null) => _host.Lost(this, reason);
}

/// <summary>
/// The host's end of the guest's Bluetooth transport (rulidot-bt). One controller is attached at a time. The guest
/// has hci0 while one is, and sees it go and come back when the controller is replaced, as with a USB dongle.
/// Nothing of a controller is in a snapshot: a restored guest's adapter is replaced by what the new machine attaches.
/// </summary>
public sealed class BluetoothHost
{
    /// <summary>Packets from a controller that wait for the guest at most. <see cref="BluetoothSink.Packet"/> refuses more.</summary>
    public const int ReceiveLimit = 1024;

    internal const int Irq = 14;
    private const string Module = "rulidot_bt";
    private const int EAGAIN = 11, ENODEV = 19;
    // The status word's events, which the driver's read clears. The attached controller's id is above them.
    private const int ReceiveEvent = 1 << 0, RoomEvent = 1 << 1, ChangeEvent = 1 << 2, IdShift = 16;

    private readonly bool _enabled;
    private readonly Action<int> _raiseIrq;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    // Held for every call into a controller, so that it gets one at a time and none after its Detach.
    private readonly Lock _calls = new();
    private readonly Queue<byte[]> _toGuest = new();
    private IBluetoothController? _controller;
    private BluetoothSink? _sink;
    // The kernel's id of the attached controller (1..65535, 0: none). Each attach gets another.
    private int _id, _lastId, _bus, _events;
    private bool _open, _closed;
    // The kernel's driver started (Init), which a snapshot keeps. Only then is the IRQ raised.
    private volatile bool _started;
    private long _packetsFromGuest, _packetsToGuest;

    internal BluetoothHost(bool enabled, Action<int> raiseIrq, Action<string> log)
    {
        _enabled = enabled;
        _raiseIrq = raiseIrq;
        _log = log;
    }

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<int>(Init),
        nameof(Status) => new Func<int>(Status),
        nameof(Info) => new Func<int, int>(Info),
        nameof(Open) => new Func<int, int>(Open),
        nameof(Close) => new Action<int>(Close),
        nameof(Send) => new Func<int, ReadOnlySpan<byte>, int>(Send),
        nameof(RxLength) => new Func<int, int>(RxLength),
        nameof(Receive) => new Func<int, Span<byte>, int>(Receive),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    /// <summary>The attached controller, or null.</summary>
    public IBluetoothController? Controller
    {
        get { lock (_lock) return _controller; }
    }

    /// <summary>Whether the guest's kernel has the adapter open (the guest powered it, or the kernel is setting it up).</summary>
    public bool IsOpen
    {
        get { lock (_lock) return _open; }
    }

    /// <summary>Whether the guest's kernel started its driver. False before that and for a kernel without one.</summary>
    public bool IsStarted => _started;

    /// <summary>Packets the attached controllers took from the guest.</summary>
    public long PacketsFromGuest => Interlocked.Read(ref _packetsFromGuest);

    /// <summary>Packets of the attached controllers that the guest took.</summary>
    public long PacketsToGuest => Interlocked.Read(ref _packetsToGuest);

    /// <summary>
    /// Attaches <paramref name="controller"/>: the guest gets hci0. One that is attached already is detached first,
    /// and the guest sees its hci0 go and a new one come. An exception of the controller's
    /// <see cref="IBluetoothController.Attach"/> leaves nothing attached.
    /// </summary>
    public void Attach(IBluetoothController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        lock (_calls)
        {
            IBluetoothController? old;
            var sink = new BluetoothSink(this);
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (ReferenceEquals(_controller, controller)) return;
                old = Unlink();
                (_controller, _sink) = (controller, sink);
            }
            if (old is not null)
            {
                Notify();
                End(old);
            }
            try
            {
                controller.Attach(sink);
            }
            catch
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_sink, sink)) Unlink();
                }
                throw;
            }
            lock (_lock)
            {
                if (!ReferenceEquals(_sink, sink)) return; // Lost while it started.
                _id = _lastId = _lastId >= 0xffff ? 1 : _lastId + 1;
                _bus = (int)controller.Bus;
                _events |= ChangeEvent | (_toGuest.Count > 0 ? ReceiveEvent : 0);
            }
            Notify();
        }
    }

    /// <summary>Detaches the controller: the guest's hci0 goes, with its connections.</summary>
    public void Detach()
    {
        lock (_calls)
        {
            IBluetoothController? old;
            lock (_lock) old = Unlink();
            if (old is null) return;
            Notify();
            End(old);
        }
    }

    // Under _lock: the guest's side of a detach. The controller's own Detach follows outside it.
    private IBluetoothController? Unlink()
    {
        var old = _controller;
        (_controller, _sink, _open) = (null, null, false);
        _toGuest.Clear();
        if (_id != 0)
        {
            _id = 0;
            _events = ChangeEvent;
        }
        return old;
    }

    // Under _calls.
    private void End(IBluetoothController controller)
    {
        try
        {
            controller.Detach();
        }
        catch (Exception e)
        {
            _log($"[bluetooth] detach: {e.Message}");
        }
    }

    private void Notify()
    {
        if (_started) _raiseIrq(Irq);
    }

    internal bool FromController(BluetoothSink sink, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 2) return false;
        lock (_lock)
        {
            if (!ReferenceEquals(sink, _sink) || _toGuest.Count >= ReceiveLimit) return false;
            _toGuest.Enqueue(packet.ToArray());
            if (_id == 0) return true; // Not announced yet: the attach brings it.
            _events |= ReceiveEvent;
        }
        Notify();
        return true;
    }

    internal void Room(BluetoothSink sink)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(sink, _sink) || _id == 0) return;
            _events |= RoomEvent;
        }
        Notify();
    }

    internal void Lost(BluetoothSink sink, string? reason)
    {
        IBluetoothController? old;
        lock (_lock)
        {
            if (!ReferenceEquals(sink, _sink)) return;
            old = Unlink();
        }
        Notify();
        _log($"[bluetooth] {reason ?? "the controller is gone"}");
        // Not on this thread, which may hold a lock of the controller's that one of its calls waits for.
        ThreadPool.QueueUserWorkItem(static state =>
        {
            lock (state.Host._calls) state.Host.End(state.Controller);
        }, (Host: this, Controller: old!), preferLocal: false);
    }

    /// <summary>The kernel exited: detach the controller.</summary>
    internal void Shutdown()
    {
        lock (_calls)
        {
            IBluetoothController? old;
            lock (_lock)
            {
                _closed = true;
                old = Unlink();
            }
            if (old is not null) End(old);
        }
    }

    /// <summary>What a snapshot keeps: the driver's start and the last id handed out. Null without the device.</summary>
    internal BluetoothSnapshot? SaveState()
    {
        if (!_enabled) return null;
        lock (_lock) return new BluetoothSnapshot(_started, _lastId);
    }

    /// <summary>
    /// A restored kernel does not start its driver again, and the driver drops the hci_dev it had. Ids go on after
    /// the saved one, so this machine's controller is a new id.
    /// </summary>
    internal void RestoreState(BluetoothSnapshot state)
    {
        if (!_enabled || !state.Started) return;
        lock (_lock)
        {
            _lastId = Math.Max(_lastId, state.LastId & 0xffff);
            if (_id != 0)
            {
                _id = _lastId = _lastId >= 0xffff ? 1 : _lastId + 1;
                _events |= ChangeEvent;
            }
        }
        _started = true;
    }

    // ---- The driver's calls, on the kernel's CPU 0. Every call but Init and Status names the controller's id,
    // and an id that is no longer attached is refused, so nothing reaches the wrong controller.

    private bool Current(int id) => _id != 0 && id == _id;

    private int Init()
    {
        if (!_enabled) return -ENODEV;
        _started = true;
        return 1;
    }

    private int Status()
    {
        lock (_lock)
        {
            int status = _id << IdShift | _events;
            _events = 0;
            return status;
        }
    }

    private int Info(int id)
    {
        lock (_lock) return Current(id) ? _bus : -ENODEV;
    }

    private int Open(int id) => Call(id, open: true, []);

    private void Close(int id) => Call(id, open: false, []);

    private int Send(int id, ReadOnlySpan<byte> packet) => packet.Length < 2 ? (Info(id) < 0 ? -ENODEV : 0) : Call(id, open: null, packet);

    private int Call(int id, bool? open, ReadOnlySpan<byte> packet)
    {
        // An attach or a detach on another thread has the controller: this id is stale, or about to be.
        if (!_calls.TryEnter()) return -ENODEV;
        try
        {
            IBluetoothController controller;
            lock (_lock)
            {
                if (!Current(id)) return -ENODEV;
                controller = _controller!;
                if (open is { } now) _open = now;
            }
            try
            {
                switch (open)
                {
                    case true: controller.Open(); break;
                    case false: controller.Close(); break;
                    default:
                        if (!controller.Send(packet)) return -EAGAIN;
                        Interlocked.Increment(ref _packetsFromGuest);
                        break;
                }
            }
            catch (Exception e)
            {
                _log($"[bluetooth] {(open switch { true => "open", false => "close", _ => "send" })}: {e.Message}");
            }
            return 0;
        }
        finally
        {
            _calls.Exit();
        }
    }

    private int RxLength(int id)
    {
        lock (_lock) return Current(id) && _toGuest.TryPeek(out byte[]? packet) ? packet.Length : 0;
    }

    /// <summary>Dequeues one packet and returns its length. A destination too small for it discards it.</summary>
    private int Receive(int id, Span<byte> destination)
    {
        byte[]? packet;
        lock (_lock)
        {
            if (!Current(id) || !_toGuest.TryDequeue(out packet)) return 0;
        }
        if (destination.Length >= packet.Length)
        {
            packet.CopyTo(destination);
            Interlocked.Increment(ref _packetsToGuest);
        }
        return packet.Length;
    }
}

/// <summary>
/// The Bluetooth transport in a snapshot: whether the kernel had started its driver, and the last controller id the
/// host handed out. No controller state is kept.
/// </summary>
public sealed record BluetoothSnapshot(bool Started, int LastId);
