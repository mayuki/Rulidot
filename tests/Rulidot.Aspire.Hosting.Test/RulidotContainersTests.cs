using System.Diagnostics;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rulidot.Containers;
using Rulidot.Containers.DockerApi;

namespace Rulidot.Aspire.Hosting.Test;

public sealed class RulidotContainersBuilderTests
{
    [Fact]
    public void Points_DCP_at_Rulidot_in_run_mode()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        builder.UseRulidotContainers();

        Assert.Equal("docker", builder.Configuration["DcpPublisher:ContainerRuntime"]);
        Assert.Equal("false", builder.Configuration["ASPIRE_ENABLE_CONTAINER_TUNNEL"]);
        Assert.Equal("true", builder.Configuration["DcpPublisher:WaitForResourceCleanup"]);
        Assert.Single(builder.Services, d => d.ServiceType == typeof(RulidotContainerRuntime));
    }

    [Fact]
    public void Leaves_publishing_alone()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--publisher", "manifest", "--output-path", Path.GetTempPath()]);
        builder.UseRulidotContainers();

        Assert.Null(builder.Configuration["DcpPublisher:ContainerRuntime"]);
        Assert.DoesNotContain(builder.Services, d => d.ServiceType == typeof(RulidotContainerRuntime));
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("true", true)]
    [InlineData("not a bool", true)]
    public void Is_turned_off_by_configuration(string value, bool enabled)
    {
        var builder = DistributedApplication.CreateBuilder([$"--Rulidot:Containers:Enabled={value}"]);
        builder.UseRulidotContainers();

        Assert.Equal(enabled ? "docker" : null, builder.Configuration["DcpPublisher:ContainerRuntime"]);
        Assert.Equal(enabled ? 1 : 0, builder.Services.Count(d => d.ServiceType == typeof(RulidotContainerRuntime)));
    }

    [Fact]
    public void Reads_its_options_from_configuration_then_the_callback()
    {
        var builder = DistributedApplication.CreateBuilder([
            "--Rulidot:Containers:StoreDirectory=/store/from/config",
            "--Rulidot:Containers:KernelPath=/kernel/from/config",
            "--Rulidot:Containers:DockerCliDirectory=/docker/from/config",
        ]);
        RulidotContainersOptions? seen = null;
        builder.UseRulidotContainers(options =>
        {
            seen = options;
            options.Engine = options.Engine with { KernelPath = "/kernel/from/code" };
        });

        Assert.NotNull(seen);
        Assert.Equal("/store/from/config", seen.Engine.StoreDirectory);
        Assert.Equal("/kernel/from/code", seen.Engine.KernelPath);
        Assert.Equal("/docker/from/config", seen.DockerCliDirectory);
        Assert.Same(seen, builder.Services.Single(d => d.ServiceType == typeof(RulidotContainersOptions)).ImplementationInstance);
    }

    [Fact]
    public void Called_again_changes_the_same_options()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        builder.UseRulidotContainers(options => options.StopTimeout = TimeSpan.FromSeconds(3));
        builder.UseRulidotContainers(options => options.DockerCliDirectory = "/elsewhere");

        var options = (RulidotContainersOptions)builder.Services.Single(d => d.ServiceType == typeof(RulidotContainersOptions)).ImplementationInstance!;
        Assert.Equal(TimeSpan.FromSeconds(3), options.StopTimeout);
        Assert.Equal("/elsewhere", options.DockerCliDirectory);
        Assert.Single(builder.Services, d => d.ServiceType == typeof(RulidotContainerRuntime));
    }
}

public sealed class AbandonedResourcesTests
{
    private static Dictionary<string, string> Labels(string? persistent, string? creator)
    {
        var labels = new Dictionary<string, string> { ["com.microsoft.developer.usvc-dev.group-version"] = "usvc-dev.developer.microsoft.com/v1" };
        if (persistent is not null) labels[AbandonedResources.PersistentLabel] = persistent;
        if (creator is not null) labels[AbandonedResources.CreatorProcessIdLabel] = creator;
        return labels;
    }

    [Theory]
    // A session container of a DCP that has ended, stopped with the AppHost that ran it, or never started
    [InlineData(ContainerStatus.Exited, null, "false", "100", false, true)]
    [InlineData(ContainerStatus.Created, null, "false", "100", false, true)]
    // Running (in a helper process or another AppHost), or its DCP runs (another app's session)
    [InlineData(ContainerStatus.Running, 42, "false", "100", false, false)]
    [InlineData(ContainerStatus.Restarting, null, "false", "100", false, false)]
    [InlineData(ContainerStatus.Exited, null, "false", "100", true, false)]
    // Persistent: DCP finds it again on the next run
    [InlineData(ContainerStatus.Exited, null, "true", "100", false, false)]
    // Not DCP's, or labels it cannot have written
    [InlineData(ContainerStatus.Exited, null, null, "100", false, false)]
    [InlineData(ContainerStatus.Exited, null, "false", null, false, false)]
    [InlineData(ContainerStatus.Exited, null, "false", "x", false, false)]
    public void Removes_only_DCPs_session_containers_that_nothing_runs(ContainerStatus status, int? ownerPid, string? persistent, string? creator, bool creatorRuns, bool abandoned)
    {
        Assert.Equal(abandoned, AbandonedResources.IsAbandoned(status, ownerPid, Labels(persistent, creator), pid =>
        {
            Assert.Equal(100, pid);
            return creatorRuns;
        }));
    }

    [Fact]
    public void Knows_whether_a_process_runs()
    {
        Assert.True(AbandonedResources.ProcessRuns(Environment.ProcessId));
        Assert.False(AbandonedResources.ProcessRuns(EndedProcessId()));
        Assert.False(AbandonedResources.ProcessRuns(0));
    }

    [Fact]
    public void Removes_the_sockets_of_ended_processes()
    {
        if (OperatingSystem.IsWindows()) return;
        string directory = Directory.CreateTempSubdirectory("rulidot-sockets-").FullName;
        try
        {
            string stale = Path.Combine(directory, $"rulidot-aspire-{EndedProcessId()}-1.sock");
            string ours = Path.Combine(directory, $"rulidot-aspire-{Environment.ProcessId}-1.sock");
            string other = Path.Combine(directory, "rulidot-aspire-notes.sock");
            foreach (string file in (string[])[stale, ours, other]) File.WriteAllText(file, "");

            AbandonedResources.RemoveStaleSockets(directory);

            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(ours));
            Assert.True(File.Exists(other));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static int EndedProcessId()
    {
        using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--help") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.Id;
    }
}

public sealed class DockerCliCommandTests
{
    [Fact]
    public async Task Is_laid_beside_the_application_and_reaches_the_server()
    {
        var cli = DockerCliCommand.Find(null);

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "rulidot", "bin"), cli.Directory);
        Assert.True(cli.IsFrameworkDependent);
        if (!OperatingSystem.IsWindows()) Assert.NotEqual(0, (int)(File.GetUnixFileMode(cli.FilePath) & UnixFileMode.UserExecute));

        string store = Directory.CreateTempSubdirectory("rulidot-cli-").FullName;
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = store }, cancellationToken);
            string? pipe = OperatingSystem.IsWindows() ? "rulidot_cli_test_" + Guid.NewGuid().ToString("N") : null;
            await using var server = await DockerApiServer.StartAsync(engine, new DockerApiOptions
            {
                UnixSocketPath = pipe is null ? Path.Combine(store, "docker.sock") : "",
                NamedPipeName = pipe ?? "",
            }, cancellationToken);

            await cli.CheckAsync(server.Endpoints[0], cli.DotNetRoot(), cancellationToken);
            await Assert.ThrowsAsync<DistributedApplicationException>(() =>
                cli.CheckAsync(pipe is null ? $"unix://{store}/none.sock" : "npipe:////./pipe/none", null, cancellationToken));
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    [Fact]
    public void Says_where_it_looked_when_it_is_not_there()
    {
        string directory = Path.Combine(Path.GetTempPath(), "rulidot-no-docker-" + Guid.NewGuid().ToString("N"));

        var e = Assert.Throws<DistributedApplicationException>(() => DockerCliCommand.Find(directory));

        Assert.Contains(Path.Combine(directory, DockerCliCommand.FileName), e.Message);
        Assert.Contains("DockerCliDirectory", e.Message);
    }
}

public sealed class RulidotContainerRuntimeLogTests
{
    [Fact]
    public void Tells_of_the_servers_failures_and_keeps_their_details_for_debug()
    {
        var logger = new RecordingLogger();

        RulidotContainerRuntime.LogServerMessage(logger, "POST /v1.48/images/create: RegistryException: docker.io limits how many pulls are made\n   at Pull()");
        RulidotContainerRuntime.LogServerMessage(logger, "reaper 0123456789ab: connected");
        RulidotContainerRuntime.LogServerMessage(logger, "accept: refused");

        Assert.Equal(
        [
            (LogLevel.Warning, "POST /v1.48/images/create: RegistryException: docker.io limits how many pulls are made"),
            (LogLevel.Debug, "POST /v1.48/images/create: RegistryException: docker.io limits how many pulls are made\n   at Pull()"),
            (LogLevel.Debug, "reaper 0123456789ab: connected"),
            (LogLevel.Warning, "accept: refused"),
        ], logger.Entries);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
