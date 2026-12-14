using System.Buffers;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rulidot.Containers.DockerCli;

/// <summary>Where the daemon listens: <c>DOCKER_HOST</c> (or <c>-H</c>), as the Docker CLI reads it.</summary>
internal sealed record DockerHost(string Scheme, string Address, int Port = 0)
{
    public static DockerHost Default => OperatingSystem.IsWindows()
        ? new("npipe", "docker_engine")
        : new("unix", "/var/run/docker.sock");

    /// <summary><c>unix:///path</c>, <c>npipe:////./pipe/name</c> (or <c>npipe://./pipe/name</c>), <c>tcp://host:port</c>.</summary>
    public static DockerHost Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Default;
        value = value.Trim();
        if (value.StartsWith("unix://", StringComparison.Ordinal)) return new("unix", value["unix://".Length..]);
        if (value.StartsWith("npipe://", StringComparison.Ordinal))
        {
            string path = value["npipe://".Length..].Replace('\\', '/').TrimStart('/');
            int pipe = path.IndexOf("pipe/", StringComparison.Ordinal);
            return new("npipe", pipe >= 0 ? path[(pipe + "pipe/".Length)..] : path);
        }
        if (value.StartsWith("tcp://", StringComparison.Ordinal) || value.StartsWith("http://", StringComparison.Ordinal))
        {
            string rest = value[(value.IndexOf("//", StringComparison.Ordinal) + 2)..].TrimEnd('/');
            int colon = rest.LastIndexOf(':');
            if (colon < 0) return new("tcp", rest, 2375);
            return new("tcp", rest[..colon].Trim('[', ']'), int.Parse(rest[(colon + 1)..], CultureInfo.InvariantCulture));
        }
        throw new UsageException($"unable to parse docker host `{value}`");
    }

    public override string ToString() => Scheme switch
    {
        "unix" => $"unix://{Address}",
        "npipe" => $"npipe:////./pipe/{Address}",
        _ => $"tcp://{Address}:{Port}",
    };
}

/// <summary>An error the daemon answered with: its status and <c>{"message"}</c>.</summary>
internal sealed class EngineApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>The daemon could not be reached.</summary>
internal sealed class EngineConnectException(DockerHost host, Exception inner)
    : Exception($"failed to connect to the docker API at {host}; check if the path is correct and if the daemon is running: {inner.Message}", inner);

/// <summary>
/// A client of the Docker Engine API over HTTP/1.1, one connection a request, written for the CLI's needs: JSON
/// requests and answers, streamed answers (chunked or until the end), request bodies streamed in chunks, and the
/// hijacked connections of attach and exec (101 Switching Protocols, then the raw stream both ways).
/// </summary>
internal sealed class EngineClient(DockerHost host)
{
    /// <summary>The API version the paths name: the one Rulidot's daemon implements (DockerApiServer.ApiVersion).</summary>
    public const string ApiVersion = "1.48";

    public DockerHost Host { get; } = host;

    public async Task<EngineResponse> SendAsync(
        HttpMethod method,
        string path,
        JsonNode? json = null,
        Stream? body = null,
        bool hijack = false,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await ConnectAsync(cancellationToken);
        try
        {
            var request = new StringBuilder();
            request.Append(CultureInfo.InvariantCulture, $"{method.Method} /v{ApiVersion}{path} HTTP/1.1\r\n");
            request.Append("Host: api.moby.localhost\r\n");
            request.Append(CultureInfo.InvariantCulture, $"User-Agent: Docker-Client/{Program.Version} ({(OperatingSystem.IsWindows() ? "windows" : "linux")})\r\n");
            if (headers is not null)
                foreach (var (name, value) in headers) request.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
            if (hijack) request.Append("Connection: Upgrade\r\nUpgrade: tcp\r\n");
            byte[]? content = json is null ? null : Encoding.UTF8.GetBytes(json.ToJsonString());
            if (content is not null)
                request.Append(CultureInfo.InvariantCulture, $"Content-Type: application/json\r\nContent-Length: {content.Length}\r\n");
            else if (body is not null)
                request.Append("Content-Type: application/x-tar\r\nTransfer-Encoding: chunked\r\n");
            else if (method == HttpMethod.Post || method == HttpMethod.Put)
                request.Append("Content-Length: 0\r\n");
            request.Append("\r\n");
            await connection.Stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), cancellationToken);
            if (content is not null) await connection.Stream.WriteAsync(content, cancellationToken);
            else if (body is not null) await WriteChunkedAsync(connection.Stream, body, cancellationToken);
            await connection.Stream.FlushAsync(cancellationToken);
            return await EngineResponse.ReadAsync(connection, hijack, cancellationToken);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Sends a request and returns its JSON answer, or throws the daemon's error.</summary>
    public async Task<JsonNode?> JsonAsync(HttpMethod method, string path, JsonNode? json = null, CancellationToken cancellationToken = default)
    {
        await using var response = await SendAsync(method, path, json, cancellationToken: cancellationToken);
        await response.EnsureSuccessAsync(cancellationToken);
        string text = await response.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    /// <summary>Sends a request whose answer has no body that matters, or throws the daemon's error.</summary>
    public async Task SendAndCheckAsync(HttpMethod method, string path, JsonNode? json = null, CancellationToken cancellationToken = default)
    {
        await using var response = await SendAsync(method, path, json, cancellationToken: cancellationToken);
        await response.EnsureSuccessAsync(cancellationToken);
        await response.Body.CopyToAsync(Stream.Null, cancellationToken);
    }

    private async Task<EngineConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            switch (Host.Scheme)
            {
                case "unix":
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Host.Address), cancellationToken);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                    return new EngineConnection(new NetworkStream(socket, ownsSocket: true), socket);
                }
                case "npipe":
                {
                    var pipe = new NamedPipeClientStream(".", Host.Address, PipeDirection.InOut, PipeOptions.Asynchronous);
                    try
                    {
                        await pipe.ConnectAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    }
                    catch
                    {
                        await pipe.DisposeAsync();
                        throw;
                    }
                    return new EngineConnection(pipe, null);
                }
                default:
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(Host.Address, Host.Port, cancellationToken);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                    return new EngineConnection(new NetworkStream(socket, ownsSocket: true), socket);
                }
            }
        }
        catch (Exception e) when (e is SocketException or IOException or TimeoutException)
        {
            throw new EngineConnectException(Host, e);
        }
    }

    private static async Task WriteChunkedAsync(Stream destination, Stream source, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await destination.WriteAsync(Encoding.ASCII.GetBytes(read.ToString("x", CultureInfo.InvariantCulture) + "\r\n"), cancellationToken);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await destination.WriteAsync("\r\n"u8.ToArray(), cancellationToken);
            }
            await destination.WriteAsync("0\r\n\r\n"u8.ToArray(), cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>A query string from the parameters that have a value.</summary>
    public static string Query(params ReadOnlySpan<(string Name, string? Value)> parameters)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (value is null) continue;
            builder.Append(builder.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }
        return builder.ToString();
    }

    /// <summary>The <c>filters</c> parameter of list endpoints: <c>{"label":{"a=b":true}}</c>.</summary>
    public static string? Filters(IReadOnlyList<string> filters)
    {
        if (filters.Count == 0) return null;
        var root = new JsonObject();
        foreach (string filter in filters)
        {
            int eq = filter.IndexOf('=');
            if (eq <= 0) throw new UsageException($"bad format of filter (expected name=value)");
            string key = filter[..eq].Trim().ToLowerInvariant();
            if (root[key] is not JsonObject values) root[key] = values = new JsonObject();
            values[filter[(eq + 1)..]] = true;
        }
        return root.ToJsonString();
    }

    /// <summary>A path segment: a name or ID as given, escaped.</summary>
    public static string Segment(string value) => Uri.EscapeDataString(value);
}

/// <summary>A connection to the daemon: its stream, and the socket when it can be half-closed.</summary>
internal sealed class EngineConnection(Stream stream, Socket? socket) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    /// <summary>Ends the sending half (the stdin of an exec or attach), so that the other side sees the end of input.</summary>
    public void CloseWrite()
    {
        try
        {
            socket?.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

/// <summary>An answer of the daemon: status, headers and body (a raw duplex stream when the connection was hijacked).</summary>
internal sealed class EngineResponse : IAsyncDisposable
{
    private readonly EngineConnection _connection;

    private EngineResponse(EngineConnection connection, int status, Dictionary<string, string> headers, Stream body, bool hijacked)
    {
        _connection = connection;
        Status = status;
        Headers = headers;
        Body = body;
        Hijacked = hijacked;
    }

    public int Status { get; }

    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The body; for a hijacked connection the stream from the daemon (write to <see cref="Connection"/>).</summary>
    public Stream Body { get; }

    public bool Hijacked { get; }

    public EngineConnection Connection => _connection;

    /// <summary>As the Docker client counts it: below 400 (304 is a start of a started container, or a stop of a stopped one).</summary>
    public bool IsSuccess => Status is >= 200 and < 400 || Status == 101;

    public static async Task<EngineResponse> ReadAsync(EngineConnection connection, bool hijack, CancellationToken cancellationToken)
    {
        var reader = new BufferedReadStream(connection.Stream);
        string statusLine = await reader.ReadLineAsync(cancellationToken) ?? throw new IOException("the daemon closed the connection without an answer");
        string[] parts = statusLine.Split(' ', 3);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.Ordinal) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status))
            throw new IOException($"malformed answer from the daemon: {statusLine}");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        Stream body;
        bool hijacked = false;
        if (status == 101 || (hijack && status is >= 200 and < 300 && !headers.ContainsKey("Content-Length") && !headers.ContainsKey("Transfer-Encoding")))
        {
            body = reader;
            hijacked = true;
        }
        else if (headers.TryGetValue("Transfer-Encoding", out string? encoding) && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            body = new ChunkedReadStream(reader);
        else if (headers.TryGetValue("Content-Length", out string? length) && long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
            body = new LengthReadStream(reader, n);
        else if (status is 204 or 304)
            body = new LengthReadStream(reader, 0);
        else
            body = reader;
        return new EngineResponse(connection, status, headers, body, hijacked);
    }

    public async Task<string> ReadAsStringAsync(CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await Body.CopyToAsync(memory, cancellationToken);
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    /// <summary>Throws the daemon's error (<c>{"message"}</c>) when the status is not a success.</summary>
    public async Task EnsureSuccessAsync(CancellationToken cancellationToken)
    {
        if (IsSuccess) return;
        string text = await ReadAsStringAsync(cancellationToken);
        string message = text.Trim();
        try
        {
            if (JsonNode.Parse(text) is JsonObject error && error["message"]?.GetValue<string>() is { } m) message = m;
        }
        catch (JsonException)
        {
        }
        if (message.Length == 0) message = $"the daemon answered {Status}";
        throw new EngineApiException(Status, message);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

/// <summary>A read stream with a buffer, that can read the header lines of an answer and then its body.</summary>
internal sealed class BufferedReadStream(Stream inner) : Stream
{
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start, _end;

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new List<byte>();
        while (true)
        {
            if (_start == _end && !await FillAsync(cancellationToken)) return line.Count == 0 ? null : Encoding.ASCII.GetString([.. line]);
            int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newline < 0)
            {
                line.AddRange(_buffer.AsSpan(_start, _end - _start));
                _start = _end;
                continue;
            }
            line.AddRange(_buffer.AsSpan(_start, newline - _start));
            _start = newline + 1;
            if (line.Count > 0 && line[^1] == '\r') line.RemoveAt(line.Count - 1);
            return Encoding.ASCII.GetString([.. line]);
        }
    }

    private async Task<bool> FillAsync(CancellationToken cancellationToken)
    {
        _start = 0;
        _end = await inner.ReadAsync(_buffer, cancellationToken);
        return _end > 0;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_start < _end)
        {
            int n = Math.Min(buffer.Length, _end - _start);
            _buffer.AsMemory(_start, n).CopyTo(buffer);
            _start += n;
            return n;
        }
        return await inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The body of a chunked answer.</summary>
internal sealed class ChunkedReadStream(BufferedReadStream inner) : Stream
{
    private long _remaining;
    private bool _done;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_done || buffer.Length == 0) return 0;
        if (_remaining == 0)
        {
            string? size = await inner.ReadLineAsync(cancellationToken);
            if (size is null)
            {
                _done = true;
                return 0;
            }
            int semicolon = size.IndexOf(';');
            if (semicolon >= 0) size = size[..semicolon];
            _remaining = long.Parse(size.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (_remaining == 0)
            {
                // Trailers, then the empty line
                while (await inner.ReadLineAsync(cancellationToken) is { Length: > 0 }) { }
                _done = true;
                return 0;
            }
        }
        int read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
        if (read == 0)
        {
            _done = true;
            return 0;
        }
        _remaining -= read;
        if (_remaining == 0) await inner.ReadLineAsync(cancellationToken);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The body of an answer with a Content-Length.</summary>
internal sealed class LengthReadStream(Stream inner, long length) : Stream
{
    private readonly long _length = length;
    private long _remaining = length;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0 || buffer.Length == 0) return 0;
        int read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
        _remaining -= read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
