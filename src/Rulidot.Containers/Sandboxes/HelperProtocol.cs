using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Rulidot.Containers.Images;
using Rulidot.Host;

namespace Rulidot.Containers.Sandboxes;

// The sandbox helper's protocol, on a Unix socket per container. A client sends one request, a JSON line; the
// helper answers with JSON lines (progress lines, then the result). After the result of attach and exec, both sides
// send frames: Docker's 8-byte header (type, three zero bytes, length big-endian) and the data; an exec on a terminal
// takes resize frames (columns and rows, u16 big-endian each). After the result of connect, the bytes of a connection
// to the guest's port, as they are, each side half-closing its direction. After the result of udp, datagram frames
// both ways (one datagram each), between the guest's port and the source given, until either side closes.

// A message is one line, and leaves out what is default (0, false), not only what is null: the reader takes a line a
// byte at a time.
internal sealed class HelperRequest : IJsonValue<HelperRequest>
{
    /// <summary>start, attach, kill, stop, exec, connect, udp, resize (the main process's terminal), abandon (no start will come).</summary>
    public string Op { get; set; } = "";

    /// <summary>The guest's port (connect, udp).</summary>
    public int Port { get; set; }

    /// <summary>udp: the address and port the datagrams come from, as the guest sees them (another container's).</summary>
    public string? SourceAddress { get; set; }
    public int SourcePort { get; set; }
    public string? Signal { get; set; }
    public double? TimeoutSeconds { get; set; }
    public bool Stdin { get; set; }
    public List<string>? Command { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? User { get; set; }

    /// <summary>exec: on a terminal of <see cref="Columns"/> by <see cref="Rows"/> (0: the default size).</summary>
    public bool Tty { get; set; }

    /// <summary>The terminal's size (exec, resize).</summary>
    public int Columns { get; set; }
    public int Rows { get; set; }

    public static HelperRequest ReadJson(ref Utf8JsonReader reader)
    {
        var request = new HelperRequest();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("op"u8)) request.Op = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("port"u8)) request.Port = reader.ReadInt32();
            else if (reader.ValueTextEquals("source"u8)) request.SourceAddress = reader.ReadString();
            else if (reader.ValueTextEquals("sourcePort"u8)) request.SourcePort = reader.ReadInt32();
            else if (reader.ValueTextEquals("signal"u8)) request.Signal = reader.ReadString();
            else if (reader.ValueTextEquals("timeout"u8)) request.TimeoutSeconds = reader.ReadDoubleOrNull();
            else if (reader.ValueTextEquals("stdin"u8)) request.Stdin = reader.ReadBoolean();
            else if (reader.ValueTextEquals("command"u8)) request.Command = reader.ReadStrings();
            else if (reader.ValueTextEquals("env"u8)) request.Environment = reader.ReadStringDictionary();
            else if (reader.ValueTextEquals("workdir"u8)) request.WorkingDirectory = reader.ReadString();
            else if (reader.ValueTextEquals("user"u8)) request.User = reader.ReadString();
            else if (reader.ValueTextEquals("tty"u8)) request.Tty = reader.ReadBoolean();
            else if (reader.ValueTextEquals("columns"u8)) request.Columns = reader.ReadInt32();
            else if (reader.ValueTextEquals("rows"u8)) request.Rows = reader.ReadInt32();
            else reader.SkipValue();
        }
        return request;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStringUnlessNull("op"u8, Op);
        if (Port != 0) writer.WriteNumber("port"u8, Port);
        writer.WriteStringUnlessNull("source"u8, SourceAddress);
        if (SourcePort != 0) writer.WriteNumber("sourcePort"u8, SourcePort);
        writer.WriteStringUnlessNull("signal"u8, Signal);
        writer.WriteNumberUnlessNull("timeout"u8, TimeoutSeconds);
        if (Stdin) writer.WriteBoolean("stdin"u8, true);
        writer.WriteStrings("command"u8, Command);
        writer.WriteStringDictionary("env"u8, Environment);
        writer.WriteStringUnlessNull("workdir"u8, WorkingDirectory);
        writer.WriteStringUnlessNull("user"u8, User);
        if (Tty) writer.WriteBoolean("tty"u8, true);
        if (Columns != 0) writer.WriteNumber("columns"u8, Columns);
        if (Rows != 0) writer.WriteNumber("rows"u8, Rows);
        writer.WriteEndObject();
    }
}

internal sealed class HelperResponse : IJsonValue<HelperResponse>
{
    public bool Ok { get; set; }

    /// <summary>conflict, notfound, image, volume-in-use, refused (nothing listens on the port), container.</summary>
    public string? Kind { get; set; }
    public string? Error { get; set; }

    /// <summary>A precompile progress line (not the result).</summary>
    public string? Progress { get; set; }
    public long Loaded { get; set; }
    public long? Total { get; set; }

    public static HelperResponse Success { get; } = new() { Ok = true };

    public static HelperResponse From(Exception e) => new()
    {
        Kind = e switch
        {
            ContainerConflictException => "conflict",
            ContainerNotFoundException => "notfound",
            ImageNotFoundException => "image",
            VolumeInUseException => "volume-in-use",
            GuestProcessException { Code: "ECONNREFUSED" } => "refused",
            _ => "container",
        },
        Error = e.Message,
    };

    public Exception ToException() => Kind switch
    {
        "conflict" => new ContainerConflictException(Error ?? "conflict"),
        "notfound" => new ContainerNotFoundException(Error ?? ""),
        "image" => new ImageNotFoundException(Error ?? ""),
        "volume-in-use" => new VolumeInUseException(Error ?? "the volume is in use"),
        "refused" => new GuestProcessException("ECONNREFUSED", Error ?? "connection refused"),
        _ => new ContainerException(Error ?? "the sandbox helper failed"),
    };

    public static HelperResponse ReadJson(ref Utf8JsonReader reader)
    {
        var response = new HelperResponse();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("ok"u8)) response.Ok = reader.ReadBoolean();
            else if (reader.ValueTextEquals("kind"u8)) response.Kind = reader.ReadString();
            else if (reader.ValueTextEquals("error"u8)) response.Error = reader.ReadString();
            else if (reader.ValueTextEquals("progress"u8)) response.Progress = reader.ReadString();
            else if (reader.ValueTextEquals("loaded"u8)) response.Loaded = reader.ReadInt64();
            else if (reader.ValueTextEquals("total"u8)) response.Total = reader.ReadInt64OrNull();
            else reader.SkipValue();
        }
        return response;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (Ok) writer.WriteBoolean("ok"u8, true);
        writer.WriteStringUnlessNull("kind"u8, Kind);
        writer.WriteStringUnlessNull("error"u8, Error);
        writer.WriteStringUnlessNull("progress"u8, Progress);
        if (Loaded != 0) writer.WriteNumber("loaded"u8, Loaded);
        writer.WriteNumberUnlessNull("total"u8, Total);
        writer.WriteEndObject();
    }
}

internal sealed class HelperExit : IJsonValue<HelperExit>
{
    public int ExitCode { get; set; }
    public string? Signal { get; set; }

    public static HelperExit ReadJson(ref Utf8JsonReader reader)
    {
        var exit = new HelperExit();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("exitCode"u8)) exit.ExitCode = reader.ReadInt32();
            else if (reader.ValueTextEquals("signal"u8)) exit.Signal = reader.ReadString();
            else reader.SkipValue();
        }
        return exit;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (ExitCode != 0) writer.WriteNumber("exitCode"u8, ExitCode);
        writer.WriteStringUnlessNull("signal"u8, Signal);
        writer.WriteEndObject();
    }
}

internal static class HelperFrames
{
    public const byte Stdin = 0, Stdout = 1, Stderr = 2, Datagram = 3, Exit = 0x80, StdinClose = 0x81, Resize = 0x82;

    public static byte[] EncodeSize(TerminalSize size)
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)size.Columns);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)size.Rows);
        return data;
    }

    public static TerminalSize? DecodeSize(byte[] data)
        => data.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(data) is > 0 and var columns && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)) is > 0 and var rows
            ? new TerminalSize(columns, rows)
            : null;
    private const int MaxLine = 1 << 20;

    /// <summary>Writes a frame; <paramref name="gate"/> keeps the frames of concurrent writers whole.</summary>
    public static async Task WriteAsync(Stream stream, SemaphoreSlim gate, byte type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        byte[] frame = new byte[8 + data.Length];
        frame[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), data.Length);
        data.CopyTo(frame.AsMemory(8));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(frame, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads a frame; null at the end of the stream.</summary>
    public static async Task<(byte Type, byte[] Data)?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[8];
        int read = 0;
        while (read < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(read), cancellationToken);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException("the sandbox helper's stream ended inside a frame");
            }
            read += n;
        }
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 0 or > 16 << 20) throw new InvalidDataException($"a frame of {length} bytes from the sandbox helper");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        return (header[0], data);
    }

    public static async Task WriteLineAsync<T>(Stream stream, SemaphoreSlim gate, T message, CancellationToken cancellationToken = default) where T : IJsonValue<T>
    {
        byte[] line = [.. Utf8Json.ToUtf8Bytes(message), (byte)'\n'];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(line, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads a JSON line, a byte at a time (frames may follow it); null at the end of the stream.</summary>
    public static async Task<T?> ReadLineAsync<T>(Stream stream, CancellationToken cancellationToken = default) where T : class, IJsonValue<T>
    {
        var line = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                if (line.Length == 0) return null;
                throw new EndOfStreamException("the sandbox helper's stream ended inside a line");
            }
            if (one[0] == '\n') break;
            line.WriteByte(one[0]);
            if (line.Length > MaxLine) throw new InvalidDataException("a line of more than 1 MiB from the sandbox helper");
        }
        return Utf8Json.Parse<T>(line.GetBuffer().AsSpan(0, (int)line.Length))
            ?? throw new InvalidDataException("an empty message from the sandbox helper");
    }
}

internal static class HelperPaths
{
    /// <summary>
    /// The socket of a container's helper: <c>run/ID12.sock</c> in the store, or under the temporary directory when that
    /// path is too long for a Unix socket (104 bytes on macOS).
    /// </summary>
    public static string Socket(string storeDirectory, string id)
    {
        string path = Path.Combine(storeDirectory, "run", id[..12] + ".sock");
        if (Encoding.UTF8.GetByteCount(path) < 100) return path;
        string hash = Convert.ToHexStringLower(ManagedSha256.HashData(Encoding.UTF8.GetBytes(storeDirectory)))[..12];
        return Path.Combine(Path.GetTempPath(), "rulidot-" + hash, id[..12] + ".sock");
    }

    public static async Task<NetworkStream> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
