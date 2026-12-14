// Managed file systems (docs/managed-file-systems.md): file trees that the host's C# serves to the guest, in the
// shapes of https://github.com/mayuki/Rulidot/issues/14. Each part mounts a file system, runs a few commands in the
// guest and prints what they printed:
//
//   1. a tree in memory: files of the host, a computed file, an exchange (write a prompt, read the answer through the
//      same descriptor) and an endless log that the host publishes lines to;
//   2. a file system of its own: the entries of a cache listed as directories, each serialized when it is read;
//   3. a wormhole: one file system mounted in two machines, a Channel<T> carrying what one writes to the other's reads.
//
// Run it from the repository, which has the kernel: dotnet run -c Release --project samples/Rulidot.Samples.FileSystems
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Rulidot;
using Rulidot.Devices;

var options = new LinuxMachineOptions { MemoryMiB = 128 };
Console.WriteLine("Starting a machine (the base shell)...");
await using var machine = LinuxMachine.Create(options);
await machine.StartAsync();

// ---- 1. A tree in memory ----
Console.WriteLine("\n# 1. A tree in memory at /srv/tools");
var events = new Broadcast();
var tools = new ManagedFileTree();
tools.WriteFile("/README", "Files served by the host's C#.\n");
tools.WriteFile("/now", () => DateTimeOffset.Now.ToString("O") + "\n");            // evaluated at each open
tools.AddFile("/magic/upper", _ => ManagedFile.FromPipe(UpperAsync));             // an exchange
tools.AddFile("/streams/events.jsonl", _ => ManagedFile.FromPipe(events.ServeAsync)); // an endless log
tools.Changed += (_, c) => Console.WriteLine($"  [host] the guest: {c.Kind} {c.Path}{(c.NewPath is { } to ? $" -> {to}" : "")}");
await using (await machine.MountAsync(tools, "/srv/tools"))
{
    await RunAsync(machine, "ls -lR /srv/tools; cat /srv/tools/README /srv/tools/now");
    await RunAsync(machine, "exec 3<>/srv/tools/magic/upper; echo 'a prompt for the host' >&3; head -n 1 <&3");
    await RunAsync(machine, "mkdir /srv/tools/notes && echo 'written in the guest' > /srv/tools/notes/a.txt && mv /srv/tools/notes/a.txt /srv/tools/notes/b.txt");
    Console.WriteLine($"  [host] /notes/b.txt has: {tools.ReadText("/notes/b.txt").TrimEnd()}");

    // The guest reads the log while the host publishes to it
    var reading = RunAsync(machine, "head -n 3 /srv/tools/streams/events.jsonl");
    await events.Subscribed;
    for (int i = 1; i <= 3; i++)
    {
        events.Publish(JsonSerializer.Serialize(new { id = i, at = DateTimeOffset.UtcNow }) + "\n");
        await Task.Delay(200);
    }
    await reading;
}

// ---- 2. A file system of its own ----
Console.WriteLine("\n# 2. A cache at /srv/cache (read-only)");
var cache = new ConcurrentDictionary<int, User>
{
    [7] = new User(7, "Ada", DateTimeOffset.UtcNow.AddMinutes(-5)),
    [42] = new User(42, "Grace", DateTimeOffset.UtcNow),
};
await using (await machine.MountAsync(new CacheFileSystem(cache), "/srv/cache", readOnly: true))
{
    await RunAsync(machine, "ls /srv/cache/keys; cat /srv/cache/keys/42/json");
    cache[99] = new User(99, "Linus", DateTimeOffset.UtcNow);
    await RunAsync(machine, "ls /srv/cache/keys; echo x > /srv/cache/keys/7/json || true"); // listings are never cached
}

// ---- 3. A wormhole between two machines ----
Console.WriteLine("\n# 3. A wormhole at /wormhole in two machines");
Console.WriteLine("Starting a second machine...");
await using var second = LinuxMachine.Create(options);
await second.StartAsync();
var wormhole = Wormhole.Create();
await using (await machine.MountAsync(wormhole, "/wormhole"))
await using (await second.MountAsync(wormhole, "/wormhole"))
{
    var reader = RunAsync(second, "head -n 3 /wormhole/raw", "second");
    await RunAsync(machine, "for i in 1 2 3; do echo \"record $i from the first machine\"; done > /wormhole/raw", "first");
    await reader;
}

static async Task RunAsync(LinuxMachine machine, string script, string? who = null)
{
    var r = await machine.ExecuteAsync("sh", ["-c", script]);
    var text = new StringBuilder($"{(who is null ? "" : who + " ")}$ {script}\n");
    text.Append(r.StandardOutput);
    if (r.StandardError.Length > 0) text.Append(r.StandardError);
    Console.Write(text);
}

// The exchange: what the guest writes comes back in capitals, for the next reads of the same descriptor
static async Task UpperAsync(IDuplexPipe pipe, CancellationToken cancellationToken)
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

sealed record User(int Id, string Name, DateTimeOffset LastSeen);

/// <summary>Lines for every reader of the log: each open subscribes, and gets the lines published from then on.</summary>
sealed class Broadcast
{
    private readonly Lock _lock = new();
    private readonly List<Channel<string>> _readers = [];
    private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A reader has opened the log.</summary>
    public Task Subscribed => _subscribed.Task;

    public void Publish(string line)
    {
        lock (_lock)
            foreach (var reader in _readers) reader.Writer.TryWrite(line);
    }

    /// <summary>One open of the log: its lines until the guest closes it (the token).</summary>
    public async Task ServeAsync(IDuplexPipe pipe, CancellationToken cancellationToken)
    {
        var lines = Channel.CreateUnbounded<string>();
        lock (_lock) _readers.Add(lines);
        _subscribed.TrySetResult();
        try
        {
            await foreach (var line in lines.Reader.ReadAllAsync(cancellationToken))
                await pipe.Output.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken);
        }
        finally
        {
            lock (_lock) _readers.Remove(lines);
        }
    }
}

/// <summary>
/// The entries of a cache as a tree, read when the guest asks: /keys lists them as directories, and /keys/ID/json
/// serializes one at each open (no version: the guest never caches it).
/// </summary>
sealed class CacheFileSystem(ConcurrentDictionary<int, User> cache) : ManagedFileSystem
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts switch
        {
            [] or ["keys"] => new(new ManagedFileInfo(ManagedFileType.Directory)),
            ["keys", var id] when Find(id) is not null => new(new ManagedFileInfo(ManagedFileType.Directory)),
            ["keys", var id, "json"] when Find(id) is { } user => new(new ManagedFileInfo(ManagedFileType.File)
            {
                Mode = (UnixFileMode)0x124,
                LastWriteTime = user.LastSeen,
            }),
            _ => throw new FileSystemException(LinuxErrno.ENOENT),
        };
    }

    public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts switch
        {
            [] => new([new ManagedDirectoryEntry("keys", ManagedFileType.Directory)]),
            ["keys"] => new([.. cache.Keys.Order().Select(id => new ManagedDirectoryEntry(id.ToString(), ManagedFileType.Directory))]),
            ["keys", var id] when Find(id) is not null => new([new ManagedDirectoryEntry("json", ManagedFileType.File)]),
            _ => throw new FileSystemException(LinuxErrno.ENOTDIR),
        };
    }

    public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        if (context.Access != FileAccess.Read) throw new FileSystemException(LinuxErrno.EACCES);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["keys", var id, "json"] || Find(id) is not { } user) throw new FileSystemException(LinuxErrno.ENOENT);
        return new(ManagedFile.FromBytes(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(user, Json) + "\n")));
    }

    private User? Find(string id) => int.TryParse(id, out int key) && cache.TryGetValue(key, out var user) ? user : null;
}

/// <summary>/raw: what is written to it is what its readers read, in any machine it is mounted in.</summary>
static class Wormhole
{
    public static ManagedFileTree Create()
    {
        var records = Channel.CreateUnbounded<byte[]>();
        var tree = new ManagedFileTree();
        tree.AddFile("/raw", context => ManagedFile.FromPipe(context.Access == FileAccess.Read
            ? async (pipe, ct) =>
            {
                // A reader takes what the writers sent, until it closes the file
                await foreach (var record in records.Reader.ReadAllAsync(ct))
                    await pipe.Output.WriteAsync(record, ct);
            }
            : async (pipe, ct) =>
            {
                // A writer's bytes, all of them up to its close (read without the token, which the close cancels)
                while (true)
                {
                    var r = await pipe.Input.ReadAsync(CancellationToken.None);
                    foreach (var segment in r.Buffer) records.Writer.TryWrite(segment.ToArray());
                    pipe.Input.AdvanceTo(r.Buffer.End);
                    if (r.IsCompleted) return;
                }
            }), (UnixFileMode)0x1B6);
        return tree;
    }
}
