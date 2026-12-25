// The host protocol follows unkernel's js/core/usb.ts (MIT, Copyright 2026 Pooya Parsa).
using System.Buffers.Binary;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>
/// The guest's USB host controller as the host sees it: up to eight ports of an emulated root hub, each for one
/// <see cref="UsbDevice"/>. A device in port N is <c>1-N</c> in the guest, or <c>2-N</c> on the USB 3 root hub when
/// it is a SuperSpeed device. Attach and detach are thread safe.
/// </summary>
/// <remarks>
/// These are the host services of the rulidot-usb driver. It hands over every URB whole: the transfer and its
/// OUT data are read from kernel memory when it is submitted, and the result is written into the URB's own
/// buffers when the driver reaps it after IRQ 13. A snapshot keeps no device and no transfer. The restored
/// kernel gives back its URBs, disconnects every port and reads the ports of the new machine.
/// </remarks>
public sealed class UsbController
{
    /// <summary>The most ports a controller can have.</summary>
    public const int MaxPorts = 8;
    internal const int Irq = 13;
    internal const string Module = "rulidot_usb";

    private const int ENODEV = 19, EINVAL = 22, EPROTO = 71, ESHUTDOWN = 108;
    // The driver's records: a transfer before its segments, a segment, a completion, a packet of Linux's.
    private const int TransferSize = 48, SegmentSize = 16, CompletionSize = 16, PacketSize = 16;
    private const uint PortConnected = 1, PortChanged = 1 << 8;
    private const int PortSpeedShift = 1, OperationReset = 1, TransferZeroPacket = 1, TransferShortNotOk = 2;

    private readonly Lock _lock = new();
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raise;
    private readonly Action<string> _log;
    private readonly UsbDevice?[] _devices;
    private readonly uint[] _events;
    private readonly Dictionary<int, UsbTransfer> _transfers = [];
    private readonly Queue<UsbTransfer> _done = new();
    private int _changed;
    private bool _started, _closed;

    internal UsbController(int ports, Func<LinearMemory> memory, Action<int> raise, Action<string> log)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ports);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ports, MaxPorts);
        _memory = memory;
        _raise = raise;
        _log = log;
        _devices = new UsbDevice?[ports];
        _events = new uint[ports];
    }

    /// <summary>The ports of the root hub.</summary>
    public int Ports => _devices.Length;

    /// <summary>Whether the guest's driver has registered the controller. A kernel without the driver never does.</summary>
    public bool Started => Volatile.Read(ref _started);

    /// <summary>Transfers the guest has submitted and neither reaped nor withdrawn.</summary>
    public int PendingTransfers
    {
        get
        {
            lock (_lock) return _transfers.Count;
        }
    }

    /// <summary>The device in a port, from 1, or null.</summary>
    public UsbDevice? this[int port]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, Ports);
            lock (_lock) return _devices[port - 1];
        }
    }

    /// <summary>
    /// Plugs a device into a port (from 1; 0 for the first free one) and returns the port. The guest notices it as
    /// it would a device on a cable and enumerates it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The port is taken, no port is free, or the device is attached already.</exception>
    public int Attach(UsbDevice device, int port = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, Ports);
        if (!Enum.IsDefined(device.Speed)) throw new ArgumentException("The device has no valid speed", nameof(device));
        lock (_lock)
        {
            if (Array.IndexOf(_devices, device) >= 0) throw new InvalidOperationException("The USB device is attached already");
            int slot = port == 0 ? Array.IndexOf(_devices, null) : port - 1;
            if (slot < 0) throw new InvalidOperationException("No USB port is free");
            if (_devices[slot] is not null) throw new InvalidOperationException($"USB port {port} is taken");
            _devices[slot] = device;
            Change(slot);
            return slot + 1;
        }
    }

    /// <summary>Unplugs the device of a port, from 1. Its pending transfers end with -ESHUTDOWN. False when the port was empty.</summary>
    public bool Detach(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, Ports);
        UsbDevice device;
        List<UsbTransfer> pending = [];
        lock (_lock)
        {
            if (_devices[port - 1] is not { } attached) return false;
            device = attached;
            _devices[port - 1] = null;
            foreach (var transfer in _transfers.Values)
            {
                if (transfer.Port != port || transfer.Status != Pending) continue;
                transfer.Status = -ESHUTDOWN;
                _done.Enqueue(transfer);
                pending.Add(transfer);
            }
            Change(port - 1);
        }
        foreach (var transfer in pending) Guard(() => device.Cancel(transfer));
        return true;
    }

    /// <summary>Unplugs a device. False when it was not attached.</summary>
    public bool Detach(UsbDevice device)
    {
        int slot;
        lock (_lock) slot = Array.IndexOf(_devices, device);
        return slot >= 0 && Detach(slot + 1);
    }

    // A transfer's status until the device finishes it. A finished one has zero or a negative errno.
    private const int Pending = 1, Finished = 2;

    // Under the lock: a device came or went. The driver reads the port when the interrupt arrives.
    private void Change(int slot)
    {
        _events[slot] |= PortChanged;
        _changed |= 1 << slot;
        if (_started && !_closed) _raise(Irq);
    }

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<int>(Init),
        nameof(Changed) => new Func<int>(Changed),
        nameof(Port) => new Func<int, int>(Port),
        nameof(PortOp) => new Func<int, int, int>(PortOp),
        nameof(Submit) => new Func<long, int>(Submit),
        nameof(Cancel) => new Action<int>(Cancel),
        nameof(Reap) => new Func<long, int, int>(Reap),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    /// <summary>The driver's probe: the ports it may register, or -ENODEV for a machine without the controller.</summary>
    internal int Init()
    {
        if (Ports == 0) return -ENODEV;
        Volatile.Write(ref _started, true);
        return Ports;
    }

    /// <summary>Bits of the ports whose status has events. The read clears them.</summary>
    internal int Changed()
    {
        lock (_lock)
        {
            int changed = _changed;
            _changed = 0;
            return changed;
        }
    }

    /// <summary>A port's status word: connected, the speed, and whether a device came or went since the last read.</summary>
    internal int Port(int slot)
    {
        if ((uint)slot >= (uint)Ports) return 0;
        lock (_lock)
        {
            uint status = _events[slot] | (_devices[slot] is { } device ? PortConnected | (uint)device.Speed << PortSpeedShift : 0);
            _events[slot] = 0;
            return (int)status;
        }
    }

    /// <summary>Resets the device of a port. It is done at once, so the driver enables the port in the same call.</summary>
    internal int PortOp(int slot, int operation)
    {
        if ((uint)slot >= (uint)Ports || operation != OperationReset) return -ENODEV;
        UsbDevice? device;
        lock (_lock) device = _devices[slot];
        if (device is null) return -ENODEV;
        Guard(device.Reset);
        return 1;
    }

    /// <summary>Takes the transfer at this address and hands it to the port's device: 0, or a negative errno.</summary>
    internal int Submit(long address)
    {
        var memory = _memory();
        var x = memory.GetSpan((ulong)address, TransferSize);
        int id = BinaryPrimitives.ReadInt32LittleEndian(x);
        int slot = x[4], endpoint = x[5], type = x[6], flags = x[7];
        int length = BinaryPrimitives.ReadInt32LittleEndian(x[8..]);
        int segmentCount = BinaryPrimitives.ReadInt32LittleEndian(x[12..]);
        int packetCount = type == (int)UsbTransferType.Isochronous ? BinaryPrimitives.ReadInt32LittleEndian(x[24..]) : 0;
        ulong setupAddress = BinaryPrimitives.ReadUInt64LittleEndian(x[32..]);
        ulong table = BinaryPrimitives.ReadUInt64LittleEndian(x[40..]);
        if (length < 0 || segmentCount < 0 || packetCount < 0 || type > (int)UsbTransferType.Interrupt) return -EINVAL;

        var segments = new (ulong Address, int Length)[segmentCount];
        long room = 0;
        var s = segmentCount == 0 ? default : memory.GetSpan((ulong)address + TransferSize, checked(segmentCount * SegmentSize));
        for (int i = 0; i < segments.Length; i++)
        {
            segments[i] = (BinaryPrimitives.ReadUInt64LittleEndian(s[(i * SegmentSize)..]), BinaryPrimitives.ReadInt32LittleEndian(s[(i * SegmentSize + 8)..]));
            if (segments[i].Length < 0) return -EINVAL;
            room += segments[i].Length;
        }
        if (room < length) return -EINVAL;

        byte[] setup = [];
        if (type == (int)UsbTransferType.Control)
        {
            if (setupAddress == 0) return -EINVAL;
            setup = memory.GetSpan(setupAddress, 8).ToArray();
        }
        bool isIn = ((type == (int)UsbTransferType.Control ? setup[0] : endpoint) & 0x80) != 0;
        var packets = new UsbIsochronousPacket[packetCount];
        if (packetCount > 0)
        {
            var p = memory.GetSpan(table, checked(packetCount * PacketSize));
            for (int i = 0; i < packets.Length; i++)
                packets[i] = new(BinaryPrimitives.ReadInt32LittleEndian(p[(i * PacketSize)..]), BinaryPrimitives.ReadInt32LittleEndian(p[(i * PacketSize + 4)..]));
        }
        // The bytes of an OUT transfer are gathered now. The host never reads the URB's buffer later.
        byte[] data = [];
        if (!isIn && length > 0)
        {
            data = new byte[length];
            int at = 0;
            foreach (var (from, size) in segments)
            {
                int take = Math.Min(size, length - at);
                memory.Read(from, data.AsSpan(at, take));
                at += take;
                if (at == length) break;
            }
        }

        UsbDevice device;
        UsbTransfer transfer;
        lock (_lock)
        {
            if ((uint)slot >= (uint)Ports || _devices[slot] is not { } attached || _closed) return -ENODEV;
            device = attached;
            transfer = new UsbTransfer(this, id, slot + 1)
            {
                Endpoint = endpoint,
                Type = (UsbTransferType)type,
                IsIn = isIn,
                Setup = setup,
                Length = length,
                Data = data,
                MaxPacketSize = BinaryPrimitives.ReadInt32LittleEndian(x[16..]),
                Interval = BinaryPrimitives.ReadInt32LittleEndian(x[20..]),
                ZeroPacket = (flags & TransferZeroPacket) != 0,
                ShortNotOk = (flags & TransferShortNotOk) != 0,
                Packets = packets,
                Segments = segments,
                IsochronousTable = table,
                Status = Pending,
            };
            if (!_transfers.TryAdd(id, transfer)) return -EINVAL;
        }
        // Outside the lock: the device may finish the transfer here.
        try
        {
            device.Submit(transfer);
        }
        catch (Exception e)
        {
            _log($"[usb] port {slot + 1}: the device failed a transfer: {e.Message}");
            Finish(transfer, -EPROTO, 0, null, null);
        }
        return 0;
    }

    /// <summary>The device finished a transfer. False when the guest withdrew it, the device is gone or it was finished before.</summary>
    internal bool Finish(UsbTransfer transfer, int status, int actual, byte[]? result, UsbIsochronousResult[]? results)
    {
        lock (_lock)
        {
            if (transfer.Status != Pending || _closed || !_transfers.TryGetValue(transfer.Id, out var known) || known != transfer) return false;
            (transfer.Status, transfer.Actual, transfer.Result, transfer.Results) = (status == 0 ? Finished : status, actual, result, results);
            _done.Enqueue(transfer);
        }
        _raise(Irq);
        return true;
    }

    /// <summary>Forgets a transfer: nothing is written for it any more, even when the device had finished it.</summary>
    internal void Cancel(int id)
    {
        UsbTransfer? transfer;
        UsbDevice? device = null;
        lock (_lock)
        {
            if (!_transfers.Remove(id, out transfer)) return;
            if (transfer.Status == Pending) device = _devices[transfer.Port - 1];
            transfer.Status = -ESHUTDOWN;
        }
        if (device is not null) Guard(() => device.Cancel(transfer));
    }

    /// <summary>
    /// Writes up to <paramref name="max"/> completions at the address. Each one's IN data and isochronous packet
    /// results go into the URB's buffers first.
    /// </summary>
    internal int Reap(long address, int max)
    {
        var memory = _memory();
        int count = 0;
        while (count < max)
        {
            UsbTransfer? transfer;
            lock (_lock)
            {
                // A withdrawn transfer left the table and stays in the queue until here.
                if (!_done.TryDequeue(out transfer)) break;
                if (!_transfers.TryGetValue(transfer.Id, out var known) || known != transfer) continue;
                _transfers.Remove(transfer.Id);
            }
            int status = transfer.Status == Finished ? 0 : transfer.Status, actual = 0, errors = 0;
            if (transfer.Results is { } results)
            {
                var p = memory.GetSpan(transfer.IsochronousTable, transfer.Packets.Count * PacketSize);
                for (int i = 0; i < transfer.Packets.Count; i++)
                {
                    var packet = transfer.Packets[i];
                    var (result, got) = i < results.Length ? (results[i].Status, Math.Clamp(results[i].ActualLength, 0, packet.Length)) : (-EPROTO, 0);
                    if (transfer.Result is { } bytes && got > 0)
                    {
                        got = Math.Clamp(bytes.Length - packet.Offset, 0, got);
                        if (got > 0) Scatter(memory, transfer.Segments, packet.Offset, bytes.AsSpan(packet.Offset, got));
                    }
                    BinaryPrimitives.WriteInt32LittleEndian(p[(i * PacketSize + 8)..], got);
                    BinaryPrimitives.WriteInt32LittleEndian(p[(i * PacketSize + 12)..], result);
                    if (result != 0) errors++;
                    actual += got;
                }
            }
            else
            {
                actual = Math.Min(transfer.Actual, transfer.Length);
                if (transfer.Result is { } bytes && actual > 0) Scatter(memory, transfer.Segments, 0, bytes.AsSpan(0, actual));
            }
            var done = memory.GetSpan((ulong)address + (ulong)(count * CompletionSize), CompletionSize);
            BinaryPrimitives.WriteInt32LittleEndian(done, transfer.Id);
            BinaryPrimitives.WriteInt32LittleEndian(done[4..], status);
            BinaryPrimitives.WriteInt32LittleEndian(done[8..], actual);
            BinaryPrimitives.WriteInt32LittleEndian(done[12..], errors);
            count++;
        }
        return count;
    }

    // Copies bytes into a transfer's buffer from a logical offset, across its segments.
    private static void Scatter(LinearMemory memory, (ulong Address, int Length)[] segments, int at, ReadOnlySpan<byte> source)
    {
        foreach (var (address, length) in segments)
        {
            if (source.IsEmpty) return;
            if (at >= length)
            {
                at -= length;
                continue;
            }
            int take = Math.Min(length - at, source.Length);
            memory.Write(address + (ulong)at, source[..take]);
            source = source[take..];
            at = 0;
        }
    }

    // A device's code runs on a kernel thread: what it throws must not unwind into the kernel.
    private void Guard(Action call)
    {
        try
        {
            call();
        }
        catch (Exception e)
        {
            _log($"[usb] a device failed: {e.Message}");
        }
    }

    /// <summary>What a snapshot keeps: whether the driver registered the controller, and its ports.</summary>
    internal UsbSnapshot? SaveState() => Ports > 0 ? new UsbSnapshot(Started, Ports) : null;

    /// <summary>A restored kernel does not ask again. Its restore notifier reads the ports of this machine.</summary>
    internal void RestoreState(UsbSnapshot state) => Volatile.Write(ref _started, state.Started);

    /// <summary>The kernel exited: nothing is raised or finished any more.</summary>
    internal void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _transfers.Clear();
            _done.Clear();
        }
    }
}
