using System.IO.Pipelines;
using System.Text;
using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>The helpers of managed file systems: <see cref="ManagedFileTree"/>, <see cref="ManagedFile.FromBytes"/> and <see cref="ManagedFile.FromPipe"/>.</summary>
public sealed class ManagedFileTreeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ManagedFileOpenContext ReadOnly = new(FileAccess.Read, false, 1000);
    private static readonly ManagedFileOpenContext ReadWrite = new(FileAccess.ReadWrite, false, 1000);
    private static readonly UnixFileMode Mode644 = (UnixFileMode)0x1A4, Mode755 = (UnixFileMode)0x1ED;

    // The tree's guest methods complete synchronously, as a host directory's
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

    private static string ReadAll(ManagedFile file, long offset = 0)
    {
        var buffer = new byte[4096];
        int n = Done(file.ReadAsync(offset, buffer, Ct));
        return Encoding.UTF8.GetString(buffer, 0, n);
    }

    [Fact]
    public void TheHostFillsAndReadsIt()
    {
        var tree = new ManagedFileTree();
        tree.WriteFile("/a/b/hello.txt", "hi\n");
        tree.WriteFile("bytes.bin", [1, 2, 3], (UnixFileMode)0x180);
        tree.CreateDirectory("/empty");
        tree.CreateSymbolicLink("/link", "a/b/hello.txt");

        Assert.Equal("hi\n", tree.ReadText("/a/b/hello.txt"));
        Assert.Equal([1, 2, 3], tree.ReadFile("/bytes.bin"));
        Assert.Equal(["a", "bytes.bin", "empty", "link"], tree.GetNames().Order());
        Assert.Equal(["hello.txt"], tree.GetNames("/a/b"));
        Assert.True(tree.Exists("/a/b"));
        Assert.False(tree.Exists("/missing"));
        Assert.Null(tree.GetInfo("/missing"));

        var hello = tree.GetInfo("/a/b/hello.txt")!;
        Assert.Equal((ManagedFileType.File, 3L, Mode644, 1000u, 1000u), (hello.Type, hello.Size, hello.Mode, hello.UserId, hello.GroupId));
        Assert.NotNull(hello.Version); // a file of bytes is cached in the guest
        Assert.Equal((UnixFileMode)0x180, tree.GetInfo("/bytes.bin")!.Mode);
        Assert.Equal((ManagedFileType.Directory, Mode755), (tree.GetInfo("/a")!.Type, tree.GetInfo("/a")!.Mode));
        var link = tree.GetInfo("/link")!;
        Assert.Equal((ManagedFileType.SymbolicLink, 13L), (link.Type, link.Size));

        // A write over a file keeps the file (its inode number) and its mode
        ulong? inode = hello.InodeNumber;
        tree.WriteFile("/a/b/hello.txt", "again\n");
        Assert.Equal((inode, Mode644, 6L), (tree.GetInfo("/a/b/hello.txt")!.InodeNumber, tree.GetInfo("/a/b/hello.txt")!.Mode, tree.GetInfo("/a/b/hello.txt")!.Size));
        Assert.NotEqual(hello.Version, tree.GetInfo("/a/b/hello.txt")!.Version);

        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => tree.WriteFile("/a", "x")));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => tree.WriteFile("/bytes.bin/x", "x")));
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => tree.ReadText("/missing")));
        Assert.Throws<ArgumentException>(() => tree.WriteFile("/a/../x", "x"));

        tree.Move("/a/b/hello.txt", "/moved.txt");
        Assert.Equal("again\n", tree.ReadText("/moved.txt"));
        Assert.Equal(LinuxErrno.ENOTEMPTY, ErrnoOf(() => tree.Delete("/a")));
        Assert.True(tree.Delete("/a", recursive: true));
        Assert.False(tree.Delete("/a"));
        Assert.Equal(["bytes.bin", "empty", "link", "moved.txt"], tree.GetNames().Order());
    }

    [Fact]
    public async Task TheGuestReadsAndChangesIt()
    {
        var tree = new ManagedFileTree();
        tree.CreateDirectory("/dir");
        var changes = new List<ManagedFileTreeChange>();
        tree.Changed += (_, c) => changes.Add(c);

        Assert.Equal(ManagedFileType.Directory, Done(tree.GetInfoAsync("/", Ct)).Type);
        await using (var f = Done(tree.CreateAsync("/dir/new.txt", Mode644, ReadWrite, Ct)))
        {
            Assert.Equal(5, Done(f.WriteAsync(0, "hello"u8.ToArray(), Ct)));
            Assert.Equal(2, Done(f.WriteAsync(8, "!!"u8.ToArray(), Ct))); // past the end: a hole of zeros
            Assert.Equal("hello\0\0\0!!", ReadAll(f));
            Assert.Equal("lo", ReadAll(f, 3)[..2]);
            Done(f.SetLengthAsync(4, Ct));
            Assert.Equal("hell", ReadAll(f));
            Done(f.SetLengthAsync(6, Ct)); // grows with zeros, not the old bytes
            Assert.Equal("hell\0\0", ReadAll(f));
            Assert.Equal(6, Done(f.GetInfoAsync(Ct))!.Size);
        }
        Assert.Equal("hell\0\0", tree.ReadText("/dir/new.txt"));
        Assert.Equal(LinuxErrno.EEXIST, ErrnoOf(() => Done(tree.CreateAsync("/dir/new.txt", Mode644, ReadWrite, Ct))));
        Assert.Equal(["new.txt"], Done(tree.ReadDirectoryAsync("/dir", Ct)).Select(e => e.Name));
        Assert.Equal(tree.GetInfo("/dir/new.txt")!.InodeNumber, Done(tree.ReadDirectoryAsync("/dir", Ct))[0].InodeNumber);

        // O_APPEND writes at the end the tree has, whatever offset the guest knew
        await using (var f = Done(tree.OpenAsync("/dir/new.txt", ReadWrite with { Append = true }, Ct)))
            Done(f.WriteAsync(0, "+"u8.ToArray(), Ct));
        Assert.Equal("hell\0\0+", tree.ReadText("/dir/new.txt"));

        Done(tree.CreateDirectoryAsync("/dir/sub", Mode755, Ct));
        Done(tree.CreateSymbolicLinkAsync("/dir/link", "new.txt", Ct));
        Assert.Equal("new.txt", Done(tree.ReadSymbolicLinkAsync("/dir/link", Ct)));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Done(tree.ReadSymbolicLinkAsync("/dir/new.txt", Ct))));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(tree.OpenAsync("/dir", ReadOnly, Ct))));
        Assert.Equal(LinuxErrno.ENOTEMPTY, ErrnoOf(() => Done(tree.DeleteAsync("/dir", directory: true, Ct))));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => Done(tree.DeleteAsync("/dir/new.txt", directory: true, Ct))));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(tree.DeleteAsync("/dir/sub", directory: false, Ct))));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Done(tree.RenameAsync("/dir", "/dir/sub/x", Ct))));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(tree.RenameAsync("/dir/new.txt", "/dir/sub", Ct))));

        // An open file keeps its file after a rename and a delete
        var open = Done(tree.OpenAsync("/dir/new.txt", ReadOnly, Ct));
        Done(tree.RenameAsync("/dir/new.txt", "/renamed.txt", Ct));
        Done(tree.DeleteAsync("/renamed.txt", directory: false, Ct));
        Assert.Equal("hell", ReadAll(open)[..4]);
        Assert.False(tree.Exists("/renamed.txt"));

        var time = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        Done(tree.SetInfoAsync("/dir/sub", new ManagedFileChanges { Mode = (UnixFileMode)0x1C0, UserId = 0, GroupId = 0, LastWriteTime = time }, Ct));
        var sub = tree.GetInfo("/dir/sub")!;
        Assert.Equal(((UnixFileMode)0x1C0, 0u, 0u, time), (sub.Mode, sub.UserId, sub.GroupId, sub.LastWriteTime));

        Assert.Equal(
            [
                (ManagedFileTreeChangeKind.Created, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Written, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Written, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Truncated, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Truncated, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Written, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.DirectoryCreated, "/dir/sub"),
                (ManagedFileTreeChangeKind.SymbolicLinkCreated, "/dir/link"),
                (ManagedFileTreeChangeKind.Renamed, "/dir/new.txt"),
                (ManagedFileTreeChangeKind.Deleted, "/renamed.txt"),
                (ManagedFileTreeChangeKind.AttributesChanged, "/dir/sub"),
            ],
            changes.Select(c => (c.Kind, c.Path)));
        Assert.Equal("new.txt", changes[7].LinkTarget);
        Assert.Equal("/renamed.txt", changes[8].NewPath);

        // The host's own changes are not reported, and a listener's failure is not the guest's
        tree.WriteFile("/host.txt", "x");
        Assert.Equal(11, changes.Count);
        tree.Changed += (_, _) => throw new InvalidOperationException("listener");
        Done(tree.CreateDirectoryAsync("/after", Mode755, Ct));
    }

    [Fact]
    public async Task ComputedFilesAndFilesTheApplicationOpens()
    {
        var tree = new ManagedFileTree();
        int evaluations = 0;
        tree.WriteFile("/now", () => $"call {++evaluations}\n");
        tree.WriteFile("/bytes", () => new byte[] { 65, 66 });

        // Empty and uncached by path (nothing is evaluated for a stat), read-only by default
        var info = Done(tree.GetInfoAsync("/now", Ct));
        Assert.Equal((0L, (uint?)null, (UnixFileMode)0x124), (info.Size, info.Version, info.Mode));
        Assert.Equal(0, evaluations);

        // One evaluation per open: the open file serves it, and gives its size
        await using (var first = Done(tree.OpenAsync("/now", ReadOnly, Ct)))
        {
            Assert.Equal("call 1\n", ReadAll(first));
            Assert.Equal("call 1\n", ReadAll(first));
            var opened = Done(first.GetInfoAsync(Ct))!;
            Assert.Equal((7L, (uint?)null), (opened.Size, opened.Version));
        }
        await using (var second = Done(tree.OpenAsync("/now", ReadOnly, Ct)))
            Assert.Equal("call 2\n", ReadAll(second));
        Assert.Equal("call 3\n", tree.ReadText("/now"));
        Assert.Equal("AB", tree.ReadText("/bytes"));
        Assert.Equal(LinuxErrno.EACCES, ErrnoOf(() => Done(tree.OpenAsync("/now", ReadWrite, Ct))));
        Assert.Equal(LinuxErrno.EACCES, ErrnoOf(() => Done(tree.SetInfoAsync("/now", new ManagedFileChanges { Size = 0 }, Ct))));

        // A file the application opens: synchronously, or awaited
        uint? openedBy = null;
        tree.AddFile("/fixed", context =>
        {
            openedBy = context.UserId;
            return ManagedFile.FromBytes("fixed\n"u8.ToArray());
        });
        tree.AddFile("/later", async (context, cancellationToken) =>
        {
            await Task.Yield();
            return context.Access == FileAccess.Read ? ManagedFile.FromBytes("later\n"u8.ToArray()) : throw new FileSystemException(LinuxErrno.EACCES);
        }, (UnixFileMode)0x1B6);
        Assert.Equal(((UnixFileMode)0x1A4, (uint?)null), (tree.GetInfo("/fixed")!.Mode, tree.GetInfo("/fixed")!.Version));
        Assert.Equal((UnixFileMode)0x1B6, tree.GetInfo("/later")!.Mode);
        await using (var f = Done(tree.OpenAsync("/fixed", ReadOnly with { UserId = 0 }, Ct)))
            Assert.Equal("fixed\n", ReadAll(f));
        Assert.Equal(0u, openedBy);
        await using (var f = await tree.OpenAsync("/later", ReadOnly, Ct))
            Assert.Equal("later\n", ReadAll(f));
        await Assert.ThrowsAsync<FileSystemException>(async () => await tree.OpenAsync("/later", ReadWrite, Ct));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => tree.ReadFile("/fixed")));
        Done(tree.SetInfoAsync("/fixed", new ManagedFileChanges { Size = 0 }, Ct)); // ignored, as /proc's files do

        // The host makes a file of bytes computed: the file stays, and is uncached now
        tree.WriteFile("/plain", "plain");
        ulong? inode = tree.GetInfo("/plain")!.InodeNumber;
        tree.WriteFile("/plain", () => "computed");
        Assert.Equal((inode, (uint?)null), (tree.GetInfo("/plain")!.InodeNumber, tree.GetInfo("/plain")!.Version));
        Assert.Equal("computed", tree.ReadText("/plain"));
    }

    /// <summary>
    /// The guest's lookups and the host's take the same paths: a name that is not there is ENOENT (null for
    /// <see cref="ManagedFileSystem.FindInfoAsync"/>, which the server's walks use), a name below a file ENOTDIR, and a
    /// path with ".." or a name too long is refused before anything is looked up.
    /// </summary>
    [Fact]
    public void LookupsOfNamesThatAreNotThere()
    {
        var tree = new ManagedFileTree();
        tree.WriteFile("/a/b/hello.txt", "hi\n");

        Assert.Equal(ManagedFileType.File, Done(tree.FindInfoAsync("/a/b/hello.txt", Ct))!.Type);
        Assert.Equal(ManagedFileType.File, tree.GetInfo("a//b/./hello.txt/")!.Type);
        Assert.Null(Done(tree.FindInfoAsync("/a/missing", Ct)));
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Done(tree.GetInfoAsync("/a/missing", Ct))));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => Done(tree.FindInfoAsync("/a/b/hello.txt/x", Ct))));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => Done(tree.OpenAsync("/a/b/hello.txt/x", ReadOnly, Ct))));
        Assert.Null(tree.GetInfo("/a/b/hello.txt/x"));
        Assert.False(tree.Exists("/missing/x"));

        // Refused whatever comes before: the host's mistake, not a lookup
        Assert.Throws<ArgumentException>(() => tree.GetInfo("/missing/../a"));
        Assert.Throws<ArgumentException>(() => tree.Exists("/a/b/hello.txt/" + new string('x', 256)));
        Assert.Throws<ArgumentException>(() => tree.ReadFile("/missing/\0"));
    }

    [Fact]
    public void Stats()
    {
        var tree = new ManagedFileTree();
        tree.WriteFile("/big", new byte[10000]);
        var s = Done(tree.GetStatsAsync(Ct));
        Assert.Equal(4096u, s.BlockSize);
        Assert.True(s.Blocks >= 1UL << 18);
        Assert.Equal(s.Blocks - 3, s.FreeBlocks);
    }

    [Fact]
    public void BytesAreAReadOnlyFile()
    {
        var file = ManagedFile.FromBytes("abcdef"u8.ToArray());
        Assert.Equal("abcdef", ReadAll(file));
        Assert.Equal("def", ReadAll(file, 3));
        Assert.Equal("", ReadAll(file, 6));
        Assert.Equal("", ReadAll(file, 100));
        Assert.Null(Done(file.GetInfoAsync(Ct)));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Done(file.WriteAsync(0, "x"u8.ToArray(), Ct))));
    }

    /// <summary>An exchange: what the guest writes goes to the application, and its answer to the guest's reads, whatever the offsets.</summary>
    [Fact]
    public async Task APipeIsAnExchange()
    {
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = ManagedFile.FromPipe(async (pipe, ct) =>
        {
            var all = new StringBuilder();
            while (true)
            {
                // Without the token: all the guest wrote, up to its close
                var r = await pipe.Input.ReadAsync(CancellationToken.None);
                foreach (var segment in r.Buffer)
                {
                    string text = Encoding.UTF8.GetString(segment.Span);
                    all.Append(text);
                    await pipe.Output.WriteAsync(Encoding.UTF8.GetBytes(text.ToUpperInvariant()), CancellationToken.None);
                }
                pipe.Input.AdvanceTo(r.Buffer.End);
                if (r.IsCompleted) break;
            }
            closed.SetResult(all.ToString());
        });
        var buffer = new byte[100];
        var read = file.ReadAsync(0, buffer, Ct);
        Assert.False(read.IsCompleted); // nothing to read yet
        Assert.Equal(6, await file.WriteAsync(0, "hello\n"u8.ToArray(), Ct));
        Assert.Equal("HELLO\n", Encoding.UTF8.GetString(buffer, 0, await read));
        Assert.Equal(4, await file.WriteAsync(6, "abc\n"u8.ToArray(), Ct));
        int n = await file.ReadAsync(0, buffer, Ct);
        Assert.Equal("ABC\n", Encoding.UTF8.GetString(buffer, 0, n));
        // A read the guest gives up is cancelled
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var held = file.ReadAsync(0, buffer, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await held);
        }
        await file.DisposeAsync();
        Assert.Equal("hello\nabc\n", await closed.Task.WaitAsync(Ct));
    }

    /// <summary>A stream: its end is the application's return, a write after it fails, and an error is the next read's.</summary>
    [Fact]
    public async Task APipeEndsWithTheApplication()
    {
        var file = ManagedFile.FromPipe(async (pipe, ct) =>
        {
            await pipe.Output.WriteAsync("one\ntwo\n"u8.ToArray(), ct);
        });
        var buffer = new byte[4];
        Assert.Equal("one\n", Encoding.UTF8.GetString(buffer, 0, await file.ReadAsync(0, buffer, Ct)));
        Assert.Equal("two\n", Encoding.UTF8.GetString(buffer, 0, await file.ReadAsync(4, buffer, Ct)));
        Assert.Equal(0, await file.ReadAsync(8, buffer, Ct));
        var e = await Assert.ThrowsAsync<FileSystemException>(async () => await file.WriteAsync(0, "x"u8.ToArray(), Ct));
        Assert.Equal(LinuxErrno.EPIPE, e.Error);
        await file.DisposeAsync();

        var failing = ManagedFile.FromPipe((pipe, ct) => Task.FromException(new FileSystemException(LinuxErrno.ECONNRESET)));
        var error = await Assert.ThrowsAsync<FileSystemException>(async () => await failing.ReadAsync(0, buffer, Ct));
        Assert.Equal(LinuxErrno.ECONNRESET, error.Error);
        await failing.DisposeAsync();

        // The close cancels an application that waits for something else
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endless = ManagedFile.FromPipe(async (pipe, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled.SetResult();
            }
        }, new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
        await endless.DisposeAsync();
        await cancelled.Task.WaitAsync(Ct);
    }
}
