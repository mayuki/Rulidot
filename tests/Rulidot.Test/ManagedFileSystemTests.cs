using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>Managed file systems with the real kernel: file trees whose lookups, listings and I/O C# answers over 9p.</summary>
public class ManagedFileSystemTests(BootedMachine booted) : IClassFixture<BootedMachine>
{
    private LinuxMachine Machine
    {
        get
        {
            Assert.SkipWhen(LinuxMachine.FindKernel() is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
            return booted.Machine;
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private async Task<GuestExecResult> ShellAsync(string script)
        => await Machine.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(60) }, Token);

    /// <summary>
    /// A listing that changes, files that say they are empty and are computed at each open (read without the guest's
    /// cache), the defaults stat shows, and a write and a read through one descriptor reaching one file.
    /// </summary>
    [Fact]
    public async Task TheGuestUsesATreeOfTheHost()
    {
        var fs = new TreeFileSystem();
        await using var mount = await Machine.MountAsync(fs, "/mnt/tree", cancellationToken: Token);
        Assert.Same(fs, mount.FileSystem);
        Assert.Null(mount.HostPath);
        Assert.Contains(mount, Machine.Mounts);

        var r = await ShellAsync("""
            ls /mnt/tree | xargs
            stat -c '%A %u %g %s' /mnt/tree/now
            cat /mnt/tree/now
            cat /mnt/tree/now
            exec 3<>/mnt/tree/echo
            echo ping >&3
            cat <&3
            exec 3>&-
            echo pong > /mnt/tree/echo
            cat /mnt/tree/sized | wc -c
            dd bs=64 count=1 < /mnt/tree/sized 2>/dev/null | wc -c
            """);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.Equal("""
            echo forever held now
            -rw-r--r-- 1000 1000 0
            open 1
            open 2
            echo: ping
            100
            64

            """.ReplaceLineEndings("\n"), r.StandardOutput);
        Assert.Contains("pong\n", fs.Written);
        Assert.Equal(0u, fs.EchoUser); // the shell runs as root

        fs.Names = ["now", "added"];
        Assert.Equal("added now\n", (await ShellAsync("ls /mnt/tree | xargs")).StandardOutput);
        Assert.True(mount.Statistics.Requests > 0);
    }

    /// <summary>A read the host holds holds back nothing else of the mount, and a signal that kills its reader cancels it.</summary>
    [Fact]
    public async Task AHeldReadWaitsAloneAndASignalCancelsIt()
    {
        var fs = new TreeFileSystem();
        await using var mount = await Machine.MountAsync(fs, "/mnt/held", cancellationToken: Token);
        var held = Machine.ExecuteAsync("cat", ["/mnt/held/held"], cancellationToken: Token);
        await fs.HeldStarted.Task.WaitAsync(Wait, Token);
        var ls = await ShellAsync("ls /mnt/held | xargs; cat /mnt/held/now");
        Assert.Equal("echo forever held now\nopen 1\n", ls.StandardOutput);
        Assert.False(held.IsCompleted);
        fs.Release.SetResult();
        var r = await held.WaitAsync(Wait, Token);
        Assert.Equal("released\n", r.StandardOutput);

        // timeout's SIGTERM ends cat; the guest flushes the read, and the handler's token is cancelled
        var t = await ShellAsync("timeout 1 cat /mnt/held/forever; echo rc=$?");
        Assert.NotEqual("rc=0\n", t.StandardOutput);
        await fs.ForeverCancelled.Task.WaitAsync(Wait, Token);
        await fs.ForeverDisposed.Task.WaitAsync(Wait, Token);
    }

    /// <summary>One file system in two mounts, one of them read-only (which refuses before the file system sees a change).</summary>
    [Fact]
    public async Task OneFileSystemInTwoMounts()
    {
        var fs = new TreeFileSystem();
        await using var rw = await Machine.MountAsync(fs, "/mnt/rw", cancellationToken: Token);
        await using var ro = await Machine.MountAsync(fs, "/mnt/ro", readOnly: true, cancellationToken: Token);
        Assert.True(ro.ReadOnly);
        var r = await ShellAsync("cat /mnt/ro/now /mnt/rw/now; echo x > /mnt/ro/echo");
        Assert.Equal("open 1\nopen 2\n", r.StandardOutput);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("Read-only", r.StandardError);
        Assert.Equal("", fs.Written);
    }

    /// <summary>
    /// A tree in memory: files the host wrote (and changes later), a computed file, an exchange over a pipe, and what
    /// the guest makes in it, which the host reads and is told of.
    /// </summary>
    [Fact]
    public async Task TheGuestUsesATreeInMemory()
    {
        var tree = new ManagedFileTree();
        tree.WriteFile("/etc/motd", "hello from the host\n");
        int calls = 0;
        tree.WriteFile("/now", () => $"call {Interlocked.Increment(ref calls)}\n");
        tree.AddFile("/upper", _ => ManagedFile.FromPipe(UpperAsync));
        var changes = new ConcurrentQueue<ManagedFileTreeChange>();
        tree.Changed += (_, c) => changes.Enqueue(c);
        await using var mount = await Machine.MountAsync(tree, "/mnt/mem", cancellationToken: Token);

        var r = await ShellAsync("""
            cat /mnt/mem/etc/motd
            cat /mnt/mem/now; cat /mnt/mem/now
            stat -c '%a %u' /mnt/mem/now
            mkdir /mnt/mem/work
            echo one > /mnt/mem/work/a.txt
            echo two >> /mnt/mem/work/a.txt
            mv /mnt/mem/work/a.txt /mnt/mem/work/b.txt
            ln -s b.txt /mnt/mem/work/link
            cat /mnt/mem/work/link
            exec 3<>/mnt/mem/upper
            echo shout >&3
            head -n 1 <&3
            exec 3>&-
            echo x 2>/dev/null > /mnt/mem/now || echo refused
            ls /mnt/mem/work | xargs
            """);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.Equal("""
            hello from the host
            call 1
            call 2
            444 1000
            one
            two
            SHOUT
            refused
            b.txt link

            """.ReplaceLineEndings("\n"), r.StandardOutput);
        Assert.Equal("one\ntwo\n", tree.ReadText("/work/b.txt"));
        Assert.Contains(changes, c => c is { Kind: ManagedFileTreeChangeKind.DirectoryCreated, Path: "/work" });
        Assert.Contains(changes, c => c is { Kind: ManagedFileTreeChangeKind.Created, Path: "/work/a.txt" });
        Assert.Contains(changes, c => c is { Kind: ManagedFileTreeChangeKind.Renamed, Path: "/work/a.txt", NewPath: "/work/b.txt" });
        Assert.Contains(changes, c => c is { Kind: ManagedFileTreeChangeKind.SymbolicLinkCreated, Path: "/work/link", LinkTarget: "b.txt" });

        // The host's change shows once the guest's attributes of the file are a second old
        tree.WriteFile("/etc/motd", "changed\n");
        Assert.Equal("changed\n", (await ShellAsync("sleep 1.2; cat /mnt/mem/etc/motd")).StandardOutput);
    }

    /// <summary>The exchange of <see cref="TheGuestUsesATreeInMemory"/>: what is written comes back in capitals.</summary>
    private static async Task UpperAsync(IDuplexPipe pipe, CancellationToken cancellationToken)
    {
        while (true)
        {
            var r = await pipe.Input.ReadAsync(cancellationToken);
            foreach (var segment in r.Buffer)
                await pipe.Output.WriteAsync(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(segment.Span).ToUpperInvariant()), cancellationToken);
            pipe.Input.AdvanceTo(r.Buffer.End);
            if (r.IsCompleted) return;
        }
    }

    /// <summary>
    /// A snapshot keeps a quiet managed mount (<see cref="SnapshotTests.AManagedMountSurvivesARestore"/> restores one),
    /// and fails while a read the host holds keeps its guest task from parking.
    /// </summary>
    [Fact]
    public async Task ASnapshotNeedsTheMountQuiet()
    {
        await using var m = BootedMachine.CreateOrSkip();
        await m.StartAsync(Token);
        await BootedMachine.WaitForShellAsync(m);
        var fs = new TreeFileSystem();
        await using var mount = await m.MountAsync(fs, "/mnt/tree", cancellationToken: Token);
        var held = m.ExecuteAsync("cat", ["/mnt/tree/held"], cancellationToken: Token);
        await fs.HeldStarted.Task.WaitAsync(Wait, Token);
        var e = await Assert.ThrowsAsync<SnapshotException>(() => m.SnapshotAsync(cancellationToken: Token));
        Assert.Matches("did not park|in flight", e.Message);

        fs.Release.SetResult();
        Assert.Equal("released\n", (await held.WaitAsync(Wait, Token)).StandardOutput);
        var snapshot = await m.SnapshotAsync(cancellationToken: Token);
        var saved = Assert.Single(snapshot.Devices.Vsock!.Mounts);
        Assert.Equal(("/mnt/tree", true), (saved.GuestPath, saved.IsManaged));
    }

    /// <summary>
    /// A tree of the host's: now (computed at each open, says it is empty), echo (answers what was written through the
    /// same descriptor), held (a read the test releases) and forever (a read that waits until it is cancelled); and,
    /// not listed, sized (100 bytes without a version that says it has them: read uncached up to its size).
    /// </summary>
    private sealed class TreeFileSystem : ManagedFileSystem
    {
        private readonly StringBuilder _written = new();
        private int _opens;

        public volatile string[] Names = ["now", "echo", "held", "forever"];
        public readonly TaskCompletionSource HeldStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ForeverCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ForeverDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint? EchoUser;

        public string Written
        {
            get { lock (_written) return _written.ToString(); }
        }

        public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
            => path == "/" ? new(new ManagedFileInfo(ManagedFileType.Directory))
                : path == "/sized" ? new(new ManagedFileInfo(ManagedFileType.File) { Size = 100 })
                : Names.Contains(path[1..]) ? new(new ManagedFileInfo(ManagedFileType.File))
                : throw new FileSystemException(LinuxErrno.ENOENT);

        public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
            => new([.. Names.Select(n => new ManagedDirectoryEntry(n, ManagedFileType.File))]);

        public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
        {
            if (path == "/echo") EchoUser = context.UserId;
            return new(path switch
            {
                "/now" => new BytesFile(Encoding.UTF8.GetBytes($"open {Interlocked.Increment(ref _opens)}\n")),
                "/echo" => new EchoFile(this),
                "/held" => new HeldFile(this),
                "/forever" => new ForeverFile(this),
                "/sized" => new BytesFile(new byte[100]),
                _ => throw new FileSystemException(LinuxErrno.ENOENT),
            });
        }

        private sealed class BytesFile(byte[] data) : ManagedFile
        {
            public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                int n = (int)Math.Clamp(data.Length - offset, 0, buffer.Length);
                if (n > 0) data.AsSpan((int)offset, n).CopyTo(buffer.Span);
                return new(n);
            }
        }

        // An exchange: what is written is answered to the next reads of the same open file, whatever the offsets
        private sealed class EchoFile(TreeFileSystem fs) : ManagedFile
        {
            private readonly Queue<byte> _answer = new();

            public override ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                string text = Encoding.UTF8.GetString(data.Span);
                lock (fs._written) fs._written.Append(text);
                lock (_answer)
                    foreach (byte b in Encoding.UTF8.GetBytes("echo: " + text)) _answer.Enqueue(b);
                return new(data.Length);
            }

            public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                lock (_answer)
                {
                    int n = 0;
                    while (n < buffer.Length && _answer.TryDequeue(out byte b)) buffer.Span[n++] = b;
                    return new(n);
                }
            }
        }

        private sealed class HeldFile(TreeFileSystem fs) : ManagedFile
        {
            private bool _done;

            public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                if (_done) return 0;
                fs.HeldStarted.TrySetResult();
                await fs.Release.Task.WaitAsync(cancellationToken);
                _done = true;
                return Encoding.UTF8.GetBytes("released\n", buffer.Span);
            }
        }

        private sealed class ForeverFile(TreeFileSystem fs) : ManagedFile
        {
            public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    fs.ForeverCancelled.TrySetResult();
                    throw;
                }
                return 0;
            }

            public override ValueTask DisposeAsync()
            {
                fs.ForeverDisposed.TrySetResult();
                return default;
            }
        }
    }
}
