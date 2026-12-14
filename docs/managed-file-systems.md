# Managed file systems: file trees served by C#

This document is the design for file systems that the host serves to the guest from C# objects (issue #14): the
host mounts a `ManagedFileSystem` at a guest path, and every lookup, listing, `open`, `read`, `write` and change a
guest program makes below it is answered by C# code of the host. The files need not exist anywhere: they are
whatever the code says, as in Plan 9 (a directory listed from a cache, a file computed when it is read, a file that
answers what was written to it, a log that never ends). The three milestones are built: the server and the API, the
helpers with a sample, and snapshots ([Milestones](#milestones)).

## In short

- **The transport is the 9p server that host directories use.** `LinuxMachine.MountAsync` serves a host directory
  over 9P2000.L on vsock (`P9Server`, with the internal `HostDirectoryFileSystem` behind it), and the guest's
  `kwbox 9p` mounts it. A managed file system is another back end of the same server: no kernel change, no guest
  program, no change to kw9p.
- **A public, path-based, async abstraction.** `ManagedFileSystem` answers `GetInfoAsync`, `ReadDirectoryAsync`
  and `OpenAsync` by path, and changes (`CreateAsync`, `DeleteAsync`, `RenameAsync`, ...) if it wants them; a
  `ManagedFile` answers `ReadAsync` and `WriteAsync` at an offset. It replaced the internal `IP9FileSystem`, and
  `HostDirectoryFileSystem` is one implementation of it. It follows upstream's public `Fs` interface
  (`js/core/fs.ts`), which Rulidot did not port, in the shape of the managed devices' API (a guest signal is the
  `CancellationToken`, an errno is an exception with a `LinuxErrno`).
- **Helpers.** `ManagedFileTree` is a tree in memory (upstream's `MemoryFs`) that the host fills and reads and the
  guest reads and changes, with computed files and files the application opens itself; `ManagedFile.FromBytes`
  and `ManagedFile.FromPipe` are open files of bytes and of a pipe (an exchange or a stream). The sample
  `samples/Rulidot.Samples.FileSystems` has the issue's shapes.
- **The server runs requests concurrently.** Rulidot's port serves each connection one request at a time, in
  order, which is right for host directories and wrong for handlers that take seconds or wait for data. The server
  gets upstream's request window back: requests run at once and are answered as they finish, a Tflush cancels the
  request it names, removes and renames run alone among the requests that resolve a path, and the changes through
  one fid run in order. A handler that completes synchronously is still answered inline on the connection's reader,
  so host directories cost what they cost now.
- **Uncached by default.** A file whose `Version` is null gets qid.version 0, which makes the guest's 9p client read
  and write it without its page cache (`v9fs_fid_add_modes` in `fs/9p/fid.h`): each `read(2)` reaches `ReadAsync`,
  whatever size the file gave, and returns what it returned, a short read included. A file that gives a version is
  cached as a host file is.
- **In snapshots.** A managed mount with no request in flight is saved as a host directory's is; a restore is given
  the file system again (`new HostMount(fileSystem, guestPath)`), and the guest's open files are opened again on it by
  path.

## What it looks like

On the host:

```csharp
using System.Text;
using System.Threading.Channels;
using Rulidot;
using Rulidot.Devices;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = await DistroImages.FetchAsync("alpine"),
    EnableVsock = true,
});
await machine.StartAsync();

var events = Channel.CreateUnbounded<string>();
await using var mount = await machine.MountAsync(new DemoFileSystem(events.Reader), "/srv/demo");

// /srv/demo/now is computed at each read; /srv/demo/events waits for lines from the host
var r = await machine.ExecuteAsync("sh", ["-c", "ls /srv/demo; cat /srv/demo/now"]);
await events.Writer.WriteAsync("{\"id\":1}\n");

sealed class DemoFileSystem(ChannelReader<string> events) : ManagedFileSystem
{
    public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken) => path switch
    {
        "/" => new(new ManagedFileInfo(ManagedFileType.Directory)),
        "/now" or "/events" => new(new ManagedFileInfo(ManagedFileType.File)),
        _ => throw new FileSystemException(LinuxErrno.ENOENT),
    };

    public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
        => new([new("now", ManagedFileType.File), new("events", ManagedFileType.File)]);

    public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        if (context.Access != FileAccess.Read) throw new FileSystemException(LinuxErrno.EACCES);
        return new(path == "/now"
            ? ManagedFile.FromBytes(Encoding.UTF8.GetBytes(DateTimeOffset.Now.ToString("O") + "\n"))
            : new EventStream(events));
    }

    // An endless file: a read waits for the next line (a guest kill cancels the token)
    sealed class EventStream(ChannelReader<string> events) : ManagedFile
    {
        public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            string line = await events.ReadAsync(cancellationToken);
            return Encoding.UTF8.GetBytes(line, buffer.Span); // a real one keeps what does not fit for the next read
        }
    }
}
```

In the guest, `cat /srv/demo/events` prints each line as the host writes it and never ends by itself; `ls -l`
shows both files with size 0, mode 0644, owner 1000.

The same tree with the helpers, where the guest may also make files and directories of its own:

```csharp
var tree = new ManagedFileTree();
tree.WriteFile("/now", () => DateTimeOffset.Now.ToString("O") + "\n"); // evaluated at each open
tree.AddFile("/events", _ => ManagedFile.FromPipe(async (pipe, ct) =>
{
    await foreach (string line in events.Reader.ReadAllAsync(ct))
        await pipe.Output.WriteAsync(Encoding.UTF8.GetBytes(line), ct);
}));
tree.Changed += (_, change) => Console.WriteLine($"{change.Kind} {change.Path}");
await using var mount = await machine.MountAsync(tree, "/srv/demo");
```

## Requirements

1. A tree of the host's choosing at a guest path: directories listed and files opened by path, at the time the guest
   asks (dynamic listings, computed contents).
2. Files whose reads and writes reach the host as the guest makes them, in any size and order the code chooses,
   per open file: a write and a read through one descriptor go to one `ManagedFile`.
3. Handlers that take as long as they like (seconds, or until data comes) without holding back the other requests of
   the mount, and that learn when the guest gives up (the token).
4. Async C#, path-based, with errors as Linux errno values; the changes a file system does not implement answer as
   a read-only file system does.
5. One file system object may serve several mounts, of one machine or of several, at once.
6. Host directories work as before, as fast as before, with snapshots.

Not goals: readiness (`poll`, `select`, `epoll`, `SIGIO`) and `ioctl` (9p has neither; [managed
devices](managed-devices.md) do), hard links, extended attributes, device nodes, file locks the host sees.

## Options

| | Kernel change | Guest program | Tree | Blocking reads | poll | Snapshots |
|---|---|---|---|---|---|---|
| Managed devices (exist) | none more | none | no: one node per name under `/dev` | yes | yes | not yet |
| **9p, a public back end** | **none** | **none (kw9p exists)** | **yes** | **yes, with a concurrent server** | **always ready** | **later** |
| FUSE relay | none (`FUSE_FS=y`) | a relay `/dev/fuse` ⇄ vsock per mount | yes | yes | yes | no |
| A kernel file system of our own | a driver | none | yes | yes | yes | yes |

- **Managed devices** have the I/O semantics (blocking reads, readiness, signals, ioctl) but no tree: each node is
  a name the host announces under `/dev`. For one file that answers what is written to it, or one endless stream,
  they are the better tool already.
- **9p** is chosen: the server, kw9p, the guest's 9p client and the mount API exist; what is missing is a public back
  end and a server that does not serialize requests. Upstream serves exactly this (`vm.mount(path, fs)` with an
  `Fs` of the application's, a plain object tree, or a `MemoryFs`).
- **FUSE** would give readiness, but needs a relay process in the guest per mount (every operation two more trips
  through the guest's CPU, and a mount that dies with its relay), as [managed devices](managed-devices.md#options)
  found for CUSE.
- **A file system driver of our own** is a large kernel patch for what 9p already carries.

## The guest's side (unchanged)

`kwbox 9p NAME PATH [ro]` (upstream `guest/src/kw9p.c`) mounts with fixed options:
`trans=fd,version=9p2000.L,cache=readahead,metatimeout=1000,noxattr,access=client,msize=131072`, without `nodev`.
What a managed file system has to know about the guest's 9p client:

- **Data.** A file whose qid.version is 0 is opened for direct I/O (`P9L_DIRECT`): reads and writes go to the
  server as the program makes them, split at the message size (128 KiB less the header), and a read is not cut at the
  size the file gave (`v9fs_issue_read` sets no `CLEAR_TAIL` for direct reads; checked in mainline's source, and in
  the guest by the tests: `cat` of a file that says it is empty prints what the host gives). Any other version: the
  guest reads through its page cache up to the file's size, and keeps the data while the version stays the same.
- **Short reads.** The client's `p9_client_read` (`net/9p/client.c`) reads on until the buffer is full or a read
  returns 0: after a short read it asks at once for the rest. Left alone, a `read(2)` of a stream would wait until
  the stream filled the program's whole buffer, and an exchange's answer would never come back on its own. So the
  server answers that ask (the next read of the fid, at the offset after the short one, for at most the rest) with 0,
  without the file: the program's `read(2)` returns what `ReadAsync` returned, and a 0 from `ReadAsync` itself is the
  end of the file. Found in the guest (a `dd bs=64 count=1` of an exchange waited for the rest of its 64 bytes); only
  for files read without the page cache, where a short read is a file's own answer. A `read(2)` of more than one
  message (128 KiB) of a stream that has exactly a message ready asks again, and that ask waits for data as any read.
- **Below the size.** `v9fs_issue_read` marks the end of the file only at the size the guest knows or at a read of 0,
  and netfs reads a short read that ends below that size again (`netfs_read_subreq_terminated`: a partial read is
  retried). That read reaches the file, and waits as any read of it. So a file whose reads stop short to wait for
  data (a stream, an exchange) gives size 0, the default, as the helpers' files do; a file that gives a size returns
  its bytes up to it (and 0 past its end, which ends the retry too). Found by a review on Linux: a stream that said
  it had 100 bytes and gave 10 held `dd bs=64 count=1` until its timeout.
- **Truncation.** The guest's 9p client never sends O_TRUNC with an open (`v9fs_open_to_dotl_flags` has no such
  flag): the VFS truncates after the open with a setattr of the size, and the times "now", on the open file
  (`handle_truncate`). So a shell's `>` reaches `ManagedFile.SetLengthAsync(0)` after `OpenAsync`, which a file that
  is not a store of bytes ignores (the default), as the files of `/proc` and `/sys` do.
- **Names and attributes** the guest looked up are reused for up to a second (`metatimeout=1000`, an upstream
  kernel patch). Directory listings always come from the host.
- **Offsets** are the guest's file position: after a write of 5 bytes, a read through the same descriptor asks
  at 5. `O_APPEND` writes at the size the guest knows (0 for a file that says 0). A file that is a stream or an
  exchange ignores the offset and keeps its own position.
- **Waiting.** A guest call waits for the answer in a killable sleep (`io_wait_event_killable` in
  `net/9p/client.c`): a fatal signal (`SIGKILL`, or `SIGINT`/`SIGTERM` the program does not handle) ends it, the client
  sends Tflush, and the handler's token is cancelled. A program that handles `SIGINT` keeps waiting, as on any 9p or
  NFS hard mount.
- **Permissions** are the guest kernel's (`access=client`): it checks the mode, owner and group a file gives
  (default 1000:1000, the distro images' user). The guest attaches once per user it acts for (Tattach's n_uname),
  so the server knows the user of each request and gives it to `OpenAsync` and `CreateAsync`. There is no process ID.
- **poll, select and epoll** report a 9p file always ready; there are no change notifications (`inotify` sees only
  the guest's own changes).
- **mmap and exec** read through the page cache by the file's size: a program or library run from a managed file
  system needs its real size and a version.

## Public API

Everything in `Rulidot.Host`, namespace `Rulidot.Devices` (with `LinuxErrno`, `ManagedDevice` and the host
directory back end), but the members of `LinuxMachine` and `GuestMount` in `Rulidot`.

### Types

```csharp
namespace Rulidot.Devices;

/// <summary>
/// A file system served to the guest by path. Every path is absolute and normalised: "/" is the root, there is no
/// "." or ".." part, and each name is valid UTF-8 of 1 to 255 bytes without "/" or NUL (the server checks them).
/// Methods may be called concurrently (several guest threads, several mounts); the token is cancelled when the
/// guest's caller is killed (Tflush) or the mount goes away. A change this class does not override answers EROFS.
/// </summary>
public abstract class ManagedFileSystem
{
    public abstract ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken);
    /// <summary>The entries of a directory, without "." and "..". Read again when the guest lists it from the start.</summary>
    public abstract ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken);
    /// <summary>Opens a regular file; refuse an access it does not allow (EACCES). Each open(2) gets a file of its own.
    /// A guest's O_TRUNC comes after the open, as ManagedFile.SetLengthAsync(0).</summary>
    public abstract ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken);

    /// <summary>Creates a regular file (EEXIST if the name exists) and returns it open as the context asks.</summary>
    public virtual ValueTask<ManagedFile> CreateAsync(string path, UnixFileMode mode, ManagedFileOpenContext context, CancellationToken cancellationToken);
    public virtual ValueTask CreateDirectoryAsync(string path, UnixFileMode mode, CancellationToken cancellationToken);
    /// <summary>EOPNOTSUPP unless overridden.</summary>
    public virtual ValueTask CreateSymbolicLinkAsync(string path, string target, CancellationToken cancellationToken);
    /// <summary>EINVAL unless overridden (the file system has no links).</summary>
    public virtual ValueTask<string> ReadSymbolicLinkAsync(string path, CancellationToken cancellationToken);
    /// <summary>rmdir (<paramref name="directory"/>: ENOTEMPTY unless empty) or unlink.</summary>
    public virtual ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken);
    /// <summary>Replaces <paramref name="to"/> if it exists (an empty directory, or a non-directory over a non-directory).</summary>
    public virtual ValueTask RenameAsync(string from, string to, CancellationToken cancellationToken);
    /// <summary>chmod, chown, utimes and truncate of a path that is not open.</summary>
    public virtual ValueTask SetInfoAsync(string path, ManagedFileChanges changes, CancellationToken cancellationToken);
    /// <summary>statfs(2); zeros unless overridden.</summary>
    public virtual ValueTask<ManagedFileSystemStats> GetStatsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An open regular file: what one open(2) made, until the guest closes it. Its methods may be called concurrently
/// (reads at once; writes, SetLengthAsync and FlushAsync in the order the guest made them), never after
/// <see cref="DisposeAsync"/> has started; DisposeAsync is called once, after every other call has returned. It keeps
/// working after its path is renamed or deleted.
/// </summary>
public abstract class ManagedFile : IAsyncDisposable
{
    /// <summary>Returns the bytes put in <paramref name="buffer"/> (valid until the call returns); 0 is the end of the file.</summary>
    public virtual ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);   // EINVAL
    /// <summary>Returns the bytes taken (fewer is a short write).</summary>
    public virtual ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);   // EINVAL
    /// <summary>fstat(2); null: the file system's GetInfoAsync of the path it was opened at.</summary>
    public virtual ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken);   // null
    /// <summary>ftruncate(2), and the O_TRUNC of an open (a shell's >).</summary>
    public virtual ValueTask SetLengthAsync(long length, CancellationToken cancellationToken);   // ignored
    /// <summary>fsync(2).</summary>
    public virtual ValueTask FlushAsync(CancellationToken cancellationToken);   // nothing
    /// <summary>The guest closed it, or the mount went away.</summary>
    public virtual ValueTask DisposeAsync();   // nothing

    /// <summary>A read-only file of the bytes (its stat is the path's).</summary>
    public static ManagedFile FromBytes(ReadOnlyMemory<byte> data);
    /// <summary>An exchange or a stream: serve runs from the open on, Input is what the guest writes, Output what it reads.</summary>
    public static ManagedFile FromPipe(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions? options = null);
}

public enum ManagedFileType { File, Directory, SymbolicLink }

public sealed record ManagedFileInfo(ManagedFileType Type)
{
    /// <summary>Permission bits; null: 0644 for a file, 0755 for a directory, 0777 for a link.</summary>
    public UnixFileMode? Mode { get; init; }
    /// <summary>The size stat(2) shows; a file without a version is read past it (one whose reads wait for data gives 0).</summary>
    public long Size { get; init; }
    public uint UserId { get; init; } = 1000;
    public uint GroupId { get; init; } = 1000;
    /// <summary>null: when the mount was made.</summary>
    public DateTimeOffset? LastAccessTime { get; init; }
    public DateTimeOffset? LastWriteTime { get; init; }
    public DateTimeOffset? ChangeTime { get; init; }
    /// <summary>The inode number; null: a hash of the path.</summary>
    public ulong? InodeNumber { get; init; }
    /// <summary>
    /// A counter that changes when the data does: the guest caches the file's data while it is the same.
    /// null (or 0): the guest never caches it, and each read(2) reaches <see cref="ManagedFile.ReadAsync"/>.
    /// </summary>
    public uint? Version { get; init; }
}

public readonly record struct ManagedDirectoryEntry(string Name, ManagedFileType Type)
{
    public ulong? InodeNumber { get; init; }
}

/// <param name="UserId">The guest user the request is made for (its fsuid).</param>
public readonly record struct ManagedFileOpenContext(FileAccess Access, bool Append, uint UserId);

/// <summary>What a setattr changes; null members stay.</summary>
public sealed record ManagedFileChanges
{
    public UnixFileMode? Mode { get; init; }
    public uint? UserId { get; init; }
    public uint? GroupId { get; init; }
    public long? Size { get; init; }
    public DateTimeOffset? LastAccessTime { get; init; }
    public DateTimeOffset? LastWriteTime { get; init; }
}

public readonly record struct ManagedFileSystemStats(ulong Blocks, ulong FreeBlocks, ulong AvailableBlocks, uint BlockSize = 4096);

/// <summary>An errno for the guest, thrown by a file system's handler (1 to MaxError; another is EIO, logged).</summary>
public sealed class FileSystemException(LinuxErrno error, string? message = null) : IOException(message ?? error.ToString())
{
    public const LinuxErrno MaxError = (LinuxErrno)511;
    public LinuxErrno Error { get; } = error;
}
```

The defaults of `ManagedFile` are Linux's: `read(2)` and `write(2)` of an object without them fail with EINVAL
(`vfs_read`), and truncation is ignored as the special files of `/proc` and `/sys` ignore it, so that a shell's `>`
works on a file that only answers writes. The open's `O_TRUNC` was planned in the context and is not there: the guest
never sends it ([The guest's side](#the-guests-side-unchanged)).

`LinuxErrno` gains `ESTALE` (116). `FileSystemException` stays apart from `DeviceException`, as the two APIs are:
they share `LinuxErrno`, not a base class, and the 9p server maps only its own.

In `Rulidot`:

```csharp
public sealed partial class LinuxMachine
{
    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at <paramref name="guestPath"/> in the guest (9P2000.L over vsock, as
    /// MountAsync of a host directory). Read-only answers every change with EROFS before the file system sees it.
    /// </summary>
    public Task<GuestMount> MountAsync(ManagedFileSystem fileSystem, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default);
}

public sealed class GuestMount
{
    /// <summary>The host directory; null for a managed file system.</summary>
    public string? HostPath { get; }
    /// <summary>The managed file system; null for a host directory.</summary>
    public ManagedFileSystem? FileSystem { get; }
    // GuestPath, ReadOnly, Statistics, UnmountAsync, DisposeAsync as now
}
```

`HostPath` becoming nullable changes no binary and only adds warnings to callers that dereference it; the package is
0.1.

In `Rulidot.Host`, for a restore ([Snapshots](#snapshots)):

```csharp
public sealed record HostMount(string HostDirectory, string GuestPath, bool ReadOnly = false)
{
    /// <summary>The mount at guestPath continues on fileSystem (HostDirectory is then empty).</summary>
    public HostMount(ManagedFileSystem fileSystem, string guestPath, bool readOnly = false);
    public ManagedFileSystem? FileSystem { get; init; }
}

public sealed record MountSnapshot(string GuestPath, string HostDirectory, bool ReadOnly)
{
    /// <summary>A ManagedFileSystem's mount (it has no HostDirectory).</summary>
    public bool IsManaged { get; }
}
```

### Helpers

```csharp
/// <summary>A file system in memory that the host fills and reads and the guest reads and changes.</summary>
public sealed class ManagedFileTree : ManagedFileSystem
{
    // The host's side: paths from the tree's root, parents made, nothing reported
    public void WriteFile(string path, string text, UnixFileMode? mode = null);            // UTF-8, 0644
    public void WriteFile(string path, ReadOnlySpan<byte> data, UnixFileMode? mode = null);
    public void WriteFile(string path, Func<string> compute, UnixFileMode? mode = null);   // computed, 0444
    public void WriteFile(string path, Func<byte[]> compute, UnixFileMode? mode = null);
    public void AddFile(string path, Func<ManagedFileOpenContext, ManagedFile> open, UnixFileMode? mode = null);
    public void AddFile(string path, Func<ManagedFileOpenContext, CancellationToken, ValueTask<ManagedFile>> open, UnixFileMode? mode = null);
    public byte[] ReadFile(string path);
    public string ReadText(string path);
    public void CreateDirectory(string path, UnixFileMode? mode = null);                  // mkdir -p
    public void CreateSymbolicLink(string path, string target);
    public bool Delete(string path, bool recursive = false);
    public void Move(string from, string to);
    public IReadOnlyList<string> GetNames(string path = "/");
    public ManagedFileInfo? GetInfo(string path);
    public bool Exists(string path);

    /// <summary>What the guest changed (Created, Written, Truncated, AttributesChanged, DirectoryCreated, SymbolicLinkCreated, Deleted, Renamed).</summary>
    public event EventHandler<ManagedFileTreeChange>? Changed;
}

public sealed record ManagedFileTreeChange(ManagedFileTreeChangeKind Kind, string Path)
{
    public string? NewPath { get; init; }      // Renamed
    public string? LinkTarget { get; init; }   // SymbolicLinkCreated
}
```

- **A tree in memory** (upstream's `MemoryFs` and its plain object trees, which C# writes as calls). Its files are
  of three kinds. A file of bytes is the guest's to read and write, and has a version that changes with its data, so
  the guest caches it as it does a host file. A computed file is evaluated once per open, and the open file serves
  that result; it says it is empty by path, as the files of /proc do (upstream evaluates it for a stat; here a stat
  costs nothing, and the open file's fstat gives the size of what it serves), and it is read-only for the guest
  (EACCES). A file the application opens is whatever its `ManagedFile` does: an exchange, a stream, a sink. Neither of
  the last two has a version, so each of the guest's reads reaches it. Every guest method completes synchronously
  (the open of a file added with an asynchronous open awaits it), so a tree is served on the connection's reader as
  a host directory is.
- The host's write of a path that is a file keeps that file (its inode number and the guest's open files) and gives
  it the new content; an open file keeps its file after the path is renamed or deleted; `O_APPEND` writes at the end
  the tree has, which may be ahead of the guest's idea of it. Names are owned by 1000:1000, as upstream's
  (`FS_DEFAULT_OWNER`); the guest's chown changes them.
- **`Changed`** reports what the guest did, on the thread of its request after the change and outside the tree's
  lock; the host's own changes are not reported, and an exception from a handler is ignored.
- **`FromBytes`** serves bytes at an offset (0 past their end). **`FromPipe`** is `ManagedDevice.FromPipe` for a file:
  offsets are ignored, a read waits for output and returns what has been flushed, a write is taken whole and the next
  waits while the input is past its pause threshold. The end of the file is `serve` returning; an exception from it
  is the next read's error. When the guest closes the file its input is completed (after what was written) and its
  token cancelled, so an application that wants all of a sink's input reads it without the token.

### Errors

| The handler | The guest's call |
|---|---|
| returns | the value |
| throws `FileSystemException(e)` | fails with `e` (1 to 511; another is `EIO`, logged) |
| throws `FileNotFoundException`, `DirectoryNotFoundException` | `ENOENT` |
| throws `UnauthorizedAccessException` | `EACCES` |
| throws another `IOException` | its errno as `Errno.Of` maps host errors now (Windows codes, Linux errno), else `EIO` |
| throws `NotSupportedException` | `EOPNOTSUPP` |
| throws `TimeoutException` | `ETIMEDOUT` |
| throws `OperationCanceledException` after its token was cancelled | nothing: the guest was answered (Rflush) already |
| throws anything else | `EIO` (and the exception is logged with the mount and the request) |
| a read returns more than asked, a write more than given | `EIO` (logged) |

### Rules

- Handlers run on the thread that reads the connection until they first wait; a handler that completes
  synchronously is answered there (no thread hop). One that blocks a thread holds back the requests read after it
  on that mount, as a host directory's slow disk does now; one that awaits does not.
- A file system may serve several mounts at once (in one machine or several): its methods are then called from
  each mount's requests, concurrently.
- A `Memory<byte>` a read gets and a `ReadOnlyMemory<byte>` a write gets are valid until the call returns.
- An object opened after its request was flushed (`OpenAsync` or `CreateAsync` returning late) is disposed at once.
- A setattr's times "now" that come with a size change (the guest's `truncate(2)`, `ftruncate(2)` and `O_TRUNC`
  send them) are the change's own and are not passed on: a file system's write time follows its data. A time given
  (`utimensat(2)` with times), or "now" alone (`touch`), reaches `SetInfoAsync`.
- The application owns the file system's lifetime: nothing disposes it when the last mount goes.
- There is no deadline on a handler: a guest caller waits until the handler answers, the caller is killed, or the
  mount goes away. A handler that wants one applies it itself (the open questions have an option).

## The host's side (Rulidot.Host)

### The back end

`IP9FileSystem`, `IP9File`, `P9Attr` and `P9FileType` go; `P9Server` speaks `ManagedFileSystem` and `ManagedFile`.
`HostDirectoryFileSystem` derives from `ManagedFileSystem` and keeps its synchronous host calls, returning completed
`ValueTask`s; it gives each file a version from its modification time and size, as `QidOf` does now, so host files
stay cached. `Errno.Of` maps `FileSystemException` in place of `P9Exception`. It stays internal: an application
mounts a host directory through `MountAsync(string, ...)`, and nothing yet needs it as a base or a building block
(an overlay of computed entries over a directory could be such a use, when one comes).

The server's qid for a file: version 0 when its `Version` is null or 0 (direct I/O in the guest), else the version;
the path `InodeNumber` when given, else the hash of the path as now. Directories and links keep a version from their
times, as now (the guest's direct I/O decision is for regular files).

### Requests

Upstream's model (`js/core/9p.ts`: the window, `PathGate`, the ordered chain of a fid), with C#'s tokens:

- **The reader** of a connection parses frames as now. Tversion and the first Tattach are answered at once. Every
  other request becomes a `Pending` (its tag, its frame, a `CancellationTokenSource`) and starts if fewer than
  **64** run; else it waits in arrival order, up to **256** waiting, past which the reader stops reading and the
  guest's vsock credit stops its sends. A Tflush is never queued: it is handled when it is read. The sizes are
  fixed: a handler that waits holds a running slot, so 64 reads held at once on one mount make the next requests
  of that mount wait (a Tflush still passes and frees a slot); other mounts have their own connections. Once 256
  wait as well, the reader reads nothing, a Tflush included, until a handler returns: a guest whose callers hold
  more than 320 requests of one mount at once waits on the host's handlers.
- **Running** a request calls the session's handler, which returns a `ValueTask<byte[]?>` (the reply). Completed
  synchronously, the reply is written at once (the path host directories take, with no allocation more than now).
  Otherwise the reader goes on, and the continuation writes the reply (unless the request was flushed), frees the
  slot and starts the next one waiting. `VsockConnection.WriteAsync` queues a whole frame under the host's lock, so
  replies from several threads never interleave.
- **Tflush(oldtag)**: a waiting request is dropped; a running one is marked dead, its token cancelled, and Rflush
  sent at once; its reply, when the handler ends, is dropped (the Linux client forgets the old tag after Rflush, and
  may reuse it). An unknown tag gets Rflush too.
- **The session's state** (fids, the gate) is under one lock, held to read and change it and never across a
  handler's await. A request that resolves a path takes the gate: removes and renames (Tremove, Tunlinkat, Trename,
  Trenameat) alone, the others shared, in arrival order, so no request resolves a name while the guest swaps it and
  the ESTALE marking of fids (`Invalidate`, `Renamed`) stays sound. Reads and writes of open files do not take it.
- **One fid's changes in order.** Twrite, a Tsetattr of the size on an open file, Tfsync and Tclunk through one
  fid run after the earlier ones of that fid (a chain per fid), in the order they start: those the reader starts
  keep the order they arrived in, and two that waited for the window, which the guest sent by calls made at once,
  may start in either order. Treads run as they come.
- **Short reads.** An open file remembers whether its open's qid.version was 0 (the guest reads it without its page
  cache). After a read of it that returned fewer bytes than asked, but some, the next Tread of the fid at the offset
  after them, for no more than the rest, is the client's ask for the rest ([The guest's side](#the-guests-side-unchanged)):
  it is answered with 0 at once, without the file. Any other read clears that.
- **Lifetimes.** A clunked fid's file is disposed once its calls in flight have returned (a read flushed before the
  clunk may still be running). A second Tversion, the end of the connection, or `P9Server.Remove` cancels every
  running request and disposes every file the same way.
- **Statistics** (`GuestMount.Statistics`) count as now; `HostProfile` times a request from its start to its reply.

### Snapshots

As upstream's: a mount of a managed file system is saved and restored as a host directory's is, and the file system
is the application's to give again, with what it keeps ("a `MemoryFs` passed again keeps the guest's changes; a new
one has its own content").

- **Taking one.** `SnapshotBlocker` refuses a session with requests running or waiting ("a request in flight"); the
  connection's handled byte count is the bytes of the requests answered or dropped, which equals what the connection
  received exactly when nothing is in flight. A guest task waiting for a 9p answer does not park either, so a read
  the host holds fails a snapshot at the park first (its task did not park). The snapshot keeps the mount as a host
  directory's (`MountSnapshot`, with an empty `HostDirectory`: `IsManaged`), and each fid's user (Tattach's
  n_uname) and, for an open file, how it was opened (a file the guest unlinked while open too, whose calls then
  answer ESTALE), `O_APPEND` and whether the guest reads it without its page cache: a restored session needs them to
  open the file again as it was opened, and to answer the guest's short reads as before.
- **Restoring one.** `RestoreMounts` gives a file system for each saved mount, by guest path and read-only as it
  was: a host directory (`new HostMount(directory, guestPath)`) or a `ManagedFileSystem` (`new HostMount(fileSystem,
  guestPath)`), either for either kind of saved mount. Without one the restore is refused ("the snapshot has a
  ManagedFileSystem mounted at /srv/tree, which this machine is not given"). The CLI can give only directories, and
  says so for a managed mount.
- **Open files** are opened again on it by path, before the kernel runs, as the user and with the access they were
  opened with (`O_TRUNC` aside); one that is gone, no longer a file, fails to open, or was unlinked by the guest
  while open answers ESTALE. An open that does not complete at once (an asynchronous `OpenAsync`) goes on while the
  kernel runs, and the file's calls wait for it. What a `ManagedFile` held (a position of its own, data not yet
  read) is not in the snapshot: the restored file starts from its open, at the guest's offsets.

### Host commands

`HostCommandContext.TryGetHostPath` takes the deepest mount as now; when that is a managed file system, the path has
no host path (false). A managed mount inside a host directory's mount hides that part of it.

## Robustness and security

The guest is the untrusted side. The server checks every name before a file system sees it (UTF-8, no "/", no NUL,
no "." or "..", 255 bytes: EILSEQ, EINVAL, ENAMETOOLONG) and builds the path itself, so a file system only sees
paths below its root. Read-only mounts refuse changes before the file system is called. A handler can hang or fail
only its own mount's requests; nothing a handler or the guest does stops the machine. The memory a connection
holds is bounded by the window: 64 running and 256 waiting requests of at most 128 KiB each.

## Performance

A host directory's requests complete synchronously and keep the inline path: the cost added is the session lock and
the check that the `ValueTask` completed. An awaited handler costs a continuation on the thread pool and the reply's
write from there. Replies are written in pooled buffers, and a read's data goes into its reply's buffer directly.

Measured (Windows, x64; the base shell from `Rulidot.Cli --distro none`, a read-only host directory, the guest's
caches dropped before each step; three of each, in two runs alternating with the build before):

| | before | after |
|---|---|---|
| `cat` of a 64 MiB file | 0.19 to 0.24 s | 0.14 to 0.17 s |
| `cat` of 2000 files of 4 KiB in 20 directories | 5.0 to 6.0 s | 5.0 to 5.6 s |
| `ls -lR` of them | 3.0 to 3.1 s | 2.5 to 3.2 s |

The same files in a `ManagedFileTree` and in a host directory, both mounted read-only in one machine (Windows, x64,
Release; the base shell, 256 MiB; the guest's caches dropped before each step, which the host timed; three of each,
alternating; the guest read the same bytes from both):

| | host directory | `ManagedFileTree` |
|---|---|---|
| `cat` of a 64 MiB file | 0.10 to 0.15 s | 0.08 to 0.13 s |
| `cat` of 2000 files of 4 KiB in 20 directories | 3.1 to 3.6 s | 0.16 to 0.18 s |
| `ls -lR` of them | 1.1 to 1.2 s | 0.06 to 0.07 s |

The guest and the 9p round trips are the small part: the tree answers each request from memory, synchronously on
the connection's reader, and the host directory's requests are file system calls of Windows (each also checks every
directory on its path for a link), about 0.1 ms each for the 20,000 requests of these steps. A large file's reads
are the guest copying 128 KiB at a time in both.

The .NET SDK numbers of [dotnet-guest-performance.md](dotnet-guest-performance.md) were not measured again (the SDK,
which `eng/fetch-guest-sdk.sh` fetches, was not where this was built).

## Testing

- **Unit tests** (`tests/Rulidot.Host.Test`): a 9p client over a fake guest of `VsockHost` (as `VsockHostTests`'
  `FakeGuest`) against `P9Server` with test file systems: requests answered out of order; a held read that does not
  hold back a walk, a getattr or a read of another file; Tflush of a running read (token cancelled, Rflush at once,
  the late reply dropped) and of a waiting one; a file opened after its request was flushed, disposed; a remove that
  waits for the path requests before it and holds back those after it; writes of one fid in order; dispose after the
  calls in flight; the window full (the 257th waiting request stops the reader, which resumes); qid.version 0 for a
  file without a version; the rest of a short read answered without the file (and asked of a cached one); errors as
  in the table. `HostDirectoryFileSystemTests` stay, on the new methods. `ManagedFileTreeTests`: the host's side of a
  tree (parents made, a write that keeps the file, moves and deletes), the guest's (holes and truncation filled with
  zeros, `O_APPEND` at the tree's end, the rules of rename and delete, an open file that outlives its name, the
  changes reported), computed files (once per open, empty and uncached by path, read-only), files the application
  opens (synchronously and awaited); `FromBytes`; `FromPipe` as an exchange (the answer to the next read, all of the
  input at the close, a cancelled read) and as a stream (its end, EPIPE after it, its error, the token at the
  close). The snapshot format with a managed mount's fids (user, `O_APPEND`, direct).
- **Integration tests** (`tests/Rulidot.Test`): a managed file system in the guest: `ls` of a listing that changes,
  `cat` of a computed file with size 0, `stat` of mode and owner, a write and a read through one descriptor (`exec
  3<>`), a read the host holds while another shell lists the mount, `timeout` killing a held read (the token
  cancelled), EROFS from a read-only mount, one file system in two mounts. A `ManagedFileTree` in the guest: files of
  the host and their change seen within a second, a computed file at each `cat`, an exchange over `FromPipe` read with
  `head -n 1` (one `read(2)`), `mkdir`, `>`, `>>`, `mv`, `ln -s` reported to the host, a write to a computed file
  refused; a file without a version that gives its size read up to it (`cat`, `dd bs=64 count=1`). Snapshots: a
  quiet managed mount saved, a held read failing one; a tree's mount restored with a file of bytes and a file opened
  asynchronously held open by the shell (both read on from where they were), refused without
  the file system, and the host's and guest's changes there after it. The host directory tests as they are.

## Milestones

1. **The server and the API** (done). The concurrent server; `ManagedFileSystem` and its types; `HostDirectoryFileSystem`
   on them; `MountAsync` of a managed file system, `GuestMount.FileSystem`; snapshots refused; `TryGetHostPath`;
   the tests (`P9ServerTests`, `ManagedFileSystemTests`); [architecture.md](architecture.md) (Host directories: the
   departure from upstream's window goes) and the Public API list.
2. **Helpers and a sample** (done). A tree in memory (`ManagedFileTree`: files of bytes and text, computed files,
   files the application opens, directories and links, as upstream's plain object trees and `MemoryFs`),
   `ManagedFile.FromBytes`, `FromPipe` (an exchange or a stream over `System.IO.Pipelines`, as
   `ManagedDevice.FromPipe`); the server's answer to the rest of a short read, which an exchange needed; the sample
   `samples/Rulidot.Samples.FileSystems` with the issue's shapes (a tree with an exchange and a live log, a cache
   listed as directories and serialized at each read, a wormhole between two machines over a `Channel<T>`); the
   measurements of [Performance](#performance), but the .NET SDK's.
3. **Snapshots** (done) as upstream's: a quiet managed mount saved, `RestoreMounts` given a `ManagedFileSystem`
   (`HostMount(fileSystem, guestPath)`) for a guest path, the session restored on it and its files opened again by
   path, as their users, without blocking the start on an asynchronous open (what they held is the file system's to
   keep).

## Open questions

- **A deadline per request.** Upstream answers a handler that does not settle within 30 s with ETIMEDOUT (0 for
  never). The design has none, since endless reads are the point and a guest caller can be killed; a mount option
  (`RequestTimeout`, cancelling the token and answering ETIMEDOUT) would be cheap to add.
- **Device nodes in a tree.** v9fs makes a special inode from a getattr's mode and rdev, and kw9p mounts without
  `nodev`: a file that says it is the character device of a managed device's node would be opened by rlcdev, with
  readiness and ioctl. Not tried.
- **A tree of objects** (a lookup returning an object for each name) on top of the paths, as a helper.

Settled: the types are in `Rulidot.Devices`, beside the managed devices'; `FileSystemException` and
`DeviceException` stay apart; the host directory back end stays internal until something needs it; the window keeps
its fixed sizes (64 running, 256 waiting).
