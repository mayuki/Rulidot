using System.Globalization;
using System.Text.Json.Nodes;

namespace Rulidot.Containers.DockerCli;

/// <summary>The flags of <c>docker create</c> and <c>docker run</c>, and the create request they make.</summary>
internal static class CreateOptions
{
    public static FlagSet Flags(bool run)
    {
        var flags = new FlagSet()
            .Add("name", FlagKind.Value)
            .Add("network", FlagKind.List, default, "net")
            .Add("network-alias", FlagKind.List, default, "net-alias")
            .Add("mount", FlagKind.List)
            .Add("volume", FlagKind.List, 'v')
            .Add("tmpfs", FlagKind.List)
            .Add("publish", FlagKind.List, 'p')
            .Add("publish-all", FlagKind.Bool, 'P')
            .Add("expose", FlagKind.List)
            .Add("env", FlagKind.List, 'e')
            .Add("env-file", FlagKind.List)
            .Add("label", FlagKind.List, 'l')
            .Add("restart", FlagKind.Value)
            .Add("pull", FlagKind.Value)
            .Add("platform", FlagKind.Value)
            .Add("entrypoint", FlagKind.Value)
            .Add("workdir", FlagKind.Value, 'w')
            .Add("user", FlagKind.Value, 'u')
            .Add("hostname", FlagKind.Value, 'h')
            .Add("add-host", FlagKind.List)
            .Add("memory", FlagKind.Value, 'm')
            .Add("cpus", FlagKind.Value)
            .Add("stop-signal", FlagKind.Value)
            .Add("stop-timeout", FlagKind.Value)
            .Add("health-cmd", FlagKind.Value)
            .Add("health-interval", FlagKind.Value)
            .Add("health-timeout", FlagKind.Value)
            .Add("health-retries", FlagKind.Value)
            .Add("health-start-period", FlagKind.Value)
            .Add("health-start-interval", FlagKind.Value)
            .Add("no-healthcheck")
            .Add("interactive", FlagKind.Bool, 'i')
            .Add("tty", FlagKind.Bool, 't')
            .Add("rm")
            .Add("privileged")
            .Add("init")
            .Add("read-only")
            .Add("cap-add", FlagKind.List)
            .Add("cap-drop", FlagKind.List)
            .Add("security-opt", FlagKind.List);
        if (run) flags.Add("detach", FlagKind.Bool, 'd').Add("detach-keys", FlagKind.Value);
        return flags;
    }

    /// <summary>The body of <c>POST /containers/create</c> for the parsed flags, the image and the command.</summary>
    public static JsonObject Body(ParsedArgs flags, string image, IReadOnlyList<string> command, bool detach)
    {
        bool interactive = flags.Bool("interactive");
        var body = new JsonObject
        {
            ["Hostname"] = flags.Value("hostname") ?? "",
            ["User"] = flags.Value("user") ?? "",
            ["AttachStdin"] = interactive && !detach,
            ["AttachStdout"] = !detach,
            ["AttachStderr"] = !detach,
            ["Tty"] = flags.Bool("tty"),
            ["OpenStdin"] = interactive,
            ["StdinOnce"] = interactive && !detach,
            ["Env"] = new JsonArray([.. Env(flags).Select(e => (JsonNode)e)]),
            ["Cmd"] = command.Count > 0 ? new JsonArray([.. command.Select(c => (JsonNode)c)]) : null,
            ["Image"] = image,
            ["WorkingDir"] = flags.Value("workdir") ?? "",
            ["Labels"] = Labels(flags.Values("label")),
        };
        if (flags.Value("entrypoint") is { } entrypoint) body["Entrypoint"] = new JsonArray(entrypoint);
        if (flags.Value("stop-signal") is { } signal) body["StopSignal"] = signal;
        if (flags.Value("stop-timeout") is { } stopTimeout) body["StopTimeout"] = int.Parse(stopTimeout, CultureInfo.InvariantCulture);
        if (Healthcheck(flags) is { } healthcheck) body["Healthcheck"] = healthcheck;

        var exposed = new JsonObject();
        var bindings = new JsonObject();
        foreach (string spec in flags.Values("publish"))
        {
            var (key, binding) = ParsePublish(spec);
            exposed[key] = new JsonObject();
            if (bindings[key] is not JsonArray list) bindings[key] = list = [];
            list.Add((JsonNode)binding);
        }
        foreach (string spec in flags.Values("expose"))
        {
            string key = spec.Contains('/') ? spec : spec + "/tcp";
            exposed[key] = new JsonObject();
        }
        if (exposed.Count > 0) body["ExposedPorts"] = exposed;

        var host = new JsonObject
        {
            ["PortBindings"] = bindings,
            ["AutoRemove"] = flags.Bool("rm"),
            ["Privileged"] = flags.Bool("privileged"),
            ["PublishAllPorts"] = flags.Bool("publish-all"),
            ["ReadonlyRootfs"] = flags.Bool("read-only"),
        };
        if (flags.Values("volume") is { Count: > 0 } binds) host["Binds"] = new JsonArray([.. binds.Select(b => (JsonNode)b)]);
        if (flags.Values("mount") is { Count: > 0 } mounts) host["Mounts"] = new JsonArray([.. mounts.Select(m => (JsonNode)ParseMount(m))]);
        if (flags.Values("tmpfs") is { Count: > 0 } tmpfs)
        {
            var map = new JsonObject();
            foreach (string t in tmpfs)
            {
                int colon = t.IndexOf(':');
                map[colon < 0 ? t : t[..colon]] = colon < 0 ? "" : t[(colon + 1)..];
            }
            host["Tmpfs"] = map;
        }
        if (flags.Values("add-host") is { Count: > 0 } extraHosts)
            host["ExtraHosts"] = new JsonArray([.. extraHosts.Select(h => (JsonNode)(h.IndexOf('=') is var eq and > 0 && !h.Contains(':') ? h[..eq] + ":" + h[(eq + 1)..] : h))]);
        if (flags.Value("restart") is { } restart) host["RestartPolicy"] = ParseRestart(restart);
        if (flags.Value("memory") is { } memory) host["Memory"] = ParseBytes(memory);
        if (flags.Value("cpus") is { } cpus) host["NanoCpus"] = (long)(double.Parse(cpus, CultureInfo.InvariantCulture) * 1e9);
        if (flags.Bool("init")) host["Init"] = true;
        if (flags.Values("cap-add") is { Count: > 0 } capAdd) host["CapAdd"] = new JsonArray([.. capAdd.Select(c => (JsonNode)c)]);
        if (flags.Values("cap-drop") is { Count: > 0 } capDrop) host["CapDrop"] = new JsonArray([.. capDrop.Select(c => (JsonNode)c)]);
        if (flags.Values("security-opt") is { Count: > 0 } securityOpt) host["SecurityOpt"] = new JsonArray([.. securityOpt.Select(c => (JsonNode)c)]);

        var networks = flags.Values("network").Select(ParseNetwork).ToList();
        if (networks.Count > 0)
        {
            // --network-alias applies to the first network, as in Docker
            foreach (string alias in flags.Values("network-alias")) networks[0].Aliases.Add(alias);
            host["NetworkMode"] = networks[0].Name;
            var endpoints = new JsonObject();
            foreach (var (name, aliases) in networks)
            {
                var endpoint = new JsonObject();
                if (aliases.Count > 0) endpoint["Aliases"] = new JsonArray([.. aliases.Select(a => (JsonNode)a)]);
                endpoints[name] = endpoint;
            }
            body["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = endpoints };
        }
        else if (flags.Values("network-alias").Count > 0)
            throw new UsageException("network-scoped aliases are only supported for user-defined networks");
        body["HostConfig"] = host;
        return body;
    }

    /// <summary><c>-e</c> and <c>--env-file</c>: <c>K=V</c> as given, a bare <c>K</c> from this process's environment.</summary>
    public static List<string> Env(ParsedArgs flags)
    {
        var env = new List<string>();
        foreach (string file in flags.Values("env-file"))
        {
            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.TrimStart();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                AddEnv(env, line);
            }
        }
        foreach (string e in flags.Values("env")) AddEnv(env, e);
        return env;

        static void AddEnv(List<string> env, string value)
        {
            if (value.Contains('=')) env.Add(value);
            else if (Environment.GetEnvironmentVariable(value) is { } fromHost) env.Add($"{value}={fromHost}");
        }
    }

    public static JsonObject Labels(IReadOnlyList<string> labels)
    {
        var map = new JsonObject();
        foreach (string label in labels)
        {
            int eq = label.IndexOf('=');
            map[eq < 0 ? label : label[..eq]] = eq < 0 ? "" : label[(eq + 1)..];
        }
        return map;
    }

    private static JsonObject? Healthcheck(ParsedArgs flags)
    {
        if (flags.Bool("no-healthcheck")) return new JsonObject { ["Test"] = new JsonArray("NONE") };
        var check = new JsonObject();
        if (flags.Value("health-cmd") is { } cmd) check["Test"] = new JsonArray("CMD-SHELL", cmd);
        if (flags.Value("health-interval") is { } interval) check["Interval"] = GoTime.ParseDuration(interval);
        if (flags.Value("health-timeout") is { } timeout) check["Timeout"] = GoTime.ParseDuration(timeout);
        if (flags.Value("health-start-period") is { } startPeriod) check["StartPeriod"] = GoTime.ParseDuration(startPeriod);
        if (flags.Value("health-start-interval") is { } startInterval) check["StartInterval"] = GoTime.ParseDuration(startInterval);
        if (flags.Value("health-retries") is { } retries) check["Retries"] = int.Parse(retries, CultureInfo.InvariantCulture);
        return check.Count == 0 ? null : check;
    }

    /// <summary><c>-p</c>: <c>[IP:][HOSTPORT:]CONTAINERPORT[/PROTO]</c>, with an empty or 0 host port for a free one.</summary>
    public static (string Key, JsonObject Binding) ParsePublish(string spec)
    {
        string proto = "tcp";
        int slash = spec.LastIndexOf('/');
        if (slash >= 0)
        {
            proto = spec[(slash + 1)..].ToLowerInvariant();
            spec = spec[..slash];
        }
        string ip = "";
        if (spec.StartsWith('['))
        {
            int close = spec.IndexOf(']');
            if (close < 0) throw new UsageException($"invalid IP address in {spec}");
            ip = spec[1..close];
            spec = spec[(close + 1)..].TrimStart(':');
        }
        string[] parts = spec.Split(':');
        string hostPort, containerPort;
        switch (parts.Length)
        {
            case 1:
                (hostPort, containerPort) = ("", parts[0]);
                break;
            case 2:
                (hostPort, containerPort) = (parts[0], parts[1]);
                break;
            case 3:
                (ip, hostPort, containerPort) = (parts[0], parts[1], parts[2]);
                break;
            default:
                throw new UsageException($"invalid port format for --publish: {spec}");
        }
        if (containerPort.Length == 0 || !containerPort.All(c => char.IsAsciiDigit(c) || c == '-'))
            throw new UsageException($"invalid containerPort: {containerPort}");
        if (proto is not ("tcp" or "udp" or "sctp")) throw new UsageException($"invalid proto: {proto}");
        return ($"{containerPort}/{proto}", new JsonObject { ["HostIp"] = ip, ["HostPort"] = hostPort });
    }

    /// <summary><c>--mount type=volume,src=NAME,target=/PATH[,readonly]</c> (also <c>source</c>, <c>dst</c>, <c>destination</c>, <c>ro</c>).</summary>
    public static JsonObject ParseMount(string spec)
    {
        var mount = new JsonObject { ["Type"] = "volume" };
        foreach (string field in spec.Split(','))
        {
            int eq = field.IndexOf('=');
            string key = (eq < 0 ? field : field[..eq]).Trim().ToLowerInvariant();
            string? value = eq < 0 ? null : field[(eq + 1)..];
            switch (key)
            {
                case "type":
                    mount["Type"] = value;
                    break;
                case "source" or "src":
                    mount["Source"] = value;
                    break;
                case "target" or "dst" or "destination":
                    mount["Target"] = value;
                    break;
                case "readonly" or "ro":
                    mount["ReadOnly"] = value is null || value is "1" or "true";
                    break;
                case "volume-nocopy":
                    mount["VolumeOptions"] = new JsonObject { ["NoCopy"] = value is null || value is "1" or "true" };
                    break;
                case "bind-propagation":
                    mount["BindOptions"] = new JsonObject { ["Propagation"] = value };
                    break;
                case "tmpfs-size":
                    mount["TmpfsOptions"] = new JsonObject { ["SizeBytes"] = ParseBytes(value ?? "0") };
                    break;
                case "consistency":
                    break;
                default:
                    throw new UsageException($"invalid argument \"{spec}\" for \"--mount\" flag: unexpected key '{key}' in '{field}'");
            }
        }
        if (mount["Target"] is null) throw new UsageException($"invalid argument \"{spec}\" for \"--mount\" flag: target is required");
        return mount;
    }

    /// <summary><c>--network NAME</c> or <c>--network name=NAME,alias=A,alias=B</c>.</summary>
    public static (string Name, List<string> Aliases) ParseNetwork(string spec)
    {
        if (!spec.Contains('=')) return (spec, []);
        string? name = null;
        var aliases = new List<string>();
        foreach (string field in spec.Split(','))
        {
            int eq = field.IndexOf('=');
            if (eq < 0) throw new UsageException($"invalid argument \"{spec}\" for \"--network\" flag: invalid field '{field}'");
            string key = field[..eq].Trim().ToLowerInvariant(), value = field[(eq + 1)..];
            switch (key)
            {
                case "name":
                    name = value;
                    break;
                case "alias":
                    aliases.Add(value);
                    break;
                case "ip" or "ip6" or "mac-address" or "link-local-ip" or "driver-opt" or "gw-priority":
                    break;
                default:
                    throw new UsageException($"invalid argument \"{spec}\" for \"--network\" flag: invalid field key {key}");
            }
        }
        return (name ?? throw new UsageException($"invalid argument \"{spec}\" for \"--network\" flag: network name is required"), aliases);
    }

    /// <summary><c>--restart no|always|unless-stopped|on-failure[:N]</c>.</summary>
    public static JsonObject ParseRestart(string spec)
    {
        int colon = spec.IndexOf(':');
        string name = colon < 0 ? spec : spec[..colon];
        int retries = colon < 0 ? 0 : int.Parse(spec[(colon + 1)..], CultureInfo.InvariantCulture);
        if (name is not ("no" or "always" or "unless-stopped" or "on-failure")) throw new UsageException($"invalid restart policy '{name}'");
        return new JsonObject { ["Name"] = name, ["MaximumRetryCount"] = retries };
    }

    /// <summary>A size as Docker reads it: <c>512m</c>, <c>1g</c>, <c>1048576</c> (powers of 1024).</summary>
    public static long ParseBytes(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text.EndsWith('b')) text = text[..^1];
        long scale = 1;
        if (text.Length > 0 && char.IsAsciiLetter(text[^1]))
        {
            scale = text[^1] switch
            {
                'k' => 1L << 10,
                'm' => 1L << 20,
                'g' => 1L << 30,
                't' => 1L << 40,
                _ => throw new UsageException($"invalid size: '{text}'"),
            };
            text = text[..^1];
        }
        return (long)(double.Parse(text, CultureInfo.InvariantCulture) * scale);
    }
}
