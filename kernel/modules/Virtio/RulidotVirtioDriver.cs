// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel drivers/virtio/kwvirtio.c, Copyright (C) 2026 Pooya Parsa.
using System.Numerics;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_virtio=Rulidot.Kernel.Modules.Virtio.VirtioProvider")]

namespace Rulidot.Kernel.Modules.Virtio;

public static class VirtioProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_virtio";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotVirtioDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's virtio transport to the host's device models. Linux retains the devices, their
/// rings and status across snapshots. Every CPU gets fresh bindings on restore, which resumes
/// without running Init. Linux sends each call but Notify to CPU 0, where the host answers.
/// </summary>
public sealed class RulidotVirtioDriver
{
    private const long Version1 = 1L << 32; // VIRTIO_F_VERSION_1
    private const int UsedBuffers = 1, ConfigChange = 2; // the interrupt status bits of virtio-mmio
    private const int Enoent = 2, Enomem = 12, Einval = 22;
    // The rings and the drivers' buffers hold addresses in the kernel's memory, of any size.
    private const int DmaBits = 64;
    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private VirtioHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(VirtioProvider.ImportModule, _exports!, null));
    private VirtioHostServices Host => _host ?? throw new InvalidOperationException("Virtio services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int, int>(Init),
        [nameof(Features)] = new Func<int, long>(Features),
        [nameof(Accept)] = new Func<int, long, int>(Accept),
        [nameof(Config)] = new Func<int, int, long, int, int, int>(Config),
        [nameof(Status)] = new Action<int, int>(Status),
        [nameof(FindQueues)] = new Func<long, int, int, long, long, int>(FindQueues),
        [nameof(DeleteQueues)] = new Action<long, int>(DeleteQueues),
        [nameof(Notify)] = new Func<long, int, int, int, int>(Notify),
        [nameof(Interrupt)] = new Func<long, int, int, long, int>(Interrupt),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new VirtioHostServices(resolve);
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
            throw new InvalidOperationException("Virtio buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    /// <summary>
    /// Registers the host's devices, numbered from zero without gaps, and returns how many Linux has.
    /// A host without devices needs no Linux call, and nothing is allocated.
    /// </summary>
    public int Init(int max)
    {
        var host = Host;
        int added = 0;
        for (int index = 0; index < max; index++)
        {
            int id = host.Init(index);
            if (id <= 0) break;
            var api = Api;
            int error = Add(api, index, id);
            api.Report(index, id, error);
            if (error == 0) added++;
        }
        return added;
    }

    // Each device gets a platform device as its parent, on which its drivers map their buffers.
    private static int Add(Linux api, int index, int id)
    {
        long platform = api.Platform(index, DmaBits);
        if (platform <= 0) return platform < 0 ? (int)platform : -Enomem;
        long device = api.Create(platform, index, id);
        if (device == 0)
        {
            api.Unplatform(platform);
            return -Enomem;
        }
        int error = api.Register(device);
        if (error == 0) return 0;
        api.Put(device); // The last reference frees it.
        api.Unplatform(platform);
        return error;
    }

    public long Features(int device) => Host.Features(device);

    // Linux has let virtio_ring take its features. The devices are modern ones only.
    public int Accept(int device, long features) =>
        (features & Version1) != 0 && Host.SetFeatures(device, features) >= 0 ? 0 : -Einval;

    public int Config(int device, int offset, long buffer, int length, int write)
    {
        if (offset < 0 || length <= 0) return -Einval;
        var bytes = Buffer(buffer, length);
        if (write != 0) Host.WriteConfig(device, offset, bytes);
        else Host.ReadConfig(device, offset, bytes);
        return 0;
    }

    // Linux keeps the status byte that the driver reads back. Zero resets the device during the call.
    public void Status(int device, int status) => Host.Status(device, status);

    /// <summary>
    /// A driver's queues. Linux numbers those with a name in order. Each gets a split ring
    /// of at most the host's size, whose addresses the host is told. A failure takes all of them down.
    /// </summary>
    public int FindQueues(long transport, int device, int count, long queues, long info)
    {
        var api = Api;
        var host = Host;
        int error = api.Request(transport);
        if (error != 0) return error;
        int index = 0;
        for (int slot = 0; slot < count; slot++)
        {
            if (api.QueueNamed(info, slot) == 0)
            {
                api.QueueNone(queues, slot);
                continue;
            }
            error = Setup(api, host, transport, device, queues, info, slot, index++);
            if (error == 0) continue;
            DeleteQueues(transport, device);
            return error;
        }
        return 0;
    }

    private static int Setup(Linux api, VirtioHostServices host, long transport, int device, long queues, long info, int slot, int index)
    {
        int max = host.QueueMax(device, index);
        if (max <= 0) return -Enoent;
        long queue = api.QueueCreate(transport, queues, info, slot, index, max);
        if (queue == 0) return -Enomem;
        int error = host.QueueSet(device, index, api.QueueSize(queue), api.QueueDesc(queue), api.QueueAvail(queue), api.QueueUsed(queue));
        if (error >= 0) return 0;
        api.QueueDelete(queue);
        api.QueueNone(queues, slot);
        return error;
    }

    // The host lets go of a queue's rings before Linux frees them.
    public void DeleteQueues(long transport, int device)
    {
        var api = Api;
        var host = Host;
        long queue;
        while ((queue = api.QueueFirst(transport)) != 0)
        {
            host.QueueSet(device, api.QueueIndex(queue), 0, 0, 0, 0);
            api.QueueDelete(queue);
        }
        api.Unrequest(transport);
    }

    // In atomic context on any CPU. Only CPU 0 reaches the host. Another CPU leaves the
    // queue's bit with Linux and raises the interrupt on CPU 0, which passes the bits below.
    public int Notify(long transport, int device, int queue, int cpu)
    {
        if (cpu != 0) return Api.Defer(transport, queue);
        Host.Notify(device, queue);
        return 1;
    }

    /// <summary>
    /// Every device shares the interrupt. The notifications of other CPUs go to the host first,
    /// so that their answers can be in the rings when the device's status is read and cleared.
    /// </summary>
    public int Interrupt(long transport, int device, int irq, long pending)
    {
        var host = Host;
        int handled = 0;
        for (; pending != 0; pending &= pending - 1)
        {
            host.Notify(device, BitOperations.TrailingZeroCount(pending));
            handled = 1;
        }
        int status = host.Interrupt(device);
        if ((status & (UsedBuffers | ConfigChange)) == 0) return handled;
        var api = Api;
        if ((status & ConfigChange) != 0)
        {
            api.ConfigChanged(transport);
            handled = 1;
        }
        if ((status & UsedBuffers) != 0) handled |= api.Rings(transport, irq);
        return handled;
    }
}
