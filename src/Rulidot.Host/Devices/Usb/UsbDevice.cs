namespace Rulidot.Devices;

/// <summary>The speed of a device on a port. A SuperSpeed device is on the guest's USB 3 root hub, the others on its USB 2.0 one.</summary>
public enum UsbSpeed
{
    Low = 1,
    Full = 2,
    High = 3,
    Super = 5,
}

/// <summary>The kind of an endpoint's transfers.</summary>
public enum UsbTransferType
{
    Control = 0,
    Isochronous = 1,
    Bulk = 2,
    Interrupt = 3,
}

/// <summary>
/// A USB device of the host's: C# code that answers the transfers of the guest's drivers and usbfs programs
/// (<see cref="UsbController.Attach"/>). The guest enumerates it as it would a device on a cable, so the device
/// answers the standard requests too. <see cref="StandardUsbDevice"/> does that from descriptors.
/// </summary>
/// <remarks>
/// The methods are called on a kernel thread while the guest's USB core waits. They must not block and may
/// finish a transfer at once or keep it and finish it later from any thread.
/// </remarks>
public abstract class UsbDevice
{
    /// <summary>The speed the port reports for the device.</summary>
    public abstract UsbSpeed Speed { get; }

    /// <summary>The guest submitted a transfer. Finish it with one of its Complete methods, <see cref="UsbTransfer.Stall"/> or <see cref="UsbTransfer.Fail"/>.</summary>
    public abstract void Submit(UsbTransfer transfer);

    /// <summary>The guest withdrew a transfer, or the device was detached with the transfer pending. Finishing it afterwards does nothing.</summary>
    public virtual void Cancel(UsbTransfer transfer)
    {
    }

    /// <summary>The guest reset the port: the device is unconfigured and has address 0 again.</summary>
    public virtual void Reset()
    {
    }
}

/// <summary>A packet of an isochronous transfer: its place in the transfer's buffer.</summary>
public readonly record struct UsbIsochronousPacket(int Offset, int Length);

/// <summary>The result of one isochronous packet: zero or a negative Linux errno, and the bytes transferred.</summary>
public readonly record struct UsbIsochronousResult(int Status, int ActualLength);

/// <summary>One transfer of the guest's (a URB): a control request with its data stage, or data for one endpoint.</summary>
public sealed class UsbTransfer
{
    private const int EPIPE = 32;
    private readonly UsbController _controller;

    internal UsbTransfer(UsbController controller, int id, int port)
    {
        _controller = controller;
        Id = id;
        Port = port;
    }

    internal int Id { get; }
    // What the controller needs to write the result into the guest's buffers.
    internal (ulong Address, int Length)[] Segments = [];
    internal ulong IsochronousTable;
    internal int Status, Actual;
    internal byte[]? Result;
    internal UsbIsochronousResult[]? Results;

    /// <summary>The port of the device, from 1.</summary>
    public int Port { get; }
    /// <summary>The endpoint's address: its number, with 0x80 for an IN endpoint.</summary>
    public int Endpoint { get; internal init; }
    public UsbTransferType Type { get; internal init; }
    /// <summary>Whether the data goes to the guest. For a control transfer this is the direction of its data stage.</summary>
    public bool IsIn { get; internal init; }
    /// <summary>The 8-byte setup packet of a control transfer, otherwise empty.</summary>
    public ReadOnlyMemory<byte> Setup { get; internal init; }
    /// <summary>The bytes the guest sends, or the room it has for what it receives.</summary>
    public int Length { get; internal init; }
    /// <summary>The bytes of an OUT transfer. Empty for an IN transfer.</summary>
    public ReadOnlyMemory<byte> Data { get; internal init; }
    /// <summary>The endpoint's maximum packet size.</summary>
    public int MaxPacketSize { get; internal init; }
    /// <summary>The polling interval of a periodic endpoint, in frames or microframes.</summary>
    public int Interval { get; internal init; }
    /// <summary>An OUT transfer that fills its last packet ends with a zero-length packet.</summary>
    public bool ZeroPacket { get; internal init; }
    /// <summary>The guest treats a short read as an error. The guest's USB core applies it.</summary>
    public bool ShortNotOk { get; internal init; }
    /// <summary>The packets of an isochronous transfer, otherwise empty.</summary>
    public IReadOnlyList<UsbIsochronousPacket> Packets { get; internal init; } = [];

    /// <summary>
    /// Finishes an IN transfer with these bytes, of which the guest gets at most <see cref="Length"/>, or an OUT
    /// transfer whose bytes were all taken (give no data). False when the guest no longer waits for it.
    /// </summary>
    public bool Complete(ReadOnlySpan<byte> data = default)
        => IsIn ? _controller.Finish(this, 0, Math.Min(data.Length, Length), data[..Math.Min(data.Length, Length)].ToArray(), null)
            : _controller.Finish(this, 0, Length, null, null);

    /// <summary>Finishes an OUT transfer of which the device took only the first bytes.</summary>
    public bool Complete(int actualLength)
        => _controller.Finish(this, 0, Math.Clamp(actualLength, 0, Length), null, null);

    /// <summary>
    /// Finishes an isochronous transfer with one result per packet. For an IN transfer, <paramref name="data"/> has
    /// each packet's bytes at the packet's offset.
    /// </summary>
    public bool CompleteIsochronous(ReadOnlySpan<UsbIsochronousResult> results, ReadOnlySpan<byte> data = default)
        => _controller.Finish(this, 0, 0, IsIn ? data[..Math.Min(data.Length, Length)].ToArray() : null, results.ToArray());

    /// <summary>The endpoint stalled the transfer: the guest sees -EPIPE.</summary>
    public bool Stall() => Fail(-EPIPE);

    /// <summary>Fails the transfer with a negative Linux errno, such as -71 (EPROTO) for a protocol error.</summary>
    public bool Fail(int errno)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(errno, 0);
        return _controller.Finish(this, errno, 0, null, null);
    }
}
