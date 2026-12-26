using Rulidot.Host;

namespace Rulidot.Devices;

/// <summary>
/// Host services for the rulidot-serial driver: the machine's <see cref="VirtualSerialPort"/>s by their numbers.
/// The driver calls on CPU 0's thread, and no call waits. The spans borrow the kernel's memory for one call.
/// </summary>
internal sealed class SerialDevice
{
    public const int Irq = 12;
    /// <summary>The ports the driver registers at most.</summary>
    public const int MaxPorts = 4;
    private const int ENODEV = 19;
    private const string Module = "rulidot_serial";

    private readonly VirtualSerialPort[] _ports;

    public SerialDevice(int ports, Action<int> raiseIrq)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ports);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ports, MaxPorts);
        _ports = [.. Enumerable.Range(0, ports).Select(index => new VirtualSerialPort(index, () => raiseIrq(Irq)))];
    }

    public IReadOnlyList<VirtualSerialPort> Ports => _ports;

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<int>(Init),
        nameof(Open) => new Func<int, int>(Open),
        nameof(Close) => new Action<int>(Close),
        nameof(Configure) => new Action<int, int, int>(Configure),
        nameof(Write) => new Func<int, ReadOnlySpan<byte>, int>(Write),
        nameof(Read) => new Func<int, Span<byte>, int>(Read),
        nameof(SetSignals) => new Action<int, int>(SetSignals),
        nameof(Status) => new Func<int, int>(Status),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    // A restored kernel may have registered more ports than this machine has: those have nothing attached
    private VirtualSerialPort? Port(int line) => (uint)line < (uint)_ports.Length ? _ports[line] : null;

    /// <summary>The number of ports. With none the driver registers nothing.</summary>
    public int Init() => _ports.Length;
    public int Open(int line) => Port(line)?.GuestOpen() ?? -ENODEV;
    public void Close(int line) => Port(line)?.GuestClose();
    public void Configure(int line, int baud, int settings) => Port(line)?.GuestConfigure(baud, settings);
    public int Write(int line, ReadOnlySpan<byte> data) => Port(line)?.GuestWrite(data) ?? data.Length;
    public int Read(int line, Span<byte> destination) => Port(line)?.GuestRead(destination) ?? 0;
    public void SetSignals(int line, int signals) => Port(line)?.GuestSetSignals(signals);
    public int Status(int line) => Port(line)?.GuestStatus() ?? 0;

    /// <summary>The kernel exited: the ports' streams end.</summary>
    public void Close()
    {
        foreach (var port in _ports) port.Close();
    }
}
