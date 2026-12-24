using System.Buffers.Binary;
using System.Text;

namespace Rulidot.Devices;

/// <summary>
/// A device with one configuration that answers the standard requests of enumeration from its descriptors.
/// A subclass handles class and vendor requests (<see cref="Control"/>) and its other endpoints
/// (<see cref="Transfer"/>).
/// </summary>
public abstract class StandardUsbDevice : UsbDevice
{
    private const int GetStatus = 0, ClearFeature = 1, SetFeature = 3, SetAddress = 5, GetDescriptor = 6,
        GetConfiguration = 8, SetConfiguration = 9, GetInterface = 10, SetInterface = 11;
    private const int DeviceType = 1, ConfigurationType = 2, StringType = 3;
    private readonly byte[] _device, _configuration;
    private readonly string[] _strings;

    /// <param name="speed">The speed the port reports.</param>
    /// <param name="deviceDescriptor">The 18-byte device descriptor.</param>
    /// <param name="configurationDescriptor">The configuration descriptor with its interfaces and endpoints.</param>
    /// <param name="strings">The strings that the descriptors name by index, from index 1.</param>
    protected StandardUsbDevice(UsbSpeed speed, ReadOnlySpan<byte> deviceDescriptor, ReadOnlySpan<byte> configurationDescriptor, params string[] strings)
    {
        if (deviceDescriptor.Length != 18 || deviceDescriptor[1] != DeviceType) throw new ArgumentException("Expected an 18-byte device descriptor", nameof(deviceDescriptor));
        if (configurationDescriptor.Length < 9 || configurationDescriptor[1] != ConfigurationType
            || BinaryPrimitives.ReadUInt16LittleEndian(configurationDescriptor[2..]) != configurationDescriptor.Length)
            throw new ArgumentException("Expected a configuration descriptor with its total length", nameof(configurationDescriptor));
        Speed = speed;
        _device = deviceDescriptor.ToArray();
        _configuration = configurationDescriptor.ToArray();
        _strings = strings;
    }

    public sealed override UsbSpeed Speed { get; }

    /// <summary>The address the guest gave the device, or 0 after a reset.</summary>
    public int Address { get; private set; }

    /// <summary>The configuration the guest selected, or 0 while the device is unconfigured.</summary>
    public int Configuration { get; private set; }

    public sealed override void Submit(UsbTransfer transfer)
    {
        if (transfer.Type != UsbTransferType.Control)
        {
            Transfer(transfer);
            return;
        }
        var setup = transfer.Setup.Span;
        if ((setup[0] & 0x60) != 0)
        {
            Control(transfer);
            return;
        }
        int value = BinaryPrimitives.ReadUInt16LittleEndian(setup[2..]);
        switch (setup[1])
        {
            case GetStatus:
                transfer.Complete([0, 0]);
                break;
            case ClearFeature or SetFeature or SetInterface:
                transfer.Complete();
                break;
            case SetAddress:
                Address = value;
                transfer.Complete();
                break;
            case GetDescriptor when Descriptor(value >> 8, value & 0xff) is { } descriptor:
                transfer.Complete(descriptor.Span);
                break;
            case GetConfiguration:
                transfer.Complete([(byte)Configuration]);
                break;
            case SetConfiguration:
                Configuration = value & 0xff;
                Configured();
                transfer.Complete();
                break;
            case GetInterface:
                transfer.Complete([0]);
                break;
            default:
                transfer.Stall();
                break;
        }
    }

    /// <summary>A descriptor by type and index, or null to stall the request. The default has the device, the configuration and the strings.</summary>
    protected virtual ReadOnlyMemory<byte>? Descriptor(int type, int index) => type switch
    {
        DeviceType => _device,
        ConfigurationType when index == 0 => _configuration,
        StringType when index == 0 => new byte[] { 4, StringType, 0x09, 0x04 }, // English (United States)
        StringType when index <= _strings.Length => (byte[])[(byte)(2 + 2 * _strings[index - 1].Length), StringType, .. Encoding.Unicode.GetBytes(_strings[index - 1])],
        _ => default(ReadOnlyMemory<byte>?), // not a null array, which would convert to an empty descriptor
    };

    /// <summary>A class or vendor request on the default endpoint. The default stalls it.</summary>
    protected virtual void Control(UsbTransfer transfer) => transfer.Stall();

    /// <summary>A transfer on another endpoint. The default stalls it.</summary>
    protected virtual void Transfer(UsbTransfer transfer) => transfer.Stall();

    /// <summary>The guest selected <see cref="Configuration"/>.</summary>
    protected virtual void Configured()
    {
    }

    public override void Reset() => (Address, Configuration) = (0, 0);
}
