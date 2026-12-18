using System.Text.Json;
using System.Text.Json.Serialization;
using Rulidot.Host;

namespace Rulidot.Containers.Images;

/// <summary>The media types of the OCI image spec and Docker's image manifest v2, schema 2.</summary>
public static class MediaTypes
{
    public const string OciIndex = "application/vnd.oci.image.index.v1+json";
    public const string OciManifest = "application/vnd.oci.image.manifest.v1+json";
    public const string OciConfig = "application/vnd.oci.image.config.v1+json";
    public const string OciLayer = "application/vnd.oci.image.layer.v1.tar";
    public const string OciLayerGzip = "application/vnd.oci.image.layer.v1.tar+gzip";
    public const string OciLayerZstd = "application/vnd.oci.image.layer.v1.tar+zstd";
    public const string DockerManifestList = "application/vnd.docker.distribution.manifest.list.v2+json";
    public const string DockerManifest = "application/vnd.docker.distribution.manifest.v2+json";
    public const string DockerConfig = "application/vnd.docker.container.image.v1+json";
    public const string DockerLayer = "application/vnd.docker.image.rootfs.diff.tar";
    public const string DockerLayerGzip = "application/vnd.docker.image.rootfs.diff.tar.gzip";
    public const string DockerLayerZstd = "application/vnd.docker.image.rootfs.diff.tar.zstd";
    public const string DockerForeignLayer = "application/vnd.docker.image.rootfs.foreign.diff.tar.gzip";
    public const string DockerManifestV1 = "application/vnd.docker.distribution.manifest.v1+json";
    public const string DockerManifestV1Signed = "application/vnd.docker.distribution.manifest.v1+prettyjws";

    /// <summary>What a manifest request accepts: indexes first, then manifests.</summary>
    internal static readonly string[] ManifestAccept = [OciIndex, DockerManifestList, OciManifest, DockerManifest];

    public static bool IsIndex(string? mediaType) => mediaType is OciIndex or DockerManifestList;

    public static bool IsManifest(string? mediaType) => mediaType is OciManifest or DockerManifest;

    public static bool IsSchema1(string? mediaType) => mediaType is DockerManifestV1 or DockerManifestV1Signed;

    /// <summary>Whether a layer of this media type can be unpacked (a tar, plain, gzip or zstd).</summary>
    public static bool IsSupportedLayer(string? mediaType)
        => mediaType is OciLayer or OciLayerGzip or OciLayerZstd or DockerLayer or DockerLayerGzip or DockerLayerZstd;

    /// <summary>Non-distributable (foreign) layers, which only Windows images have; they are not pulled.</summary>
    public static bool IsForeignLayer(string? mediaType)
        => mediaType == DockerForeignLayer || mediaType?.StartsWith("application/vnd.oci.image.layer.nondistributable.", StringComparison.Ordinal) == true;
}

/// <summary>An OCI content descriptor: what a manifest or an index points to.</summary>
public sealed record Descriptor
{
    [JsonPropertyName("mediaType")] public string? MediaType { get; init; }
    [JsonPropertyName("digest")] public string Digest { get; init; } = "";
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("urls")] public IReadOnlyList<string>? Urls { get; init; }
    [JsonPropertyName("annotations")] public IReadOnlyDictionary<string, string>? Annotations { get; init; }
    [JsonPropertyName("platform")] public Platform? Platform { get; init; }
    [JsonPropertyName("artifactType")] public string? ArtifactType { get; init; }
}

/// <summary>The platform an image runs on, as an index names it.</summary>
public sealed record Platform
{
    [JsonPropertyName("architecture")] public string Architecture { get; init; } = "";
    [JsonPropertyName("os")] public string Os { get; init; } = "";
    [JsonPropertyName("variant")] public string? Variant { get; init; }
    [JsonPropertyName("os.version")] public string? OsVersion { get; init; }

    public override string ToString() => Variant is { Length: > 0 } ? $"{Os}/{Architecture}/{Variant}" : $"{Os}/{Architecture}";
}

/// <summary>An image index (OCI) or manifest list (Docker): a manifest per platform.</summary>
public sealed record ImageIndex
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
    [JsonPropertyName("mediaType")] public string? MediaType { get; init; }
    [JsonPropertyName("manifests")] public IReadOnlyList<Descriptor> Manifests { get; init; } = [];
}

/// <summary>An image manifest: the image's config and its layers, bottom first.</summary>
public sealed record ImageManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
    [JsonPropertyName("mediaType")] public string? MediaType { get; init; }
    [JsonPropertyName("config")] public Descriptor? Config { get; init; }
    [JsonPropertyName("layers")] public IReadOnlyList<Descriptor> Layers { get; init; } = [];
}

/// <summary>An image's configuration file (its ID is this file's digest).</summary>
public sealed record ImageConfigFile
{
    [JsonPropertyName("created")] public string? Created { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("architecture")] public string Architecture { get; init; } = "";
    [JsonPropertyName("os")] public string Os { get; init; } = "";
    [JsonPropertyName("variant")] public string? Variant { get; init; }
    [JsonPropertyName("os.version")] public string? OsVersion { get; init; }
    [JsonPropertyName("config")] public ContainerConfig? Config { get; init; }
    [JsonPropertyName("rootfs")] public RootFs? RootFs { get; init; }
    [JsonPropertyName("history")] public IReadOnlyList<HistoryEntry>? History { get; init; }

    /// <summary>When the image was built, if its config says (RFC 3339, nanoseconds and all).</summary>
    [JsonIgnore]
    public DateTimeOffset? CreatedTime => ParseTime(Created);

    internal static DateTimeOffset? ParseTime(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        // .NET parses at most 7 fraction digits; Go writes up to 9
        int dot = value.IndexOf('.');
        if (dot > 0)
        {
            int end = dot + 1;
            while (end < value.Length && char.IsAsciiDigit(value[end])) end++;
            if (end - dot - 1 > 7) value = string.Concat(value.AsSpan(0, dot + 8), value.AsSpan(end));
        }
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var time) && time.Year > 1 ? time : null;
    }
}

/// <summary>What a container made from the image starts with (the config's <c>config</c>, in Docker's names).</summary>
public sealed record ContainerConfig
{
    [JsonPropertyName("User")] public string? User { get; init; }
    [JsonPropertyName("ExposedPorts")] public IReadOnlyDictionary<string, EmptyObject>? ExposedPorts { get; init; }
    [JsonPropertyName("Env")] public IReadOnlyList<string>? Env { get; init; }
    [JsonPropertyName("Entrypoint")] public IReadOnlyList<string>? Entrypoint { get; init; }
    [JsonPropertyName("Cmd")] public IReadOnlyList<string>? Cmd { get; init; }
    [JsonPropertyName("Volumes")] public IReadOnlyDictionary<string, EmptyObject>? Volumes { get; init; }
    [JsonPropertyName("WorkingDir")] public string? WorkingDir { get; init; }
    [JsonPropertyName("Labels")] public IReadOnlyDictionary<string, string>? Labels { get; init; }
    [JsonPropertyName("StopSignal")] public string? StopSignal { get; init; }
    [JsonPropertyName("ArgsEscaped")] public bool? ArgsEscaped { get; init; }
    [JsonPropertyName("Healthcheck")] public HealthConfig? Healthcheck { get; init; }
    [JsonPropertyName("OnBuild")] public IReadOnlyList<string>? OnBuild { get; init; }
    [JsonPropertyName("Shell")] public IReadOnlyList<string>? Shell { get; init; }
}

/// <summary>A health check (Docker's extension of the image config); durations in nanoseconds.</summary>
public sealed record HealthConfig
{
    [JsonPropertyName("Test")] public IReadOnlyList<string>? Test { get; init; }
    [JsonPropertyName("Interval")] public long? Interval { get; init; }
    [JsonPropertyName("Timeout")] public long? Timeout { get; init; }
    [JsonPropertyName("StartPeriod")] public long? StartPeriod { get; init; }
    [JsonPropertyName("StartInterval")] public long? StartInterval { get; init; }
    [JsonPropertyName("Retries")] public int? Retries { get; init; }
}

public sealed record RootFs
{
    [JsonPropertyName("type")] public string Type { get; init; } = "layers";
    [JsonPropertyName("diff_ids")] public IReadOnlyList<string> DiffIds { get; init; } = [];
}

public sealed record HistoryEntry
{
    [JsonPropertyName("created")] public string? Created { get; init; }
    [JsonPropertyName("created_by")] public string? CreatedBy { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("empty_layer")] public bool? EmptyLayer { get; init; }

    /// <summary>When the step ran, if the entry says.</summary>
    [JsonIgnore]
    public DateTimeOffset? CreatedTime => ImageConfigFile.ParseTime(Created);
}

/// <summary>The <c>{}</c> of a set in JSON (exposed ports, volumes).</summary>
public sealed class EmptyObject
{
    public static readonly EmptyObject Instance = new();
}

/// <summary>
/// An image's JSON as registries and builders write it (an index, a manifest, a config), read with
/// <see cref="Utf8JsonReader"/> into the types above: the names of their properties as their attributes say, in that
/// case only; comments and trailing commas passed over; what is not known skipped.
/// </summary>
internal static class OciJson
{
    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Reads a manifest, index or config, saying which when it is not valid JSON of that shape.</summary>
    public static T Parse<T>(byte[] json, JsonValueReader<T> read, string what) where T : class
    {
        try
        {
            return Utf8Json.Parse(json, (ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Null ? null : read(ref reader), Options)
                ?? throw new InvalidDataException($"the {what} is empty");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"the {what} is not valid: {e.Message}", e);
        }
    }

    public static ImageIndex ReadImageIndex(ref Utf8JsonReader reader)
    {
        int schemaVersion = 0;
        string? mediaType = null;
        IReadOnlyList<Descriptor> manifests = [];
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("schemaVersion"u8)) schemaVersion = reader.ReadInt32();
            else if (reader.ValueTextEquals("mediaType"u8)) mediaType = reader.ReadString();
            else if (reader.ValueTextEquals("manifests"u8)) manifests = reader.ReadList(ReadDescriptor) ?? [];
            else reader.SkipValue();
        }
        return new ImageIndex { SchemaVersion = schemaVersion, MediaType = mediaType, Manifests = manifests };
    }

    public static ImageManifest ReadImageManifest(ref Utf8JsonReader reader)
    {
        int schemaVersion = 0;
        string? mediaType = null;
        Descriptor? config = null;
        IReadOnlyList<Descriptor> layers = [];
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("schemaVersion"u8)) schemaVersion = reader.ReadInt32();
            else if (reader.ValueTextEquals("mediaType"u8)) mediaType = reader.ReadString();
            else if (reader.ValueTextEquals("config"u8)) config = reader.ReadObject(ReadDescriptor);
            else if (reader.ValueTextEquals("layers"u8)) layers = reader.ReadList(ReadDescriptor) ?? [];
            else reader.SkipValue();
        }
        return new ImageManifest { SchemaVersion = schemaVersion, MediaType = mediaType, Config = config, Layers = layers };
    }

    public static ImageConfigFile ReadImageConfig(ref Utf8JsonReader reader)
    {
        string? created = null, author = null, variant = null, osVersion = null;
        string architecture = "", os = "";
        ContainerConfig? config = null;
        RootFs? rootFs = null;
        IReadOnlyList<HistoryEntry>? history = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("created"u8)) created = reader.ReadString();
            else if (reader.ValueTextEquals("author"u8)) author = reader.ReadString();
            else if (reader.ValueTextEquals("architecture"u8)) architecture = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("os"u8)) os = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("variant"u8)) variant = reader.ReadString();
            else if (reader.ValueTextEquals("os.version"u8)) osVersion = reader.ReadString();
            else if (reader.ValueTextEquals("config"u8)) config = reader.ReadObject(ReadContainerConfig);
            else if (reader.ValueTextEquals("rootfs"u8)) rootFs = reader.ReadObject(ReadRootFs);
            else if (reader.ValueTextEquals("history"u8)) history = reader.ReadList(ReadHistoryEntry);
            else reader.SkipValue();
        }
        return new ImageConfigFile
        {
            Created = created, Author = author, Architecture = architecture, Os = os, Variant = variant, OsVersion = osVersion,
            Config = config, RootFs = rootFs, History = history,
        };
    }

    private static Descriptor ReadDescriptor(ref Utf8JsonReader reader)
    {
        string? mediaType = null, artifactType = null;
        string digest = "";
        long size = 0;
        IReadOnlyList<string>? urls = null;
        IReadOnlyDictionary<string, string>? annotations = null;
        Platform? platform = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("mediaType"u8)) mediaType = reader.ReadString();
            else if (reader.ValueTextEquals("digest"u8)) digest = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("size"u8)) size = reader.ReadInt64();
            else if (reader.ValueTextEquals("urls"u8)) urls = reader.ReadStrings();
            else if (reader.ValueTextEquals("annotations"u8)) annotations = reader.ReadStringDictionary();
            else if (reader.ValueTextEquals("platform"u8)) platform = reader.ReadObject(ReadPlatform);
            else if (reader.ValueTextEquals("artifactType"u8)) artifactType = reader.ReadString();
            else reader.SkipValue();
        }
        return new Descriptor { MediaType = mediaType, Digest = digest, Size = size, Urls = urls, Annotations = annotations, Platform = platform, ArtifactType = artifactType };
    }

    private static Platform ReadPlatform(ref Utf8JsonReader reader)
    {
        string architecture = "", os = "";
        string? variant = null, osVersion = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("architecture"u8)) architecture = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("os"u8)) os = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("variant"u8)) variant = reader.ReadString();
            else if (reader.ValueTextEquals("os.version"u8)) osVersion = reader.ReadString();
            else reader.SkipValue();
        }
        return new Platform { Architecture = architecture, Os = os, Variant = variant, OsVersion = osVersion };
    }

    private static ContainerConfig ReadContainerConfig(ref Utf8JsonReader reader)
    {
        string? user = null, workingDir = null, stopSignal = null;
        IReadOnlyDictionary<string, EmptyObject>? exposedPorts = null, volumes = null;
        IReadOnlyList<string>? env = null, entrypoint = null, cmd = null, onBuild = null, shell = null;
        IReadOnlyDictionary<string, string>? labels = null;
        bool? argsEscaped = null;
        HealthConfig? healthcheck = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("User"u8)) user = reader.ReadString();
            else if (reader.ValueTextEquals("ExposedPorts"u8)) exposedPorts = reader.ReadDictionary(ReadEmptyObject);
            else if (reader.ValueTextEquals("Env"u8)) env = reader.ReadStrings();
            else if (reader.ValueTextEquals("Entrypoint"u8)) entrypoint = reader.ReadStrings();
            else if (reader.ValueTextEquals("Cmd"u8)) cmd = reader.ReadStrings();
            else if (reader.ValueTextEquals("Volumes"u8)) volumes = reader.ReadDictionary(ReadEmptyObject);
            else if (reader.ValueTextEquals("WorkingDir"u8)) workingDir = reader.ReadString();
            else if (reader.ValueTextEquals("Labels"u8)) labels = reader.ReadStringDictionary();
            else if (reader.ValueTextEquals("StopSignal"u8)) stopSignal = reader.ReadString();
            else if (reader.ValueTextEquals("ArgsEscaped"u8)) argsEscaped = reader.ReadBooleanOrNull();
            else if (reader.ValueTextEquals("Healthcheck"u8)) healthcheck = reader.ReadObject(ReadHealthConfig);
            else if (reader.ValueTextEquals("OnBuild"u8)) onBuild = reader.ReadStrings();
            else if (reader.ValueTextEquals("Shell"u8)) shell = reader.ReadStrings();
            else reader.SkipValue();
        }
        return new ContainerConfig
        {
            User = user, ExposedPorts = exposedPorts, Env = env, Entrypoint = entrypoint, Cmd = cmd, Volumes = volumes, WorkingDir = workingDir,
            Labels = labels, StopSignal = stopSignal, ArgsEscaped = argsEscaped, Healthcheck = healthcheck, OnBuild = onBuild, Shell = shell,
        };
    }

    // The {} of a set: whatever it holds
    private static EmptyObject ReadEmptyObject(ref Utf8JsonReader reader)
    {
        reader.Skip();
        return EmptyObject.Instance;
    }

    private static HealthConfig ReadHealthConfig(ref Utf8JsonReader reader)
    {
        IReadOnlyList<string>? test = null;
        long? interval = null, timeout = null, startPeriod = null, startInterval = null;
        int? retries = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("Test"u8)) test = reader.ReadStrings();
            else if (reader.ValueTextEquals("Interval"u8)) interval = reader.ReadInt64OrNull();
            else if (reader.ValueTextEquals("Timeout"u8)) timeout = reader.ReadInt64OrNull();
            else if (reader.ValueTextEquals("StartPeriod"u8)) startPeriod = reader.ReadInt64OrNull();
            else if (reader.ValueTextEquals("StartInterval"u8)) startInterval = reader.ReadInt64OrNull();
            else if (reader.ValueTextEquals("Retries"u8)) retries = reader.ReadInt32OrNull();
            else reader.SkipValue();
        }
        return new HealthConfig { Test = test, Interval = interval, Timeout = timeout, StartPeriod = startPeriod, StartInterval = startInterval, Retries = retries };
    }

    private static RootFs ReadRootFs(ref Utf8JsonReader reader)
    {
        string type = "layers";
        IReadOnlyList<string> diffIds = [];
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("type"u8)) type = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("diff_ids"u8)) diffIds = reader.ReadStrings() ?? [];
            else reader.SkipValue();
        }
        return new RootFs { Type = type, DiffIds = diffIds };
    }

    private static HistoryEntry ReadHistoryEntry(ref Utf8JsonReader reader)
    {
        string? created = null, createdBy = null, author = null, comment = null;
        bool? emptyLayer = null;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("created"u8)) created = reader.ReadString();
            else if (reader.ValueTextEquals("created_by"u8)) createdBy = reader.ReadString();
            else if (reader.ValueTextEquals("author"u8)) author = reader.ReadString();
            else if (reader.ValueTextEquals("comment"u8)) comment = reader.ReadString();
            else if (reader.ValueTextEquals("empty_layer"u8)) emptyLayer = reader.ReadBooleanOrNull();
            else reader.SkipValue();
        }
        return new HistoryEntry { Created = created, CreatedBy = createdBy, Author = author, Comment = comment, EmptyLayer = emptyLayer };
    }
}
