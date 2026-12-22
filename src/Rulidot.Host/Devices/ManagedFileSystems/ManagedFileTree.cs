using System.Text;

namespace Rulidot.Devices;

/// <summary>
/// A file system in memory (upstream's <c>MemoryFs</c>) that the host fills and reads and the guest reads and changes:
/// directories, files of bytes, computed files, files the application opens itself, and symbolic links.
/// </summary>
/// <remarks>
/// <para>
/// The host's methods (<see cref="WriteFile(string, string, UnixFileMode?)"/>, <see cref="ReadFile"/>,
/// <see cref="CreateDirectory"/>, <see cref="Delete"/>, <see cref="Move"/>, ...) take paths from the tree's root ("/a/b",
/// or "a/b"), make the parent directories of a name they create, and report nothing. What the guest changes through
/// the mount is reported to <see cref="Changed"/>.
/// </para>
/// <para>
/// A file of bytes has a version that changes with its data, so the guest reads it through its page cache as it does a
/// host file. A computed file (<see cref="WriteFile(string, Func{string}, UnixFileMode?)"/>) is evaluated once per
/// open: the open file serves that result, and says it is empty by path (as the files of /proc do); it is read-only for
/// the guest. A file the application opens (<see cref="AddFile(string, Func{ManagedFileOpenContext, ManagedFile}, UnixFileMode?)"/>)
/// is whatever its <see cref="ManagedFile"/> does, such as <see cref="ManagedFile.FromPipe"/>'s exchange. Neither has a
/// version, so each of the guest's reads reaches it.
/// </para>
/// <para>
/// An open file keeps its file after the path is renamed or deleted. The host's write of a path that is a file keeps
/// that file (its inode number and open files) and gives it the new content. Safe for concurrent use; every method
/// completes synchronously, but the open of a file added with an asynchronous open.
/// </para>
/// </remarks>
public sealed class ManagedFileTree : ManagedFileSystem
{
    private const uint DefaultOwner = 1000;
    private const UnixFileMode StoredMode = (UnixFileMode)0x1A4, ComputedMode = (UnixFileMode)0x124, DirectoryMode = (UnixFileMode)0x1ED,
        LinkMode = (UnixFileMode)0x1FF;

    private readonly Lock _lock = new();
    private readonly Node _root;
    private ulong _nextInode = 2;

    /// <summary>An empty tree: its root, a directory of mode 0755 owned by 1000:1000.</summary>
    public ManagedFileTree()
    {
        var now = DateTimeOffset.UtcNow;
        _root = new Node(ManagedFileType.Directory, 1, DirectoryMode)
        {
            AccessTime = now,
            WriteTime = now,
            ChangeTime = now,
            Children = new(StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// A change the guest made through a mount (not the host's own). Raised on the thread of the guest's request after
    /// the change, outside the tree's lock: keep it short, as the guest's call waits for it. An exception from a
    /// handler is ignored.
    /// </summary>
    public event EventHandler<ManagedFileTreeChange>? Changed;

    // ---- The host's side ----

    /// <summary>Creates or replaces the file at <paramref name="path"/> with <paramref name="text"/> in UTF-8.</summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0644.</param>
    public void WriteFile(string path, string text, UnixFileMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] data = Encoding.UTF8.GetBytes(text);
        Put(path, n => n.Store(data), StoredMode, mode);
    }

    /// <summary>Creates or replaces the file at <paramref name="path"/> with a copy of <paramref name="data"/>.</summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0644.</param>
    public void WriteFile(string path, ReadOnlySpan<byte> data, UnixFileMode? mode = null)
    {
        byte[] copy = data.ToArray();
        Put(path, n => n.Store(copy), StoredMode, mode);
    }

    /// <summary>
    /// Makes the file at <paramref name="path"/> a computed one: each open evaluates <paramref name="compute"/> (UTF-8),
    /// and the open file serves that result. <see cref="ReadFile"/> evaluates it too.
    /// </summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0444.</param>
    public void WriteFile(string path, Func<string> compute, UnixFileMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        Put(path, n => n.Computed(() => Encoding.UTF8.GetBytes(compute())), ComputedMode, mode);
    }

    /// <summary>
    /// Makes the file at <paramref name="path"/> a computed one: each open evaluates <paramref name="compute"/>, and the
    /// open file serves that result. <see cref="ReadFile"/> evaluates it too.
    /// </summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0444.</param>
    public void WriteFile(string path, Func<byte[]> compute, UnixFileMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        Put(path, n => n.Computed(compute), ComputedMode, mode);
    }

    /// <summary>
    /// Makes the file at <paramref name="path"/> one that <paramref name="open"/> opens: each of the guest's opens calls
    /// it (throw a <see cref="FileSystemException"/> to refuse), and the guest's reads, writes and truncations go to the
    /// file it returns.
    /// </summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0644.</param>
    public void AddFile(string path, Func<ManagedFileOpenContext, ManagedFile> open, UnixFileMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        AddFile(path, (context, _) => new ValueTask<ManagedFile>(open(context)), mode);
    }

    /// <summary>
    /// Makes the file at <paramref name="path"/> one that <paramref name="open"/> opens: each of the guest's opens awaits
    /// it (its token is cancelled when the guest's caller is killed), and the guest's reads, writes and truncations go
    /// to the file it returns.
    /// </summary>
    /// <param name="mode">Its permission bits; null: what the file there had, else 0644.</param>
    public void AddFile(string path, Func<ManagedFileOpenContext, CancellationToken, ValueTask<ManagedFile>> open, UnixFileMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        Put(path, n => n.Opened(open), StoredMode, mode);
    }

    /// <summary>A file's bytes (a copy; a computed file evaluated). EINVAL for a file the application opens.</summary>
    public byte[] ReadFile(string path)
    {
        Func<byte[]> compute;
        lock (_lock)
        {
            var n = Lookup(path);
            if (n.Type != ManagedFileType.File) throw new FileSystemException(n.Type == ManagedFileType.Directory ? LinuxErrno.EISDIR : LinuxErrno.EINVAL, path);
            if (n.Data is not null) return n.Data.AsSpan(0, n.Size).ToArray();
            compute = n.Compute ?? throw new FileSystemException(LinuxErrno.EINVAL, $"{path}: the application opens it");
        }
        return compute();
    }

    /// <summary>A file's text (UTF-8; a computed file evaluated).</summary>
    public string ReadText(string path) => Encoding.UTF8.GetString(ReadFile(path));

    /// <summary>Creates a directory and its parents; nothing if it exists (ENOTDIR if a name on the way is not a directory).</summary>
    /// <param name="mode">The permission bits of the directories it makes; null: 0755.</param>
    public void CreateDirectory(string path, UnixFileMode? mode = null)
    {
        lock (_lock) MakeDirectories(Parts(path), path, mode ?? DirectoryMode);
    }

    /// <summary>Creates or replaces a symbolic link at <paramref name="path"/> to <paramref name="target"/>.</summary>
    public void CreateSymbolicLink(string path, string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        lock (_lock)
        {
            var parts = Parts(path);
            if (parts.Length == 0) throw new FileSystemException(LinuxErrno.EEXIST, "/");
            var dir = MakeDirectories(parts[..^1], path, DirectoryMode);
            string name = parts[^1];
            if (dir.Children!.TryGetValue(name, out var old))
            {
                if (old.Type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
                Unlink(dir, name, old);
            }
            dir.Children[name] = NewNode(ManagedFileType.SymbolicLink, LinkMode, target);
            Touch(dir);
        }
    }

    /// <summary>
    /// Deletes a file, link or directory; a directory that is not empty only with <paramref name="recursive"/>
    /// (ENOTEMPTY). False when nothing is there.
    /// </summary>
    public bool Delete(string path, bool recursive = false)
    {
        lock (_lock)
        {
            var parts = Parts(path);
            if (parts.Length == 0) throw new FileSystemException(LinuxErrno.EBUSY, "the root");
            if (Find(parts[..^1]) is not { Children: { } children } dir || !children.TryGetValue(parts[^1], out var n)) return false;
            if (n.Children is { Count: > 0 } && !recursive) throw new FileSystemException(LinuxErrno.ENOTEMPTY, path);
            Unlink(dir, parts[^1], n);
            return true;
        }
    }

    /// <summary>Moves a file, link or directory, replacing what is at <paramref name="to"/> as rename(2) does.</summary>
    public void Move(string from, string to)
    {
        lock (_lock) Rename(Parts(from), from, Parts(to), to);
    }

    /// <summary>The names in a directory.</summary>
    public IReadOnlyList<string> GetNames(string path = "/")
    {
        lock (_lock)
        {
            var n = Lookup(path);
            return n.Children is { } children ? [.. children.Keys] : throw new FileSystemException(LinuxErrno.ENOTDIR, path);
        }
    }

    /// <summary>What the guest's stat(2) shows of a path, or null when there is nothing.</summary>
    public ManagedFileInfo? GetInfo(string path)
    {
        lock (_lock) return Find(path) is { } n ? Info(n) : null;
    }

    public bool Exists(string path)
    {
        lock (_lock) return Find(path) is not null;
    }

    // ---- The guest's side ----

    public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
    {
        lock (_lock) return new(Info(Lookup(path)));
    }

    internal override bool FreshListings => true;

    internal override ValueTask<ManagedFileInfo?> FindInfoAsync(string path, CancellationToken cancellationToken)
    {
        lock (_lock) return new(TryLookup(path) is { } n ? Info(n) : null);
    }

    public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var n = Lookup(path);
            if (n.Children is not { } children) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
            var entries = new ManagedDirectoryEntry[children.Count];
            int i = 0;
            foreach (var (name, c) in children) entries[i++] = new ManagedDirectoryEntry(name, c.Type) { InodeNumber = c.Inode };
            return new(entries);
        }
    }

    public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        Func<byte[]>? compute;
        Func<ManagedFileOpenContext, CancellationToken, ValueTask<ManagedFile>>? open;
        Node n;
        lock (_lock)
        {
            n = Lookup(path);
            if (n.Type != ManagedFileType.File) throw new FileSystemException(LinuxErrno.EISDIR, path);
            if (n.Data is not null) return new(new StoredFile(this, n, path, context.Append));
            compute = n.Compute;
            open = n.Open;
        }
        if (open is not null) return open(context, cancellationToken);
        if (context.Access != FileAccess.Read) throw new FileSystemException(LinuxErrno.EACCES, $"{path} is computed");
        return new(new ComputedFile(this, n, compute!()));
    }

    public override ValueTask<ManagedFile> CreateAsync(string path, UnixFileMode mode, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        Node n;
        lock (_lock)
        {
            var (dir, name) = DirOf(Parts(path), path);
            if (dir.Children!.ContainsKey(name)) throw new FileSystemException(LinuxErrno.EEXIST, path);
            n = NewNode(ManagedFileType.File, mode & (UnixFileMode)0xFFF);
            n.Store([]);
            dir.Children[name] = n;
            Touch(dir);
        }
        Raise(ManagedFileTreeChangeKind.Created, path);
        return new(new StoredFile(this, n, path, context.Append));
    }

    public override ValueTask CreateDirectoryAsync(string path, UnixFileMode mode, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var (dir, name) = DirOf(Parts(path), path);
            if (dir.Children!.ContainsKey(name)) throw new FileSystemException(LinuxErrno.EEXIST, path);
            dir.Children[name] = NewNode(ManagedFileType.Directory, mode & (UnixFileMode)0xFFF);
            Touch(dir);
        }
        Raise(ManagedFileTreeChangeKind.DirectoryCreated, path);
        return default;
    }

    public override ValueTask CreateSymbolicLinkAsync(string path, string target, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var (dir, name) = DirOf(Parts(path), path);
            if (dir.Children!.ContainsKey(name)) throw new FileSystemException(LinuxErrno.EEXIST, path);
            dir.Children[name] = NewNode(ManagedFileType.SymbolicLink, LinkMode, target);
            Touch(dir);
        }
        Raise(new(ManagedFileTreeChangeKind.SymbolicLinkCreated, path) { LinkTarget = target });
        return default;
    }

    public override ValueTask<string> ReadSymbolicLinkAsync(string path, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var n = Lookup(path);
            return new(n.Target ?? throw new FileSystemException(LinuxErrno.EINVAL, path));
        }
    }

    public override ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var (dir, name) = DirOf(Parts(path), path);
            if (!dir.Children!.TryGetValue(name, out var n)) throw new FileSystemException(LinuxErrno.ENOENT, path);
            if (directory && n.Type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
            if (!directory && n.Type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
            if (n.Children is { Count: > 0 }) throw new FileSystemException(LinuxErrno.ENOTEMPTY, path);
            Unlink(dir, name, n);
        }
        Raise(ManagedFileTreeChangeKind.Deleted, path);
        return default;
    }

    public override ValueTask RenameAsync(string from, string to, CancellationToken cancellationToken)
    {
        lock (_lock) Rename(Parts(from), from, Parts(to), to);
        Raise(new(ManagedFileTreeChangeKind.Renamed, from) { NewPath = to });
        return default;
    }

    public override ValueTask SetInfoAsync(string path, ManagedFileChanges changes, CancellationToken cancellationToken)
    {
        lock (_lock) SetInfo(Lookup(path), changes, path);
        Raise(changes.Size is not null ? ManagedFileTreeChangeKind.Truncated : ManagedFileTreeChangeKind.AttributesChanged, path);
        return default;
    }

    public override ValueTask<ManagedFileSystemStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        long bytes = 0;
        lock (_lock) Count(_root, ref bytes);
        ulong used = (ulong)((bytes + 4095) / 4096);
        ulong blocks = Math.Max(1UL << 18, used * 2);
        return new(new ManagedFileSystemStats(blocks, blocks - used, blocks - used));

        static void Count(Node n, ref long bytes)
        {
            if (n.Data is not null) bytes += n.Size;
            if (n.Children is { } children)
                foreach (var c in children.Values) Count(c, ref bytes);
        }
    }

    // ---- Nodes ----

    /// <summary>A file, directory or link; its fields are under the tree's lock.</summary>
    private sealed class Node(ManagedFileType type, ulong inode, UnixFileMode mode)
    {
        public readonly ManagedFileType Type = type;
        public readonly ulong Inode = inode;
        public UnixFileMode Mode = mode;
        public uint UserId = DefaultOwner, GroupId = DefaultOwner;
        public DateTimeOffset AccessTime, WriteTime, ChangeTime;
        /// <summary>Changes with a file's data (never 0).</summary>
        public uint Version = 1;
        // A file: its bytes (Data, of which Size are valid), a computation, or the application's open
        public byte[]? Data;
        public int Size;
        public Func<byte[]>? Compute;
        public Func<ManagedFileOpenContext, CancellationToken, ValueTask<ManagedFile>>? Open;
        public Dictionary<string, Node>? Children;
        public string? Target;

        public void Store(byte[] data)
        {
            (Data, Size, Compute, Open) = (data, data.Length, null, null);
        }

        public void Computed(Func<byte[]> compute)
        {
            (Data, Size, Compute, Open) = (null, 0, compute, null);
        }

        public void Opened(Func<ManagedFileOpenContext, CancellationToken, ValueTask<ManagedFile>> open)
        {
            (Data, Size, Compute, Open) = (null, 0, null, open);
        }
    }

    private Node NewNode(ManagedFileType type, UnixFileMode mode, string? target = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Node(type, _nextInode++, mode)
        {
            AccessTime = now,
            WriteTime = now,
            ChangeTime = now,
            Children = type == ManagedFileType.Directory ? new(StringComparer.Ordinal) : null,
            Target = target,
        };
    }

    private ManagedFileInfo Info(Node n, long? size = null) => new(n.Type)
    {
        Mode = n.Mode,
        Size = size ?? n.Type switch
        {
            ManagedFileType.Directory => 4096,
            ManagedFileType.SymbolicLink => Encoding.UTF8.GetByteCount(n.Target!),
            _ => n.Size,
        },
        UserId = n.UserId,
        GroupId = n.GroupId,
        LastAccessTime = n.AccessTime,
        LastWriteTime = n.WriteTime,
        ChangeTime = n.ChangeTime,
        InodeNumber = n.Inode,
        // Only bytes kept here are cached by the guest
        Version = n.Data is not null ? n.Version : null,
    };

    /// <summary>The names of a path (empty for the root). A host's path may leave out the first "/", and have "." and empty parts.</summary>
    private static string[] Parts(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == ".." || p.Contains('\0')) throw new ArgumentException($"\"{path}\": a path of the tree has no \"..\" part or NUL", nameof(path));
            if (Encoding.UTF8.GetByteCount(p) > 255) throw new ArgumentException($"\"{path}\": a name longer than 255 bytes", nameof(path));
            parts.Add(p);
        }
        return [.. parts];
    }

    private Node Lookup(string[] parts, string path)
    {
        var n = _root;
        foreach (var part in parts)
        {
            if (n.Children is not { } children) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
            if (!children.TryGetValue(part, out var c)) throw new FileSystemException(LinuxErrno.ENOENT, path);
            n = c;
        }
        return n;
    }

    private Node? Find(string[] parts)
    {
        var n = _root;
        foreach (var part in parts)
        {
            if (n.Children is not { } children || !children.TryGetValue(part, out var c)) return null;
            n = c;
        }
        return n;
    }

    /// <summary>The node at <paramref name="path"/>: ENOENT when there is none, ENOTDIR when a name on the way is not a directory.</summary>
    private Node Lookup(string path) => Walk(path, missing: true, notDirectory: true)!;

    /// <summary><see cref="Lookup(string)"/>, with null where it fails with ENOENT.</summary>
    private Node? TryLookup(string path) => Walk(path, missing: false, notDirectory: true);

    /// <summary>The node at <paramref name="path"/>, or null.</summary>
    private Node? Find(string path) => Walk(path, missing: false, notDirectory: false);

    /// <summary>
    /// <see cref="Lookup(string[], string)"/> (<paramref name="missing"/>, <paramref name="notDirectory"/>: its errors
    /// are thrown, else null) or <see cref="Find(string[])"/> of the path's <see cref="Parts"/>, without the names as
    /// strings: the guest's lookups come here.
    /// </summary>
    private Node? Walk(string path, bool missing, bool notDirectory)
    {
        ArgumentNullException.ThrowIfNull(path);
        // The names are checked first, as Parts checks them
        ReadOnlySpan<char> chars = path;
        foreach (var range in chars.Split('/'))
        {
            var part = chars[range];
            if (part.Length == 0 || part is ".") continue;
            if (part is ".." || part.Contains('\0')) throw new ArgumentException($"\"{path}\": a path of the tree has no \"..\" part or NUL", nameof(path));
            if (Encoding.UTF8.GetByteCount(part) > 255) throw new ArgumentException($"\"{path}\": a name longer than 255 bytes", nameof(path));
        }
        var n = _root;
        foreach (var range in chars.Split('/'))
        {
            var part = chars[range];
            if (part.Length == 0 || part is ".") continue;
            if (n.Children is not { } children) return notDirectory ? throw new FileSystemException(LinuxErrno.ENOTDIR, path) : null;
            if (!children.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(part, out var c)) return missing ? throw new FileSystemException(LinuxErrno.ENOENT, path) : null;
            n = c;
        }
        return n;
    }

    /// <summary>The directory a name is made or removed in, and the name.</summary>
    private (Node Dir, string Name) DirOf(string[] parts, string path)
    {
        if (parts.Length == 0) throw new FileSystemException(LinuxErrno.EBUSY, "the root");
        var dir = Lookup(parts[..^1], path);
        if (dir.Children is null) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
        return (dir, parts[^1]);
    }

    private Node MakeDirectories(string[] parts, string path, UnixFileMode mode)
    {
        var n = _root;
        foreach (var part in parts)
        {
            if (!n.Children!.TryGetValue(part, out var c))
            {
                c = NewNode(ManagedFileType.Directory, mode);
                n.Children[part] = c;
                Touch(n);
            }
            else if (c.Type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
            n = c;
        }
        return n;
    }

    /// <summary>The host's write of a file: the file there keeps its node and takes the content; another name is made.</summary>
    private void Put(string path, Action<Node> content, UnixFileMode defaultMode, UnixFileMode? mode)
    {
        lock (_lock)
        {
            var parts = Parts(path);
            if (parts.Length == 0) throw new FileSystemException(LinuxErrno.EISDIR, "/");
            var dir = MakeDirectories(parts[..^1], path, DirectoryMode);
            string name = parts[^1];
            if (dir.Children!.TryGetValue(name, out var old))
            {
                if (old.Type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
                if (old.Type == ManagedFileType.File)
                {
                    content(old);
                    if (mode is { } m) old.Mode = m & (UnixFileMode)0xFFF;
                    DataChanged(old);
                    return;
                }
                Unlink(dir, name, old);
            }
            var n = NewNode(ManagedFileType.File, (mode ?? defaultMode) & (UnixFileMode)0xFFF);
            content(n);
            dir.Children[name] = n;
            Touch(dir);
        }
    }

    private static void Touch(Node dir)
    {
        dir.WriteTime = dir.ChangeTime = DateTimeOffset.UtcNow;
        Bump(dir);
    }

    private static void DataChanged(Node n)
    {
        n.WriteTime = n.ChangeTime = DateTimeOffset.UtcNow;
        Bump(n);
    }

    private static void Bump(Node n) => n.Version = n.Version == uint.MaxValue ? 1 : n.Version + 1;

    private static void Unlink(Node dir, string name, Node n)
    {
        dir.Children!.Remove(name);
        n.ChangeTime = DateTimeOffset.UtcNow;
        Touch(dir);
    }

    private void Rename(string[] fromParts, string from, string[] toParts, string to)
    {
        var (fromDir, fromName) = DirOf(fromParts, from);
        var (toDir, toName) = DirOf(toParts, to);
        if (!fromDir.Children!.TryGetValue(fromName, out var n)) throw new FileSystemException(LinuxErrno.ENOENT, from);
        if (n.Type == ManagedFileType.Directory)
        {
            // Not into itself: no directory on the way to the new name is the one moved
            var p = _root;
            foreach (var part in toParts[..^1])
            {
                if (p == n) break;
                p = p.Children![part];
            }
            if (p == n) throw new FileSystemException(LinuxErrno.EINVAL, $"{from} into itself");
        }
        if (toDir.Children!.TryGetValue(toName, out var old))
        {
            if (old == n) return;
            if (old.Type == ManagedFileType.Directory && n.Type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, to);
            if (old.Type != ManagedFileType.Directory && n.Type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, to);
            if (old.Children is { Count: > 0 }) throw new FileSystemException(LinuxErrno.ENOTEMPTY, to);
            Unlink(toDir, toName, old);
        }
        fromDir.Children.Remove(fromName);
        toDir.Children[toName] = n;
        n.ChangeTime = DateTimeOffset.UtcNow;
        Touch(fromDir);
        if (toDir != fromDir) Touch(toDir);
    }

    private static void SetInfo(Node n, ManagedFileChanges changes, string path)
    {
        if (changes.Size is { } size)
        {
            if (n.Type != ManagedFileType.File) throw new FileSystemException(n.Type == ManagedFileType.Directory ? LinuxErrno.EISDIR : LinuxErrno.EINVAL, path);
            if (n.Compute is not null) throw new FileSystemException(LinuxErrno.EACCES, $"{path} is computed");
            // A file the application opens ignores it, as the files of /proc do
            if (n.Data is not null) Truncate(n, size);
        }
        if (changes.Mode is { } mode) n.Mode = mode & (UnixFileMode)0xFFF;
        if (changes.UserId is { } uid) n.UserId = uid;
        if (changes.GroupId is { } gid) n.GroupId = gid;
        if (changes.LastAccessTime is { } atime) n.AccessTime = atime;
        if (changes.LastWriteTime is { } mtime)
        {
            n.WriteTime = mtime;
            Bump(n);
        }
        n.ChangeTime = DateTimeOffset.UtcNow;
    }

    private static void Ensure(Node n, long size)
    {
        if (size > Array.MaxLength) throw new FileSystemException(LinuxErrno.EFBIG);
        if (size <= n.Data!.Length) return;
        var data = new byte[Math.Max(size, Math.Max(Math.Min((long)n.Data.Length * 2, Array.MaxLength), 4096))];
        n.Data.AsSpan(0, n.Size).CopyTo(data);
        n.Data = data;
    }

    private static void Truncate(Node n, long size)
    {
        if (size < 0) throw new FileSystemException(LinuxErrno.EINVAL);
        if (size > n.Size)
        {
            Ensure(n, size);
            n.Data.AsSpan(n.Size, (int)size - n.Size).Clear();
        }
        n.Size = (int)size;
        DataChanged(n);
    }

    private static int Write(Node n, long offset, ReadOnlySpan<byte> data)
    {
        long end = offset + data.Length;
        Ensure(n, end);
        if (offset > n.Size) n.Data.AsSpan(n.Size, (int)offset - n.Size).Clear();
        data.CopyTo(n.Data.AsSpan((int)offset));
        n.Size = (int)Math.Max(n.Size, end);
        DataChanged(n);
        return data.Length;
    }

    /// <summary>A change of <paramref name="kind"/> at <paramref name="path"/>, made only for a listener (a write raises one each time).</summary>
    private void Raise(ManagedFileTreeChangeKind kind, string path)
    {
        if (Changed is not null) Raise(new ManagedFileTreeChange(kind, path));
    }

    private void Raise(ManagedFileTreeChange change)
    {
        try
        {
            Changed?.Invoke(this, change);
        }
        catch
        {
            // A listener's failure is not the guest's
        }
    }

    // ---- Open files ----

    /// <summary>A file of bytes kept in the tree, open: it reads and writes the node, wherever its name went.</summary>
    private sealed class StoredFile(ManagedFileTree tree, Node node, string path, bool append) : ManagedFile
    {
        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            lock (tree._lock)
            {
                // The host made it another kind of file meanwhile: nothing more to read here
                if (node.Data is null || offset >= node.Size) return new(0);
                int n = Math.Min(node.Size - (int)offset, buffer.Length);
                node.Data.AsSpan((int)offset, n).CopyTo(buffer.Span);
                node.AccessTime = DateTimeOffset.UtcNow;
                return new(n);
            }
        }

        public override ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            int n;
            lock (tree._lock)
            {
                if (node.Data is null) throw new FileSystemException(LinuxErrno.EACCES, $"{path} is no longer a file of bytes");
                // O_APPEND: at the end as it is here (the guest's idea of it may be a second old)
                n = Write(node, append ? node.Size : offset, data.Span);
            }
            tree.Raise(ManagedFileTreeChangeKind.Written, path);
            return new(n);
        }

        public override ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken)
        {
            lock (tree._lock) return new(tree.Info(node));
        }

        public override ValueTask SetLengthAsync(long length, CancellationToken cancellationToken)
        {
            lock (tree._lock)
            {
                if (node.Data is null) return default;
                Truncate(node, length);
            }
            tree.Raise(ManagedFileTreeChangeKind.Truncated, path);
            return default;
        }
    }

    /// <summary>A computed file, open: the result of one evaluation.</summary>
    private sealed class ComputedFile(ManagedFileTree tree, Node node, byte[] data) : ManagedFile
    {
        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (offset >= data.Length) return new(0);
            int n = Math.Min(data.Length - (int)offset, buffer.Length);
            data.AsSpan((int)offset, n).CopyTo(buffer.Span);
            return new(n);
        }

        // Its own size, without a version (the guest keeps reading it uncached)
        public override ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken)
        {
            lock (tree._lock) return new(tree.Info(node, data.Length) with { Version = null });
        }
    }
}

/// <summary>What the guest changed in a <see cref="ManagedFileTree"/>.</summary>
public enum ManagedFileTreeChangeKind
{
    /// <summary>A file was created (an open with O_CREAT).</summary>
    Created,
    /// <summary>A file was written to.</summary>
    Written,
    /// <summary>A file's size was set (truncate(2), ftruncate(2), a shell's <c>&gt;</c>).</summary>
    Truncated,
    /// <summary>A mode, owner or time was set.</summary>
    AttributesChanged,
    DirectoryCreated,
    SymbolicLinkCreated,
    /// <summary>A file, link or empty directory was deleted.</summary>
    Deleted,
    /// <summary>A name was moved to <see cref="ManagedFileTreeChange.NewPath"/>.</summary>
    Renamed,
}

/// <summary>A change the guest made in a <see cref="ManagedFileTree"/> (<see cref="ManagedFileTree.Changed"/>).</summary>
/// <param name="Path">The path changed; of a file written through an open file, the path it was opened at.</param>
public sealed record ManagedFileTreeChange(ManagedFileTreeChangeKind Kind, string Path)
{
    /// <summary><see cref="ManagedFileTreeChangeKind.Renamed"/>: the new path.</summary>
    public string? NewPath { get; init; }

    /// <summary><see cref="ManagedFileTreeChangeKind.SymbolicLinkCreated"/>: the link's target.</summary>
    public string? LinkTarget { get; init; }
}
