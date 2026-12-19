# eng/bench: the benchmark suite

One runner, in C#, for every workload of the repository, on Windows, macOS and Linux
([docs/benchmarks.md](../../docs/benchmarks.md) has the design and what was measured with it). It runs workloads
(`workloads/*.json`) on subjects (`subjects/*.json`: builds of Rulidot on its engines, go-linux, cs-linux) in turns,
and writes what it measured under `artifacts/bench/results`. The host needs the .NET SDK and git, nothing else. Not
part of the solution, as `eng/cpu-bench` is not.

```bash
dotnet run --project eng/bench -c Release -- check                    # the working tree against HEAD (tier check, 5 rounds)
dotnet run --project eng/bench -c Release -- check --base main --rounds 3 --engines jit,il
dotnet run --project eng/bench -c Release -- compare                  # docs/perf's nine configurations (tier standard)
dotnet run --project eng/bench -c Release -- publish artifacts/bench/results/DIR   # into docs/perf/benchmark.json
dotnet run --project eng/bench -c Release -- run --subjects eng/bench/subjects/engines.json --workloads postgres,http
dotnet run --project eng/bench -c Release -- run --tier full --workloads smp.postgres --cpus 1,4
dotnet run --project eng/bench -c Release -- list                     # the workloads, by tier
dotnet run --project eng/bench -c Release -- prepare                  # the inputs that are not images
dotnet run --project eng/bench -c Release -- report artifacts/bench/results/DIR --baseline ID
```

`-- --help` lists the options.

## check: before a commit

`check` checks out the base (`--base`, default `HEAD`) in a worktree outside the checkout (`RULIDOT_BENCH_BUILDS`, else
`rulidot-bench/builds` in the user's local data: `~/.local/share`, `~/Library/Application Support`, `%LOCALAPPDATA%`;
under the checkout, BenchmarkDotNet would find `eng/cpu-bench`'s project twice) and builds it
in Release, once: a second check against the same commit builds nothing. It builds the working tree as it is, runs the
check tier's workloads on both in turns (each round in another order), and prints a table: each value's median and
spread (half the interquartile range) and the ratio of the working tree's median to the base's. A value is marked ▼
(worse) or ▲ (better) where

1. the ratio passes the workload's threshold (5% by default, 10% for Redis and PostgreSQL) and twice the spread of
   either side;
2. the runs of the two sides are apart by the Mann-Whitney U test at p < 0.05, each side without its worst run when
   it has five or more: the host's interruptions make a run slower, never faster, so with five rounds the other four
   runs of one side must all be beyond the other side's four;
3. the best runs of the two sides are apart beyond the threshold too, the same way.

Some seventy values are compared at once, and a host's times move by tenths from minute to minute. On two builds of
the same code this marked none of the 41 values with a time (the threshold and the spread alone marked two); between
the jit and il engines it marked 11 of 26 values of kb, shell and osb, from ×1.25 to ×2.6 slower; it left out fork
(×1.40) and sha256 (×1.44), where a run of one side was among the other's, and the changes below ×1.2. Three rounds
can mark nothing (the test needs four runs a side). Exact values (counts of host instructions) are marked at a change of 0.2%. A step whose digest of
what it printed differs is listed: a change of behavior, not of speed.

The exit status is 1 when something got worse that way (`--fail-on any`, the default), so `check` can be a git hook;
`--fail-on exact` counts only exact values and digests, which is what a shared CI runner can tell; `--fail-on none`.
It took 6 minutes with five rounds on a 4-core x64 virtual machine (Xeon at 2.1 GHz, no KVM): 5.3 measuring, the
rest the base's build and the warm-ups. The machine should do nothing else meanwhile: the runner warns when it runs
on battery or the load is high.

## Subjects

A subject is a column of the results (`subjects/*.json`, or `--subject k=v,...`):

| Field | |
|---|---|
| `id`, `label`, `mode` | its name in the results, the chart's label, the mode beside the implementation |
| `implementation` | `rulidot` (default), `go-linux`, `cs-linux` |
| `build` | Rulidot: `worktree`, `git:REV`, `dir:CHECKOUT`, `exe:DIRECTORY` (released `rulidot` and `rulic`); others: the CLI's executable. `$VAR` and `${VAR}` are the environment's |
| `engine` | Rulidot: `default`, `jit`, `il`, `interpreter`, `hypervisor-latency`, `hypervisor-efficiency`; cs-linux: `none`, `region`, `block` |
| `executable` | Rulidot: `apphost` (the build's own executable, default), `single-file`, `aot` (published for the host's RID) |
| `precompile` | Rulidot: `--precompile` for the base system (default true; a Native AOT build has its kernel compiled ahead) |
| `cpus`, `memory`, `env` | for this subject alone |
| `version`, `checkout` | others: the commit recorded, and the checkout with the in-process start-up program |
| `optional` | left out with a warning where it cannot be made (an executable that is not there, no hypervisor) |

`--cpus 1,2,4` makes each subject once for each number of CPUs. Rulidot runs from its own checkout (it prefers a
`kernel/` above the current directory), its own executable (on macOS the `jit` engine needs it, and the hypervisor its
entitlement, which the runner checks), and a container store of its own (`artifacts/bench/stores`). go-linux and
cs-linux are built outside the suite, as docs/perf says; `compare.json` names them by `GOLINUX`, `CSLINUX`,
`CSLINUX_JIT`, `GOLINUX_DIR` and `CSLINUX_DIR`.

## Workloads

| Field | |
|---|---|
| `id`, `revision`, `set`, `dataset`, `title` | results compare only within one revision; the summary's dataset (default the id) |
| `tier` | `check`, `standard` or `full`: each tier has the workloads of the one before |
| `kind` | `container` (an image), `base` (the CLI's base system or a distro image: Rulidot, cs-linux) or `host` (a `handler`) |
| `image`, `distro`, `memory`, `cpus`, `env`, `network` | where it runs; images by their name in `inputs.json` |
| `mounts` | guest path → `repo:PATH` (read-only), `input:NAME` (artifacts/bench/inputs), `env:VARIABLE`, `temp:` (a new writable host directory), `volume:`, `tmpfs:` |
| `command`, `timeout`, `repeat`, `rounds`, `cpusSweep` | what runs; runs in a round; at most so many rounds; once for each number of CPUs |
| `hostTime` | a value that is the host's wall time of the whole command (start-ups) |
| `requires` | inputs to prepare: `tools`, `guest-apps`, `vp9`, `chromium`, `speedometer` |
| `implementations`, `engines`, `hosts` | what it is for |
| `threshold`, `metrics`, `hidden` | check's threshold; labels, units, directions (`better`), `exact`; values left out of the summary (`first.*`) |

The guest prints `@@ NAME rc=R ms=T [DIGEST]` (from `guest/tools/bt`, which times a command by `CLOCK_MONOTONIC` and
hashes what it printed) or `@@ NAME value=V unit=U`; `guest/lib.sh` has the helpers, and `BENCH_TIER`, `BENCH_ROUND`
and `BENCH_ONLY` (the steps to run) come from the runner. Every run also records the host's wall time (`host.ms`)
and its process tree's memory (`mem.peak`, `mem.process`, `mem.last`; `mem.commit` on Windows), sampled every 100 ms:
resident memory from `/proc` on Linux, the runtime's working sets on macOS (the tree by `proc_listpids`) and of a job
object's processes on Windows. They are not the same measure on the three systems: compare memory on one host only.

| Handler (kind host) | |
|---|---|
| `inproc` | docs/perf/startup's program of the implementation: the first machine, the next ones, a snapshot, restores |
| `start-containers` | `eng/start-bench.cs containers` of the subject's checkout |
| `count` | the base shell with `RULIDOT_CPU_COUNT=1` and `-v`: host instructions for each guest instruction |
| `count-parts` | `eng/a64x` of the subject's checkout on kb, by part (Linux) |
| `alloc` | the base shell with `RULIDOT_PROFILE=1`: what the host's runtime allocated and collected |
| `cpu-bench` | `eng/cpu-bench` (BenchmarkDotNet) of the subject's checkout, from its JSON report |
| `http` | a container behind a published port, requests from the runner (`HttpClient`) |
| `redis-net` | Redis's server in a container, redis-benchmark in another: over a network, and through a published port |

## Inputs

Images are pinned by digest in `inputs.json`. The rest is made by `prepare` (or by the first run that needs it):

| Input | What | Made with |
|---|---|---|
| `tools` | `bt`, `kb`, `kv`, `cold`, `true`, `osb` for aarch64 | `guest/tools/build.sh`: gcc-aarch64-linux-gnu (or clang and lld) on a Linux host, else in an Alpine container on Rulidot |
| `guest-apps` | `tests/guest/Rulidot.GuestWeb`, `guest/simd` (linux-arm64, self-contained) | `dotnet publish` |
| `vp9` | libvpx's encoder, its libraries, the clip (artifacts/vp9) | `docs/perf/prepare-vp9.sh` on the host (bash, curl, dpkg-deb), else in a Debian container on Rulidot |
| `chromium` | Debian's headless Chromium beside the guest's Debian image | `eng/a64x/bench/browser/fetch.sh` (Linux or macOS: curl, xz, dpkg-deb, python3) |
| `speedometer` | the data disk with Chromium installed (artifacts/browser-bench/data.img); the tree is `SPEEDOMETER` | `eng/browser-bench/install.sh` (the guest's network for apt) |

The Speedometer tree is made once on a host that has a Chromium and reaches browserbench.org: `sp-run.py` keeps every
file a run loads (`SP_UPSTREAM=https://browserbench.org/Speedometer3.1/ SP_CHROMIUM=PATH python3 -I
eng/browser-bench/sp-run.py DIR iterationCount=1 600`), and `SPEEDOMETER=DIR` names it for the runs.

## Results

Worktrees of commits that are no longer wanted go with `git worktree remove`. `artifacts/bench/results/TIME-HOST-COMMAND/`: `runs.jsonl` (every value of every run), `meta.json` (the host, its power
and load, the subjects' commits and builds, the workloads' revisions, the inputs' digests and hashes), `report.md` (the
table above) and `summary.json` (the medians in the shape of `docs/perf/benchmark.json`, which `publish` writes there,
keeping its `charts`, for `docs/perf/make-chart.cs`).
