using System.Runtime.InteropServices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>Counters of free page reporting (<see cref="VirtioBalloon"/>).</summary>
/// <param name="Reports">Chains the guest's driver sent on the reporting queue: one for each round of its page reporting.</param>
/// <param name="ReportedBytes">Bytes of free guest memory those named.</param>
/// <param name="DiscardedBytes">Bytes of the host's memory given back to the operating system for them (whole host pages only).</param>
public readonly record struct FreePageReportingStatistics(long Reports, long ReportedBytes, long DiscardedBytes);

/// <summary>
/// A virtio memory balloon (virtio spec 5.5) for its free page reporting alone: the guest's stock
/// <c>virtio_balloon</c> driver, with the kernel's page reporting (<c>CONFIG_PAGE_REPORTING</c>), names ranges of
/// memory that its page allocator holds free (blocks of 2^<c>page_reporting_order</c> pages), and the host gives the
/// physical memory behind them back to its operating system (<see cref="LinearMemory.Discard"/>). Without it, a page
/// that the guest touched once stays in the host process's working set for as long as the machine runs, though the
/// guest freed it long ago (a file deleted from a tmpfs, a program that ended), and the process grows to the size of
/// the guest's memory.
/// </summary>
/// <remarks>
/// <para>
/// Only VIRTIO_BALLOON_F_REPORTING is offered. The balloon never inflates (<c>num_pages</c> stays 0), so the inflate
/// and deflate queues get nothing but what a driver sends of its own, which is acknowledged. Neither
/// VIRTIO_BALLOON_F_PAGE_POISON nor a poison value is offered: a kernel that poisons or zeroes the pages it frees
/// (<c>init_on_free</c>, <c>page_poison</c>) needs the content of a free page kept, and its driver then turns
/// reporting off by itself; the repository's kernel does neither.
/// </para>
/// <para>
/// A report is a chain of device-writable buffers, each a range of free pages (a physical address, which is an offset
/// into the kernel's memory, and a length). The driver holds those pages off its free lists until the chain comes
/// back, so nothing touches them meanwhile; the chain is given back at once, inside the notification. What a reported
/// page reads afterwards is undefined until the guest writes it (zero on Linux): Linux assumes nothing of a free
/// page's content.
/// </para>
/// </remarks>
internal sealed partial class VirtioBalloon(Func<LinearMemory> memory) : IVirtioDevice
{
    /// <summary>VIRTIO_ID_BALLOON.</summary>
    public const int Id = 5;
    /// <summary>VIRTIO_BALLOON_F_REPORTING.</summary>
    public const ulong FeatureReporting = 1UL << 5;
    // The queues the driver makes with VIRTIO_BALLOON_F_REPORTING alone: inflate (0), deflate (1) and reporting (rulidot-virtio
    // numbers the ones it makes in order, without the stats and free page hint queues of features not negotiated)
    private const int ReportingQueue = 2;
    private const int ConfigSize = 16; // num_pages, actual, free_page_hint_cmd_id, poison_val

    private long _reports, _reportedBytes, _discardedBytes;
    private uint _actual;

    public int DeviceId => Id;

    public ulong Features => FeatureReporting;

    // The reporting queue must hold PAGE_REPORTING_CAPACITY (32) buffers, or the driver refuses it
    public IReadOnlyList<int> QueueSizes { get; } = [128, 128, 128];

    public FreePageReportingStatistics Statistics => new(Interlocked.Read(ref _reports), Interlocked.Read(ref _reportedBytes), Interlocked.Read(ref _discardedBytes));

    public void Attach(Action configChanged) { }

    public void ReadConfig(int offset, Span<byte> destination)
    {
        Span<byte> config = stackalloc byte[ConfigSize];
        config.Clear();
        // num_pages (0: the balloon is to stay empty) and the size the driver last said it has
        BitConverter.TryWriteBytes(config[4..], _actual);
        if ((uint)offset < ConfigSize) config[offset..][..Math.Min(destination.Length, ConfigSize - offset)].CopyTo(destination);
    }

    public void WriteConfig(int offset, ReadOnlySpan<byte> data)
    {
        // The driver writes "actual" only
        if (offset == 4 && data.Length >= 4) _actual = BitConverter.ToUInt32(data);
    }

    public void SetFeatures(ulong features) { }

    public void Reset() => _actual = 0;

    /// <summary>The size the driver said the balloon has (in a snapshot).</summary>
    public uint Actual
    {
        get => _actual;
        set => _actual = value;
    }

    public void Notify(Virtqueue queue)
    {
        while (queue.Pop() is { } chain)
        {
            if (queue.Index == ReportingQueue) Discard(chain);
            // (inflate and deflate: page numbers the balloon never asked for, acknowledged as they are)
            queue.Complete(chain, []);
        }
    }

    // Keep the runtime compatible with the prebuilt kernel. Its Discard
    // implements Linux and Windows only. Darwin can reclaim private pages
    // lazily, until the next write. Virtqueue.Pop has checked the range.
    [LibraryImport("libc")]
    private static partial int madvise(nint address, nuint length, int advice);

    private static unsafe long DiscardDarwin(LinearMemory memory, VirtqBuffer buffer)
    {
        const int madvFree = 5;
        ulong page = (ulong)Environment.SystemPageSize;
        ulong start = (buffer.Address + page - 1) & ~(page - 1);
        ulong end = (buffer.Address + buffer.Length) & ~(page - 1);
        if (end <= start) return 0;
        return madvise((nint)(memory.Pointer + start), (nuint)(end - start), madvFree) == 0 ? (long)(end - start) : 0;
    }

    private void Discard(VirtqChain chain)
    {
        var mem = memory();
        long reported = 0, discarded = 0;
        foreach (var b in chain.Writable)
        {
            reported += b.Length;
            discarded += OperatingSystem.IsMacOS() && mem.IsGuarded
                ? DiscardDarwin(mem, b) : (long)mem.Discard(b.Address, b.Length);
        }
        Interlocked.Increment(ref _reports);
        Interlocked.Add(ref _reportedBytes, reported);
        Interlocked.Add(ref _discardedBytes, discarded);
    }
}
