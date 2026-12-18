using System.Text.Json;
using System.Text.Json.Serialization;
using Rulidot.Containers.Images;
using Rulidot.Containers.Store;

namespace Rulidot.Containers.Test;

/// <summary>
/// The store's files in one context (<see cref="StoreJson"/>) are written as their own contexts wrote them, and what
/// those wrote is read back the same: a store from before is read as it was, and one from now by a build before.
/// </summary>
public class StoreJsonTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 9, 30, 15, 123, TimeSpan.Zero);

    [Fact]
    public void ImagesAreWrittenAsTheirOwnContextWroteThem()
    {
        var file = new ImageIndexFile
        {
            Images =
            [
                new ImageRecord
                {
                    Id = "sha256:" + new string('a', 64), Manifest = "sha256:" + new string('b', 64), Indexes = ["sha256:" + new string('c', 64)],
                    RepoTags = ["alpine:3.21"], RepoDigests = ["alpine@sha256:" + new string('c', 64)], Created = "2024-01-01T00:00:00Z",
                    Architecture = "arm64", Os = "linux", Variant = "v8", Layers = ["sha256:" + new string('d', 64)], Pulled = At, LastTagTime = At,
                },
                new ImageRecord { Id = "sha256:" + new string('e', 64), Pulled = At },
            ],
            Layers = { ["sha256:" + new string('d', 64)] = new LayerRecord("application/vnd.oci.image.layer.v1.tar+gzip", 3_000_000, "sha256:" + new string('f', 64), 8_000_000) },
        };
        AssertTheSame(file, StoreJson.Default.ImageIndexFile, TheirOwnJson.Default.ImageIndexFile);
    }

    [Fact]
    public void NetworksAndVolumesAreWrittenAsTheirOwnContextsWroteThem()
    {
        var networks = new NetworkFile
        {
            Networks =
            [
                new NetworkRecord
                {
                    Id = new string('1', 64), Name = "bridge", Subnet = "172.17.0.0/16", Gateway = "172.17.0.1", Created = At,
                    Labels = { ["a"] = "b" }, Internal = true, Attachable = true, Options = { ["c"] = "d" },
                    Endpoints = [new EndpointRecord { ContainerId = new string('2', 64), IPAddress = "172.17.0.2", Aliases = ["web"] }],
                },
            ],
        };
        AssertTheSame(networks, StoreJson.Default.NetworkFile, TheirOwnJson.Default.NetworkFile);
        AssertTheSame(new VolumeRecord { Name = "data", Created = At, Labels = { ["a"] = "b" }, Anonymous = true },
            StoreJson.Default.VolumeRecord, TheirOwnJson.Default.VolumeRecord);
    }

    [Fact]
    public void ContainersAreWrittenAsTheirOwnContextWroteThem()
    {
        var record = new ContainerRecord
        {
            Id = new string('3', 64), Name = "web", Created = At, Image = "alpine:3.21", ImageId = "sha256:" + new string('a', 64),
            Config = new ContainerConfigRecord
            {
                Entrypoint = ["/bin/sh"], Cmd = ["-c", "true"], Env = ["PATH=/bin"], WorkingDir = "/w", User = "1000", Hostname = "h",
                Labels = { ["a"] = "b" }, ExposedPorts = ["80/tcp"], StopSignal = "SIGINT", StopTimeoutSeconds = 3, OpenStdin = true, Tty = true,
                HealthCheck = new ContainerHealthCheck { Test = ["CMD", "true"], Interval = TimeSpan.FromSeconds(2), Timeout = TimeSpan.FromSeconds(1), Retries = 4 },
                Shell = ["/bin/ash", "-c"],
            },
            Host = new ContainerHostRecord
            {
                Ports = [new PortBinding(80, 8080, "127.0.0.1")], ExtraHosts = ["h:1.2.3.4"], MemoryMiB = 512, Cpus = 2, AutoRemove = true,
                Mounts = [new MountRecord { Type = ContainerMountType.Volume, Source = "data", Target = "/data", ReadOnly = true, Anonymous = true }],
                NetworkMode = "bridge", ConsoleSize = new TerminalSize(80, 24), RestartPolicy = new ContainerRestartPolicy(ContainerRestartMode.OnFailure, 3),
            },
            State = new ContainerStateRecord
            {
                Status = ContainerStatus.Exited, ExitCode = 1, Error = "e", StartedAt = At, FinishedAt = At, RestartCount = 2, ManuallyStopped = true,
                Health = new ContainerHealth(ContainerHealthStatus.Unhealthy, 3, [new ContainerHealthProbe(At, At, 1, "no")])
                {
                    Changes = [new ContainerHealthChange(1, ContainerHealthStatus.Unhealthy, At)],
                },
                OwnerPid = 42, OwnerStart = 7, Ports = [new PublishedPort(80, "tcp", "127.0.0.1", 8080)], Socket = "/run/x.sock",
            },
        };
        AssertTheSame(record, StoreJson.Default.ContainerRecord, ContainersOwnJson.Default.ContainerRecord);
        AssertTheSame(new ContainerNamesFile { Names = { ["web"] = record.Id } }, StoreJson.Default.ContainerNamesFile, ContainersOwnJson.Default.ContainerNamesFile);
    }

    private static void AssertTheSame<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> now, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> before)
    {
        string written = JsonSerializer.Serialize(value, now);
        Assert.Equal(JsonSerializer.Serialize(value, before), written);
        // And each reads what the other wrote
        Assert.Equal(written, JsonSerializer.Serialize(JsonSerializer.Deserialize(written, before)!, now));
        Assert.Equal(written, JsonSerializer.Serialize(JsonSerializer.Deserialize(written, now)!, before));
    }
}

// The contexts the store's files had before StoreJson, with their options
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(ImageIndexFile))]
[JsonSerializable(typeof(NetworkFile))]
[JsonSerializable(typeof(VolumeRecord))]
internal sealed partial class TheirOwnJson : JsonSerializerContext;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true,
    UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ContainerRecord))]
[JsonSerializable(typeof(ContainerNamesFile))]
internal sealed partial class ContainersOwnJson : JsonSerializerContext;
