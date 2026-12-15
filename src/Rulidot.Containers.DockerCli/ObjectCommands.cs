using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Rulidot.Containers.DockerCli.EngineClient;

namespace Rulidot.Containers.DockerCli;

/// <summary>Every command of the CLI.</summary>
internal static class Commands
{
    public static IEnumerable<CommandInfo> All()
        => ContainerCommands.All()
            .Concat(NetworkCommands.All())
            .Concat(VolumeCommands.All())
            .Concat(ImageCommands.All())
            .Concat(SystemCommands.All());
}

/// <summary><c>docker network ...</c>.</summary>
internal static class NetworkCommands
{
    public static IEnumerable<CommandInfo> All()
    {
        yield return new("network create", "[OPTIONS] NETWORK", "Create a network", CreateAsync);
        foreach (string alias in new[] { "rm", "remove" })
            yield return new($"network {alias}", "NETWORK [NETWORK...]", "Remove one or more networks", RemoveAsync);
        yield return new("network inspect", "[OPTIONS] NETWORK [NETWORK...]", "Display detailed information on one or more networks",
            (cli, args) => Inspect.RunAsync(cli, args, "network inspect", name => cli.GetAsync($"/networks/{Segment(name)}")));
        yield return new("network connect", "[OPTIONS] NETWORK CONTAINER", "Connect a container to a network", ConnectAsync);
        yield return new("network disconnect", "[OPTIONS] NETWORK CONTAINER", "Disconnect a container from a network", DisconnectAsync);
        foreach (string alias in new[] { "ls", "list" })
            yield return new($"network {alias}", "[OPTIONS]", "List networks", ListAsync);
        yield return new("network prune", "[OPTIONS]", "Remove all unused networks", PruneAsync);
    }

    private static async Task<int> CreateAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("driver", FlagKind.Value, 'd')
            .Add("label", FlagKind.List)
            .Add("opt", FlagKind.List, 'o')
            .Add("ipv6")
            .Add("ipv4")
            .Add("internal")
            .Add("attachable")
            .Add("subnet", FlagKind.List)
            .Add("gateway", FlagKind.List)
            .Add("ip-range", FlagKind.List)
            .Parse(args);
        flags.RequirePositionals("network create", 1, 1);
        var body = new JsonObject
        {
            ["Name"] = flags.Positionals[0],
            ["Driver"] = flags.Value("driver") ?? "bridge",
            ["Internal"] = flags.Bool("internal"),
            ["Attachable"] = flags.Bool("attachable"),
            ["Options"] = CreateOptions.Labels(flags.Values("opt")),
            ["Labels"] = CreateOptions.Labels(flags.Values("label")),
        };
        if (flags.Has("ipv6")) body["EnableIPv6"] = flags.Bool("ipv6");
        if (flags.Has("ipv4")) body["EnableIPv4"] = flags.Bool("ipv4");
        var subnets = flags.Values("subnet");
        if (subnets.Count > 0)
        {
            var gateways = flags.Values("gateway");
            var ranges = flags.Values("ip-range");
            body["IPAM"] = new JsonObject
            {
                ["Driver"] = "default",
                ["Config"] = new JsonArray([.. subnets.Select((subnet, i) =>
                {
                    var config = new JsonObject { ["Subnet"] = subnet };
                    if (i < gateways.Count) config["Gateway"] = gateways[i];
                    if (i < ranges.Count) config["IPRange"] = ranges[i];
                    return (JsonNode)config;
                })]),
            };
        }
        var created = await cli.PostAsync("/networks/create", body);
        if (created?["Warning"]?.GetValue<string>() is { Length: > 0 } warning) Std.Error($"WARNING: {warning}");
        Std.WriteLine(created?["Id"]?.GetValue<string>() ?? "");
        return 0;
    }

    private static async Task<int> RemoveAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Parse(args);
        flags.RequirePositionals("network rm", 1);
        bool force = flags.Bool("force");
        bool failed = false;
        foreach (string network in flags.Positionals)
        {
            try
            {
                await cli.SendAsync(HttpMethod.Delete, $"/networks/{Segment(network)}");
                Std.WriteLine(network);
            }
            catch (EngineApiException e) when (force && e.Status == 404)
            {
            }
            catch (EngineApiException e)
            {
                Std.Error(Cli.Describe(e));
                failed = true;
            }
        }
        // As the Docker CLI ends it: a status error that prints as "exit status 1"
        if (failed) throw new CliException("exit status 1");
        return 0;
    }

    private static async Task<int> ConnectAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("alias", FlagKind.List)
            .Add("ip", FlagKind.Value)
            .Add("ip6", FlagKind.Value)
            .Add("link", FlagKind.List)
            .Add("link-local-ip", FlagKind.List)
            .Add("driver-opt", FlagKind.List)
            .Add("gw-priority", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("network connect", 2, 2);
        var endpoint = new JsonObject();
        if (flags.Values("alias") is { Count: > 0 } aliases) endpoint["Aliases"] = new JsonArray([.. aliases.Select(a => (JsonNode)a)]);
        if (flags.Value("ip") is not null || flags.Value("ip6") is not null)
            endpoint["IPAMConfig"] = new JsonObject { ["IPv4Address"] = flags.Value("ip") ?? "", ["IPv6Address"] = flags.Value("ip6") ?? "" };
        await cli.SendAsync(HttpMethod.Post, $"/networks/{Segment(flags.Positionals[0])}/connect",
            new JsonObject { ["Container"] = flags.Positionals[1], ["EndpointConfig"] = endpoint });
        return 0;
    }

    private static async Task<int> DisconnectAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Parse(args);
        flags.RequirePositionals("network disconnect", 2, 2);
        await cli.SendAsync(HttpMethod.Post, $"/networks/{Segment(flags.Positionals[0])}/disconnect",
            new JsonObject { ["Container"] = flags.Positionals[1], ["Force"] = flags.Bool("force") });
        return 0;
    }

    private static async Task<int> ListAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("quiet", FlagKind.Bool, 'q')
            .Add("no-trunc")
            .Add("filter", FlagKind.List, 'f')
            .Add("format", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("network ls", 0, 0);
        var list = await cli.GetAsync("/networks" + Query(("filters", Filters(flags.Values("filter"))))) as JsonArray ?? [];
        bool trunc = !flags.Bool("no-trunc");
        var rows = list.OfType<JsonObject>()
            .OrderBy(n => Rows.Str(n, "Name"), NaturalComparer.Instance)
            .Select(n => Rows.Network(n, trunc))
            .ToList();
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
        Table.Write(["NETWORK ID", "NAME", "DRIVER", "SCOPE"],
            rows.Select(r => (IReadOnlyList<string>)[Rows.Str(r, "ID"), Rows.Str(r, "Name"), Rows.Str(r, "Driver"), Rows.Str(r, "Scope")]));
        return 0;
    }

    private static async Task<int> PruneAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Add("filter", FlagKind.List).Parse(args);
        var result = await cli.PostAsync("/networks/prune" + Query(("filters", Filters(flags.Values("filter")))));
        var deleted = result?["NetworksDeleted"] as JsonArray ?? [];
        if (deleted.Count > 0)
        {
            Std.WriteLine("Deleted Networks:");
            foreach (var name in deleted) Std.WriteLine(Template.Text(name));
        }
        return 0;
    }
}

/// <summary><c>docker volume ...</c>.</summary>
internal static class VolumeCommands
{
    public static IEnumerable<CommandInfo> All()
    {
        yield return new("volume create", "[OPTIONS] [VOLUME]", "Create a volume", CreateAsync);
        foreach (string alias in new[] { "rm", "remove" })
            yield return new($"volume {alias}", "[OPTIONS] VOLUME [VOLUME...]", "Remove one or more volumes", RemoveAsync);
        yield return new("volume inspect", "[OPTIONS] VOLUME [VOLUME...]", "Display detailed information on one or more volumes",
            (cli, args) => Inspect.RunAsync(cli, args, "volume inspect", name => cli.GetAsync($"/volumes/{Segment(name)}")));
        foreach (string alias in new[] { "ls", "list" })
            yield return new($"volume {alias}", "[OPTIONS]", "List volumes", ListAsync);
        yield return new("volume prune", "[OPTIONS]", "Remove unused local volumes", PruneAsync);
    }

    private static async Task<int> CreateAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("driver", FlagKind.Value, 'd')
            .Add("label", FlagKind.List)
            .Add("opt", FlagKind.List, 'o')
            .Add("name", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("volume create", 0, 1);
        string? name = flags.Positionals.Count > 0 ? flags.Positionals[0] : flags.Value("name");
        var created = await cli.PostAsync("/volumes/create", new JsonObject
        {
            ["Name"] = name ?? "",
            ["Driver"] = flags.Value("driver") ?? "local",
            ["DriverOpts"] = CreateOptions.Labels(flags.Values("opt")),
            ["Labels"] = CreateOptions.Labels(flags.Values("label")),
        });
        Std.WriteLine(created?["Name"]?.GetValue<string>() ?? name ?? "");
        return 0;
    }

    private static async Task<int> RemoveAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Parse(args);
        flags.RequirePositionals("volume rm", 1);
        string query = Query(("force", flags.Bool("force") ? "1" : null));
        var errors = await Cli.EachAsync(flags.Positionals, async volume =>
        {
            await cli.SendAsync(HttpMethod.Delete, $"/volumes/{Segment(volume)}{query}");
            Std.WriteLine(volume);
        });
        Cli.ThrowIfAny(errors);
        return 0;
    }

    private static async Task<int> ListAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("quiet", FlagKind.Bool, 'q')
            .Add("filter", FlagKind.List, 'f')
            .Add("format", FlagKind.Value)
            .Add("cluster")
            .Parse(args);
        flags.RequirePositionals("volume ls", 0, 0);
        var result = await cli.GetAsync("/volumes" + Query(("filters", Filters(flags.Values("filter")))));
        var rows = (result?["Volumes"] as JsonArray ?? []).OfType<JsonObject>()
            .OrderBy(v => Rows.Str(v, "Name"), NaturalComparer.Instance)
            .Select(Rows.Volume)
            .ToList();
        foreach (var warning in result?["Warnings"] as JsonArray ?? []) Std.Error(Template.Text(warning));
        if (flags.Bool("quiet"))
        {
            foreach (var row in rows) Std.WriteLine(Rows.Str(row, "Name"));
            return 0;
        }
        if (flags.Value("format") is { } format)
        {
            foreach (var row in rows) Std.WriteLine(Template.Render(format, row, row: true));
            return 0;
        }
        Table.Write(["DRIVER", "VOLUME NAME"], rows.Select(r => (IReadOnlyList<string>)[Rows.Str(r, "Driver"), Rows.Str(r, "Name")]));
        return 0;
    }

    private static async Task<int> PruneAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Add("all", FlagKind.Bool, 'a').Add("filter", FlagKind.List).Parse(args);
        var filters = flags.Values("filter").ToList();
        if (flags.Bool("all")) filters.Add("all=true");
        var result = await cli.PostAsync("/volumes/prune" + Query(("filters", Filters(filters))));
        var deleted = result?["VolumesDeleted"] as JsonArray ?? [];
        if (deleted.Count > 0)
        {
            Std.WriteLine("Deleted Volumes:");
            foreach (var name in deleted) Std.WriteLine(Template.Text(name));
            Std.WriteLine();
        }
        Std.WriteLine($"Total reclaimed space: {Rows.HumanSize(result?["SpaceReclaimed"]?.GetValue<long>() ?? 0)}");
        return 0;
    }
}

/// <summary><c>docker image ...</c>, <c>docker pull</c>, <c>docker images</c>, <c>docker rmi</c>, <c>docker build</c>.</summary>
internal static class ImageCommands
{
    public static IEnumerable<CommandInfo> All()
    {
        yield return new("pull", "[OPTIONS] NAME[:TAG|@DIGEST]", "Download an image from a registry", PullCommandAsync);
        yield return new("image pull", "[OPTIONS] NAME[:TAG|@DIGEST]", "Download an image from a registry", PullCommandAsync);
        yield return new("rmi", "[OPTIONS] IMAGE [IMAGE...]", "Remove one or more images", RemoveAsync);
        foreach (string alias in new[] { "rm", "remove" })
            yield return new($"image {alias}", "[OPTIONS] IMAGE [IMAGE...]", "Remove one or more images", RemoveAsync);
        yield return new("image inspect", "[OPTIONS] IMAGE [IMAGE...]", "Display detailed information on one or more images",
            (cli, args) => Inspect.RunAsync(cli, args, "image inspect", name => cli.GetAsync($"/images/{name}/json")));
        yield return new("images", "[OPTIONS] [REPOSITORY[:TAG]]", "List images", ListAsync);
        foreach (string alias in new[] { "ls", "list" })
            yield return new($"image {alias}", "[OPTIONS] [REPOSITORY[:TAG]]", "List images", ListAsync);
        yield return new("image tag", "SOURCE_IMAGE[:TAG] TARGET_IMAGE[:TAG]", "Create a tag TARGET_IMAGE that refers to SOURCE_IMAGE", TagAsync);
        yield return new("tag", "SOURCE_IMAGE[:TAG] TARGET_IMAGE[:TAG]", "Create a tag TARGET_IMAGE that refers to SOURCE_IMAGE", TagAsync);
        yield return new("build", "[OPTIONS] PATH | URL | -", "Build an image from a Dockerfile", BuildAsync);
        yield return new("image build", "[OPTIONS] PATH | URL | -", "Build an image from a Dockerfile", BuildAsync);
    }

    private static async Task<int> PullCommandAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("quiet", FlagKind.Bool, 'q')
            .Add("all-tags", FlagKind.Bool, 'a')
            .Add("platform", FlagKind.Value)
            .Add("disable-content-trust")
            .Parse(args);
        flags.RequirePositionals("pull", 1, 1);
        var reference = await PullAsync(cli, flags.Positionals[0], flags.Value("platform"), flags.Bool("quiet"), Std.Out);
        Std.WriteLine(reference.Full);
        return 0;
    }

    /// <summary>
    /// Pulls an image, writing the daemon's progress messages to <paramref name="output"/> as lines (no progress bars:
    /// this CLI writes as the Docker CLI does to a file); the image's full reference (<c>docker pull</c> prints it last,
    /// the pull of <c>docker create</c> does not: its stdout is the container's ID alone).
    /// </summary>
    public static async Task<ImageName> PullAsync(Cli cli, string image, string? platform, bool quiet, Stream output)
    {
        var reference = ImageName.Parse(image);
        var headers = new Dictionary<string, string> { ["X-Registry-Auth"] = RegistryAuth.For(reference.Domain) };
        string path = "/images/create" + Query(("fromImage", reference.Name), ("tag", reference.TagOrDigest), ("platform", platform));
        await using var response = await cli.Engine.SendAsync(HttpMethod.Post, path, headers: headers, cancellationToken: cli.Cancellation);
        await response.EnsureSuccessAsync(cli.Cancellation);
        using var reader = new StreamReader(response.Body, Encoding.UTF8);
        while (await reader.ReadLineAsync(cli.Cancellation) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var message = JsonNode.Parse(line);
            if (message?["error"]?.GetValue<string>() is { } error) throw new CliException(error);
            if (quiet) continue;
            // Progress updates are for terminals
            if (message?["progressDetail"] is JsonObject { Count: > 0 }) continue;
            string status = message?["status"]?.GetValue<string>() ?? "";
            string? id = message?["id"]?.GetValue<string>();
            Std.Write(output, Encoding.UTF8.GetBytes((id is { Length: > 0 } ? $"{id}: {status}" : status) + "\n"));
        }
        return reference;
    }

    private static async Task<int> RemoveAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("force", FlagKind.Bool, 'f').Add("no-prune").Add("platform", FlagKind.List).Parse(args);
        flags.RequirePositionals("rmi", 1);
        string query = Query(("force", flags.Bool("force") ? "1" : null), ("noprune", flags.Bool("no-prune") ? "1" : null));
        var errors = await Cli.EachAsync(flags.Positionals, async image =>
        {
            var deleted = await cli.Engine.JsonAsync(HttpMethod.Delete, $"/images/{image}{query}", cancellationToken: cli.Cancellation) as JsonArray ?? [];
            foreach (var item in deleted.OfType<JsonObject>())
            {
                if (item["Untagged"]?.GetValue<string>() is { } untagged) Std.WriteLine($"Untagged: {untagged}");
                if (item["Deleted"]?.GetValue<string>() is { } removed) Std.WriteLine($"Deleted: {removed}");
            }
        });
        Cli.ThrowIfAny(errors);
        return 0;
    }

    private static async Task<int> ListAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("all", FlagKind.Bool, 'a')
            .Add("quiet", FlagKind.Bool, 'q')
            .Add("no-trunc")
            .Add("digests")
            .Add("tree")
            .Add("filter", FlagKind.List, 'f')
            .Add("format", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("images", 0, 1);
        var filters = flags.Values("filter").ToList();
        if (flags.Positionals.Count > 0) filters.Add($"reference={flags.Positionals[0]}");
        var list = await cli.GetAsync("/images/json" + Query(("all", flags.Bool("all") ? "1" : null), ("filters", Filters(filters)))) as JsonArray ?? [];
        bool trunc = !flags.Bool("no-trunc");
        var now = DateTimeOffset.UtcNow;
        var rows = list.OfType<JsonObject>().SelectMany(i => Rows.Images(i, trunc, now)).ToList();
        if (flags.Bool("quiet"))
        {
            foreach (string id in rows.Select(r => Rows.Str(r, "ID")).Distinct()) Std.WriteLine(id);
            return 0;
        }
        if (flags.Value("format") is { } format)
        {
            foreach (var row in rows) Std.WriteLine(Template.Render(format, row, row: true));
            return 0;
        }
        Table.Write(["REPOSITORY", "TAG", "IMAGE ID", "CREATED", "SIZE"],
            rows.Select(r => (IReadOnlyList<string>)[.. new[] { "Repository", "Tag", "ID", "CreatedSince", "Size" }.Select(k => Rows.Str(r, k))]));
        return 0;
    }

    private static async Task<int> TagAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Parse(args);
        flags.RequirePositionals("tag", 2, 2);
        var target = ImageName.Parse(flags.Positionals[1]);
        await cli.SendAsync(HttpMethod.Post, $"/images/{flags.Positionals[0]}/tag{Query(("repo", target.Name), ("tag", target.TagOrDigest))}");
        return 0;
    }

    private static Task<int> BuildAsync(Cli cli, IReadOnlyList<string> args)
        => throw new CliException("ERROR: building images is not supported by Rulidot yet (pull a built image instead)");
}

/// <summary><c>docker version</c>, <c>docker info</c>, <c>docker events</c>, <c>docker inspect</c>.</summary>
internal static class SystemCommands
{
    public static IEnumerable<CommandInfo> All()
    {
        yield return new("version", "[OPTIONS]", "Show the Docker version information", VersionAsync);
        yield return new("info", "[OPTIONS]", "Display system-wide information", InfoAsync);
        yield return new("system info", "[OPTIONS]", "Display system-wide information", InfoAsync);
        yield return new("events", "[OPTIONS]", "Get real time events from the server", EventsAsync);
        yield return new("system events", "[OPTIONS]", "Get real time events from the server", EventsAsync);
        yield return new("inspect", "[OPTIONS] NAME|ID [NAME|ID...]", "Return low-level information on Docker objects", InspectAnyAsync);
    }

    private static async Task<int> VersionAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("format", FlagKind.Value, 'f').Parse(args);
        flags.RequirePositionals("version", 0, 0);
        var client = new JsonObject
        {
            ["Platform"] = new JsonObject { ["Name"] = "Rulidot Docker CLI" },
            ["Version"] = Program.Version,
            ["ApiVersion"] = EngineClient.ApiVersion,
            ["DefaultAPIVersion"] = EngineClient.ApiVersion,
            ["GitCommit"] = "rulidot",
            ["GoVersion"] = "",
            ["Os"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" : "linux",
            ["Arch"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.X64 => "amd64",
                System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
                var other => other.ToString().ToLowerInvariant(),
            },
            ["BuildTime"] = "",
            ["Context"] = "default",
        };
        JsonNode? server = null;
        Exception? serverError = null;
        try
        {
            server = await cli.GetAsync("/version");
        }
        catch (Exception e) when (e is EngineApiException or EngineConnectException)
        {
            serverError = e;
        }
        var version = new JsonObject { ["Client"] = client, ["Server"] = server };
        if (flags.Value("format") is { } format) Std.WriteLine(Template.Render(format, version));
        else
        {
            Std.WriteLine($"Client: {client["Platform"]!["Name"]}");
            Std.WriteLine($" Version:           {Program.Version}");
            Std.WriteLine($" API version:       {EngineClient.ApiVersion}");
            Std.WriteLine($" OS/Arch:           {client["Os"]}/{client["Arch"]}");
            Std.WriteLine($" Context:           default");
            if (server is not null)
            {
                Std.WriteLine();
                Std.WriteLine($"Server: {server["Platform"]?["Name"]}");
                Std.WriteLine(" Engine:");
                Std.WriteLine($"  Version:          {server["Version"]}");
                Std.WriteLine($"  API version:      {server["ApiVersion"]} (minimum version {server["MinAPIVersion"]})");
                Std.WriteLine($"  OS/Arch:          {server["Os"]}/{server["Arch"]}");
                Std.WriteLine($"  Kernel Version:   {server["KernelVersion"]}");
            }
        }
        if (serverError is not null) throw serverError;
        return 0;
    }

    private static async Task<int> InfoAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet().Add("format", FlagKind.Value, 'f').Parse(args);
        flags.RequirePositionals("info", 0, 0);
        var info = await cli.GetAsync("/info");
        if (flags.Value("format") is { } format)
        {
            Std.WriteLine(Template.Render(format, info));
            return 0;
        }
        Std.WriteLine("Server:");
        foreach (var (label, key) in new[]
        {
            ("Containers", "Containers"), (" Running", "ContainersRunning"), (" Paused", "ContainersPaused"), (" Stopped", "ContainersStopped"),
            ("Images", "Images"), ("Server Version", "ServerVersion"), ("Storage Driver", "Driver"), ("Kernel Version", "KernelVersion"),
            ("Operating System", "OperatingSystem"), ("OSType", "OSType"), ("Architecture", "Architecture"), ("CPUs", "NCPU"),
            ("Total Memory", "MemTotal"), ("Name", "Name"), ("ID", "ID"), ("Docker Root Dir", "DockerRootDir"),
        })
            Std.WriteLine($" {label}: {(info?[key] is { } value ? Template.Text(value) : "")}");
        return 0;
    }

    private static async Task<int> EventsAsync(Cli cli, IReadOnlyList<string> args)
    {
        var flags = new FlagSet()
            .Add("filter", FlagKind.List, 'f')
            .Add("format", FlagKind.Value)
            .Add("since", FlagKind.Value)
            .Add("until", FlagKind.Value)
            .Parse(args);
        flags.RequirePositionals("events", 0, 0);
        string query = Query(
            ("since", ContainerCommands.Since(flags.Value("since"))),
            ("until", ContainerCommands.Since(flags.Value("until"))),
            ("filters", Filters(flags.Values("filter"))));
        await using var response = await cli.Engine.SendAsync(HttpMethod.Get, "/events" + query, cancellationToken: cli.Cancellation);
        await response.EnsureSuccessAsync(cli.Cancellation);
        string? format = flags.Value("format");
        using var reader = new StreamReader(response.Body, Encoding.UTF8);
        while (await reader.ReadLineAsync(cli.Cancellation) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (JsonNode.Parse(line) is not JsonObject message) continue;
            var normalized = Normalize(message);
            if (format is not null) Std.WriteLine(Template.Render(format, normalized));
            else
            {
                long nanos = normalized["timeNano"]?.GetValue<long>() ?? 0;
                var time = DateTimeOffset.UnixEpoch.AddTicks(nanos / 100);
                var attributes = normalized["Actor"]?["Attributes"] as JsonObject ?? [];
                string text = $"{time.ToLocalTime():yyyy-MM-ddTHH:mm:ss.fffffffK} {normalized["Type"]} {normalized["Action"]} {normalized["Actor"]?["ID"]}";
                if (attributes.Count > 0) text += $" ({string.Join(", ", attributes.Select(p => $"{p.Key}={Template.Text(p.Value)}"))})";
                Std.WriteLine(text);
            }
        }
        return 0;
    }

    /// <summary>An event as the Docker CLI writes it: without the deprecated status, id and from, attributes sorted.</summary>
    internal static JsonObject Normalize(JsonObject message)
    {
        var actor = message["Actor"] as JsonObject;
        var attributes = actor?["Attributes"] as JsonObject;
        var result = new JsonObject
        {
            ["Type"] = message["Type"]?.DeepClone(),
            ["Action"] = message["Action"]?.DeepClone(),
            ["Actor"] = new JsonObject
            {
                ["ID"] = actor?["ID"]?.DeepClone(),
                ["Attributes"] = attributes is null ? null : new JsonObject(attributes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
            },
            ["scope"] = message["scope"]?.DeepClone(),
            ["time"] = message["time"]?.DeepClone(),
            ["timeNano"] = message["timeNano"]?.DeepClone(),
        };
        return result;
    }

    /// <summary><c>docker inspect</c>: a container, an image, a network or a volume, whichever has the name.</summary>
    private static Task<int> InspectAnyAsync(Cli cli, IReadOnlyList<string> args)
    {
        string? type = new FlagSet().Add("format", FlagKind.Value, 'f').Add("type", FlagKind.Value).Add("size", FlagKind.Bool, 's').Parse(args).Value("type");
        return Inspect.RunAsync(cli, args, "inspect", async name =>
        {
            foreach (string path in Paths(name))
            {
                try
                {
                    return await cli.GetAsync(path);
                }
                catch (EngineApiException e) when (e.Status == 404)
                {
                }
            }
            throw new CliException($"Error: No such object: {name}");
        }, sizeFlag: true);

        IEnumerable<string> Paths(string name)
        {
            if (type is null or "container") yield return $"/containers/{Segment(name)}/json";
            if (type is null or "image") yield return $"/images/{name}/json";
            if (type is null or "network") yield return $"/networks/{Segment(name)}";
            if (type is null or "volume") yield return $"/volumes/{Segment(name)}";
        }
    }
}

/// <summary>An image reference as the Docker CLI normalizes it (<c>alpine</c> is <c>docker.io/library/alpine:latest</c>).</summary>
internal sealed record ImageName(string Domain, string Name, string TagOrDigest, bool IsDigest)
{
    public string Full => IsDigest ? $"{Name}@{TagOrDigest}" : $"{Name}:{TagOrDigest}";

    public static ImageName Parse(string reference)
    {
        string name = reference, tag = "latest";
        bool digest = false;
        int at = reference.IndexOf('@');
        if (at >= 0)
        {
            name = reference[..at];
            tag = reference[(at + 1)..];
            digest = true;
        }
        int slash = name.LastIndexOf('/'), colon = name.LastIndexOf(':');
        if (colon > slash)
        {
            if (!digest) tag = name[(colon + 1)..];
            name = name[..colon];
        }
        int first = name.IndexOf('/');
        string domain = first < 0 ? "" : name[..first];
        if (first < 0 || !(domain.Contains('.') || domain.Contains(':') || domain == "localhost"))
        {
            domain = "docker.io";
            name = "docker.io/" + (first < 0 ? "library/" + name : name);
        }
        if (name.Any(char.IsAsciiLetterUpper)) throw new CliException($"invalid reference format: repository name ({name}) must be lowercase");
        return new(domain, name, tag, digest);
    }
}

/// <summary>The <c>X-Registry-Auth</c> header: the credentials of <c>docker login</c> (config.json's <c>auths</c>), or none.</summary>
internal static class RegistryAuth
{
    public static string For(string domain)
    {
        var auth = new JsonObject();
        try
        {
            string directory = Environment.GetEnvironmentVariable("DOCKER_CONFIG") is { Length: > 0 } d ? d
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker");
            string file = Path.Combine(directory, "config.json");
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file))?["auths"] is JsonObject auths)
            {
                string[] keys = domain == "docker.io" ? ["https://index.docker.io/v1/", "index.docker.io", "docker.io"] : [domain, $"https://{domain}"];
                foreach (string key in keys)
                {
                    if (auths[key]?["auth"]?.GetValue<string>() is not { Length: > 0 } encoded) continue;
                    string pair = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                    int colon = pair.IndexOf(':');
                    if (colon < 0) continue;
                    auth["username"] = pair[..colon];
                    auth["password"] = pair[(colon + 1)..];
                    auth["serveraddress"] = key;
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or UnauthorizedAccessException)
        {
        }
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(auth.ToJsonString())).Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>Natural order (<c>net2</c> before <c>net10</c>), as the Docker CLI sorts names.</summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static NaturalComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        x ??= "";
        y ??= "";
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                int c = a.CompareTo(b, StringComparison.Ordinal);
                if (c != 0) return c;
                continue;
            }
            if (x[i] != y[j]) return x[i].CompareTo(y[j]);
            i++;
            j++;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
