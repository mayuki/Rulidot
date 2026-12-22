using System.Diagnostics;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Rulidot.Containers;
using Rulidot.Containers.Test;

namespace Rulidot.Testcontainers.Test;

public sealed class RulidotTestcontainersTests
{
    [Fact]
    public void Started_before_the_tests_and_taken_by_Testcontainers()
    {
        Assert.True(RulidotTestcontainers.IsStarted);
        Assert.NotNull(RulidotTestcontainers.DockerHost);
        Assert.Equal(RulidotTestcontainers.DockerHost, Environment.GetEnvironmentVariable("DOCKER_HOST"));
        Assert.Equal(new Uri(RulidotTestcontainers.TestcontainersEndpoint(RulidotTestcontainers.DockerHost)), TestcontainersSettings.OS.DockerEndpointAuthConfig.Endpoint);
        Assert.Equal(TestStore.Directory, RulidotTestcontainers.Engine!.StoreDirectory);

        // Once per process
        Assert.True(RulidotTestcontainers.Start(new RulidotTestcontainersOptions()));
        Assert.Equal(TestStore.Directory, RulidotTestcontainers.Engine!.StoreDirectory);
    }

    [Fact]
    public void Registers_its_session_in_the_store()
    {
        var sessions = TestcontainersSessions.For(RulidotTestcontainers.Engine!);

        Assert.True(File.Exists(Path.Combine(sessions.Directory, ResourceReaper.DefaultSessionId.ToString("D") + ".session")));
        Assert.DoesNotContain(ResourceReaper.DefaultSessionId, sessions.Ended(TestcontainersSessions.ProcessRuns));
    }

    [Fact]
    public async Task Runs_Testcontainers_containers_in_this_process()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        var cancellationToken = TestContext.Current.CancellationToken;
        (await TestImage.BuildAsync()).Push(TestStore.Registry, "test/busybox", "1");

        var container = new ContainerBuilder(TestImage.Reference)
            .WithEntrypoint("sh")
            .WithCommand("-c", "echo ready; exec nc -lk -p 7000 -e echo pong from $GREETING")
            .WithEnvironment("GREETING", "rulidot")
            .WithPortBinding(7000, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("ready"))
            .Build();
        string id;
        await using (container)
        {
            await container.StartAsync(cancellationToken);
            id = container.Id;

            var info = RulidotTestcontainers.Engine!.Containers.List().Single(c => c.Id == id);
            Assert.Equal(Environment.ProcessId, info.OwnerPid);
            Assert.Equal(ResourceReaper.DefaultSessionId.ToString("D"), info.Labels[ResourceReaper.ResourceReaperSessionLabel]);

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(container.Hostname, container.GetMappedPublicPort(7000), cancellationToken);
                using var reader = new StreamReader(client.GetStream());
                Assert.Equal("pong from rulidot", await reader.ReadLineAsync(cancellationToken));
            }

            var exec = await container.ExecAsync(["sh", "-c", "echo out; echo err >&2; exit 3"], cancellationToken);
            Assert.Equal((3L, "out\n", "err\n"), (exec.ExitCode, exec.Stdout, exec.Stderr));
            var (stdout, _) = await container.GetLogsAsync(ct: cancellationToken);
            Assert.Contains("ready", stdout);
        }

        Assert.DoesNotContain(RulidotTestcontainers.Engine!.Containers.List(all: true), c => c.Id == id);
    }

    [Fact]
    public async Task Removes_what_sessions_whose_processes_ended_left()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var engine = RulidotTestcontainers.Engine!;
        FakeImage.Create().Push(TestStore.Registry, "test/files", "1");
        await engine.Images.PullAsync(FakeRegistry.Host + "/test/files:1", cancellationToken: cancellationToken);
        var sessions = TestcontainersSessions.For(engine);
        var ended = Guid.NewGuid();
        var running = Guid.NewGuid();
        var reused = Guid.NewGuid();
        foreach (var session in new[] { ended, running, reused })
        {
            var labels = new Dictionary<string, string> { [ResourceReaper.ResourceReaperSessionLabel] = session.ToString("D") };
            await engine.Containers.CreateAsync(new ContainerSpec { Image = FakeRegistry.Host + "/test/files:1", Command = ["true"], Labels = labels }, cancellationToken);
            await engine.Networks.CreateAsync("tc-" + session.ToString("N")[..12], new NetworkCreateOptions { Labels = labels }, cancellationToken);
            await engine.Volumes.CreateAsync("tc-" + session.ToString("N")[..12], labels, cancellationToken);
        }
        using var self = Process.GetCurrentProcess();
        using var exited = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
        await exited.WaitForExitAsync(cancellationToken);
        sessions.Register(ended, exited.Id, DateTimeOffset.UtcNow);
        sessions.Register(running, Environment.ProcessId, self.StartTime.ToUniversalTime());
        sessions.Register(reused, Environment.ProcessId, self.StartTime.ToUniversalTime() - TimeSpan.FromHours(1)); // this process's ID, not its start

        var found = sessions.Ended(TestcontainersSessions.ProcessRuns);
        Assert.Contains(ended, found);
        Assert.Contains(reused, found);
        Assert.DoesNotContain(running, found);
        Assert.DoesNotContain(ResourceReaper.DefaultSessionId, found);

        Assert.Equal(3, await TestcontainersSessions.RemoveResourcesAsync(engine, ended, null, cancellationToken));
        sessions.Unregister(ended);
        bool Of(IReadOnlyDictionary<string, string> labels, Guid session) => labels.TryGetValue(ResourceReaper.ResourceReaperSessionLabel, out string? value) && value == session.ToString("D");
        Assert.DoesNotContain(engine.Containers.List(all: true), c => Of(c.Labels, ended));
        Assert.DoesNotContain(engine.Networks.List(), n => Of(n.Labels, ended));
        Assert.DoesNotContain(engine.Volumes.List(), v => Of(v.Labels, ended));
        Assert.Single(engine.Containers.List(all: true), c => Of(c.Labels, running));
        Assert.DoesNotContain(ended, sessions.Ended(TestcontainersSessions.ProcessRuns));

        foreach (var session in new[] { running, reused })
        {
            await TestcontainersSessions.RemoveResourcesAsync(engine, session, null, cancellationToken);
            sessions.Unregister(session);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData(" False ", false)]
    [InlineData("0", false)]
    public void Is_turned_off_by_the_environment(string? value, bool enabled) => Assert.Equal(enabled, RulidotTestcontainers.IsEnabledBy(value));

    [Theory]
    [InlineData("npipe:////./pipe/rulidot_testcontainers_1_1", "npipe://./pipe/rulidot_testcontainers_1_1")]
    [InlineData("unix:///tmp/rulidot-testcontainers-1-1.sock", "unix:///tmp/rulidot-testcontainers-1-1.sock")]
    [InlineData("tcp://127.0.0.1:2375", "tcp://127.0.0.1:2375")]
    public void Gives_Testcontainers_a_named_pipe_in_the_form_its_client_takes(string dockerHost, string endpoint)
    {
        Assert.Equal(endpoint, RulidotTestcontainers.TestcontainersEndpoint(dockerHost));
        var uri = new Uri(endpoint);
        if (uri.Scheme == "npipe") Assert.Equal((".", "/pipe/rulidot_testcontainers_1_1"), (uri.Host, uri.AbsolutePath)); // what Docker.DotNet reads
    }

    [Fact]
    public void Removes_the_sockets_of_ended_processes()
    {
        string directory = Directory.CreateTempSubdirectory("rulidot-testcontainers-sockets-").FullName;
        try
        {
            string mine = Path.Combine(directory, $"rulidot-testcontainers-{Environment.ProcessId}-1.sock");
            string ended = Path.Combine(directory, "rulidot-testcontainers-2147483646-1.sock");
            string other = Path.Combine(directory, "rulidot-aspire-2147483646-1.sock");
            foreach (string file in new[] { mine, ended, other }) File.WriteAllText(file, "");

            TestcontainersSessions.RemoveStaleSockets(directory);

            Assert.True(File.Exists(mine));
            Assert.Equal(OperatingSystem.IsWindows(), File.Exists(ended));
            Assert.True(File.Exists(other));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
