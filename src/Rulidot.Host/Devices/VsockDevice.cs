using Rulidot.Host;

namespace Rulidot.Devices;

/// <summary>
/// Host services for the rulidot-vsock driver. <see cref="Send"/> borrows the guest's packet for
/// a synchronous call. <see cref="Deliver"/> queues a packet for the guest and raises the vsock IRQ.
/// </summary>
internal sealed class VsockDevice
{
    public const int Irq = 6;
    private const int ENODEV = 19;

    private readonly bool _enabled;
    private readonly Action<int> _raiseIrq;
    private readonly Lock _lock = new();
    // (Pooled: the array is ArrayPool's, longer than the packet, and goes back there once the guest has the packet)
    private readonly Queue<(byte[] Packet, int Length, bool Pooled)> _toGuest = new();
    private bool _closed;
    // The connections (guest port, host port) a restored kernel keeps
    private HashSet<(uint Guest, uint Host)> _keep = [];
    // The kernel's driver started (Init), with the guest's CID and the largest packet it takes: what a snapshot keeps
    private bool _started;
    private uint _guestCid, _rxMax;

    public VsockDevice(bool enabled, Action<int> raiseIrq)
    {
        _enabled = enabled;
        _raiseIrq = raiseIrq;
    }

    private const string Module = "rulidot_vsock";

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<int, int, int>(Init),
        nameof(Send) => new Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, int>(Send),
        nameof(RxLength) => new Func<int>(RxLength),
        nameof(Receive) => new Func<Span<byte>, int>(Receive),
        nameof(Keep) => new Func<int, int, int>(Keep),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    /// <summary>The payload borrows guest memory for this call on the kernel thread only.</summary>
    public Action<VsockHeader, ReadOnlySpan<byte>>? PacketFromGuest { get; set; }

    /// <summary>The kernel's driver started: the guest's CID and the largest packet it takes.</summary>
    public Action<uint, uint>? Ready { get; set; }

    public long PacketsFromGuest, PacketsToGuest;

    /// <summary>Queues a packet for the guest and raises the IRQ. Callable from any thread.</summary>
    public void Deliver(byte[] packet)
    {
        lock (_lock)
        {
            if (!_enabled || _closed) return;
            _toGuest.Enqueue((packet, packet.Length, false));
        }
        _raiseIrq(Irq);
    }

    /// <summary><see cref="Deliver"/> for a packet in an array of ArrayPool's, which is given back here.</summary>
    public void DeliverPooled(byte[] buffer, int length)
    {
        lock (_lock)
        {
            if (!_enabled || _closed)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                return;
            }
            _toGuest.Enqueue((buffer, length, true));
        }
        _raiseIrq(Irq);
    }

    /// <summary>The kernel exited: drop what is queued.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            while (_toGuest.TryDequeue(out var p))
                if (p.Pooled) System.Buffers.ArrayPool<byte>.Shared.Return(p.Packet);
        }
    }

    public int Init(int guestCid, int rxMax)
    {
        if (!_enabled) return -ENODEV;
        (_started, _guestCid, _rxMax) = (true, (uint)guestCid, (uint)rxMax);
        Ready?.Invoke((uint)guestCid, (uint)rxMax);
        return 0;
    }

    /// <summary>What a snapshot keeps: the driver's start (the restored kernel does not start it again); null without the device.</summary>
    public VsockSnapshot? SaveState() => _enabled ? new VsockSnapshot(_started, _guestCid, _rxMax) : null;

    /// <summary>A restored kernel's driver started in the snapshot: tell the host's end, as its start did.</summary>
    public void RestoreState(VsockSnapshot state)
    {
        if (!_enabled || !state.Started) return;
        (_started, _guestCid, _rxMax) = (true, state.GuestCid, state.RxMax);
        Ready?.Invoke(state.GuestCid, state.RxMax);
    }

    public int Send(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload)
    {
        var h = VsockHeader.Read(header);
        Interlocked.Increment(ref PacketsFromGuest);
        PacketFromGuest?.Invoke(h, payload);
        return 0;
    }

    /// <summary>
    /// After a restore the kernel resets every connected socket except those the host keeps (its park restore notifier
    /// asks): the mounts' (<see cref="KeepConnections"/>), whose host ends the restored host took over.
    /// </summary>
    public int Keep(int guestPort, int hostPort)
    {
        lock (_lock) return _keep.Contains(((uint)guestPort, (uint)hostPort)) ? 1 : 0;
    }

    /// <summary>A restore, before the kernel runs: the connections (guest port, host port) the kernel keeps.</summary>
    public void KeepConnections(IEnumerable<(uint Guest, uint Host)> connections)
    {
        lock (_lock) _keep = [.. connections];
    }

    /// <summary>Packets wait for the guest (at a snapshot's consistent point: a kept connection would lose them).</summary>
    public bool HasQueued
    {
        get { lock (_lock) return _toGuest.Count > 0; }
    }

    public int RxLength()
    {
        lock (_lock) return _toGuest.TryPeek(out var p) ? p.Length : 0;
    }

    /// <summary>Dequeue one packet. An empty destination discards it.</summary>
    public int Receive(Span<byte> destination)
    {
        (byte[] Packet, int Length, bool Pooled) p;
        lock (_lock)
        {
            if (!_toGuest.TryDequeue(out p)) return 0;
        }
        if (destination.Length >= p.Length)
        {
            p.Packet.AsSpan(0, p.Length).CopyTo(destination);
            Interlocked.Increment(ref PacketsToGuest);
        }
        if (p.Pooled) System.Buffers.ArrayPool<byte>.Shared.Return(p.Packet);
        return p.Length;
    }
}
