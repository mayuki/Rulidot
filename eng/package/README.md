# Rulidot

Rulidot runs a Linux kernel on .NET: the kernel of [unkernel](https://github.com/pithings/unkernel) (WebAssembly)
compiled to CIL, with a host written in C#. Linux boots from managed code only, with no native libraries, and the
guest's aarch64 user space (Alpine, Debian or a BusyBox shell) runs on a CPU engine written in C#.

## Packages

| Package | What |
|---|---|
| `Rulidot` | `LinuxMachine`: boot a guest, run its processes, share host directories, forward ports, add host commands and devices |
| `Rulidot.Kernel` | The kernel (`kernel/unkernel.wasm`), compiled to CIL, and its CPU engine; laid beside the application on build and publish (GPL-2.0) |
| `Rulidot.Host` | The kernel's host: WASI, devices (block, vsock, 9P, network, virtio-gpu) and the CPUs |
| `Rulidot.Runtime` | The WebAssembly-to-CIL compiler and the runtime the kernel runs on |
| `Rulidot.Containers` | OCI containers in Rulidot guests: images, registries, containers, volumes and networks |
| `Rulidot.Containers.DockerApi` | A Docker Engine API server over `Rulidot.Containers` |
| `Rulidot.Aspire.Hosting` | Aspire with no Docker: `builder.UseRulidotContainers()` runs an AppHost's containers on Rulidot, in its own process |
| `Rulidot.Testcontainers` | Testcontainers with no Docker: referenced by a test project, its containers run on Rulidot in the test process |
| `Rulidot.Cli` | The `rulidot` command (a .NET tool): boot the kernel with a console |
| `rulic` | The `rulic` command (a .NET tool): a Docker-like CLI and daemon for containers |

```bash
dotnet tool install -g Rulidot.Cli   # rulidot
dotnet tool install -g rulic         # rulic
```

## Aspire

Reference `Rulidot.Aspire.Hosting` from the AppHost and call `UseRulidotContainers()`: the containers run on Rulidot
in the AppHost's process, with no Docker installed and no daemon to start. Images are linux/arm64.

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();

var cache = builder.AddRedis("cache");
builder.AddProject<Projects.Api>("api").WithReference(cache).WaitFor(cache);

builder.Build().Run();
```

`--Rulidot:Containers:Enabled=false` (or `Rulidot__Containers__Enabled=false`) runs the same AppHost on Docker.

## Testcontainers

Reference `Rulidot.Testcontainers` from the test project: Testcontainers' containers run on Rulidot in the test
process, with no Docker installed, and the tests stay as they are. The package compiles a module initializer into the
test project that starts Rulidot before any test runs.

```xml
<PackageReference Include="Rulidot.Testcontainers" Version="..." />
```

```csharp
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync();   // on Rulidot
```

`RULIDOT_TESTCONTAINERS=false` in the environment runs the same tests on Docker.

## Licenses

Rulidot's own code is under the MIT license. The kernel (`Rulidot.Kernel`, and the copy the tools carry) is under
the GNU General Public License, version 2; its source and how it is built are in the repository
(`kernel/SOURCE.md`, `upstream/manifest.json`). See
[THIRD-PARTY.md](https://github.com/mayuki/Rulidot/blob/main/THIRD-PARTY.md).

Documentation, requirements and the project's status: <https://github.com/mayuki/Rulidot>
