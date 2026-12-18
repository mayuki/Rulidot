using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rulidot.Containers.Images;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Sandboxes;
using Rulidot.Host;

namespace Rulidot.Containers.Test;

/// <summary>
/// The JSON that the containers' code reads and writes with Utf8JsonReader and Utf8JsonWriter (<see cref="Utf8Json"/>):
/// the store's files and the helper's messages written as System.Text.Json's serializer wrote them (the documents
/// below are what it wrote for these values, before the code took its place), and read back as they were; images'
/// manifests and configs, and the registries' JSON, read as the serializer read them.
/// </summary>
public class JsonFormatTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 9, 30, 15, 123, TimeSpan.Zero);
    private static readonly DateTimeOffset At9 = new DateTimeOffset(2026, 12, 18, 18, 30, 15, 123, TimeSpan.FromHours(9)).AddTicks(4567);
    private const string Odd = "<a href='x'>&+\"\\ 日本\u0001";

    [Fact]
    public void TheStoresFilesAreWrittenAsTheSerializerWroteThem()
    {
        AssertWrittenAndReadBack(Images, new ImageIndexFile
        {
            Images =
            [
                new ImageRecord
                {
                    Id = "sha256:" + new string('a', 64), Manifest = "sha256:" + new string('b', 64), Indexes = ["sha256:" + new string('c', 64)],
                    RepoTags = ["alpine:3.21"], RepoDigests = ["alpine@sha256:" + new string('c', 64)], Created = "2024-01-01T00:00:00Z",
                    Architecture = "arm64", Os = "linux", Variant = "v8", Layers = ["sha256:" + new string('d', 64)], Pulled = At, LastTagTime = At9,
                },
                new ImageRecord { Id = "sha256:" + new string('e', 64), Pulled = At },
            ],
            Layers = { ["sha256:" + new string('d', 64)] = new LayerRecord("application/vnd.oci.image.layer.v1.tar+gzip", 3_000_000_000, "sha256:" + new string('f', 64), 8_000_000) },
        });
        AssertWrittenAndReadBack(ImagesEmpty, new ImageIndexFile());
        AssertWrittenAndReadBack(Networks, new NetworkFile
        {
            Networks =
            [
                new NetworkRecord
                {
                    Id = new string('1', 64), Name = "bridge", Subnet = "172.17.0.0/16", Gateway = "172.17.0.1", Created = At,
                    Labels = { ["a"] = Odd }, Internal = true, Attachable = true, Options = { ["c"] = "d" },
                    Endpoints = [new EndpointRecord { ContainerId = new string('2', 64), IPAddress = "172.17.0.2", Aliases = ["web"] }],
                },
                new NetworkRecord { Id = new string('3', 64), Name = "plain", Created = At },
            ],
        });
        AssertWrittenAndReadBack(Volume, new VolumeRecord { Name = "data", Created = At, Labels = { [Odd] = "b" }, Anonymous = true });
        AssertWrittenAndReadBack(VolumePlain, new VolumeRecord { Name = "data", Created = At });
        AssertWrittenAndReadBack(Names, new ContainerNamesFile { Names = { ["web"] = new string('3', 64), [Odd] = "x" } });
        AssertWrittenAndReadBack(ContainerNew, new ContainerRecord());
        AssertWrittenAndReadBack(Container, new ContainerRecord
        {
            Id = new string('3', 64), Name = "web", Created = At, Image = "alpine:3.21", ImageId = "sha256:" + new string('a', 64),
            Config = new ContainerConfigRecord
            {
                Entrypoint = ["/bin/sh"], Cmd = ["-c", "true"], Env = ["PATH=/bin", Odd], WorkingDir = "/w", User = "1000", Hostname = "h",
                Labels = { ["a"] = "b" }, ExposedPorts = ["80/tcp"], StopSignal = "SIGINT", StopTimeoutSeconds = 3, OpenStdin = true, Tty = true,
                HealthCheck = new ContainerHealthCheck
                {
                    Test = ["CMD", "true"], Interval = TimeSpan.FromSeconds(2), Timeout = TimeSpan.FromMilliseconds(1500),
                    StartPeriod = TimeSpan.FromDays(1.5), StartInterval = TimeSpan.FromTicks(1), Retries = 4,
                },
                Shell = ["/bin/ash", "-c"],
            },
            Host = new ContainerHostRecord
            {
                Ports = [new PortBinding(80, 8080, "127.0.0.1"), new PortBinding(53, Protocol: "udp")], ExtraHosts = ["h:1.2.3.4"], MemoryMiB = 512, Cpus = 2, AutoRemove = true,
                Mounts =
                [
                    new MountRecord { Type = ContainerMountType.Volume, Source = "data", Target = "/data", ReadOnly = true, TmpfsOptions = "size=1m", Anonymous = true },
                    new MountRecord { Type = ContainerMountType.Tmpfs, Target = "/tmp" },
                    new MountRecord { Type = ContainerMountType.Bind, Source = "/h", Target = "/b" },
                ],
                NetworkMode = "bridge", ConsoleSize = new TerminalSize(80, 24), RestartPolicy = new ContainerRestartPolicy(ContainerRestartMode.OnFailure, 3),
            },
            State = new ContainerStateRecord
            {
                Status = ContainerStatus.Exited, ExitCode = 1, Error = "e", StartedAt = At, FinishedAt = At9, RestartCount = 2, ManuallyStopped = true,
                Health = new ContainerHealth(ContainerHealthStatus.Unhealthy, 3, [new ContainerHealthProbe(At, At9, 1, Odd)])
                {
                    Changes = [new ContainerHealthChange(1, ContainerHealthStatus.Starting, At), new ContainerHealthChange(2, ContainerHealthStatus.Unhealthy, At9)],
                },
                OwnerPid = 42, OwnerStart = 7_000_000_000_000, Ports = [new PublishedPort(80, "tcp", "127.0.0.1", 8080)], Socket = "/run/x.sock",
            },
        });
    }

    [Theory]
    [InlineData(ContainerStatus.Created, "Created")]
    [InlineData(ContainerStatus.Running, "Running")]
    [InlineData(ContainerStatus.Exited, "Exited")]
    [InlineData(ContainerStatus.Restarting, "Restarting")]
    public void EveryStatusIsWrittenByItsName(ContainerStatus status, string name)
    {
        string json = Write(new ContainerRecord { State = new() { Status = status } });
        Assert.Contains($"\"status\": \"{name}\"", json);
        Assert.Equal(status, Read<ContainerRecord>(json).State.Status);
    }

    [Fact]
    public void EveryMemberOfTheOtherEnumerationsIsWrittenByItsName()
    {
        foreach (var (mode, name) in new[] { (ContainerRestartMode.No, "No"), (ContainerRestartMode.Always, "Always"), (ContainerRestartMode.OnFailure, "OnFailure"), (ContainerRestartMode.UnlessStopped, "UnlessStopped") })
        {
            string json = Write(new ContainerRecord { Host = new() { RestartPolicy = new(mode) } });
            Assert.Contains($"\"mode\": \"{name}\"", json);
            Assert.Equal(mode, Read<ContainerRecord>(json).Host.RestartPolicy!.Mode);
        }
        foreach (var (type, name) in new[] { (ContainerMountType.Bind, "Bind"), (ContainerMountType.Volume, "Volume"), (ContainerMountType.Tmpfs, "Tmpfs") })
        {
            string json = Write(new ContainerRecord { Host = new() { Mounts = [new() { Type = type }] } });
            Assert.Contains($"\"type\": \"{name}\"", json);
            Assert.Equal(type, Read<ContainerRecord>(json).Host.Mounts[0].Type);
        }
        foreach (var (status, name) in new[] { (ContainerHealthStatus.Starting, "Starting"), (ContainerHealthStatus.Healthy, "Healthy"), (ContainerHealthStatus.Unhealthy, "Unhealthy") })
        {
            string json = Write(new ContainerRecord { State = new() { Health = new(status, 0, []) } });
            Assert.Contains($"\"status\": \"{name}\"", json);
            Assert.Equal(status, Read<ContainerRecord>(json).State.Health!.Status);
        }
    }

    [Fact]
    public void TheHelpersMessagesAreWrittenAsTheSerializerWroteThem()
    {
        AssertWrittenAndReadBack(Request, new HelperRequest
        {
            Op = "exec", Port = 1, SourceAddress = "10.0.0.1", SourcePort = 2, Signal = "SIGTERM", TimeoutSeconds = 2.5, Stdin = true,
            Command = ["sh", "-c", Odd], Environment = new() { ["A"] = "1" }, WorkingDirectory = "/", User = "root", Tty = true, Columns = 80, Rows = 24,
        }, indented: false);
        AssertWrittenAndReadBack(RequestStart, new HelperRequest { Op = "start" }, indented: false);
        AssertWrittenAndReadBack(RequestZeroTimeout, new HelperRequest { Op = "stop", TimeoutSeconds = 0, Command = [], Environment = [] }, indented: false);
        AssertWrittenAndReadBack(Response, new HelperResponse { Ok = true, Kind = "conflict", Error = Odd, Progress = "copy", Loaded = 5, Total = 10 }, indented: false);
        AssertWrittenAndReadBack(ResponseSuccess, HelperResponse.Success, indented: false);
        AssertWrittenAndReadBack(ResponseZeroTotal, new HelperResponse { Total = 0 }, indented: false);
        AssertWrittenAndReadBack(Exit, new HelperExit { ExitCode = 137, Signal = "SIGKILL" }, indented: false);
        AssertWrittenAndReadBack(ExitZero, new HelperExit(), indented: false);
    }

    [Fact]
    public void WhatTheSerializerReadIsReadAsItWas()
    {
        // A byte order mark, properties not known (of every kind, nested), null where a list or a string can be,
        // enumerations by number and in other cases, and white space
        string json = "\uFEFF" + """
            {
              "id": "x", "future": { "a": [1, {"b": null}], "c": "d" }, "more": [[], {}],
              "config": { "env": null, "labels": null, "user": null, "healthCheck": null, "unknown": 3.5 },
              "host": { "mounts": [ { "type": 2, "target": "/t" }, { "type": "bInD", "target": "/b" } ], "consoleSize": null },
              "state": { "status": 1, "health": { "status": "healthy", "failingStreak": 0, "log": [] } }
            }
            """;
        var record = Read<ContainerRecord>(json);
        Assert.Equal("x", record.Id);
        Assert.Empty(record.Config.Env);
        Assert.Empty(record.Config.Labels);
        Assert.Equal("", record.Config.User);
        Assert.Null(record.Config.HealthCheck);
        Assert.Equal([ContainerMountType.Tmpfs, ContainerMountType.Bind], record.Host.Mounts.Select(m => m.Type));
        Assert.Null(record.Host.ConsoleSize);
        Assert.Equal(ContainerStatus.Running, record.State.Status);
        Assert.Equal(ContainerHealthStatus.Healthy, record.State.Health!.Status);
        Assert.Null(Utf8Json.Parse<ContainerRecord>("null"u8));
    }

    [Theory]
    [InlineData("""{"id": 1}""")]
    [InlineData("""{"created": "yesterday"}""")]
    [InlineData("""{"host": {"cpus": "2"}}""")]
    [InlineData("""{"host": {"cpus": 2.5}}""")]
    [InlineData("""{"state": {"status": "Sleeping"}}""")]
    [InlineData("""{"config": {"env": "PATH=/bin"}}""")]
    [InlineData("""{"config": {"healthCheck": {"interval": "2s"}}}""")]
    [InlineData("""{"id": "x"} {}""")]
    [InlineData("{\"id\": \"x\"")]
    [InlineData("")]
    public void WhatIsNotOfItsTypeIsAJsonException(string json)
        => Assert.ThrowsAny<JsonException>(() => Read<ContainerRecord>(json));

    [Fact]
    public void AnImagesJsonIsReadAsTheSerializerReadIt()
    {
        // As registries and builders write them: other properties, comments, trailing commas
        byte[] index = Encoding.UTF8.GetBytes("""
            { "schemaVersion": 2, "mediaType": "application/vnd.oci.image.index.v1+json", // an index
              "manifests": [
                { "mediaType": "application/vnd.oci.image.manifest.v1+json", "digest": "sha256:1", "size": 1234,
                  "platform": { "architecture": "arm64", "os": "linux", "variant": "v8", "os.version": "1", "os.features": ["x"] },
                  "annotations": { "a": "b" }, "urls": ["https://x"], "artifactType": "t", "data": "AAAA" },
                { "digest": "sha256:2", "size": 9007199254740993, "platform": { "architecture": "amd64", "os": "linux" }, },
              ],
              "annotations": { "org.opencontainers.image.created": "now" } }
            """);
        AssertReadAsTheSerializer(index, OciJson.ReadImageIndex, OciOracle.Default.ImageIndex);
        byte[] manifest = Encoding.UTF8.GetBytes("""
            { "schemaVersion": 2, "mediaType": "application/vnd.oci.image.manifest.v1+json",
              "config": { "mediaType": "application/vnd.oci.image.config.v1+json", "digest": "sha256:c", "size": 10 },
              "layers": [ { "mediaType": "application/vnd.oci.image.layer.v1.tar+gzip", "digest": "sha256:l", "size": 20 } ],
              "subject": { "digest": "sha256:s", "size": 1 } }
            """);
        AssertReadAsTheSerializer(manifest, OciJson.ReadImageManifest, OciOracle.Default.ImageManifest);
        byte[] config = Encoding.UTF8.GetBytes("""
            { "created": "2024-01-02T03:04:05.123456789Z", "author": "me", "architecture": "arm64", "os": "linux", "variant": "v8", "os.version": "1",
              "config": { "User": "1000", "ExposedPorts": { "80/tcp": {}, "53/udp": { "x": [1] } }, "Env": ["PATH=/bin", "A=\u65E5"],
                          "Entrypoint": ["/e"], "Cmd": null, "Volumes": { "/data": {} }, "WorkingDir": "/w", "Labels": { "l": "v" },
                          "StopSignal": "SIGINT", "ArgsEscaped": true, "OnBuild": [], "Shell": ["/bin/ash", "-c"], "Image": "sha256:old",
                          "Healthcheck": { "Test": ["CMD", "true"], "Interval": 2000000000, "Timeout": 1, "StartPeriod": 2, "StartInterval": 3, "Retries": 4 } },
              "container_config": { "Cmd": ["ignored"] },
              "rootfs": { "type": "layers", "diff_ids": ["sha256:d1", "sha256:d2"] },
              "history": [ { "created": "2024-01-01T00:00:00Z", "created_by": "/bin/sh", "author": "a", "comment": "c", "empty_layer": true }, { "created_by": "x" } ] }
            """);
        AssertReadAsTheSerializer(config, OciJson.ReadImageConfig, OciOracle.Default.ImageConfigFile);
        Assert.Throws<InvalidDataException>(() => OciJson.Parse("null"u8.ToArray(), OciJson.ReadImageConfig, "image config"));
        Assert.Throws<InvalidDataException>(() => OciJson.Parse("""{"architecture": 1}"""u8.ToArray(), OciJson.ReadImageConfig, "image config"));
    }

    [Fact]
    public void CredentialsAndTheRegistriesAnswersAreReadWhateverTheCaseOfTheirNames()
    {
        var config = CredentialsJson.Parse("""
            { "Auths": { "registry.example": { "AUTH": "dXNlcjpwYXNz", "IdentityToken": "t" }, "other": null },
              "credhelpers": { "gcr.io": "gcloud" }, "credsStore": "desktop", "experimental": "enabled", }
            """u8, CredentialsJson.ReadDockerConfig)!;
        Assert.Equal("dXNlcjpwYXNz", config.Auths!["registry.example"].Auth);
        Assert.Equal("t", config.Auths["registry.example"].IdentityToken);
        Assert.Null(config.Auths["other"].Auth);
        Assert.Equal("gcloud", config.CredHelpers!["gcr.io"]);
        Assert.Equal("desktop", config.CredsStore);
        var helper = CredentialsJson.Parse("""{"ServerURL":"https://r","Username":"<token>","Secret":"s"}"""u8, CredentialsJson.ReadHelperCredential)!;
        Assert.Equal(("https://r", "<token>", "s"), (helper.ServerURL, helper.Username, helper.Secret));
        var token = CredentialsJson.Parse("""{"access_token":"a","expires_in":300,"issued_at":"2024-01-01T00:00:00Z"}"""u8, CredentialsJson.ReadTokenResponse)!;
        Assert.Equal((null, "a"), (token.Token, token.AccessToken));
        var errors = CredentialsJson.Parse("""{"errors":[{"code":"DENIED","message":"no","detail":[{"Type":"repository"}]}]}"""u8, CredentialsJson.ReadRegistryErrors)!;
        Assert.Equal(("DENIED", "no"), (errors.Errors![0].Code, errors.Errors[0].Message));
        Assert.Null(CredentialsJson.Parse("null"u8, CredentialsJson.ReadTokenResponse));
    }

    private static string Write<T>(T value, bool indented = true) where T : IJsonValue<T>
        => Encoding.UTF8.GetString(Utf8Json.ToUtf8Bytes(value, indented));

    private static T Read<T>(string json) where T : class, IJsonValue<T> => Utf8Json.Parse<T>(Encoding.UTF8.GetBytes(json))!;

    private static void AssertWrittenAndReadBack<T>(string expected, T value, bool indented = true) where T : class, IJsonValue<T>
    {
        // (the serializer wrote the platform's new lines)
        expected = expected.ReplaceLineEndings(Environment.NewLine);
        Assert.Equal(expected, Write(value, indented));
        Assert.Equal(expected, Write(Read<T>(expected), indented));
    }

    private static void AssertReadAsTheSerializer<T>(byte[] json, JsonValueReader<T> read, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> oracle) where T : class
    {
        var mine = OciJson.Parse(json, read, "document");
        var theirs = JsonSerializer.Deserialize(json, oracle)!;
        Assert.Equal(JsonSerializer.Serialize(theirs, oracle), JsonSerializer.Serialize(mine, oracle));
    }

    private const string Images = """
        {
          "images": [
            {
              "id": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "manifest": "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
              "indexes": [
                "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
              ],
              "repoTags": [
                "alpine:3.21"
              ],
              "repoDigests": [
                "alpine@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
              ],
              "created": "2024-01-01T00:00:00Z",
              "architecture": "arm64",
              "os": "linux",
              "variant": "v8",
              "layers": [
                "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
              ],
              "pulled": "2026-12-18T09:30:15.123+00:00",
              "lastTagTime": "2026-12-18T18:30:15.1234567+09:00"
            },
            {
              "id": "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
              "manifest": "",
              "indexes": [],
              "repoTags": [],
              "repoDigests": [],
              "architecture": "",
              "os": "",
              "layers": [],
              "pulled": "2026-12-18T09:30:15.123+00:00"
            }
          ],
          "layers": {
            "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd": {
              "mediaType": "application/vnd.oci.image.layer.v1.tar\u002Bgzip",
              "size": 3000000000,
              "diffId": "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
              "unpackedSize": 8000000
            }
          }
        }
        """;
    private const string ImagesEmpty = """
        {
          "images": [],
          "layers": {}
        }
        """;
    private const string Networks = """
        {
          "networks": [
            {
              "id": "1111111111111111111111111111111111111111111111111111111111111111",
              "name": "bridge",
              "driver": "bridge",
              "subnet": "172.17.0.0/16",
              "gateway": "172.17.0.1",
              "created": "2026-12-18T09:30:15.123+00:00",
              "labels": {
                "a": "\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001"
              },
              "internal": true,
              "attachable": true,
              "options": {
                "c": "d"
              },
              "endpoints": [
                {
                  "containerId": "2222222222222222222222222222222222222222222222222222222222222222",
                  "ipAddress": "172.17.0.2",
                  "aliases": [
                    "web"
                  ]
                }
              ]
            },
            {
              "id": "3333333333333333333333333333333333333333333333333333333333333333",
              "name": "plain",
              "driver": "bridge",
              "subnet": "",
              "gateway": "",
              "created": "2026-12-18T09:30:15.123+00:00",
              "labels": {},
              "internal": false,
              "attachable": false,
              "options": {},
              "endpoints": []
            }
          ]
        }
        """;
    private const string Volume = """
        {
          "name": "data",
          "created": "2026-12-18T09:30:15.123+00:00",
          "labels": {
            "\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001": "b"
          },
          "anonymous": true
        }
        """;
    private const string VolumePlain = """
        {
          "name": "data",
          "created": "2026-12-18T09:30:15.123+00:00",
          "labels": {},
          "anonymous": false
        }
        """;
    private const string Container = """
        {
          "id": "3333333333333333333333333333333333333333333333333333333333333333",
          "name": "web",
          "created": "2026-12-18T09:30:15.123+00:00",
          "image": "alpine:3.21",
          "imageId": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
          "config": {
            "entrypoint": [
              "/bin/sh"
            ],
            "cmd": [
              "-c",
              "true"
            ],
            "env": [
              "PATH=/bin",
              "\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001"
            ],
            "workingDir": "/w",
            "user": "1000",
            "hostname": "h",
            "labels": {
              "a": "b"
            },
            "exposedPorts": [
              "80/tcp"
            ],
            "stopSignal": "SIGINT",
            "stopTimeout": 3,
            "openStdin": true,
            "tty": true,
            "healthCheck": {
              "test": [
                "CMD",
                "true"
              ],
              "interval": "00:00:02",
              "timeout": "00:00:01.5000000",
              "startPeriod": "1.12:00:00",
              "startInterval": "00:00:00.0000001",
              "retries": 4
            },
            "shell": [
              "/bin/ash",
              "-c"
            ]
          },
          "host": {
            "ports": [
              {
                "containerPort": 80,
                "hostPort": 8080,
                "hostIp": "127.0.0.1",
                "protocol": "tcp"
              },
              {
                "containerPort": 53,
                "hostPort": 0,
                "protocol": "udp"
              }
            ],
            "extraHosts": [
              "h:1.2.3.4"
            ],
            "memoryMiB": 512,
            "cpus": 2,
            "autoRemove": true,
            "mounts": [
              {
                "type": "Volume",
                "source": "data",
                "target": "/data",
                "readOnly": true,
                "tmpfsOptions": "size=1m",
                "anonymous": true
              },
              {
                "type": "Tmpfs",
                "target": "/tmp",
                "readOnly": false,
                "anonymous": false
              },
              {
                "type": "Bind",
                "source": "/h",
                "target": "/b",
                "readOnly": false,
                "anonymous": false
              }
            ],
            "networkMode": "bridge",
            "consoleSize": {
              "columns": 80,
              "rows": 24
            },
            "restartPolicy": {
              "mode": "OnFailure",
              "maximumRetryCount": 3
            }
          },
          "state": {
            "status": "Exited",
            "exitCode": 1,
            "error": "e",
            "startedAt": "2026-12-18T09:30:15.123+00:00",
            "finishedAt": "2026-12-18T18:30:15.1234567+09:00",
            "restartCount": 2,
            "manuallyStopped": true,
            "health": {
              "status": "Unhealthy",
              "failingStreak": 3,
              "log": [
                {
                  "start": "2026-12-18T09:30:15.123+00:00",
                  "end": "2026-12-18T18:30:15.1234567+09:00",
                  "exitCode": 1,
                  "output": "\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001"
                }
              ],
              "changes": [
                {
                  "number": 1,
                  "status": "Starting",
                  "at": "2026-12-18T09:30:15.123+00:00"
                },
                {
                  "number": 2,
                  "status": "Unhealthy",
                  "at": "2026-12-18T18:30:15.1234567+09:00"
                }
              ]
            },
            "ownerPid": 42,
            "ownerStart": 7000000000000,
            "ports": [
              {
                "containerPort": 80,
                "protocol": "tcp",
                "hostIp": "127.0.0.1",
                "hostPort": 8080
              }
            ],
            "socket": "/run/x.sock"
          }
        }
        """;
    private const string ContainerNew = """
        {
          "id": "",
          "name": "",
          "created": "0001-01-01T00:00:00+00:00",
          "image": "",
          "imageId": "",
          "config": {
            "entrypoint": [],
            "cmd": [],
            "env": [],
            "workingDir": "/",
            "user": "",
            "hostname": "",
            "labels": {},
            "exposedPorts": [],
            "stopSignal": "SIGTERM",
            "stopTimeout": 10,
            "openStdin": false,
            "tty": false
          },
          "host": {
            "ports": [],
            "extraHosts": [],
            "memoryMiB": 0,
            "cpus": 1,
            "autoRemove": false,
            "mounts": []
          },
          "state": {
            "status": "Created",
            "exitCode": 0,
            "restartCount": 0,
            "manuallyStopped": false,
            "ports": []
          }
        }
        """;
    private const string Names = """
        {
          "names": {
            "web": "3333333333333333333333333333333333333333333333333333333333333333",
            "\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001": "x"
          }
        }
        """;
    private const string Request = """{"op":"exec","port":1,"source":"10.0.0.1","sourcePort":2,"signal":"SIGTERM","timeout":2.5,"stdin":true,"command":["sh","-c","\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001"],"env":{"A":"1"},"workdir":"/","user":"root","tty":true,"columns":80,"rows":24}""";
    private const string RequestStart = """{"op":"start"}""";
    private const string RequestZeroTimeout = """{"op":"stop","timeout":0,"command":[],"env":{}}""";
    private const string Response = """{"ok":true,"kind":"conflict","error":"\u003Ca href=\u0027x\u0027\u003E\u0026\u002B\u0022\\ \u65E5\u672C\u0001","progress":"copy","loaded":5,"total":10}""";
    private const string ResponseSuccess = """{"ok":true}""";
    private const string ResponseZeroTotal = """{"total":0}""";
    private const string Exit = """{"exitCode":137,"signal":"SIGKILL"}""";
    private const string ExitZero = """{}""";
}

// The context the images' JSON was read with, as it was: what the readers are compared with
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(ImageIndex))]
[JsonSerializable(typeof(ImageManifest))]
[JsonSerializable(typeof(ImageConfigFile))]
internal sealed partial class OciOracle : JsonSerializerContext;
