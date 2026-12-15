using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rulidot.Containers.DockerCli;

/// <summary>The process's standard streams, written as bytes (no console encoding) and flushed as they go.</summary>
internal static class Std
{
    private static readonly Lock s_gate = new();

    public static Stream Out { get; set; } = Console.OpenStandardOutput();

    public static Stream Err { get; set; } = Console.OpenStandardError();

    public static Stream In { get; set; } = Console.OpenStandardInput();

    public static void WriteLine(string text = "") => Write(Out, text + "\n");

    public static void Error(string text) => Write(Err, text + "\n");

    private static void Write(Stream stream, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        lock (s_gate)
        {
            stream.Write(bytes);
            stream.Flush();
        }
    }

    public static void Write(Stream stream, ReadOnlySpan<byte> bytes)
    {
        lock (s_gate)
        {
            stream.Write(bytes);
            stream.Flush();
        }
    }
}

/// <summary>Docker's stream of an attach, exec or logs without a terminal: frames of an 8-byte header and the data.</summary>
internal static class StdCopy
{
    /// <summary>Copies the frames to stdout and stderr (stdin's to stdout, as Docker does) until the stream ends.</summary>
    public static async Task DemultiplexAsync(Stream source, Stream stdout, Stream stderr, CancellationToken cancellationToken)
    {
        byte[] header = new byte[8];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (await ReadExactlyOrEndAsync(source, header, cancellationToken))
            {
                var target = header[0] == 2 ? stderr : stdout;
                int remaining = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                while (remaining > 0)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
                    if (read == 0) return;
                    Std.Write(target, buffer.AsSpan(0, read));
                    remaining -= read;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Copies a terminal's stream (no frames) to stdout.</summary>
    public static async Task CopyRawAsync(Stream source, Stream stdout, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0) Std.Write(stdout, buffer.AsSpan(0, read));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int read = await source.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (read == 0) return false;
            filled += read;
        }
        return true;
    }
}

/// <summary>
/// JSON written as Go's encoding/json writes it (the Docker CLI's <c>{{json .}}</c>): compact, the keys of maps sorted.
/// <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c> are escaped only in the rows of list commands (their formatters marshal
/// with <c>json.Marshal</c>; the template's <c>json</c> does not escape).
/// </summary>
internal static class GoJson
{
    /// <summary>The properties that are Go maps in Docker's types, whose keys Go writes sorted.</summary>
    private static readonly HashSet<string> s_maps = new(StringComparer.Ordinal)
    {
        "Labels", "Options", "DriverOpts", "Containers", "Networks", "Ports", "ExposedPorts", "Volumes", "Tmpfs",
        "Sysctls", "StorageOpt", "Attributes", "Data", "Annotations", "PortBindings",
    };

    public static string Serialize(JsonNode? node, bool escapeHtml = false)
    {
        var builder = new StringBuilder();
        Write(builder, node, escapeHtml, sortKeys: false);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonNode? node, bool escapeHtml, bool sortKeys)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                bool first = true;
                IEnumerable<KeyValuePair<string, JsonNode?>> properties = sortKeys ? obj.OrderBy(p => p.Key, StringComparer.Ordinal) : obj;
                foreach (var (key, value) in properties)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    WriteString(builder, key, escapeHtml);
                    builder.Append(':');
                    Write(builder, value, escapeHtml, s_maps.Contains(key));
                }
                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (int i = 0; i < array.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    Write(builder, array[i], escapeHtml, sortKeys: false);
                }
                builder.Append(']');
                break;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        WriteString(builder, value.GetValue<string>(), escapeHtml);
                        break;
                    case JsonValueKind.True:
                        builder.Append("true");
                        break;
                    case JsonValueKind.False:
                        builder.Append("false");
                        break;
                    case JsonValueKind.Null:
                        builder.Append("null");
                        break;
                    default:
                        builder.Append(value.ToJsonString());
                        break;
                }
                break;
        }
    }

    public static void WriteString(StringBuilder builder, string text, bool escapeHtml)
    {
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '<' or '>' or '&' when escapeHtml:
                    builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                    break;
                case '\u2028' or '\u2029':
                    builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                    break;
                default:
                    if (c < 0x20) builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                    else builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
    }
}

/// <summary>The Docker CLI's ways of writing times and durations.</summary>
internal static class GoTime
{
    /// <summary>Go's <c>time.Time.String()</c> in UTC: <c>2006-01-02 15:04:05.999999999 +0000 UTC</c>.</summary>
    public static string String(DateTimeOffset time, string? fraction = null)
    {
        var utc = time.ToUniversalTime();
        string text = utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(fraction?.TrimEnd('0'))) text += "." + fraction.TrimEnd('0');
        return text + " +0000 UTC";
    }

    /// <summary>An RFC 3339 time as Go's <c>time.Time.String()</c>, keeping its fraction digit for digit.</summary>
    public static string FromRfc3339(string? value)
    {
        if (string.IsNullOrEmpty(value) || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            return "";
        string? fraction = null;
        int dot = value.IndexOf('.');
        if (dot >= 0)
        {
            int end = dot + 1;
            while (end < value.Length && char.IsAsciiDigit(value[end])) end++;
            fraction = value[(dot + 1)..end];
        }
        return String(time, fraction);
    }

    /// <summary>go-units' <c>HumanDuration</c>.</summary>
    public static string HumanDuration(TimeSpan duration)
    {
        int seconds = (int)duration.TotalSeconds;
        if (seconds < 1) return "Less than a second";
        if (seconds == 1) return "1 second";
        if (seconds < 60) return $"{seconds} seconds";
        int minutes = (int)duration.TotalMinutes;
        if (minutes == 1) return "About a minute";
        if (minutes < 60) return $"{minutes} minutes";
        int hours = (int)(duration.TotalHours + 0.5);
        if (hours == 1) return "About an hour";
        if (hours < 48) return $"{hours} hours";
        if (hours < 24 * 7 * 2) return $"{hours / 24} days";
        if (hours < 24 * 30 * 2) return $"{hours / 24 / 7} weeks";
        if (hours < 24 * 365 * 2) return $"{hours / 24 / 30} months";
        return $"{(int)duration.TotalHours / 24 / 365} years";
    }

    /// <summary>A Go duration (<c>1h2m3.5s</c>, <c>500ms</c>, <c>30s</c>) in nanoseconds.</summary>
    public static long ParseDuration(string text)
    {
        if (text is "0") return 0;
        long total = 0;
        int i = 0;
        if (text.Length == 0) throw new FormatException("invalid duration \"\"");
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
            if (start == i) throw new FormatException($"invalid duration \"{text}\"");
            double number = double.Parse(text.AsSpan(start, i - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            int unitStart = i;
            while (i < text.Length && !char.IsAsciiDigit(text[i]) && text[i] != '.') i++;
            double scale = text[unitStart..i] switch
            {
                "ns" => 1,
                "us" or "µs" => 1e3,
                "ms" => 1e6,
                "s" => 1e9,
                "m" => 60e9,
                "h" => 3600e9,
                _ => throw new FormatException($"invalid duration \"{text}\""),
            };
            total += (long)(number * scale);
        }
        return total;
    }
}
