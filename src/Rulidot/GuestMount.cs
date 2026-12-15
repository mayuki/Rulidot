using Rulidot.Devices;

namespace Rulidot;

/// <summary>A file system mounted in the guest could not be mounted or unmounted.</summary>
public sealed class GuestMountException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A file system mounted in the guest: a host directory (<see cref="LinuxMachine.MountAsync(string, string, bool, CancellationToken)"/>)
/// or a <see cref="ManagedFileSystem"/> (<see cref="LinuxMachine.MountAsync(ManagedFileSystem, string, bool, CancellationToken)"/>).
/// The guest's kernel reads and writes it through 9P2000.L over vsock. The guest reuses names and attributes it looked
/// up for up to a second, so changes made on the host show within a second; each guest write reaches the host before it
/// returns.
/// </summary>
public sealed class GuestMount : IAsyncDisposable
{
    private readonly LinuxMachine _machine;
    private readonly P9Server _server;
    private readonly P9Export _export;
    private int _unmounted;

    internal GuestMount(LinuxMachine machine, P9Server server, P9Export export, string guestPath)
    {
        _machine = machine;
        _server = server;
        _export = export;
        if (export.FileSystem is HostDirectoryFileSystem directory) HostPath = directory.Root;
        else FileSystem = export.FileSystem;
        GuestPath = guestPath;
    }

    /// <summary>The host directory; null for a <see cref="ManagedFileSystem"/>.</summary>
    public string? HostPath { get; }

    /// <summary>The managed file system; null for a host directory.</summary>
    public ManagedFileSystem? FileSystem { get; }

    public string GuestPath { get; }

    public bool ReadOnly => _export.ReadOnly;

    /// <summary>9p requests served, failed, and bytes read and written by the guest.</summary>
    public (long Requests, long Errors, long BytesRead, long BytesWritten) Statistics
        => (Interlocked.Read(ref _export.Requests), Interlocked.Read(ref _export.Errors), Interlocked.Read(ref _export.BytesRead), Interlocked.Read(ref _export.BytesWritten));

    /// <summary>
    /// Unmounts it in the guest (it fails while a guest process uses it) and stops serving it: requests still running
    /// are cancelled and open files disposed. A <see cref="ManagedFileSystem"/> itself is not disposed.
    /// </summary>
    public async Task UnmountAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _unmounted) != 0) return;
        if (_machine.State == LinuxMachineState.Running)
        {
            var r = await _machine.ExecuteAsync("umount", [GuestPath], new GuestProcessOptions { User = "root", Timeout = TimeSpan.FromSeconds(30) }, cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new GuestMountException($"umount {GuestPath}: {(r.StandardError + r.StandardOutput).Trim()}");
        }
        Interlocked.Exchange(ref _unmounted, 1);
        _server.Remove(_export);
        _machine.Unmounted(this);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await UnmountAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GuestMountException or GuestProcessException or InvalidOperationException)
        {
            _server.Remove(_export);
            _machine.Unmounted(this);
        }
    }
}
