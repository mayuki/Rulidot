using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Devices;

internal static class Errno
{
    /// <summary>The Linux errno the guest gets for an exception of a file system (the table of docs/managed-file-systems.md).</summary>
    public static LinuxErrno Of(Exception ex) => Of(ex, out _);

    /// <summary>
    /// The Linux errno the guest gets for an exception of a file system; <paramref name="unexpected"/>: an EIO that no
    /// handler asked for (a bug or a host failure), which the server logs.
    /// </summary>
    public static LinuxErrno Of(Exception ex, out bool unexpected)
    {
        LinuxErrno errno = ex switch
        {
            FileSystemException f => f.Error is > 0 and <= FileSystemException.MaxError ? f.Error : LinuxErrno.EIO,
            FileNotFoundException or DirectoryNotFoundException => LinuxErrno.ENOENT,
            UnauthorizedAccessException => LinuxErrno.EACCES,
            PathTooLongException => LinuxErrno.ENAMETOOLONG,
            NotSupportedException => LinuxErrno.EOPNOTSUPP,
            TimeoutException => LinuxErrno.ETIMEDOUT,
            IOException io when OperatingSystem.IsWindows() => (io.HResult & 0xFFFF) switch
            {
                2 or 3 => LinuxErrno.ENOENT,
                5 => LinuxErrno.EACCES,
                32 or 33 => LinuxErrno.EBUSY,
                80 or 183 => LinuxErrno.EEXIST,
                112 => LinuxErrno.ENOSPC,
                145 => LinuxErrno.ENOTEMPTY,
                267 => LinuxErrno.ENOTDIR,
                _ => LinuxErrno.EIO,
            },
            // On Linux, .NET reports the raw errno of the host call, which is the guest's too
            IOException io when OperatingSystem.IsLinux() && io.HResult is > 0 and < 134 => (LinuxErrno)io.HResult,
            _ => LinuxErrno.EIO,
        };
        unexpected = errno == LinuxErrno.EIO && ex is not FileSystemException { Error: LinuxErrno.EIO };
        return errno;
    }
}

/// <summary>
/// A host directory as a file system for the guest (upstream node/nodefs.ts), served by <c>LinuxMachine.MountAsync</c>
/// of a directory. Symlinks are listed and read as symlinks and never followed: every directory on a path must be a real
/// directory (no symlink or other reparse point) and opens refuse a final symlink, so the guest cannot reach outside
/// the directory through a link it made. Every file shows uid and gid 1000 (the distro images' user) and chown is
/// ignored, since host and guest ids mean different users. On Windows, files and directories get the execute bits
/// where they have read (Windows keeps only a read-only attribute). Every call completes synchronously, on the
/// connection's reader. Each file has a version from its modification time and size, so the guest caches it.
/// </summary>
internal sealed class HostDirectoryFileSystem : ManagedFileSystem
{
    private readonly string _root;

    public HostDirectoryFileSystem(string directory)
    {
        _root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Length == 0) _root = Path.DirectorySeparatorChar.ToString();
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException($"{directory} is not a directory");
    }

    public string Root => _root;

    /// <summary>A version for a file's data: changes with its modification time and size, never 0 (0 is "not cached").</summary>
    internal static uint VersionOf(DateTime modifyTime, long size)
    {
        uint version = (uint)(modifyTime.Ticks / 10) ^ (uint)size * 0x9E3779B1;
        return version == 0 ? 1 : version;
    }

    /// <summary>The host path of a guest path; every directory on the way must be a real directory.</summary>
    private string Real(string path, bool checkParents = true)
    {
        if (!path.StartsWith('/') || path.Contains('\0') || path.Split('/').Any(c => c is "." or ".."))
            throw new FileSystemException(LinuxErrno.EINVAL, $"bad path {path}");
        // On Windows a guest's name may hold what the host reads as a separator, a drive or a stream
        if (OperatingSystem.IsWindows() && (path.Contains('\\') || path.Contains(':')))
            throw new FileSystemException(LinuxErrno.EINVAL, $"bad path {path}");
        if (path == "/") return _root;
        string real = _root + path.Replace('/', Path.DirectorySeparatorChar);
        if (checkParents)
        {
            for (int at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1))
            {
                var dir = new DirectoryInfo(_root + path[..at].Replace('/', Path.DirectorySeparatorChar));
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new FileSystemException(LinuxErrno.ESTALE, $"{path}: a directory on its path is not one");
            }
        }
        return real;
    }

    /// <summary>The entry itself (never its symlink target), or null when there is none.</summary>
    private static FileSystemInfo? Entry(string real)
    {
        var file = new FileInfo(real);
        if (file.Exists) return file;
        var dir = new DirectoryInfo(real);
        if (dir.Exists) return dir;
        // A dangling symlink exists although neither sees it
        return file.LinkTarget is not null ? file : null;
    }

    private static FileSystemException NotFound(string path) => new(LinuxErrno.ENOENT, path);

    private static ManagedFileType TypeOf(FileSystemInfo e)
        => e.LinkTarget is not null ? ManagedFileType.SymbolicLink : e is DirectoryInfo ? ManagedFileType.Directory : ManagedFileType.File;

    private static UnixFileMode ModeOf(FileSystemInfo e, ManagedFileType type)
    {
        const UnixFileMode all = (UnixFileMode)0x1FF, readOnly = (UnixFileMode)0x16D; // 0777, 0555
        if (type == ManagedFileType.SymbolicLink) return all;
        if (OperatingSystem.IsWindows()) return e.Attributes.HasFlag(FileAttributes.ReadOnly) ? readOnly : all;
        return e.UnixFileMode & (UnixFileMode)0xFFF;
    }

    private static ManagedFileInfo InfoOf(FileSystemInfo e)
    {
        var type = TypeOf(e);
        long size = type switch
        {
            ManagedFileType.File => ((FileInfo)e).Length,
            ManagedFileType.SymbolicLink => Encoding.UTF8.GetByteCount(e.LinkTarget!),
            _ => 4096,
        };
        var modified = e.LastWriteTimeUtc;
        return new ManagedFileInfo(type)
        {
            Mode = ModeOf(e, type),
            Size = size,
            LastAccessTime = new DateTimeOffset(e.LastAccessTimeUtc, TimeSpan.Zero),
            LastWriteTime = new DateTimeOffset(modified, TimeSpan.Zero),
            Version = type == ManagedFileType.File ? VersionOf(modified, size) : null,
        };
    }

    public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
        => new(InfoOf(Entry(Real(path)) ?? throw NotFound(path)));

    public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var dir = new DirectoryInfo(Real(path));
        if (!dir.Exists) throw new FileSystemException(new FileInfo(dir.FullName).Exists ? LinuxErrno.ENOTDIR : LinuxErrno.ENOENT, path);
        var list = new List<ManagedDirectoryEntry>();
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            // Names the guest could not use (Windows reserved characters are fine to list, but not '/')
            if (e.Name.Contains('/')) continue;
            list.Add(new ManagedDirectoryEntry(e.Name, TypeOf(e)));
        }
        return new(list);
    }

    public override ValueTask<string> ReadSymbolicLinkAsync(string path, CancellationToken cancellationToken)
    {
        var e = Entry(Real(path)) ?? throw NotFound(path);
        return new(e.LinkTarget ?? throw new FileSystemException(LinuxErrno.EINVAL, $"{path} is not a symlink"));
    }

    public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw NotFound(path);
        var type = TypeOf(e);
        if (type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
        if (type == ManagedFileType.SymbolicLink) throw new FileSystemException(LinuxErrno.ELOOP, $"{path} is a symlink");
        var stream = new FileStream(real, FileMode.Open, context.Access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        return new(new HostFile(stream, context.Access != FileAccess.Read));
    }

    /// <summary>Creates the file open for reading and writing, whatever the guest asked (the guest checks its own access).</summary>
    public override ValueTask<ManagedFile> CreateAsync(string path, UnixFileMode mode, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = mode & (UnixFileMode)0xFFF;
        return new(new HostFile(new FileStream(real, options), writable: true));
    }

    public override ValueTask CreateDirectoryAsync(string path, UnixFileMode mode, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(real);
        else Directory.CreateDirectory(real, mode & (UnixFileMode)0xFFF);
        return default;
    }

    public override ValueTask CreateSymbolicLinkAsync(string path, string target, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        try
        {
            File.CreateSymbolicLink(real, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            throw new FileSystemException(LinuxErrno.EPERM, "creating symlinks needs the privilege on Windows");
        }
        return default;
    }

    public override ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw NotFound(path);
        var type = TypeOf(e);
        if (directory && type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
        if (!directory && type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
        if (type == ManagedFileType.Directory)
        {
            if (Directory.EnumerateFileSystemEntries(real).Any()) throw new FileSystemException(LinuxErrno.ENOTEMPTY, path);
            Directory.Delete(real);
        }
        else e.Delete();
        return default;
    }

    public override ValueTask RenameAsync(string from, string to, CancellationToken cancellationToken)
    {
        string src = Real(from), dst = Real(to);
        var source = Entry(src) ?? throw NotFound(from);
        var target = Entry(dst);
        bool sourceIsDir = TypeOf(source) == ManagedFileType.Directory;
        if (target is not null)
        {
            bool targetIsDir = TypeOf(target) == ManagedFileType.Directory;
            if (sourceIsDir && !targetIsDir) throw new FileSystemException(LinuxErrno.ENOTDIR, to);
            if (!sourceIsDir && targetIsDir) throw new FileSystemException(LinuxErrno.EISDIR, to);
            if (targetIsDir)
            {
                if (Directory.EnumerateFileSystemEntries(dst).Any()) throw new FileSystemException(LinuxErrno.ENOTEMPTY, to);
                Directory.Delete(dst);
            }
        }
        if (sourceIsDir) Directory.Move(src, dst);
        else File.Move(src, dst, overwrite: true);
        return default;
    }

    /// <summary>chmod, truncate and utimes by path; the owner is ignored (host and guest ids mean different users).</summary>
    public override ValueTask SetInfoAsync(string path, ManagedFileChanges changes, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw NotFound(path);
        var type = TypeOf(e);
        if (type == ManagedFileType.SymbolicLink)
        {
            // Only times could change on a link itself, and .NET cannot set them without following it: ignore
            if (changes.Size is not null) throw new FileSystemException(LinuxErrno.EINVAL);
            return default;
        }
        if (changes.Size is { } length)
        {
            if (type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
            using var handle = File.OpenHandle(real, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.SetLength(handle, length);
        }
        if (changes.Mode is { } m)
        {
            if (OperatingSystem.IsWindows())
            {
                // Only the owner's write bit has a Windows counterpart: the read-only attribute
                var attributes = e.Attributes;
                e.Attributes = m.HasFlag(UnixFileMode.UserWrite) ? attributes & ~FileAttributes.ReadOnly : attributes | FileAttributes.ReadOnly;
            }
            else File.SetUnixFileMode(real, m & (UnixFileMode)0xFFF);
        }
        if (changes.LastAccessTime is { } at) e.LastAccessTimeUtc = at.UtcDateTime;
        if (changes.LastWriteTime is { } mt) e.LastWriteTimeUtc = mt.UtcDateTime;
        return default;
    }

    public override ValueTask<ManagedFileSystemStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var drive = new DriveInfo(_root);
            const uint bs = 4096;
            return new(new ManagedFileSystemStats((ulong)drive.TotalSize / bs, (ulong)drive.TotalFreeSpace / bs, (ulong)drive.AvailableFreeSpace / bs, bs));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new(new ManagedFileSystemStats(0, 0, 0));
        }
    }

    /// <summary>An open host file: positional reads and writes on one handle (it survives renames and unlink).</summary>
    private sealed class HostFile(FileStream stream, bool writable) : ManagedFile
    {
        private readonly SafeFileHandle handle = stream.SafeFileHandle;

        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var span = buffer.Span;
            int n = 0;
            while (n < span.Length)
            {
                int r = RandomAccess.Read(handle, span[n..], offset + n);
                if (r == 0) break;
                n += r;
            }
            return new(n);
        }

        public override ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            RandomAccess.Write(handle, data.Span, offset);
            return new(data.Length);
        }

        public override ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken)
        {
            long length = RandomAccess.GetLength(handle);
            var now = DateTime.UtcNow;
            DateTime atime = now, mtime = now;
            var mode = (UnixFileMode)0x1A4; // 0644
            try
            {
                atime = File.GetLastAccessTimeUtc(handle);
                mtime = File.GetLastWriteTimeUtc(handle);
                if (!OperatingSystem.IsWindows()) mode = File.GetUnixFileMode(handle) & (UnixFileMode)0xFFF;
                else mode = (UnixFileMode)(File.GetAttributes(handle).HasFlag(FileAttributes.ReadOnly) ? 0x16D : 0x1FF);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return new(new ManagedFileInfo(ManagedFileType.File)
            {
                Mode = mode,
                Size = length,
                LastAccessTime = new DateTimeOffset(atime, TimeSpan.Zero),
                LastWriteTime = new DateTimeOffset(mtime, TimeSpan.Zero),
                Version = VersionOf(mtime, length),
            });
        }

        public override ValueTask SetLengthAsync(long length, CancellationToken cancellationToken)
        {
            if (!writable) throw new FileSystemException(LinuxErrno.EBADF);
            RandomAccess.SetLength(handle, length);
            return default;
        }

        public override ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            if (writable) stream.Flush(flushToDisk: true);
            return default;
        }

        public override ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
