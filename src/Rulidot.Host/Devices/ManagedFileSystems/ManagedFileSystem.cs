using System.IO.Pipelines;

namespace Rulidot.Devices;

/// <summary>
/// A file tree served to the guest by path (docs/managed-file-systems.md): mounted with <c>LinuxMachine.MountAsync</c>,
/// every lookup, listing, open and change a guest program makes below the mount reaches these methods.
/// </summary>
/// <remarks>
/// Every path is absolute and normalised: "/" is the root, there is no "." or ".." part, and each name is valid UTF-8
/// of 1 to 255 bytes without "/" or NUL (the server checks the guest's names before they get here). Methods may be
/// called concurrently (several guest threads, several mounts); a method that completes synchronously is answered on
/// the connection's reader without a thread hop, and one that blocks a thread holds back that mount's later requests.
/// The token is cancelled when the guest's caller is killed (a fatal signal) or the mount goes away. Throw
/// <see cref="FileSystemException"/> for an errno; a change this class does not override answers EROFS.
/// </remarks>
public abstract class ManagedFileSystem
{
    /// <summary>stat(2) of a path, and every lookup of a name (ENOENT when there is none).</summary>
    public abstract ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetInfoAsync"/> of a lookup of a name, with null where it would fail with ENOENT. Programs probe for
    /// files that are not there a lot, and an exception for each would cost far more than the answer; the file
    /// systems of this assembly answer without one, another's <see cref="GetInfoAsync"/> is called.
    /// </summary>
    internal virtual ValueTask<ManagedFileInfo?> FindInfoAsync(string path, CancellationToken cancellationToken)
    {
        var info = GetInfoAsync(path, cancellationToken);
        return info.IsCompletedSuccessfully ? new(info.Result) : AwaitAsync(info);

        static async ValueTask<ManagedFileInfo?> AwaitAsync(ValueTask<ManagedFileInfo> info) => await info.ConfigureAwait(false);
    }

    /// <summary>The entries of a directory, without "." and "..". Called again each time the guest lists it from the start.</summary>
    public abstract ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ReadDirectoryAsync"/> gives a list of its own each time, which nothing changes afterwards: the server
    /// keeps it for the guest's listing as it is. Another's list is copied (the file systems of this assembly say so).
    /// </summary>
    internal virtual bool FreshListings => false;

    /// <summary>
    /// Opens a regular file; throw EACCES for an access it does not allow. Each open(2) gets a file of its own. A
    /// guest's O_TRUNC comes after the open, as <see cref="ManagedFile.SetLengthAsync"/>(0).
    /// </summary>
    public abstract ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken);

    /// <summary>Creates a regular file (EEXIST if the name exists) and returns it open as <paramref name="context"/> asks. EROFS unless overridden.</summary>
    public virtual ValueTask<ManagedFile> CreateAsync(string path, UnixFileMode mode, ManagedFileOpenContext context, CancellationToken cancellationToken)
        => ValueTask.FromException<ManagedFile>(ReadOnly());

    /// <summary>mkdir(2) (EEXIST if the name exists). EROFS unless overridden.</summary>
    public virtual ValueTask CreateDirectoryAsync(string path, UnixFileMode mode, CancellationToken cancellationToken)
        => ValueTask.FromException(ReadOnly());

    /// <summary>symlink(2) (EEXIST if the name exists). EOPNOTSUPP unless overridden.</summary>
    public virtual ValueTask CreateSymbolicLinkAsync(string path, string target, CancellationToken cancellationToken)
        => ValueTask.FromException(new FileSystemException(LinuxErrno.EOPNOTSUPP));

    /// <summary>readlink(2) of a path whose type is <see cref="ManagedFileType.SymbolicLink"/>. EINVAL unless overridden.</summary>
    public virtual ValueTask<string> ReadSymbolicLinkAsync(string path, CancellationToken cancellationToken)
        => ValueTask.FromException<string>(new FileSystemException(LinuxErrno.EINVAL));

    /// <summary>rmdir(2) when <paramref name="directory"/> (ENOTEMPTY unless it is empty), else unlink(2). EROFS unless overridden.</summary>
    public virtual ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
        => ValueTask.FromException(ReadOnly());

    /// <summary>
    /// rename(2): replaces <paramref name="to"/> if it exists (an empty directory by a directory, a non-directory by a
    /// non-directory). EROFS unless overridden.
    /// </summary>
    public virtual ValueTask RenameAsync(string from, string to, CancellationToken cancellationToken)
        => ValueTask.FromException(ReadOnly());

    /// <summary>chmod(2), chown(2), utimensat(2) and truncate(2) by path. EROFS unless overridden.</summary>
    public virtual ValueTask SetInfoAsync(string path, ManagedFileChanges changes, CancellationToken cancellationToken)
        => ValueTask.FromException(ReadOnly());

    /// <summary>statfs(2); zeros unless overridden.</summary>
    public virtual ValueTask<ManagedFileSystemStats> GetStatsAsync(CancellationToken cancellationToken)
        => new(new ManagedFileSystemStats(0, 0, 0));

    private static FileSystemException ReadOnly() => new(LinuxErrno.EROFS);
}

/// <summary>
/// An open regular file: what one open(2) made, until the guest closes it. Its methods may be called concurrently
/// (reads as they come; writes, <see cref="SetLengthAsync"/> and <see cref="FlushAsync"/> one at a time, in the order the
/// guest made them), never after <see cref="DisposeAsync"/> has started; <see cref="DisposeAsync"/> is called once,
/// after every other call has returned. It keeps working after its path is renamed or deleted.
/// </summary>
public abstract class ManagedFile : IAsyncDisposable
{
    /// <summary>
    /// read(2) at <paramref name="offset"/> (the guest's file position; a stream may ignore it). Return the bytes put in
    /// <paramref name="buffer"/>; 0 is the end of the file. EINVAL unless overridden.
    /// </summary>
    /// <remarks><paramref name="buffer"/> is valid until the call returns.</remarks>
    public virtual ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        => ValueTask.FromException<int>(new FileSystemException(LinuxErrno.EINVAL));

    /// <summary>write(2) at <paramref name="offset"/>. Return the bytes taken (fewer is a short write). EINVAL unless overridden.</summary>
    /// <remarks><paramref name="data"/> is valid until the call returns.</remarks>
    public virtual ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => ValueTask.FromException<int>(new FileSystemException(LinuxErrno.EINVAL));

    /// <summary>fstat(2); null (the default) asks the file system's <see cref="ManagedFileSystem.GetInfoAsync"/> of the path it was opened at.</summary>
    public virtual ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken) => new((ManagedFileInfo?)null);

    /// <summary>
    /// ftruncate(2), and the O_TRUNC of an open (a shell's <c>&gt;</c>). Ignored unless overridden, as the files of
    /// /proc and /sys ignore it.
    /// </summary>
    public virtual ValueTask SetLengthAsync(long length, CancellationToken cancellationToken) => default;

    /// <summary>fsync(2).</summary>
    public virtual ValueTask FlushAsync(CancellationToken cancellationToken) => default;

    /// <summary>The guest closed the file, or the mount went away; after every other call has returned.</summary>
    public virtual ValueTask DisposeAsync() => default;

    /// <summary>
    /// A read-only file of <paramref name="data"/>: a read at an offset gets those bytes, and 0 past their end (writes
    /// fail with EINVAL). Its stat is the path's (<see cref="GetInfoAsync"/> gives null).
    /// </summary>
    /// <param name="data">The file's bytes, kept (not copied) for the life of the file.</param>
    public static ManagedFile FromBytes(ReadOnlyMemory<byte> data) => new BytesFile(data);

    /// <summary>
    /// A file that is an exchange or a stream rather than a store of bytes, over a byte pipe in both directions:
    /// <paramref name="serve"/> runs from the open on, with a pipe whose <see cref="IDuplexPipe.Input"/> is what the guest
    /// writes through the file and whose <see cref="IDuplexPipe.Output"/> is what it reads, whatever the offsets. A read
    /// waits for output and returns what has been flushed (up to the guest's count); its end of file (a read of 0) is
    /// <paramref name="serve"/> returning or completing the output. A write is taken whole, and the next one waits while
    /// the input is past its pause threshold. When the guest closes the file, the input is completed (its end, after
    /// what was written) and the token is cancelled; a write after <paramref name="serve"/> returned fails with EPIPE,
    /// and an exception from it is the guest's next read's error (a <see cref="FileSystemException"/>'s errno, else EIO).
    /// </summary>
    /// <remarks>
    /// The file system's stat of the path should give no <see cref="ManagedFileInfo.Version"/> and a
    /// <see cref="ManagedFileInfo.Size"/> of 0 (the defaults): the guest then reads and writes it without its page
    /// cache, and a read returns what the output had (below a size, the guest would read on and wait for more). Read
    /// the input without the token to get all of it after the guest closed the file.
    /// </remarks>
    /// <param name="options">The pipes' options (their pause thresholds); <see cref="PipeOptions.Default"/> when null.</param>
    public static ManagedFile FromPipe(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(serve);
        return new PipeManagedFile(serve, options ?? PipeOptions.Default);
    }

    private sealed class BytesFile(ReadOnlyMemory<byte> data) : ManagedFile
    {
        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (offset >= data.Length) return new(0);
            int n = Math.Min(data.Length - (int)offset, buffer.Length);
            data.Span.Slice((int)offset, n).CopyTo(buffer.Span);
            return new(n);
        }
    }
}

/// <summary>What a name in a <see cref="ManagedFileSystem"/> is.</summary>
public enum ManagedFileType
{
    File,
    Directory,
    SymbolicLink,
}

/// <summary>What stat(2) shows of a name; members left out take their defaults.</summary>
/// <param name="Type">A regular file, a directory or a symbolic link.</param>
public sealed record ManagedFileInfo(ManagedFileType Type)
{
    /// <summary>Permission bits (with set-user-ID, set-group-ID and sticky); null: 0644 for a file, 0755 for a directory, 0777 for a link.</summary>
    public UnixFileMode? Mode { get; init; }

    /// <summary>
    /// The size stat(2) shows (of a link: its target's length). A file without a <see cref="Version"/> is read past it,
    /// but the guest reads a short read that ends below this size again: a file whose reads stop short to wait for data
    /// (a stream, an exchange) leaves it 0, as the files of <see cref="ManagedFileTree.AddFile(string, Func{ManagedFileOpenContext, ManagedFile}, UnixFileMode?)"/> do.
    /// </summary>
    public long Size { get; init; }

    /// <summary>The owner the guest's permission checks use (1000, the distro images' user, by default).</summary>
    public uint UserId { get; init; } = 1000;

    public uint GroupId { get; init; } = 1000;

    /// <summary>null: when the mount was made.</summary>
    public DateTimeOffset? LastAccessTime { get; init; }

    /// <summary>null: when the mount was made.</summary>
    public DateTimeOffset? LastWriteTime { get; init; }

    /// <summary>null: <see cref="LastWriteTime"/>.</summary>
    public DateTimeOffset? ChangeTime { get; init; }

    /// <summary>The inode number; null: one made from the path.</summary>
    public ulong? InodeNumber { get; init; }

    /// <summary>
    /// A counter that changes whenever the data does: the guest then reads the file through its page cache, up to
    /// <see cref="Size"/>, and keeps the data while the version stays. null or 0 (the default): the guest never caches
    /// the file, and each read(2) and write(2) reaches <see cref="ManagedFile"/>, whatever the size says.
    /// </summary>
    public uint? Version { get; init; }
}

/// <summary>An entry of a directory listing.</summary>
/// <param name="Name">The name (no "/" or NUL, 1 to 255 bytes of UTF-8; an entry with another is left out of the listing).</param>
/// <param name="Type">A regular file, a directory or a symbolic link.</param>
public readonly record struct ManagedDirectoryEntry(string Name, ManagedFileType Type)
{
    /// <summary>The inode number; null: one made from the path.</summary>
    public ulong? InodeNumber { get; init; }
}

/// <summary>How a file is opened.</summary>
/// <param name="Access">O_ACCMODE of the open.</param>
/// <param name="Append">O_APPEND: the guest writes at the end it knows (the size the file gave).</param>
/// <param name="UserId">The guest user the open is made for (its fsuid).</param>
public readonly record struct ManagedFileOpenContext(FileAccess Access, bool Append, uint UserId);

/// <summary>What a setattr changes; null members stay as they are.</summary>
public sealed record ManagedFileChanges
{
    public UnixFileMode? Mode { get; init; }

    public uint? UserId { get; init; }

    public uint? GroupId { get; init; }

    /// <summary>truncate(2) by path (an open file's comes to <see cref="ManagedFile.SetLengthAsync"/>).</summary>
    public long? Size { get; init; }

    public DateTimeOffset? LastAccessTime { get; init; }

    public DateTimeOffset? LastWriteTime { get; init; }
}

/// <summary>statfs(2) of a managed file system, in blocks of <paramref name="BlockSize"/> bytes.</summary>
public readonly record struct ManagedFileSystemStats(ulong Blocks, ulong FreeBlocks, ulong AvailableBlocks, uint BlockSize = 4096);

/// <summary>
/// An errno for the guest, thrown by a <see cref="ManagedFileSystem"/> or <see cref="ManagedFile"/>: it is what the
/// guest's call fails with. Its value is 1 to <see cref="MaxError"/>; another fails the call with EIO, and is logged.
/// </summary>
public sealed class FileSystemException(LinuxErrno error, string? message = null) : IOException(message ?? error.ToString())
{
    /// <summary>The largest errno a guest program can get (larger ones are the kernel's own, as ERESTARTSYS).</summary>
    public const LinuxErrno MaxError = (LinuxErrno)511;

    public LinuxErrno Error { get; } = error;
}
