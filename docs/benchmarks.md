# Benchmarks: one runner for every workload (design)

This document is the design of a benchmark suite for Rulidot: one runner, written in C#, that runs the workloads this
repository already has, and new ones such as PostgreSQL, on Windows, macOS and Linux. It has two uses: checking a
change before it is committed (the working tree beside the commit it starts from), and comparing Rulidot with the
other implementations (go-linux and cs-linux) that [perf/README.md](perf/README.md) publishes. Nothing of it is
built yet.

## In short

- **Two uses, one runner.** `check` compares the working tree with a commit, on the developer's own machine, in
  about ten minutes. `compare` runs Rulidot's configurations beside go-linux's and cs-linux's on one host in one
  session, and writes `docs/perf/benchmark.json`, from which `make-chart.cs` draws the README's chart as it does now.
- **The workloads exist; one way to run them does not.** The repository has good benchmarks (below). They print
  five or more formats, time with `/proc/uptime` (10 ms) in some places and `date +%s%N` in others, are driven by
  Bash and Python, which keeps them to Linux, and each prepares its own inputs. There is no PostgreSQL workload, and
  Redis is a list of steps to type in.
- **What is run is a subject:** an implementation, a build, a CPU engine, a kind of executable and options. The host
  is recorded with the results but is not one of the things compared: numbers from two hosts are not compared, as
  `docs/perf` already says.
- **Workloads are containers by default**, because a container is what all three implementations can run. Images
  are pinned by digest. Scripts and input files are in host directories mounted read-only. Workloads that only
  Rulidot has (in-process start-up, the engine's micro-benchmarks, counts of host instructions) are a set of their
  own.
- **The guest prints `@@` lines** (the format `ab.py` reads, plus one for values that are not times). A small
  static program, `bt`, times each step in the guest with a nanosecond clock. The runner also times every command
  on the host. Subjects are run in turns, in a rotating order, and the result of each step is the median of the
  rounds. A step's digest of what it printed must be the same for every subject.
- **The host needs only the .NET SDK** (and git for `check`): no Bash, Python, `redis-benchmark`, gcc or `dpkg-deb`.
  What needs Linux tools to prepare is prepared in a Rulidot guest, which runs on every host.

## What there is now

| Where | What it measures | What it prints | How it is run |
|---|---|---|---|
| `docs/perf/` | Rulidot against go-linux and cs-linux: start-up, shell, Node.js, the .NET SDK, Redis; VP9 | `name: X s`, timed by `/proc/uptime` | by hand, from the steps in its README; `benchmark.json`, `make-chart.cs` |
| `eng/a64x/bench/` | `kb` (integer), `kv` (AdvSIMD), `cold` (much code), `osb` (system calls, faults, processes), loops of process starts, the base shell's work, ext4, the SDK, Node.js, six browser pages | mostly `@@ NAME rc=R ms=T DIGEST` | `ab.py`: builds in turns, medians and ratios; Bash and Python, Linux only |
| `eng/browser-bench/` | Speedometer 3.1 in headless Chromium | `[sp] json {...}` | `run.sh` with `table.py`, `maxrss.py` |
| `eng/start-bench.cs` | machines started in one process, a snapshot, restores; containers from templates | median, least, most | a file-based app |
| `eng/cpu-bench/` | the engine's own work: making, finding and checking blocks, the interpreter | BenchmarkDotNet | BenchmarkDotNet |
| `eng/a64x/bench/count.sh` | host instructions for each guest instruction of `kb`, the same in every run | a table | Bash |
| `eng/code-placement-bench.cs` | what a call into one of many compiled methods costs | its own lines | a file-based app |

Two workloads exist twice. The SDK is in `docs/perf/workloads/sdk-run.sh` and in `eng/a64x/bench/sdk-bench.sh`.
Node.js is in `docs/perf/workloads/node-run.sh` and in `eng/a64x/bench/node/node-bench.sh`. The suite keeps one of
each (see Workloads).

## Goals and non-goals

Goals, in order:

1. **A check before a commit**, on the developer's machine (Windows, macOS or Linux; x64 or arm64), in about ten
   minutes. It says which steps got slower or faster than the commit the work started from, by how much, and whether
   that is more than the noise. It also says which exact counts changed and which steps print something else now.
2. **A comparison with go-linux and cs-linux** on one host, in one session, with every subject run in turns. It
   produces the numbers that `docs/perf/benchmark.json` holds and the README's chart shows.
3. **Every workload of the repository runnable by the same runner**, so that a study (`docs/*-performance.md`) can
   use it too.

Not goals (now): comparing hosts with each other; failing CI on times measured on shared runners (CI uses the exact
counts only); a service that keeps a history of results; building go-linux and cs-linux (they are given as
executables, as now).

## Subjects

A subject is what one column of the results is:

| Field | Values |
|---|---|
| `implementation` | `rulidot`, `go-linux`, `cs-linux` |
| `build` | for Rulidot: `worktree` (this checkout as it is), `git:REV` (a commit, built in a worktree of its own), or a directory that holds a build; for the others: an executable |
| `engine` | Rulidot: `interpreter`, `il`, `jit`, `hypervisor-latency`, `hypervisor-efficiency`; cs-linux: `none`, `region`, `block`; go-linux: `interpreter` |
| `executable` | Rulidot: `apphost` (default), `single-file`, `aot` |
| `precompile` | Rulidot: whether the kernel is precompiled (`--precompile`) |
| `options` | `cpus`, `memory`, and environment for this subject alone |

```json
{
  "subjects": [
    { "id": "base", "implementation": "rulidot", "build": "git:HEAD", "engine": "jit" },
    { "id": "work", "implementation": "rulidot", "build": "worktree", "engine": "jit" }
  ]
}
```

Rulidot's driver follows what `docs/perf` and `ab.py` learned:

- **It runs each build from its own checkout.** The CLI prefers a `kernel/` above the current directory to the kernel
  it carries, and one checkout's kernel does not run on another checkout's CPU engine. A released executable is run
  from a directory that is in no checkout.
- **It runs the build's own executable** (`Rulidot.Cli`, `rulic`), not `dotnet Rulidot.Cli.dll`. On macOS the `jit`
  engine needs the app's own executable, and the hypervisor needs the entitlement that `Directory.Build.targets`
  signs the executable with (`eng/hypervisor.entitlements`). The runner checks that entitlement before it runs a
  hypervisor subject, and refuses the subject if it is missing.
- **It refuses combinations that cannot run**: a Native AOT build with `il` or `--precompile`, a hypervisor on a host
  that has none.
- **It gives each subject a container store of its own** (`RULIDOT_CONTAINERS_DIR`), as `docs/perf` did, so that one
  subject's templates and converted layers are not another's.

Each implementation has a driver in the runner. The driver turns a run (image, mounts, memory, CPUs, environment,
published ports, command) into its CLI's arguments: `rulic run --rm -m 1g -v ...`, `golinux run -m 1024 ...` or
`cslinux run --jit=block ...`. It also knows how to stop a container that runs in the background (`rulic rm -f`;
SIGINT and, 2 s later, SIGKILL for cs-linux, which does not stop on one SIGINT), and what its implementation cannot
do (go-linux has no command for the base system). For a step that a subject cannot run, the value is `null` with a
reason (`unsupported`, `failed`, `timeout`). `make-chart.cs` already leaves `null` out of a panel.

## Workloads

A workload is a manifest (one JSON file) and the guest's script it runs. The tier says when it runs: `check`, the
check before a commit; `standard`, a comparison; `full`, everything, for hours.

| Set | Workload | From | Tier | Runs on |
|---|---|---|---|---|
| Start-up | `start.cli`: an alpine container from the CLI (`cat /etc/alpine-release`), four times | `docs/perf` | check | all |
| | `start.base`: the base system's `uname -r` | `docs/perf` | check | Rulidot, cs-linux |
| | `start.inproc`: the first machine, the next ones, a snapshot, restores | `docs/perf/startup/*`, `eng/start-bench.cs` | standard | all (each its own program) |
| | `start.containers`: containers in one process, from templates | `eng/start-bench.cs` | standard | Rulidot |
| CPU | `kb`: seven integer kernels | `eng/a64x/bench/kb.c` | check | all |
| | `cold`: 40,000 different functions | `eng/a64x/bench/gen-cold.py` | standard | all |
| | `shell`: loops, `sort`, `sha256sum`, `dd`, `awk`, `gzip` | `docs/perf/workloads/shell.sh`, `os/shell-work.sh` | check | all |
| SIMD | `kv`: strlen, memchr, sums, sum of absolute differences, byte planes | `eng/a64x/bench/kv.c` | check | all |
| | `vp9`: 24 frames by libvpx | `docs/perf/workloads/vp9-run.sh` | standard | all |
| | `dotnet.simd`: `Vector128` loops and `System.Security.Cryptography` (AES-GCM, SHA-256) in a .NET guest app | new | standard | all |
| OS | `osb`: system calls, faults, `fork`, `exec`, threads, signals (a few modes in `check`) | `eng/a64x/bench/os/osb.c` | check | all |
| | `proc`: loops of process starts, BusyBox and Debian | `os/shell-loops.sh`, `os/deb-loops.sh` | standard | all |
| Storage | `ext4`: 20,000 small files made, renamed, read again, removed; a tree copied | `os/ext4-work.sh` | standard | all (on a volume) |
| | `9p`: a large file and 5,000 small ones read and written on a mounted host directory, a tree copied with `tar` | new | standard | all |
| Network and databases | `redis`: `redis-benchmark` inside the container (`-n 20000`; `set`, `get`, `incr`, `lpush`, `lrange_100`; a shorter run in `check`) | `docs/perf` (with the client moved into the guest) | check | all |
| | `redis.net`: the same client in a second container on a network, and through a published port | new | full | where networks work |
| | `postgres`: the start to "ready to accept connections" (initdb included), `pgbench -i -s 10`, read-only (`-S`), TPC-B-like (`fsync`s), four clients, 30 s each | new | standard | all |
| | `http`: `tests/guest/Rulidot.GuestWeb` (Kestrel) behind a published port, requests from the runner (`HttpClient`): requests a second, latency p50 and p99 | new | standard | all (needs `-p`) |
| Runtimes | `node`: `bench.js` three times, `npm`, crypto, zlib, a compile, workers (`bench.js` alone in `check`) | `eng/a64x/bench/node/` | check | all |
| | `sdk`: `--version`, `new console`, `restore`, `build`, the app, `build --no-incremental` | `eng/a64x/bench/sdk-bench.sh` | standard | all |
| Browser | `pages`: six pages in headless Chromium | `eng/a64x/bench/browser/` | full | Rulidot (others if they run it) |
| | `speedometer`: Speedometer 3.1, one iteration | `eng/browser-bench/` | full | the same |
| Scaling | `smp`: `postgres` with four clients, Node.js's workers and `sdk`'s build with `--cpus` 1, 2 and 4 | new | full | where `--cpus` works |
| Memory | `memory.idle`: an idle container's memory; `memory.reclaim`: the host's memory after a workload frees what it used (free page reporting) | new | standard | all |
| Rulidot alone | `count`: host instructions for each guest instruction of `kb` and `bench.js` (`RULIDOT_CPU_COUNT=1`, printed by `-v`) on every host, and `kb`'s by part (`count.sh`) on Linux; `alloc`: what `RULIDOT_PROFILE=1` says was allocated; `cpu-bench` | `eng/` | check (`count`, `alloc`) | Rulidot |

Every run also records the peak memory of what was run (see Hosts). The counting of host instructions adds
instructions of its own and is done by the machine code (`jit`) alone, so `count` runs apart from the timed runs.
`eng/a64x` runs on Linux only, so elsewhere `count` is the CLI's figure for the whole of `kb`.

Of the workloads that exist twice, the suite keeps the `eng/a64x/bench` versions of the SDK and Node.js. They
already print `@@` lines with digests and take the runtime's directory as an argument, which in the `dotnet/sdk`
and `node` images is the image's own. The numbers in `benchmark.json` were taken with the `docs/perf` versions, so
the chart is measured again when they change.

Redis and PostgreSQL run their clients inside the guest by default: `redis-benchmark` and `pgbench` come with their
images. That way the host needs neither tool, and the step measures the same thing on all three implementations.
The network between containers and the published port, where kwnet and the port forwarding are, have workloads of
their own (`redis.net`, `http`).

A workload has a revision. Results record the revision of every workload, and a comparison or a chart takes only
values measured with the same revision.

```json
{
  "id": "postgres",
  "revision": 1,
  "set": "databases",
  "tier": "standard",
  "image": "postgres:17-alpine",
  "memory": 2048,
  "env": { "POSTGRES_PASSWORD": "bench" },
  "command": ["sh", "/bench/postgres.sh"],
  "timeout": 900,
  "metrics": {
    "ready":  { "unit": "s",   "better": "lower" },
    "init":   { "unit": "s",   "better": "lower" },
    "select": { "unit": "tps", "better": "higher" },
    "tpcb":   { "unit": "tps", "better": "higher" }
  }
}
```

## The guest's side

A step prints one of two kinds of line:

```text
@@ NAME rc=R ms=T [DIGEST]          a step: its exit status, its time and a digest of what it printed
@@ NAME value=V unit=U [DIGEST]     a value that is not a time: req/s, tps, a score, MiB
```

The first is what `ab.py` reads now from `node-bench.sh`, `sdk-bench.sh`, `shell-work.sh` and `ext4-work.sh`. The
scripts that print something else (`shell.sh`, `node-run.sh`, `vp9-run.sh`, `osb`, the shell loops) are changed to
print it, or are given a line of `awk` that does.

`bt` (`eng/bench/guest/bt.c`, a static aarch64 program) runs a command and prints the first kind of line with
`CLOCK_MONOTONIC`, the exit status and a digest. It works in every image and in the base shell, whose `date` has
seconds alone (`programs.sh` works around that with `adjtimex`). It replaces the three timers the scripts use now.
It is one of the guest's tools, with `kb`, `kv`, `cold`, `osb` and `true`: static aarch64 programs mounted at
`/in/tools`.

The output of programs that are not ours becomes `@@ value` lines in the guest script: `redis-benchmark --csv`,
pgbench's `tps = ...`, Speedometer's `[sp] json`. On the host, the runner reads BenchmarkDotNet's JSON exporter
(`--exporters json`) and `start-bench.cs`'s lines.

## Inputs

- **Images** are pinned by digest, from `mirror.gcr.io` for Docker Hub's images (Docker Hub limits unauthenticated
  pulls) as in `docs/perf`: `alpine:3.21`, `redis:7-alpine`, `postgres:17-alpine`, `node:22-alpine`,
  `mcr.microsoft.com/dotnet/sdk:10.0`, `debian` for the browser. Each subject pulls them with its own CLI before the
  first measured run. If a CLI does not take a digest reference, the image is pulled by tag and its digest checked
  afterwards.
- **Files** (the guest's tools, the VP9 encoder and clip, the Speedometer tree, Chromium's closure) are listed in
  `inputs.json` with a URL and a SHA-256. The runner downloads them with `HttpClient`, checks them and keeps them
  under `artifacts/bench/inputs`.
- **What needs Linux tools to prepare** (unpacking Debian's packages with `dpkg-deb`, building the guest's tools with
  an aarch64 C compiler) is done in a guest: the runner runs the preparing script (`prepare-vp9.sh`, `fetch.sh`, the
  tools' build) in a Debian or Alpine container on Rulidot, with the cache mounted. Rulidot runs on every host, so
  preparing does too. The guest's tools are also published ready-built. Results record the SHA-256 of every input,
  so two results compare only when their inputs are the same.
- In the guest the scripts are at `/bench` and the inputs at `/in`, both read-only. Work is done in the guest's
  `/tmp`, as now.

## Running

- **In turns.** For each workload, round `r` runs the subjects in an order rotated by `r`, as `eng/browser-bench/run.sh`
  does. The host's times vary by a tenth from run to run and by more within minutes (process-start-performance.md,
  Measured), so only runs taken in turns compare.
- **Warm-up, not measured.** Before the measured runs, each subject runs an alpine container once, the base system
  once and its in-process start-up once. After a new build, a first run extracts a single file, precompiles the
  kernel or makes a container template (`docs/perf`, How the numbers were measured).
- **A new container for each round.** Each round is `run --rm`, so a round does not depend on what the previous one
  left in memory. What an implementation keeps on disk (the precompiled kernel, templates, converted layers) belongs
  to the subject and stays.
- **The first run and later runs.** A workload that runs a step several times in one boot reports each run (`bench1`
  to `bench3`, `vp9` rounds 1 and 2). The manifest says which run the summary takes. The first run, with the
  engine's translation in it, is kept as a value of its own.
- **Failures.** A step whose exit status is not 0, or whose digest differs from the first subject's, has no value,
  and the failure is reported. A run that times out is killed with its whole process tree.
- **Numbers.** For each subject and value: the median, the least, the quartiles and the count; the ratio of the
  median to the first subject's; the spread, (Q3 − Q1) / median.
- **The host.** Before it starts, the runner records the CPU model, cores, memory, OS and version, the .NET SDK,
  the power source and power plan (Windows power plan, `pmset` on macOS, the CPU frequency governor on Linux), and
  the load. It warns when the machine runs on battery or the load is high.

## Results

- `artifacts/bench/results/TIME-HOST/runs.jsonl`: one line for each value: subject, workload and revision, step,
  round, value, unit, exit status, digest, the host's wall time, when.
- `meta.json`: the host, and for each subject its commit or version, how it was built, its environment
  (`RULIDOT_*`); the digest of every image and the SHA-256 of every file.
- `summary.json`, in the shape of `docs/perf/benchmark.json` (`meta`, `configs` for the subjects, `datasets` for
  the sets, `items` for the values with `unit` and `better`, the medians in `values`), so that `make-chart.cs` draws
  it as it is. `make-chart.cs`'s units (`s`, `ms`, `req/s`, `MiB`) get `tps` and `score`.
- A table on the console, and in Markdown for a pull request.
- **Exact values beside the times**: host instructions for each guest instruction (`count`), bytes allocated
  (`RULIDOT_PROFILE=1`), and the engine's counters that `-v` prints (TLB fills, a hypervisor's exits). They are the
  same in every run, so a change in them is a finding even where the times are within the noise.

## The check before a commit

```bash
dotnet run --project eng/bench -c Release -- check                  # the working tree against HEAD
dotnet run --project eng/bench -c Release -- check --base main --rounds 3 --engines jit,il
```

1. The base (default `HEAD`; a branch, or the merge base with `main`) is checked out in a worktree under
   `artifacts/bench/builds/SHA` (`git worktree add --detach`). `src/Rulidot.Cli` and `src/Rulidot.Containers.Cli`
   (and, on Linux, `eng/a64x`) are built there in Release. The build is kept by commit, so a second check against
   the same base builds nothing.
2. The working tree is built the same way, in its own `bin/Release`.
3. Both are warmed up, then the `check` workloads run in turns, five rounds by default, on the host's default engine
   (`--engines` for more: each engine multiplies the time).
4. The report gives each step's two medians, their ratio and spread, and a mark where the ratio is beyond both the
   threshold (5% by default, per workload in its manifest) and twice the spread of either side. It also lists the
   exact values that changed, steps that print something else now (a change of behavior, not of speed), and
   failures.
5. The exit status is 1 when a step got slower beyond its threshold, so the check can be a git hook. It is not
   installed as one: ten minutes is too long for every commit.

The `check` tier is sized for that budget. On the 4-core x64 host of `docs/perf`, with the `jit` engine, one round
of one subject is estimated at 50 to 60 s (container start-ups, `kb`, `kv`, the shell, a few `osb` modes, a short
`redis-benchmark`, `bench.js`), so two subjects and five rounds are 8 to 10 minutes, and builds come on top of that.
`--rounds 3` makes it about five.

## The comparison with other implementations

```bash
dotnet run --project eng/bench -c Release -- compare --subjects eng/bench/subjects/compare.json --tier standard --rounds 3
dotnet run --project eng/bench -c Release -- publish artifacts/bench/results/TIME-HOST --to docs/perf/benchmark.json
dotnet run docs/perf/make-chart.cs
```

- `compare.json` lists the nine configurations of `docs/perf` (The nine configurations). go-linux and cs-linux are
  given as executables. Building them is outside the suite, as it is now. Their commits are given in the file and
  recorded.
- Everything runs on one host in one session, in turns. `docs/perf` measured Rulidot at 05:35 and the others at
  02:06 to 02:40 (`meta.method`). In turns, the host's drift falls on every subject alike.
- The in-process start-up programs (`docs/perf/startup/*`) are run by each implementation's driver.
- The rules that make it fair are in the subjects and the drivers, not in a README: the same images by digest, the
  same memory and CPUs, the same warm-ups. Each implementation's known quirks are kept in its driver and written to
  `meta.notes`. For example, cs-linux's first `redis-benchmark` test always runs at about 400 req/s, so
  `PING_INLINE` is left out.
- `publish` writes the summary into `benchmark.json`, keeps its `charts`, and refuses results whose subjects were
  measured with different workload revisions or inputs.
- Where an implementation does not run on the host (go-linux and cs-linux on Windows or macOS, perhaps), its values
  are `null` and the comparison is of Rulidot's configurations alone.

## Hosts

| | Linux | macOS | Windows |
|---|---|---|---|
| CPU engines | `jit` on x64 and arm64; `il`, `interpreter` | `jit` on Apple silicon (the app's own executable) | `jit` on x64 and arm64 |
| Hypervisor | KVM on x64 | Hypervisor.framework (the entitlement) | WHP on x64, and on arm64 from Windows 11 24H2 |
| A run's process tree, killed | a process group | a process group | a job object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) |
| Peak memory | `ru_maxrss` of the children (KiB; the largest process, as `maxrss.py`), and the tree's resident memory sampled from `/proc` | `ru_maxrss` (bytes), and the tree sampled | the job's `PeakProcessMemoryUsed` and `PeakJobMemoryUsed` (committed memory, not resident), and the job's working sets sampled |
| Power | the CPU frequency governor | `pmset -g` (battery, low power mode) | the power plan, battery |

The memory figures are not the same measure on the three systems, so the results say which one each is, and memory
is compared on one host only. A container's helper process (`rulic`) may not be a descendant of the command that the
system counts. The Rulidot driver finds it through the container store and samples it.

## Layout

```text
eng/bench/
  Rulidot.Bench.csproj     the runner; not part of the solution, as eng/cpu-bench is not
  *.cs                     commands (run, check, compare, publish, prepare), drivers, parsers, statistics
  workloads/*.json         a manifest for each workload
  subjects/*.json          check.json (base and work), compare.json (the nine of docs/perf)
  inputs.json              images by digest, files by URL and SHA-256
  guest/                   guest scripts the suite adds (postgres.sh, 9p.sh, ...), bt.c
artifacts/bench/           inputs, builds of other commits, results (not in git)
```

The runner is a project, not a file-based app: it spans many files, and `#:include` needs SDK 10.0.300 or later.
At first the existing scripts are used where they are (`eng/a64x/bench`, `docs/perf/workloads`,
`eng/browser-bench`). `ab.py`, `run.sh` and `table.py` stay until the runner does what they do.

## Milestones

1. **The runner and the check.** Subjects, Rulidot's driver, inputs and images, `bt` and the guest's tools, the
   `@@` lines, results and the summary. The `check` workloads (`start.cli`, `start.base`, `kb`, `kv`, `shell`,
   `osb`, `redis`, `node`, `count`, `alloc`) and the `check` command, on Linux, macOS and Windows.
2. **The comparison.** The go-linux and cs-linux drivers, the in-process start-ups, `compare` and `publish`. The
   nine configurations of `docs/perf` measured again in turns, and the README's chart drawn from that.
3. **New workloads.** `postgres`, `http`, `9p`, `redis.net`, `dotnet.simd`, `memory.*`, and the rest of the
   `standard` tier (`sdk`, `vp9`, `cold`, `proc`, `ext4`, `start.inproc`, `start.containers`).
4. **Everything.** `pages`, `speedometer`, `smp`, the hypervisor modes; `ab.py` and `eng/browser-bench/run.sh`
   retired.
5. **CI.** The exact values and the `check` workloads on hosted runners (Linux x64 and arm64, Windows, macOS), with
   their results kept as artifacts. Times there are for information only.

## Risks and open questions

- **Noise on developers' machines.** Laptops change their clocks with heat and power. The check's mark must be
  careful, and the exact values are the part to trust.
- **go-linux and cs-linux.** Whether their `pull` takes a digest reference, whether their CLIs run on Windows and
  macOS, and how they take a Windows path in `-v`.
- **Memory of helper processes** that the system does not count as the command's children.
- **Changed workloads** break comparison with the numbers already published: hence workload revisions, and measuring
  every subject again whenever the chart's workloads change.
- **The check's time with several engines**, and on slower hosts: rounds, engines and tier are options, and the
  report says how long the check took.
- **The guest's tools need an aarch64 C compiler.** They are built in a Rulidot Alpine container (on any host) or
  downloaded ready-built, and the SHA-256 of what was used is recorded.
