# Performance comparison data

The chart in the top-level README is drawn from the numbers in this folder:

| File | What it is |
|---|---|
| `benchmark.json` | Every number measured, for nine configurations of Rulidot, go-linux and cs-linux, with the host, versions and method (`meta`), the configurations (`configs`), the results (`datasets`), and which three results the chart shows (`charts`) |
| `make-chart.cs` | A file-based .NET app that reads `benchmark.json` and writes the two SVG files |
| `benchmark-light.svg`, `benchmark-dark.svg` | The chart, for light and dark themes (the README shows the one that matches the reader's) |
| `workloads/` | Guest scripts for the shell, Node.js, .NET SDK and [VP9](#vp9-video-encoding) workloads |
| `prepare-vp9.sh` | Host script that fetches and verifies the VP9 encoder, libraries and video input |
| `startup/` | The in-process start-up programs: `rulidot-startup.cs`, `golinux-startup.go` and `cslinux-startup.cs` |

## Regenerating the chart

```bash
dotnet run docs/perf/make-chart.cs
```

The script needs nothing but the .NET SDK: it writes the SVG as text. It reads `benchmark.json` beside it, or a file
given as its argument (`dotnet run docs/perf/make-chart.cs -- other.json`), and writes the SVG files beside that file.

To change what the chart shows, edit `charts` in `benchmark.json`. Each entry names a `dataset` and an `item` of it,
with a `title`, a `subtitle`, and how to print its values: `scale` (the stored value is multiplied by it, e.g. 1000
for seconds shown as ms), `decimals` and `suffix`. Bars are sorted best first, by the item's `better` (`lower` or
`higher`), and colored by the configuration's `implementation`. A configuration with no value for the item (`null`)
is left out of that panel.

To add a new measurement, update `values` of the items (one number per configuration `id`, in the item's `unit`:
`s`, `ms`, `req/s` or `MiB`), `meta.versions` and `meta.measured`, and run the script again.

## How the numbers were measured

This is what was run, not a complete procedure: building the three runtimes is left out. The host, versions and
method are also in `meta` of `benchmark.json`.

- One x64 host (an Intel Xeon @ 2.30 GHz, 4-core VM, Ubuntu 24.04, no KVM) and each runtime's latest main branch.
- The same `linux/arm64` images for all of them, from `mirror.gcr.io` (Docker Hub limited unauthenticated pulls at
  the time): `mirror.gcr.io/library/alpine:3.21`, `mirror.gcr.io/library/redis:7-alpine`,
  `mirror.gcr.io/library/node:22-alpine` and `mcr.microsoft.com/dotnet/sdk:10.0`, pulled beforehand with each CLI's
  `pull`.
- Before the measurements, each configuration ran an alpine container once (`RUN $IMG/alpine:3.21 true`), Rulidot's
  `BASE` and each in-process start-up program ran once: a first run after a new build extracts a single file,
  builds the precompiled kernel or makes a container template. The workloads themselves were not run beforehand.
- Times inside the guest are from `/proc/uptime` (10 ms resolution); times on the host are wall-clock times around
  the command (`date +%s.%N` before and after). Shell workloads are the third of three rounds in one boot,
  in-process start-up figures are medians, and everything else is a single run, which varies by about ±10% from run
  to run (Redis by up to ±50%). Compare numbers within one measurement, not across hosts or sessions.

### The nine configurations

`RUN` is how a container is run in each configuration; `BASE` runs a command in the base system (no image).

| Configuration (`configs[].id`) | `RUN` | `BASE` | In-process start-up |
|---|---|---|---|
| Rulidot interpreter (`rulidot_interp`) | `RULIDOT_CPU_BACKEND=none rulic run --rm` | `RULIDOT_CPU_BACKEND=none rulidot --precompile --distro none --no-net --exec 'uname -r'` | `RULIDOT_CPU_BACKEND=none dotnet run docs/perf/startup/rulidot-startup.cs -c Release -- --precompile` |
| Rulidot IL (`rulidot_il`) | `RULIDOT_CPU_BACKEND=il rulic run --rm` | as above, with `il` | as above, with `il` |
| Rulidot JIT (`rulidot_jit`) | `rulic run --rm` | `rulidot --precompile --distro none --no-net --exec 'uname -r'` | `dotnet run docs/perf/startup/rulidot-startup.cs -c Release -- --precompile` |
| Rulidot interpreter, Native AOT (`rulidotaot_interp`) | `RULIDOT_CPU_BACKEND=none rulic run --rm` | `RULIDOT_CPU_BACKEND=none rulidot --distro none --no-net --exec 'uname -r'` | the Native AOT build of `rulidot-startup.cs` (below), without `--precompile` |
| Rulidot JIT, Native AOT (`rulidotaot_jit`) | `rulic run --rm` | `rulidot --distro none --no-net --exec 'uname -r'` | as above |
| go-linux interpreter (`golinux_interp`) | `golinux run` | (none: the CLI has no such command) | `startup/golinux-startup.go` |
| cs-linux interpreter (`cslinux_interp`) | `cslinux run --jit=none` | `cslinux --jit=none -c 'uname -r'` | `dotnet run cslinux-startup.cs -c Release -- none` |
| cs-linux JIT region (`cslinux_region`) | `cslinux run --jit=region` | `cslinux --jit=region -c 'uname -r'` | `... -- region` |
| cs-linux JIT block (`cslinux_block`) | `cslinux run --jit=block` | `cslinux --jit=block -c 'uname -r'` | `... -- block` |

- Rulidot's single file is `dotnet publish src/Rulidot.Cli` and `src/Rulidot.Containers.Cli` with
  `-c Release -r linux-x64 -p:RulidotSingleFile=true`; its Native AOT executables are the same with
  `-p:RulidotAot=true`. The single file and the Native AOT `rulic` had container stores of their own
  (`RULIDOT_CONTAINERS_DIR`).
- **Run `rulidot` outside the repository**: it prefers a `kernel/` above the current directory to the kernel it
  carries, and an older repository's kernel does not run on a newer CPU engine.
- cs-linux's interpreter and JIT block are its Native AOT CLI (`dotnet publish src/CsLinux.Cli -c Release -r linux-x64`);
  JIT region is its JIT build (`--self-contained false -p:PublishAot=false`), since under Native AOT region falls back
  to the interpreter. Its CLI's default is `--jit=block`, so the interpreter needs `--jit=none`.
- The Native AOT in-process start-up was `rulidot-startup.cs` (without its `#:` lines) as the `Program.cs` of this
  project, published with `dotnet publish -c Release -r linux-x64`:

  ```xml
  <Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup>
      <OutputType>Exe</OutputType>
      <TargetFramework>net10.0</TargetFramework>
      <ImplicitUsings>enable</ImplicitUsings>
    </PropertyGroup>
    <ItemGroup>
      <ProjectReference Include="(repository)/src/Rulidot/Rulidot.csproj" />
    </ItemGroup>
    <Import Project="(repository)/eng/LinkedKernel.targets" />
  </Project>
  ```

### The workloads

`IMG` is `mirror.gcr.io/library`; `W` is this folder's `workloads` directory.

| Dataset (`datasets`) | Command | What is taken |
|---|---|---|
| `startup`: `cli_alpine` | `RUN $IMG/alpine:3.21 cat /etc/alpine-release`, 4 times | host wall time, median |
| `startup`: `cli_uname` | `BASE`, 3 times | host wall time, median |
| `startup`: `warm`, `first`, `restore`, `snapshot`, `exec` | the in-process start-up program | its printed times: the first machine (`first`), the median of machines 2 to 4 (`warm`), the median of the three restores (`restore`), the snapshot (`snapshot`), and the median of the machines' `exec median` (`exec`) |
| `shell` | `RUN -v $W:/w:ro $IMG/alpine:3.21 sh /w/shell.sh` | the lines of `round 3`; `total` is the host wall time of the command |
| `node` | `RUN -m 1g -v $W:/b:ro $IMG/node:22-alpine sh /b/node-run.sh` (`-m 1024` for golinux and cslinux) | the printed times; `total` is the host wall time |
| `sdk` | `RUN -m 2g -v $W:/b:ro mcr.microsoft.com/dotnet/sdk:10.0 sh /b/sdk-run.sh` (`-m 2048` for golinux and cslinux) | the printed times; `total` is the host wall time |
| `redis` and `startup`: `redis_pong` | see below | |

Redis, with the server's port published on 16400:

1. Start it: `rulic run -d --name rb -p 16400:6379 $IMG/redis:7-alpine`, or for go-linux and cs-linux the `RUN`
   command without `--rm`, with `-p 16400:6379`, in the background.
2. Wait until `redis-cli -p 16400 ping` answers `PONG`; the time from step 1 is `redis_pong`.
3. `redis-benchmark -p 16400 -q -n 20000 -t ping,set,get,incr,lpush,lrange_100` (50 clients by default).
   `PING_INLINE` is not used: cs-linux's first `redis-benchmark` test always runs at about 400 req/s, whichever test
   comes first.
4. `rss`: `ps -o rss=` of the process that runs the container (for `rulic`, the largest `rulic` process: the
   container's helper).
5. Stop it: `rulic rm -f rb`, or SIGINT and, 2 s later, SIGKILL (cs-linux does not stop on one SIGINT).

## VP9 video encoding

This additional workload exercises Arm64 SIMD instructions such as `UABAL` and `UABDL` during motion estimation.
It encodes the first 24 frames of [Foreman](https://media.xiph.org/video/derf/y4m/foreman_cif.y4m)
(352×288, YUV 4:2:0) with a single thread and one pass of libvpx 1.15.0. The workload was added after
the measurements in `benchmark.json`.

From the repository root on a Linux host with Bash, curl, GNU coreutils and dpkg-deb, prepare the files once.
The script checks the SHA-256 of the clip and each arm64 package from Debian Snapshot. It extracts the files
under `artifacts/vp9` without installing anything on the host.

```bash
bash docs/perf/prepare-vp9.sh
VP9="$PWD/artifacts/vp9"
```

Run the JIT in a fresh guest from outside the repository. The guest needs no network access.

```bash
(cd /tmp && rulidot --precompile --distro none --no-net --cpu-engine jit --timeout 120 \
    --mount "$VP9:/vp9:ro" --exec 'sh /vp9/vp9-run.sh')
```

For the container configurations above, use `RUN -v "$VP9:/vp9:ro" $IMG/alpine:3.21 sh /vp9/vp9-run.sh`.

The script starts `vpxenc` twice in the same boot. Record **round 2** for the warm run and keep round 1
separate because it includes initial JIT translation. Each time covers encoder startup, input reads, encoding
and output writes, measured with `/proc/uptime` (10 ms resolution). Guest startup, copying the files to
`/tmp` and checking the output are outside the timer. Each round must produce a 24-frame IVF file with
the expected SHA-256 before the script prints a time.
