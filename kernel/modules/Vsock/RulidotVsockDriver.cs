// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel net/vmw_vsock/kwvsock.c, Copyright (C) 2026 Pooya Parsa.
using System.Buffers.Binary;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_vsock=Rulidot.Kernel.Modules.Vsock.VsockProvider")]

namespace Rulidot.Kernel.Modules.Vsock;

public static class VsockProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_vsock";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotVsockDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's AF_VSOCK transport. Linux retains the queue, work items and socket state across
/// snapshots. Every CPU gets fresh bindings on restore, which resumes without running Init.
/// </summary>
public sealed class RulidotVsockDriver
{
    private const int HeaderSize = 44, LengthOffset = 24;
    private const int Batch = 64, RetryMilliseconds = 10, Eagain = 11;
    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private VsockHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(VsockProvider.ImportModule, _exports!, null));
    private VsockHostServices Host => _host ?? throw new InvalidOperationException("Vsock services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int, int, int>(Init),
        [nameof(Interrupt)] = new Action(Interrupt),
        [nameof(Transmit)] = new Action<long, int, int>(Transmit),
        [nameof(Drain)] = new Action(Drain),
        [nameof(Receive)] = new Action<int>(Receive),
        [nameof(Keep)] = new Func<int, int, int>(Keep),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new VsockHostServices(resolve);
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
            throw new InvalidOperationException("Vsock buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    public int Init(int guestCid, int rxMax)
    {
        int error = Host.Init(guestCid, rxMax);
        if (error < 0) return error;
        var api = Api;
        error = api.Prepare();
        if (error != 0) return error;
        bool irq = false, registered = false;
        try
        {
            error = api.Request();
            if (error != 0) return error;
            irq = true;
            error = api.Register();
            if (error != 0) return error;
            registered = true;
            api.QueueRx(0); // The host may have queued packets before the IRQ handler existed.
            return 0;
        }
        finally
        {
            if (!registered)
            {
                if (irq) api.Unrequest();
                api.Release();
            }
        }
    }

    public void Interrupt()
    {
        var api = Api;
        api.QueueRx(0);
        if (api.Queued() != 0) api.QueueTx();
    }

    // Only CPU 0 can send or use the shared bounce buffer. A pending packet takes precedence
    // over new traffic until the host signals that it can take more.
    public void Transmit(long skb, int length, int cpu)
    {
        var api = Api;
        if (cpu == 0 && api.Queued() == 0 && TrySend(api, skb, length)) return;
        api.Enqueue(skb, 0);
        if (cpu != 0) api.QueueTx();
    }

    public void Drain()
    {
        var api = Api;
        long skb;
        while ((skb = api.Dequeue()) != 0)
        {
            if (TrySend(api, skb, api.Length(skb))) continue;
            api.Enqueue(skb, 1);
            break;
        }
    }

    private bool TrySend(Linux api, long skb, int length)
    {
        long data = length == 0 ? 0 : api.Payload(skb);
        if (length == 0 || data != 0)
        {
            var header = Buffer(api.Header(skb), HeaderSize);
            if (Host.Send(header, length == 0 ? [] : Buffer(data, length)) == -Eagain) return false;
        }
        api.Consume(skb);
        return true;
    }

    public void Receive(int rxMax)
    {
        var host = Host;
        var api = Api;
        for (int n = 0; n < Batch; n++)
        {
            int length = host.RxLength();
            if (length == 0) return;
            if (length < HeaderSize || length > rxMax)
            {
                host.Receive([]); // Drop the malformed packet.
                continue;
            }
            long skb = api.Alloc(length);
            if (skb == 0)
            {
                api.QueueRx(RetryMilliseconds); // Leave the packet at the head of the host queue.
                return;
            }
            var packet = Buffer(api.Header(skb), length);
            int payload = length - HeaderSize;
            if (host.Receive(packet) != length || BinaryPrimitives.ReadUInt32LittleEndian(packet[LengthOffset..]) != payload)
            {
                api.Drop(skb);
                continue;
            }
            api.Deliver(skb, payload);
        }
        api.QueueRx(0); // Yield to other work before taking another batch.
    }

    // The restore notifier asks only about established sockets, before other tasks resume.
    public int Keep(int guestPort, int hostPort) => Host.Keep(guestPort, hostPort);
}
