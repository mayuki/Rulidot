using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rulidot.Containers;
using Rulidot.Containers.DockerApi;

namespace Rulidot.Aspire.Hosting;

/// <summary>
/// Rulidot's engine and its Docker Engine API in the AppHost's process, for DCP: started when the app starts
/// (<c>BeforeStartEvent</c>, before DCP is), with <c>DOCKER_HOST</c> naming it and Rulidot's <c>docker</c> first on
/// the <c>PATH</c> DCP inherits; stopped once the host has stopped, which is after DCP has removed its containers
/// (<c>DcpPublisher:WaitForResourceCleanup</c>). The containers' machines run in this process and end with it.
/// </summary>
internal sealed class RulidotContainerRuntime(RulidotContainersOptions options, ILogger<RulidotContainerRuntime> logger)
    : IHostedLifecycleService, IAsyncDisposable
{
    private static int s_instances;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ContainerEngine? _engine;
    private DockerApiServer? _server;
    private readonly List<(string Name, string? Before, string After)> _environment = [];
    private bool _disposed;

    /// <summary>The engine, once started.</summary>
    public ContainerEngine? Engine => _engine;

    /// <summary>The server's address as <c>DOCKER_HOST</c> names it, once started.</summary>
    public string? DockerHost { get; private set; }

    /// <summary>The <c>docker</c> DCP runs, once started.</summary>
    public DockerCliCommand? DockerCli { get; private set; }

    public async Task StartRuntimeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_server is not null) return;
            var started = Stopwatch.StartNew();
            var cli = DockerCliCommand.Find(options.DockerCliDirectory);
            string? stage = null;
            var engineOptions = options.Engine with
            {
                Log = options.Engine.Log ?? (message => logger.LogDebug("{Message}", message)),
                PrecompileProgress = options.Engine.PrecompileProgress ?? (progress =>
                {
                    // Once, the first time a kernel is run: it is compiled to native code and cached
                    if (progress.Stage == Interlocked.Exchange(ref stage, progress.Stage)) return;
                    logger.LogInformation("Precompiling Rulidot's kernel (once): {Stage}", progress.Stage);
                }),
            };
            var engine = await ContainerEngine.OpenAsync(engineOptions, cancellationToken);
            DockerApiServer server;
            try
            {
                await RemoveAbandonedContainersAsync(engine, cancellationToken);
                server = await DockerApiServer.StartAsync(engine, ServerOptions(), cancellationToken);
            }
            catch
            {
                await engine.DisposeAsync();
                throw;
            }
            (_engine, _server, DockerCli, DockerHost) = (engine, server, cli, server.Endpoints[0]);

            string? dotNetRoot = cli.DotNetRoot();
            await cli.CheckAsync(DockerHost, dotNetRoot, cancellationToken);

            // DCP gets this process's environment, and so do the docker commands it runs
            SetEnvironment("DOCKER_HOST", DockerHost);
            SetEnvironment("PATH", cli.Directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            if (dotNetRoot is not null) SetEnvironment("DOTNET_ROOT", dotNetRoot);
            logger.LogInformation(
                "Containers run on Rulidot in this process ({DockerHost}, store {Store}, {Docker}); started in {Elapsed} ms",
                DockerHost, engine.StoreDirectory, cli.IsFrameworkDependent ? "framework-dependent docker" : "native docker", started.ElapsedMilliseconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RemoveAbandonedContainersAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        try
        {
            var removed = await AbandonedResources.RemoveContainersAsync(engine, cancellationToken);
            if (removed.Count > 0)
                logger.LogInformation("Removed {Count} container(s) that an AppHost which ended without cleaning up left: {Names}", removed.Count, string.Join(", ", removed));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not remove the containers that an AppHost which ended without cleaning up left");
        }
    }

    private DockerApiOptions ServerOptions()
    {
        int instance = Interlocked.Increment(ref s_instances);
        string name = $"rulidot-aspire-{Environment.ProcessId}-{instance}";
        var log = (string message) => LogServerMessage(logger, message);
        // Containers the store's other users left with a restart policy are theirs (rulic daemon's) to start
        if (OperatingSystem.IsWindows())
            return new DockerApiOptions { UnixSocketPath = "", NamedPipeName = name.Replace('-', '_'), Log = log, StartContainersByRestartPolicy = false };
        string socket = Path.Combine(Path.GetTempPath(), name + ".sock");
        // Unix sockets' paths are short (104 bytes on macOS)
        if (socket.Length > 100) socket = Path.Combine("/tmp", name + ".sock");
        AbandonedResources.RemoveStaleSockets(Path.GetDirectoryName(socket)!);
        return new DockerApiOptions { UnixSocketPath = socket, NamedPipeName = "", Log = log, StartContainersByRestartPolicy = false };
    }

    /// <summary>
    /// The Engine API server's messages: its failures (a request that failed in the engine, such as a pull a registry
    /// refused, which DCP reports only as a container that failed to start) as warnings, with their first line;
    /// Testcontainers' reaper and the details (stack traces) at debug.
    /// </summary>
    internal static void LogServerMessage(ILogger logger, string message)
    {
        if (message.StartsWith("reaper ", StringComparison.Ordinal))
        {
            logger.LogDebug("{Message}", message);
            return;
        }
        int end = message.IndexOfAny(['\r', '\n']);
        logger.LogWarning("{Message}", end < 0 ? message : message[..end]);
        if (end >= 0) logger.LogDebug("{Message}", message);
    }

    private void SetEnvironment(string name, string value)
    {
        _environment.Add((name, Environment.GetEnvironmentVariable(name), value));
        Environment.SetEnvironmentVariable(name, value);
    }

    public Task StartingAsync(CancellationToken cancellationToken) => StartRuntimeAsync(cancellationToken);

    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        if (_engine is { } engine)
        {
            // DCP has removed its containers by now; those it keeps (persistent ones) cannot outlive this process: they
            // stop as Docker's would when its daemon stops, and start again on the next run
            var running = engine.Containers.List().Where(c => c.OwnerPid == Environment.ProcessId).ToList();
            if (running.Count > 0)
            {
                logger.LogInformation("Stopping {Count} container(s) left running: {Names}", running.Count, string.Join(", ", running.Select(c => c.Name)));
                await Task.WhenAll(running.Select(async info =>
                {
                    try
                    {
                        await engine.Containers.Get(info.Id).StopAsync(options.StopTimeout, cancellationToken);
                    }
                    catch (Exception e)
                    {
                        logger.LogDebug(e, "Stopping container {Name}", info.Name);
                    }
                }));
            }
        }
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_server is not null) await _server.DisposeAsync();
            if (_engine is not null) await _engine.DisposeAsync();
            // Back as they were, unless something else has changed them since
            for (int i = _environment.Count - 1; i >= 0; i--)
            {
                var (name, before, after) = _environment[i];
                if (Environment.GetEnvironmentVariable(name) == after) Environment.SetEnvironmentVariable(name, before);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
