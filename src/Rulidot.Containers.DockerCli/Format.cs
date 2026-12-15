using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rulidot.Containers.DockerCli;

/// <summary>
/// <c>--format</c>: <c>json</c> and <c>{{json .}}</c>, and the part of Go's templates that scripts use most: text with
/// <c>{{.Field.Sub}}</c>, <c>{{json .Field}}</c> and <c>{{index .Map "key"}}</c>. <c>table</c> writes a header-less table.
/// </summary>
internal static class Template
{
    public static bool IsJson(string format) => format.Trim() is "json" or "{{json .}}" or "{{ json . }}";

    /// <summary>The format applied to an item; <paramref name="row"/> for the rows of list commands (see <see cref="GoJson"/>).</summary>
    public static string Render(string format, JsonNode? item, bool row = false)
    {
        if (IsJson(format)) return GoJson.Serialize(item, escapeHtml: row);
        if (format.StartsWith("table", StringComparison.Ordinal)) format = format["table".Length..].TrimStart();
        format = format.Replace("\\t", "\t").Replace("\\n", "\n");
        var builder = new StringBuilder();
        int i = 0;
        while (i < format.Length)
        {
            int open = format.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                builder.Append(format, i, format.Length - i);
                break;
            }
            builder.Append(format, i, open - i);
            int close = format.IndexOf("}}", open, StringComparison.Ordinal);
            if (close < 0) throw new CliException($"template parsing error: template: :1: unclosed action");
            builder.Append(Action(format[(open + 2)..close].Trim().Trim('-').Trim(), item, row));
            i = close + 2;
        }
        return builder.ToString();
    }

    private static string Action(string action, JsonNode? item, bool row)
    {
        string[] words = Words(action);
        return words switch
        {
            ["json", var path] => GoJson.Serialize(Resolve(item, path), escapeHtml: row),
            ["index", var path, var key] => Text(Resolve(item, path) is JsonObject map ? map[key.Trim('"')] : null),
            ["upper", var path] => Text(Resolve(item, path)).ToUpperInvariant(),
            ["lower", var path] => Text(Resolve(item, path)).ToLowerInvariant(),
            ["println", var path] => Text(Resolve(item, path)) + "\n",
            [var path] when path.StartsWith('.') => Text(Resolve(item, path)),
            _ => throw new CliException($"template: :1: function \"{words.FirstOrDefault()}\" not supported by this CLI"),
        };
    }

    private static string[] Words(string action)
    {
        var words = new List<string>();
        int i = 0;
        while (i < action.Length)
        {
            if (char.IsWhiteSpace(action[i]))
            {
                i++;
                continue;
            }
            int start = i;
            if (action[i] == '"')
            {
                i++;
                while (i < action.Length && action[i] != '"') i += action[i] == '\\' ? 2 : 1;
                i++;
            }
            else
                while (i < action.Length && !char.IsWhiteSpace(action[i])) i++;
            words.Add(action[start..Math.Min(i, action.Length)]);
        }
        return [.. words];
    }

    private static JsonNode? Resolve(JsonNode? item, string path)
    {
        if (path == ".") return item;
        var node = item;
        foreach (string part in path.TrimStart('.').Split('.'))
        {
            if (node is not JsonObject obj) return null;
            node = obj[part];
        }
        return node;
    }

    /// <summary>A value as Go's templates print it.</summary>
    public static string Text(JsonNode? node) => node switch
    {
        null => "<no value>",
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.ToJsonString(),
        },
        JsonArray array => "[" + string.Join(' ', array.Select(Text)) + "]",
        JsonObject obj => "map[" + string.Join(' ', obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{Text(p.Value)}")) + "]",
        _ => node.ToJsonString(),
    };
}

/// <summary>A table as the Docker CLI writes one (text/tabwriter: cells at least 10 wide, 3 spaces of padding).</summary>
internal static class Table
{
    public static void Write(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var all = new List<IReadOnlyList<string>> { headers };
        all.AddRange(rows);
        int[] widths = new int[headers.Count];
        foreach (var row in all)
            for (int c = 0; c < row.Count - 1; c++)
                widths[c] = Math.Max(widths[c], Math.Max(10, row[c].Length + 3));
        foreach (var row in all)
        {
            var line = new StringBuilder();
            for (int c = 0; c < row.Count; c++)
                line.Append(c < row.Count - 1 ? row[c].PadRight(widths[c]) : row[c]);
            Std.WriteLine(line.ToString().TrimEnd());
        }
    }
}

/// <summary>The rows the Docker CLI's list commands make of the API's objects (its formatter contexts).</summary>
internal static class Rows
{
    public static string TruncateId(string id)
    {
        if (id.StartsWith("sha256:", StringComparison.Ordinal)) id = id["sha256:".Length..];
        return id.Length > 12 ? id[..12] : id;
    }

    public static string Ellipsis(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    public static string JoinLabels(JsonNode? labels)
        => labels is JsonObject map
            ? string.Join(',', map.Select(p => $"{p.Key}={Template.Text(p.Value)}").Order(StringComparer.Ordinal))
            : "";

    /// <summary>A row of <c>docker ps</c> (keys in Go's order: sorted).</summary>
    public static JsonObject Container(JsonObject c, bool trunc, DateTimeOffset now)
    {
        string id = Str(c, "Id");
        string command = Str(c, "Command");
        if (trunc) command = Ellipsis(command, 20);
        var created = DateTimeOffset.FromUnixTimeSeconds(c["Created"]?.GetValue<long>() ?? 0);
        string status = Str(c, "Status");
        var mounts = (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var names = (c["Names"] as JsonArray ?? []).Select(n => Template.Text(n).TrimStart('/')).Where(n => !n.Contains('/')).ToList();
        var networks = c["NetworkSettings"]?["Networks"] is JsonObject nets ? nets.Select(p => p.Key).Order(StringComparer.Ordinal).ToList() : [];
        string image = Str(c, "Image");
        if (trunc && image.StartsWith("sha256:", StringComparison.Ordinal)) image = TruncateId(image);
        return new JsonObject
        {
            ["Command"] = Quote(command),
            ["CreatedAt"] = GoTime.String(created),
            ["HealthStatus"] = c["Health"]?["Status"]?.GetValue<string>() ?? HealthFromStatus(status),
            ["ID"] = trunc ? TruncateId(id) : id,
            ["Image"] = image,
            ["Labels"] = JoinLabels(c["Labels"]),
            ["LocalVolumes"] = mounts.Count(m => Str(m, "Driver") == "local").ToString(CultureInfo.InvariantCulture),
            ["Mounts"] = string.Join(',', mounts.Select(m => Str(m, "Name") is { Length: > 0 } name ? name : Str(m, "Source")).Select(n => trunc ? Ellipsis(n, 15) : n)),
            ["Names"] = string.Join(',', names),
            ["Networks"] = string.Join(',', networks),
            ["Platform"] = null,
            ["Ports"] = DisplayablePorts(c["Ports"] as JsonArray ?? []),
            ["RunningFor"] = GoTime.HumanDuration(now - created) + " ago",
            ["Size"] = "0B",
            ["State"] = Str(c, "State"),
            ["Status"] = status,
        };
    }

    /// <summary>A row of <c>docker network ls</c>.</summary>
    public static JsonObject Network(JsonObject n, bool trunc) => new()
    {
        ["CreatedAt"] = GoTime.FromRfc3339(Str(n, "Created")),
        ["Driver"] = Str(n, "Driver"),
        ["ID"] = trunc ? TruncateId(Str(n, "Id")) : Str(n, "Id"),
        ["IPv4"] = (n["EnableIPv4"]?.GetValue<bool>() ?? true) ? "true" : "false",
        ["IPv6"] = (n["EnableIPv6"]?.GetValue<bool>() ?? false) ? "true" : "false",
        ["Internal"] = (n["Internal"]?.GetValue<bool>() ?? false) ? "true" : "false",
        ["Labels"] = JoinLabels(n["Labels"]),
        ["Name"] = Str(n, "Name"),
        ["Scope"] = Str(n, "Scope"),
    };

    /// <summary>A row of <c>docker volume ls</c>.</summary>
    public static JsonObject Volume(JsonObject v) => new()
    {
        ["Availability"] = "N/A",
        ["Driver"] = Str(v, "Driver"),
        ["Group"] = "N/A",
        ["Labels"] = JoinLabels(v["Labels"]),
        ["Links"] = "N/A",
        ["Mountpoint"] = Str(v, "Mountpoint"),
        ["Name"] = Str(v, "Name"),
        ["Scope"] = Str(v, "Scope"),
        ["Size"] = "N/A",
        ["Status"] = "N/A",
    };

    /// <summary>The rows of <c>docker images</c>: one an image's tag (or one <c>&lt;none&gt;</c> row).</summary>
    public static IEnumerable<JsonObject> Images(JsonObject image, bool trunc, DateTimeOffset now)
    {
        var created = DateTimeOffset.FromUnixTimeSeconds(image["Created"]?.GetValue<long>() ?? 0);
        string id = Str(image, "Id");
        string size = HumanSize(image["Size"]?.GetValue<long>() ?? 0);
        var tags = (image["RepoTags"] as JsonArray ?? []).Select(Template.Text).ToList();
        if (tags.Count == 0) tags.Add("<none>:<none>");
        foreach (string tag in tags)
        {
            int colon = tag.LastIndexOf(':');
            yield return new JsonObject
            {
                ["Containers"] = "N/A",
                ["CreatedAt"] = GoTime.String(created),
                ["CreatedSince"] = GoTime.HumanDuration(now - created) + " ago",
                ["Digest"] = "<none>",
                ["ID"] = trunc ? TruncateId(id) : id,
                ["Repository"] = colon < 0 ? tag : tag[..colon],
                ["SharedSize"] = "N/A",
                ["Size"] = size,
                ["Tag"] = colon < 0 ? "<none>" : tag[(colon + 1)..],
                ["UniqueSize"] = "N/A",
                ["VirtualSize"] = size,
            };
        }
    }

    /// <summary>go-units' <c>HumanSizeWithPrecision(size, 3)</c>: powers of 1000.</summary>
    public static string HumanSize(double size)
    {
        string[] units = ["B", "kB", "MB", "GB", "TB", "PB"];
        int unit = 0;
        while (size >= 1000 && unit < units.Length - 1)
        {
            size /= 1000;
            unit++;
        }
        return size.ToString("G3", CultureInfo.InvariantCulture) + units[unit];
    }

    /// <summary>The Docker CLI's <c>DisplayablePorts</c>: consecutive ports grouped into ranges, published ones last.</summary>
    public static string DisplayablePorts(JsonArray ports)
    {
        var list = ports.OfType<JsonObject>()
            .Select(p => (Ip: Str(p, "IP"), Private: p["PrivatePort"]?.GetValue<int>() ?? 0, Public: p["PublicPort"]?.GetValue<int>() ?? 0, Type: Str(p, "Type")))
            .OrderBy(p => p.Private).ThenBy(p => p.Ip, StringComparer.Ordinal).ThenBy(p => p.Public).ThenBy(p => p.Type, StringComparer.Ordinal)
            .ToList();
        var groups = new Dictionary<string, (int First, int Last)>();
        var keys = new List<string>();
        var result = new List<string>();
        var mappings = new List<string>();
        foreach (var port in list)
        {
            string key = port.Type;
            if (port.Ip.Length > 0)
            {
                if (port.Public != port.Private)
                {
                    string host = port.Ip.Contains(':') ? $"[{port.Ip}]" : port.Ip;
                    mappings.Add($"{host}:{port.Public}->{port.Private}/{port.Type}");
                    continue;
                }
                key = port.Ip + "/" + port.Type;
            }
            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = (port.Private, port.Private);
                keys.Add(key);
                continue;
            }
            if (port.Private == group.Last + 1)
            {
                groups[key] = (group.First, port.Private);
                continue;
            }
            result.Add(Group(key, group.First, group.Last));
            groups[key] = (port.Private, port.Private);
        }
        foreach (string key in keys) result.Add(Group(key, groups[key].First, groups[key].Last));
        result.AddRange(mappings);
        return string.Join(", ", result);

        static string Group(string key, int first, int last)
        {
            string[] parts = key.Split('/');
            string ip = parts.Length > 1 ? parts[0] : "", type = parts[^1];
            string group = first == last ? $"{first}" : $"{first}-{last}";
            if (ip.Length > 0) group = $"{ip}:{group}->{group}";
            return group + "/" + type;
        }
    }

    /// <summary>The health in a status text (<c>Up 2 seconds (healthy)</c>), for daemons whose list has no Health.</summary>
    private static string HealthFromStatus(string status)
    {
        if (!status.StartsWith("Up", StringComparison.Ordinal)) return "";
        if (status.EndsWith("(healthy)", StringComparison.Ordinal)) return "healthy";
        if (status.EndsWith("(unhealthy)", StringComparison.Ordinal)) return "unhealthy";
        if (status.EndsWith("(health: starting)", StringComparison.Ordinal)) return "starting";
        return "";
    }

    /// <summary>Go's <c>strconv.Quote</c>.</summary>
    public static string Quote(string text)
    {
        var builder = new StringBuilder("\"");
        foreach (char c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == 0x7f) builder.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:x2}");
                    else builder.Append(c);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    public static string Str(JsonObject obj, string name) => obj[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";
}
