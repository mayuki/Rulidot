using System.Text.Json;
using Rulidot.Host;

namespace Rulidot.Containers;

/// <summary>A container as the store keeps it (<c>containers/ID/container.json</c>).</summary>
internal sealed class ContainerRecord : IJsonValue<ContainerRecord>
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public string Image { get; set; } = "";
    public string ImageId { get; set; } = "";
    public ContainerConfigRecord Config { get; set; } = new();
    public ContainerHostRecord Host { get; set; } = new();
    public ContainerStateRecord State { get; set; } = new();

    public static ContainerRecord ReadJson(ref Utf8JsonReader reader)
    {
        var record = new ContainerRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("id"u8)) record.Id = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("name"u8)) record.Name = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("created"u8)) record.Created = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("image"u8)) record.Image = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("imageId"u8)) record.ImageId = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("config"u8)) record.Config = reader.ReadObject<ContainerConfigRecord>() ?? new();
            else if (reader.ValueTextEquals("host"u8)) record.Host = reader.ReadObject<ContainerHostRecord>() ?? new();
            else if (reader.ValueTextEquals("state"u8)) record.State = reader.ReadObject<ContainerStateRecord>() ?? new();
            else reader.SkipValue();
        }
        return record;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, Id);
        writer.WriteString("name"u8, Name);
        writer.WriteString("created"u8, Created);
        writer.WriteString("image"u8, Image);
        writer.WriteString("imageId"u8, ImageId);
        writer.WriteObject("config"u8, Config);
        writer.WriteObject("host"u8, Host);
        writer.WriteObject("state"u8, State);
        writer.WriteEndObject();
    }
}

internal sealed class ContainerConfigRecord : IJsonValue<ContainerConfigRecord>
{
    public List<string> Entrypoint { get; set; } = [];
    public List<string> Cmd { get; set; } = [];
    public List<string> Env { get; set; } = [];
    public string WorkingDir { get; set; } = "/";
    public string User { get; set; } = "";
    public string Hostname { get; set; } = "";
    public Dictionary<string, string> Labels { get; set; } = [];
    public List<string> ExposedPorts { get; set; } = [];
    public string StopSignal { get; set; } = "SIGTERM";
    public int StopTimeoutSeconds { get; set; } = 10;
    public bool OpenStdin { get; set; }
    public bool Tty { get; set; }

    /// <summary>The health check, the request's over the image's (null: none; <c>NONE</c> as given).</summary>
    public ContainerHealthCheck? HealthCheck { get; set; }

    /// <summary>The image's shell for a <c>CMD-SHELL</c> health check (null: <c>/bin/sh -c</c>).</summary>
    public List<string>? Shell { get; set; }

    /// <summary>The main process's program and arguments: the entrypoint, then the command.</summary>
    public IReadOnlyList<string> Args => [.. Entrypoint, .. Cmd];

    public static ContainerConfigRecord ReadJson(ref Utf8JsonReader reader)
    {
        var config = new ContainerConfigRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("entrypoint"u8)) config.Entrypoint = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("cmd"u8)) config.Cmd = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("env"u8)) config.Env = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("workingDir"u8)) config.WorkingDir = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("user"u8)) config.User = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("hostname"u8)) config.Hostname = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("labels"u8)) config.Labels = reader.ReadStringDictionary() ?? [];
            else if (reader.ValueTextEquals("exposedPorts"u8)) config.ExposedPorts = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("stopSignal"u8)) config.StopSignal = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("stopTimeout"u8)) config.StopTimeoutSeconds = reader.ReadInt32();
            else if (reader.ValueTextEquals("openStdin"u8)) config.OpenStdin = reader.ReadBoolean();
            else if (reader.ValueTextEquals("tty"u8)) config.Tty = reader.ReadBoolean();
            else if (reader.ValueTextEquals("healthCheck"u8)) config.HealthCheck = reader.ReadObject(ContainerJson.ReadHealthCheck);
            else if (reader.ValueTextEquals("shell"u8)) config.Shell = reader.ReadStrings();
            else reader.SkipValue();
        }
        return config;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStrings("entrypoint"u8, Entrypoint);
        writer.WriteStrings("cmd"u8, Cmd);
        writer.WriteStrings("env"u8, Env);
        writer.WriteString("workingDir"u8, WorkingDir);
        writer.WriteString("user"u8, User);
        writer.WriteString("hostname"u8, Hostname);
        writer.WriteStringDictionary("labels"u8, Labels);
        writer.WriteStrings("exposedPorts"u8, ExposedPorts);
        writer.WriteString("stopSignal"u8, StopSignal);
        writer.WriteNumber("stopTimeout"u8, StopTimeoutSeconds);
        writer.WriteBoolean("openStdin"u8, OpenStdin);
        writer.WriteBoolean("tty"u8, Tty);
        writer.WriteObject("healthCheck"u8, HealthCheck, ContainerJson.Write);
        writer.WriteStrings("shell"u8, Shell);
        writer.WriteEndObject();
    }
}

internal sealed class ContainerHostRecord : IJsonValue<ContainerHostRecord>
{
    public List<PortBinding> Ports { get; set; } = [];
    public List<string> ExtraHosts { get; set; } = [];
    public int MemoryMiB { get; set; }
    public int Cpus { get; set; } = 1;
    public bool AutoRemove { get; set; }
    public List<MountRecord> Mounts { get; set; } = [];

    /// <summary>bridge, none, or the primary network's name.</summary>
    public string? NetworkMode { get; set; }

    /// <summary>The terminal's size when the main process starts (a container with a terminal).</summary>
    public TerminalSize? ConsoleSize { get; set; }

    /// <summary>The restart policy (null: none).</summary>
    public ContainerRestartPolicy? RestartPolicy { get; set; }

    public static ContainerHostRecord ReadJson(ref Utf8JsonReader reader)
    {
        var host = new ContainerHostRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("ports"u8)) host.Ports = reader.ReadList(ContainerJson.ReadPortBinding) ?? [];
            else if (reader.ValueTextEquals("extraHosts"u8)) host.ExtraHosts = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("memoryMiB"u8)) host.MemoryMiB = reader.ReadInt32();
            else if (reader.ValueTextEquals("cpus"u8)) host.Cpus = reader.ReadInt32();
            else if (reader.ValueTextEquals("autoRemove"u8)) host.AutoRemove = reader.ReadBoolean();
            else if (reader.ValueTextEquals("mounts"u8)) host.Mounts = reader.ReadList<MountRecord>() ?? [];
            else if (reader.ValueTextEquals("networkMode"u8)) host.NetworkMode = reader.ReadString();
            else if (reader.ValueTextEquals("consoleSize"u8)) host.ConsoleSize = reader.ReadObject(ContainerJson.ReadTerminalSize);
            else if (reader.ValueTextEquals("restartPolicy"u8)) host.RestartPolicy = reader.ReadObject(ContainerJson.ReadRestartPolicy);
            else reader.SkipValue();
        }
        return host;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteList("ports"u8, Ports, ContainerJson.Write);
        writer.WriteStrings("extraHosts"u8, ExtraHosts);
        writer.WriteNumber("memoryMiB"u8, MemoryMiB);
        writer.WriteNumber("cpus"u8, Cpus);
        writer.WriteBoolean("autoRemove"u8, AutoRemove);
        writer.WriteList("mounts"u8, Mounts);
        writer.WriteStringUnlessNull("networkMode"u8, NetworkMode);
        writer.WriteObject("consoleSize"u8, ConsoleSize, ContainerJson.Write);
        writer.WriteObject("restartPolicy"u8, RestartPolicy, ContainerJson.Write);
        writer.WriteEndObject();
    }
}

internal sealed class MountRecord : IJsonValue<MountRecord>
{
    public ContainerMountType Type { get; set; }

    /// <summary>The host path (bind) or the volume's name (volume).</summary>
    public string? Source { get; set; }
    public string Target { get; set; } = "";
    public bool ReadOnly { get; set; }
    public string? TmpfsOptions { get; set; }

    /// <summary>An anonymous volume, made for this container.</summary>
    public bool Anonymous { get; set; }

    public static MountRecord ReadJson(ref Utf8JsonReader reader)
    {
        var mount = new MountRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("type"u8)) mount.Type = ContainerJson.ReadEnum(ref reader, ContainerJson.MountTypes);
            else if (reader.ValueTextEquals("source"u8)) mount.Source = reader.ReadString();
            else if (reader.ValueTextEquals("target"u8)) mount.Target = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("readOnly"u8)) mount.ReadOnly = reader.ReadBoolean();
            else if (reader.ValueTextEquals("tmpfsOptions"u8)) mount.TmpfsOptions = reader.ReadString();
            else if (reader.ValueTextEquals("anonymous"u8)) mount.Anonymous = reader.ReadBoolean();
            else reader.SkipValue();
        }
        return mount;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, ContainerJson.Name(Type, ContainerJson.MountTypes));
        writer.WriteStringUnlessNull("source"u8, Source);
        writer.WriteString("target"u8, Target);
        writer.WriteBoolean("readOnly"u8, ReadOnly);
        writer.WriteStringUnlessNull("tmpfsOptions"u8, TmpfsOptions);
        writer.WriteBoolean("anonymous"u8, Anonymous);
        writer.WriteEndObject();
    }
}

internal sealed class ContainerStateRecord : IJsonValue<ContainerStateRecord>
{
    public ContainerStatus Status { get; set; }
    public int ExitCode { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>The restarts by its restart policy since it was last started by hand.</summary>
    public int RestartCount { get; set; }

    /// <summary>It was stopped (or killed) by hand since its last start: <c>unless-stopped</c> leaves it so.</summary>
    public bool ManuallyStopped { get; set; }

    /// <summary>What its health checks found (kept after it stops, as Docker's).</summary>
    public ContainerHealth? Health { get; set; }

    /// <summary>The host process that runs the container's machine, and when it started (so a reused PID is not taken for it).</summary>
    public int? OwnerPid { get; set; }
    public long? OwnerStart { get; set; }

    /// <summary>Where the ports are published while it runs.</summary>
    public List<PublishedPort> Ports { get; set; } = [];

    /// <summary>The control socket of the helper process that runs it, if one does.</summary>
    public string? Socket { get; set; }

    public static ContainerStateRecord ReadJson(ref Utf8JsonReader reader)
    {
        var state = new ContainerStateRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("status"u8)) state.Status = ContainerJson.ReadEnum(ref reader, ContainerJson.Statuses);
            else if (reader.ValueTextEquals("exitCode"u8)) state.ExitCode = reader.ReadInt32();
            else if (reader.ValueTextEquals("error"u8)) state.Error = reader.ReadString();
            else if (reader.ValueTextEquals("startedAt"u8)) state.StartedAt = reader.ReadDateTimeOffsetOrNull();
            else if (reader.ValueTextEquals("finishedAt"u8)) state.FinishedAt = reader.ReadDateTimeOffsetOrNull();
            else if (reader.ValueTextEquals("restartCount"u8)) state.RestartCount = reader.ReadInt32();
            else if (reader.ValueTextEquals("manuallyStopped"u8)) state.ManuallyStopped = reader.ReadBoolean();
            else if (reader.ValueTextEquals("health"u8)) state.Health = reader.ReadObject(ContainerJson.ReadHealth);
            else if (reader.ValueTextEquals("ownerPid"u8)) state.OwnerPid = reader.ReadInt32OrNull();
            else if (reader.ValueTextEquals("ownerStart"u8)) state.OwnerStart = reader.ReadInt64OrNull();
            else if (reader.ValueTextEquals("ports"u8)) state.Ports = reader.ReadList(ContainerJson.ReadPublishedPort) ?? [];
            else if (reader.ValueTextEquals("socket"u8)) state.Socket = reader.ReadString();
            else reader.SkipValue();
        }
        return state;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("status"u8, ContainerJson.Name(Status, ContainerJson.Statuses));
        writer.WriteNumber("exitCode"u8, ExitCode);
        writer.WriteStringUnlessNull("error"u8, Error);
        writer.WriteStringUnlessNull("startedAt"u8, StartedAt);
        writer.WriteStringUnlessNull("finishedAt"u8, FinishedAt);
        writer.WriteNumber("restartCount"u8, RestartCount);
        writer.WriteBoolean("manuallyStopped"u8, ManuallyStopped);
        writer.WriteObject("health"u8, Health, ContainerJson.Write);
        writer.WriteNumberUnlessNull("ownerPid"u8, OwnerPid);
        writer.WriteNumberUnlessNull("ownerStart"u8, OwnerStart);
        writer.WriteList("ports"u8, Ports, ContainerJson.Write);
        writer.WriteStringUnlessNull("socket"u8, Socket);
        writer.WriteEndObject();
    }
}

/// <summary>The names of the containers, for finding them and keeping names unique (<c>containers/names.json</c>).</summary>
internal sealed class ContainerNamesFile : IJsonValue<ContainerNamesFile>
{
    public Dictionary<string, string> Names { get; set; } = [];

    public static ContainerNamesFile ReadJson(ref Utf8JsonReader reader)
    {
        var file = new ContainerNamesFile();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("names"u8)) file.Names = reader.ReadStringDictionary() ?? [];
            else reader.SkipValue();
        }
        return file;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStringDictionary("names"u8, Names);
        writer.WriteEndObject();
    }
}

/// <summary>
/// The JSON of a container's record of the public types it holds, as the store's files have it: their properties in
/// camel case, and enumerations by the names of their members.
/// </summary>
internal static class ContainerJson
{
    public static readonly (string Name, ContainerStatus Value)[] Statuses =
        [("Created", ContainerStatus.Created), ("Running", ContainerStatus.Running), ("Exited", ContainerStatus.Exited), ("Restarting", ContainerStatus.Restarting)];

    public static readonly (string Name, ContainerMountType Value)[] MountTypes =
        [("Bind", ContainerMountType.Bind), ("Volume", ContainerMountType.Volume), ("Tmpfs", ContainerMountType.Tmpfs)];

    public static readonly (string Name, ContainerHealthStatus Value)[] HealthStatuses =
        [("Starting", ContainerHealthStatus.Starting), ("Healthy", ContainerHealthStatus.Healthy), ("Unhealthy", ContainerHealthStatus.Unhealthy)];

    public static readonly (string Name, ContainerRestartMode Value)[] RestartModes =
        [("No", ContainerRestartMode.No), ("Always", ContainerRestartMode.Always), ("OnFailure", ContainerRestartMode.OnFailure), ("UnlessStopped", ContainerRestartMode.UnlessStopped)];

    /// <summary>On a property's name: an enumeration's member by its name (whatever the case of its letters) or by its number, as the serializer read them.</summary>
    public static T ReadEnum<T>(ref Utf8JsonReader reader, (string Name, T Value)[] members) where T : struct, Enum
    {
        reader.Next();
        // (the enumerations here are of int)
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number)) return (T)(object)number;
        if (reader.TokenType == JsonTokenType.String)
        {
            string name = reader.GetString()!;
            foreach (var member in members)
                if (string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)) return member.Value;
        }
        throw reader.NotA($"one of {string.Join(", ", members.Select(m => m.Name))}");
    }

    /// <summary>An enumeration member's name (its number when it has none, as the serializer wrote it).</summary>
    public static string Name<T>(T value, (string Name, T Value)[] members) where T : struct, Enum
    {
        foreach (var member in members)
            if (EqualityComparer<T>.Default.Equals(member.Value, value)) return member.Name;
        return ((int)(object)value).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static ContainerHealthCheck ReadHealthCheck(ref Utf8JsonReader reader)
    {
        IReadOnlyList<string>? test = null;
        TimeSpan? interval = null, timeout = null, startPeriod = null, startInterval = null;
        int? retries = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("test"u8)) test = reader.ReadStrings();
            else if (reader.ValueTextEquals("interval"u8)) interval = reader.ReadTimeSpanOrNull();
            else if (reader.ValueTextEquals("timeout"u8)) timeout = reader.ReadTimeSpanOrNull();
            else if (reader.ValueTextEquals("startPeriod"u8)) startPeriod = reader.ReadTimeSpanOrNull();
            else if (reader.ValueTextEquals("startInterval"u8)) startInterval = reader.ReadTimeSpanOrNull();
            else if (reader.ValueTextEquals("retries"u8)) retries = reader.ReadInt32OrNull();
            else reader.SkipValue();
        }
        return new ContainerHealthCheck { Test = test, Interval = interval, Timeout = timeout, StartPeriod = startPeriod, StartInterval = startInterval, Retries = retries };
    }

    public static void Write(Utf8JsonWriter writer, ContainerHealthCheck check)
    {
        writer.WriteStartObject();
        writer.WriteStrings("test"u8, check.Test);
        writer.WriteStringUnlessNull("interval"u8, check.Interval);
        writer.WriteStringUnlessNull("timeout"u8, check.Timeout);
        writer.WriteStringUnlessNull("startPeriod"u8, check.StartPeriod);
        writer.WriteStringUnlessNull("startInterval"u8, check.StartInterval);
        writer.WriteNumberUnlessNull("retries"u8, check.Retries);
        writer.WriteEndObject();
    }

    public static ContainerHealth ReadHealth(ref Utf8JsonReader reader)
    {
        var status = default(ContainerHealthStatus);
        int failingStreak = 0;
        IReadOnlyList<ContainerHealthProbe> log = [];
        IReadOnlyList<ContainerHealthChange> changes = [];
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("status"u8)) status = ReadEnum(ref reader, HealthStatuses);
            else if (reader.ValueTextEquals("failingStreak"u8)) failingStreak = reader.ReadInt32();
            else if (reader.ValueTextEquals("log"u8)) log = reader.ReadList(ReadHealthProbe) ?? [];
            else if (reader.ValueTextEquals("changes"u8)) changes = reader.ReadList(ReadHealthChange) ?? [];
            else reader.SkipValue();
        }
        return new ContainerHealth(status, failingStreak, log) { Changes = changes };
    }

    public static void Write(Utf8JsonWriter writer, ContainerHealth health)
    {
        writer.WriteStartObject();
        writer.WriteString("status"u8, Name(health.Status, HealthStatuses));
        writer.WriteNumber("failingStreak"u8, health.FailingStreak);
        writer.WriteList("log"u8, health.Log, static (writer, probe) =>
        {
            writer.WriteStartObject();
            writer.WriteString("start"u8, probe.Start);
            writer.WriteString("end"u8, probe.End);
            writer.WriteNumber("exitCode"u8, probe.ExitCode);
            writer.WriteString("output"u8, probe.Output);
            writer.WriteEndObject();
        });
        writer.WriteList("changes"u8, health.Changes, static (writer, change) =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("number"u8, change.Number);
            writer.WriteString("status"u8, Name(change.Status, HealthStatuses));
            writer.WriteString("at"u8, change.At);
            writer.WriteEndObject();
        });
        writer.WriteEndObject();
    }

    private static ContainerHealthProbe ReadHealthProbe(ref Utf8JsonReader reader)
    {
        DateTimeOffset start = default, end = default;
        int exitCode = 0;
        string output = "";
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("start"u8)) start = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("end"u8)) end = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("exitCode"u8)) exitCode = reader.ReadInt32();
            else if (reader.ValueTextEquals("output"u8)) output = reader.ReadString() ?? "";
            else reader.SkipValue();
        }
        return new ContainerHealthProbe(start, end, exitCode, output);
    }

    private static ContainerHealthChange ReadHealthChange(ref Utf8JsonReader reader)
    {
        int number = 0;
        var status = default(ContainerHealthStatus);
        DateTimeOffset at = default;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("number"u8)) number = reader.ReadInt32();
            else if (reader.ValueTextEquals("status"u8)) status = ReadEnum(ref reader, HealthStatuses);
            else if (reader.ValueTextEquals("at"u8)) at = reader.ReadDateTimeOffset();
            else reader.SkipValue();
        }
        return new ContainerHealthChange(number, status, at);
    }

    public static PortBinding ReadPortBinding(ref Utf8JsonReader reader)
    {
        int containerPort = 0, hostPort = 0;
        string? hostIp = null;
        string protocol = "tcp";
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("containerPort"u8)) containerPort = reader.ReadInt32();
            else if (reader.ValueTextEquals("hostPort"u8)) hostPort = reader.ReadInt32();
            else if (reader.ValueTextEquals("hostIp"u8)) hostIp = reader.ReadString();
            else if (reader.ValueTextEquals("protocol"u8)) protocol = reader.ReadString() ?? "tcp";
            else reader.SkipValue();
        }
        return new PortBinding(containerPort, hostPort, hostIp, protocol);
    }

    public static void Write(Utf8JsonWriter writer, PortBinding port)
    {
        writer.WriteStartObject();
        writer.WriteNumber("containerPort"u8, port.ContainerPort);
        writer.WriteNumber("hostPort"u8, port.HostPort);
        writer.WriteStringUnlessNull("hostIp"u8, port.HostIp);
        writer.WriteString("protocol"u8, port.Protocol);
        writer.WriteEndObject();
    }

    public static PublishedPort ReadPublishedPort(ref Utf8JsonReader reader)
    {
        int containerPort = 0, hostPort = 0;
        string protocol = "", hostIp = "";
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("containerPort"u8)) containerPort = reader.ReadInt32();
            else if (reader.ValueTextEquals("protocol"u8)) protocol = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("hostIp"u8)) hostIp = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("hostPort"u8)) hostPort = reader.ReadInt32();
            else reader.SkipValue();
        }
        return new PublishedPort(containerPort, protocol, hostIp, hostPort);
    }

    public static void Write(Utf8JsonWriter writer, PublishedPort port)
    {
        writer.WriteStartObject();
        writer.WriteNumber("containerPort"u8, port.ContainerPort);
        writer.WriteString("protocol"u8, port.Protocol);
        writer.WriteString("hostIp"u8, port.HostIp);
        writer.WriteNumber("hostPort"u8, port.HostPort);
        writer.WriteEndObject();
    }

    public static TerminalSize ReadTerminalSize(ref Utf8JsonReader reader)
    {
        int columns = 0, rows = 0;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("columns"u8)) columns = reader.ReadInt32();
            else if (reader.ValueTextEquals("rows"u8)) rows = reader.ReadInt32();
            else reader.SkipValue();
        }
        return new TerminalSize(columns, rows);
    }

    public static void Write(Utf8JsonWriter writer, TerminalSize size)
    {
        writer.WriteStartObject();
        writer.WriteNumber("columns"u8, size.Columns);
        writer.WriteNumber("rows"u8, size.Rows);
        writer.WriteEndObject();
    }

    public static ContainerRestartPolicy ReadRestartPolicy(ref Utf8JsonReader reader)
    {
        var mode = ContainerRestartMode.No;
        int maximumRetryCount = 0;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("mode"u8)) mode = ReadEnum(ref reader, RestartModes);
            else if (reader.ValueTextEquals("maximumRetryCount"u8)) maximumRetryCount = reader.ReadInt32();
            else reader.SkipValue();
        }
        return new ContainerRestartPolicy(mode, maximumRetryCount);
    }

    public static void Write(Utf8JsonWriter writer, ContainerRestartPolicy policy)
    {
        writer.WriteStartObject();
        writer.WriteString("mode"u8, Name(policy.Mode, RestartModes));
        writer.WriteNumber("maximumRetryCount"u8, policy.MaximumRetryCount);
        writer.WriteEndObject();
    }
}

/// <summary>A container's state and config at a moment.</summary>
public sealed class ContainerInfo
{
    internal ContainerInfo(ContainerRecord record, ContainerStatus status, string? error, IReadOnlyList<NetworkInfo> networks)
    {
        Id = record.Id;
        Name = record.Name;
        Created = record.Created;
        Image = record.Image;
        ImageId = record.ImageId;
        Entrypoint = [.. record.Config.Entrypoint];
        Command = [.. record.Config.Cmd];
        Environment = [.. record.Config.Env];
        WorkingDirectory = record.Config.WorkingDir;
        User = record.Config.User;
        Hostname = record.Config.Hostname;
        Labels = new Dictionary<string, string>(record.Config.Labels);
        ExposedPorts = [.. record.Config.ExposedPorts];
        StopSignal = record.Config.StopSignal;
        StopTimeout = TimeSpan.FromSeconds(record.Config.StopTimeoutSeconds);
        OpenStdin = record.Config.OpenStdin;
        Tty = record.Config.Tty;
        ConsoleSize = record.Host.ConsoleSize;
        PortBindings = [.. record.Host.Ports];
        MemoryMiB = record.Host.MemoryMiB;
        Cpus = record.Host.Cpus;
        AutoRemove = record.Host.AutoRemove;
        RestartPolicy = record.Host.RestartPolicy ?? ContainerRestartPolicy.No;
        HealthCheck = record.Config.HealthCheck;
        Health = record.Config.HealthCheck is { IsEnabled: true } ? record.State.Health : null;
        RestartCount = record.State.RestartCount;
        ManuallyStopped = record.State.ManuallyStopped;
        Mounts = [.. record.Host.Mounts.Select(m => new ContainerMount(m.Type, m.Source, m.Target, m.ReadOnly, m.TmpfsOptions))];
        Status = status;
        ExitCode = record.State.ExitCode;
        Error = error ?? record.State.Error;
        StartedAt = record.State.StartedAt;
        FinishedAt = record.State.FinishedAt;
        Ports = status == ContainerStatus.Running ? [.. record.State.Ports] : [];
        OwnerPid = status is ContainerStatus.Running or ContainerStatus.Restarting ? record.State.OwnerPid : null;
        NetworkMode = record.Host.NetworkMode ?? NetworkService.BridgeName;
        var joined = new List<ContainerNetwork>();
        foreach (var network in networks)
        {
            if (network.Endpoints.FirstOrDefault(e => e.ContainerId == record.Id) is not { } endpoint) continue;
            IReadOnlyList<string> dnsNames = network.Name == NetworkService.BridgeName ? [] : [record.Name, .. endpoint.Aliases.Where(a => a != record.Name), record.Id[..12]];
            joined.Add(new ContainerNetwork(network.Id, network.Name, endpoint.IPAddress, network.PrefixLength, network.Gateway, endpoint.Aliases, dnsNames));
        }
        // The primary network first
        Networks = [.. joined.OrderBy(n => n.Name == NetworkMode || n.NetworkId == NetworkMode ? 0 : 1)];
    }

    public string Id { get; }
    public string ShortId => Id[..12];
    public string Name { get; }
    public DateTimeOffset Created { get; }

    /// <summary>The image as it was given.</summary>
    public string Image { get; }
    public string ImageId { get; }
    public IReadOnlyList<string> Entrypoint { get; }
    public IReadOnlyList<string> Command { get; }

    /// <summary>The main process's program and arguments.</summary>
    public IReadOnlyList<string> Args => [.. Entrypoint, .. Command];
    public IReadOnlyList<string> Environment { get; }
    public string WorkingDirectory { get; }
    public string User { get; }
    public string Hostname { get; }
    public IReadOnlyDictionary<string, string> Labels { get; }
    public IReadOnlyList<string> ExposedPorts { get; }
    public string StopSignal { get; }
    public TimeSpan StopTimeout { get; }
    public bool OpenStdin { get; }

    /// <summary>The main process runs on a terminal (see <see cref="ContainerSpec.Tty"/>).</summary>
    public bool Tty { get; }

    /// <summary>The terminal's size when the main process starts, if one was given.</summary>
    public TerminalSize? ConsoleSize { get; }
    public IReadOnlyList<PortBinding> PortBindings { get; }
    public int MemoryMiB { get; }
    public int Cpus { get; }
    public bool AutoRemove { get; }

    /// <summary>When it is started again after its main process ends.</summary>
    public ContainerRestartPolicy RestartPolicy { get; }

    /// <summary>The restarts by its restart policy since it was last started by hand.</summary>
    public int RestartCount { get; }

    /// <summary>It was stopped or killed by hand since its last start.</summary>
    public bool ManuallyStopped { get; }

    /// <summary>Its health check (the request's over the image's), if it has one; <c>NONE</c> when it was turned off.</summary>
    public ContainerHealthCheck? HealthCheck { get; }

    /// <summary>What its health checks found, once it has started with one; null without one.</summary>
    public ContainerHealth? Health { get; }
    public IReadOnlyList<ContainerMount> Mounts { get; }
    public ContainerStatus Status { get; }

    /// <summary>The main process's exit code (128 + N for signal N), once it has exited.</summary>
    public int ExitCode { get; }
    public string? Error { get; }
    public DateTimeOffset? StartedAt { get; }
    public DateTimeOffset? FinishedAt { get; }

    /// <summary>Where its ports are published, while it runs.</summary>
    public IReadOnlyList<PublishedPort> Ports { get; }

    /// <summary>The host process that runs it, while it runs (or waits to restart it).</summary>
    public int? OwnerPid { get; }

    /// <summary><c>bridge</c>, <c>none</c>, or its primary network's name.</summary>
    public string NetworkMode { get; }

    /// <summary>The networks it is on, its primary one first.</summary>
    public IReadOnlyList<ContainerNetwork> Networks { get; }
}
