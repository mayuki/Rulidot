using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Rulidot.Containers.DockerCli.EngineClient;

namespace Rulidot.Containers.DockerCli;

/// <summary>The container commands (<c>docker create</c>, <c>docker container ls</c>, ...).</summary>
internal static class ContainerCommands
{
    public static IEnumerable<CommandInfo> All()
    {
        foreach (string prefix in new[] { "", "container " })
        {
            yield return new($"{prefix}create", "[OPTIONS] IMAGE [COMMAND] [ARG...]", "Create a new container", CreateAsync);
            yield return new($"{prefix}run", "[OPTIONS] IMAGE [COMMAND] [ARG...]", "Create and run a new container from an image", RunAsync);
            yield return new($"{prefix}start", "[OPTIONS] CONTAINER [CONTAINER...]", "Start one or more stopped containers", StartAsync);
            yield return new($"{prefix}stop", "[OPTIONS] CONTAINER [CONTAINER...]", "Stop one or more running containers", (c, a) => SignalAsync(c, a, "stop"));
            yield return new($"{prefix}restart", "[OPTIONS] CONTAINER [CONTAINER...]", "Restart one or more containers", (c, a) => SignalAsync(c, a, "restart"));
            yield return new($"{prefix}kill", "[OPTIONS] CONTAINER [CONTAINER...]", "Kill one or more running containers", (c, a) => SignalAsync(c, a, "kill"));
            yield return new($"{prefix}rm", "[OPTIONS] CONTAINER [CONTAINER...]", "Remove one or more containers", RemoveAsync);
            yield return new($"{prefix}logs", "[OPTIONS] CONTAINER", "Fetch the logs of a container", LogsAsync);
            yield return new($"{prefix}exec", "[OPTIONS] CONTAINER COMMAND [ARG...]", "Execute a command in a running container", ExecAsync);
            yield return new($"{prefix}attach", "[OPTIONS] CONTAINER", "Attach local standard input, output, and error streams to a running container", AttachAsync);
            yield return new($"{prefix}cp", "[OPTIONS] CONTAINER:SRC_PATH DEST_PATH|-\n\tdocker cp [OPTIONS] SRC_PATH|- CONTAINER:DEST_PATH", "Copy files/folders between a container and the local filesystem", CopyAsync);
            yield return new($"{prefix}wait", "CONTAINER [CONTAINER...]", "Block until one or more containers stop, then print their exit codes", WaitAsync);
        }
        yield return new("ps", "[OPTIONS]", "List containers", ListAsync);
        foreach (string alias in new[] { "ls", "ps", "list" })
            yield return new($"container {alias}", "[OPTIONS]", "List containers", ListAsync);
        yield return new("container inspect", "[OPTIONS] CONTAINER [CONTAINER...]", "Display detailed information on one or more containers", InspectAsync);
        yield return new("container prune", "[OPTIONS]", "Remove all stopped containers", PruneAsync);
        yield return new("container rename", "CONTAINER NEW_NAME", "Rename a container", (c, a) => throw new CliException("Error response from daemon: renaming containers is not supported yet"));
    }

    // create, run

    private static async Task<int> CreateAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = CreateOptions.Flags(run: false).Parse(args, interspersed: false);
        flags.RequirePositionals("create", 1);
        string id = await CreateContainerAsync(cli, flags, detach: true);
        Std.WriteLine(id);
        return 0;
    }

    private static async Task<int> RunAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = CreateOptions.Flags(run: true).Parse(args, interspersed: false);
        flags.RequirePositionals("run", 1);
        bool detach = flags.Bool("detach"), interactive = flags.Bool("interactive"), tty = flags.Bool("tty");
        string id;
        try
        {
            id = await CreateContainerAsync(cli, flags, detach);
            if (detach)
            {
                await cli.SendAsync(HttpMethod.Post, $"/containers/{Segment(id)}/start");
                Std.WriteLine(id);
                return 0;
            }
        }
        catch (EngineApiException e)
        {
            throw RunError(e);
        }

        // Attached: attach, wait for the next exit (or the removal), start, copy the streams, exit with the container's code
        await using var attach = await AttachStreamAsync(cli, id, interactive, logs: false);
        await using var wait = await cli.Engine.SendAsync(HttpMethod.Post, $"/containers/{Segment(id)}/wait{Query(("condition", flags.Bool("rm") ? "removed" : "next-exit"))}", cancellationToken: cli.Cancellation);
        await wait.EnsureSuccessAsync(cli.Cancellation);
        try
        {
            await cli.SendAsync(HttpMethod.Post, $"/containers/{Segment(id)}/start");
        }
        catch (EngineApiException e)
        {
            throw RunError(e);
        }
        await PumpAsync(attach, tty, interactive, cli.Cancellation);
        return await ExitCodeAsync(wait, cli.Cancellation);

        static CliException RunError(EngineApiException e)
            => new($"docker: Error response from daemon: {e.Message}\n\nRun 'docker run --help' for more information", 125);
    }

    /// <summary>Creates the container the flags describe, pulling its image as <c>--pull</c> says; its ID.</summary>
    private static async Task<string> CreateContainerAsync(Cli cli, ParsedArgs flags, bool detach)
    {
        string image = flags.Positionals[0];
        var command = flags.Positionals.Skip(1).ToList();
        string policy = flags.Value("pull") ?? "missing";
        if (policy is not ("missing" or "always" or "never")) throw new UsageException($"invalid pull option: '{policy}': must be one of \"always\", \"missing\" or \"never\"");
        string? platform = flags.Value("platform");
        if (policy == "always") await ImageCommands.PullAsync(cli, image, platform, quiet: false, Std.Err);
        var body = CreateOptions.Body(flags, image, command, detach);
        string path = "/containers/create" + Query(("name", flags.Value("name")), ("platform", platform));
        JsonNode? created;
        try
        {
            created = await cli.PostAsync(path, body);
        }
        catch (EngineApiException e) when (e.Status == 404 && policy == "missing" && e.Message.StartsWith("No such image", StringComparison.OrdinalIgnoreCase))
        {
            Std.Error($"Unable to find image '{image}' locally");
            await ImageCommands.PullAsync(cli, image, platform, quiet: false, Std.Err);
            created = await cli.PostAsync(path, body);
        }
        foreach (var warning in created?["Warnings"] as JsonArray ?? [])
            if (warning?.GetValue<string>() is { Length: > 0 } text) Std.Error($"WARNING: {text}");
        return created?["Id"]?.GetValue<string>() ?? throw new CliException("the daemon did not answer with the container's ID");
    }

    // start, stop, restart, kill, rm, wait

    private static async Task<int> StartAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("attach", FlagKind.Bool, 'a')
            .Add("interactive", FlagKind.Bool, 'i')
            .Add("detach-keys", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("start", 1);
        bool attach = flags.Bool("attach"), interactive = flags.Bool("interactive");
        if (attach || interactive)
        {
            if (flags.Positionals.Count > 1) throw new CliException("you cannot start and attach multiple containers at once");
            string container = flags.Positionals[0];
            var inspect = await cli.GetAsync($"/containers/{Segment(container)}/json");
            bool tty = inspect?["Config"]?["Tty"]?.GetValue<bool>() ?? false;
            bool openStdin = inspect?["Config"]?["OpenStdin"]?.GetValue<bool>() ?? false;
            await using var stream = await AttachStreamAsync(cli, container, interactive && openStdin, logs: false);
            await using var wait = await cli.Engine.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/wait?condition=next-exit", cancellationToken: cli.Cancellation);
            await wait.EnsureSuccessAsync(cli.Cancellation);
            await cli.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/start");
            await PumpAsync(stream, tty, interactive && openStdin, cli.Cancellation);
            return await ExitCodeAsync(wait, cli.Cancellation);
        }

        var failed = new List<string>();
        foreach (string container in flags.Positionals)
        {
            try
            {
                await cli.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/start");
                Std.WriteLine(container);
            }
            catch (EngineApiException e)
            {
                Std.Error(Cli.Describe(e));
                failed.Add(container);
            }
        }
        if (failed.Count > 0) throw new CliException($"failed to start containers: {string.Join(", ", failed)}");
        return 0;
    }

    private static async Task<int> SignalAsync(Cli cli, IReadOnlyList<string> args, string action)
    {
        var set = new FlagSet();
        if (action == "kill") set.Add("signal", FlagKind.Value, 's');
        else set.Add("time", FlagKind.Value, 't').Add("timeout", FlagKind.Value).Add("signal", FlagKind.Value, 's');
        var flags = set.Parse(args);
        flags.RequirePositionals(action, 1);
        string? time = flags.Value("time") ?? flags.Value("timeout");
        string query = action == "kill" ? Query(("signal", flags.Value("signal"))) : Query(("signal", flags.Value("signal")), ("t", time));
        var errors = await Cli.EachAsync(flags.Positionals, async container =>
        {
            await cli.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/{action}{query}");
            Std.WriteLine(container);
        });
        Cli.ThrowIfAny(errors);
        return 0;
    }

    private static async Task<int> RemoveAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("force", FlagKind.Bool, 'f')
            .Add("volumes", FlagKind.Bool, 'v')
            .Add("link", FlagKind.Bool, 'l')
            .Parse(args);
        flags.RequirePositionals("rm", 1);
        bool force = flags.Bool("force");
        string query = Query(("v", flags.Bool("volumes") ? "1" : null), ("force", force ? "1" : null), ("link", flags.Bool("link") ? "1" : null));
        var errors = await Cli.EachAsync(flags.Positionals, async container =>
        {
            try
            {
                await cli.SendAsync(HttpMethod.Delete, $"/containers/{Segment(container)}{query}");
            }
            catch (EngineApiException e) when (force && e.Status == 404)
            {
                return;
            }
            Std.WriteLine(container);
        });
        Cli.ThrowIfAny(errors);
        return 0;
    }

    private static async Task<int> WaitAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Parse(args);
        flags.RequirePositionals("wait", 1);
        var errors = await Cli.EachAsync(flags.Positionals, async container =>
        {
            await using var wait = await cli.Engine.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/wait", cancellationToken: cli.Cancellation);
            await wait.EnsureSuccessAsync(cli.Cancellation);
            Std.WriteLine((await ExitCodeAsync(wait, cli.Cancellation)).ToString(CultureInfo.InvariantCulture));
        });
        Cli.ThrowIfAny(errors);
        return 0;
    }

    private static async Task<int> PruneAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Add("filter", FlagKind.List).Parse(args);
        var result = await cli.PostAsync("/containers/prune" + Query(("filters", Filters(flags.Values("filter")))));
        var deleted = result?["ContainersDeleted"] as JsonArray ?? [];
        if (deleted.Count > 0)
        {
            Std.WriteLine("Deleted Containers:");
            foreach (var id in deleted) Std.WriteLine(Template.Text(id));
            Std.WriteLine();
        }
        Std.WriteLine($"Total reclaimed space: {Rows.HumanSize(result?["SpaceReclaimed"]?.GetValue<long>() ?? 0)}");
        return 0;
    }

    // ls, inspect

    private static async Task<int> ListAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("all", FlagKind.Bool, 'a')
            .Add("quiet", FlagKind.Bool, 'q')
            .Add("no-trunc")
            .Add("size", FlagKind.Bool, 's')
            .Add("latest", FlagKind.Bool, 'l')
            .Add("last", FlagKind.Value, 'n')
            .Add("filter", FlagKind.List, 'f')
            .Add("format", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("ps", 0, 0);
        string? limit = flags.Bool("latest") ? "1" : flags.Value("last") is { } last && last != "-1" ? last : null;
        bool all = flags.Bool("all") || limit is not null;
        var list = await cli.GetAsync("/containers/json" + Query(("all", all ? "1" : null), ("limit", limit), ("size", flags.Bool("size") ? "1" : null), ("filters", Filters(flags.Values("filter"))))) as JsonArray ?? [];
        bool trunc = !flags.Bool("no-trunc");
        var now = DateTimeOffset.UtcNow;
        var rows = list.OfType<JsonObject>().Select(c => Rows.Container(c, trunc, now)).ToList();
        if (flags.Bool("quiet"))
        {
            foreach (var row in rows) Std.WriteLine(Rows.Str(row, "ID"));
            return 0;
        }
        if (flags.Value("format") is { } format)
        {
            foreach (var row in rows) Std.WriteLine(Template.Render(format, row, row: true));
            return 0;
        }
        Table.Write(["CONTAINER ID", "IMAGE", "COMMAND", "CREATED", "STATUS", "PORTS", "NAMES"],
            rows.Select(r => (IReadOnlyList<string>)[.. new[] { "ID", "Image", "Command", "RunningFor", "Status", "Ports", "Names" }.Select(k => Rows.Str(r, k))]));
        return 0;
    }

    private static Task<int> InspectAsync(Cli cli, IReadOnlyList<string> args)
        => Inspect.RunAsync(cli, args, "container inspect", name => cli.GetAsync($"/containers/{Segment(name)}/json"), sizeFlag: true);

    // logs

    private static async Task<int> LogsAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("follow", FlagKind.Bool, 'f')
            .Add("timestamps", FlagKind.Bool, 't')
            .Add("details")
            .Add("tail", FlagKind.Value, 'n')
            .Add("since", FlagKind.Value)
            .Add("until", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("logs", 1, 1);
        string container = flags.Positionals[0];
        var inspect = await cli.GetAsync($"/containers/{Segment(container)}/json");
        bool tty = inspect?["Config"]?["Tty"]?.GetValue<bool>() ?? false;
        string query = Query(
            ("stdout", "1"), ("stderr", "1"),
            ("follow", flags.Bool("follow") ? "1" : null),
            ("timestamps", flags.Bool("timestamps") ? "1" : null),
            ("details", flags.Bool("details") ? "1" : null),
            ("tail", flags.Value("tail")),
            ("since", Since(flags.Value("since"))),
            ("until", Since(flags.Value("until"))));
        await using var response = await cli.Engine.SendAsync(HttpMethod.Get, $"/containers/{Segment(container)}/logs{query}", cancellationToken: cli.Cancellation);
        await response.EnsureSuccessAsync(cli.Cancellation);
        if (tty) await StdCopy.CopyRawAsync(response.Body, Std.Out, cli.Cancellation);
        else await StdCopy.DemultiplexAsync(response.Body, Std.Out, Std.Err, cli.Cancellation);
        return 0;
    }

    /// <summary><c>--since</c>, <c>--until</c>: a Unix time as given, a duration before now (<c>10m</c>), or an RFC 3339 time.</summary>
    internal static string? Since(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.All(c => char.IsAsciiDigit(c) || c == '.')) return value;
        try
        {
            long nanos = GoTime.ParseDuration(value);
            var time = DateTimeOffset.UtcNow.AddTicks(-nanos / 100);
            return (time.ToUnixTimeMilliseconds() / 1000.0).ToString("0.000000000", CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return (parsed.ToUnixTimeMilliseconds() / 1000.0).ToString("0.000000000", CultureInfo.InvariantCulture);
        throw new UsageException($"invalid value for \"since\": failed to parse value as time or duration: \"{value}\"");
    }

    // exec, attach

    private static async Task<int> ExecAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("interactive", FlagKind.Bool, 'i')
            .Add("tty", FlagKind.Bool, 't')
            .Add("detach", FlagKind.Bool, 'd')
            .Add("env", FlagKind.List, 'e')
            .Add("env-file", FlagKind.List)
            .Add("workdir", FlagKind.Value, 'w')
            .Add("user", FlagKind.Value, 'u')
            .Add("privileged")
            .Add("detach-keys", FlagKind.Value)
            .Parse(args, interspersed: false);
        flags.RequirePositionals("exec", 2);
        string container = flags.Positionals[0];
        bool interactive = flags.Bool("interactive"), tty = flags.Bool("tty"), detach = flags.Bool("detach");
        var body = new JsonObject
        {
            ["User"] = flags.Value("user") ?? "",
            ["Privileged"] = flags.Bool("privileged"),
            ["Tty"] = tty,
            ["AttachStdin"] = interactive && !detach,
            ["AttachStderr"] = !detach,
            ["AttachStdout"] = !detach,
            ["Detach"] = detach,
            ["Env"] = new JsonArray([.. CreateOptions.Env(flags).Select(e => (JsonNode)e)]),
            ["WorkingDir"] = flags.Value("workdir") ?? "",
            ["Cmd"] = new JsonArray([.. flags.Positionals.Skip(1).Select(c => (JsonNode)c)]),
        };
        if (flags.Value("detach-keys") is { } keys) body["DetachKeys"] = keys;
        var created = await cli.PostAsync($"/containers/{Segment(container)}/exec", body);
        string id = created?["Id"]?.GetValue<string>() ?? throw new CliException("exec ID empty");
        if (detach)
        {
            await cli.SendAsync(HttpMethod.Post, $"/exec/{Segment(id)}/start", new JsonObject { ["Detach"] = true, ["Tty"] = tty });
            return 0;
        }
        await using (var stream = await cli.Engine.SendAsync(HttpMethod.Post, $"/exec/{Segment(id)}/start", new JsonObject { ["Detach"] = false, ["Tty"] = tty }, hijack: true, cancellationToken: cli.Cancellation))
        {
            await stream.EnsureSuccessAsync(cli.Cancellation);
            await PumpAsync(stream, tty, interactive, cli.Cancellation);
        }
        var inspect = await cli.GetAsync($"/exec/{Segment(id)}/json");
        return inspect?["ExitCode"]?.GetValue<int>() ?? 0;
    }

    private static async Task<int> AttachAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("no-stdin")
            .Add("sig-proxy")
            .Add("detach-keys", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("attach", 1, 1);
        string container = flags.Positionals[0];
        var inspect = await cli.GetAsync($"/containers/{Segment(container)}/json");
        if (inspect?["State"]?["Running"]?.GetValue<bool>() != true) throw new CliException("You cannot attach to a stopped container, start it first");
        bool tty = inspect["Config"]?["Tty"]?.GetValue<bool>() ?? false;
        bool stdin = !flags.Bool("no-stdin") && (inspect["Config"]?["OpenStdin"]?.GetValue<bool>() ?? false);
        await using var wait = await cli.Engine.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/wait", cancellationToken: cli.Cancellation);
        await wait.EnsureSuccessAsync(cli.Cancellation);
        await using (var stream = await AttachStreamAsync(cli, container, stdin, logs: false))
            await PumpAsync(stream, tty, stdin, cli.Cancellation);
        return await ExitCodeAsync(wait, cli.Cancellation);
    }

    /// <summary>A hijacked <c>POST /containers/{id}/attach</c> for the container's output (and input).</summary>
    private static async Task<EngineResponse> AttachStreamAsync(Cli cli, string container, bool stdin, bool logs)
    {
        string query = Query(("stream", "1"), ("stdin", stdin ? "1" : null), ("stdout", "1"), ("stderr", "1"), ("logs", logs ? "1" : null));
        var response = await cli.Engine.SendAsync(HttpMethod.Post, $"/containers/{Segment(container)}/attach{query}", hijack: true, cancellationToken: cli.Cancellation);
        try
        {
            await response.EnsureSuccessAsync(cli.Cancellation);
            return response;
        }
        catch
        {
            await response.DisposeAsync();
            throw;
        }
    }

    /// <summary>Copies a hijacked stream to stdout and stderr until it ends, and stdin to it when asked (then half-closes it).</summary>
    private static async Task PumpAsync(EngineResponse stream, bool tty, bool stdin, CancellationToken cancellationToken)
    {
        if (stdin)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Std.In.CopyToAsync(stream.Connection.Stream, cancellationToken);
                    await stream.Connection.Stream.FlushAsync(cancellationToken);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
                {
                }
                stream.Connection.CloseWrite();
            }, CancellationToken.None);
        }
        try
        {
            if (tty) await StdCopy.CopyRawAsync(stream.Body, Std.Out, cancellationToken);
            else await StdCopy.DemultiplexAsync(stream.Body, Std.Out, Std.Err, cancellationToken);
        }
        catch (IOException)
        {
            // The daemon closed the connection hard: the end of the stream all the same
        }
    }

    /// <summary>The <c>StatusCode</c> of a wait's answer, once it comes.</summary>
    private static async Task<int> ExitCodeAsync(EngineResponse wait, CancellationToken cancellationToken)
    {
        string text = await wait.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var result = JsonNode.Parse(text);
        if (result?["Error"]?["Message"]?.GetValue<string>() is { Length: > 0 } error) throw new CliException(error, 125);
        return result?["StatusCode"]?.GetValue<int>() ?? 0;
    }

    // cp

    private static async Task<int> CopyAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("archive", FlagKind.Bool, 'a')
            .Add("follow-link", FlagKind.Bool, 'L')
            .Add("quiet", FlagKind.Bool, 'q')
            .Parse(args);
        flags.RequirePositionals("cp", 2, 2);
        var (srcContainer, srcPath) = SplitCopyArgument(flags.Positionals[0]);
        var (dstContainer, dstPath) = SplitCopyArgument(flags.Positionals[1]);
        if (srcContainer is not null && dstContainer is not null) throw new CliException("copying between containers is not supported");
        if (srcContainer is null && dstContainer is null) throw new CliException("must specify at least one container source");
        if (dstContainer is not null) await CopyToContainerAsync(cli, srcPath, dstContainer, dstPath, flags.Bool("archive"), flags.Bool("follow-link"));
        else await CopyFromContainerAsync(cli, srcContainer!, srcPath, dstPath, flags.Bool("follow-link"));
        return 0;
    }

    /// <summary><c>CONTAINER:PATH</c>, or a local path (one that starts with <c>/</c> or <c>.</c>, or has no colon).</summary>
    internal static (string? Container, string Path) SplitCopyArgument(string argument)
    {
        if (argument == "-" || argument.StartsWith('/') || argument.StartsWith('.') || Path.IsPathRooted(argument)) return (null, argument);
        int colon = argument.IndexOf(':');
        return colon <= 0 ? (null, argument) : (argument[..colon], argument[(colon + 1)..]);
    }

    private static async Task CopyToContainerAsync(Cli cli, string source, string container, string destination, bool archive, bool followLink)
    {
        var stat = await StatPathAsync(cli, container, destination);
        string ArchiveQuery(string path) => Query(("path", path), ("noOverwriteDirNonDir", "true"), ("copyUIDGID", archive ? "true" : null));
        if (source == "-")
        {
            if (stat is null) throw new CliException($"Error response from daemon: Could not find the file {destination} in container {container}");
            if (!stat.Value.IsDirectory) throw new CliException($"destination \"{container}:{destination}\" must be a directory");
            await using var response = await cli.Engine.SendAsync(HttpMethod.Put, $"/containers/{Segment(container)}/archive{ArchiveQuery(destination)}", body: Std.In, cancellationToken: cli.Cancellation);
            await response.EnsureSuccessAsync(cli.Cancellation);
            return;
        }

        string full = Path.GetFullPath(source);
        bool isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full)) throw new CliException($"lstat {full}: no such file or directory");
        // Into an existing directory under the source's name; otherwise as the destination's name, in its directory
        string targetDirectory, rootName;
        bool contentsOnly = source.EndsWith("/.", StringComparison.Ordinal) || source.EndsWith("\\.", StringComparison.Ordinal);
        if (stat is { IsDirectory: true })
        {
            targetDirectory = destination;
            rootName = contentsOnly ? "." : Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar));
        }
        else
        {
            if (stat is not null && isDirectory) throw new CliException($"cannot copy a directory to a file: {container}:{destination}");
            if (destination.EndsWith('/')) throw new CliException($"no such directory: {container}:{destination}");
            string trimmed = destination.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            targetDirectory = slash <= 0 ? "/" : trimmed[..slash];
            rootName = trimmed[(slash + 1)..];
        }

        await using var tar = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            if (!isDirectory) await writer.WriteEntryAsync(full, rootName, cli.Cancellation);
            else
            {
                if (rootName != ".") await writer.WriteEntryAsync(full, rootName + "/", cli.Cancellation);
                foreach (string entry in Directory.EnumerateFileSystemEntries(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                {
                    string relative = Path.GetRelativePath(full, entry).Replace('\\', '/');
                    string name = rootName == "." ? relative : $"{rootName}/{relative}";
                    await writer.WriteEntryAsync(entry, Directory.Exists(entry) && !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint) ? name + "/" : name, cli.Cancellation);
                }
            }
        }
        tar.Position = 0;
        await using var put = await cli.Engine.SendAsync(HttpMethod.Put, $"/containers/{Segment(container)}/archive{ArchiveQuery(targetDirectory)}", body: tar, cancellationToken: cli.Cancellation);
        await put.EnsureSuccessAsync(cli.Cancellation);
    }

    private static async Task CopyFromContainerAsync(Cli cli, string container, string source, string destination, bool followLink)
    {
        await using var response = await cli.Engine.SendAsync(HttpMethod.Get, $"/containers/{Segment(container)}/archive{Query(("path", source))}", cancellationToken: cli.Cancellation);
        await response.EnsureSuccessAsync(cli.Cancellation);
        if (destination == "-")
        {
            await StdCopy.CopyRawAsync(response.Body, Std.Out, cli.Cancellation);
            return;
        }

        // Into an existing directory as the archive has it; otherwise renamed to the destination, in its directory
        string full = Path.GetFullPath(destination);
        string targetDirectory;
        string? rename = null;
        if (Directory.Exists(full)) targetDirectory = full;
        else
        {
            targetDirectory = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar)) ?? full;
            if (!Directory.Exists(targetDirectory)) throw new CliException($"no such directory: {targetDirectory}");
            rename = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar));
        }
        string root = Path.GetFullPath(targetDirectory);
        await using var reader = new TarReader(response.Body);
        string? archiveRoot = null;
        while (await reader.GetNextEntryAsync(copyData: false, cli.Cancellation) is { } entry)
        {
            string name = entry.Name.TrimStart('/');
            string first = name.Split('/')[0];
            archiveRoot ??= first;
            if (rename is not null && first == archiveRoot) name = rename + name[first.Length..];
            string target = Path.GetFullPath(Path.Combine(root, name));
            if (!target.StartsWith(root, StringComparison.Ordinal)) throw new CliException($"invalid path in the archive: {entry.Name}");
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.SymbolicLink:
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target) || Directory.Exists(target)) File.Delete(target);
                    File.CreateSymbolicLink(target, entry.LinkName);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await entry.ExtractToFileAsync(target, overwrite: true, cli.Cancellation);
                    break;
            }
        }
    }

    private readonly record struct PathStat(string Name, long Size, bool IsDirectory);

    /// <summary><c>HEAD /containers/{id}/archive</c>: the path's stat, or null when it does not exist.</summary>
    private static async Task<PathStat?> StatPathAsync(Cli cli, string container, string path)
    {
        await using var response = await cli.Engine.SendAsync(HttpMethod.Head, $"/containers/{Segment(container)}/archive{Query(("path", path))}", cancellationToken: cli.Cancellation);
        if (response.Status == 404 && response.Headers.ContainsKey("X-Docker-Container-Path-Stat") is false)
        {
            // A missing container or a missing path: the daemon's GET says which
            var inspect = await cli.Engine.SendAsync(HttpMethod.Get, $"/containers/{Segment(container)}/json", cancellationToken: cli.Cancellation);
            await using (inspect) await inspect.EnsureSuccessAsync(cli.Cancellation);
            return null;
        }
        await response.EnsureSuccessAsync(cli.Cancellation);
        if (!response.Headers.TryGetValue("X-Docker-Container-Path-Stat", out string? header)) return null;
        var stat = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(header)));
        // Go's os.FileMode: the directory bit is the top one
        uint mode = (uint)(stat?["mode"]?.GetValue<long>() ?? 0);
        return new PathStat(stat?["name"]?.GetValue<string>() ?? "", stat?["size"]?.GetValue<long>() ?? 0, (mode & 0x8000_0000u) != 0);
    }
}

/// <summary>The inspect commands: each object's JSON, as an indented array or one <c>--format</c> line each.</summary>
internal static class Inspect
{
    private static readonly JsonSerializerOptions s_indented = new()
    {
        WriteIndented = true,
        IndentSize = 4,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(Cli cli, IReadOnlyList<string> args, string command, Func<string, Task<JsonNode?>> get, bool sizeFlag = false, string? notFoundMessage = null)
    {
        var set = new FlagSet().Add("format", FlagKind.Value, 'f').Add("type", FlagKind.Value);
        if (sizeFlag) set.Add("size", FlagKind.Bool, 's');
        var flags = set.Parse(args);
        flags.RequirePositionals(command, 1);
        var found = new List<JsonNode?>();
        var errors = await Cli.EachAsync(flags.Positionals, async name =>
        {
            try
            {
                found.Add(await get(name));
            }
            catch (EngineApiException e) when (e.Status == 404 && notFoundMessage is not null)
            {
                throw new CliException(string.Format(CultureInfo.InvariantCulture, notFoundMessage, name));
            }
        });
        if (flags.Value("format") is { Length: > 0 } format)
        {
            if (found.Count == 0) Std.WriteLine();
            foreach (var item in found) Std.WriteLine(Template.Render(format, item));
        }
        else
            Std.WriteLine(found.Count == 0 ? "[]" : new JsonArray([.. found.Select(f => f?.DeepClone())]).ToJsonString(s_indented));
        Cli.ThrowIfAny(errors);
        return 0;
    }
}
