using System.Diagnostics;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Rulidot.Containers;
using Rulidot.Containers.DockerApi;

namespace Rulidot.Testcontainers;

/// <summary>
/// Testcontainers on Rulidot: Rulidot's container engine and Docker Engine API in the test process, with
/// <c>DOCKER_HOST</c> naming them, so that Testcontainers runs its containers there (linux/arm64 images, each in a
/// Linux micro-VM in this process), with no Docker. Testcontainers' Ryuk is served by the Engine API itself.
/// </summary>
/// <remarks>
/// Started for test projects by the package, before any test runs (a module initializer that the package compiles
/// into them). Testcontainers reads where Docker is once, the first time it is used, so <see cref="Start"/> has to come
/// before that. The containers end with the process; what Testcontainers created in it is removed then, and what a
/// process that was killed left, when the next one starts.
/// </remarks>
public static class RulidotTestcontainers
{
    /// <summary>
    /// The environment variable that turns Rulidot off for a run: <c>RULIDOT_TESTCONTAINERS=false</c> (or <c>0</c>)
    /// leaves Testcontainers to Docker, as it is without the package (on a CI machine with Docker, say).
    /// </summary>
    public const string EnabledVariable = "RULIDOT_TESTCONTAINERS";

    private static readonly Lock s_lock = new();
    private static Session? s_session;

    /// <summary>Whether <see cref="EnabledVariable"/> lets Rulidot run the containers.</summary>
    public static bool IsEnabled => IsEnabledBy(Environment.GetEnvironmentVariable(EnabledVariable));

    /// <summary>Whether Testcontainers' containers run on Rulidot in this process.</summary>
    public static bool IsStarted => s_session is not null;

    /// <summary>
    /// The Engine API as <c>DOCKER_HOST</c> names it (<c>unix:///tmp/...</c>, <c>npipe:////./pipe/...</c>), once started.
    /// Testcontainers was given a named pipe as <c>npipe://./pipe/...</c>, the form its Docker client takes.
    /// </summary>
    public static string? DockerHost => s_session?.DockerHost;

    /// <summary>The engine the containers run on, once started.</summary>
    public static ContainerEngine? Engine => s_session?.Engine;

    /// <summary>
    /// Starts the engine and the Engine API in this process and points Testcontainers at them, unless
    /// <see cref="EnabledVariable"/> turns Rulidot off. Once per process: later calls return what the first did.
    /// </summary>
    /// <returns>Whether Testcontainers' containers run on Rulidot.</returns>
    /// <exception cref="InvalidOperationException">Testcontainers takes another Docker endpoint (one it was set to before, or <c>tc.host</c> or TLS in <c>~/.testcontainers.properties</c>).</exception>
    public static bool Start(RulidotTestcontainersOptions? options = null)
    {
        lock (s_lock)
        {
            if (s_session is not null) return true;
            if (!IsEnabled) return false;
            // Off the caller's synchronization context (a test framework's)
            s_session = Task.Run(() => Session.StartAsync(options ?? new())).GetAwaiter().GetResult();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
            return true;
        }
    }

    internal static bool IsEnabledBy(string? value) =>
        value?.Trim() is not { Length: > 0 } text || !(text == "0" || bool.TryParse(text, out bool enabled) && !enabled);

    /// <summary>
    /// <paramref name="dockerHost"/> as Testcontainers' Docker client takes it: Docker.DotNet.Enhanced before 4.5
    /// (Testcontainers 4.17's and before) takes a named pipe only as <c>npipe://./pipe/NAME</c>, and docker only as
    /// <c>npipe:////./pipe/NAME</c>.
    /// </summary>
    internal static string TestcontainersEndpoint(string dockerHost) =>
        dockerHost.StartsWith("npipe:////", StringComparison.Ordinal) ? "npipe://" + dockerHost["npipe:////".Length..] : dockerHost;

    /// <summary>Removes what Testcontainers created in this process and stops the engine (when the process ends).</summary>
    internal static void Stop()
    {
        Session? session;
        lock (s_lock)
        {
            session = s_session;
            s_session = null;
        }
        if (session is null) return;
        Task.Run(session.StopAsync).GetAwaiter().GetResult();
    }

    private sealed class Session
    {
        private static int s_instances;

        private Session(ContainerEngine engine, DockerApiServer server, string dockerHost, Guid id, TestcontainersSessions sessions, Action<string>? log)
        {
            Engine = engine;
            Server = server;
            DockerHost = dockerHost;
            Id = id;
            Sessions = sessions;
            Log = log;
        }

        public ContainerEngine Engine { get; }
        public DockerApiServer Server { get; }
        public string DockerHost { get; }
        public Guid Id { get; }
        public TestcontainersSessions Sessions { get; }
        public Action<string>? Log { get; }

        public static async Task<Session> StartAsync(RulidotTestcontainersOptions options)
        {
            var log = options.Log;
            string? stage = null;
            var engine = await ContainerEngine.OpenAsync(options.Engine with
            {
                Log = options.Engine.Log ?? log,
                PrecompileProgress = options.Engine.PrecompileProgress ?? (progress =>
                {
                    // Once, the first time a kernel is run on the machine: it is compiled to native code and cached
                    if (progress.Stage == Interlocked.Exchange(ref stage, progress.Stage)) return;
                    Console.Error.WriteLine($"Rulidot: precompiling the kernel (once): {progress.Stage}");
                }),
            });
            DockerApiServer? server = null;
            var environment = new List<(string Name, string? Before)>();
            try
            {
                var sessions = TestcontainersSessions.For(engine);
                foreach (var ended in sessions.Ended(TestcontainersSessions.ProcessRuns))
                {
                    int removed = await TestcontainersSessions.RemoveResourcesAsync(engine, ended, log, CancellationToken.None);
                    sessions.Unregister(ended);
                    if (removed > 0) log?.Invoke($"removed {removed} resource(s) of Testcontainers session {ended:D}, whose process ended");
                }

                server = await DockerApiServer.StartAsync(engine, ServerOptions(log));
                string dockerHost = server.Endpoints[0];
                string testcontainersHost = TestcontainersEndpoint(dockerHost);

                // Testcontainers takes DOCKER_HOST unless tc.host or TLS says otherwise; TLS was the replaced host's
                SetEnvironment(environment, "DOCKER_HOST", testcontainersHost);
                SetEnvironment(environment, "DOCKER_TLS", null);
                SetEnvironment(environment, "DOCKER_TLS_VERIFY", null);
                SetEnvironment(environment, "DOCKER_CERT_PATH", null);
                var endpoint = TestcontainersSettings.OS.DockerEndpointAuthConfig?.Endpoint;
                if (endpoint is null || !endpoint.Equals(new Uri(testcontainersHost)))
                    throw new InvalidOperationException(
                        $"Testcontainers uses {(endpoint is null ? "no Docker endpoint" : $"the Docker endpoint {endpoint}")}, not Rulidot's ({testcontainersHost}). " +
                        "Testcontainers reads where Docker is once: it was used before RulidotTestcontainers.Start, or tc.host or docker.tls in " +
                        "~/.testcontainers.properties take precedence over DOCKER_HOST. Set RULIDOT_TESTCONTAINERS=false to use Docker.");
                // Testcontainers has its copy of the environment: the processes the tests start get the form docker takes
                SetEnvironment(environment, "DOCKER_HOST", dockerHost);

                var id = ResourceReaper.DefaultSessionId;
                using (var self = Process.GetCurrentProcess())
                    sessions.Register(id, Environment.ProcessId, self.StartTime.ToUniversalTime());
                return new Session(engine, server, dockerHost, id, sessions, log);
            }
            catch
            {
                // Last set first: DOCKER_HOST is set twice
                for (int i = environment.Count - 1; i >= 0; i--) Environment.SetEnvironmentVariable(environment[i].Name, environment[i].Before);
                if (server is not null) await server.DisposeAsync();
                await engine.DisposeAsync();
                throw;
            }
        }

        public async Task StopAsync()
        {
            try
            {
                await Server.DisposeAsync();
                await TestcontainersSessions.RemoveResourcesAsync(Engine, Id, Log, CancellationToken.None);
                Sessions.Unregister(Id);
            }
            catch (Exception e)
            {
                Log?.Invoke($"cleaning up Testcontainers session {Id:D}: {e}");
            }
            finally
            {
                await Engine.DisposeAsync();
            }
        }

        private static DockerApiOptions ServerOptions(Action<string>? log)
        {
            int instance = Interlocked.Increment(ref s_instances);
            string name = $"rulidot-testcontainers-{Environment.ProcessId}-{instance}";
            // Containers the store's other users left with a restart policy are theirs (rulic daemon's) to start
            if (OperatingSystem.IsWindows())
                return new DockerApiOptions { UnixSocketPath = "", NamedPipeName = name.Replace('-', '_'), Log = log, StartContainersByRestartPolicy = false };
            string socket = Path.Combine(Path.GetTempPath(), name + ".sock");
            // Unix sockets' paths are short (104 bytes on macOS)
            if (socket.Length > 100) socket = Path.Combine("/tmp", name + ".sock");
            TestcontainersSessions.RemoveStaleSockets(Path.GetDirectoryName(socket)!);
            return new DockerApiOptions { UnixSocketPath = socket, NamedPipeName = "", Log = log, StartContainersByRestartPolicy = false };
        }

        private static void SetEnvironment(List<(string Name, string? Before)> environment, string name, string? value)
        {
            string? before = Environment.GetEnvironmentVariable(name);
            if (before == value) return;
            environment.Add((name, before));
            Environment.SetEnvironmentVariable(name, value);
        }
    }
}
