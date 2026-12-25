// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel drivers/bluetooth/kwbt.c, Copyright (C) 2026 Pooya Parsa.
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_bt=Rulidot.Kernel.Modules.Bt.BtProvider")]

namespace Rulidot.Kernel.Modules.Bt;

public static class BtProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_bt";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotBtDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's Bluetooth HCI transport: hci0 while the host has a controller attached. H4 packets
/// (the type byte, then the command, ACL, SCO, ISO or event packet) cross through the host's
/// services, and the driver knows nothing of what is behind them. Linux keeps the hci_dev, the
/// send queue, the work items and the driver's state across snapshots. Every CPU gets fresh
/// bindings on restore, which resumes without running Init.
/// </summary>
public sealed class RulidotBtDriver
{
    // The status word: the attached controller's id above the events.
    private const int IdShift = 16, RoomEvent = 1 << 1, ChangeEvent = 1 << 2;
    // Packets taken from the host per call. A work item takes the rest.
    private const int Budget = 64, RetryMilliseconds = 10;
    // The largest packet taken: an ACL packet of 64 KiB with its header and type.
    private const int MaxPacket = 1 + 4 + 65535;
    private const byte AclPacket = 2, ScoPacket = 3, EventPacket = 4, IsoPacket = 5;
    private const int Eagain = 11, Enodev = 19;

    // struct link of drivers/bluetooth/rulidot_bt.c, under its lock.
    [StructLayout(LayoutKind.Sequential)]
    private struct Link
    {
        public long Registered; // what is registered: the attach work's alone
        public long Device;     // registered and current, or zero
        public int Id;          // the controller it is for (0: none or stale)
        public int HostId;      // what the host has attached, as last read
        public int TxFull;      // the host refused a packet: wait for room
    }

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private BtHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(BtProvider.ImportModule, _exports!, null));
    private BtHostServices Host => _host ?? throw new InvalidOperationException("Bluetooth services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int>(Init),
        [nameof(Service)] = new Action<long, int>(Service),
        [nameof(Follow)] = new Action<long>(Follow),
        [nameof(Up)] = new Func<int, int>(Up),
        [nameof(Down)] = new Action<int>(Down),
        [nameof(Transmit)] = new Func<long, long, long, int, int>(Transmit),
        [nameof(Purge)] = new Action<long, long>(Purge),
        [nameof(Restored)] = new Action<long>(Restored),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new BtHostServices(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe byte* Address(long address, int length)
    {
        if (_memory == 0 || address <= 0 || length < 0 || (ulong)address > _size || _size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Bluetooth buffer outside kernel memory");
        return (byte*)_memory + address;
    }

    private unsafe Span<byte> Buffer(long address, int length) => new(Address(address, length), length);
    private unsafe ref Link State(long address) => ref *(Link*)Address(address, sizeof(Link));

    // Without the host device nothing is registered or allocated.
    public int Init()
    {
        if (Host.Init() <= 0) return -Enodev;
        var api = Api;
        int error = api.Prepare();
        if (error != 0) return error;
        error = api.Request();
        if (error != 0)
        {
            api.Release();
            return error;
        }
        api.QueueAttach(); // A controller attached at boot.
        return 0;
    }

    // The interrupt handler and the receive work, on CPU 0: read the status and act on it. A
    // change, or from the interrupt a controller other than the registered one, is left to the
    // attach work. The work items do not ask again for an attach that failed. The host's next
    // interrupt does.
    public void Service(long link, int interrupt)
    {
        var host = Host;
        var api = Api;
        ref Link state = ref State(link);
        api.Lock();
        int status = host.Status();
        state.HostId = status >>> IdShift;
        bool change = (status & ChangeEvent) != 0 || (interrupt != 0 && state.HostId != state.Id);
        if ((status & RoomEvent) != 0) state.TxFull = 0;
        if (state.Id != 0 && state.Id == state.HostId) Receive(api, host, ref state);
        Drain(api, host, ref state);
        api.Unlock();
        if (change) api.QueueAttach();
    }

    // Under the lock on CPU 0: send what is queued, in order.
    private void Drain(Linux api, BtHostServices host, ref Link state)
    {
        long skb;
        while (state.TxFull == 0 && (skb = api.Peek()) != 0)
        {
            if (state.Id == 0)
            {
                api.Purge(); // Detached or stale: nowhere to go.
                return;
            }
            int error = host.Send(state.Id, Buffer(api.Data(skb), api.Length(skb)));
            if (error == -Eagain)
            {
                state.TxFull = 1; // The host keeps none of it and signals room later.
                return;
            }
            api.Sent(state.Device, skb, error);
        }
    }

    // Under the lock on CPU 0: take received packets.
    private void Receive(Linux api, BtHostServices host, ref Link state)
    {
        long hdev = state.Device;
        int id = state.Id;
        if (hdev == 0) return;
        for (int n = 0; n < Budget; n++)
        {
            int length = host.RxLength(id);
            if (length <= 0) return;
            if (length is < 2 or > MaxPacket)
            {
                host.Receive(id, []); // Not a packet: drop it. The host gives the next one after it.
                api.RxError(hdev);
                continue;
            }
            long skb = api.Alloc(length);
            if (skb == 0)
            {
                api.QueueRx(RetryMilliseconds); // The host keeps it. Try again a little later.
                return;
            }
            var packet = Buffer(api.Data(skb), length);
            if (host.Receive(id, packet) != length || packet[0] is not (EventPacket or AclPacket or ScoPacket or IsoPacket))
            {
                api.Drop(skb);
                api.RxError(hdev);
                continue;
            }
            api.Deliver(hdev, skb);
        }
        api.QueueRx(0); // More may be waiting: let others run first.
    }

    // hdev->open and hdev->close, on CPU 0.
    public int Up(int id) => Host.Open(id);
    public void Down(int id) => Host.Close(id);

    // hdev->send, in process context on any CPU. Only CPU 0 reaches the host: another CPU
    // queues the packet and has CPU 0's interrupt handler send it. A refused packet stays the
    // caller's: hci_send_frame() frees the skb when this returns an error.
    public int Transmit(long link, long hdev, long skb, int cpu)
    {
        var api = Api;
        ref Link state = ref State(link);
        api.Lock();
        if (state.Device != hdev || state.Id == 0)
        {
            api.Unlock();
            return -Enodev; // Detached or stale: the device is on its way out.
        }
        api.Enqueue(skb);
        if (cpu == 0) Drain(api, Host, ref state);
        else api.Kick();
        api.Unlock();
        return 0;
    }

    // hdev->close and hdev->flush: drop what waits to be sent for the device. All of the queue is its.
    public void Purge(long link, long hdev)
    {
        var api = Api;
        ref Link state = ref State(link);
        api.Lock();
        if (state.Device == hdev) api.Purge();
        api.Unlock();
    }

    // The attach work, on CPU 0, which may sleep: follow the host. Controllers come and go like
    // a USB dongle, so a controller that is gone or stale is unregistered and a new one registered.
    public void Follow(long link)
    {
        var host = Host;
        var api = Api;
        ref Link state = ref State(link);
        api.Lock();
        int status = host.Status();
        if ((status & RoomEvent) != 0) state.TxFull = 0;
        int want = state.HostId = status >>> IdShift;
        // Stale (a restored snapshot: id 0) or another controller now.
        bool stale = state.Registered != 0 && (state.Id == 0 || state.Id != want);
        api.Unlock();
        if (stale) Detach(api, ref state);
        if (state.Registered == 0 && want != 0) Register(api, host, ref state, want);
        // Packets that came meanwhile, and events the read above cleared.
        Service(link, 0);
    }

    private static void Detach(Linux api, ref Link state)
    {
        long hdev = state.Registered;
        api.Lock();
        state.Device = 0;
        state.Id = 0;
        state.TxFull = 0;
        api.Purge();
        api.Unlock();
        state.Registered = 0;
        api.Unregister(hdev);
    }

    private static void Register(Linux api, BtHostServices host, ref Link state, int id)
    {
        int bus = host.Info(id);
        if (bus < 0) return;
        long hdev = api.Create(id, bus);
        if (hdev == 0) return;
        // Current before registering: the power-on work may send at once.
        api.Lock();
        state.Device = hdev;
        state.Id = id;
        state.TxFull = 0;
        api.Unlock();
        if (api.Register(hdev) < 0)
        {
            api.Lock();
            state.Device = 0;
            state.Id = 0;
            api.Purge();
            api.Unlock();
            api.Free(hdev);
            return;
        }
        state.Registered = hdev;
    }

    // A snapshot was restored: the new host has none of the controller's state. Make the device
    // stale now and leave its removal, and the attach of what the new host has, to the work item.
    // Runs on any CPU while every other task is parked.
    public void Restored(long link)
    {
        var api = Api;
        ref Link state = ref State(link);
        api.Lock();
        state.Id = 0;
        state.TxFull = 0;
        api.Purge();
        api.Unlock();
        api.QueueAttach();
    }
}
