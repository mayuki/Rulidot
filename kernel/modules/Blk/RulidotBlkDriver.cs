// SPDX-License-Identifier: GPL-2.0-only
// Block driver based on unkernel drivers/block/kwblk.c, Copyright (C) 2026 Pooya Parsa.
using System.Buffers.Binary;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_blk=Rulidot.Kernel.Modules.Blk.BlkProvider")]

namespace Rulidot.Kernel.Modules.Blk;

public static class BlkProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_blk";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotBlkDriver Open() => new();

    // The linker checks the same delegate signatures the driver uses at runtime.
    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's disks (wda, wdb, ...). One driver instance per kernel CPU. Linux keeps the disks,
/// the requests and the list of requests that wait for CPU 0, so a restored driver runs without Init.
/// </summary>
public sealed class RulidotBlkDriver
{
    /// <summary>What the host says of a disk: size in bytes (64 bits), flags and block size (32 bits each).</summary>
    public const int InfoSize = 16;
    private const int QueueDepth = 32, SectorSize = 512;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private BlkHost? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(BlkProvider.ImportModule, _exports!, null));
    private BlkHost Host => _host ?? throw new InvalidOperationException("Block services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int, int>(Init),
        [nameof(Queue)] = new Action<long, int>(Queue),
        [nameof(Interrupt)] = new Func<int>(Interrupt),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    // The host reads a request and its data in the kernel's memory. The driver passes addresses on.
    public void Attach(nint memory, ulong size) { }
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new BlkHost(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
    }

    /// <summary>An initcall on CPU 0: the disks of the host's list, in its order. A disk that Linux refuses is left out.</summary>
    public int Init(int limit)
    {
        var host = Host;
        var api = Api;
        int major = api.RegisterMajor();
        if (major < 0) return major;
        int error = api.Request();
        if (error != 0)
        {
            api.UnregisterMajor(major);
            return error;
        }
        Span<byte> info = stackalloc byte[InfoSize];
        for (int index = 0; index < limit; index++)
        {
            info.Clear();
            if (host.Info(index, info) < 0) break;
            long size = BinaryPrimitives.ReadInt64LittleEndian(info);
            if (size <= 0) continue;
            int flags = BinaryPrimitives.ReadInt32LittleEndian(info[8..]);
            int blockSize = BinaryPrimitives.ReadInt32LittleEndian(info[12..]);
            Add(api, major, index, size, flags, blockSize == 0 ? SectorSize : blockSize);
        }
        return 0;
    }

    private static void Add(Linux api, int major, int index, long size, int flags, int blockSize)
    {
        long disk = api.Alloc(index, QueueDepth);
        if (disk == 0) return;
        bool tags = false, allocated = false, added = false;
        try
        {
            if (api.AllocTags(disk) != 0) return;
            tags = true;
            if (api.AllocDisk(disk, blockSize, flags) != 0) return;
            allocated = true;
            added = api.AddDisk(disk, major, size, flags) == 0;
        }
        finally
        {
            if (!added)
            {
                if (allocated) api.PutDisk(disk);
                if (tags) api.FreeTags(disk);
                api.Release(disk);
            }
        }
    }

    // Linux has described and started the request. Only CPU 0 reaches the host, so another CPU
    // leaves its request in the list and raises the block interrupt there. CPU 0 submits its own
    // behind those. UP passes -1 and has no list.
    public void Queue(long request, int cpu)
    {
        if (cpu > 0)
        {
            var linux = Api;
            linux.Enqueue(request);
            linux.Kick();
            return;
        }
        var host = Host;
        var api = Api;
        if (cpu == 0) SubmitWaiting(api, host);
        Submit(api, host, request);
    }

    // The host raises the interrupt for completions, another CPU for its requests.
    public int Interrupt()
    {
        var host = Host;
        var api = Api;
        bool any = SubmitWaiting(api, host);
        while (true)
        {
            var (request, status) = host.Reap();
            if (request == 0) break;
            api.End(request, status);
            any = true;
        }
        return any ? 1 : 0;
    }

    private static void Submit(Linux api, BlkHost host, long request)
    {
        // A positive result completes later, with the block interrupt.
        int status = host.Submit(request);
        if (status <= 0) api.End(request, status);
    }

    private static bool SubmitWaiting(Linux api, BlkHost host)
    {
        if (api.Waiting() == 0) return false;
        // Interrupts stay off so that a nested handler cannot overtake a request taken here.
        long flags = api.IrqSave();
        try
        {
            long request;
            while ((request = api.Dequeue()) != 0) Submit(api, host, request);
        }
        finally
        {
            api.IrqRestore(flags);
        }
        return true;
    }
}
