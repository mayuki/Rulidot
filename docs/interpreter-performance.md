# Guest interpreter performance

The six changes in [#89](https://github.com/mayuki/Rulidot/pull/89) cut the combined guest time of five
scripts by **4.14% on .NET 10 JIT, 4.62% on .NET 10 Native AOT and 4.82% on .NET 11 JIT** on one Linux x64
host. Node.js gained the most, particularly compression. Database results went both ways. A change that
eliminated repeated allocations in a code-page stress test barely moved whole-process allocation totals.

These are measurements of `--cpu-engine interpreter`. JIT and Native AOT describe how the **host** ran
the C# engine. The engine interpreted every guest AArch64 instruction in these runs. The
[guest CPU engine notes](guest-cpu-engine.md#the-interpreter-on-a-decoded-form) describe the other
execution modes and the development of the interpreter.

## Five guest workloads

The baseline (`base` in the data) was [`e63131e`](https://github.com/mayuki/Rulidot/commit/e63131e88272eb06212cb92e9373bda2d54c3016).
It already contained the allocation and dispatch work in [#71](https://github.com/mayuki/Rulidot/pull/71).
The comparison build (`six`) used the six interpreter changes merged as
[`e319171`](https://github.com/mayuki/Rulidot/commit/e31917151f19e31f6b5db5bf027061f1a39fa846).
For Native AOT we held the static profile fixed to isolate the code changes. The merge also refreshed
the profile, so the timings below do not measure the effect of that refresh.

Each cell gives **baseline → six changes** in guest seconds and the relative change. Negative means
less time. The [per-run measurements](perf/interpreter-workloads.csv) include both rounds.

| Guest workload | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
|---|---:|---:|---:|
| Node.js 22.12.0 | 71.96 → 65.39 (−9.13%) | 66.57 → 58.85 (−11.59%) | 65.64 → 57.73 (−12.06%) |
| .NET SDK 10.0.405 | 173.94 → 168.72 (−3.00%) | 165.89 → 161.66 (−2.55%) | 173.34 → 166.87 (−3.73%) |
| Debian programs | 48.96 → 47.27 (−3.45%) | 46.53 → 44.99 (−3.30%) | 50.26 → 49.19 (−2.13%) |
| BusyBox programs | 17.40 → 16.98 (−2.38%) | 17.08 → 16.55 (−3.07%) | 17.21 → 16.54 (−3.88%) |
| Shell | 102.46 → 99.21 (−3.17%) | 98.07 → 93.88 (−4.27%) | 105.11 → 101.39 (−3.55%) |
| **Total** | **414.75 → 397.60 (−4.14%)** | **394.18 → 375.97 (−4.62%)** | **411.62 → 391.79 (−4.82%)** |

All 30 pairs finished sooner with the changes. We took the geometric mean of two rounds for each
workload. For the total we summed the five times within each round first, so the longer SDK and shell
scripts carry more weight. Percentages use unrounded times. Two rounds give limited evidence about
small differences, especially for individual steps.

- In [Node.js](../eng/a64x/bench/node/node-bench.sh), [zlib.js](../eng/a64x/bench/node/zlib.js)
  exercises gzip and Brotli. It took 20.50%, 21.63% and 23.45% less time respectively in table order.
  Subtracting that step from each run still left reductions of 2.6%, 5.5% and 6.4%.
- The [SDK script](../eng/a64x/bench/sdk-bench.sh) ran about 77% fewer interpreter stretches on all
  three hosts. A stretch can cover many guest instructions. On .NET 10 JIT, build and rebuild together
  went from 101.41 to 98.45 seconds.
- Some steps took longer in both rounds. In the [shell script](../eng/a64x/bench/os/shell-work.sh),
  the two `md5sum` runs together rose from 5.56 to 5.99 seconds on .NET 10 JIT, and the two gzip runs
  rose from 12.95 to 13.42 seconds on Native AOT.

## What changed in the interpreter

The following observations come from individual experiments, disassembly and instrumented runs.
The table above measures the combination. The effects of individual changes cannot be added together.

### Staying in the decoded loop

1. **Compute the state address only on the branch path that uses it.** In the threaded interpreter
   each instruction form ends by jumping to the next handler. Moving the local in
   [the loop generator](../tests/Rulidot.GuestCpu.Test/LoopSourceTests.cs) let the x64 JIT avoid
   saving and restoring RBX in seven conditional branch forms. In `Form_Bcond` on .NET 11, the
   not-taken path lost a `push rbx`, the `lea` that computed the address and a `pop rbx`. The taken
   in-page path still checks interrupts and polling. This change alone reduced the sum of the 230
   handler sizes by 40 bytes on both JITs. Its effect on application times alone was inconclusive.
2. **Keep two target pages per set.** Two code pages 16 MiB apart used to map to the same entry.
   Repeated calls and returns could evict the other page on every transfer. The
   [page lookup](../kernel/cpu/CpuEngine.Interpreter.Threaded.cs) now has 2,048 sets of two entries,
   still 4,096 entries in total. Both ways are checked on invalidation. In an isolated .NET 11 JIT
   test alternating between two pages 16 MiB apart, the median fell from 15.08 to 3.65 ns per
   instruction. Adjacent pages took 3.42 and 3.45 ns. Four pages 8 MiB apart took 5.6% longer by
   the median paired ratio. The benefit depends on the distribution of targets.
3. **Resume at the decoded instruction.** The [interpreter](../kernel/cpu/CpuEngine.Interpreter.cs)
   keeps `Lap.Current` across loop boundaries. A decoded op occupies 16 bytes for a four-byte guest
   instruction. Shifting the op address right by two and adding a page-specific bias gives the guest
   PC, including at the end-of-page sentinel. Only decode and the slow path need the original bytes.
   [Tests](../tests/Rulidot.GuestCpu.Test/DecodedFormTests.cs) exercise high PC bits, page collisions
   after remapping, and resumption after a fault.

### Avoiding a return to the word interpreter

4. **Call the existing FP and SIMD helpers from a decoded form.** In a separate `zlib.js` trace,
   241.7 million of 243.9 million instructions reaching the generic slow form belonged to this group.
   `FADD`, `FCMPE` and `UCVTF` alone accounted for about 78% of those slow instructions. The new
   `Vector` form passes `ref lap->F` so a reference to a stack local does not prevent a tail jump.
   Restricted instruction sets and unhandled words still use the word interpreter. A differential
   check of 19,307 words with five inputs each compared registers, flags, exit reason and remaining
   budget with the existing word interpreter. This checks consistency with that implementation.
5. **Decode post-indexed 128-bit stores.** A gzip trace found about 3.42 million instances of
   `STR Qn, [Xm], #16` on the slow path. The [decoder](../kernel/cpu/CpuEngine.Interpreter.Decode.cs)
   keeps the signed offset. The fast path needs a writable translation covering all 16 bytes and
   updates the base register after both stores. Tests cover a fault on the second page, no partial
   write or writeback, and a successful retry.

### Bounding slot bookkeeping

6. **Reuse the code slot age byte to track membership.** Repeated eviction and refill used to append
   the same slot index to `_filledSlots` over and over. The [engine](../kernel/cpu/CpuEngine.cs)
   stores the age plus one while listed. The maximum age wraps to zero and can still produce a
   duplicate, which the address-space switch already tolerates. With two code pages, a one-page
   decode limit and 1,048,576 visits, the measured thread's managed allocations after warm-up fell
   from about 16 MiB to zero. The [regression test](../tests/Rulidot.GuestCpu.Test/AddressSpaceTests.cs)
   checks that 65,536 more visits after warm-up allocate less than 64 KiB.

Across the five real workloads the difference in mean host allocations for each workload and host
was within 1 MiB, at the log's whole-MiB resolution. The much larger drop from 1,151,816 to 103,048
managed bytes when creating and disposing of a warm interpreter belongs to the
[earlier TLB change](guest-cpu-engine.md#sharing-the-slot-historys-mapping-with-the-tlb).
That moved storage into a native mapping which grew by 1 MiB at the default TLB size.

## Redis and PostgreSQL

These tests used a host client and a guest server. The rates include the guest OS, vsock forwarding
and client overhead. We estimated the **seconds to serve a fixed mix** by dividing the request count
for each operation by its measured rate, then adding the times within a run. The table gives the
geometric mean of six runs. It excludes initialization, warm-up, validation and shutdown.

A third build (`extra`) added two forms for loads into the zero register and one for `DC ZVA` on
top of `six`. These three forms were experiments and are absent from #89. “Six faster” counts the
rounds in which `six` beat `base`. The last column compares `extra` with `six`.

| Service | Host | Baseline s | Six s | Six vs baseline | Six faster | Extra s | Extra vs six |
|---|---|---:|---:|---:|---:|---:|---:|
| Redis | .NET 10 JIT | 12.893 | 12.381 | −3.97% | 4/6 | 13.660 | +10.33% |
| Redis | .NET 10 Native AOT | 10.456 | 10.928 | +4.52% | 3/6 | 11.060 | +1.21% |
| PostgreSQL | .NET 10 JIT | 8.075 | 7.975 | −1.23% | 4/6 | 7.707 | −3.37% |
| PostgreSQL | .NET 10 Native AOT | 7.345 | 7.394 | +0.68% | 3/6 | 7.739 | +4.66% |

The JIT runs favored the six changes on average. On Native AOT, each service took less time in
only three of six rounds. The extra forms had cut the SDK script by 1.53% on Native AOT in a
separate two-pair comparison, but Redis GET throughput fell 19.95% relative to `six` in this test.
The [individual rates and run order](perf/interpreter-databases.csv) let readers inspect the spread
or calculate a different mix.

- **Redis 7.0.15.** With AOF and RDB persistence off, `redis-benchmark` ran 50 clients and 20,000
  requests each for PING_MBULK, SET, GET, INCR, LPUSH and LRANGE_100. We checked command counts,
  failures and rejections.
- **PostgreSQL 17.12.** Each run started with a fresh scale-1 database. `pgbench` used four clients,
  one thread, the simple protocol and fixed seeds. We measured 4,000 select-only transactions after
  200 warm-ups and 600 standard transactions after 40 warm-ups. We checked transaction failures,
  history rows and balances. Data and WAL were in guest tmpfs with `fsync` and `synchronous_commit`
  on. This setup cannot predict durable storage performance.
- We ran one guest at a time on Debian 13 arm64 with 1,536 MiB. The client ran on logical CPU 0.
  The server alternated between CPUs 1 and 2. Each of the six possible orders of the three builds
  occurred once per service and host. The CSV records requests/s or transactions/s, with unused
  columns empty. `fixed_s` is the sum described above.

## Experiments left out of the merge

The reference for the following experiments was the six-change build. An **A/A** pair runs two
copies of the same binary to show how much the measurement can vary without a code change.

### Cache size and handler placement

The two-way table helps find a branch target. A separate limit controls how many pages retain
decoded instructions. Raising `RULIDOT_CPU_DECODED_PAGES` from 2,048 to 8,192 on Native AOT reduced
code slot fills from about 88,000 to 63,000 during `dotnet --version`, project creation and restore.
Peak working set rose from 348–351 MiB to 499–501 MiB, and neither of two runs finished sooner.

Preparing 48 frequently used forms first changed where the JIT put the handlers. In a repeat of the
five full scripts on .NET 10 JIT, the total went from 423.526 to 423.216 seconds (−0.07%).
The A/A difference was +0.19%. The shell script got slower in both rounds. This run used fresh
baselines, so its absolute times differ from the first table.

### Combining a compare with a conditional branch

A prototype selected a combined entry point when both a `CMP` and its following `B.cond` had been
decoded on the same page. The branch remained independently addressable. Rewriting it invalidated
the preceding compare too. With one instruction left, the interpreter had to stop before the branch
with NZCV set. Separate counter runs found 7.28 opportunities to skip a dispatch per 100 guest
instructions for Node.js and 6.41 for the SDK, including startup in each short run.

We compared three ways of executing the pair. The first inlined the branch and decremented the
budget twice. The second jumped to the shared `Form_Bcond` handler. The third tested for a
one-instruction budget and otherwise subtracted two at once.

| .NET 10 JIT | x64 instructions, fall-through / taken | Added handler bytes | Node.js CPU time | SDK CPU time |
|---|---:|---:|---:|---:|
| Separate forms, A/A timing | 48 / 60 | 0 | −0.45% | +0.30% |
| Inlined branch | 47 / 59 | 992 | +0.24% | −0.05% |
| Shared branch handler | 45 / 57 | 452 | +0.68% | −1.84% |
| Subtract two at once | 44 / 56 | 992 | −0.49% | −0.86% |

The instruction counts follow one path through x64 disassembly for a 64-bit register compare, an
in-page target, at least three instructions left and no interrupt or poll. They include the jump
to the next form. Added bytes cover **all four** new handlers. The counts are static and do not
measure instructions retired or prediction misses.

The timings here are host process CPU time for just the second and third `bench.js` runs together
or the first C# compilation after warm-up. Each change is the geometric mean of paired time ratios.
We ran two pairs per case, then two more SDK pairs for the shared handler, the single subtraction
and A/A after seeing the first results. Both variants reduced SDK time in all four pairs, but the
individual A/A differences ranged from −3.03% to +3.33%. The shared handler slowed Node.js in both
pairs.

On Native AOT the single subtraction looked more promising in **engine-only** tests. Across 48 groups
(all 24 orders of two identical baselines and the two candidate binaries on each of two CPUs), median
paired thread CPU time per guest instruction fell 12.46% on a repeating sequence with a predictable
branch and 6.86% on a mixture of four compare forms. A load-only control changed by −0.06%.
The corresponding A/A differences were −4.68%, −2.45% and +3.70%. Full Native AOT application runs
would be needed to judge this change.

Four other C# rewrites of subtraction flags reduced the x64 JIT size of `Form_Cmp64` from 122 bytes
to as little as 106. All four slowed the mixed instruction test. Shorter generated code alone was a
poor selection criterion.

## How to repeat the comparison

The host was Linux x64 on an AMD EPYC 9V74 with three visible logical CPUs, a two-CPU quota and
8 GiB of memory. Both builds used `DOTNET_PROCESSOR_COUNT=4` and SDK 10.0.405 in Release mode.
The same .NET 10 CLI ran on .NET 10.0.16 and .NET 11.0.1 with tiered PGO off. Only the CPU DLL
differed between the JIT builds. Each JIT process compiled the same Wasm file at startup. Native AOT
used .NET 10.0.16 for `linux-x64`, `RulidotAot=true` and x86-64-v3. Each build linked its own saved
kernel assemblies. To repeat the controlled comparison, use the baseline `eng/aot-pgo.mibc` in both
publish trees. See [building the CLI and saved assemblies](development.md). The CSV host labels
`jit10`, `jit11` and `aot10` identify these three configurations.

For the five scripts we started a fresh pair of processes and single-CPU guests together, pinned them
to logical CPUs 1 and 2, then exchanged CPUs in round two. The workload and host order also reversed.
The processes shared host resources. Load and clock frequency could change when one finished first.

For example, to run the Node.js workload once from a checkout, set `NODE_ARM64` to the directory
containing the unpacked Linux arm64 distribution and have the Debian image available locally.
The separate Wasm copy keeps the JIT run from picking up a saved assembly beside it.

```sh
export DOTNET_PROCESSOR_COUNT=4
dotnet build src/Rulidot.Cli -c Release
work=$(mktemp -d)
cp kernel/unkernel.wasm "$work/guest.wasm"
RULIDOT_PROFILE=1 RULIDOT_CPU_TIMES=1 taskset -c 1 \
  dotnet src/Rulidot.Cli/bin/Release/net10.0/Rulidot.Cli.dll \
  --cpu-engine interpreter --kernel "$work/guest.wasm" --no-net -v \
  --distro debian --mem 2048 --mount "$PWD/eng/a64x/bench:/b:ro" \
  --mount "$NODE_ARM64:/node:ro" --exec 'sh /b/node/node-bench.sh /node'
```

For the other scripts keep the benchmark directory mounted at `/b` and replace the Node.js mount
and guest command as follows. The SDK needs the unpacked Linux arm64 SDK mounted read-only at `/sdk`.

| Workload | Distro | MiB | Guest command |
|---|---|---:|---|
| SDK | debian | 2048 | `sh /b/sdk-bench.sh /sdk /tmp/w && cat /tmp/w/out.log` |
| [Debian programs](../eng/a64x/bench/programs.sh) | debian | 1024 | `sh /b/programs.sh debian 1` |
| BusyBox programs | none | 1024 | `sh /b/programs.sh base 1` |
| Shell | none | 1024 | `sh /b/os/shell-work.sh` |

Use the scripts' `total` for Node.js and the SDK and the sum of timed steps for the other three.
Check exit codes, output digests and the generated SDK application's `Hello, World!`. In the host
log look for zero instructions in blocks, 100% interpreted and forms running as methods that jump to
one another. In the workload CSV, `guest_ms` is the time used in the first table. Host CPU time,
engine time, guest instruction counts, stretches, managed allocations and peak working set cover
the whole process run, including startup.
