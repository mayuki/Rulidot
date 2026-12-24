// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel drivers/usb/host/kwusb.c, Copyright (C) 2026 Pooya Parsa.
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_usb=Rulidot.Kernel.Modules.Usb.UsbProvider")]

namespace Rulidot.Kernel.Modules.Usb;

public static class UsbProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_usb";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotUsbDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's USB host controller: an emulated USB 2.0 root hub for low, full and high speed
/// devices and a USB 3 root hub for SuperSpeed ones, with the same ports on either. Every URB
/// goes to the host whole. Linux keeps the port table, the URB records and their lists under one
/// lock and across snapshots, so each call starts from Linux memory and a restore needs no Init.
/// </summary>
/// <remarks>
/// Linux calls every method but Init with its lock held and interrupts off. Only CPU 0 has the
/// host. Another CPU queues its work and raises the interrupt there.
/// </remarks>
public sealed class RulidotUsbDriver
{
    private const int MaxPorts = 8, ReapBatch = 64;
    // struct ru_state: the port count, the root hubs to poll, the ports and the reaped completions.
    private const int PollOffset = 4, PortsOffset = 8, PortSize = 16, ReapedOffset = PortsOffset + MaxPorts * PortSize;
    private const uint PollHigh = 1, PollSuper = 2;
    // The lists a URB waits in.
    private const int Pending = 0, Inflight = 1, Cancelling = 2;
    // The host's port status word: levels, then events that the read clears.
    private const uint HostConnected = 1, HostChange = 1 << 8, HostResetEnded = 1 << 9;
    private const int HostSpeedShift = 1, HostSpeedMask = 7, HostReset = 1;
    private const int SpeedLow = 1, SpeedHigh = 3, SpeedSuper = 5;

    // Linux values. The bindings check each one when the kernel is built.
    private const int ENOMEM = 12, ENODEV = 19, EPIPE = 32, ECONNRESET = 104, ESHUTDOWN = 108;
    private const uint StatConnection = 0x0001, StatEnable = 0x0002, StatSuspend = 0x0004, StatReset = 0x0010,
        StatPower = 0x0100, StatLowSpeed = 0x0200, StatHighSpeed = 0x0400, SuperStatPower = 0x0200;
    private const uint ChangeConnection = 0x0001, ChangeSuspend = 0x0004, ChangeReset = 0x0010, ChangeBhReset = 0x0020,
        ChangeLinkState = 0x0040, ChangeConfigError = 0x0080, ChangeMask = 0x00ff_0000;
    private const int ClearHubFeature = 0x2001, ClearPortFeature = 0x2301, GetHubDescriptor = 0xa006, GetHubStatus = 0xa000,
        GetPortStatus = 0xa300, SetHubFeature = 0x2003, SetPortFeature = 0x2303, SetHubDepth = 0x200c,
        GetPortErrorCount = 0xa30d, GetDescriptor = 0x8006;
    private const int FeatureEnable = 1, FeatureSuspend = 2, FeatureReset = 4, FeatureLinkState = 5, FeaturePower = 8,
        FeatureChangeConnection = 16, FeatureChangeReset = 20, FeatureTest = 21, FeatureIndicator = 22,
        FeatureU1Timeout = 23, FeatureU2Timeout = 24, FeatureChangeLinkState = 25, FeatureChangeConfigError = 26,
        FeatureRemoteWakeMask = 27, FeatureBhReset = 28, FeatureChangeBhReset = 29, FeatureForceLinkPmAccept = 30;
    private const int HubDescriptorSize = 15, HubDescriptor = 0x29, SuperHubDescriptor = 0x2a, SuperHubDescriptorSize = 12,
        BosDescriptor = 0x0f;

    // The root hub of a SuperSpeed bus has a BOS descriptor with one SuperSpeed capability at 5 Gbps.
    private static ReadOnlySpan<byte> Bos => [5, BosDescriptor, 15, 0, 1, 10, 0x10, 3, 0, 8, 0, 3, 0, 0, 0];

    [StructLayout(LayoutKind.Sequential, Size = PortSize)]
    private struct Port
    {
        /// <summary>wPortStatus | wPortChange &lt;&lt; 16 on the USB 2.0 and the USB 3 root hub.</summary>
        public uint High, Super;
        /// <summary>The device's speed as the host last said.</summary>
        public byte Speed;
        private byte _present, _onSuper, _live, _resetting, _resetRequested;

        /// <summary>The host has a device in the slot.</summary>
        public bool Present { readonly get => _present != 0; set => _present = value ? (byte)1 : (byte)0; }
        /// <summary>The device is on the USB 3 root hub.</summary>
        public bool OnSuper { readonly get => _onSuper != 0; set => _onSuper = value ? (byte)1 : (byte)0; }
        /// <summary>A finished reset enabled the port: URBs go to the host.</summary>
        public bool Live { readonly get => _live != 0; set => _live = value ? (byte)1 : (byte)0; }
        /// <summary>The port waits for the host's reset.</summary>
        public bool Resetting { readonly get => _resetting != 0; set => _resetting = value ? (byte)1 : (byte)0; }
        /// <summary>Another CPU asked for a reset that CPU 0 has yet to send.</summary>
        public bool ResetRequested { readonly get => _resetRequested != 0; set => _resetRequested = value ? (byte)1 : (byte)0; }

        [UnscopedRef] public ref uint Word(bool super) => ref super ? ref Super : ref High;
        /// <summary>The status word on the root hub that has the device.</summary>
        [UnscopedRef] public ref uint Own => ref Word(OnSuper);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Completion
    {
        public readonly int Id, Status, Actual, Errors;
    }

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private UsbHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(UsbProvider.ImportModule, _exports!, null));
    private UsbHostServices Host => _host ?? throw new InvalidOperationException("USB services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<long, int>(Init),
        [nameof(Interrupt)] = new Action<long, long>(Interrupt),
        [nameof(Resync)] = new Action<long>(Resync),
        [nameof(Restored)] = new Action<long, long>(Restored),
        [nameof(Enqueue)] = new Func<long, long, int, int, int, long, int>(Enqueue),
        [nameof(Dequeue)] = new Action<long, long, int, int, long>(Dequeue),
        [nameof(HubStatus)] = new Func<long, int, long, int>(HubStatus),
        [nameof(HubControl)] = new Func<long, int, int, int, int, long, int, int, int>(HubControl),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new UsbHostServices(resolve);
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
            throw new InvalidOperationException("USB buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    private Span<Port> Ports(long state)
    {
        int count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(Buffer(state, 4)), MaxPorts);
        return MemoryMarshal.Cast<byte, Port>(Buffer(state + PortsOffset, count * PortSize));
    }

    // Linux polls these root hubs once it has dropped the lock.
    private ref uint Poll(long state) => ref MemoryMarshal.AsRef<uint>(Buffer(state + PollOffset, sizeof(uint)));

    /// <summary>Registers the two root hubs when the host offers ports. Runs once per boot, on CPU 0.</summary>
    public int Init(long state)
    {
        // A host without the controller offers no service at all.
        int ports = _host?.Init() ?? 0;
        if (ports <= 0) return -ENODEV;
        var api = Api;
        int error = api.Prepare(Math.Min(ports, MaxPorts));
        if (error != 0) return error;
        int created = 0, added = 0;
        bool irq = false, ready = false;
        try
        {
            // The USB 3 root hub shares the first one's controller, so it comes second.
            for (int super = 0; super < 2; super++)
            {
                error = api.Create(super);
                if (error != 0) return error;
                created++;
                error = api.Add(super);
                if (error != 0) return error;
                added++;
            }
            error = api.Request();
            if (error != 0) return error;
            irq = true;
            api.Watch();
            api.Resync(); // The host may have attached devices before the handler existed.
            ready = true;
            return 0;
        }
        finally
        {
            if (!ready)
            {
                if (irq) api.Unrequest();
                for (int super = created - 1; super >= 0; super--)
                {
                    if (super < added) api.Remove(super);
                    api.Put(super);
                }
                api.Release();
            }
        }
    }

    /// <summary>Everything CPU 0 does for the host: queued work, completions, then the ports.</summary>
    public void Interrupt(long state, long done)
    {
        var api = Api;
        var host = Host;
        var ports = Ports(state);
        ref uint poll = ref Poll(state);
        FlushPending(api, host, done);
        long urb;
        while ((urb = api.First(Cancelling)) != 0)
        {
            host.Cancel(api.Id(urb));
            api.Finish(urb, -ECONNRESET, done); // usbcore gives the unlink status
        }
        for (int slot = 0; slot < ports.Length; slot++)
        {
            if (!ports[slot].ResetRequested) continue;
            SendReset(host, ref ports[slot], slot);
            poll |= ports[slot].OnSuper ? PollSuper : PollHigh;
        }
        var reaped = MemoryMarshal.Cast<byte, Completion>(Buffer(state + ReapedOffset, ReapBatch * 16));
        int count;
        do
        {
            count = Math.Clamp(host.Reap(state + ReapedOffset, ReapBatch), 0, ReapBatch);
            foreach (ref readonly var completion in reaped[..count])
            {
                urb = api.Find(completion.Id);
                if (urb == 0 || api.Where(urb) == Pending)
                {
                    api.Unknown(completion.Id);
                    continue;
                }
                api.Complete(urb, completion.Actual, completion.Errors);
                api.Finish(urb, completion.Status, done);
            }
        } while (count == ReapBatch);

        int changed = host.Changed();
        for (int slot = 0; slot < ports.Length; slot++)
        {
            if ((changed & (1 << slot)) == 0) continue;
            Update(ref ports[slot], (uint)host.Port(slot));
            poll |= PollHigh | PollSuper;
        }
    }

    /// <summary>Reads every port from the host again, after boot and after a restore. Runs on CPU 0.</summary>
    public void Resync(long state)
    {
        var host = Host;
        var ports = Ports(state);
        for (int slot = 0; slot < ports.Length; slot++) Update(ref ports[slot], (uint)host.Port(slot));
        Poll(state) |= PollHigh | PollSuper;
    }

    /// <summary>
    /// A restored snapshot runs on a new host, which knows none of the URBs or devices. Every URB
    /// comes back with -ESHUTDOWN and every port is disconnected before CPU 0 reads the ports again.
    /// </summary>
    public void Restored(long state, long done)
    {
        var api = Api;
        for (int list = Pending; list <= Cancelling; list++)
        {
            long urb;
            while ((urb = api.First(list)) != 0) api.Finish(urb, -ESHUTDOWN, done);
        }
        foreach (ref var port in Ports(state)) Update(ref port, HostChange);
        api.Resync();
    }

    /// <summary>Takes a URB for a device on a root hub port. An endpoint's URBs keep their order across CPUs.</summary>
    public int Enqueue(long state, long urb, int slot, int super, int cpu, long done)
    {
        var ports = Ports(state);
        if ((uint)slot >= (uint)ports.Length) return -ENODEV;
        ref Port port = ref ports[slot];
        if (!port.Live || port.OnSuper != (super != 0)) return -ENODEV;
        var api = Api;
        int error = api.Link(urb);
        if (error != 0) return error;
        if (cpu == 0 && api.First(Pending) == 0)
        {
            error = Host.Submit(api.Transfer(urb));
            if (error != 0)
            {
                api.Unlink(urb);
                return error;
            }
            api.Queue(urb, Inflight);
            return 0;
        }
        // Behind the URBs that other CPUs queued before it.
        api.Queue(urb, Pending);
        if (cpu == 0) FlushPending(api, Host, done);
        else api.Kick();
        return 0;
    }

    /// <summary>
    /// Unlinks a URB. The host forgets it and writes nothing for it afterwards, so it is given back
    /// at once with the unlink status.
    /// </summary>
    public void Dequeue(long state, long urb, int status, int cpu, long done)
    {
        var api = Api;
        switch (api.Where(urb))
        {
            case Pending:
                api.Finish(urb, status, done);
                break;
            case Inflight when cpu == 0:
                Host.Cancel(api.Id(urb));
                api.Finish(urb, status, done);
                break;
            case Inflight:
                api.Queue(urb, Cancelling);
                api.Kick();
                break;
        }
    }

    /// <summary>The root hub's status change bitmap: its length in bytes, or zero when nothing changed.</summary>
    public int HubStatus(long state, int super, long buffer)
    {
        var ports = Ports(state);
        int length = (ports.Length + 1 + 7) / 8;
        var bits = Buffer(buffer, length);
        bits.Clear();
        bool changed = false;
        for (int slot = 0; slot < ports.Length; slot++)
        {
            if ((ports[slot].Word(super != 0) & ChangeMask) == 0) continue;
            bits[(slot + 1) / 8] |= (byte)(1 << ((slot + 1) % 8));
            changed = true;
        }
        return changed ? length : 0;
    }

    /// <summary>A control request to a root hub. The buffer holds a hub descriptor or the request's length.</summary>
    public int HubControl(long state, int super, int request, int value, int index, long buffer, int length, int cpu)
    {
        var ports = Ports(state);
        bool onSuper = super != 0;
        int slot = (index & 0xff) - 1;
        bool valid = (uint)slot < (uint)ports.Length;
        int result = request switch
        {
            ClearHubFeature => 0,
            SetHubFeature => -EPIPE,
            GetHubStatus => Zero(buffer),
            GetHubDescriptor => DescribeHub(ports.Length, onSuper, value, buffer, length),
            GetDescriptor => DescribeBos(onSuper, value, buffer, length),
            GetPortErrorCount => onSuper && valid ? Zero(buffer) : -EPIPE,
            SetHubDepth => onSuper ? 0 : -EPIPE,
            GetPortStatus when valid => Status(ports[slot].Word(onSuper), buffer),
            ClearPortFeature when valid => ClearFeature(ref ports[slot], onSuper, value),
            SetPortFeature when valid => SetFeature(ref ports[slot], slot, onSuper, value, cpu),
            _ => -EPIPE,
        };
        if (valid && (ports[slot].Word(onSuper) & ChangeMask) != 0) Poll(state) |= onSuper ? PollSuper : PollHigh;
        return result;
    }

    private int Zero(long buffer)
    {
        Buffer(buffer, 4).Clear();
        return 0;
    }

    private int Status(uint word, long buffer)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Buffer(buffer, 4), word);
        return 0;
    }

    private int DescribeHub(int ports, bool super, int value, long buffer, int length)
    {
        if (super && (length < SuperHubDescriptorSize || value != SuperHubDescriptor << 8)) return -EPIPE;
        var d = Buffer(buffer, HubDescriptorSize);
        d.Clear();
        d[2] = (byte)ports;
        d[3] = 1; // wHubCharacteristics: individual port power switching, global over-current protection
        if (super)
        {
            d[0] = SuperHubDescriptorSize;
            d[1] = SuperHubDescriptor;
            d[7] = 4; // bHubHdrDecLat
            d[10] = d[11] = 0xff; // DeviceRemovable
            return 0;
        }
        int width = ports / 8 + 1;
        d[0] = (byte)(7 + 2 * width);
        d[1] = HubDescriptor;
        d.Slice(7 + width, width).Fill(0xff); // PortPwrCtrlMask, after a DeviceRemovable of zeros
        return 0;
    }

    private int DescribeBos(bool super, int value, long buffer, int length)
    {
        if (!super || value >> 8 != BosDescriptor) return -EPIPE;
        int count = Math.Min(length, Bos.Length);
        Bos[..count].CopyTo(Buffer(buffer, count));
        return count;
    }

    private static int ClearFeature(ref Port port, bool super, int feature)
    {
        ref uint word = ref port.Word(super);
        switch (feature)
        {
            case FeatureEnable:
                word &= ~StatEnable;
                if (port.OnSuper == super) port.Live = false;
                break;
            case FeatureSuspend:
                if (super) return -EPIPE;
                // Resumed at once: nothing is suspended on the host's side.
                if ((word & StatSuspend) != 0) word = (word & ~StatSuspend) | ChangeSuspend << 16;
                break;
            case FeaturePower:
                word &= ~(super ? SuperStatPower : StatPower);
                break;
            case >= FeatureChangeConnection and <= FeatureChangeReset:
                word &= ~(1u << feature);
                break;
            case FeatureChangeBhReset:
                word &= ~(ChangeBhReset << 16);
                break;
            case FeatureChangeLinkState:
                word &= ~(ChangeLinkState << 16);
                break;
            case FeatureChangeConfigError:
                word &= ~(ChangeConfigError << 16);
                break;
        }
        return 0;
    }

    private int SetFeature(ref Port port, int slot, bool super, int feature, int cpu)
    {
        ref uint word = ref port.Word(super);
        switch (feature)
        {
            case FeaturePower:
                word |= super ? SuperStatPower : StatPower;
                return 0;
            case FeatureBhReset when !super:
                return -EPIPE;
            case FeatureBhReset or FeatureReset:
                Reset(ref port, slot, super, cpu);
                return 0;
            case FeatureSuspend:
                if (super) return -EPIPE;
                if ((word & StatEnable) != 0) word |= StatSuspend;
                return 0;
            case FeatureLinkState or FeatureU1Timeout or FeatureU2Timeout or FeatureRemoteWakeMask or FeatureForceLinkPmAccept:
                return super ? 0 : -EPIPE; // No link to manage.
            case FeatureIndicator or FeatureTest:
                return 0;
            default:
                return -EPIPE;
        }
    }

    // SetPortFeature(PORT_RESET or BH_PORT_RESET). The port is enabled when the host says the reset is done.
    private void Reset(ref Port port, int slot, bool super, int cpu)
    {
        bool here = port.Present && port.OnSuper == super;
        ref uint word = ref port.Word(super);
        if (super)
            word = (word & ~0xffffu) | SuperStatPower | (here ? StatConnection : 0) | StatReset;
        else
            word = (word & ~(StatEnable | StatSuspend | StatLowSpeed | StatHighSpeed)) | StatReset;
        if (!here)
        {
            word = (word & ~StatReset) | ChangeReset << 16;
            return;
        }
        port.Live = false;
        port.Resetting = true;
        if (cpu == 0)
        {
            SendReset(Host, ref port, slot);
            return;
        }
        port.ResetRequested = true;
        Api.Kick();
    }

    // The first resets after a connection are answered at once. Later ones reset the device.
    private static void SendReset(UsbHostServices host, ref Port port, int slot)
    {
        port.ResetRequested = false;
        int result = host.PortOp(slot, HostReset);
        if (result != 0) ResetDone(ref port, result > 0);
    }

    private static void ResetDone(ref Port port, bool ok)
    {
        ref uint word = ref port.Own;
        port.Resetting = false;
        port.ResetRequested = false;
        if ((word & StatReset) == 0) return;
        word = (word & ~StatReset) | ChangeReset << 16;
        if (!ok || !port.Present) return;
        word |= StatEnable;
        if (!port.OnSuper)
            word |= port.Speed switch { SpeedLow => StatLowSpeed, SpeedHigh => StatHighSpeed, _ => 0 };
        port.Live = true;
    }

    // Takes a port's status from the host into the root hubs' port status.
    private static void Update(ref Port port, uint status)
    {
        bool connected = (status & HostConnected) != 0;
        byte speed = (byte)((status >> HostSpeedShift) & HostSpeedMask);
        bool super = speed >= SpeedSuper;
        if ((status & HostChange) != 0 || connected != port.Present || (connected && super != port.OnSuper))
        {
            if (port.Present)
            {
                // The speed bits are the USB 2.0 root hub's. On the USB 3 one the first is the port's power.
                uint gone = StatConnection | StatEnable | StatSuspend | StatReset;
                if (!port.OnSuper) gone |= StatLowSpeed | StatHighSpeed;
                port.Own = (port.Own & ~gone) | ChangeConnection << 16;
            }
            port.Live = false;
            port.Resetting = false;
            port.ResetRequested = false;
            port.Present = connected;
            port.Speed = speed;
            port.OnSuper = super;
            if (connected) port.Own |= StatConnection | ChangeConnection << 16;
        }
        if ((status & HostResetEnded) != 0 && port.Resetting) ResetDone(ref port, true);
    }

    // Hands the host what other CPUs queued, in order. A URB the host refuses is given back with the error.
    private static void FlushPending(Linux api, UsbHostServices host, long done)
    {
        long urb;
        while ((urb = api.First(Pending)) != 0)
        {
            int error = host.Submit(api.Transfer(urb));
            if (error != 0) api.Finish(urb, error, done);
            else api.Queue(urb, Inflight);
        }
    }
}
