// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel drivers/misc/kwshm.c, Copyright (C) 2026 Pooya Parsa.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_shm=Rulidot.Kernel.Modules.Shm.ShmProvider")]

namespace Rulidot.Kernel.Modules.Shm;

public static class ShmProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_shm";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotShmDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// Host access to the pages of guest shmem files (a memfd, a file in /dev/shm). The kernel runs in
/// the direct map, so the pages already lie in memory the host sees. An export pins the folios of a
/// file, or of a page-aligned range of one, and tells the host where they are. The host asks by name
/// through queued requests. A guest program asks with an ioctl on /dev/kwshm.
/// </summary>
/// <remarks>
/// Linux keeps the files, the pinned folios, the id table and the lock. The driver's own state and
/// its export records are in kernel memory too, so a snapshot has them, and a restored driver goes
/// on with fresh bindings without running Init. Every CPU has an instance. All of them work on that
/// state under the Linux lock, and each tells the host of an export on the CPU that made it.
/// </remarks>
public sealed class RulidotShmDriver
{
    private const int PageSize = 4096;
    private const int MaxExports = 4096;
    // Host requests handled per run of the work item before it yields.
    private const int Batch = 16;

    // A host request as the host writes it: op, tag, id, flags (u32), size (u64), name[256].
    private const int RequestSize = 280, NameOffset = 24, NameMax = 255;
    private const uint OpOpen = 1, OpCreate = 2, OpRefresh = 3, OpCheck = 4, OpClose = 5;
    // Refresh: pin and announce again even if nothing changed.
    private const uint RefreshForce = 1;
    // What the host is told of an export: it may write, and a guest program made it.
    private const uint HostWritable = 1, HostGuest = 2;
    // KWSHM_EXPORT_RDONLY of include/uapi/linux/kwshm.h.
    private const uint ExportReadOnly = 1;
    // What Linux says of an open file: readable, writable, sealed against writes.
    private const int ModeRead = 1, ModeWrite = 2, ModeSealed = 4;
    private const int Eperm = 1, Enoent = 2, Enomem = 12, Eacces = 13, Enodev = 19, Einval = 22, Efbig = 27, Enospc = 28;

    /// <summary>The driver's counters and its request buffer. Zero until Init.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public ulong Pinned, Limit;
        public long Request;
        public uint Exports;
    }

    /// <summary>Pinned folios covering Size bytes of a file. Linux fills and reads the first three fields.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Pins
    {
        public long Folios;
        public ulong First;
        public uint Count, Reserved;
        public ulong Pages, Size;
    }

    /// <summary>One export. Next holds the new pins of a refresh until the host has their list.</summary>
    [StructLayout(LayoutKind.Explicit, Size = Bytes)]
    private struct Record
    {
        public const int Bytes = 128, HeldOffset = 48, NextOffset = 88;
        [FieldOffset(0)] public uint Id;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint Generation;
        [FieldOffset(16)] public long File;
        // The /dev/kwshm file that made it. Zero for the host's own.
        [FieldOffset(24)] public long Owner;
        [FieldOffset(32)] public long Start;
        // Bytes asked for. Zero follows the file's size.
        [FieldOffset(40)] public ulong Want;
        [FieldOffset(HeldOffset)] public Pins Held;
        [FieldOffset(NextOffset)] public Pins Next;
    }

    /// <summary>struct kwshm_export, the argument of KWSHM_IOC_EXPORT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExportArgument
    {
        public int Fd;
        public uint Flags;
        public ulong Offset, Length, Size;
        public uint Id, Pages;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public uint Op, Tag, Id, Flags;
        public ulong Size;
    }

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private ShmHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(ShmProvider.ImportModule, _exports!, null));
    private ShmHostServices Host => _host ?? throw new InvalidOperationException("Shm services require a live host binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int, int>(Init),
        [nameof(Interrupt)] = new Action(Interrupt),
        [nameof(Work)] = new Action(Work),
        [nameof(Export)] = new Func<long, long, int>(Export),
        [nameof(Release)] = new Func<long, int, int>(Release),
        [nameof(Closed)] = new Action<long>(Closed),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new ShmHostServices(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe byte* Pointer(long address, ulong length)
    {
        if (_memory == 0 || address <= 0 || (ulong)address > _size || _size - (ulong)address < length)
            throw new InvalidOperationException("Shm buffer outside kernel memory");
        return (byte*)_memory + address;
    }

    private unsafe Span<byte> Buffer(long address, int length) => new(Pointer(address, (ulong)length), length);

    private unsafe ref T At<T>(long address) where T : unmanaged => ref Unsafe.AsRef<T>(Pointer(address, (ulong)sizeof(T)));

    private unsafe ReadOnlySpan<ulong> Table(long address, ulong pages) =>
        pages == 0 ? [] : new(Pointer(address, checked(pages * sizeof(ulong))), checked((int)pages));

    public int Init(int pageSize)
    {
        // Without a host device nothing is registered or allocated.
        if (Host.Init(RequestSize) < 0) return -Enodev;
        if (pageSize != PageSize) return -Einval;
        var api = Api;
        long request = api.Alloc(RequestSize);
        if (request == 0) return -Enomem;
        ref var state = ref At<State>(api.State());
        // Held pages, including truncated ones still held: at most half of RAM.
        state = new State { Limit = (ulong)api.RamPages() / 2, Request = request };
        bool irq = false, registered = false;
        try
        {
            int error = api.Request();
            if (error != 0) return error;
            irq = true;
            error = api.Register();
            if (error != 0) return error;
            registered = true;
            api.Queue(); // The host may have queued requests before the IRQ handler existed.
            return 0;
        }
        finally
        {
            if (!registered)
            {
                if (irq) api.Unrequest();
                api.Free(request);
                state = default;
            }
        }
    }

    public void Interrupt() => Api.Queue();

    // The work item, on CPU 0. The host is asked and answered outside the lock.
    public void Work()
    {
        var api = Api;
        var host = Host;
        long address = At<State>(api.State()).Request;
        var bytes = Buffer(address, RequestSize);
        for (int n = 0; n < Batch; n++)
        {
            bytes.Clear();
            if (host.Request(bytes) == 0) return;
            bytes[NameOffset + NameMax] = 0;
            var request = At<Request>(address);
            int result;
            api.Lock();
            try
            {
                result = Handle(api, request, address + NameOffset);
            }
            finally
            {
                api.Unlock();
            }
            host.Reply((int)request.Tag, result);
        }
        api.Queue(); // More may be queued. Let other work run first.
    }

    private int Handle(Linux api, in Request request, long name)
    {
        switch (request.Op)
        {
            case OpOpen:
                return Open(api, name, create: false, 0, 0);
            case OpCreate:
                return Open(api, name, create: true, request.Flags, request.Size);
            case OpRefresh or OpCheck or OpClose:
                long record = api.IdFind((int)request.Id);
                if (record == 0) return -Enoent;
                if (request.Op == OpRefresh) return Refresh(api, record, (request.Flags & RefreshForce) != 0);
                if (request.Op == OpCheck) return Stale(api, record) ? 1 : 0;
                // The guest's export lives until the guest releases it.
                if (At<Record>(record).Owner != 0) return -Eperm;
                Drop(api, record);
                return 0;
            default:
                return -Einval;
        }
    }

    // A regular shmem file in /dev/shm, opened or created for the host. Returns the export's id.
    private int Open(Linux api, long name, bool create, uint mode, ulong size)
    {
        if (create && size > long.MaxValue) return -Efbig;
        var component = Buffer(name, NameMax + 1);
        component = component[..component.IndexOf((byte)0)];
        if (component.IsEmpty || component.SequenceEqual("."u8) || component.SequenceEqual(".."u8) || component.Contains((byte)'/'))
            return -Einval;
        long file = api.Open(name, create ? 1 : 0, (int)mode, (long)size);
        if (file < 0) return (int)file;
        uint flags = (api.Mode(file) & ModeWrite) != 0 ? HostWritable : 0;
        long record = Create(api, file, 0, 0, flags, owner: 0);
        if (record >= 0) return (int)At<Record>(record).Id;
        api.Put(file);
        return (int)record;
    }

    // Makes an export of the file and takes over the caller's reference to it. Returns the
    // record, or a negative errno with the reference still the caller's.
    private long Create(Linux api, long file, long start, ulong want, uint flags, long owner)
    {
        long size = api.Size(file);
        if (start < 0 || (start & (PageSize - 1)) != 0 || start > size || (want != 0 && want > (ulong)(size - start)))
            return -Einval;
        ref var state = ref At<State>(api.State());
        if (state.Exports >= MaxExports) return -Enospc;
        long record = api.Alloc(Record.Bytes);
        if (record == 0) return -Enomem;
        ref var export = ref At<Record>(record);
        export = new Record { File = file, Start = start, Want = want, Flags = flags, Owner = owner, Generation = 1 };
        long held = record + Record.HeldOffset;
        int error = Pin(api, ref state, file, start, Cover(api, export), held);
        if (error == 0)
        {
            int id = api.IdAlloc(record);
            error = id < 0 ? id : 0;
            if (error == 0)
            {
                export.Id = (uint)id;
                error = Announce(api, export, held);
                if (error == 0)
                {
                    state.Exports++;
                    return record;
                }
                api.IdRemove(id);
            }
            Unpin(api, ref state, held, dirty: false);
        }
        api.Free(record);
        return error;
    }

    private void Drop(Linux api, long record)
    {
        var export = At<Record>(record);
        ref var state = ref At<State>(api.State());
        Host.Detach((int)export.Id); // The host lets go first.
        api.IdRemove((int)export.Id);
        Unpin(api, ref state, record + Record.HeldOffset, (export.Flags & HostWritable) != 0);
        api.Put(export.File);
        api.Free(record);
        state.Exports--;
    }

    // 0: still current, nothing done. 1: a new page list was announced.
    private int Refresh(Linux api, long record, bool force)
    {
        if (!force && !Stale(api, record)) return 0;
        ref var export = ref At<Record>(record);
        ref var state = ref At<State>(api.State());
        long held = record + Record.HeldOffset, next = record + Record.NextOffset;
        int error = Pin(api, ref state, export.File, export.Start, Cover(api, export), next);
        if (error != 0) return error;
        export.Generation++;
        error = Announce(api, export, next);
        if (error != 0)
        {
            export.Generation--;
            Unpin(api, ref state, next, dirty: false);
            return error;
        }
        // The host has the new list. Only now let the old pages go.
        Unpin(api, ref state, held, (export.Flags & HostWritable) != 0);
        export.Held = export.Next;
        export.Next = default;
        return 1;
    }

    // Bytes the export should cover now.
    private static ulong Cover(Linux api, in Record export)
    {
        long size = api.Size(export.File);
        ulong available = size > export.Start ? (ulong)(size - export.Start) : 0;
        return export.Want != 0 ? Math.Min(export.Want, available) : available;
    }

    // Has the file moved away from the held pages: another size, or a held folio no longer in
    // the file at its place (a truncation or a hole punch takes it out of the page cache)?
    private bool Stale(Linux api, long record)
    {
        var export = At<Record>(record);
        return Cover(api, export) != export.Held.Size
            || api.Moved(record + Record.HeldOffset, export.File, export.Start) != 0;
    }

    private int Pin(Linux api, ref State state, long file, long start, ulong size, long pins)
    {
        ref var p = ref At<Pins>(pins);
        p = default;
        if (size == 0) return 0;
        ulong pages = (size + PageSize - 1) / PageSize;
        if (pages > uint.MaxValue || state.Pinned + pages > state.Limit) return -Enomem;
        // Linux allocates the holes, so every page is the file's. It fails if the file is now shorter.
        int error = api.Pin(file, start, (long)size, pins);
        if (error != 0)
        {
            p = default;
            return error;
        }
        p.Pages = pages;
        p.Size = size;
        state.Pinned += pages;
        return 0;
    }

    private void Unpin(Linux api, ref State state, long pins, bool dirty)
    {
        ref var p = ref At<Pins>(pins);
        if (p.Folios == 0) return;
        api.Unpin(pins, dirty ? 1 : 0); // The host may have written them.
        state.Pinned -= p.Pages;
        p = default;
    }

    // Tells the host where the export's pages are now. The host copies the list during the call.
    private int Announce(Linux api, in Record export, long pins)
    {
        var p = At<Pins>(pins);
        long table = 0;
        ulong pages = 0;
        if (p.Pages != 0)
        {
            table = api.Table((long)p.Pages);
            if (table == 0) return -Enomem;
            pages = (ulong)api.Pages(pins, table, (long)p.Pages);
        }
        try
        {
            Host.Attach((int)export.Id, (int)export.Flags, (int)export.Generation, (long)p.Size, Table(table, pages));
        }
        finally
        {
            if (table != 0) api.TableFree(table);
        }
        return 0;
    }

    // KWSHM_IOC_EXPORT. Linux copied the argument from the guest program and copies it back.
    public int Export(long client, long argument)
    {
        ref var a = ref At<ExportArgument>(argument);
        if ((a.Flags & ~ExportReadOnly) != 0 || a.Offset > long.MaxValue || a.Length > long.MaxValue) return -Einval;
        var api = Api;
        api.Lock();
        try
        {
            long file = api.File(a.Fd);
            if (file < 0) return (int)file;
            int mode = api.Mode(file);
            long record = -Eacces;
            if ((mode & ModeRead) != 0)
            {
                uint flags = HostGuest;
                if ((mode & ModeWrite) != 0 && (a.Flags & ExportReadOnly) == 0 && (mode & ModeSealed) == 0) flags |= HostWritable;
                record = Create(api, file, (long)a.Offset, a.Length, flags, client);
            }
            if (record < 0)
            {
                api.Put(file);
                return (int)record;
            }
            var export = At<Record>(record);
            (a.Size, a.Id, a.Pages) = (export.Held.Size, export.Id, (uint)export.Held.Pages);
            return 0;
        }
        finally
        {
            api.Unlock();
        }
    }

    // KWSHM_IOC_RELEASE: an export this /dev/kwshm file made.
    public int Release(long client, int id)
    {
        var api = Api;
        api.Lock();
        try
        {
            long record = id != 0 ? api.IdFind(id) : 0;
            if (record == 0 || At<Record>(record).Owner != client) return -Enoent;
            Drop(api, record);
            return 0;
        }
        finally
        {
            api.Unlock();
        }
    }

    // The /dev/kwshm file is gone, and its exports with it.
    public void Closed(long client)
    {
        var api = Api;
        api.Lock();
        try
        {
            for (int id = api.IdNext(1); id != 0; id = api.IdNext(id + 1))
            {
                long record = api.IdFind(id);
                if (At<Record>(record).Owner == client) Drop(api, record);
            }
        }
        finally
        {
            api.Unlock();
        }
    }
}
