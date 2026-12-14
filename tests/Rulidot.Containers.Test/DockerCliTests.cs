using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Rulidot.Containers.DockerCli;

namespace Rulidot.Containers.Test;

/// <summary>The parts of the docker CLI that need no daemon: its flags, specs and output formats.</summary>
public sealed class DockerCliFormatTests
{
    [Fact]
    public void ParsesFlagsAsTheDockerCliDoes()
    {
        var set = new FlagSet()
            .Add("interactive", FlagKind.Bool, 'i')
            .Add("tty", FlagKind.Bool, 't')
            .Add("env", FlagKind.List, 'e')
            .Add("name", FlagKind.Value)
            .Add("archive", FlagKind.Bool, 'a');
        var parsed = set.Parse(["-it", "-eA=1", "--env", "B=2", "--name=x", "-a=false", "image", "sh", "-c", "exit 1"], interspersed: false);
        Assert.True(parsed.Bool("interactive"));
        Assert.True(parsed.Bool("tty"));
        Assert.False(parsed.Bool("archive"));
        Assert.True(parsed.Has("archive"));
        Assert.Equal(["A=1", "B=2"], parsed.Values("env"));
        Assert.Equal("x", parsed.Value("name"));
        // Flags end at the image: the rest is the container's command
        Assert.Equal(["image", "sh", "-c", "exit 1"], parsed.Positionals);

        Assert.Equal("unknown flag: --nope", Assert.Throws<UsageException>(() => set.Parse(["--nope"])).Message);
        var missing = Assert.Throws<UsageException>(() => set.Parse([]).RequirePositionals("start", 1));
        Assert.Equal("'docker start' requires at least 1 argument", missing.Message);
        Assert.Equal(1, missing.ExitCode);
    }

    [Fact]
    public void ReadsTheSpecsAspireWrites()
    {
        // DCP: -p 127.0.0.1::8080, -p 127.0.0.1:0:9090/udp
        var (key, binding) = CreateOptions.ParsePublish("127.0.0.1::8080");
        Assert.Equal("8080/tcp", key);
        Assert.Equal("""{"HostIp":"127.0.0.1","HostPort":""}""", binding.ToJsonString());
        (key, binding) = CreateOptions.ParsePublish("127.0.0.1:0:9090/udp");
        Assert.Equal("9090/udp", key);
        Assert.Equal("0", binding["HostPort"]!.GetValue<string>());
        (key, binding) = CreateOptions.ParsePublish("[::1]:8443:443");
        Assert.Equal(("443/tcp", "::1", "8443"), (key, binding["HostIp"]!.GetValue<string>(), binding["HostPort"]!.GetValue<string>()));

        Assert.Equal("""{"Type":"volume","Source":"data","Target":"/data","ReadOnly":true}""",
            CreateOptions.ParseMount("type=volume,src=data,target=/data,readonly").ToJsonString());
        var (network, aliases) = CreateOptions.ParseNetwork("name=net1,alias=web,alias=web.dev.internal");
        Assert.Equal("net1", network);
        Assert.Equal(["web", "web.dev.internal"], aliases);
        Assert.Equal(1_000_000_000L, GoTime.ParseDuration("1000ms"));
        Assert.Equal(90_000_000_000L, GoTime.ParseDuration("1m30s"));
        Assert.Equal("""{"Name":"on-failure","MaximumRetryCount":3}""", CreateOptions.ParseRestart("on-failure:3").ToJsonString());
    }

    [Fact]
    public void WritesJsonAsGoDoes()
    {
        var item = JsonNode.Parse("""{"Cmd":"a >&2 <b>","Labels":{"z":"1","a":"2"}}""");
        // Templates' json does not escape HTML; the rows of list commands (json.Marshal) do; maps are sorted
        Assert.Equal("""{"Cmd":"a >&2 <b>","Labels":{"a":"2","z":"1"}}""", Template.Render("{{json .}}", item));
        Assert.Equal("""{"Cmd":"a \u003e\u00262 \u003cb\u003e","Labels":{"a":"2","z":"1"}}""", Template.Render("{{json .}}", item, row: true));
        Assert.Equal("a >&2 <b> 1", Template.Render("{{.Cmd}} {{index .Labels \"z\"}}", item));
        Assert.Equal("\"sh -c \\\"x\\\"\\n\"", Rows.Quote("sh -c \"x\"\n"));
        Assert.Equal("2026-12-14 10:39:07.4836016 +0000 UTC", GoTime.FromRfc3339("2026-12-14T10:39:07.4836016Z"));
    }

    [Fact]
    public void ListsPortsAsDockerPs()
    {
        var ports = JsonNode.Parse("""
            [{"PrivatePort":8080,"Type":"tcp","IP":"127.0.0.1","PublicPort":33633},
             {"PrivatePort":9090,"Type":"udp","IP":"127.0.0.1","PublicPort":47631},
             {"PrivatePort":81,"Type":"tcp"},{"PrivatePort":80,"Type":"tcp"},{"PrivatePort":82,"Type":"tcp"}]
            """)!.AsArray();
        Assert.Equal("80-82/tcp, 127.0.0.1:33633->8080/tcp, 127.0.0.1:47631->9090/udp", Rows.DisplayablePorts(ports));
    }

    [Fact]
    public void NormalizesImageReferences()
    {
        Assert.Equal("docker.io/library/alpine:latest", ImageName.Parse("alpine").Full);
        Assert.Equal("docker.io/grafana/otel-lgtm:0.8", ImageName.Parse("grafana/otel-lgtm:0.8").Full);
        var digest = ImageName.Parse("mcr.microsoft.com/dotnet/aspire-dashboard:9@sha256:abc");
        Assert.Equal(("mcr.microsoft.com/dotnet/aspire-dashboard", "sha256:abc"), (digest.Name, digest.TagOrDigest));
        Assert.Equal("localhost:5000/app:1", ImageName.Parse("localhost:5000/app:1").Full);
        Assert.Equal(("c1", "/tmp"), ContainerCommands.SplitCopyArgument("c1:/tmp"));
        Assert.Equal(((string?)null, "./a:b"), ContainerCommands.SplitCopyArgument("./a:b"));
    }
}

/// <summary>
/// The docker CLI against the daemon of <see cref="DockerApiFixture"/>, in this process: the commands Aspire's DCP runs,
/// with the output and exit codes it reads (as the Docker CLI 29 writes them).
/// </summary>
public sealed class DockerCliTests(DockerApiFixture fixture) : IClassFixture<DockerApiFixture>, IAsyncLifetime
{
    private const string Image = TestImage.Reference;

    private readonly string _prefix = "cli" + Guid.NewGuid().ToString("N")[..8];

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Result(int ExitCode, string Stdout, string Stderr);

    /// <summary>Runs a command line (the CLI's standard streams are its own here: the tests of this class run one by one).</summary>
    private async Task<Result> DockerWithInputAsync(string? stdin, params string[] args)
    {
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        Std.Out = stdout;
        Std.Err = stderr;
        Std.In = new MemoryStream(Encoding.UTF8.GetBytes(stdin ?? ""));
        int exitCode = await Program.RunAsync(args, Token, fixture.Endpoint);
        return new(exitCode, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
    }

    private Task<Result> DockerAsync(params string[] args) => DockerWithInputAsync(null, args);

    [Fact]
    public async Task ReportsTheVersionsDcpChecks()
    {
        var version = await DockerAsync("--version");
        Assert.Matches(@"^Docker version 28\.0\.4\S*, build", version.Stdout);
        var json = await DockerAsync("version", "--format", "{{json .}}");
        Assert.Equal(0, json.ExitCode);
        var parsed = JsonNode.Parse(json.Stdout)!;
        Assert.Equal(EngineClient.ApiVersion, parsed["Client"]!["ApiVersion"]!.GetValue<string>());
        Assert.StartsWith("28.", parsed["Server"]!["Version"]!.GetValue<string>());
    }

    [Fact]
    public async Task ManagesNetworksAndVolumesWithDockersOutput()
    {
        string network = _prefix + "net", volume = _prefix + "vol";
        var created = await DockerAsync("network", "create", "--label", "dcp=1", "--label", "app=test", network);
        Assert.Equal(0, created.ExitCode);
        Assert.Matches("^[0-9a-f]{64}\n$", created.Stdout);
        var duplicate = await DockerAsync("network", "create", network);
        Assert.Equal((1, $"Error response from daemon: network with name {network} already exists\n"), (duplicate.ExitCode, duplicate.Stderr));

        var listed = await DockerAsync("network", "ls", "--no-trunc", "--filter", "label=dcp=1", "--format", "{{json .}}");
        var row = JsonNode.Parse(listed.Stdout.Split('\n').Single(l => l.Contains(network)))!;
        Assert.Equal("app=test,dcp=1", row["Labels"]!.GetValue<string>());
        Assert.Equal(("false", "false", "bridge"), (row["IPv6"]!.GetValue<string>(), row["Internal"]!.GetValue<string>(), row["Driver"]!.GetValue<string>()));

        var inspected = await DockerAsync("network", "inspect", "--format", "{{json .}}", network, "no" + network);
        Assert.Equal(1, inspected.ExitCode);
        Assert.Equal(network, JsonNode.Parse(inspected.Stdout)!["Name"]!.GetValue<string>());
        Assert.Equal($"Error response from daemon: network no{network} not found\n", inspected.Stderr);

        Assert.Equal($"{volume}\n", (await DockerAsync("volume", "create", "--label", "dcp=1", volume)).Stdout);
        Assert.Contains(volume, (await DockerAsync("volume", "ls", "--quiet", "--filter", "label=dcp=1")).Stdout.Split('\n'));
        var missingVolume = await DockerAsync("volume", "inspect", "--format", "{{json .}}", "no" + volume);
        Assert.Equal((1, "\n", $"Error response from daemon: get no{volume}: no such volume\n"), (missingVolume.ExitCode, missingVolume.Stdout, missingVolume.Stderr));

        var removedVolumes = await DockerAsync("volume", "rm", volume, "no" + volume);
        Assert.Equal((1, $"{volume}\n"), (removedVolumes.ExitCode, removedVolumes.Stdout));
        var removedNetworks = await DockerAsync("network", "rm", network, "no" + network);
        Assert.Equal((1, $"{network}\n", $"Error response from daemon: network no{network} not found\nexit status 1\n"),
            (removedNetworks.ExitCode, removedNetworks.Stdout, removedNetworks.Stderr));
    }

    [Fact]
    public async Task RunsAContainerAsDcpDoes()
    {
        string name = _prefix + "c1", network = _prefix + "net";
        Assert.Equal(0, (await DockerAsync("network", "create", network)).ExitCode);
        try
        {
            // The image is not there yet: pulled, as --pull missing says
            var created = await DockerAsync("create", "--name", name, "--network", $"name={network},alias=web",
                "-p", "127.0.0.1::8080", "-e", "B=two words", "--label", "dcp=1", "--pull", "missing",
                "--health-cmd", "true", "--health-interval", "1000ms", "--entrypoint", "sh",
                Image, "-c", "echo out-line; echo err-line >&2; exec nc -lk -p 8080 -e echo hi");
            Assert.True(created.ExitCode == 0, created.Stderr);
            string id = created.Stdout.Trim();
            Assert.Matches("^[0-9a-f]{64}$", id);

            var start = await DockerAsync("container", "start", name, "no" + name);
            Assert.Equal((1, $"{name}\n", $"Error response from daemon: No such container: no{name}\nfailed to start containers: no{name}\n"),
                (start.ExitCode, start.Stdout, start.Stderr));
            // A start of a started container is no error (304)
            var again = await DockerAsync("container", "start", name);
            Assert.Equal((0, $"{name}\n"), (again.ExitCode, again.Stdout));

            var listed = await DockerAsync("container", "ls", "--no-trunc", "--filter", "label=dcp=1", "--filter", $"network={network}", "--format", "{{json .}}");
            var row = JsonNode.Parse(listed.Stdout.Trim())!;
            Assert.Equal((id, name, "running", network), (row["ID"]!.GetValue<string>(), row["Names"]!.GetValue<string>(), row["State"]!.GetValue<string>(), row["Networks"]!.GetValue<string>()));
            Assert.Matches(@"^127\.0\.0\.1:\d+->8080/tcp$", row["Ports"]!.GetValue<string>());
            Assert.Contains("\\u003e\\u00262", listed.Stdout);

            var inspected = JsonNode.Parse((await DockerAsync("container", "inspect", "--format", "{{json .}}", name)).Stdout)!;
            Assert.Contains("B=two words", inspected["Config"]!["Env"]!.AsArray().Select(e => e!.GetValue<string>()));
            Assert.Contains("web", inspected["NetworkSettings"]!["Networks"]![network]!["Aliases"]!.AsArray().Select(a => a!.GetValue<string>()));

            var exec = await DockerWithInputAsync("from-stdin\n", "exec", "--interactive", "--workdir", "/tmp", "-e", "X=y", name, "sh", "-c", "pwd; echo $X; head -n 1; echo e >&2; exit 3");
            Assert.Equal((3, "/tmp\ny\nfrom-stdin\n", "e\n"), (exec.ExitCode, exec.Stdout, exec.Stderr));

            // Files as DCP copies them: a tar on stdin
            var tar = new MemoryStream();
            using (var writer = new TarWriter(tar, leaveOpen: true))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "copied.txt") { DataStream = new MemoryStream("copied\n"u8.ToArray()) };
                writer.WriteEntry(entry);
            }
            Std.In = tar;
            tar.Position = 0;
            var stdout = new MemoryStream();
            Std.Out = stdout;
            Std.Err = new MemoryStream();
            Assert.Equal(0, await Program.RunAsync(["container", "cp", "-a=false", "-", $"{name}:/tmp"], Token, fixture.Endpoint));
            Assert.Equal("copied\n", (await DockerAsync("exec", name, "cat", "/tmp/copied.txt")).Stdout);

            var logs = await DockerAsync("container", "logs", name);
            Assert.Equal(("out-line\n", "err-line\n"), (logs.Stdout, logs.Stderr));
            Assert.Matches(@"^\d{4}-\d\d-\d\dT[\d:.]+Z out-line\n$", (await DockerAsync("container", "logs", "--timestamps", name)).Stdout);

            var stop = await DockerAsync("container", "stop", "-t", "2", name, "no" + name);
            Assert.Equal((1, $"{name}\n", $"Error response from daemon: No such container: no{name}\n"), (stop.ExitCode, stop.Stdout, stop.Stderr));
        }
        finally
        {
            var removed = await DockerAsync("container", "rm", "-v", "--force", name, "no" + name);
            Assert.Equal((0, $"{name}\n"), (removed.ExitCode, removed.Stdout));
            await DockerAsync("network", "rm", network);
        }
    }

    [Fact]
    public async Task StartsAttachedAndRunsWithTheContainersExitCode()
    {
        string attached = _prefix + "a", detached = _prefix + "d", foreground = _prefix + "f";
        try
        {
            Assert.Equal(0, (await DockerAsync("create", "--name", attached, Image, "sh", "-c", "echo attached-out; echo attached-err >&2; exit 5")).ExitCode);
            var start = await DockerAsync("container", "start", "--attach", attached);
            Assert.Equal((5, "attached-out\n", "attached-err\n"), (start.ExitCode, start.Stdout, start.Stderr));

            var run = await DockerAsync("run", "--name", detached, "--detach", Image, "sh", "-c", "exit 7");
            Assert.Matches("^[0-9a-f]{64}\n$", run.Stdout);
            Assert.Equal("7\n", (await DockerAsync("wait", detached)).Stdout);

            var foregroundRun = await DockerWithInputAsync("piped\n", "run", "-i", "--rm", "--name", foreground, Image, "sh", "-c", "head -n 1; echo err >&2; exit 4");
            Assert.Equal((4, "piped\n", "err\n"), (foregroundRun.ExitCode, foregroundRun.Stdout, foregroundRun.Stderr));
            // --rm: gone once docker run ends
            Assert.Equal(1, (await DockerAsync("container", "inspect", foreground)).ExitCode);

            var unknown = await DockerAsync("run", "--frobnicate", Image);
            Assert.Equal(125, unknown.ExitCode);
            Assert.StartsWith("unknown flag: --frobnicate\n\nUsage:  docker run [OPTIONS] IMAGE [COMMAND] [ARG...]", unknown.Stderr);
        }
        finally
        {
            await DockerAsync("rm", "--force", attached, detached, foreground);
        }
    }

    [Fact]
    public async Task StreamsEventsAsJsonLines()
    {
        string network = _prefix + "ev";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stdout = new TextSink();
        Std.Out = stdout;
        Std.Err = new MemoryStream();
        var events = Program.RunAsync(["events", "--filter", "type=network", "--format", "{{json .}}"], cancellation.Token, fixture.Endpoint);
        await Task.Delay(500, Token);
        // The other commands here go through the client alone: their output would mix with the events'
        var client = new EngineClient(DockerHost.Parse(fixture.Endpoint));
        var created = await client.JsonAsync(HttpMethod.Post, "/networks/create", new JsonObject { ["Name"] = network }, Token);
        await client.SendAndCheckAsync(HttpMethod.Delete, $"/networks/{network}", cancellationToken: Token);
        string id = created!["Id"]!.GetValue<string>();
        string text = "";
        for (int i = 0; i < 50 && !text.Contains("\"destroy\""); i++)
        {
            await Task.Delay(100, Token);
            text = stdout.Text;
        }
        cancellation.Cancel();
        await events;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).Where(e => e["Actor"]!["ID"]!.GetValue<string>() == id).ToList();
        Assert.Equal(["create", "destroy"], lines.Select(e => e["Action"]!.GetValue<string>()));
        Assert.All(lines, e => Assert.Equal("network", e["Type"]!.GetValue<string>()));
        Assert.Null(lines[0]["status"]);
    }
}

/// <summary>Output that can be read while a command writes it.</summary>
internal sealed class TextSink : Stream
{
    private readonly StringBuilder _text = new();

    public string Text
    {
        get { lock (_text) return _text.ToString(); }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_text) _text.Append(Encoding.UTF8.GetString(buffer, offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        lock (_text) _text.Append(Encoding.UTF8.GetString(buffer));
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
