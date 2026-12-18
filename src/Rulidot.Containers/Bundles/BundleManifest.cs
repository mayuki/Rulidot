using System.Text.Json;
using System.Text.Json.Serialization;
using Rulidot.Containers.Images;

namespace Rulidot.Containers.Bundles;

/// <summary>
/// What a bundle holds and how it runs: the image (its config as pulled, its layers' places in the file) and the
/// options of <c>rulic run</c> it was made with, kept as they were written and read when it runs (a bundle is
/// <c>rulic run</c>, deferred: docs/bundles.md).
/// </summary>
public sealed record BundleManifest
{
    /// <summary>The format's number (<see cref="BundleFile.Format"/>).</summary>
    [JsonPropertyName("format")] public int Format { get; init; } = BundleFile.Format;

    /// <summary>The bundle's name: its messages', its hostname's, its data directory's.</summary>
    [JsonPropertyName("name")] public required string Name { get; init; }

    /// <summary>When it was made.</summary>
    [JsonPropertyName("created")] public DateTimeOffset Created { get; init; }

    /// <summary>The Rulidot that made it (rulic's version).</summary>
    [JsonPropertyName("rulidot")] public string? Rulidot { get; init; }

    /// <summary>The image.</summary>
    [JsonPropertyName("image")] public required BundleImage Image { get; init; }

    /// <summary>The image's layers' erofs images in the file, lowest first, laid out as a disk of layers is (each at a multiple of 4 KiB from the first).</summary>
    [JsonPropertyName("layers")] public IReadOnlyList<BundleSection> Layers { get; init; } = [];

    /// <summary>The options of <c>rulic run</c> it was made with, as they were written (<c>["--publish", "8080:80"]</c>).</summary>
    [JsonPropertyName("options")] public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>The command it runs when it is given no arguments; null: the image's.</summary>
    [JsonPropertyName("command")] public IReadOnlyList<string>? Command { get; init; }

    /// <summary>What a run may change of the options.</summary>
    [JsonPropertyName("runtimeOptions")] public BundleRuntimeOptions RuntimeOptions { get; init; } = BundleRuntimeOptions.All;

    /// <summary>Where its volumes are kept: <c>user</c> (the user's data directory), <c>exe</c> (beside the executable) or a path (from the executable's directory).</summary>
    [JsonPropertyName("dataDirectory")] public string DataDirectory { get; init; } = "user";
}

/// <summary>The image of a bundle, as it was pulled.</summary>
public sealed record BundleImage
{
    /// <summary>The reference it was bundled by (<c>docker.io/library/nginx:alpine</c>).</summary>
    [JsonPropertyName("reference")] public required string Reference { get; init; }

    /// <summary>Its ID (its config's digest).</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>The digests it was pulled by.</summary>
    [JsonPropertyName("repoDigests")] public IReadOnlyList<string> RepoDigests { get; init; } = [];

    /// <summary>When it was built, if it says.</summary>
    [JsonPropertyName("created")] public DateTimeOffset? Created { get; init; }

    /// <summary>When it was pulled.</summary>
    [JsonPropertyName("pulled")] public DateTimeOffset Pulled { get; init; }

    /// <summary>What a container of it starts with.</summary>
    [JsonPropertyName("config")] public ContainerConfig Config { get; init; } = new();
}

/// <summary>A stretch of the bundle's file.</summary>
/// <param name="Offset">Where it starts, from the file's start.</param>
/// <param name="Length">Its length.</param>
/// <param name="Sha256">Its SHA-256, hexadecimal.</param>
public sealed record BundleSection(
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("length")] long Length,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>What a run of a bundle may change of the options it was made with (docs/bundles.md, Arguments).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BundleRuntimeOptions>))]
public enum BundleRuntimeOptions
{
    /// <summary>The environment (<c>RULIDOT_BUNDLE_OPTIONS</c>) and the command line (<c>--rulidot ... --</c> as the first arguments).</summary>
    [JsonStringEnumMemberName("all")] All,

    /// <summary>The environment only: every argument is the container's.</summary>
    [JsonStringEnumMemberName("env")] Env,

    /// <summary>Nothing: the bundle runs as it was made.</summary>
    [JsonStringEnumMemberName("none")] None,
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BundleManifest))]
internal sealed partial class BundleJson : JsonSerializerContext
{
    public static BundleManifest Parse(ReadOnlySpan<byte> json)
    {
        var manifest = JsonSerializer.Deserialize(json, Default.BundleManifest) ?? throw new InvalidDataException("the bundle's manifest is empty");
        if (manifest.Format != BundleFile.Format)
            throw new InvalidDataException($"the bundle's format is {manifest.Format}, which this Rulidot does not read (it reads {BundleFile.Format})");
        return manifest;
    }
}
