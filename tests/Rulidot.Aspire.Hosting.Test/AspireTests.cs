using System.Net.Sockets;
using System.Text;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Rulidot.Containers;
using Rulidot.Containers.Test;

namespace Rulidot.Aspire.Hosting.Test;

/// <summary>
/// An AppHost with <c>UseRulidotContainers()</c> and Aspire's own orchestrator (DCP, from the Aspire CLI here, or
/// <c>RULIDOT_DCP_PATH</c>): DCP runs Rulidot's docker against the engine in this process. The image is the container
/// tests' BusyBox, from their registry in memory.
/// </summary>
public sealed class AspireTests
{
    [Fact]
    public async Task Runs_an_AppHosts_containers_with_DCP_and_leaves_nothing()
    {
        string? dcp = FindDcp();
        Assert.SkipWhen(dcp is null, "DCP was not found (RULIDOT_DCP_PATH, or the Aspire CLI on PATH)");
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));

        var registry = new FakeRegistry();
        (await TestImage.BuildAsync()).Push(registry, "test/busybox", "1");
        string store = Directory.CreateTempSubdirectory("rulidot-aspire-test-").FullName;
        string? dockerHostBefore = Environment.GetEnvironmentVariable("DOCKER_HOST");
        string? pathBefore = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                // The dashboard is off, but its path must be there (the Aspire CLI's is beside its DCP)
                Args = [$"--DcpPublisher:CliPath={dcp}", $"--DcpPublisher:DashboardPath={Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(dcp))!, "dashboard")}"],
                DisableDashboard = true,
            });
            builder.UseRulidotContainers(options => options.Engine = options.Engine with
            {
                StoreDirectory = store,
                HttpClient = registry.CreateClient(),
                Credentials = new NoCredentials(),
            });
            var echo = builder.AddContainer("echo", FakeRegistry.Host + "/test/busybox", "1")
                .WithEntrypoint("sh")
                .WithArgs("-c", "echo ready; exec nc -lk -p 7000 -e echo pong from $GREETING")
                .WithEnvironment("GREETING", "rulidot")
                .WithEndpoint(targetPort: 7000, scheme: "tcp", name: "tcp");

            await using var app = builder.Build();
            await app.StartAsync(timeout.Token);
            await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync("echo", KnownResourceStates.Running, timeout.Token);

            var runtime = app.Services.GetRequiredService<RulidotContainerRuntime>();
            Assert.NotNull(runtime.DockerHost);
            Assert.Equal(runtime.DockerHost, Environment.GetEnvironmentVariable("DOCKER_HOST"));
            Assert.StartsWith(runtime.DockerCli!.Directory + Path.PathSeparator, Environment.GetEnvironmentVariable("PATH"));
            var container = Assert.Single(runtime.Engine!.Containers.List(), c => c.Name.StartsWith("echo-", StringComparison.Ordinal));
            Assert.Equal(Environment.ProcessId, container.OwnerPid);
            Assert.Contains(AbandonedResources.CreatorProcessIdLabel, container.Labels.Keys);

            // DCP's logs (docker logs --follow) and its proxy to the published port
            await foreach (var lines in app.Services.GetRequiredService<ResourceLoggerService>().WatchAsync(echo.Resource).WithCancellation(timeout.Token))
            {
                if (lines.Any(l => l.Content.Contains("ready", StringComparison.Ordinal))) break;
            }
            var endpoint = echo.GetEndpoint("tcp");
            Assert.Equal("pong from rulidot", await ReadLineAsync(endpoint.Host, endpoint.Port, timeout.Token));

            await app.StopAsync(timeout.Token);

            // DCP removed its containers and its network before the engine stopped; the environment is as it was
            await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = store }, timeout.Token);
            Assert.Empty(engine.Containers.List(all: true));
            Assert.DoesNotContain(engine.Networks.List(), n => n.Name.StartsWith("aspire-", StringComparison.Ordinal));
            Assert.Equal(dockerHostBefore, Environment.GetEnvironmentVariable("DOCKER_HOST"));
            Assert.Equal(pathBefore, Environment.GetEnvironmentVariable("PATH"));
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    private static async Task<string> ReadLineAsync(string host, int port, CancellationToken cancellationToken)
    {
        // The proxy listens before the container's port answers
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(host, port, cancellationToken);
                using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
                if (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line) return line;
            }
            catch (Exception e) when (e is SocketException or IOException && attempt < 30)
            {
            }
            await Task.Delay(500, cancellationToken);
        }
    }

    /// <summary>RULIDOT_DCP_PATH, else the newest DCP of the Aspire CLI on PATH (its versions/VERSION/dcp/dcp).</summary>
    private static string? FindDcp()
    {
        if (Environment.GetEnvironmentVariable("RULIDOT_DCP_PATH") is { Length: > 0 } path) return File.Exists(path) ? path : null;
        string dcp = OperatingSystem.IsWindows() ? "dcp.exe" : "dcp";
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var aspire = new FileInfo(Path.Combine(directory, OperatingSystem.IsWindows() ? "aspire.exe" : "aspire"));
            if (!aspire.Exists) continue;
            string real = aspire.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? aspire.FullName;
            string versions = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(real)!, "..", "versions"));
            if (!Directory.Exists(versions)) continue;
            return Directory.EnumerateDirectories(versions)
                .Select(version => Path.Combine(version, "dcp", dcp))
                .Where(File.Exists)
                .OrderDescending(StringComparer.Ordinal)
                .FirstOrDefault();
        }
        return null;
    }
}
