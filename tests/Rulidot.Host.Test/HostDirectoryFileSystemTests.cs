using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>The host directory backend of 9p mounts: semantics, and that the guest cannot reach outside the directory.</summary>
public sealed class HostDirectoryFileSystemTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rulidot-9p-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("rulidot-9p-outside-").FullName;
    private readonly HostDirectoryFileSystem _fs;

    private static readonly ManagedFileOpenContext ReadOnly = new(FileAccess.Read, false, 1000);
    private static readonly ManagedFileOpenContext ReadWrite = new(FileAccess.ReadWrite, false, 1000);
    private static readonly UnixFileMode NewFileMode = (UnixFileMode)0x1A4, NewDirectoryMode = (UnixFileMode)0x1ED;

    public HostDirectoryFileSystemTests()
    {
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(_root, "hello.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(_root, "dir"));
        _fs = new HostDirectoryFileSystem(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    // Every call of the host directory completes synchronously
    private static T Done<T>(ValueTask<T> task)
    {
        Assert.True(task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private static void Done(ValueTask task)
    {
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static LinuxErrno ErrnoOf(Action action) => Errno.Of(Assert.ThrowsAny<Exception>(action));

    private ManagedFileInfo Info(string path) => Done(_fs.GetInfoAsync(path, default));

    [Fact]
    public async Task FilesAndDirectories()
    {
        Assert.Equal(ManagedFileType.Directory, Info("/").Type);
        var hello = Info("/hello.txt");
        Assert.Equal((ManagedFileType.File, 5L), (hello.Type, hello.Size));
        Assert.NotNull(hello.Version); // host files are cached in the guest
        Assert.NotEqual(0u, hello.Version);
        Assert.Equal(["dir", "hello.txt"], Done(_fs.ReadDirectoryAsync("/", default)).Select(e => e.Name).Order());

        await using (var f = Done(_fs.CreateAsync("/dir/new.txt", NewFileMode, ReadWrite, default)))
        {
            Assert.Equal(6, Done(f.WriteAsync(0, "abcdef"u8.ToArray(), default)));
            Done(f.SetLengthAsync(3, default));
            var buffer = new byte[10];
            Assert.Equal(3, Done(f.ReadAsync(0, buffer, default)));
            Assert.Equal("abc"u8.ToArray(), buffer[..3]);
            Assert.Equal(3, Done(f.GetInfoAsync(default))!.Size);
        }
        Assert.Equal(LinuxErrno.EEXIST, ErrnoOf(() => Done(_fs.CreateAsync("/dir/new.txt", NewFileMode, ReadWrite, default))));
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Info("/missing")));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(_fs.OpenAsync("/dir", ReadOnly, default))));

        Done(_fs.CreateDirectoryAsync("/dir/sub", NewDirectoryMode, default));
        Assert.Equal(LinuxErrno.EEXIST, ErrnoOf(() => Done(_fs.CreateDirectoryAsync("/dir/sub", NewDirectoryMode, default))));
        Assert.Equal(LinuxErrno.ENOTEMPTY, ErrnoOf(() => Done(_fs.DeleteAsync("/dir", directory: true, default))));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => Done(_fs.DeleteAsync("/hello.txt", directory: true, default))));
        Done(_fs.DeleteAsync("/dir/sub", directory: true, default));

        Done(_fs.RenameAsync("/dir/new.txt", "/hello.txt", default)); // replaces the file
        Assert.Equal(3, Info("/hello.txt").Size);
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Info("/dir/new.txt")));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(_fs.RenameAsync("/hello.txt", "/dir", default))));
        Done(_fs.RenameAsync("/dir", "/renamed", default));
        Assert.True(Directory.Exists(Path.Combine(_root, "renamed")));

        var time = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        uint? before = Info("/hello.txt").Version;
        Done(_fs.SetInfoAsync("/hello.txt", new ManagedFileChanges { Size = 1, LastWriteTime = time }, default));
        var a = Info("/hello.txt");
        Assert.Equal(1, a.Size);
        Assert.Equal(time, a.LastWriteTime);
        Assert.NotEqual(before, a.Version); // the guest's cached data goes
    }

    [Fact]
    public void BadPathsAreRefused()
    {
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("relative")));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("/dir/../hello.txt")));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("/./hello.txt")));
    }

    [Fact]
    public void SymlinksAreNeverFollowed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "creating symlinks needs a privilege on Windows");
        File.CreateSymbolicLink(Path.Combine(_root, "secret"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "out"), _outside);

        // The links themselves are visible and readable as links
        Assert.Equal(ManagedFileType.SymbolicLink, Info("/secret").Type);
        Assert.Equal(Path.Combine(_outside, "secret.txt"), Done(_fs.ReadSymbolicLinkAsync("/secret", default)));
        Assert.Contains(new ManagedDirectoryEntry("out", ManagedFileType.SymbolicLink), Done(_fs.ReadDirectoryAsync("/", default)));

        // ... but never followed: not as the final name, not as a directory on the way
        Assert.Equal(LinuxErrno.ELOOP, ErrnoOf(() => Done(_fs.OpenAsync("/secret", ReadOnly, default))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Info("/out/secret.txt")));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.OpenAsync("/out/secret.txt", ReadOnly, default))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.CreateAsync("/out/planted.txt", NewFileMode, ReadWrite, default))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.ReadDirectoryAsync("/out/x", default))));
        Assert.False(File.Exists(Path.Combine(_outside, "planted.txt")));

        // A symlink made by the guest is just a link on the host; removing it leaves its target alone
        Done(_fs.CreateSymbolicLinkAsync("/mine", "/etc/passwd", default));
        Assert.Equal("/etc/passwd", Done(_fs.ReadSymbolicLinkAsync("/mine", default)));
        Done(_fs.DeleteAsync("/out", directory: false, default));
        Assert.True(Directory.Exists(_outside));
    }

    [Fact]
    public void ErrorsMapToLinuxErrno()
    {
        Assert.Equal(LinuxErrno.EACCES, Errno.Of(new FileSystemException(LinuxErrno.EACCES)));
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new FileSystemException((LinuxErrno)512), out bool unexpected));
        Assert.True(unexpected);
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new FileSystemException(LinuxErrno.EIO), out unexpected));
        Assert.False(unexpected);
        Assert.Equal(LinuxErrno.ENOENT, Errno.Of(new FileNotFoundException()));
        Assert.Equal(LinuxErrno.EACCES, Errno.Of(new UnauthorizedAccessException()));
        Assert.Equal(LinuxErrno.EOPNOTSUPP, Errno.Of(new NotSupportedException()));
        Assert.Equal(LinuxErrno.ETIMEDOUT, Errno.Of(new TimeoutException()));
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new InvalidOperationException(), out unexpected));
        Assert.True(unexpected);
    }
}
