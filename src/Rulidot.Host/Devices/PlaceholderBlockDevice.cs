using System.Globalization;

namespace Rulidot.Devices;

/// <summary>
/// A disk that holds another's place in a machine that is booted to be saved once and resumed many times, each time
/// with a disk of the resuming machine's own where this one was: every sector reads as zero, and nothing can be
/// written. A machine's disks are attached when it boots and none can be added to it afterwards, so a machine that
/// is to be resumed with disks it does not have yet boots with placeholders of their shape.
/// </summary>
/// <remarks>
/// <para>
/// A snapshot records a placeholder by its shape (capacity, block size, whether it is read-only, and what it can do:
/// what the guest's driver asked once, at its start), and a restore takes any disk of that shape in its place
/// (<see cref="DiskSnapshots.Mismatch"/>), where it takes only the very disk for every other.
/// </para>
/// <para>
/// What makes that sound: the guest knows nothing of a placeholder's content but zeros, which it cannot have
/// changed, and a snapshot of a machine with a placeholder has the guest drop its file caches first
/// (<see cref="Rulidot.Host.SnapshotOptions.DropCaches"/>, whatever is asked), so the resumed kernel holds no page of
/// the disk and reads the other's content when it first asks for it. The guest must not have the placeholder in use
/// at the snapshot (a file system mounted from it, a loop device on it): what it keeps of a disk in use is not in a
/// file cache.
/// </para>
/// </remarks>
public sealed class PlaceholderBlockDevice : IBlockDevice, ISnapshotBlockDevice
{
    private const string IdentityPrefix = "placeholder ";

    /// <summary>A placeholder of this shape.</summary>
    /// <param name="capacity">The size in bytes, a multiple of <paramref name="blockSize"/>.</param>
    public PlaceholderBlockDevice(long capacity, bool readOnly = false, BlockDeviceFeatures features = BlockDeviceFeatures.None, int blockSize = 512)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 512);
        if (capacity % blockSize != 0) throw new ArgumentException($"the capacity must be a multiple of the block size ({blockSize})", nameof(capacity));
        Capacity = capacity;
        IsReadOnly = readOnly;
        Features = features;
        BlockSize = blockSize;
    }

    /// <summary>A placeholder of the shape of <paramref name="disk"/>, which can take its place when the machine is resumed.</summary>
    public static PlaceholderBlockDevice For(IBlockDevice disk) => new(disk.Capacity, disk.IsReadOnly, disk.Features, disk.BlockSize);

    public long Capacity { get; }

    public int BlockSize { get; }

    public bool IsReadOnly { get; }

    public BlockDeviceFeatures Features { get; }

    public ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        buffer.Span.Clear();
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("a placeholder disk is not written: it holds the place of the disk a resumed machine brings");

    public ValueTask DiscardAsync(long offset, long length, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("a placeholder disk is not written: it holds the place of the disk a resumed machine brings");

    public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("a placeholder disk is not written: it holds the place of the disk a resumed machine brings");

    public DiskSnapshotState GetSnapshotState() => new("placeholder", ShapeOf(this), 0);

    public DiskSnapshotState Seal() => GetSnapshotState();

    public void Dispose()
    {
    }

    /// <summary>Whether a snapshot's disk was a placeholder, in whose place a restore takes a disk of its shape.</summary>
    internal static bool IsPlaceholder(DiskSnapshotState saved) => saved.Identity.StartsWith(IdentityPrefix, StringComparison.Ordinal);

    /// <summary>A disk's shape as a snapshot records a placeholder's: what the guest's driver was told of the disk at its start.</summary>
    internal static string ShapeOf(IBlockDevice disk) => string.Create(CultureInfo.InvariantCulture,
        $"{IdentityPrefix}size={disk.Capacity} block={disk.BlockSize} {(disk.IsReadOnly ? "ro" : "rw")} features={(int)disk.Features}");
}
