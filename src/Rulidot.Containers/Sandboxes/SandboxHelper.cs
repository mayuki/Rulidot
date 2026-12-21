using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Rulidot.Containers.Sandboxes;
using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidot.Containers;

/// <summary>
/// The program to start as a container's helper process (<see cref="ContainerEngineOptions.SandboxHelper"/>): a
/// program that calls <see cref="ContainerSandboxHelper.RunAsync"/> with the arguments that follow these.
/// </summary>
/// <param name="FileName">The program.</param>
/// <param name="Arguments">Its first arguments (such as a hidden command's name); the helper's own come after them.</param>
public sealed record SandboxHelperCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>This program with the given first arguments (with <c>dotnet app.dll</c>, the app's assembly first).</summary>
    public static SandboxHelperCommand ForCurrentProcess(params string[] arguments)
    {
        string path = Environment.ProcessPath ?? throw new InvalidOperationException("this process's program is not known");
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } assembly)
            return new SandboxHelperCommand(path, [assembly, .. arguments]);
        return new SandboxHelperCommand(path, arguments);
    }
}

/// <summary>
/// A container's helper process: it runs the container's machine, so that the container outlives the process that
/// started it, and serves its control socket (start, attach, stop, kill, exec) to the engines of any process. It ends
/// when the container stops (and its restart policy does not start it again: the helper makes the restarts), unless
/// it was started for a pool of helpers kept ready (<see cref="ContainerEngineOptions.WarmSandboxHelpers"/>): such a
/// helper loads the kernel before it is given a container, and goes back to the pool when the container stops.
/// </summary>
public static class ContainerSandboxHelper
{
    /// <summary>
    /// Runs as the helper of a container: <c>--store DIR --id ID [--kernel PATH] [--no-precompile] [--no-shared-layers] [--no-templates]
    /// [--hypervisor off|auto|required] [--hypervisor-mode latency|efficiency]</c>. Writes
    /// <c>ready</c> (or <c>error: ...</c>) as the first line of standard output, which the starting engine waits for,
    /// and nothing after it.
    /// <para>
    /// With <c>--pool</c> instead of <c>--id</c>, a helper kept ready: it boots a machine as a container's and takes
    /// it apart (so that its containers take the loaded kernel), writes <c>ready</c>, then takes lines on standard
    /// input: <c>bind ID</c> makes it the helper of that container (it answers <c>ready</c> or <c>error: ...</c>, and
    /// <c>free</c> once the container has stopped), <c>exit</c> or the end of the input ends it once it has no
    /// container. While it boots its machine it writes <c>progress STAGE LOADED TOTAL</c> lines for a kernel being
    /// precompiled (TOTAL <c>-</c> when not known). <c>--no-warm-up</c>: ready at once (its first container's
    /// machine loads the kernel).
    /// </para>
    /// </summary>
    /// <returns>The process's exit code.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        string? store = null, id = null, kernel = null;
        bool precompile = true, sharedLayers = true, templates = true, pool = false, warmUp = true;
        var hypervisor = GuestCpuHypervisor.Default;
        var hypervisorMode = GuestCpuHypervisorMode.Default;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--store" when i + 1 < args.Count: store = args[++i]; break;
                case "--id" when i + 1 < args.Count: id = args[++i]; break;
                case "--kernel" when i + 1 < args.Count: kernel = args[++i]; break;
                case "--no-precompile": precompile = false; break;
                case "--no-shared-layers": sharedLayers = false; break;
                case "--no-templates": templates = false; break;
                case "--pool": pool = true; break;
                case "--no-warm-up": warmUp = false; break;
                case "--hypervisor" when i + 1 < args.Count && TryParse(args[i + 1], out hypervisor): i++; break;
                case "--hypervisor-mode" when i + 1 < args.Count && TryParse(args[i + 1], out hypervisorMode): i++; break;
                default:
                    Console.Out.WriteLine($"error: unknown argument {args[i]}");
                    return 2;
            }
        }
        if (store is null || (id is null) != pool)
        {
            Console.Out.WriteLine("error: --store DIR and --id ID (or --pool) are needed");
            return 2;
        }
        return await new HelperProcess(store, kernel, precompile, sharedLayers, templates, warmUp, hypervisor, hypervisorMode).RunAsync(id, cancellationToken);
    }

    /// <summary>The helper's arguments that tell it how its machines use the host's hypervisor (<see cref="ContainerEngineOptions.Hypervisor"/>), where the engine's options say so.</summary>
    internal static void AddHypervisorArguments(ICollection<string> arguments, ContainerEngineOptions options)
    {
        if (options.Hypervisor != GuestCpuHypervisor.Default)
        {
            arguments.Add("--hypervisor");
            arguments.Add(options.Hypervisor.ToString().ToLowerInvariant());
        }
        if (options.HypervisorMode != GuestCpuHypervisorMode.Default)
        {
            arguments.Add("--hypervisor-mode");
            arguments.Add(options.HypervisorMode.ToString().ToLowerInvariant());
        }
    }

    /// <summary>A value of one of the hypervisor's options by its name (off, auto, required; latency, efficiency), not Default.</summary>
    internal static bool TryParse<T>(string text, out T value) where T : struct, Enum
        => Enum.TryParse(text, ignoreCase: true, out value) && !int.TryParse(text, out _) && !value.Equals(default(T));
}

// The helper process: its engine, signals, and the containers it serves (one, or one after another in a pool)
internal sealed class HelperProcess(string store, string? kernel, bool precompile, bool sharedLayers, bool templates, bool warmUp,
    GuestCpuHypervisor hypervisor, GuestCpuHypervisorMode hypervisorMode)
{
    private readonly CancellationTokenSource _terminate = new();
    private volatile HelperServer? _current;

    public async Task<int> RunAsync(string? id, CancellationToken cancellationToken)
    {
        // The protocol's lines are the only output: anything else written to standard output goes to standard error
        var protocol = Console.Out;
        if (id is null) Console.SetOut(Console.Error);
        // Ctrl+C in the terminal that started it, and its closing, are not for the helper; SIGTERM stops the container
        var signals = new List<PosixSignalRegistration>();
        foreach (var signal in (PosixSignal[])[PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT, PosixSignal.SIGTERM])
        {
            try
            {
                signals.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    if (context.Signal == PosixSignal.SIGTERM)
                    {
                        _terminate.Cancel();
                        if (_current is { } server) _ = server.StopOnTermAsync();
                    }
                }));
            }
            catch (PlatformNotSupportedException) { }
        }

        ContainerEngine? engine = null;
        try
        {
            StartTrace.Mark("helper: running");
            // The kernel its container's machine will run, loaded while the store is opened and the container asked for
            _ = LinuxMachine.PreloadKernelAsync(new LinuxMachineOptions { KernelPath = kernel, Precompile = precompile });
            engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
            {
                StoreDirectory = store,
                KernelPath = kernel,
                Precompile = precompile,
                ShareImageLayers = sharedLayers,
                SandboxTemplates = templates,
                PrecompileProgress = p => _current?.Progress?.Invoke(p),
                Hypervisor = hypervisor,
                HypervisorMode = hypervisorMode,
            }, cancellationToken);
            StartTrace.Mark("helper: engine open");
            if (id is not null)
            {
                var server = new HelperServer(store, id, engine);
                _current = server;
                return (await server.ServeAsync(Say, cancellationToken)).ExitCode;
            }
            return await RunPooledAsync(engine, protocol, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Say($"error: {e.Message}");
            return 1;
        }
        finally
        {
            if (engine is not null) await engine.DisposeAsync();
            foreach (var registration in signals) registration.Dispose();
        }

        void Say(string line)
        {
            try
            {
                protocol.WriteLine(line);
                protocol.Flush();
            }
            catch (IOException) { }
        }
    }

    private async Task<int> RunPooledAsync(ContainerEngine engine, TextWriter protocol, CancellationToken cancellationToken)
    {
        // The kernel loaded and taken apart, for the containers to take
        try
        {
            if (warmUp) await engine.Containers.WarmUpAsync(p => Say($"progress {p.Stage} {p.Loaded} {(p.Total is { } total ? total : "-")}"), cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Say($"error: {e.Message}");
            return 1;
        }
        if (!Say("ready")) return 0;
        // Standard input is read all along, so that its end (the pool's process gone) is seen while a container is
        // given and not yet started too (a read of it is not cancelled: it is left behind at the end)
        var lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var inputEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var input = new StreamReader(Console.OpenStandardInput());
                while (await input.ReadLineAsync() is { } read) lines.Writer.TryWrite(read);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            finally
            {
                lines.Writer.TryComplete();
                inputEnded.TrySetResult();
            }
        }, CancellationToken.None);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _terminate.Token);
        while (true)
        {
            string? line;
            try { line = await lines.Reader.ReadAsync(stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ChannelClosedException) { return 0; }
            if (line is "exit") return 0;
            if (!line.StartsWith("bind ", StringComparison.Ordinal))
            {
                if (!Say($"error: unknown request {line}")) return 0;
                continue;
            }
            var server = new HelperServer(store, line["bind ".Length..].Trim(), engine);
            _current = server;
            var (served, _) = await server.ServeAsync(message => Say(message), cancellationToken, inputEnded.Task);
            _current = null;
            if (!served) continue;
            // Once a container has stopped: back to the pool, unless the pool has gone (its owner's end of the pipes)
            if (_terminate.IsCancellationRequested || !Say("free")) return 0;
            // What the container's machine left goes back to the system while the helper waits for the next (a next
            // container waits for it, if one comes at once): the garbage of a container is some 10 MiB, and the
            // garbage collector would let it pile up in a process that does nothing else
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        bool Say(string line)
        {
            try
            {
                protocol.WriteLine(line);
                protocol.Flush();
                return true;
            }
            catch (IOException) { return false; }
        }
    }
}

// The helper of one container: its socket and what it serves
internal sealed class HelperServer(string store, string id, ContainerEngine engine)
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly List<Attacher> _attachers = [];
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ContainerEngine _engine = engine;
    // A start in progress ends early on SIGTERM
    private readonly CancellationTokenSource _abortStart = new();
    private int _startRequested;    // 0: not yet, 1: asked for, 2: no longer waited for (GiveUpStart)
    private int _withoutCollections;    // (StartWithoutCollections's region: from the start's request to the exit's report)
    private bool _exited;
    private int _answering;    // requests whose answer is not written yet (stop, kill, resize)

    /// <summary>Where the kernel's precompile progress goes (the starting client).</summary>
    public Action<KernelPrecompileProgress>? Progress { get; private set; }

    /// <summary>
    /// Serves the container until it stops: says <c>ready</c> once its socket listens (or <c>error: ...</c>, and
    /// returns without having served it).
    /// </summary>
    /// <param name="ownerGone">Ends when the process that gave the helper the container has gone (the pool's): until
    /// the start is asked for, nobody is left to ask for it then.</param>
    public async Task<(bool Served, int ExitCode)> ServeAsync(Action<string> say, CancellationToken cancellationToken, Task? ownerGone = null)
    {
        string directory = Path.Combine(store, "containers", id);
        FileStream? helperLock = null;
        Socket? listener = null;
        string socketPath = HelperPaths.Socket(store, id);
        bool listening = false;
        try
        {
            if (id.Length < 12 || id.Any(c => !char.IsAsciiHexDigitLower(c)) || !File.Exists(Path.Combine(directory, "container.json")))
            {
                say($"error: no such container: {id}");
                return (false, 1);
            }
            // Keep other helpers out, but let AutoRemove delete the directory before this helper exits.
            helperLock = await TakeHelperLockAsync(Path.Combine(directory, "helper.lock"), cancellationToken);
            if (helperLock is null)
            {
                say($"error: container {id[..12]} already has a helper process");
                return (false, 1);
            }
            _engine.Containers.HelperSocketPath = socketPath;
            _engine.Containers.RestartOutput = Broadcast;

            Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
            if (File.Exists(socketPath)) File.Delete(socketPath);
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(64);
            _ = AcceptAsync(listener);
            listening = true;

            say("ready");
            // Nobody asked for the start in time, or nobody is left to (its client gave up, the pool's process went):
            // the helper does not wait any longer, unless the start has been asked for meanwhile (it is under way)
            var waited = Task.Delay(StartTimeout, cancellationToken);
            var asked = await Task.WhenAny(_started.Task, _done.Task, waited, ownerGone ?? Task.Delay(Timeout.Infinite, cancellationToken));
            if (asked != _started.Task && asked != _done.Task && GiveUpStart()) return (true, 0);
            int code = await _done.Task.WaitAsync(cancellationToken);
            // The answer to the stop or kill that ended the container, before the helper goes (or serves another). It
            // is written as soon as the container's end is recorded, which is what ended this wait: looked for often,
            // since the container is not another helper's to start until this one has let it go (5 s at the most)
            for (int i = 0; i < 1000 && Volatile.Read(ref _answering) > 0; i++) await Task.Delay(5, cancellationToken);
            return (true, code);
        }
        catch (Exception e) when (e is not OperationCanceledException && !listening)
        {
            say($"error: {e.Message}");
            return (false, 1);
        }
        finally
        {
            listener?.Dispose();
            if (listening) try { File.Delete(socketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _engine.Containers.HelperSocketPath = null;
            _engine.Containers.RestartOutput = null;
            helperLock?.Dispose();
        }
    }

    // How long a helper waits for the lock of a container that another helper holds. The one that served the
    // container before lets it go just after it has answered the stop that ended it, and its client, having its
    // answer, may start the container again before that (at once, where the client is a process that has a helper
    // kept ready): that start waits for it. A container that another helper serves is one that runs, whose start
    // its client refuses before it asks a helper.
    private static readonly TimeSpan HelperLockWait = TimeSpan.FromSeconds(2);

    private static async Task<FileStream?> TakeHelperLockAsync(string path, CancellationToken cancellationToken)
    {
        long waited = Environment.TickCount64;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 - waited < (long)HelperLockWait.TotalMilliseconds)
            {
                await Task.Delay(5, cancellationToken);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Stops waiting for the start, unless it has been asked for: whether it had not been.</summary>
    private bool GiveUpStart()
    {
        if (Interlocked.CompareExchange(ref _startRequested, 2, 0) == 1) return false;
        _done.TrySetResult(0);
        return true;
    }

    public async Task StopOnTermAsync()
    {
        if (GiveUpStart()) return;
        if (!_started.Task.IsCompleted)
        {
            // A start under way: it ends without the container (or with it killed, if it got that far)
            _abortStart.Cancel();
            return;
        }
        try { await _engine.Containers.StopAsync(id, timeout: null, CancellationToken.None); }
        catch (Exception) { }
    }

    private async Task AcceptAsync(Socket listener)
    {
        while (true)
        {
            Socket client;
            try { client = await listener.AcceptAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
            _ = HandleAsync(new NetworkStream(client, ownsSocket: true));
        }
    }

    private async Task HandleAsync(NetworkStream stream)
    {
        var gate = new SemaphoreSlim(1, 1);
        try
        {
            var request = await HelperFrames.ReadLineAsync<HelperRequest>(stream);
            if (request is null) return;
            bool answer = request.Op is "kill" or "stop" or "resize";
            if (answer) Interlocked.Increment(ref _answering);
            try
            {
                switch (request.Op)
                {
                    case "start":
                        await StartAsync(stream, gate);
                        break;
                    case "abandon":
                        // The client that was given the helper does not start the container after all
                        GiveUpStart();
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    case "attach":
                        await AttachAsync(stream, gate, request.Stdin);
                        break;
                    case "kill":
                        await _engine.Containers.KillAsync(id, request.Signal ?? "SIGKILL", CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    case "stop":
                        await _engine.Containers.StopAsync(id, request.TimeoutSeconds is { } t ? TimeSpan.FromSeconds(t) : null, CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    case "exec":
                        await ExecAsync(stream, gate, request);
                        break;
                    case "connect":
                        await ConnectAsync(stream, gate, request.Port);
                        break;
                    case "udp":
                        await UdpAsync(stream, gate, request);
                        break;
                    case "resize":
                        await _engine.Containers.ResizeAsync(id, new TerminalSize(request.Columns, request.Rows).Validate("terminal size"), CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    default:
                        await RespondAsync(stream, gate, new HelperResponse { Kind = "container", Error = $"unknown request {request.Op}" });
                        break;
                }
            }
            catch (Exception e) when (e is not (IOException or ObjectDisposedException or SocketException))
            {
                await RespondAsync(stream, gate, HelperResponse.From(e));
            }
            finally
            {
                if (answer) Interlocked.Decrement(ref _answering);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or JsonException or InvalidDataException) { }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private static Task RespondAsync(Stream stream, SemaphoreSlim gate, HelperResponse response)
        => HelperFrames.WriteLineAsync(stream, gate, response);

    private async Task StartAsync(Stream stream, SemaphoreSlim gate)
    {
        StartTrace.Mark("helper: start asked");
        switch (Interlocked.CompareExchange(ref _startRequested, 1, 0))
        {
            case 1:
                await RespondAsync(stream, gate, new HelperResponse { Kind = "conflict", Error = $"container {id[..12]} is already started" });
                return;
            case 2:
                await RespondAsync(stream, gate, new HelperResponse { Kind = "container", Error = $"the sandbox helper of container {id[..12]} no longer waits for its start" });
                return;
        }
        // The client sends nothing after the request: the end of its side is that it has gone (Ctrl+C in rulic run,
        // its process killed) or given up (a cancelled start). The start is then cancelled, and a container that has
        // started meanwhile is killed: nobody would attach to it, nor remove it (run --rm), and the helper would stay.
        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(_abortStart.Token);
        _ = WatchForEndAsync(stream, abandoned);
        // Precompile progress goes to the starting client
        Progress = p =>
        {
            try { RespondAsync(stream, gate, new HelperResponse { Progress = p.Stage, Loaded = p.Loaded, Total = p.Total }).GetAwaiter().GetResult(); }
            catch (Exception) { }
        };
        // No garbage collection from here to the report of the main process's exit, for a second at most
        // (StartWithoutCollections)
        _withoutCollections = StartWithoutCollections.Begin();
        try
        {
            await _engine.Containers.StartHereAsync(id, Broadcast, abandoned.Token);
        }
        catch (Exception e)
        {
            StartWithoutCollections.End(_withoutCollections);
            Progress = null;
            try
            {
                await RespondAsync(stream, gate, abandoned.IsCancellationRequested
                    ? new HelperResponse { Kind = "container", Error = $"the start of container {id[..12]} was cancelled" }
                    : HelperResponse.From(e));
            }
            catch (Exception) { }
            _done.TrySetResult(1);
            return;
        }
        Progress = null;
        _started.TrySetResult();
        _ = WatchAsync();
        if (abandoned.IsCancellationRequested)
        {
            // Started just as its client went: killed, and it ends as any killed container does (removed with --rm)
            try { await _engine.Containers.KillAsync(id, "SIGKILL", CancellationToken.None); }
            catch (Exception) { }
            try { await RespondAsync(stream, gate, new HelperResponse { Kind = "container", Error = $"the start of container {id[..12]} was cancelled" }); }
            catch (Exception) { }
            return;
        }
        await RespondAsync(stream, gate, HelperResponse.Success);
    }

    /// <summary>Cancels <paramref name="ended"/> once the client's side of the stream ends (or fails).</summary>
    private static async Task WatchForEndAsync(Stream stream, CancellationTokenSource ended)
    {
        byte[] one = new byte[1];
        try
        {
            while (await stream.ReadAsync(one) > 0) { }
        }
        catch (Exception) { }
        try { ended.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // At each end of the main process the attached clients get its exit status; the helper ends with the container,
    // once its restart policy does not start it again
    private async Task WatchAsync()
    {
        while (true)
        {
            ContainerExitStatus exit;
            try { exit = await _engine.Containers.WaitAsync(id, CancellationToken.None); }
            catch (Exception) { exit = new ContainerExitStatus(255); }
            byte[] status = Utf8Json.ToUtf8Bytes(new HelperExit { ExitCode = exit.ExitCode, Signal = exit.Signal });
            Task[] handlers;
            lock (_lock)
            {
                _exited = true;
                foreach (var attacher in _attachers)
                {
                    attacher.Output.Writer.TryWrite((HelperFrames.Exit, status));
                    attacher.Output.Writer.TryComplete();
                }
                handlers = [.. _attachers.Select(a => a.Writing)];
            }
            try { await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            StartWithoutCollections.End(_withoutCollections);
            if (!await _engine.Containers.WaitForRestartAsync(id)) break;
            lock (_lock) _exited = false;    // clients attach to the new run
        }
        _done.TrySetResult(0);
    }

    private void Broadcast(ContainerStream stream, ReadOnlySpan<byte> data)
    {
        byte type = stream == ContainerStream.StandardError ? HelperFrames.Stderr : HelperFrames.Stdout;
        byte[] copy = data.ToArray();
        lock (_lock)
            foreach (var attacher in _attachers) attacher.Output.Writer.TryWrite((type, copy));
    }

    private sealed class Attacher
    {
        public Channel<(byte Type, byte[] Data)> Output { get; } = Channel.CreateUnbounded<(byte, byte[])>(new UnboundedChannelOptions { SingleReader = true });
        public Task Writing { get; set; } = Task.CompletedTask;
    }

    private async Task AttachAsync(Stream stream, SemaphoreSlim gate, bool stdin)
    {
        // The answer first, then the output from now on (a client that starts the container attaches before it)
        await RespondAsync(stream, gate, HelperResponse.Success);
        var attacher = new Attacher();
        attacher.Writing = Task.Run(async () =>
        {
            await foreach (var (type, data) in attacher.Output.Reader.ReadAllAsync())
                await HelperFrames.WriteAsync(stream, gate, type, data);
        });
        lock (_lock)
        {
            if (_exited) attacher.Output.Writer.TryComplete();
            else _attachers.Add(attacher);
        }

        // The client's frames: standard input for the main process, until it detaches
        var reading = Task.Run(async () =>
        {
            while (await HelperFrames.ReadAsync(stream) is var (type, data))
            {
                if (!stdin) continue;
                await _started.Task;
                var input = _engine.Containers.GetRunning(id)?.Main.StandardInput;
                if (input is null) continue;
                if (type == HelperFrames.Stdin) await input.WriteAsync(data);
                else if (type == HelperFrames.StdinClose) await input.DisposeAsync();
            }
        });
        try
        {
            await Task.WhenAny(attacher.Writing, reading);
        }
        finally
        {
            lock (_lock) _attachers.Remove(attacher);
            attacher.Output.Writer.TryComplete();
            try { await attacher.Writing; } catch (Exception) { }
        }
    }

    // A connection to the guest's port (another container's, on a network with it): the bytes both ways, then each
    // direction's end passed on as a half-close
    private async Task ConnectAsync(NetworkStream stream, SemaphoreSlim gate, int port)
    {
        if (port is < 1 or > 65535) throw new ContainerException($"invalid port {port}");
        var running = _engine.Containers.GetRunning(id) ?? throw new ContainerConflictException($"container {id[..12]} is not running");
        await using var guest = await running.Sandbox.Machine.ConnectGuestAsync(port, TimeSpan.FromSeconds(20));
        await RespondAsync(stream, gate, HelperResponse.Success);
        var toGuest = Task.Run(async () =>
        {
            byte[] buffer = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0) await guest.WriteAsync(buffer.AsMemory(0, n));
            guest.ShutdownSend();
        });
        var fromGuest = Task.Run(async () =>
        {
            byte[] buffer = new byte[64 * 1024];
            int n;
            while ((n = await guest.ReadAsync(buffer)) > 0) await stream.WriteAsync(buffer.AsMemory(0, n));
            stream.Socket.Shutdown(SocketShutdown.Send);
        });
        // Until both directions end, or one fails (which ends the other with the streams' disposal)
        var first = await Task.WhenAny(toGuest, fromGuest);
        if (first.IsFaulted) return;
        try { await (first == toGuest ? fromGuest : toGuest); }
        catch (Exception) { }
    }

    /// <summary>A UDP flow into the guest from another container (see <see cref="ContainerService.OpenPeerUdpAsync"/>).</summary>
    private async Task UdpAsync(NetworkStream stream, SemaphoreSlim gate, HelperRequest request)
    {
        if (request.Port is < 1 or > 65535 || request.SourcePort is < 1 or > 65535
            || !IPAddress.TryParse(request.SourceAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ContainerException("invalid udp request");
        var running = _engine.Containers.GetRunning(id) ?? throw new ContainerConflictException($"container {id[..12]} is not running");
        var queue = new DatagramQueue();
        var flow = running.Sandbox.OpenInboundUdp(new IPEndPoint(address, request.SourcePort), request.Port, queue)
            ?? throw new ContainerConflictException($"a UDP flow from {address}:{request.SourcePort} to port {request.Port} is open already");
        try
        {
            await RespondAsync(stream, gate, HelperResponse.Success);
            var toClient = Task.Run(async () =>
            {
                await foreach (byte[] data in queue.Reader.ReadAllAsync())
                    await HelperFrames.WriteAsync(stream, gate, HelperFrames.Datagram, data);
            });
            var toGuest = Task.Run(async () =>
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                    if (type == HelperFrames.Datagram) flow.Send(data);
            });
            // Until the flow ends here (idle, or the machine stops) or the client closes it
            await Task.WhenAny(toClient, toGuest);
            _ = toClient.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = toGuest.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        finally
        {
            flow.Close();
        }
    }

    private async Task ExecAsync(Stream stream, SemaphoreSlim gate, HelperRequest request)
    {
        var process = await _engine.Containers.StartGuestExecAsync(id, request.Command ?? [], new ContainerExecOptions
        {
            Environment = request.Environment,
            WorkingDirectory = request.WorkingDirectory,
            User = request.User,
            Tty = request.Tty,
            ConsoleSize = request.Columns > 0 && request.Rows > 0 ? new TerminalSize(request.Columns, request.Rows) : null,
        }, CancellationToken.None);
        await using (process)
        {
            await RespondAsync(stream, gate, HelperResponse.Success);
            if (!request.Stdin) await process.StandardInput.DisposeAsync();
            var output = Task.WhenAll(PumpAsync(process.StandardOutput, HelperFrames.Stdout), PumpAsync(process.StandardError, HelperFrames.Stderr));
            // The client's frames: its input until it closes it, and a terminal's sizes
            Task input = Task.CompletedTask;
            if (request.Stdin || process.IsTerminal)
                input = Task.Run(async () =>
                {
                    bool open = request.Stdin;
                    try
                    {
                        while (await HelperFrames.ReadAsync(stream) is var (type, data))
                        {
                            if (process.Exited.IsCompleted) continue;
                            switch (type)
                            {
                                case HelperFrames.Stdin when open:
                                    try { await process.StandardInput.WriteAsync(data); }
                                    catch (Exception e) when (e is IOException or GuestProcessException or ObjectDisposedException)
                                    {
                                        open = false; // The command closed stdin early. Keep draining the client's frames.
                                    }
                                    break;
                                case HelperFrames.StdinClose when open && !process.IsTerminal:
                                    open = false;
                                    await process.StandardInput.DisposeAsync();
                                    break;
                                case HelperFrames.Resize when process.IsTerminal && HelperFrames.DecodeSize(data) is { } size:
                                    await process.ResizeAsync(size.Columns, size.Rows);
                                    break;
                            }
                        }
                    }
                    catch (Exception) { }
                    if (open) try { await process.StandardInput.DisposeAsync(); } catch (Exception) { }
                });

            HelperExit exit;
            try
            {
                var status = await process.Exited;
                exit = new HelperExit { ExitCode = status.ShellExitCode, Signal = status.Signal };
            }
            catch (GuestProcessException)
            {
                exit = new HelperExit { ExitCode = 255 };
            }
            try { await output.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            await HelperFrames.WriteAsync(stream, gate, HelperFrames.Exit, Utf8Json.ToUtf8Bytes(exit));
            // Closing with unread input can reset the socket and discard the exit frame. The client
            // shuts down its send side on receipt. Bound the wait for clients that keep it open.
            try { await input.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
        }

        async Task PumpAsync(Stream source, byte type)
        {
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
                await HelperFrames.WriteAsync(stream, gate, type, buffer.AsMemory(0, read));
        }
    }
}

/// <summary>The engine's side of the helper: starting it, and its requests.</summary>
internal static class HelperClient
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Starts a container's helper process and waits for its socket; returns the socket's path.</summary>
    public static async Task<string> LaunchAsync(SandboxHelperCommand helper, string store, string id, ContainerEngineOptions options, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(helper.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,        // on Windows, a console of its own: the starter's Ctrl+C is not its
            WorkingDirectory = store,
        };
        foreach (string argument in helper.Arguments) start.ArgumentList.Add(argument);
        foreach (string argument in (string[])["--store", store, "--id", id]) start.ArgumentList.Add(argument);
        if (options.KernelPath is { } kernel)
        {
            start.ArgumentList.Add("--kernel");
            start.ArgumentList.Add(Path.GetFullPath(kernel));
        }
        if (!options.Precompile) start.ArgumentList.Add("--no-precompile");
        if (!options.ShareImageLayers) start.ArgumentList.Add("--no-shared-layers");
        if (!options.SandboxTemplates) start.ArgumentList.Add("--no-templates");
        ContainerSandboxHelper.AddHypervisorArguments(start.ArgumentList, options);

        using var process = Process.Start(start) ?? throw new ContainerException($"the sandbox helper {helper.FileName} did not start");
        process.StandardInput.Close();
        string? line;
        try
        {
            line = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(ReadyTimeout, cancellationToken);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            if (e is OperationCanceledException) throw;
            throw new ContainerException($"the sandbox helper of container {id[..12]} did not answer in {ReadyTimeout.TotalSeconds} s");
        }
        if (line == "ready")
        {
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            return HelperPaths.Socket(store, id);
        }
        string detail = line?.StartsWith("error: ", StringComparison.Ordinal) == true ? line["error: ".Length..] : line ?? "";
        if (line is null)
        {
            try { detail = (await process.StandardError.ReadToEndAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).Trim(); }
            catch (TimeoutException) { }
        }
        throw new ContainerException($"the sandbox helper of container {id[..12]} failed{(detail.Length > 0 ? ": " + detail : "")}");
    }

    private static async Task<NetworkStream> ConnectAsync(string socket, CancellationToken cancellationToken)
    {
        try { return await HelperPaths.ConnectAsync(socket, cancellationToken); }
        catch (SocketException e)
        {
            throw new ContainerException($"cannot reach the container's sandbox helper ({socket}): {e.Message}", e);
        }
    }

    private static async Task<HelperResponse> SendAsync(Stream stream, SemaphoreSlim gate, HelperRequest request, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        await HelperFrames.WriteLineAsync(stream, gate, request, cancellationToken);
        return await ReadAnswerAsync(stream, progress, cancellationToken);
    }

    private static async Task<HelperResponse> ReadAnswerAsync(Stream stream, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        while (true)
        {
            var response = await HelperFrames.ReadLineAsync<HelperResponse>(stream, cancellationToken)
                ?? throw new ContainerException("the container's sandbox helper ended without an answer");
            if (response.Progress is { } stage)
            {
                progress?.Invoke(new KernelPrecompileProgress(stage, response.Loaded, response.Total));
                continue;
            }
            return response.Ok ? response : throw response.ToException();
        }
    }

    /// <summary>A request with a plain answer (start, kill, stop).</summary>
    public static async Task RequestAsync(string socket, HelperRequest request, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        await using var stream = await ConnectAsync(socket, cancellationToken);
        try { await SendAsync(stream, new SemaphoreSlim(1, 1), request, progress, cancellationToken); }
        catch (IOException e) { throw new ContainerException($"the container's sandbox helper went away: {e.Message}", e); }
    }

    // How long a cancelled start waits for the helper to have undone it
    private static readonly TimeSpan CancelledStartWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Asks the helper to start its container. Cancelled, it tells the helper by the end of its side of the connection
    /// and waits (a while) for the helper's answer: the start is cancelled there, or the container that had started
    /// is killed, so that no container is left running for nobody, and its helper with it.
    /// </summary>
    public static async Task StartAsync(string socket, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        await using var stream = await ConnectAsync(socket, cancellationToken);
        try
        {
            await HelperFrames.WriteLineAsync(stream, new SemaphoreSlim(1, 1), new HelperRequest { Op = "start" }, cancellationToken);
            var answer = ReadAnswerAsync(stream, progress, CancellationToken.None);
            try
            {
                await answer.WaitAsync(cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try { stream.Socket.Shutdown(SocketShutdown.Send); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                bool started;
                try { started = (await answer.WaitAsync(CancelledStartWait)).Ok; }
                catch (Exception) { started = false; }
                // (it had answered just before it saw the end: started all the same)
                if (started)
                {
                    try
                    {
                        await RequestAsync(socket, new HelperRequest { Op = "kill", Signal = "SIGKILL" }, null, CancellationToken.None)
                            .WaitAsync(CancelledStartWait);
                    }
                    catch (Exception) { }
                }
                throw;
            }
        }
        catch (IOException e) { throw new ContainerException($"the container's sandbox helper went away: {e.Message}", e); }
    }

    /// <summary>Tells the helper given a container that it will not be asked for the start (it ends, or goes back to its pool).</summary>
    public static async Task AbandonAsync(string socket)
    {
        try { await RequestAsync(socket, new HelperRequest { Op = "abandon" }, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
    }

    /// <param name="terminal">The main process runs on a terminal: closing the input given does not close it.</param>
    public static async Task<ContainerAttachment> AttachAsync(string socket, bool stdin, ContainerOutputHandler? output, CancellationToken cancellationToken, bool terminal = false)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        var gate = new SemaphoreSlim(1, 1);
        try { await SendAsync(stream, gate, new HelperRequest { Op = "attach", Stdin = stdin }, null, cancellationToken); }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        var exited = Task.Run(async () =>
        {
            try
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                {
                    switch (type)
                    {
                        case HelperFrames.Stdout or HelperFrames.Stderr:
                            try { output?.Invoke(type == HelperFrames.Stderr ? ContainerStream.StandardError : ContainerStream.StandardOutput, data); }
                            catch (Exception) { }
                            break;
                        case HelperFrames.Exit:
                            var exit = Utf8Json.Parse<HelperExit>(data)!;
                            return new ContainerExitStatus(exit.ExitCode, exit.Signal);
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or JsonException or InvalidDataException) { }
            return (ContainerExitStatus?)null;
        });
        return new ContainerAttachment(stdin ? new FrameWriteStream(stream, gate, closable: !terminal) : null, exited, () => stream.DisposeAsync());
    }

    /// <summary>Connects to a port of the container's guest through its helper.</summary>
    public static async Task<PeerConnection> ConnectPortAsync(string socket, int port, CancellationToken cancellationToken)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        try
        {
            await SendAsync(stream, new SemaphoreSlim(1, 1), new HelperRequest { Op = "connect", Port = port }, null, cancellationToken);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        return new PeerConnection(stream, () =>
        {
            try { stream.Socket.Shutdown(SocketShutdown.Send); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        });
    }

    /// <summary>Opens a UDP flow into a port of the container's guest through its helper; its datagrams go to <paramref name="events"/>.</summary>
    public static async Task<IPeerDatagrams> OpenUdpAsync(string socket, IPEndPoint source, int port, INetworkDatagramEvents events, CancellationToken cancellationToken)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        var gate = new SemaphoreSlim(1, 1);
        try
        {
            await SendAsync(stream, gate, new HelperRequest { Op = "udp", Port = port, SourceAddress = source.Address.ToString(), SourcePort = source.Port }, null, cancellationToken);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                    if (type == HelperFrames.Datagram) events.OnMessage(data);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or InvalidDataException) { }
            events.OnClose(null);
        }, CancellationToken.None);
        return new HelperPeerDatagrams(stream, gate);
    }

    private sealed class HelperPeerDatagrams(NetworkStream stream, SemaphoreSlim gate) : IPeerDatagrams
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            => new(HelperFrames.WriteAsync(stream, gate, HelperFrames.Datagram, data, cancellationToken));

        public void Close() => stream.Dispose();
    }

    public static async Task<ContainerProcess> ExecAsync(string socket, HelperRequest request, CancellationToken cancellationToken)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        var gate = new SemaphoreSlim(1, 1);
        try { await SendAsync(stream, gate, request, null, cancellationToken); }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        // No back-pressure: a reader of only one of the streams must not stall the other
        var stdout = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var stderr = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var exited = Task.Run(async () =>
        {
            try
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                {
                    switch (type)
                    {
                        case HelperFrames.Stdout: await stdout.Writer.WriteAsync(data); break;
                        case HelperFrames.Stderr: await stderr.Writer.WriteAsync(data); break;
                        case HelperFrames.Exit:
                            var exit = Utf8Json.Parse<HelperExit>(data)!;
                            try { stream.Socket.Shutdown(SocketShutdown.Send); }
                            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                            return new ContainerExitStatus(exit.ExitCode, exit.Signal);
                    }
                }
                throw new ContainerException("the container's sandbox helper ended before the process did");
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                throw new ContainerException($"the container's sandbox helper went away: {e.Message}", e);
            }
            finally
            {
                await stdout.Writer.CompleteAsync();
                await stderr.Writer.CompleteAsync();
            }
        });
        return new ContainerProcess(new FrameWriteStream(stream, gate, closable: !request.Tty), stdout.Reader.AsStream(), stderr.Reader.AsStream(), exited, () => stream.DisposeAsync(),
            request.Tty ? (size, cancellationToken) => HelperFrames.WriteAsync(stream, gate, HelperFrames.Resize, HelperFrames.EncodeSize(size), cancellationToken) : null);
    }

    /// <summary>
    /// A stream whose writes go to the helper as standard input frames; disposing it closes that input (unless it is a
    /// terminal's, which has no end).
    /// </summary>
    private sealed class FrameWriteStream(Stream stream, SemaphoreSlim gate, bool closable = true) : Stream
    {
        private int _closed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed != 0, this);
            if (buffer.Length > 0) await HelperFrames.WriteAsync(stream, gate, HelperFrames.Stdin, buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask DisposeAsync()
        {
            if (!closable || Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { await HelperFrames.WriteAsync(stream, gate, HelperFrames.StdinClose, ReadOnlyMemory<byte>.Empty); }
            catch (Exception) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
