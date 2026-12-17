using Rulidot.Devices;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// A disk whose file is still being made when the machine is: of the size it will have, and the file's disk
/// once that is there. Whatever the guest first asks of it waits for the file. A machine that is resumed from a
/// template knows nothing of its disks until the agent mounts them (the template's machine had placeholders of
/// their shapes), so the container's new disk is made beside the machine's resuming, not before it.
/// </summary>
/// <remarks>
/// The disk's shape is all a restore asks of it (<see cref="DiskSnapshots.Mismatch"/>: a placeholder's place is
/// taken by any disk of its shape). What a snapshot of the running machine asks (the disk's identity and its
/// generation) waits for the file as the guest's reads do.
/// </remarks>
internal sealed class DeferredDisk(long capacity, Task<FileBlockDevice> made) : IBlockDevice, ISnapshotBlockDevice
{
    /// <summary>The file's disk, once it is made; the failure of making it otherwise.</summary>
    public Task<FileBlockDevice> Made => made;

    public long Capacity { get; } = capacity / 512 * 512;

    public bool IsReadOnly => false;

    public BlockDeviceFeatures Features => BlockDeviceFeatures.Flush;

    private FileBlockDevice Disk => made.GetAwaiter().GetResult();

    public ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
        => made.IsCompletedSuccessfully ? made.Result.ReadAsync(offset, buffer, cancellationToken) : Wait(d => d.ReadAsync(offset, buffer, cancellationToken));

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => made.IsCompletedSuccessfully ? made.Result.WriteAsync(offset, buffer, cancellationToken) : Wait(d => d.WriteAsync(offset, buffer, cancellationToken));

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        => made.IsCompletedSuccessfully ? made.Result.FlushAsync(cancellationToken) : Wait(d => d.FlushAsync(cancellationToken));

    public ValueTask DiscardAsync(long offset, long length, CancellationToken cancellationToken = default)
        => made.IsCompletedSuccessfully ? ((IBlockDevice)made.Result).DiscardAsync(offset, length, cancellationToken) : Wait(d => ((IBlockDevice)d).DiscardAsync(offset, length, cancellationToken));

    public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken = default)
        => made.IsCompletedSuccessfully ? ((IBlockDevice)made.Result).WriteZeroesAsync(offset, length, cancellationToken) : Wait(d => ((IBlockDevice)d).WriteZeroesAsync(offset, length, cancellationToken));

    private async ValueTask Wait(Func<FileBlockDevice, ValueTask> then) => await then(await made.ConfigureAwait(false)).ConfigureAwait(false);

    public DiskSnapshotState GetSnapshotState() => Disk.GetSnapshotState();

    public DiskSnapshotState Seal() => Disk.Seal();

    public void Dispose()
    {
        // (a file that is still being made is closed when it is there)
        made.ContinueWith(static t => t.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
