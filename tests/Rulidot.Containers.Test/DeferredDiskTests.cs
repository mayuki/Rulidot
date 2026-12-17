using Rulidot.Containers.Sandboxes;
using Rulidot.Devices;

namespace Rulidot.Containers.Test;

/// <summary>
/// A disk whose file is made beside the machine (<see cref="DeferredDisk"/>): it has its shape at once, what is
/// asked of it waits for the file and is then the file's own, and a file that could not be made is the failure of
/// what was asked.
/// </summary>
public class DeferredDiskTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhatIsAskedOfTheDiskWaitsForItsFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-deferred-{Guid.NewGuid():N}.img");
        try
        {
            var made = new TaskCompletionSource<FileBlockDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var disk = new DeferredDisk((1 << 20) + 100, made.Task);
            // Its shape is the file's, before there is a file: what a restore takes it by
            Assert.Equal(1 << 20, disk.Capacity);
            Assert.False(disk.IsReadOnly);
            Assert.Equal(BlockDeviceFeatures.Flush, disk.Features);

            byte[] read = new byte[512];
            var reading = disk.ReadAsync(4096, read, Token).AsTask();
            var writing = disk.WriteAsync(8192, new byte[] { 7, 7, 7, 7 }.Concat(new byte[508]).ToArray(), Token).AsTask();
            await Task.Delay(50, Token);
            Assert.False(reading.IsCompleted);
            Assert.False(writing.IsCompleted);

            byte[] content = new byte[(1 << 20) + 100];
            content[4096] = 42;
            File.WriteAllBytes(path, content);
            var file = new FileBlockDevice(path);
            Assert.Equal(PlaceholderBlockDevice.For(file).GetSnapshotState().Identity, PlaceholderBlockDevice.For(disk).GetSnapshotState().Identity);
            made.SetResult(file);
            await reading;
            await writing;
            Assert.Equal(42, read[0]);
            // Once the file is there the disk is the file's
            await disk.ReadAsync(8192, read, Token);
            Assert.Equal(7, read[0]);
            await disk.FlushAsync(Token);
            Assert.Equal(file.GetSnapshotState().Identity, disk.GetSnapshotState().Identity);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".kwsnap");
        }
    }

    [Fact]
    public async Task AFileThatCouldNotBeMadeFailsWhatWasAsked()
    {
        var made = new TaskCompletionSource<FileBlockDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disk = new DeferredDisk(1 << 20, made.Task);
        var reading = disk.ReadAsync(0, new byte[512], Token).AsTask();
        made.SetException(new IOException("no room"));
        await Assert.ThrowsAsync<IOException>(() => reading);
        await Assert.ThrowsAsync<IOException>(() => disk.WriteAsync(0, new byte[512], Token).AsTask());
        Assert.Throws<IOException>(() => disk.GetSnapshotState());
        disk.Dispose(); // (nothing to close)
    }
}
