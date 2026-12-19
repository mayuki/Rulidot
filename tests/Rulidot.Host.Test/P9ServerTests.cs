using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>
/// The 9p server's requests against a scripted 9P2000.L client on a fake guest's vsock: requests answered as they
/// finish, Tflush, the window, the path gate, one fid's order, files' lifetimes, errors and the guest's caching.
/// </summary>
public sealed class P9ServerTests : IDisposable
{
    private const byte Rlerror = 7, Tlopen = 12, Tlcreate = 14, Tgetattr = 24, Tsetattr = 26, Treaddir = 40, Tunlinkat = 76,
        Tversion = 100, Tattach = 104, Tflush = 108, Twalk = 110, Tread = 116, Twrite = 118, Tclunk = 120;
    private const uint ORdOnly = 0, OWrOnly = 1, ORdWr = 2;
    private const uint Root = 0;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    private readonly ConcurrentQueue<string> _log = new();
    private readonly Guest _guest = new();
    private readonly TestFileSystem _fs = new();
    private readonly P9Server _server;

    public P9ServerTests()
    {
        _server = new P9Server(_guest.Host, _log.Enqueue);
    }

    public void Dispose()
    {
        _fs.HeldRead.TrySetResult();
        _server.Dispose();
    }

    /// <summary>Connects, agrees on the version and attaches fid 0 to the root of a new export of the test file system.</summary>
    private void Mount(bool readOnly = false) => Mount(_fs, readOnly);

    /// <summary>Connects, agrees on the version and attaches fid 0 to the root of a new export of <paramref name="fs"/>.</summary>
    private void Mount(ManagedFileSystem fs, bool readOnly = false, string? guestPath = null)
    {
        var export = _server.Add(fs, readOnly, guestPath);
        _guest.Connect();
        _guest.Send(Message(Tversion, 0xFFFF).U32(131072).Str("9P2000.L"));
        Assert.Equal("9P2000.L", _guest.Expect(Tversion, 0xFFFF).Skip(4).Str());
        _guest.Send(Message(Tattach, 1).U32(Root).U32(uint.MaxValue).Str("root").Str(export.Name).U32(0));
        _guest.Expect(Tattach, 1);
    }

    /// <summary>Walks the root to <paramref name="name"/> as <paramref name="fid"/> and opens it.</summary>
    private Body Open(uint fid, string name, uint flags = ORdOnly)
    {
        _guest.Send(Message(Twalk, 2).U32(Root).U32(fid).U16(1).Str(name));
        _guest.Expect(Twalk, 2);
        _guest.Send(Message(Tlopen, 3).U32(fid).U32(flags));
        return _guest.Expect(Tlopen, 3);
    }

    private static Builder Read(ushort tag, uint fid, ulong offset = 0, uint count = 4096) => Message(Tread, tag).U32(fid).U64(offset).U32(count);

    private static Builder Write(ushort tag, uint fid, string data, ulong offset = 0)
        => Message(Twrite, tag).U32(fid).U64(offset).U32((uint)Encoding.UTF8.GetByteCount(data)).Bytes(Encoding.UTF8.GetBytes(data));

    private static Builder Getattr(ushort tag, uint fid) => Message(Tgetattr, tag).U32(fid).U64(0x7FF);

    private static Builder Flush(ushort tag, ushort old) => Message(Tflush, tag).U16(old);

    /// <summary>A Rreaddir's entries: each one's qid.path, offset and name.</summary>
    private static List<(ulong Path, ulong Offset, string Name)> EntriesOf(Body readdir)
    {
        int length = (int)readdir.U32();
        var entries = new List<(ulong, ulong, string)>();
        for (int at = 0; at < length;)
        {
            readdir.Skip(1 + 4);
            ulong path = readdir.U64(), offset = readdir.U64();
            readdir.Skip(1);
            string name = readdir.Str();
            entries.Add((path, offset, name));
            at += 13 + 8 + 1 + 2 + Encoding.UTF8.GetByteCount(name);
        }
        return entries;
    }

    /// <summary>Reads the listing of <paramref name="fid"/> on from <paramref name="offset"/>, an entry or so per reply, to its end.</summary>
    private static List<(ulong Path, ulong Offset, string Name)> ListFrom(Guest guest, uint fid, ulong offset)
    {
        var all = new List<(ulong, ulong, string)>();
        while (true)
        {
            guest.Send(Message(Treaddir, 30).U32(fid).U64(offset).U32(40));
            var entries = EntriesOf(guest.Expect(Treaddir, 30));
            if (entries.Count == 0) return all;
            all.AddRange(entries);
            offset = entries[^1].Offset;
        }
    }

    /// <summary>The qid.path of the file a walk from the root to <paramref name="name"/> reaches.</summary>
    private ulong WalkedPath(string name)
    {
        _guest.Send(Message(Twalk, 31).U32(Root).U32(20).U16(1).Str(name));
        return _guest.Expect(Twalk, 31).Skip(2 + 1 + 4).U64();
    }

    private static string DataOf(Body read)
    {
        int n = (int)read.U32();
        return Encoding.UTF8.GetString(read.Bytes(n));
    }

    private static void WaitFor(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"timed out waiting for {what}");
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void AHeldReadDoesNotHoldBackOtherRequests()
    {
        Mount();
        Open(1, "held");
        Open(2, "quick");
        _guest.Send(Read(10, 1));
        _guest.Send(Read(11, 2));
        Assert.Equal("quick", DataOf(_guest.Expect(Tread, 11)));
        _guest.Send(Getattr(12, Root));
        _guest.Expect(Tgetattr, 12);
        _guest.Send(Message(Twalk, 13).U32(Root).U32(3).U16(1).Str("quick"));
        _guest.Expect(Twalk, 13);
        _guest.Nothing();

        _fs.HeldRead.SetResult();
        Assert.Equal("late", DataOf(_guest.Expect(Tread, 10)));
    }

    [Fact]
    public void AFlushCancelsARunningRequest()
    {
        Mount();
        Open(1, "held");
        _guest.Send(Read(10, 1));
        _guest.Nothing();
        _guest.Send(Flush(11, 10));
        _guest.Expect(Tflush, 11);
        WaitFor(() => _fs.Events.Contains("read cancelled"), "the read's token");
        _guest.Nothing(); // its reply is dropped

        // The tag is free again
        Open(2, "quick");
        _guest.Send(Read(10, 2));
        Assert.Equal("quick", DataOf(_guest.Expect(Tread, 10)));
        Assert.Equal(0, _guest.Host.Statistics.Violations);
    }

    [Fact]
    public void AFileOpenedAfterItsRequestWasFlushedIsDisposed()
    {
        Mount();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fs.BeforeOpen = _ => opening.Task; // ignores the token: the open returns late
        _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str("held"));
        _guest.Expect(Twalk, 2);
        _guest.Send(Message(Tlopen, 20).U32(1).U32(ORdOnly));
        _guest.Send(Flush(21, 20));
        _guest.Expect(Tflush, 21);
        opening.SetResult();
        WaitFor(() => _fs.Events.Contains("dispose /held"), "the late file's disposal");
        _guest.Nothing();

        // The fid did not get it: a read finds no open file
        _guest.Send(Read(22, 1));
        Assert.Equal(LinuxErrno.EBADF, _guest.ExpectError(22));
    }

    [Fact]
    public void ARemoveWaitsForThePathRequestsBeforeItAndHoldsBackThoseAfter()
    {
        Mount();
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fs.BeforeInfo = path => path == "/quick" ? lookup.Task : Task.CompletedTask;
        _guest.Send(Message(Twalk, 30).U32(Root).U32(3).U16(1).Str("quick"));
        _guest.Send(Message(Tunlinkat, 31).U32(Root).Str("plain").U32(0));
        _guest.Send(Getattr(32, Root));
        _guest.Nothing();
        Assert.DoesNotContain("delete /plain", _fs.Events);

        lookup.SetResult();
        // Each leaves the gate before its reply is sent: the replies may come in any order, the calls may not
        Assert.Equal([30, 31, 32], _guest.Collect(3).Select(r => (int)r.Tag).Order());
        var events = _fs.Events.ToList();
        Assert.True(events.IndexOf("info /quick") < events.IndexOf("delete /plain"));
        Assert.True(events.IndexOf("delete /plain") < events.LastIndexOf("info /"));
    }

    [Fact]
    public void WritesThroughOneFidRunInOrder()
    {
        Mount();
        Open(1, "plain", ORdWr);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fs.BeforeWrite = text => text == "1" ? first.Task : Task.CompletedTask;
        _guest.Send(Write(40, 1, "1"));
        _guest.Send(Write(41, 1, "2", offset: 1));
        _guest.Send(Read(42, 1)); // reads are not ordered
        Assert.Equal("", DataOf(_guest.Expect(Tread, 42)));
        _guest.Nothing();
        Assert.DoesNotContain("write 2 start", _fs.Events);

        first.SetResult();
        var writes = _guest.Collect(2);
        Assert.Equal([40, 41], writes.Select(r => (int)r.Tag).Order());
        Assert.All(writes, w => Assert.Equal(((byte)(Twrite + 1), 1u), (w.Type, w.U32())));
        Assert.Equal(["write 1 start", "write 1 end", "write 2 start", "write 2 end"], _fs.Events.Where(e => e.StartsWith("write", StringComparison.Ordinal)));
        _guest.Send(Read(43, 1));
        Assert.Equal("12", DataOf(_guest.Expect(Tread, 43)));
    }

    [Fact]
    public void AClunkedFileIsDisposedAfterTheCallsUsingIt()
    {
        Mount();
        Open(1, "held");
        _guest.Send(Read(50, 1));
        _guest.Nothing();
        _guest.Send(Message(Tclunk, 51).U32(1));
        _guest.Expect(Tclunk, 51);
        Assert.DoesNotContain("dispose /held", _fs.Events);

        _fs.HeldRead.SetResult();
        _guest.Expect(Tread, 50);
        WaitFor(() => _fs.Events.Contains("dispose /held"), "the file's disposal");

        // Without a call in flight the clunk is answered once the file is disposed
        Open(2, "quick");
        _guest.Send(Message(Tclunk, 52).U32(2));
        _guest.Expect(Tclunk, 52);
        Assert.Contains("dispose /quick", _fs.Events);
    }

    [Fact]
    public void TheWindowHoldsBackTheRequestsPastIt()
    {
        Mount();
        Open(1, "held");
        for (int i = 0; i < P9Server.Window; i++) _guest.Send(Read((ushort)(100 + i), 1));
        _guest.Send(Getattr(200, Root));
        _guest.Nothing(); // waits for a slot

        // A waiting request is dropped by its flush, and never runs
        _guest.Send(Flush(201, 200));
        _guest.Expect(Tflush, 201);
        _guest.Send(Getattr(202, Root));
        _guest.Nothing();

        _fs.HeldRead.SetResult();
        var replies = _guest.Collect(P9Server.Window + 1);
        Assert.Equal(P9Server.Window, replies.Count(r => r.Type == Tread + 1));
        Assert.Contains(replies, r => r.Type == Tgetattr + 1 && r.Tag == 202);
        Assert.DoesNotContain(replies, r => r.Tag == 200);
        _guest.Nothing();
    }

    [Fact]
    public void AFileWithoutAVersionIsReadWithoutTheGuestsCache()
    {
        Mount();
        // qid: type[1] version[4] path[8]
        _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str("quick"));
        var walk = _guest.Expect(Twalk, 2);
        Assert.Equal(1, walk.U16());
        Assert.Equal((0, 0u), (walk.U8(), walk.U32()));
        var lopen = Open(2, "quick");
        Assert.Equal((0, 0u), (lopen.U8(), lopen.U32()));
        var versioned = Open(3, "versioned");
        Assert.Equal((0, 5u), (versioned.U8(), versioned.U32()));

        // The defaults: a regular file 0644 of 1000:1000, its size as given
        _guest.Send(Getattr(4, 1));
        var a = _guest.Expect(Tgetattr, 4).Skip(8 + 13);
        Assert.Equal((0x81A4u, 1000u, 1000u), (a.U32(), a.U32(), a.U32()));
        Assert.Equal((1ul, 0ul, 0ul), (a.U64(), a.U64(), a.U64()));
    }

    [Fact]
    public void HandlersErrorsBecomeTheGuestsErrno()
    {
        Mount();
        _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str("missing"));
        Assert.Equal(LinuxErrno.ENOENT, _guest.ExpectError(2));
        foreach (var (name, errno) in new[] { ("denied", LinuxErrno.EACCES), ("unsupported", LinuxErrno.EOPNOTSUPP), ("broken", LinuxErrno.EIO) })
        {
            _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str(name));
            _guest.Expect(Twalk, 2);
            _guest.Send(Message(Tlopen, 3).U32(1).U32(ORdOnly));
            Assert.Equal(errno, _guest.ExpectError(3));
        }
        Assert.Contains(_log, l => l.Contains("lopen", StringComparison.Ordinal) && l.Contains("a bug", StringComparison.Ordinal));

        // A read that says it read more than it was given
        Open(2, "overread");
        _guest.Send(Read(4, 2, count: 16));
        Assert.Equal(LinuxErrno.EIO, _guest.ExpectError(4));
        Assert.Contains(_log, l => l.Contains("returned 17", StringComparison.Ordinal));
    }

    [Fact]
    public void ATruncatingOpenIsTheFilesAndOtherChangesAreReadOnly()
    {
        Mount();
        Open(1, "plain", OWrOnly);
        // What the guest sends for open(O_TRUNC): the size and the times "now" (ATTR_SIZE | ATTR_MTIME | ATTR_CTIME)
        _guest.Send(Message(Tsetattr, 5).U32(1).U32(8 | 32 | 64).U32(0).U32(0).U32(0).U64(0).U64(0).U64(0).U64(0).U64(0));
        _guest.Expect(Tsetattr, 5);
        Assert.Contains("truncate 0", _fs.Events);

        // touch: a change of the file system's, which does not take changes
        _guest.Send(Message(Tsetattr, 6).U32(1).U32(16 | 32 | 64).U32(0).U32(0).U32(0).U64(0).U64(0).U64(0).U64(0).U64(0));
        Assert.Equal(LinuxErrno.EROFS, _guest.ExpectError(6));
        _guest.Send(Message(Tlcreate, 7).U32(Root).Str("new").U32(OWrOnly | 0x40).U32(0x1A4).U32(0));
        Assert.Equal(LinuxErrno.EROFS, _guest.ExpectError(7));
    }

    [Fact]
    public void AReadOnlyMountRefusesChangesBeforeTheFileSystem()
    {
        Mount(readOnly: true);
        _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str("plain"));
        _guest.Expect(Twalk, 2);
        _guest.Send(Message(Tlopen, 3).U32(1).U32(OWrOnly));
        Assert.Equal(LinuxErrno.EROFS, _guest.ExpectError(3));
        Assert.DoesNotContain(_fs.Events, e => e.StartsWith("open", StringComparison.Ordinal));
        _guest.Send(Message(Tunlinkat, 4).U32(Root).Str("plain").U32(0));
        Assert.Equal(LinuxErrno.EROFS, _guest.ExpectError(4));
    }

    [Fact]
    public void AListingLeavesOutNamesTheGuestCannotUse()
    {
        Mount();
        _guest.Send(Message(Tlopen, 2).U32(Root).U32(ORdOnly));
        _guest.Expect(Tlopen, 2);
        _guest.Send(Message(Treaddir, 3).U32(Root).U64(0).U32(8192));
        var r = _guest.Expect(Treaddir, 3);
        int length = (int)r.U32();
        var names = new List<string>();
        for (int at = 0; at < length;)
        {
            r.Skip(13 + 8 + 1);
            string name = r.Str();
            names.Add(name);
            at += 13 + 8 + 1 + 2 + Encoding.UTF8.GetByteCount(name);
        }
        Assert.Equal([".", "..", "quick", "plain", "dir"], names);
    }

    /// <summary>
    /// A listing is read on in pieces at the offsets its replies give, "." and ".." first, and an entry's qid.path is
    /// the one a walk to its name gives: made from the path where the file system gives no inode numbers (the test
    /// file system, whose listing has names the guest cannot use), its own where it does (a tree, whose listing the
    /// server keeps as the tree gave it). Those of "." and ".." are made from the path.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListingIsReadOnInPiecesWithTheQidsOfWalks(bool tree)
    {
        ManagedFileTree? files = null;
        if (tree)
        {
            files = new ManagedFileTree();
            files.WriteFile("/quick", "q");
            files.WriteFile("/plain", "p");
            files.CreateDirectory("/dir");
        }
        Mount(files ?? (ManagedFileSystem)_fs);
        _guest.Send(Getattr(2, Root));
        ulong root = _guest.Expect(Tgetattr, 2).Skip(8 + 1 + 4).U64();
        _guest.Send(Message(Tlopen, 3).U32(Root).U32(ORdOnly));
        _guest.Expect(Tlopen, 3);

        var entries = ListFrom(_guest, Root, 0);
        Assert.Equal([".", "..", "quick", "plain", "dir"], entries.Select(e => e.Name));
        Assert.Equal(Enumerable.Range(1, entries.Count).Select(i => (ulong)i), entries.Select(e => e.Offset));
        foreach (var (path, _, name) in entries.Skip(2)) Assert.Equal(WalkedPath(name), path);
        // "." and ".." (the root's parent is the root) are made from the path whatever the file system gives
        Assert.Equal(entries[0].Path, entries[1].Path);
        if (!tree) Assert.Equal(root, entries[0].Path);
    }

    /// <summary>
    /// A snapshot taken while a listing is read keeps the listing (with "." and "..", as a snapshot always has): the
    /// restored server goes on from the guest's offset.
    /// </summary>
    [Fact]
    public void AListingBeingReadGoesOnAfterARestore()
    {
        var files = new ManagedFileTree();
        foreach (var name in new[] { "a", "b", "c", "d" }) files.WriteFile("/" + name, name);
        Mount(files, guestPath: "/mnt/files");
        _guest.Send(Message(Tlopen, 2).U32(Root).U32(ORdOnly));
        _guest.Expect(Tlopen, 2);
        var read = new List<string>();
        ulong offset = 0;
        while (read.Count < 3)
        {
            _guest.Send(Message(Treaddir, 3).U32(Root).U64(offset).U32(40));
            var entry = Assert.Single(EntriesOf(_guest.Expect(Treaddir, 3)));
            read.Add(entry.Name);
            offset = entry.Offset;
        }
        Assert.Equal([".", "..", "a"], read);
        WaitFor(() => _server.SnapshotBlocker() is null, "a quiet session");
        var saved = Assert.Single(_server.Save());
        Assert.Equal([".", "..", "a", "b", "c", "d"], saved.Fids.Single(f => f.Fid == Root).Listing!.Select(e => e.Name));

        // The files change after the snapshot: the listing is the one the guest was reading
        files.WriteFile("/e", "e");
        var guest = new Guest();
        using var server = new P9Server(guest.Host, _log.Enqueue);
        server.Restore(saved, files, guest.Host.Adopt(saved.Connection));
        Assert.Equal(["b", "c", "d"], ListFrom(guest, Root, offset).Select(e => e.Name));
    }

    /// <summary>A walk ends at the first name that is not there: none found is ENOENT, else the qids found (and no new fid).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWalkEndsAtTheFirstNameThatIsNotThere(bool tree)
    {
        ManagedFileTree? files = null;
        if (tree)
        {
            files = new ManagedFileTree();
            files.CreateDirectory("/dir");
        }
        Mount(files ?? (ManagedFileSystem)_fs);
        _guest.Send(Message(Twalk, 2).U32(Root).U32(1).U16(1).Str("missing"));
        Assert.Equal(LinuxErrno.ENOENT, _guest.ExpectError(2));
        _guest.Send(Message(Twalk, 3).U32(Root).U32(1).U16(3).Str("dir").Str("missing").Str("more"));
        Assert.Equal(1, _guest.Expect(Twalk, 3).U16());
        _guest.Send(Getattr(4, 1));
        Assert.Equal(LinuxErrno.EBADF, _guest.ExpectError(4));
    }

    /// <summary>
    /// The Linux client asks again at once for the rest of a short read of a file without the page cache (it stops at a
    /// full buffer or a read of 0): that ask is answered 0 without the file, so the program's read(2) returns what the
    /// file gave. A file the guest caches is asked every time.
    /// </summary>
    [Fact]
    public void TheRestOfAShortReadIsAnsweredWithoutTheFile()
    {
        Mount();
        Open(1, "quick"); // no version: read without the page cache
        _guest.Send(Read(10, 1, 0, 4096));
        Assert.Equal("quick", DataOf(_guest.Expect(Tread, 10)));
        _guest.Send(Read(11, 1, 5, 4091)); // the client's ask for the rest
        Assert.Equal("", DataOf(_guest.Expect(Tread, 11)));
        Assert.Equal(["read /quick 0"], _fs.Events.Where(e => e.StartsWith("read", StringComparison.Ordinal)));
        _guest.Send(Read(12, 1, 5, 4096)); // the program's next read(2)
        Assert.Equal("", DataOf(_guest.Expect(Tread, 12)));
        Assert.Equal(["read /quick 0", "read /quick 5"], _fs.Events.Where(e => e.StartsWith("read", StringComparison.Ordinal)));

        Open(2, "versioned");
        _guest.Send(Read(20, 2, 0, 4096));
        Assert.Equal("abc", DataOf(_guest.Expect(Tread, 20)));
        _guest.Send(Read(21, 2, 3, 4093));
        Assert.Equal("", DataOf(_guest.Expect(Tread, 21)));
        Assert.Equal(["read /versioned 0", "read /versioned 3"], _fs.Events.Where(e => e.StartsWith("read /versioned", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheEndOfTheConnectionCancelsItsRequestsAndClosesItsFiles()
    {
        Mount();
        Open(1, "held");
        _guest.Send(Read(10, 1));
        _guest.Nothing();
        _guest.Reset();
        WaitFor(() => _fs.Events.Contains("read cancelled"), "the read's token");
        WaitFor(() => _fs.Events.Contains("dispose /held"), "the file's disposal");
    }

    // ---- The file system ----

    private sealed class TestFileSystem : ManagedFileSystem
    {
        public readonly ConcurrentQueue<string> Events = new();
        public readonly TaskCompletionSource HeldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string, Task> BeforeInfo = _ => Task.CompletedTask;
        public Func<string, Task> BeforeOpen = _ => Task.CompletedTask;
        public Func<string, Task> BeforeWrite = _ => Task.CompletedTask;

        public override async ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
        {
            await BeforeInfo(path);
            Events.Enqueue($"info {path}");
            return path switch
            {
                "/" or "/dir" => new ManagedFileInfo(ManagedFileType.Directory),
                "/versioned" => new ManagedFileInfo(ManagedFileType.File) { Size = 3, Version = 5 },
                "/quick" or "/held" or "/plain" or "/denied" or "/unsupported" or "/broken" or "/overread" => new ManagedFileInfo(ManagedFileType.File),
                _ => throw new FileSystemException(LinuxErrno.ENOENT),
            };
        }

        public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
            => new([new("quick", ManagedFileType.File), new("bad/name", ManagedFileType.File), new("plain", ManagedFileType.File), new("", ManagedFileType.File),
                new("..", ManagedFileType.Directory), new("dir", ManagedFileType.Directory)]);

        public override async ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
        {
            await BeforeOpen(path);
            Events.Enqueue($"open {path}");
            return path switch
            {
                "/denied" => throw new FileSystemException(LinuxErrno.EACCES),
                "/unsupported" => throw new NotSupportedException(),
                "/broken" => throw new InvalidOperationException("a bug"),
                _ => new TestFile(this, path),
            };
        }

        public override ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
        {
            Events.Enqueue($"delete {path}");
            return default;
        }
    }

    private sealed class TestFile(TestFileSystem fs, string path) : ManagedFile
    {
        private readonly List<byte> _data = [];

        public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            fs.Events.Enqueue($"read {path} {offset}");
            byte[] data;
            switch (path)
            {
                case "/versioned":
                    data = "abc"u8.ToArray();
                    break;
                case "/held":
                    try
                    {
                        await fs.HeldRead.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        fs.Events.Enqueue("read cancelled");
                        throw;
                    }
                    data = "late"u8.ToArray();
                    break;
                case "/overread":
                    return buffer.Length + 1;
                case "/quick":
                    data = "quick"u8.ToArray();
                    break;
                default:
                    lock (_data) data = [.. _data];
                    break;
            }
            int n = (int)Math.Clamp(data.Length - offset, 0, buffer.Length);
            data.AsSpan((int)Math.Min(offset, data.Length), n).CopyTo(buffer.Span);
            return n;
        }

        public override async ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            string text = Encoding.UTF8.GetString(data.Span);
            fs.Events.Enqueue($"write {text} start");
            await fs.BeforeWrite(text);
            lock (_data)
            {
                while (_data.Count < offset + data.Length) _data.Add(0);
                for (int i = 0; i < data.Length; i++) _data[(int)offset + i] = data.Span[i];
            }
            fs.Events.Enqueue($"write {text} end");
            return data.Length;
        }

        public override ValueTask SetLengthAsync(long length, CancellationToken cancellationToken)
        {
            fs.Events.Enqueue($"truncate {length}");
            return default;
        }

        public override ValueTask DisposeAsync()
        {
            fs.Events.Enqueue($"dispose {path}");
            return default;
        }
    }

    // ---- A 9P2000.L client on a fake guest's vsock ----

    private static Builder Message(byte type, ushort tag) => new(type, tag);

    private sealed class Builder(byte type, ushort tag)
    {
        private readonly List<byte> _bytes = [0, 0, 0, 0, type, (byte)tag, (byte)(tag >> 8)];

        public Builder U8(byte v) { _bytes.Add(v); return this; }
        public Builder U16(ushort v) { _bytes.AddRange(BitConverter.GetBytes(v)); return this; }
        public Builder U32(uint v) { _bytes.AddRange(BitConverter.GetBytes(v)); return this; }
        public Builder U64(ulong v) { _bytes.AddRange(BitConverter.GetBytes(v)); return this; }
        public Builder Bytes(byte[] b) { _bytes.AddRange(b); return this; }
        public Builder Str(string s) => U16((ushort)Encoding.UTF8.GetByteCount(s)).Bytes(Encoding.UTF8.GetBytes(s));

        public byte[] Build()
        {
            var frame = _bytes.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)frame.Length);
            return frame;
        }
    }

    /// <summary>A reply's fields after its header, read in order.</summary>
    private sealed class Body(byte type, ushort tag, byte[] bytes)
    {
        private int _at;

        public byte Type => type;
        public ushort Tag => tag;

        public Body Skip(int n) { _at += n; return this; }
        public byte U8() => bytes[_at++];
        public ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(_at)); _at += 2; return v; }
        public uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(_at)); _at += 4; return v; }
        public ulong U64() { var v = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(_at)); _at += 8; return v; }
        public byte[] Bytes(int n) { var v = bytes[_at..(_at + n)]; _at += n; return v; }
        public string Str() => Encoding.UTF8.GetString(Bytes(U16()));
    }

    private sealed class Guest
    {
        private const uint GuestPort = 6000, Buffer = 1024 * 1024;
        private readonly BlockingCollection<byte[]> _fromHost = [];
        private readonly List<byte> _stream = [];
        private uint _received;

        public Guest()
        {
            Host = new VsockHost(_fromHost.Add, _ => { }, Buffer);
            Host.DeviceReady(3, 65536);
        }

        public VsockHost Host { get; }

        private void Packet(ushort op, byte[]? payload = null)
            => Host.Receive(new VsockHeader(3, 2, GuestPort, P9Server.Port, 0, VsockHeader.TypeStream, op, 0, Buffer, _received).Encode(payload));

        public void Connect()
        {
            Packet(VsockHeader.OpRequest);
            Assert.True(_fromHost.TryTake(out var p, Wait), "no answer to the connection request");
            Assert.Equal(VsockHeader.OpResponse, VsockHeader.Read(p).Op);
        }

        public void Reset() => Packet(VsockHeader.OpRst);

        public void Send(Builder message) => Packet(VsockHeader.OpRw, message.Build());

        /// <summary>The next reply, or null when none comes within <paramref name="timeout"/>.</summary>
        public Body? Next(TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (true)
            {
                if (_stream.Count >= 4)
                {
                    int size = BinaryPrimitives.ReadInt32LittleEndian(_stream.ToArray().AsSpan(0, 4));
                    if (_stream.Count >= size)
                    {
                        var frame = _stream.GetRange(0, size).ToArray();
                        _stream.RemoveRange(0, size);
                        return new Body(frame[4], BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(5)), frame[7..]);
                    }
                }
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !_fromHost.TryTake(out var p, left)) return null;
                var h = VsockHeader.Read(p);
                if (h.Op == VsockHeader.OpRw)
                {
                    _stream.AddRange(p.AsSpan(VsockHeader.Size, (int)h.Length).ToArray());
                    _received += h.Length;
                }
                else if (h.Op == VsockHeader.OpCreditRequest) Packet(VsockHeader.OpCreditUpdate);
                else Assert.Fail($"vsock op {h.Op} from the host");
            }
        }

        public Body Expect(byte request, ushort tag)
        {
            var r = Next(Wait) ?? throw new Xunit.Sdk.XunitException($"no reply to tag {tag}");
            if (r.Type == Rlerror) throw new Xunit.Sdk.XunitException($"tag {r.Tag}: errno {(LinuxErrno)r.U32()}");
            Assert.Equal(((byte)(request + 1), tag), (r.Type, r.Tag));
            return r;
        }

        public LinuxErrno ExpectError(ushort tag)
        {
            var r = Next(Wait) ?? throw new Xunit.Sdk.XunitException($"no reply to tag {tag}");
            Assert.Equal((Rlerror, tag), (r.Type, r.Tag));
            return (LinuxErrno)r.U32();
        }

        public List<Body> Collect(int count)
        {
            var replies = new List<Body>();
            while (replies.Count < count) replies.Add(Next(Wait) ?? throw new Xunit.Sdk.XunitException($"{replies.Count} replies of {count}"));
            return replies;
        }

        /// <summary>No reply comes for a while.</summary>
        public void Nothing()
        {
            if (Next(Quiet) is { } r) Assert.Fail($"an unexpected reply: type {r.Type}, tag {r.Tag}");
        }
    }
}
