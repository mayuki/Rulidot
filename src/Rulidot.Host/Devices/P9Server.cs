using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Rulidot.Host;

namespace Rulidot.Devices;

/// <summary>
/// A file system offered to the guest under a made-up attach name (fs1, fs2, ...). The first connection that attaches
/// to it owns it; another gets EBUSY.
/// </summary>
internal sealed class P9Export(string name, ManagedFileSystem fileSystem, bool readOnly, string? guestPath = null)
{
    public string Name { get; } = name;
    public ManagedFileSystem FileSystem { get; } = fileSystem;
    public bool ReadOnly { get; } = readOnly;
    /// <summary>Where the guest mounts it (LinuxMachine.MountAsync), which a snapshot keeps; null for an export of another kind.</summary>
    public string? GuestPath { get; } = guestPath;
    /// <summary>The times a file system leaves out.</summary>
    public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
    public bool Attached { get; set; }
    public bool Removed { get; set; }
    public VsockConnection? Connection { get; set; }
    public long Requests, Errors, BytesRead, BytesWritten;
}

/// <summary>
/// A 9P2000.L file server on vsock port 564 (upstream js/core/9p.ts): host file systems in the guest. The guest's
/// <c>kwbox 9p NAME PATH</c> connects to host CID 2, port 564, and mounts 9p with trans=fd on that socket and
/// aname=NAME, so the guest kernel's 9p client talks to this server directly.
/// </summary>
/// <remarks>
/// Requests run concurrently, as upstream's (docs/managed-file-systems.md): up to <see cref="Window"/> of a connection
/// at once, the next ones waiting in arrival order, and past <see cref="QueueLimit"/> waiting the reader stops reading
/// (the guest's vsock credit then stops its sends). Each is answered as it finishes. A request whose handler completes
/// synchronously (a host directory's, always) is answered on the reader, before the next frame is read. A Tflush is
/// handled as it is read: a waiting request is dropped, a running one's token is cancelled, Rflush goes out at once,
/// and the flushed request's late reply is dropped. Removes and renames run alone among the requests that resolve a
/// path (the path gate), and one fid's writes, truncations and fsyncs run in order.
/// <para>
/// A fid holds the path it was walked to; once the guest removes that path or a directory above it (unlink, rmdir, the
/// target of a rename), the fid's path operations answer ESTALE, so the guest cannot replace a kept directory with a
/// symlink and reach out of the export through the fid.
/// </para>
/// <para>
/// Snapshots (upstream js/core/9p.ts and mounts.ts): at a snapshot's consistent point a quiet session (every request
/// answered, nothing on the way) is saved as its fids, their paths, users and how their files were opened, with its
/// vsock connection's counters. A restore is given a file system for it again (the host directory, or a
/// <see cref="ManagedFileSystem"/>), takes the connection over (<see cref="VsockHost.Adopt"/>), the restored kernel keeps
/// its socket, and the files are opened again by path; one that cannot be, or that the guest had unlinked while it was
/// open, answers ESTALE. What an open file held is the file system's to keep: nothing of it is in the snapshot.
/// </para>
/// </remarks>
internal sealed class P9Server : IDisposable
{
    public const uint Port = 564;
    /// <summary>The requests of a connection that run at once.</summary>
    public const int Window = 64;
    /// <summary>The requests of a connection that wait for the window; past this the reader stops reading.</summary>
    public const int QueueLimit = 256;
    private const int MaxMessage = 128 * 1024;
    private const int Header = 7;
    private const string Version = "9P2000.L";

    // Message types (a reply is the request's type + 1)
    private const byte Rlerror = 7, Tstatfs = 8, Tlopen = 12, Tlcreate = 14, Tsymlink = 16, Tmknod = 18, Trename = 20,
        Treadlink = 22, Tgetattr = 24, Tsetattr = 26, Txattrwalk = 30, Txattrcreate = 32, Treaddir = 40, Tfsync = 50,
        Tlock = 52, Tgetlock = 54, Tlink = 70, Tmkdir = 72, Trenameat = 74, Tunlinkat = 76, Tversion = 100, Tauth = 102,
        Tattach = 104, Tflush = 108, Twalk = 110, Tread = 116, Twrite = 118, Tclunk = 120, Tremove = 122;

    private readonly VsockListener _listener;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, P9Export> _exports = [];
    // The connection serving each attached export
    private readonly Dictionary<string, Link> _links = [];
    private int _next = 1;

    public P9Server(VsockHost vsock, Action<string> log)
    {
        _log = log;
        _listener = vsock.Listen(Port, connection => _ = ServeAsync(connection));
    }

    public P9Export Add(ManagedFileSystem fileSystem, bool readOnly, string? guestPath = null)
    {
        lock (_lock)
        {
            var e = new P9Export($"fs{_next++}", fileSystem, readOnly, guestPath);
            _exports[e.Name] = e;
            return e;
        }
    }

    /// <summary>Drops an export: its connection is reset, which cancels its running requests and closes its files.</summary>
    public void Remove(P9Export export)
    {
        lock (_lock)
        {
            export.Removed = true;
            _exports.Remove(export.Name);
        }
        export.Connection?.Reset();
    }

    public void Dispose()
    {
        _listener.Close();
        P9Export[] all;
        lock (_lock) all = [.. _exports.Values];
        foreach (var e in all) Remove(e);
    }

    // ---- Connections ----

    /// <summary>
    /// A message read from the guest, in an array of the shared pool (it is longer than the message): a request's
    /// fields, and a write's data, are read from it while the request runs, and it goes back once the request is done.
    /// </summary>
    private readonly record struct Frame(byte[] Buffer, int Length)
    {
        public byte Type => Buffer[4];
        public ushort Tag => BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(5));

        public static Frame Rent(ReadOnlySpan<byte> message)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(message.Length);
            message.CopyTo(buffer);
            return new Frame(buffer, message.Length);
        }

        /// <summary>Gives the array back, cleared of the guest's bytes (as vsock gives back what it received).</summary>
        public void Return()
        {
            Buffer.AsSpan(0, Length).Clear();
            ArrayPool<byte>.Shared.Return(Buffer);
        }
    }

    /// <summary>
    /// A request read from the guest, from its arrival to its reply (or its drop). It is the source of its own
    /// cancellation (a Tflush, the session's end), which saves an object per request.
    /// </summary>
    private sealed class Request(Frame frame) : CancellationTokenSource
    {
        public readonly Frame Frame = frame;
        public readonly byte Type = frame.Type;
        public readonly ushort Tag = frame.Tag;
        /// <summary>Flushed, or its session ended: its reply is dropped, and what it opens is closed again.</summary>
        public volatile bool Dead;
        /// <summary>Its place among the waiting requests; null once it runs.</summary>
        public LinkedListNode<Request>? Node;
        private int _returned;

        /// <summary>The request is done (answered or dropped) or will never run: its frame goes back, once.</summary>
        public void ReturnFrame()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0) Frame.Return();
        }
    }

    /// <summary>
    /// A connection being served: its session once attached, its requests, and the bytes of the guest's requests that
    /// were answered or dropped (a snapshot compares them with what the connection received).
    /// </summary>
    private sealed class Link(VsockConnection connection)
    {
        public readonly VsockConnection Connection = connection;
        public Session? Session;
        public int MessageSize = MaxMessage;
        /// <summary>Bytes of requests done (wrapping, as the connection counts what it received).</summary>
        public uint Handled;

        // The window, under Lock. The reply of a request is queued on the connection under it too, so that a reply and
        // the Rflush of its request never pass each other.
        public readonly Lock Lock = new();
        private readonly HashSet<Request> _running = [];
        private readonly LinkedList<Request> _waiting = new();
        private readonly Dictionary<ushort, Request> _byTag = [];
        private TaskCompletionSource? _room;
        private bool _ended;

        public bool QueueFull => Volatile.Read(ref _waitingCount) >= QueueLimit;
        private int _waitingCount;

        /// <summary>Requests running or waiting.</summary>
        public bool Busy
        {
            get { lock (Lock) return _running.Count > 0 || _waiting.Count > 0; }
        }

        public void AddHandled(int bytes) => Interlocked.Add(ref Handled, (uint)bytes);

        /// <summary>
        /// Takes <paramref name="request"/> in: it starts if the window has room (<paramref name="run"/>: the caller runs
        /// it), else it waits. False once the connection ended: the request is dropped, and its frame is the caller's.
        /// </summary>
        public bool Admit(Request request, out bool run)
        {
            run = false;
            lock (Lock)
            {
                if (_ended) return false;
                _byTag[request.Tag] = request;
                if (_running.Count < Window && _waiting.Count == 0)
                {
                    _running.Add(request);
                    run = true;
                    return true;
                }
                request.Node = _waiting.AddLast(request);
                _waitingCount = _waiting.Count;
                return true;
            }
        }

        /// <summary>A request finished: the next one waiting takes its slot (returned, for the caller to run), else the slot is free.</summary>
        public Request? Done(Request request)
        {
            TaskCompletionSource? room = null;
            Request? next = null;
            lock (Lock)
            {
                _running.Remove(request);
                if (_byTag.TryGetValue(request.Tag, out var r) && r == request) _byTag.Remove(request.Tag);
                AddHandled(request.Frame.Length);
                request.ReturnFrame();
                if (!_ended && _waiting.First is { } first)
                {
                    _waiting.RemoveFirst();
                    _waitingCount = _waiting.Count;
                    next = first.Value;
                    next.Node = null;
                    _running.Add(next);
                    room = TakeRoom();
                }
            }
            room?.TrySetResult();
            return next;
        }

        /// <summary>
        /// Tflush(<paramref name="old"/>): drops the request if it waits, cancels it if it runs, and queues the Rflush
        /// (<paramref name="reply"/>) at once; the flushed request's reply is never sent after it.
        /// </summary>
        public Task Flush(ushort old, ReadOnlyMemory<byte> reply)
        {
            Request? cancel = null;
            TaskCompletionSource? room = null;
            Task sent;
            lock (Lock)
            {
                if (_byTag.Remove(old, out var r))
                {
                    r.Dead = true;
                    if (r.Node is { } node)
                    {
                        _waiting.Remove(node);
                        _waitingCount = _waiting.Count;
                        r.Node = null;
                        AddHandled(r.Frame.Length);
                        r.ReturnFrame();
                        room = TakeRoom();
                    }
                    else cancel = r;
                }
                sent = Connection.WriteAsync(reply);
            }
            room?.TrySetResult();
            // Cancellation callbacks run on the thread pool, not on the reader
            if (cancel is not null) _ = cancel.CancelAsync();
            return sent;
        }

        /// <summary>Queues a reply unless its request was flushed; null when dropped.</summary>
        public Task? Reply(Request request, ReadOnlyMemory<byte> reply)
        {
            lock (Lock) return request.Dead ? null : Connection.WriteAsync(reply);
        }

        /// <summary>
        /// Every request is cancelled and its reply dropped (a second Tversion; <paramref name="final"/>: the connection
        /// ended, and no request starts any more).
        /// </summary>
        public void CancelAll(bool final)
        {
            Request[] cancel;
            TaskCompletionSource? room;
            lock (Lock)
            {
                if (final) _ended = true;
                foreach (var r in _waiting)
                {
                    r.Dead = true;
                    r.Node = null;
                    AddHandled(r.Frame.Length);
                    r.ReturnFrame();
                }
                _waiting.Clear();
                _waitingCount = 0;
                _byTag.Clear();
                foreach (var r in _running) r.Dead = true;
                cancel = [.. _running];
                room = _room;
                _room = null;
            }
            room?.TrySetResult();
            foreach (var r in cancel) _ = r.CancelAsync();
        }

        /// <summary>Completes once the waiting queue has room (or the connection ended).</summary>
        public Task RoomAsync()
        {
            lock (Lock)
            {
                if (_ended || _waiting.Count < QueueLimit) return Task.CompletedTask;
                _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _room.Task;
            }
        }

        private TaskCompletionSource? TakeRoom()
        {
            if (_room is null || _waiting.Count >= QueueLimit) return null;
            var room = _room;
            _room = null;
            return room;
        }
    }

    private async Task ServeAsync(VsockConnection connection, Link? restored = null)
    {
        var link = restored ?? new Link(connection);
        var pending = new byte[MaxMessage * 2];
        int length = 0;
        try
        {
            while (true)
            {
                // The complete requests read, while the waiting queue has room
                int at = 0;
                while (length - at >= 4 && !link.QueueFull)
                {
                    int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(pending.AsSpan(at));
                    if (size < Header || size > MaxMessage) throw new InvalidDataException($"9p: a message of {size} bytes");
                    if (length - at < size) break;
                    var frame = Frame.Rent(pending.AsSpan(at, size));
                    at += size;
                    if (!Receive(link, frame)) frame.Return();
                }
                if (at > 0)
                {
                    pending.AsSpan(at, length - at).CopyTo(pending);
                    length -= at;
                }
                if (link.QueueFull)
                {
                    // Backpressure: the guest's sends stop at the vsock credit it was given
                    await Task.WhenAny(link.RoomAsync(), connection.Closed).ConfigureAwait(false);
                    if (connection.Closed.IsCompleted) break;
                    continue;
                }
                if (length == pending.Length) throw new InvalidDataException("9p: message buffer overflow");
                int n = await connection.ReadAsync(pending.AsMemory(length)).ConfigureAwait(false);
                if (n == 0) break;
                length += n;
            }
        }
        catch (VsockException)
        {
            // reset by either side, or the kernel exited
        }
        catch (Exception ex)
        {
            _log($"[9p] {link.Session?.Export.Name ?? "connection"}: {ex.Message}; resetting");
            connection.Reset();
        }
        finally
        {
            connection.Close();
            link.CancelAll(final: true);
            if (link.Session is { } session)
            {
                session.Destroy();
                session.Export.Attached = false;
                lock (_lock)
                {
                    if (_links.TryGetValue(session.Export.Name, out var l) && l == link) _links.Remove(session.Export.Name);
                }
            }
        }
    }

    /// <summary>
    /// A frame read from the guest: answered here (Tflush, Tversion, a refused attach), or started as a request. True
    /// when a request took the frame (it gives it back when done); else it is the caller's to give back.
    /// </summary>
    /// <remarks>The answers here are static lambdas: a lambda that captured would cost every request its closure.</remarks>
    private bool Receive(Link link, Frame frame)
    {
        byte type = frame.Type;
        ushort tag = frame.Tag;
        if (type == Tflush)
        {
            ushort old = frame.Length >= Header + 2 ? BinaryPrimitives.ReadUInt16LittleEndian(frame.Buffer.AsSpan(Header)) : (ushort)0xFFFF;
            var reply = new Writer().Finish(Tflush + 1, tag);
            Task sent;
            try
            {
                sent = link.Flush(old, reply.Memory);
            }
            finally
            {
                reply.Return();
            }
            Sent(link, sent, frame.Length);
            return false;
        }
        if (link.Session is null)
        {
            if (type == Tversion)
            {
                Answer(link, frame, static (link, frame) =>
                {
                    var r = new Reader(frame);
                    link.MessageSize = (int)Math.Clamp(r.U32(), 4096u, MaxMessage);
                    string version = r.Str();
                    return new Writer().U32((uint)link.MessageSize).Str(version.StartsWith(Version, StringComparison.Ordinal) ? Version : "unknown").Finish(Tversion + 1, frame.Tag);
                });
                return false;
            }
            if (type != Tattach)
            {
                Answer(link, frame, Error(tag, type == Tauth ? LinuxErrno.EOPNOTSUPP : LinuxErrno.EBADF));
                return false;
            }
            // The first attach binds the connection to the file system it names; the attach itself runs as a request
            if (Bind(link, frame) is { } refused)
            {
                Answer(link, frame, Error(tag, refused));
                return false;
            }
        }
        else if (type == Tversion)
        {
            // A second Tversion: a new session on this connection, without the requests of the old one
            link.CancelAll(final: false);
            Answer(link, frame, static (link, frame) => link.Session!.Reset(new Reader(frame), frame.Tag));
            return false;
        }
        var request = new Request(frame);
        if (!link.Admit(request, out bool run)) return false;
        if (run) _ = RunAsync(link, request);
        return true;
    }

    /// <summary>The first Tattach of a connection: binds it to the export it names, or the errno refusing it.</summary>
    private LinuxErrno? Bind(Link link, Frame frame)
    {
        P9Export? export;
        try
        {
            var r = new Reader(frame);
            r.U32();
            r.U32();
            r.Str();
            string aname = r.Str();
            lock (_lock) _exports.TryGetValue(aname, out export);
        }
        catch (FileSystemException)
        {
            export = null;
        }
        if (export is null || export.Removed)
        {
            _log("[9p] attach to a file system that is not served");
            return LinuxErrno.ENOENT;
        }
        lock (_lock)
        {
            if (export.Connection is not null)
            {
                _log($"[9p] {export.Name}: attach from a second connection refused");
                return LinuxErrno.EBUSY;
            }
            export.Connection = link.Connection;
            export.Attached = true;
            link.Session = new Session(export, link.MessageSize, _log);
            _links[export.Name] = link;
        }
        return null;
    }

    /// <summary>Answers a frame on the reader (no request of the window); an error of the answer is its Rlerror.</summary>
    private static void Answer(Link link, Frame frame, Func<Link, Frame, Reply> answer)
    {
        Reply reply;
        try
        {
            reply = answer(link, frame);
        }
        catch (FileSystemException ex)
        {
            reply = Error(frame.Tag, ex.Error);
        }
        Answer(link, frame, reply);
    }

    /// <summary>Answers a frame on the reader with <paramref name="reply"/>.</summary>
    private static void Answer(Link link, Frame frame, Reply reply)
    {
        Task sent;
        try
        {
            sent = link.Connection.WriteAsync(reply.Memory);
        }
        finally
        {
            reply.Return();
        }
        Sent(link, sent, frame.Length);
    }

    /// <summary>A reply of the reader's was queued: the frame is done (a reset connection fails the write, which ends it anyway).</summary>
    private static void Sent(Link link, Task sent, int frameLength)
    {
        link.AddHandled(frameLength);
        if (!sent.IsCompleted) sent.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else _ = sent.Exception;
    }

    /// <summary>
    /// Runs a request in a slot of the window, then the requests that wait for one. Synchronously as far as the
    /// handlers complete synchronously (the reader then answers before reading on).
    /// </summary>
    private async Task RunAsync(Link link, Request? request)
    {
        var session = link.Session!;
        while (request is not null)
        {
            try
            {
                long served = HostProfile.Now();
                var reply = await session.CallAsync(request).ConfigureAwait(false);
                long written = HostProfile.Now();
                if (HostProfile.Enabled) HostProfile.P9Served(request.Type, served, written, reply.Length);
                Task? sent;
                try
                {
                    sent = reply.Buffer is not null ? link.Reply(request, reply.Memory) : null;
                }
                finally
                {
                    reply.Return();
                }
                if (sent is not null)
                {
                    await sent.ConfigureAwait(false);
                    if (HostProfile.Enabled) HostProfile.P9Written(written);
                }
            }
            catch (VsockException)
            {
                // The connection ended: its reader ends the session
            }
            catch (Exception ex)
            {
                _log($"[9p] {session.Export.Name}: {ex.Message}");
            }
            request = link.Done(request);
        }
    }

    // ---- Snapshots ----

    /// <summary>
    /// At a snapshot's consistent point: why the mounts cannot be saved now (one being mounted, a request in flight, as
    /// a read a managed file system holds), or null. Every guest task is parked, so a quiet session stays quiet.
    /// </summary>
    public string? SnapshotBlocker()
    {
        foreach (var (export, link) in Mounts())
        {
            string what = export.GuestPath ?? export.Name;
            if (export.GuestPath is null) return $"{what} is not a mount";
            if (link?.Session is null) return $"{what} is being mounted";
            if (link.Busy) return $"the mount at {what}: a request in flight";
            if (link.Connection.SnapshotBlocker(Volatile.Read(ref link.Handled)) is { } why) return $"the mount at {what}: {why}";
        }
        return null;
    }

    /// <summary>Exports are mounted, or being mounted.</summary>
    public bool HasExports => Mounts().Count > 0;

    /// <summary>The exports mounted or being mounted; not those whose connection ended (unmounted in the guest).</summary>
    private List<(P9Export Export, Link? Link)> Mounts()
    {
        lock (_lock)
        {
            return [.. _exports.Values.OrderBy(e => e.Name, StringComparer.Ordinal)
                .Select(e => (e, _links.GetValueOrDefault(e.Name)))
                .Where(m => m.Item2 is not null || m.e.Connection is null)];
        }
    }

    /// <summary>
    /// At a snapshot's consistent point (<see cref="SnapshotBlocker"/> was null): each mount's session and connection,
    /// and its host directory (empty for a <see cref="ManagedFileSystem"/>).
    /// </summary>
    public IReadOnlyList<MountSnapshot> Save()
        => [.. Mounts().Select(m => new MountSnapshot(m.Export.GuestPath!, (m.Export.FileSystem as HostDirectoryFileSystem)?.Root ?? "", m.Export.ReadOnly)
        {
            Export = m.Export.Name,
            Connection = m.Link!.Connection.SaveState(),
            MessageSize = m.Link.Session!.MessageSize,
            Fids = m.Link.Session.Save(),
        })];

    /// <summary>
    /// A restore, before the kernel runs: serves <paramref name="fileSystem"/> as the saved mount on
    /// <paramref name="connection"/>, the connection <see cref="VsockHost.Adopt"/> took over, with the saved fids.
    /// </summary>
    public P9Export Restore(MountSnapshot saved, ManagedFileSystem fileSystem, VsockConnection connection)
    {
        var export = new P9Export(saved.Export, fileSystem, saved.ReadOnly, saved.GuestPath) { Connection = connection, Attached = true };
        var session = Session.Restore(export, Math.Clamp(saved.MessageSize, 4096, MaxMessage), saved.Fids, _log);
        var link = new Link(connection) { Session = session, MessageSize = session.MessageSize, Handled = saved.Connection.RxCnt };
        lock (_lock)
        {
            if (!_exports.TryAdd(export.Name, export))
            {
                session.Destroy();
                throw new InvalidOperationException($"9p: export {export.Name} exists");
            }
            _links[export.Name] = link;
            if (export.Name.StartsWith("fs", StringComparison.Ordinal) && int.TryParse(export.Name.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out int n))
                _next = Math.Max(_next, n + 1);
        }
        _ = ServeAsync(connection, link);
        return export;
    }

    private static Reply Error(ushort tag, LinuxErrno errno) => Writer.ForError(errno).Finish(Rlerror, tag);

    // ---- Encoding ----

    /// <summary>A reply: a frame at the start of a pooled buffer (<see cref="Return"/> it once queued or dropped).</summary>
    private readonly record struct Reply(byte[]? Buffer, int Length)
    {
        public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

        public void Return()
        {
            if (Buffer is not null) ArrayPool<byte>.Shared.Return(Buffer);
        }
    }

    /// <summary>
    /// A reply being written, in a pooled buffer. A struct, which saves an object per request: it stays where it was
    /// made (a local, or a handler's result) and is written in place, its methods returning a reference to it for
    /// chains; a copy is never written on.
    /// </summary>
    private struct Writer
    {
        private byte[]? _buffer;
        // Rlerror for an error's reply (it answers so whatever the request), else 0
        private byte _type;

        public Writer() : this(256)
        {
        }

        public Writer(int capacity)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(capacity);
            Length = Header;
        }

        /// <summary>An Rlerror's reply, which a request's handler returns as it would its own reply.</summary>
        public static Writer ForError(LinuxErrno errno)
        {
            var w = new Writer(Header + 4);
            w.U32((uint)errno);
            w._type = Rlerror;
            return w;
        }

        public int Length { readonly get; private set; }

        private void Grow(int n)
        {
            var buffer = _buffer ?? throw new InvalidOperationException("9p: a reply written after it was finished");
            if (Length + n <= buffer.Length) return;
            var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, Length + n));
            buffer.AsSpan(0, Length).CopyTo(bigger);
            ArrayPool<byte>.Shared.Return(buffer);
            _buffer = bigger;
        }

        private Span<byte> Take(int n)
        {
            Grow(n);
            var span = _buffer.AsSpan(Length, n);
            Length += n;
            return span;
        }

        [UnscopedRef] public ref Writer U8(byte v) { Take(1)[0] = v; return ref this; }
        [UnscopedRef] public ref Writer U16(ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v); return ref this; }
        [UnscopedRef] public ref Writer U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v); return ref this; }
        [UnscopedRef] public ref Writer U64(ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v); return ref this; }
        [UnscopedRef] public ref Writer Bytes(ReadOnlySpan<byte> b) { b.CopyTo(Take(b.Length)); return ref this; }

        [UnscopedRef]
        public ref Writer Str(string s)
        {
            int n = Encoding.UTF8.GetByteCount(s);
            U16((ushort)n);
            Encoding.UTF8.GetBytes(s, Take(n));
            return ref this;
        }

        [UnscopedRef] public ref Writer Qid(Qid q) => ref U8(q.Type).U32(q.Version).U64(q.Path);

        /// <summary>A time as seconds and nanoseconds since 1970 (none before).</summary>
        [UnscopedRef]
        public ref Writer Time(DateTimeOffset t)
        {
            long ticks = t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
            return ref U64((ulong)Math.Max(0, ticks / TimeSpan.TicksPerSecond)).U64((ulong)Math.Max(0, ticks % TimeSpan.TicksPerSecond * 100));
        }

        /// <summary>The next <paramref name="n"/> bytes, to fill before <see cref="Advance"/>.</summary>
        public Memory<byte> Space(int n)
        {
            Grow(n);
            return _buffer.AsMemory(Length, n);
        }

        public void Advance(int n) => Length += n;

        /// <summary>Overwrites a u16 written earlier at <paramref name="at"/>.</summary>
        public readonly void PatchU16(int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(at), v);

        /// <summary>Overwrites a u32 written earlier at <paramref name="at"/>.</summary>
        public readonly void PatchU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(at), v);

        public Reply Finish(byte type, ushort tag)
        {
            var buffer = _buffer ?? throw new InvalidOperationException("9p: a reply finished twice");
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)Length);
            buffer[4] = _type != 0 ? _type : type;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(5), tag);
            _buffer = null;
            return new Reply(buffer, Length);
        }

        /// <summary>A reply not sent after all (its request failed): its buffer goes back.</summary>
        public void Discard()
        {
            if (_buffer is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
            _buffer = null;
        }
    }

    /// <summary>The fields of a request's frame, read in order (a struct: kept in place by its user, never copied on).</summary>
    private struct Reader(Frame frame)
    {
        private readonly byte[] _buffer = frame.Buffer;
        private readonly int _length = frame.Length;
        private int _at = Header;

        private int Skip(int n)
        {
            if (_at + n > _length) throw new FileSystemException(LinuxErrno.EPROTO, "a message shorter than its fields");
            int at = _at;
            _at += n;
            return at;
        }

        private ReadOnlySpan<byte> Take(int n) => _buffer.AsSpan(Skip(n), n);

        public readonly int Remaining => _length - _at;

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        /// <summary>The next <paramref name="n"/> bytes, in the frame (valid while the request runs).</summary>
        public ReadOnlyMemory<byte> Bytes(int n) => _buffer.AsMemory(Skip(n), n);

        /// <summary>A string where bad UTF-8 does no harm (user and attach names).</summary>
        public string Str() => Encoding.UTF8.GetString(Take(U16()));

        /// <summary>A file name or link target: EILSEQ unless valid UTF-8 (names never alias).</summary>
        public string Name()
        {
            var bytes = Take(U16());
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new FileSystemException(LinuxErrno.EILSEQ, "a name that is not UTF-8");
            }
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    }

    private readonly record struct Qid(byte Type, uint Version, ulong Path);

    // ---- A protocol session over a file system ----

    /// <summary>A file a fid opened, with the calls using it (it is disposed after the last of them, once closed).</summary>
    private sealed class OpenFile(ManagedFile file, bool read, bool write, bool append)
    {
        public readonly ManagedFile File = file;
        /// <summary>How it was opened (a restore opens it again so; a write needs it).</summary>
        public readonly bool Read = read, Write = write, Append = append;
        /// <summary>Calls using it, and whether the guest closed it (under the session's lock).</summary>
        public int Users;
        public bool Closed;
        /// <summary>The guest reads and writes it without its page cache (its open's qid.version was 0).</summary>
        public volatile bool Direct;
        // The read the guest's client sends after a short one (offset, and the range of its count), under the file's lock
        private readonly Lock _gate = new();
        private long _continueAt = -1;
        private uint _continueMin, _continueMax;

        /// <summary>
        /// A read of a file without the page cache returned <paramref name="n"/> of <paramref name="count"/> bytes. The
        /// Linux client's p9_client_read asks again for the rest at once (it stops only at a full buffer or a read of
        /// 0), so a short read would not return to the program: its next read here is answered with 0 instead.
        /// </summary>
        public void ReadReturned(long offset, uint count, int n)
        {
            lock (_gate)
            {
                if (Direct && n > 0 && n < count)
                    (_continueAt, _continueMin, _continueMax) = (offset + n, count - (uint)n, count);
                else _continueAt = -1;
            }
        }

        /// <summary>This read is the client's ask for the rest of a short one (<see cref="ReadReturned"/>): its answer is 0.</summary>
        public bool IsContinuation(long offset, uint count)
        {
            lock (_gate)
            {
                bool continuation = offset == _continueAt && count >= _continueMin && count <= _continueMax;
                _continueAt = -1;
                return continuation;
            }
        }
    }

    private sealed class Fid
    {
        public required string Path;
        public required ManagedFileType Type;
        /// <summary>The guest user of the attach the fid comes from (Tattach's n_uname).</summary>
        public uint UserId;
        public OpenFile? File;
        /// <summary>The guest removed or replaced this path or a directory above it: path operations answer ESTALE.</summary>
        public bool PathGone;
        /// <summary>
        /// The listing taken at readdir offset 0, without . and .. (offsets 0 and 1 are those): the file system's own
        /// list where it gives one of its own each time (<see cref="ManagedFileSystem.FreshListings"/>), else a copy.
        /// </summary>
        public IReadOnlyList<ManagedDirectoryEntry>? Listing;
        private Turn? _turn;

        /// <summary>
        /// Writes, truncations and fsyncs through the fid, one at a time in order (kept when the fid is walked over). Made
        /// at its first use: most fids (a walk's) never write.
        /// </summary>
        public Turn Turn => _turn ?? Interlocked.CompareExchange(ref _turn, new Turn(), null) ?? _turn;

        /// <summary>
        /// Under the session's lock: the fid replaces <paramref name="old"/> and takes over its order, which a write
        /// through <paramref name="old"/> may still use (only a fid with a file has one in use or to come).
        /// </summary>
        public void TakeTurnOf(Fid old)
        {
            if (old._turn is not null || old.File is not null) _turn = old.Turn;
        }
    }

    /// <summary>One at a time, in arrival order; a waiter whose token is cancelled leaves the line.</summary>
    private sealed class Turn
    {
        private readonly Lock _lock = new();
        private readonly LinkedList<TaskCompletionSource> _waiting = new();
        private bool _held;

        public ValueTask EnterAsync(CancellationToken cancellationToken)
        {
            LinkedListNode<TaskCompletionSource> node;
            lock (_lock)
            {
                if (!_held)
                {
                    _held = true;
                    return default;
                }
                node = _waiting.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            return WaitAsync(node, cancellationToken);
        }

        private async ValueTask WaitAsync(LinkedListNode<TaskCompletionSource> node, CancellationToken cancellationToken)
        {
            using (cancellationToken.Register(() =>
            {
                bool left;
                lock (_lock)
                {
                    left = node.List is not null;
                    if (left) _waiting.Remove(node);
                }
                if (left) node.Value.TrySetCanceled(cancellationToken);
            }))
            {
                await node.Value.Task.ConfigureAwait(false);
            }
        }

        public void Leave()
        {
            TaskCompletionSource? next = null;
            lock (_lock)
            {
                if (_waiting.First is { } first)
                {
                    _waiting.RemoveFirst();
                    next = first.Value;
                }
                else _held = false;
            }
            next?.TrySetResult();
        }
    }

    /// <summary>
    /// A session's path operations against its removes and renames (upstream's PathGate): those run one at a time and
    /// alone, the others together, in arrival order. A fid's check that its path is still there and the file system's
    /// resolving of that path are then one step as far as the guest's own swaps go. Reads and writes of open files do
    /// not pass here.
    /// </summary>
    private sealed class PathGate
    {
        private readonly Lock _lock = new();
        private readonly LinkedList<(bool Alone, TaskCompletionSource Go)> _waiting = new();
        private int _shared;
        private bool _alone;

        public ValueTask EnterAsync(bool alone, CancellationToken cancellationToken)
        {
            LinkedListNode<(bool, TaskCompletionSource)> node;
            lock (_lock)
            {
                if (_waiting.Count == 0 && !_alone && !(alone && _shared > 0))
                {
                    if (alone) _alone = true;
                    else _shared++;
                    return default;
                }
                node = _waiting.AddLast((alone, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
            }
            return WaitAsync(node, cancellationToken);
        }

        private async ValueTask WaitAsync(LinkedListNode<(bool Alone, TaskCompletionSource Go)> node, CancellationToken cancellationToken)
        {
            using (cancellationToken.Register(() =>
            {
                bool left;
                lock (_lock)
                {
                    left = node.List is not null;
                    if (left) _waiting.Remove(node);
                }
                if (!left) return;
                node.Value.Go.TrySetCanceled(cancellationToken);
                Wake(); // the ones behind it may go now
            }))
            {
                await node.Value.Go.Task.ConfigureAwait(false);
            }
        }

        public void Leave(bool alone)
        {
            lock (_lock)
            {
                if (alone) _alone = false;
                else _shared--;
            }
            Wake();
        }

        private void Wake()
        {
            List<TaskCompletionSource>? go = null;
            lock (_lock)
            {
                while (_waiting.First is { } first && !_alone && !(first.Value.Alone && _shared > 0))
                {
                    _waiting.RemoveFirst();
                    if (first.Value.Alone) _alone = true;
                    else _shared++;
                    (go ??= []).Add(first.Value.Go);
                }
            }
            if (go is not null)
                foreach (var g in go) g.TrySetResult();
        }
    }

    private sealed class Session(P9Export export, int msize, Action<string> log)
    {
        private const byte QtDir = 0x80, QtSymlink = 0x02, QtFile = 0;
        private const uint SIfDir = 0x4000, SIfReg = 0x8000, SIfLnk = 0xA000;
        private const byte DtDir = 4, DtReg = 8, DtLnk = 10;
        private const uint AtRemoveDir = 0x200;
        private const uint OAccMode = 3, OExcl = 0x80, OTrunc = 0x200, OAppend = 0x400;
        private const ulong StatsBasic = 0x7FF;
        private const uint V9fsMagic = 0x01021997;
        private const uint DefaultOwner = 1000, NoUid = uint.MaxValue;
        /// <summary>The names of a Twalk (MAXWELEM), as far as the reply's first buffer goes (a longer one grows it).</summary>
        private const int MaxWalk = 16;

        // The fids, and each fid's fields and open file
        private readonly Lock _lock = new();
        private readonly Dictionary<uint, Fid> _fids = [];
        private readonly PathGate _gate = new();
        private int _msize = msize;

        private ManagedFileSystem Fs => export.FileSystem;

        public P9Export Export => export;

        public int MessageSize => Volatile.Read(ref _msize);

        /// <summary>The fids, as a snapshot keeps them (at its consistent point: nothing in flight).</summary>
        public IReadOnlyList<P9FidSnapshot> Save()
        {
            lock (_lock)
            {
                return [.. _fids.OrderBy(p => p.Key).Select(p => new P9FidSnapshot(p.Key, p.Value.Path, p.Value.Type)
                {
                    UserId = p.Value.UserId,
                    Open = p.Value.File is not null,
                    Read = p.Value.File?.Read ?? false,
                    Write = p.Value.File?.Write ?? false,
                    Append = p.Value.File?.Append ?? false,
                    Direct = p.Value.File?.Direct ?? false,
                    // Unlinked or replaced while open: the restored host has no handle to it
                    Orphan = p.Value.File is not null && (p.Value.PathGone || p.Value.File.File is StaleFile or ReopeningFile { Stale: true }),
                    Gone = p.Value.PathGone,
                    // With . and .., as a snapshot has always kept it
                    Listing = p.Value.Listing is { } l ? [(".", ManagedFileType.Directory), ("..", ManagedFileType.Directory), .. l.Select(e => (e.Name, e.Type))] : null,
                })];
            }
        }

        /// <summary>
        /// A restore: the saved fids, with open files opened again by path, as the user who opened them. A file that is
        /// gone or is no longer a file, one the guest had unlinked while open, or one that does not open, leaves its fid
        /// stale (ESTALE). An open that does not complete at once goes on while the kernel runs: the file's calls wait for it.
        /// </summary>
        public static Session Restore(P9Export export, int msize, IReadOnlyList<P9FidSnapshot> saved, Action<string> log)
        {
            var session = new Session(export, msize, log);
            foreach (var s in saved)
            {
                var f = new Fid
                {
                    Path = s.Path,
                    Type = s.Type,
                    UserId = s.UserId,
                    PathGone = s.Gone,
                    Listing = s.Listing is { } l ? [.. l.Skip(DotEntries(l)).Select(e => new ManagedDirectoryEntry(e.Name, e.Type))] : null,
                };
                if (s.Open)
                    f.File = new OpenFile(s.Orphan ? new StaleFile(s.Path, "it was unlinked before the snapshot") : Reopen(export, s), s.Read, s.Write, s.Append) { Direct = s.Direct };
                session._fids[s.Fid] = f;
            }
            return session;
        }

        /// <summary>The . and .. a saved listing starts with.</summary>
        private static int DotEntries(IReadOnlyList<(string Name, ManagedFileType Type)> saved)
        {
            int n = 0;
            while (n < 2 && n < saved.Count && saved[n].Name is "." or "..") n++;
            return n;
        }

        private static ManagedFile Reopen(P9Export export, P9FidSnapshot s)
        {
            var cancel = new CancellationTokenSource();
            var opening = ReopenAsync(export, s, cancel.Token);
            // A host directory's (and a tree's) open completes here
            return opening.IsCompletedSuccessfully ? opening.Result : new ReopeningFile(opening, cancel);
        }

        private static async Task<ManagedFile> ReopenAsync(P9Export export, P9FidSnapshot s, CancellationToken cancellationToken)
        {
            try
            {
                var info = await export.FileSystem.GetInfoAsync(s.Path, cancellationToken).ConfigureAwait(false);
                if (info.Type != ManagedFileType.File) return new StaleFile(s.Path, "it is no longer a file");
                bool write = s.Write && !export.ReadOnly;
                var access = write ? (s.Read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
                return await export.FileSystem.OpenAsync(s.Path, new ManagedFileOpenContext(access, s.Append, s.UserId), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new StaleFile(s.Path, ex.Message);
            }
        }

        /// <summary>The session ended: every fid goes, and its file is closed (after the calls still using it).</summary>
        public void Destroy()
        {
            List<ManagedFile> dispose = [];
            lock (_lock)
            {
                foreach (var f in _fids.Values)
                    if (Detach(f) is { } file) dispose.Add(file);
                _fids.Clear();
            }
            foreach (var file in dispose) _ = DisposeQuietlyAsync(file);
        }

        /// <summary>A second Tversion: the fids go, and the message size is agreed again.</summary>
        public Reply Reset(Reader r, ushort tag)
        {
            uint size = r.U32();
            string version = r.Str();
            Destroy();
            int agreed = (int)Math.Clamp(size, 4096u, (uint)MessageSize);
            Volatile.Write(ref _msize, agreed);
            return new Writer().U32((uint)agreed).Str(version.StartsWith(P9Server.Version, StringComparison.Ordinal) ? P9Server.Version : "unknown").Finish(Tversion + 1, tag);
        }

        /// <summary>
        /// Runs a request, the ones that resolve a path inside the path gate (a remove or rename alone); its reply, or
        /// none once the request was flushed (or its session ended).
        /// </summary>
        /// <remarks>
        /// A handler's failure becomes its Rlerror where it is caught, in <see cref="RunCoreAsync"/>: an exception that
        /// went on through each async method above it would cost a task and a longer stack trace in each (a walk to a
        /// name that is not there is common).
        /// </remarks>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<Reply> CallAsync(Request request)
        {
            byte type = request.Type;
            Interlocked.Increment(ref export.Requests);
            Writer? w;
            if (!ResolvesPath(type)) w = await RunCoreAsync(type, new Reader(request.Frame), request).ConfigureAwait(false);
            else
            {
                bool alone = SwapsPath(type);
                try
                {
                    await _gate.EnterAsync(alone, request.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Flushed while it waited
                    return Failed(type, request, ex)?.Finish((byte)(type + 1), request.Tag) ?? default;
                }
                try
                {
                    w = await RunCoreAsync(type, new Reader(request.Frame), request).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Leave(alone);
                }
            }
            return w?.Finish((byte)(type + 1), request.Tag) ?? default;
        }

        /// <summary>A request failed: its Rlerror, or null once it was flushed (the guest was answered with Rflush already).</summary>
        private Writer? Failed(byte type, Request request, Exception ex)
        {
            if (request.Dead) return null;
            var errno = Errno.Of(ex, out bool unexpected);
            if (unexpected) log($"[9p] {export.Name}: {Name(type)}: {ex.GetType().Name}: {ex.Message}");
            return Fail(request, errno);
        }

        /// <summary>A request's Rlerror, counted; null once it was flushed.</summary>
        private Writer? Fail(Request request, LinuxErrno errno)
        {
            if (request.Dead) return null;
            Interlocked.Increment(ref export.Errors);
            return Writer.ForError(errno);
        }

        private static string Name(byte type) => type switch
        {
            Tstatfs => "statfs", Tlopen => "lopen", Tlcreate => "lcreate", Tsymlink => "symlink", Trename => "rename",
            Treadlink => "readlink", Tgetattr => "getattr", Tsetattr => "setattr", Treaddir => "readdir", Tfsync => "fsync",
            Tmkdir => "mkdir", Trenameat => "renameat", Tunlinkat => "unlinkat", Tattach => "attach", Twalk => "walk",
            Tread => "read", Twrite => "write", Tclunk => "clunk", Tremove => "remove", _ => type.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        /// <summary>Requests that resolve a path through the file system.</summary>
        private static bool ResolvesPath(byte type) => type is Tattach or Twalk or Tlopen or Tlcreate or Tmkdir or Tsymlink or Tlink
            or Treadlink or Tgetattr or Tsetattr or Treaddir or Tremove or Tunlinkat or Trename or Trenameat;

        /// <summary>Requests that remove or replace a name: they run alone.</summary>
        private static bool SwapsPath(byte type) => type is Tremove or Tunlinkat or Trename or Trenameat;

        private static bool Mutating(byte type) => type is Tlcreate or Tsymlink or Tmknod or Trename or Tsetattr or Txattrcreate
            or Tlink or Tmkdir or Trenameat or Tunlinkat or Twrite;

        private Fid GetFid(uint n)
        {
            lock (_lock) return _fids.TryGetValue(n, out var f) ? f : throw new FileSystemException(LinuxErrno.EBADF, $"unknown fid {n}");
        }

        private static void Fresh(Fid f)
        {
            if (Volatile.Read(ref f.PathGone)) throw new FileSystemException(LinuxErrno.ESTALE, $"{f.Path}: the directory it named is gone");
        }

        /// <summary>A fid that must be a directory the guest has not removed since (names are made below it).</summary>
        private Fid GetDir(uint n)
        {
            var f = GetFid(n);
            Fresh(f);
            if (f.Type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR);
            return f;
        }

        private static void CheckName(string name)
        {
            if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0')) throw new FileSystemException(LinuxErrno.EINVAL, $"bad name {name}");
            if (Encoding.UTF8.GetByteCount(name) > 255) throw new FileSystemException(LinuxErrno.ENAMETOOLONG);
        }

        /// <summary>A name a file system listed that the guest can use (another is left out of the listing).</summary>
        private static bool Listable(string? name)
            => !string.IsNullOrEmpty(name) && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\0') && Encoding.UTF8.GetByteCount(name) <= 255;

        private static bool AllListable(IReadOnlyList<ManagedDirectoryEntry> entries)
        {
            for (int i = 0; i < entries.Count; i++)
                if (!Listable(entries[i].Name)) return false;
            return true;
        }

        /// <summary>A copy of the entries the guest can use.</summary>
        private static List<ManagedDirectoryEntry> Listable(IReadOnlyList<ManagedDirectoryEntry> entries)
        {
            var listing = new List<ManagedDirectoryEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
                if (Listable(entries[i].Name)) listing.Add(entries[i]);
            return listing;
        }

        private static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

        private static string Parent(string path)
        {
            int i = path.LastIndexOf('/');
            return i <= 0 ? "/" : path[..i];
        }

        /// <summary><see cref="Parent"/>, without the string.</summary>
        private static ReadOnlySpan<char> ParentOf(string path)
        {
            int i = path.LastIndexOf('/');
            return i <= 0 ? "/" : path.AsSpan(0, i);
        }

        private static bool Under(string path, string prefix)
            => prefix == "/" || path == prefix || (path.StartsWith(prefix, StringComparison.Ordinal) && path[prefix.Length] == '/');

        /// <summary>qid.path: a 63-bit hash of the path with the top bit set (for a file system without inode numbers).</summary>
        private static ulong Inode(ReadOnlySpan<char> path) => Inode(path, default);

        /// <summary>
        /// The <see cref="Inode(ReadOnlySpan{char})"/> of <paramref name="dir"/> joined with <paramref name="name"/> as
        /// <see cref="Join"/> joins them (of <paramref name="dir"/> alone when the name is empty), without the string.
        /// </summary>
        private static ulong Inode(ReadOnlySpan<char> dir, ReadOnlySpan<char> name)
        {
            uint a = 0x811C9DC5, b = 0x050C5D1F;
            if (name.IsEmpty) Hash(dir, ref a, ref b);
            else
            {
                if (dir is not "/") Hash(dir, ref a, ref b);
                Hash("/", ref a, ref b);
                Hash(name, ref a, ref b);
            }
            return 1UL << 63 | (ulong)((a >> 1) | 0x40000000) << 32 | b;

            static void Hash(ReadOnlySpan<char> chars, ref uint a, ref uint b)
            {
                foreach (char c in chars)
                {
                    a = (a ^ c) * 0x01000193;
                    b = ((b ^ c) * 0x01000193) ^ (b >> 15);
                }
            }
        }

        private static byte QidType(ManagedFileType t) => t switch { ManagedFileType.Directory => QtDir, ManagedFileType.SymbolicLink => QtSymlink, _ => QtFile };

        /// <summary>
        /// A file's qid: its version is the file's own, 0 without one (the guest then reads and writes it without its
        /// page cache); a directory's or a link's comes from its time and size, as the guest's cache of names wants.
        /// </summary>
        private Qid QidOf(string path, ManagedFileInfo a)
        {
            uint version = a.Type == ManagedFileType.File
                ? a.Version ?? 0
                : HostDirectoryFileSystem.VersionOf((a.LastWriteTime ?? export.Created).UtcDateTime, a.Size);
            return new Qid(QidType(a.Type), version, a.InodeNumber ?? Inode(path));
        }

        /// <summary>The guest removed or replaced <paramref name="path"/>: fids at it or below it lose their path.</summary>
        private void Invalidate(string path)
        {
            lock (_lock)
            {
                foreach (var f in _fids.Values)
                    if (Under(f.Path, path)) f.PathGone = true;
            }
        }

        /// <summary>A rename: fids below <paramref name="from"/> follow it.</summary>
        private void Renamed(string from, string to)
        {
            lock (_lock)
            {
                foreach (var f in _fids.Values)
                    if (Under(f.Path, from)) f.Path = to + f.Path[from.Length..];
            }
        }

        /// <summary>Under the lock: the fid's file is the fid's no more; returns it if no call uses it (to dispose now).</summary>
        private static ManagedFile? Detach(Fid f)
        {
            var open = f.File;
            f.File = null;
            if (open is null || open.Closed) return null;
            open.Closed = true;
            return open.Users == 0 ? open.File : null;
        }

        /// <summary>Sets a fid; one replaced (newfid in use, or walked in place) closes its open file and passes on its order.</summary>
        private void Replace(uint n, Fid f)
        {
            ManagedFile? dispose = null;
            lock (_lock)
            {
                if (_fids.TryGetValue(n, out var old) && !ReferenceEquals(old, f))
                {
                    f.TakeTurnOf(old);
                    dispose = Detach(old);
                }
                _fids[n] = f;
            }
            if (dispose is not null) _ = DisposeQuietlyAsync(dispose);
        }

        /// <summary>Gives the fid the file a request opened; false (and the file closed) if the request was flushed meanwhile.</summary>
        private bool Attach(Fid f, OpenFile open, Request request, string? path = null)
        {
            ManagedFile? dispose;
            lock (_lock)
            {
                if (request.Dead) dispose = open.File;
                else
                {
                    dispose = Detach(f);
                    f.File = open;
                    if (path is not null)
                    {
                        // Tlcreate: the directory's fid becomes the new file's
                        f.Path = path;
                        f.Type = ManagedFileType.File;
                        f.Listing = null;
                    }
                }
            }
            if (dispose is not null) _ = DisposeQuietlyAsync(dispose);
            return !request.Dead;
        }

        /// <summary>A call starts using the fid's file; null when it has none. Pair with <see cref="Release"/>.</summary>
        private OpenFile? Use(Fid f)
        {
            lock (_lock)
            {
                var open = f.File;
                if (open is not null) open.Users++;
                return open;
            }
        }

        private void Release(OpenFile? open)
        {
            if (open is null) return;
            bool dispose;
            lock (_lock) dispose = --open.Users == 0 && open.Closed;
            if (dispose) _ = DisposeQuietlyAsync(open.File);
        }

        private async Task DisposeQuietlyAsync(ManagedFile file)
        {
            try
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log($"[9p] {export.Name}: closing a file: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>The info of an open file, or of its path when the file gives none.</summary>
        private async ValueTask<ManagedFileInfo> InfoOf(Fid f, OpenFile open, string path, CancellationToken cancellationToken)
        {
            if (await open.File.GetInfoAsync(cancellationToken).ConfigureAwait(false) is { } info) return info;
            Fresh(f);
            return await Fs.GetInfoAsync(path, cancellationToken).ConfigureAwait(false);
        }

        private static ManagedFileType Expect(ManagedFileInfo a) => a.Type is ManagedFileType.File or ManagedFileType.Directory or ManagedFileType.SymbolicLink
            ? a.Type
            : throw new InvalidOperationException($"a file type of {(int)a.Type}");

        private static DateTimeOffset TimeOf(ulong seconds, ulong nanoseconds)
        {
            const ulong max = 253402300799 - 62135596800; // 9999-12-31, in seconds since 1970
            if (seconds > max || nanoseconds >= 1_000_000_000) throw new FileSystemException(LinuxErrno.EINVAL, "a time out of range");
            return DateTimeOffset.UnixEpoch.AddTicks((long)seconds * TimeSpan.TicksPerSecond + (long)nanoseconds / 100);
        }

        private static long OffsetOf(ulong offset) => offset <= long.MaxValue ? (long)offset : throw new FileSystemException(LinuxErrno.EINVAL, "an offset out of range");

        /// <summary>
        /// A request's handler: its reply, its Rlerror, or null once it was flushed. A failure is caught here, in the
        /// handler's own frame (see <see cref="CallAsync"/>).
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<Writer?> RunCoreAsync(byte type, Reader r, Request request)
        {
            try
            {
                var ct = request.Token;
                if (export.ReadOnly)
                {
                    if (Mutating(type)) throw new FileSystemException(LinuxErrno.EROFS);
                    if (type == Tremove)
                    {
                        // The fid goes away as Tremove's would, and the answer is EROFS
                        uint n = r.U32();
                        ManagedFile? dispose = null;
                        lock (_lock)
                        {
                            if (_fids.Remove(n, out var gone)) dispose = Detach(gone);
                        }
                        if (dispose is not null) await DisposeQuietlyAsync(dispose).ConfigureAwait(false);
                        throw new FileSystemException(LinuxErrno.EROFS);
                    }
                }
                switch (type)
                {
                    case Tauth:
                        throw new FileSystemException(LinuxErrno.EOPNOTSUPP);
                    case Tattach:
                    {
                        // The guest attaches again for each uid it acts as (access=client), naming the same file system
                        uint fid = r.U32();
                        r.U32();
                        r.Str();
                        if (r.Str() != export.Name) throw new FileSystemException(LinuxErrno.ENOENT, "an attach to another file system on this connection");
                        uint uid = r.Remaining >= 4 ? r.U32() : NoUid;
                        var a = await Fs.GetInfoAsync("/", ct).ConfigureAwait(false);
                        if (Expect(a) != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, "the file system's root is not a directory");
                        if (!request.Dead) Replace(fid, new Fid { Path = "/", Type = ManagedFileType.Directory, UserId = uid == NoUid ? DefaultOwner : uid });
                        return new Writer().Qid(QidOf("/", a));
                    }
                    case Twalk:
                    {
                        uint fid = r.U32(), newFid = r.U32();
                        int count = r.U16();
                        var f = GetFid(fid);
                        Fresh(f);
                        string path = f.Path;
                        var ftype = f.Type;
                        // The qids go into the reply as they are found, and their count after them
                        var w = new Writer(Header + 2 + 13 * Math.Min(count, MaxWalk)).U16(0);
                        int found = 0;
                        for (; found < count; found++)
                        {
                            ManagedFileInfo? a;
                            string next;
                            try
                            {
                                string name = r.Name();
                                if (ftype != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR);
                                if (name == "..") next = Parent(path);
                                else
                                {
                                    CheckName(name);
                                    next = Join(path, name);
                                }
                                // A name that is not there is null, not an exception (programs probe for files a lot)
                                a = await Fs.FindInfoAsync(next, ct).ConfigureAwait(false);
                                if (a is not null) Expect(a);
                            }
                            catch (Exception)
                            {
                                if (found > 0) break;
                                w.Discard();
                                throw;
                            }
                            if (a is null)
                            {
                                if (found > 0) break;
                                w.Discard();
                                return Fail(request, LinuxErrno.ENOENT);
                            }
                            path = next;
                            w.Qid(QidOf(path, a));
                            ftype = a.Type;
                        }
                        if (found == count && !request.Dead) Replace(newFid, new Fid { Path = path, Type = ftype, UserId = f.UserId });
                        w.PatchU16(Header, (ushort)found);
                        return w;
                    }
                    case Tclunk:
                    case Tremove:
                    {
                        uint n = r.U32();
                        Fid f;
                        ManagedFile? dispose;
                        lock (_lock)
                        {
                            f = _fids.TryGetValue(n, out var found) ? found : throw new FileSystemException(LinuxErrno.EBADF, $"unknown fid {n}");
                            _fids.Remove(n);
                            dispose = Detach(f);
                        }
                        // The close(2) is answered once the file is disposed, unless a call still uses it (that one disposes it)
                        if (dispose is not null) await DisposeQuietlyAsync(dispose).ConfigureAwait(false);
                        if (type == Tremove)
                        {
                            // The fid is dropped either way; only the name resolution may fail
                            if (f.Path == "/") throw new FileSystemException(LinuxErrno.EBUSY);
                            Fresh(f);
                            await Fs.DeleteAsync(f.Path, f.Type == ManagedFileType.Directory, ct).ConfigureAwait(false);
                            Invalidate(f.Path);
                        }
                        return new Writer();
                    }
                    case Tstatfs:
                    {
                        GetFid(r.U32());
                        var s = await Fs.GetStatsAsync(ct).ConfigureAwait(false);
                        return new Writer().U32(V9fsMagic).U32(s.BlockSize).U64(s.Blocks).U64(s.FreeBlocks).U64(s.AvailableBlocks).U64(0).U64(0).U64(0).U32(255);
                    }
                    case Tlopen:
                    {
                        var f = GetFid(r.U32());
                        Fresh(f);
                        uint flags = r.U32();
                        if (export.ReadOnly && ((flags & OAccMode) != 0 || (flags & OTrunc) != 0)) throw new FileSystemException(LinuxErrno.EROFS);
                        var a = await Fs.GetInfoAsync(f.Path, ct).ConfigureAwait(false);
                        if ((Expect(a) == ManagedFileType.Directory) != (f.Type == ManagedFileType.Directory))
                            throw new FileSystemException(LinuxErrno.ESTALE, $"{f.Path}: {(a.Type == ManagedFileType.Directory ? "a directory now" : "no longer a directory")}");
                        OpenFile? opened = null;
                        if (a.Type == ManagedFileType.File)
                        {
                            bool write = (flags & OAccMode) != 0, read = (flags & OAccMode) != 1;
                            var access = write ? (read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
                            var file = await Fs.OpenAsync(f.Path, new ManagedFileOpenContext(access, (flags & OAppend) != 0, f.UserId), ct).ConfigureAwait(false);
                            var open = opened = new OpenFile(file, read, write, (flags & OAppend) != 0);
                            if (!Attach(f, open, request)) return new Writer();
                            // The Linux client truncates with a setattr after the open; another client may ask here
                            if ((flags & OTrunc) != 0)
                            {
                                await TruncateAsync(f, open, ct).ConfigureAwait(false);
                                a = await InfoOf(f, open, f.Path, ct).ConfigureAwait(false);
                            }
                        }
                        lock (_lock)
                        {
                            f.Type = a.Type;
                            f.Listing = null;
                        }
                        var qid = QidOf(f.Path, a);
                        // The guest's client opens a file whose qid.version is 0 without its page cache (v9fs_fid_add_modes)
                        if (opened is not null) opened.Direct = qid.Version == 0;
                        return new Writer().Qid(qid).U32(0);
                    }
                    case Tlcreate:
                    {
                        var f = GetDir(r.U32());
                        string name = r.Name();
                        uint flags = r.U32(), mode = r.U32();
                        CheckName(name);
                        string path = Join(f.Path, name);
                        bool write = (flags & OAccMode) != 0, read = (flags & OAccMode) != 1;
                        var context = new ManagedFileOpenContext(write ? (read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read, (flags & OAppend) != 0, f.UserId);
                        ManagedFile file;
                        bool truncate = false;
                        try
                        {
                            file = await Fs.CreateAsync(path, (UnixFileMode)(mode & 0xFFF), context, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when ((flags & OExcl) == 0 && Errno.Of(ex) == LinuxErrno.EEXIST)
                        {
                            // The guest believed the name missing; if it exists now (made on the host meanwhile), open it
                            var existing = await Fs.GetInfoAsync(path, ct).ConfigureAwait(false);
                            if (Expect(existing) != ManagedFileType.File) throw new FileSystemException(existing.Type == ManagedFileType.Directory ? LinuxErrno.EISDIR : LinuxErrno.EEXIST);
                            file = await Fs.OpenAsync(path, context, ct).ConfigureAwait(false);
                            truncate = (flags & OTrunc) != 0;
                        }
                        var open = new OpenFile(file, read, write, context.Append);
                        if (!Attach(f, open, request, path)) return new Writer();
                        if (truncate) await TruncateAsync(f, open, ct).ConfigureAwait(false);
                        var a = await InfoOf(f, open, path, ct).ConfigureAwait(false);
                        var qid = QidOf(path, a);
                        open.Direct = qid.Version == 0;
                        return new Writer().Qid(qid).U32(0);
                    }
                    case Tmkdir:
                    case Tsymlink:
                    {
                        var f = GetDir(r.U32());
                        string name = r.Name();
                        CheckName(name);
                        string path = Join(f.Path, name);
                        if (type == Tmkdir) await Fs.CreateDirectoryAsync(path, (UnixFileMode)(r.U32() & 0xFFF), ct).ConfigureAwait(false);
                        else await Fs.CreateSymbolicLinkAsync(path, r.Name(), ct).ConfigureAwait(false);
                        var a = await Fs.GetInfoAsync(path, ct).ConfigureAwait(false);
                        Expect(a);
                        return new Writer().Qid(QidOf(path, a));
                    }
                    case Tlink:
                        // There are no hard links
                        GetDir(r.U32());
                        GetFid(r.U32());
                        throw new FileSystemException(LinuxErrno.EPERM, "hard links are not supported");
                    case Tmknod:
                        throw new FileSystemException(LinuxErrno.EOPNOTSUPP);
                    case Tunlinkat:
                    {
                        var f = GetDir(r.U32());
                        string name = r.Name();
                        uint flags = r.U32();
                        CheckName(name);
                        string path = Join(f.Path, name);
                        await Fs.DeleteAsync(path, (flags & AtRemoveDir) != 0, ct).ConfigureAwait(false);
                        Invalidate(path);
                        return new Writer();
                    }
                    case Trenameat:
                    case Trename:
                    {
                        string from, to;
                        if (type == Trenameat)
                        {
                            var od = GetDir(r.U32());
                            string oldName = r.Name();
                            var nd = GetDir(r.U32());
                            string newName = r.Name();
                            CheckName(oldName);
                            CheckName(newName);
                            from = Join(od.Path, oldName);
                            to = Join(nd.Path, newName);
                        }
                        else
                        {
                            var f = GetFid(r.U32());
                            var d = GetDir(r.U32());
                            string name = r.Name();
                            CheckName(name);
                            Fresh(f);
                            from = f.Path;
                            to = Join(d.Path, name);
                        }
                        if (from == "/") throw new FileSystemException(LinuxErrno.EBUSY);
                        if (Under(to, from) && to != from) throw new FileSystemException(LinuxErrno.EINVAL);
                        if (from != to)
                        {
                            await Fs.RenameAsync(from, to, ct).ConfigureAwait(false);
                            Invalidate(to);
                            Renamed(from, to);
                        }
                        return new Writer();
                    }
                    case Treadlink:
                    {
                        var f = GetFid(r.U32());
                        Fresh(f);
                        string target = await Fs.ReadSymbolicLinkAsync(f.Path, ct).ConfigureAwait(false);
                        return new Writer().Str(target);
                    }
                    case Tgetattr:
                    {
                        var f = GetFid(r.U32());
                        var open = Use(f);
                        ManagedFileInfo a;
                        try
                        {
                            if (open is null) Fresh(f);
                            a = open is not null
                                ? await InfoOf(f, open, f.Path, ct).ConfigureAwait(false)
                                : await Fs.GetInfoAsync(f.Path, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            Release(open);
                        }
                        var ftype = Expect(a);
                        uint format = ftype switch { ManagedFileType.Directory => SIfDir, ManagedFileType.SymbolicLink => SIfLnk, _ => SIfReg };
                        uint mode = (uint)(a.Mode ?? (UnixFileMode)(ftype switch { ManagedFileType.Directory => 0x1ED, ManagedFileType.SymbolicLink => 0x1FF, _ => 0x1A4 })) & 0xFFF;
                        ulong size = (ulong)Math.Max(0, a.Size);
                        var w = new Writer(Header + 160).U64(StatsBasic).Qid(QidOf(f.Path, a)).U32(format | mode)
                            .U32(a.UserId).U32(a.GroupId).U64(ftype == ManagedFileType.Directory ? 2u : 1u).U64(0).U64(size).U64(4096)
                            .U64((size + 511) / 512);
                        var modified = a.LastWriteTime ?? export.Created;
                        return w.Time(a.LastAccessTime ?? export.Created).Time(modified).Time(a.ChangeTime ?? modified)
                            .U64(0).U64(0).U64(0).U64(0); // btime, gen, data_version
                    }
                    case Tsetattr:
                    {
                        var f = GetFid(r.U32());
                        uint valid = r.U32(), mode = r.U32(), uid = r.U32(), gid = r.U32();
                        ulong size = r.U64(), aSec = r.U64(), aNsec = r.U64(), mSec = r.U64(), mNsec = r.U64();
                        long? newSize = (valid & 8) != 0 ? OffsetOf(size) : null;
                        // A time "now" that comes with a size change is the change's own (truncate(2) sets it): the file
                        // system's write time follows its data, so only a time given (utimensat) or set alone is passed on
                        bool implied = newSize is not null;
                        UnixFileMode? newMode = (valid & 1) != 0 ? (UnixFileMode)(mode & 0xFFF) : null;
                        uint? newUid = (valid & 2) != 0 ? uid : null, newGid = (valid & 4) != 0 ? gid : null;
                        DateTimeOffset? atime = (valid & 16) == 0 ? null : (valid & 128) != 0 ? TimeOf(aSec, aNsec) : implied ? null : DateTimeOffset.UtcNow;
                        DateTimeOffset? mtime = (valid & 32) == 0 ? null : (valid & 256) != 0 ? TimeOf(mSec, mNsec) : implied ? null : DateTimeOffset.UtcNow;
                        var open = Use(f);
                        try
                        {
                            // An open file's truncation (ftruncate(2), O_TRUNC) is the file's, in order with its writes
                            if (newSize is { } length && open is { Write: true })
                            {
                                await f.Turn.EnterAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    await open.File.SetLengthAsync(length, ct).ConfigureAwait(false);
                                }
                                finally
                                {
                                    f.Turn.Leave();
                                }
                                newSize = null;
                            }
                            if (newMode is not null || newUid is not null || newGid is not null || newSize is not null || atime is not null || mtime is not null)
                            {
                                Fresh(f);
                                var changes = new ManagedFileChanges
                                {
                                    Mode = newMode,
                                    UserId = newUid,
                                    GroupId = newGid,
                                    Size = newSize,
                                    LastAccessTime = atime,
                                    LastWriteTime = mtime,
                                };
                                await Fs.SetInfoAsync(f.Path, changes, ct).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            Release(open);
                        }
                        return new Writer();
                    }
                    case Treaddir:
                    {
                        var f = GetFid(r.U32());
                        ulong offset = r.U64();
                        uint count = r.U32();
                        if (f.Type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR);
                        Fresh(f);
                        IReadOnlyList<ManagedDirectoryEntry>? listing;
                        lock (_lock) listing = offset == 0 ? null : f.Listing;
                        if (listing is null)
                        {
                            var entries = await Fs.ReadDirectoryAsync(f.Path, ct).ConfigureAwait(false);
                            listing = Fs.FreshListings && AllListable(entries) ? entries : Listable(entries);
                            lock (_lock) f.Listing = listing;
                        }
                        int max = (int)Math.Min(count, (uint)(MessageSize - Header - 4));
                        var w = new Writer(Header + 4 + Math.Min(max, 65536)).U32(0);
                        int start = w.Length;
                        int total = listing.Count + 2;
                        for (int i = (int)Math.Min(offset, (ulong)total); i < total; i++)
                        {
                            // . and .. first
                            var e = i switch
                            {
                                0 => new ManagedDirectoryEntry(".", ManagedFileType.Directory),
                                1 => new ManagedDirectoryEntry("..", ManagedFileType.Directory),
                                _ => listing[i - 2],
                            };
                            int nameLength = Encoding.UTF8.GetByteCount(e.Name);
                            if (w.Length - start + 24 + nameLength > max) break;
                            ulong inode = i switch
                            {
                                0 => Inode(f.Path),
                                1 => Inode(ParentOf(f.Path)),
                                _ => e.InodeNumber ?? Inode(f.Path, e.Name),
                            };
                            w.U8(QidType(e.Type)).U32(0).U64(inode);
                            w.U64((ulong)i + 1).U8(e.Type switch { ManagedFileType.Directory => DtDir, ManagedFileType.SymbolicLink => DtLnk, _ => DtReg });
                            w.Str(e.Name);
                        }
                        w.PatchU32(Header, (uint)(w.Length - start));
                        return w;
                    }
                    case Tread:
                    {
                        var f = GetFid(r.U32());
                        long offset = OffsetOf(r.U64());
                        int count = (int)Math.Min(r.U32(), (uint)(MessageSize - Header - 4));
                        var open = Use(f) ?? throw new FileSystemException(f.Type == ManagedFileType.Directory ? LinuxErrno.EISDIR : LinuxErrno.EBADF);
                        try
                        {
                            // The client's ask for the rest of a short read: the program gets the short read
                            if (open.IsContinuation(offset, (uint)count)) return new Writer(Header + 4).U32(0);
                            // The reply's buffer is the one the file reads into
                            var w = new Writer(Header + 4 + count).U32(0);
                            int n;
                            try
                            {
                                n = await open.File.ReadAsync(offset, w.Space(count), ct).ConfigureAwait(false);
                                if (n < 0 || n > count) throw new InvalidOperationException($"a read of {count} bytes returned {n}");
                            }
                            catch
                            {
                                w.Discard();
                                throw;
                            }
                            open.ReadReturned(offset, (uint)count, n);
                            w.Advance(n);
                            w.PatchU32(Header, (uint)n);
                            Interlocked.Add(ref export.BytesRead, n);
                            return w;
                        }
                        finally
                        {
                            Release(open);
                        }
                    }
                    case Twrite:
                    {
                        var f = GetFid(r.U32());
                        long offset = OffsetOf(r.U64());
                        int count = (int)r.U32();
                        var data = r.Bytes(count);
                        var open = Use(f) ?? throw new FileSystemException(f.Type == ManagedFileType.Directory ? LinuxErrno.EISDIR : LinuxErrno.EBADF);
                        try
                        {
                            if (!open.Write) throw new FileSystemException(LinuxErrno.EBADF);
                            int n;
                            await f.Turn.EnterAsync(ct).ConfigureAwait(false);
                            try
                            {
                                n = await open.File.WriteAsync(offset, data, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                f.Turn.Leave();
                            }
                            if (n < 0 || n > count) throw new InvalidOperationException($"a write of {count} bytes returned {n}");
                            Interlocked.Add(ref export.BytesWritten, n);
                            return new Writer().U32((uint)n);
                        }
                        finally
                        {
                            Release(open);
                        }
                    }
                    case Tfsync:
                    {
                        // A directory, or no file: nothing to do on this side
                        var f = GetFid(r.U32());
                        var open = Use(f);
                        if (open is null) return new Writer();
                        try
                        {
                            await f.Turn.EnterAsync(ct).ConfigureAwait(false);
                            try
                            {
                                await open.File.FlushAsync(ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                f.Turn.Leave();
                            }
                            return new Writer();
                        }
                        finally
                        {
                            Release(open);
                        }
                    }
                    case Tlock:
                        // Locks are the guest's own: its kernel checks conflicts before asking
                        GetFid(r.U32());
                        return new Writer().U8(0);
                    case Tgetlock:
                    {
                        GetFid(r.U32());
                        r.U8();
                        ulong start = r.U64(), length = r.U64();
                        uint procId = r.U32();
                        string client = r.Str();
                        return new Writer().U8(2).U64(start).U64(length).U32(procId).Str(client); // F_UNLCK
                    }
                    case Txattrwalk:
                    case Txattrcreate:
                        throw new FileSystemException(LinuxErrno.EOPNOTSUPP); // no extended attributes
                    default:
                        throw new FileSystemException(LinuxErrno.EOPNOTSUPP, $"unknown message type {type}");
                }
            }
            catch (Exception ex)
            {
                return Failed(type, request, ex);
            }
        }

        /// <summary>O_TRUNC of an open: the file's truncation to 0, in order with its writes.</summary>
        private static async ValueTask TruncateAsync(Fid f, OpenFile open, CancellationToken cancellationToken)
        {
            await f.Turn.EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await open.File.SetLengthAsync(0, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                f.Turn.Leave();
            }
        }
    }
}

/// <summary>A fid as a snapshot keeps it (upstream P9FidSnapshot).</summary>
internal sealed record P9FidSnapshot(uint Fid, string Path, ManagedFileType Type)
{
    /// <summary>The guest user of the attach the fid comes from.</summary>
    public uint UserId { get; init; } = 1000;
    /// <summary>An open regular file, and how it was opened.</summary>
    public bool Open { get; init; }
    public bool Read { get; init; }
    public bool Write { get; init; }
    public bool Append { get; init; }
    /// <summary>The guest reads and writes it without its page cache.</summary>
    public bool Direct { get; init; }
    /// <summary>The guest unlinked or replaced it while open: ESTALE after a restore.</summary>
    public bool Orphan { get; init; }
    /// <summary>The guest removed or replaced its path or a directory above it: its path operations answer ESTALE.</summary>
    public bool Gone { get; init; }
    /// <summary>A directory listing being read.</summary>
    public IReadOnlyList<(string Name, ManagedFileType Type)>? Listing { get; init; }
}

/// <summary>A file open before a snapshot that a restore could not open again: every operation answers ESTALE.</summary>
internal sealed class StaleFile(string path, string why) : ManagedFile
{
    private FileSystemException Stale() => new(LinuxErrno.ESTALE, $"{path}: the file open before the snapshot cannot be opened again ({why})");
    public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken) => ValueTask.FromException<int>(Stale());
    public override ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => ValueTask.FromException<int>(Stale());
    public override ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken) => ValueTask.FromException<ManagedFileInfo?>(Stale());
    public override ValueTask SetLengthAsync(long length, CancellationToken cancellationToken) => ValueTask.FromException(Stale());
    public override ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.FromException(Stale());
}

/// <summary>
/// A file open before a snapshot whose open again by path was still running when the restored kernel started (a
/// <see cref="ManagedFileSystem"/> that opens asynchronously): each call waits for it, then goes to the file it opened.
/// </summary>
internal sealed class ReopeningFile(Task<ManagedFile> opening, CancellationTokenSource cancel) : ManagedFile
{
    /// <summary>It could not be opened again (a snapshot keeps it as unlinked).</summary>
    public bool Stale => opening.IsCompletedSuccessfully && opening.Result is StaleFile;

    // The open never fails: a file it could not open is a StaleFile
    private async ValueTask<ManagedFile> FileAsync(CancellationToken cancellationToken)
        => await opening.WaitAsync(cancellationToken).ConfigureAwait(false);

    public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        => await (await FileAsync(cancellationToken).ConfigureAwait(false)).ReadAsync(offset, buffer, cancellationToken).ConfigureAwait(false);

    public override async ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => await (await FileAsync(cancellationToken).ConfigureAwait(false)).WriteAsync(offset, data, cancellationToken).ConfigureAwait(false);

    public override async ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken)
        => await (await FileAsync(cancellationToken).ConfigureAwait(false)).GetInfoAsync(cancellationToken).ConfigureAwait(false);

    public override async ValueTask SetLengthAsync(long length, CancellationToken cancellationToken)
        => await (await FileAsync(cancellationToken).ConfigureAwait(false)).SetLengthAsync(length, cancellationToken).ConfigureAwait(false);

    public override async ValueTask FlushAsync(CancellationToken cancellationToken)
        => await (await FileAsync(cancellationToken).ConfigureAwait(false)).FlushAsync(cancellationToken).ConfigureAwait(false);

    public override async ValueTask DisposeAsync()
    {
        // An open still running is given up
        cancel.Cancel();
        var file = await opening.ConfigureAwait(false);
        await file.DisposeAsync().ConfigureAwait(false);
        cancel.Dispose();
    }
}
