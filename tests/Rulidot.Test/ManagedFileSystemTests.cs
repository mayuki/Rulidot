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
            Assert.SkipWhen(LinuxMachine.FindKernel() is null, "artifacts/unkernel.wasm was not found");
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
            """);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.Equal("""
            echo forever held now
            -rw-r--r-- 1000 1000 0
            open 1
            open 2
            echo: ping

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

    /// <summary>A snapshot is refused while a managed file system is mounted, and taken once it is not.</summary>
    [Fact]
    public async Task ASnapshotIsRefusedWithAManagedMount()
    {
        await using var m = BootedMachine.CreateOrSkip();
        await m.StartAsync(Token);
        await BootedMachine.WaitForShellAsync(m);
        await using (var mount = await m.MountAsync(new TreeFileSystem(), "/mnt/tree", cancellationToken: Token))
        {
            var e = await Assert.ThrowsAsync<SnapshotException>(() => m.SnapshotAsync(cancellationToken: Token));
            Assert.Contains("ManagedFileSystem", e.Message);
            Assert.Contains("/mnt/tree", e.Message);
        }
        var snapshot = await m.SnapshotAsync(cancellationToken: Token);
        Assert.Empty(snapshot.Devices.Vsock!.Mounts);
    }

    /// <summary>
    /// A tree of the host's: now (computed at each open, says it is empty), echo (answers what was written through the
    /// same descriptor), held (a read the test releases) and forever (a read that waits until it is cancelled).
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
