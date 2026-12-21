# Containers, Aspire & Testcontainers

Rulidot pulls OCI (Docker) images and runs each container inside its own lightweight Linux micro-VM — in pure .NET, with no Docker Desktop, no external daemon, and no hypervisor required.

- **Image format:** `linux/arm64` variants from Docker Hub, `ghcr.io`, `mcr.microsoft.com`, and other OCI registries (using credentials from `docker login`).
- **Storage:** Layers are converted once into read-only `erofs` images and shared across containers under an overlay root (stored in `RULIDOT_CONTAINERS_DIR`, default `~/.local/share/rulidot/containers`).
- **Features:** Named volumes, bind mounts, tmpfs, `cp` in/out, published TCP and UDP ports, user-defined container networks with DNS resolution by name/alias/IP (TCP & UDP), `host.docker.internal` to reach host loopback, interactive TTYs (`-it`, detach/attach), health checks, restart policies, and a Docker Engine API 1.48 server.

For architectural details, see [Containers: Research & Design](containers.md).

---

## Aspire Without Docker (`Rulidot.Aspire.Hosting`)

Run an Aspire AppHost's containers directly inside the AppHost process — no Docker installation and no separate daemon needed.

1. Add the package to your AppHost project:

```bash
dotnet add package Rulidot.Aspire.Hosting
```

2. Call `UseRulidotContainers()` in `AppHost.cs`:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();

var cache = builder.AddRedis("cache");
builder.AddContainer("web", "nginx", "alpine")
    .WithHttpEndpoint(targetPort: 80)
    .WithReference(cache)
    .WaitFor(cache);

builder.Build().Run();
```

How it works:
- Starts Rulidot's `ContainerEngine` and Docker Engine API inside the AppHost process (in run mode only; publishing is untouched).
- Places Rulidot's Native AOT `docker` CLI shim (`rulidot/bin/docker`) beside the AppHost for Aspire's orchestrator (DCP).
- Disables Aspire's container tunnel automatically; containers reach host services via `host.docker.internal`.
- Shares the same local image store as `rulic` by default, so pulled images are reused.

### Switching Back to Docker or Configuring Options

Disable Rulidot for a run (for example, on a CI agent with Docker) via configuration or environment variable:

```bash
dotnet run -- --Rulidot:Containers:Enabled=false
# or:
Rulidot__Containers__Enabled=false aspire run
```

Configuration section `Rulidot:Containers` (or `UseRulidotContainers(options => ...)`):
- `Enabled` (`bool`, default `true`)
- `StoreDirectory` (`string?`) — overrides `ContainerEngineOptions.StoreDirectory`
- `KernelPath` (`string?`) — overrides `ContainerEngineOptions.KernelPath`
- `DockerCliDirectory` (`string?`) — custom directory for the `docker` shim
- `StopTimeout` (`TimeSpan`, default `10s`) — grace period when stopping persistent containers on AppHost exit

MSBuild property `RulidotDockerCli` controls which shim is copied beside the AppHost: `auto` (default, Native AOT where available), `native`, `framework`, or `false`.

See the complete sample in [`samples/Rulidot.Aspire.Sample`](../samples/Rulidot.Aspire.Sample).

---

## Testcontainers Without Docker (`Rulidot.Testcontainers`)

Run existing [Testcontainers for .NET](https://dotnet.testcontainers.org) tests on Rulidot in-process without changing test code or installing Docker.

1. Add the package to your test project (requires Testcontainers 4.14.0+):

```bash
dotnet add package Rulidot.Testcontainers
```

2. Run your tests as usual:

```csharp
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync(); // runs on Rulidot
```

How it works:
- The package compiles a `[ModuleInitializer]` into the test project that starts Rulidot's `ContainerEngine` and Docker Engine API before any test runs, and sets `DOCKER_HOST`.
- Testcontainers' Ryuk resource reaper is emulated directly by Rulidot's Engine API server.
- Resources created by a test run are cleaned up on process exit (and orphaned resources from killed processes are cleaned up on the next run).

### Controlling Auto-Start

- **Switch back to Docker at runtime:** set `RULIDOT_TESTCONTAINERS=false` (or `0`).
- **Start manually with custom options:** set `<RulidotTestcontainersAutoStart>false</RulidotTestcontainersAutoStart>` in the `.csproj` and call `RulidotTestcontainers.Start(new RulidotTestcontainersOptions { ... })` before Testcontainers is first touched.

> **Note:** If `~/.testcontainers.properties` sets `tc.host` or `docker.tls`, it takes precedence over `DOCKER_HOST` and `RulidotTestcontainers.Start` will throw an explanatory error.

---

## The `rulic` CLI

`rulic` provides a familiar Docker-like CLI. Containers run in isolated helper processes (so detached containers outlive the CLI command) and resume from a saved template micro-VM created by the first container of that shape (~3× faster than booting from scratch; set `RULIDOT_CONTAINERS_TEMPLATES=0` to boot every machine fresh).

Global options before the subcommand:
- `--hypervisor off|auto|required` (or `RULIDOT_HYPERVISOR`) — run container micro-VMs using the host hypervisor (default: `off`).
- `--hypervisor-mode latency|efficiency` (or `RULIDOT_HYPERVISOR_MODE`) — hypervisor mode (default: `latency`).

Example: `rulic --hypervisor auto run --rm alpine uname -a`.

### Installation

Run directly without installing using .NET 10's `dnx`:

```bash
dnx rulic -- run --rm -it alpine
dnx rulic -- daemon
```

Or install as a global .NET tool:

```bash
dotnet tool install -g rulic
```

Or download a standalone single-file binary from [GitHub Releases](https://github.com/mayuki/Rulidot/releases), or run from source:

```bash
alias rulic='dotnet run --project src/Rulidot.Containers.Cli -c Release --'
```

### Common Commands

```bash
# Images
rulic pull redis:7-alpine
rulic images
rulic load -i image.tar                # docker save's archive, or an OCI layout (plain, gzip or zstd)
docker save myapp:1 | rulic load       # from stdin; also docker load against rulic daemon

# Run & interactive shells (Ctrl+P Ctrl+Q detaches; rulic attach re-attaches)
rulic run --rm alpine sh -c 'cat /etc/os-release; id'
rulic run --rm -it alpine

# Foreground services (Ctrl+C stops the container)
rulic run --rm -e POSTGRES_PASSWORD=pw -p 5432:5432 postgres:17-alpine

# Detached containers with restart policies and health checks
rulic run -d --name cache -p 6379:6379 --restart unless-stopped --health-cmd 'redis-cli ping' redis:7-alpine
rulic exec cache redis-cli ping
rulic exec -it cache redis-cli
rulic ps            # shows "Up 10 seconds (healthy)"
rulic logs cache
rulic stop cache && rulic rm cache

# Volumes, bind mounts, and copying files
rulic run -d --name db -e POSTGRES_PASSWORD=pw -v pgdata:/var/lib/postgresql/data postgres:17-alpine
rulic run --rm -v "$PWD":/src:ro alpine ls /src
rulic cp ./init.sql db:/tmp/
rulic cp db:/var/lib/postgresql/data/postgresql.conf .
rulic volume ls

# User-defined networks & host loopback access
rulic network create app
rulic run -d --name api --network app --network-alias backend nginx:alpine
rulic run --rm --network app alpine wget -qO- http://backend/ | head -4
rulic run --rm alpine wget -qO- http://host.docker.internal:8000/
```

---

## Bundles: an Image as One Executable (`rulic bundle`)

`rulic bundle` writes an executable that is Rulidot with an image in it: run, it runs the image's container in its own process, as `rulic run --rm` would, with its arguments as the container's command's, its standard streams (and terminal) as the container's, and the container's exit code as its own. Nothing is installed or extracted; the image's layers are read from the executable itself.

```bash
rulic bundle busybox -o busybox.exe
./busybox.exe ls -la                       # the arguments replace the image's CMD (after its ENTRYPOINT)
echo hi | ./busybox.exe wc -c              # stdin, stdout, exit codes; a terminal when it is run on one

rulic bundle nginx:alpine -p 8080:80 -o nginx.exe
./nginx.exe                                # Ctrl+C or SIGTERM stops it

rulic bundle python:alpine --entrypoint python3 -v .:/work -w /work -o python.exe
./python.exe script.py                     # python3 script.py, in the current directory
```

- **Making one.** `rulic bundle IMAGE [OPTIONS] -o FILE [-- COMMAND...]` takes `rulic run`'s options as the bundle's defaults (`-e`, `-p`, `-P`, `-v`, `--mount`, `--tmpfs`, `-w`, `-u`, `--entrypoint` (also a JSON array), `-m`, `--cpus`, `--network bridge|none`, `-i`, `-t`), plus `--name`, `--hypervisor`, `--templates`, `--runtime-options all|env|none`, `--data-dir user|exe|PATH` and `--stub`. The stub is this `rulic`, which must be the Native AOT executable with the kernel linked in (a release's, the tool where it is Native AOT, or one published with `dotnet publish -p:PublishAot=true src/Rulidot.Containers.Cli`); `--stub` takes another platform's `rulic` (Linux or Windows) to make a bundle for it. macOS bundles are not made yet.
- **Options when it runs.** Every argument is the container's, except a first `--rulidot`: `nginx.exe --rulidot -m 2g -p 9090:80 -- nginx -t` gives `rulic run` options (over the bundle's own) up to `--`, and the container's arguments after it. `RULIDOT_BUNDLE_OPTIONS="-e A=1 -m 512m"` does the same from the environment. `--rulidot --info`, `--help`, `--version`, `--licenses` and `--verify` tell about the bundle.
- **Ports.** `-p 8080:80` as in Docker; `-P` publishes the image's exposed ports on 127.0.0.1 under their own numbers where they are free (80 as 8080 where it is not, and says so); `-p auto` (or `-p auto:0.0.0.0`) publishes whatever the container listens on, as it starts and stops listening.
- **Data.** Host paths in `-v` are resolved where the bundle runs (`.` is the current directory; `--mount type=bind,...,relative-to=exe` is the executable's). `-e NAME` takes the variable from where it runs, `-e 'AWS_*'` every one that matches. The container's own disk is thrown away at each exit; named volumes are kept in `~/.local/share/rulidot/bundles/NAME/` (`%LOCALAPPDATA%\Rulidot\bundles\NAME` on Windows), or as `--data-dir` says.
- **Consent.** Host paths and host variables that the bundle itself mounts or passes (`-v ..:/data`, `-v ./out:/out`, `-e TOKEN`, `-e 'AWS_*'`) are asked for on the terminal before the run mounts, makes or passes any of them: `y` this time, `a` always for this bundle (remembered in the user's own directory), or no. Without a terminal the run refuses unless allowed with `--rulidot --allow-host-access` or `RULIDOT_BUNDLE_ALLOW_HOST_ACCESS=1`. What the runner gives itself (`--rulidot -v ...`) is not asked about. `rulic bundle` lists what a bundle will take, and `--rulidot --info` shows it and whether it is allowed.
- **Templates.** A bundle's machine boots at each run (about 0.2 s for a command) and nothing stays in the cache afterwards. With `--templates`, given when the bundle is made (its default) or when it runs (`--rulidot --templates`, `--rulidot --templates=false`, or in `RULIDOT_BUNDLE_OPTIONS`), the machine is resumed from a template in the cache (`RULIDOT_CACHE_DIR`, `bundles/templates/`, some 35 MB shared by the bundles of one Rulidot build) instead, about 0.1 s sooner; the first such run makes it.

See [Bundles: Research & Design](bundles.md) for the file format and the design.

---

## Docker Engine API Daemon (`rulic daemon`)

`rulic daemon` exposes a Docker Engine API 1.48 server (over a Unix socket, Windows named pipe, or TCP) compatible with the standard `docker` CLI, Testcontainers, and Aspire:

```bash
rulic daemon &   # prints DOCKER_HOST and keeps a warm helper process ready
export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock

docker run --rm -p 8080:80 -d --name web nginx:alpine
curl -s localhost:8080 | head -4
docker exec web nginx -v
docker logs web
docker rm -f web
```

Running Aspire against `rulic daemon` using the standard `docker` CLI (see [`samples/Rulidot.Containers.AspireCheck`](../samples/Rulidot.Containers.AspireCheck)):

```bash
export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
cd samples/Rulidot.Containers.AspireCheck && aspire run
```

---

## Using `Rulidot.Containers` from .NET

```csharp
using Rulidot.Containers;

await using var engine = await ContainerEngine.OpenAsync();
await engine.Images.PullAsync("redis:7-alpine");

await using var redis = await engine.Containers.CreateAsync(new ContainerSpec
{
    Image = "redis:7-alpine",
    Ports = [new PortBinding(6379)], // binds to a free host port
});

await redis.StartAsync();
int hostPort = redis.GetHostPort(6379);
var ping = await redis.ExecAsync(["redis-cli", "ping"]);
```

Key `ContainerEngineOptions`:
- `StoreDirectory` — defaults to `RULIDOT_CONTAINERS_DIR` or `~/.local/share/rulidot/containers`
- `Precompile` — `true` by default (precompiles the kernel once for fast micro-VM boot)
- `ShareImageLayers` — `true` by default (disable with `RULIDOT_CONTAINERS_SHARED_LAYERS=0`)
- `Credentials` — defaults to `DockerConfigCredentials` (`~/.docker/config.json`)
- `InsecureRegistries` — defaults to comma-separated `RULIDOT_INSECURE_REGISTRIES` (loopback registries are allowed automatically)

---

## Limitations

- **`linux/arm64` images only:** Images without an ARM64 variant (such as `mcr.microsoft.com/mssql/server` or the classic Cosmos DB emulator) cannot run.
- **No `docker build`:** Pulling and running pre-built OCI images is supported; building images from Dockerfiles is not yet implemented.
- **No IPv6** inside container networks.
- **Bind mounts** go over 9P2000.L (files appear as UID 1000 and `chown` is ignored).
- **`rulic top`** is not yet implemented.
