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

## Scalar FP forms, dispatch order, decoded pages and TLB conflicts

A later survey looked for the time the interpreter still loses. Four changes from it are in
[#119](https://github.com/mayuki/Rulidot/pull/119), measured here against
[`ad83aef`](https://github.com/mayuki/Rulidot/commit/ad83aeff39541e48ebef6ea40b779fd3f0cc920c).

The host was a shared Linux x64 VM with four logical CPUs of a 2.1 GHz Xeon and transparent huge pages
set to `madvise`. One binary took between 15.9 and 23.6 seconds for the same script from one run to the
next there, so runs made one after another could not be compared. Instead all builds of a comparison ran
**at the same time, pinned to one logical CPU**, and we compared host process CPU time (user plus system)
round by round. Each cell is the median over the rounds of the changed build's time divided by the
baseline's, as a change. The value in parentheses is the same ratio for a second copy of the baseline
(A/A) in the same rounds. The CPU time includes compiling the Wasm kernel at start on the JIT hosts and
booting the guest, which every build does alike.

| Guest workload | Rounds | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
|---|---:|---:|---:|---:|
| Node.js 22.12.0, [whole script](../eng/a64x/bench/node/node-bench.sh) | 2 | −8.3% (0.0%) | −7.7% (+0.6%) | −6.5% (+0.3%) |
| [zlib.js](../eng/a64x/bench/node/zlib.js) alone | 3 | −18.1% (+1.0%) | −20.8% (0.0%) | −14.2% (+0.3%) |
| Short shell script | 3 | −2.1% (+0.2%) | −1.5% (−0.3%) | −1.2% (+0.1%) |
| .NET SDK 10.0.405, [whole script](../eng/a64x/bench/sdk-bench.sh), per guest instruction | 2, and 3 on Native AOT | −1.2% (+0.5%) | −1.6% (+0.1%) | −2.5% (−0.3%) |

The changed build was below the baseline in every round of every cell but one: an SDK round on Native
AOT at +0.7%, in a run that executed 9% more guest instructions than its baseline. All steps exited with
zero and all output digests matched. The short shell script is the loop, awk, sort, md5sum and gzip steps
of the [shell script](../eng/a64x/bench/os/shell-work.sh) at about a quarter of their sizes. The SDK script
runs between 29 and 38 billion guest instructions depending on the run, so its row divides CPU time by
the instructions the host counted. For Native AOT the static profile was the baseline's in both builds.
With the profile made again, as merged, the four rows were −8.5%, −20.8%, −1.5% and −1.7%, and every
round was below the baseline.

1. **Decode scalar floating point into forms of its own.** The `Vector` form (item 4 above) reaches the
   word interpreter's FP helpers from the decoded loop. In a profile of `zlib.js` that path cost about
   12 ns for each of 232 million scalar FP instructions. [Nineteen kinds](../kernel/cpu/CpuEngine.Interpreter.FpForms.cs)
   now cover add, subtract, multiply, divide, compare, `FMOV`, `FABS`, `FNEG`, `FCSEL`, `FSQRT`, the fused
   multiplies and the conversions to and from integers. A form computes with the host's arithmetic only
   when FPCR is zero, no operand is a NaN or an infinity, and the operation raises no flag that is not
   set already: it is exact, or it is inexact and FPSR.IXC is set. In the Node.js script 99.96% of scalar
   FP instructions ran with IXC set. Every other case goes to the same helper as before, so a form never
   writes FPSR. [Tests](../tests/Rulidot.GuestCpu.Test/FpFormTests.cs) run every such instruction over
   edge operands, FPCR and FPSR states in each of the three loops and compare the whole register file
   with the word interpreter. By itself this change took 16 to 21% off `zlib.js` and 6 to 7% off the
   Node.js script. `FMADD` and `FNMSUB` with IXC clear try the form first and went from 10.9 to 12.4 ns.
   The forms use 19 of the values of the one-byte `Kind`, of which four are left.
2. **Add the handler base to the op's offset, not the offset to the base.** `NextForm` in the
   [threaded interpreter](../kernel/cpu/CpuEngine.Interpreter.Threaded.cs) now computes
   `op->Form + lap->Forms`. The .NET 10 JIT and Native AOT then emit `movsxd rax, [op]`, `add rax, [lap]`
   and the jump, one instruction fewer at the end of every form. .NET 11 already produced that code. By
   itself this took 1.3 to 1.7% off the short shell script on Native AOT in eight of eight rounds.
3. **Keep the decoded ops in one range of large pages on Linux.** Each code page's ops were a 20 KiB
   block of their own, and the 2,048 pages a large program fills covered about five times what a
   2,048-entry host TLB maps in 4 KiB pages. The [decoder](../kernel/cpu/CpuEngine.Interpreter.Decode.cs)
   now maps one range with 32 KiB for each code page and asks for huge pages
   (`RULIDOT_CPU_HUGEPAGES=0` leaves 4 KiB pages). Only the SDK is large enough to notice. By itself
   the change took 1 to 2% off its time per guest instruction. Peak working set with every page decoded
   was 702 to 711 MiB after and 706 to 712 MiB before. Windows and macOS keep the separate blocks.
4. **Keep the TLB entry that another page evicts.** The software TLBs are indexed by 16 bits of the
   page number, so two pages a multiple of 256 MiB apart share an entry. When a program used such a pair
   in turn, every access walked the guest's page tables again. V8's heap chunks, glibc's arenas and
   thread stacks produce such pairs at random, and about one run of `bench.js` in 40 lost 6 to 11% to them.
   An evicted entry now moves to a [second table](../kernel/cpu/CpuEngine.TlbSecond.cs) of 256 entries
   for reads and 256 for writes, indexed by a hash of other bits, and a miss looks there before it walks
   the page tables. Everything that empties a TLB entry empties the kept one too
   ([tests](../tests/Rulidot.GuestCpu.Test/TlbSecondTests.cs)). A miss on such a pair fell from 57 to
   12 ns in the interpreter, from 66 to 46 ns in machine code and from 111 to 93 ns in blocks made as
   CIL. In the runs above `zlib.js` went from more than 200,000 TLB fills to about 32,000.
   `RULIDOT_CPU_TLB_SECOND=0` turns the table off.

The interpreter is also the first tier of the other engines, and they share the TLBs, so we ran them too.
The cells have the same meaning as above, from three rounds unless a cell says otherwise. The shell
script here is the whole one.

| Engine | Host | Shell script | Node.js script | .NET SDK, per guest instruction |
|---|---|---:|---:|---:|
| Machine code | .NET 10 JIT | +0.6% (+0.3%), 9 rounds | −1.8% (+0.1%) | −0.1% (−0.3%), 2 rounds |
| Machine code | Native AOT, baseline's profile | +0.3% (+0.2%) | +0.5% (+0.1%), 8 rounds | +1.4% (+0.4%) |
| Machine code | Native AOT, as merged | +0.2% (+0.2%) | +0.3% (+0.1%), 8 rounds | −0.1%, 9 rounds |
| Machine code | .NET 11 JIT | +0.1% (0.0%) | 0.0% (−0.4%), 8 rounds | +0.2% (0.0%) |
| Blocks made as CIL | .NET 10 JIT | 0.0% (−0.1%) | +0.2% (+0.2%) | not run |
| Blocks made as CIL | .NET 11 JIT | −0.1% (−0.3%) | −0.3% (−0.1%) | not finished |

No cell is resolved from its A/A difference except Node.js on machine code with the .NET 10 JIT, which
was below the baseline in three of three rounds. The second table held that script's TLB fills at about
180,000, where the baseline had between 420,000 and 520,000 there and up to 1,000,000 on the .NET 11 JIT.
The individual rounds of the shell script on that host ranged from −1.7% to +1.7% for the changed build
and from −1.4% to +1.9% for the second baseline.

The SDK on machine code with Native AOT needed more rounds. In the first three, both changed builds were
above the baseline in every round, the merged one by +0.7% to +1.1%, while the second baseline ranged
from −0.2% to +1.8%. Six more rounds ran the merged build beside itself with `RULIDOT_CPU_TLB_SECOND=0`
and with `RULIDOT_CPU_FP_FORMS=0`. They gave −0.7%, −0.5% and −0.9% against the baseline, so neither
feature costs time on that path, and the nine rounds of the merged build together give −0.1%. Node.js
there was above the baseline in seven of eight rounds for the merged build, by a median of +0.3%. Eleven
more rounds, with both executables built again from
[`3317127`](https://github.com/mayuki/Rulidot/commit/3317127), gave −0.6% (+0.3%), so we read that as
noise too. In those rounds one baseline run had 8.2 million TLB fills and one run with the second table
off had 6.1 million. The changed build stayed between 177,000 and 183,000. With blocks made as CIL, one
SDK guest takes more than six CPU minutes and 1.7 GiB, and we stopped its comparison before a round ended.

The interpreter on Native AOT was measured again on those two executables, as merged: −8.8% (+0.2%) for
the Node.js script, −24.5% (−0.1%) for `zlib.js` and −3.1% (0.0%) for the short shell script.

We did not run Windows, macOS, an arm64 host or the hypervisor. The host had no KVM.

## AdvSIMD on whole vectors

After #119 the interpreter still ran most AdvSIMD instructions a lane at a time. It copied the
registers, looped over the elements, and widened each element to 128 bits or handed it to the
soft-float. Only the three-register integer instructions of `ThreeSameWhole`, the `REV` family and
the lanes of vector `FADD`, `FSUB`, `FMUL` and `FDIV` used the host's arithmetic. One `UQADD V.16B`
cost between 210 and 330 ns and one `FSQRT V.4S` between 310 and 440 ns, where `ADD V.16B` cost 6.

[#122](https://github.com/mayuki/Rulidot/pull/122) adds one decoded form, `VecWhole`
(`CpuEngine.Interpreter.SimdWhole.cs`), measured here against
[`f75e466`](https://github.com/mayuki/Rulidot/commit/f75e466). The decoder gives the form to about
sixty kinds of instruction, and the form computes each on the whole register with `Vector128`:

- **Copies.** `DUP`, `INS`, `UMOV`, `SMOV` and `MOV` of an element, `EXT`, `TBL` and `TBX`, `UZP`,
  `TRN`, `ZIP`, and the immediates (`MOVI`, `MVNI`, `ORR`, `BIC`, `FMOV`), whose 64 bits the decoder
  makes once.
- **Integer arithmetic.** Halving and saturating adds and subtracts, absolute differences, `MLA` and
  `MLS`, the pairwise add, maximum and minimum, the long, wide and narrowing-high forms (`UADDL`,
  `UMLAL`, `UABAL`, `UADDW`, `ADDHN` and their kin), multiplies by an element, `ADDLP` and `ADALP`,
  `CNT`, `NOT`, compares with zero, `ABS`, `NEG`, `XTN`, the sums and extremes across lanes, and the
  scalar `ADD`, `SUB`, compares and saturating adds.
- **Shifts by an immediate.** `SHR`, `SRA` and their rounding forms, `SRI`, `SHL`, `SLI`, `SHRN`,
  `RSHRN`, `SSHLL` and `USHLL`, on vectors and on `D`.
- **Floating point.** `FADD`, `FSUB`, `FMUL`, `FDIV`, `FMLA`, `FMLS`, the compares, `FMAX`, `FMIN`,
  `FMAXNM`, `FMINNM`, `FADDP`, `FABS`, `FNEG`, `FSQRT`, `SCVTF`, `UCVTF`, `FCVTZS`, `FCVTZU`, and
  `FMUL`, `FMLA` and `FMLS` by an element.

The floating-point instructions follow the rules of the scalar FP forms above. The host's arithmetic
runs only when FPCR is zero and every lane's result is one the guest would get: normal or zero for a
sum, inside the range where no underflow can show for a product or a quotient, no NaN for a compare
or a maximum. While the guest's inexact flag is clear only exact results count, and the fused
multiplies and the square root wait for the flag to be set. A register of two singles has its unused
half filled with 1.0 so that it can raise nothing. When any lane fails a condition the form leaves
the whole instruction to the `Vector` form, which runs it from its word as before.

The decoder makes the form where the interpreter is the engine: `--cpu-engine interpreter`, and a
process that can have no other engine. In the first tier of the machine code and of the blocks made
as CIL the same words stay the `Vector` form's, for the reason measured under "Why the form is the
interpreter engine's alone" below. `RULIDOT_CPU_VEC_FORMS=0` turns the form off, and
`RULIDOT_CPU_VEC_FORMS=1` turns it on in every engine.

An earlier attempt put whole-vector cases inside the lane-by-lane code and slowed the instructions it
did not cover. This one is a separate form chosen at decode time, so the lane-by-lane code and its
callers are as they were, and the word interpreter stays the reference that the form is tested
against. `Kind` has 253 of its 256 values in use now: the sixty instructions share one value and a
second switch inside the form.

Three smaller changes are in the same pull request:

- **Halves without `Vector64`.** The first version took and joined the halves of a register with
  `GetLower`, `WithUpper` and `Vector128.Create(Vector64, Vector64)`. On x64 that sent values through
  memory, and a typical instruction of the form took 12 ns. With a constant mask and
  `Sse2.UnpackLow` and `UnpackHigh` in their place it takes 7.
- **The lane helpers inlined.** What stays lane by lane is the shifts by a register, `SQDMULH` and
  the other saturating multiplies, saturating shifts and narrowing, `CLS`, `CLZ`, `RBIT`, `PMUL`, the
  rounding and estimate instructions of floating point, `FCVTN`, `FCVTL`, `FMULX`, the pairwise and
  across-lanes maxima of floating point, the fixed-point conversions and a few more. Their helpers
  (`El`, `SetEl`, `MaskOf`, `Wide`) switch on the element size, which the JIT and the Native AOT
  compiler both rate too costly to inline, so every lane paid several calls. They are now marked for
  inlining.
- **The exactness check inlined.** The scalar `FADD` and `FSUB` forms call `IlTranslator.Rounded`
  only while the guest's inexact flag is clear. A compiler whose profile held no count for that call
  left it a call, and the form then kept a frame and three saved registers on every instruction.
  The profile collected for this change did that to `FADD` of doubles on Native AOT (2.5 to 3.5 ns),
  as the baseline's profile already did to `FSUB`. The method is now always inlined, which also took
  `FADD D` from 3.7 to 2.6 ns on the JIT hosts.

### What the workloads run

A counter in the lane-by-lane code showed how little of each workload is vector code that reached it,
and which instructions that is:

| Guest workload | Guest instructions | Lane by lane before | Most frequent |
| --- | ---: | ---: | --- |
| `zlib.js` | 5.78 G | 9.4 M (0.16%) | `USHR V.2S` 57%, `ADD D` 11%, `MVNI`, `UQSUB V.8H`, `UADDW` |
| Node.js script | 14.7 G | 32.6 M (0.22%) | `EXT V.16B, #8` 33%, `USHR V.2S` 16%, `MOV D, V.D[1]`, `DUP V.16B, W` |
| Short shell script | 6.08 G | 7.8 M (0.13%) | `UQSUB H` 49%, `DUP V.16B, W` 28%, `MOVI` 19% |
| .NET SDK | 28.8 G | 85.3 M (0.30%) | `MOVI V.2D, #0` 25%, `UMOV X, V.D[1]` 15%, `CNT` with `ADDV` 11% |

The form covers all of these except `USHL`, which is 0.26% of the SDK's count. These workloads can
therefore gain only a few percent. The larger gain is for guest code that is mostly vectors.

### One instruction at a time

A freestanding guest program ran each instruction 16 times in a loop of 100,000 iterations and
timed the loop with the guest's clock. Each cell is nanoseconds per instruction before and after,
the least of nine or more rounds from three or four processes of each build. The loop's own
instructions are included. The builds are `f75e466` and `f21951f`, the branch before it merged main.

| Instruction | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
| --- | ---: | ---: | ---: |
| `USHR V.2S, #10` | 34.0 → 8.0 | 32.7 → 7.5 | 35.6 → 7.5 |
| `USHR V.16B, #7` | 169.5 → 8.0 | 119.0 → 7.4 | 183.6 → 7.5 |
| `SHRN V.8B, V.8H, #4` | 85.4 → 7.1 | 77.8 → 7.3 | 89.9 → 6.9 |
| `USHLL V.8H, V.8B, #0` | 66.2 → 6.8 | 49.3 → 7.1 | 66.7 → 6.6 |
| `DUP V.16B, W` | 50.6 → 6.7 | 30.9 → 6.3 | 50.4 → 6.3 |
| `UMOV X, V.D[1]` | 16.6 → 6.2 | 14.5 → 6.8 | 17.3 → 5.9 |
| `MOVI V.2D, #0` | 18.8 → 6.2 | 15.9 → 6.7 | 18.8 → 5.9 |
| `EXT V.16B, #8` | 31.4 → 6.5 | 27.1 → 7.2 | 32.2 → 6.5 |
| `TBL V.16B` (one register) | 34.4 → 6.3 | 32.1 → 6.8 | 35.7 → 6.3 |
| `ZIP1 V.16B` | 90.1 → 7.7 | 51.9 → 7.9 | 84.5 → 7.7 |
| `UQSUB V.8H` | 168.8 → 7.3 | 149.8 → 6.8 | 170.4 → 6.9 |
| `UQSUB H` (scalar) | 32.6 → 7.6 | 28.3 → 8.0 | 35.2 → 7.5 |
| `ADD D` (scalar) | 28.7 → 6.5 | 30.3 → 7.0 | 29.0 → 6.2 |
| `UABD V.16B` | 295.5 → 6.3 | 163.0 → 7.3 | 298.1 → 6.2 |
| `ADDP V.16B` | 303.5 → 13.1 | 175.9 → 11.9 | 316.9 → 13.3 |
| `UADDW V.4S` | 68.5 → 7.3 | 64.4 → 6.9 | 69.2 → 7.0 |
| `UMLAL V.4S` | 68.7 → 11.4 | 64.0 → 10.4 | 70.1 → 11.1 |
| `CNT V.8B` | 21.8 → 7.9 | 19.7 → 7.7 | 21.3 → 8.3 |
| `CMEQ V.16B, #0` | 162.6 → 6.8 | 79.4 → 7.3 | 168.9 → 6.8 |
| `XTN V.8B` | 56.5 → 6.2 | 51.9 → 6.5 | 58.4 → 6.0 |
| `ADDV B, V.8B` | 58.3 → 6.5 | 42.2 → 7.1 | 61.6 → 6.5 |
| `UMAXV B, V.16B` | 87.2 → 7.6 | 62.1 → 7.5 | 87.5 → 7.2 |
| `MUL V.4S, V.S[1]` | 51.9 → 7.1 | 49.9 → 7.2 | 54.2 → 7.1 |
| `FADD V.4S` | 80.4 → 9.2 | 80.4 → 8.8 | 82.8 → 9.3 |
| `FMUL V.2D` | 45.5 → 8.5 | 41.1 → 8.1 | 43.5 → 8.0 |
| `FMLA V.4S` | 264.3 → 9.6 | 273.5 → 10.4 | 216.3 → 9.9 |
| `FMAX V.4S` | 183.8 → 9.3 | 179.7 → 9.0 | 181.2 → 9.3 |
| `FCMGT V.4S` | 154.9 → 10.0 | 148.6 → 8.8 | 137.9 → 9.3 |
| `FSQRT V.4S` | 321.2 → 8.6 | 314.1 → 8.5 | 436.6 → 8.7 |
| `FCVTZS V.4S` | 99.7 → 11.3 | 103.7 → 10.9 | 90.3 → 11.4 |

All 82 instructions measured that have the form took between 2% and 47% of the time before on all
three hosts, and between 6 and 16 ns afterwards.

Instructions without the form, and three that other forms already ran, for comparison:

| Instruction | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
| --- | ---: | ---: | ---: |
| `SQDMULH V.4S` | 134.3 → 87.8 | 159.0 → 75.0 | 134.9 → 85.2 |
| `USHL V.4S` | 103.4 → 65.4 | 81.3 → 42.3 | 104.9 → 64.5 |
| `SQXTN V.8B` | 120.7 → 86.9 | 146.6 → 92.9 | 113.8 → 86.0 |
| `RBIT V.16B` | 59.2 → 59.4 | 57.9 → 58.6 | 60.2 → 63.9 |
| `CLZ V.4S` | 35.3 → 26.9 | 33.8 → 18.8 | 35.4 → 28.2 |
| `SQSHL V.4S, #3` | 80.6 → 59.4 | 90.3 → 45.8 | 75.2 → 58.7 |
| `FRINTM V.4S` | 128.5 → 121.9 | 121.6 → 120.1 | 122.3 → 114.2 |
| `FCVTL V.2D` | 65.4 → 63.3 | 64.4 → 65.7 | 56.6 → 58.2 |
| `FMAXV S, V.4S` | 116.4 → 118.2 | 119.3 → 125.4 | 93.8 → 101.4 |
| `SCVTF V.4S, #8` | 92.9 → 87.1 | 92.0 → 76.6 | 89.8 → 90.1 |
| `FCMGT S` (scalar) | 47.9 → 68.7 | 50.8 → 50.4 | 46.2 → 44.0 |
| `FMULX V.4S` | 195.6 → 198.2 | 203.4 → 189.8 | 175.2 → 162.9 |
| `ADD X` (for scale) | 1.1 → 1.1 | 1.2 → 1.2 | 1.1 → 1.1 |
| `ADD V.16B` (`ThreeSameWhole`) | 5.7 → 5.8 | 5.8 → 5.9 | 5.5 → 5.5 |
| `FADD D` (scalar FP form) | 3.7 → 2.6 | 2.5 → 2.1 | 3.7 → 2.6 |

The first six rows gain from the inlined lane helpers and `FADD D` from the inlined exactness check.
`FCMGT S` on the .NET 10 JIT is the one cell that is clearly slower. It took 67 to 71 ns in every
round of the full sequence, with tiered PGO on and off. A build of this change took 50 ns with tiered
compilation off and 47 ns when the benchmark ran that instruction alone, and the JIT reported the
same code sizes for the four methods involved in all of those runs. The cell is as it was without
the inlined lane helpers (49 ns). We did not establish the mechanism and read it as where the
runtime placed that code in that sequence, not as a cost that the change puts on the instruction.
The remaining differences in that table are inside what repeated runs of one build show (up to 8%).

### Workloads

The comparison ran as for #119: all builds of a cell at the same time on one logical CPU, host
process CPU time, the median over the rounds as a change against `f75e466`. For the SDK the value is
CPU time per guest instruction. The change is `f21951f`, the branch before it merged the kernel of
#120, and its Native AOT executable has the profile collected again on the changed code.

The interpreter as the engine:

| Guest workload | Rounds | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
| --- | ---: | ---: | ---: | ---: |
| `zlib.js` | 6 | −4.2% | −4.0% | −3.8% |
| Node.js script | 4 | −2.5% | −2.4% | −2.2% |
| Short shell script | 8 | −1.1% | −0.8% | −1.2% |
| .NET SDK, per guest instruction | 2 | −1.3% | −1.2% | −2.1% |

The changed build was below the baseline in each of the 60 rounds.

### Why the form is the interpreter engine's alone

The machine code and the blocks made as CIL run the interpreter as their first tier, on code that is
not hot yet. `f21951f` decoded the form there too, which is what `RULIDOT_CPU_VEC_FORMS=1` still
gives. Beside it ran the same build with `RULIDOT_CPU_VEC_FORMS=0`, which for the machine code is
what was merged. Each cell is the form off, and in parentheses the form in the first tier. For the
blocks made as CIL the first value is a build of `f21951f` whose decoder makes the form only where
the interpreter is the engine:

| Engine | Guest workload | Rounds | .NET 10 JIT | .NET 10 Native AOT | .NET 11 JIT |
| --- | --- | ---: | ---: | ---: | ---: |
| Machine code | Short shell script | 8 | 0.0% (+2.8%) | −0.5% (−0.5%) | −0.2% (+0.5%) |
| Machine code | `zlib.js` | 6 to 8 | −2.7% (−0.5%) | −0.8% (−0.4%) | +0.2% (0.0%) |
| Machine code | Node.js script | 6 to 8 | −0.3% (+0.2%) | −0.4% (−0.9%) | +0.1% (0.0%) |
| Machine code | .NET SDK, per guest instruction | 3 to 9 | not run | not run (−0.6%) | −0.2% (+0.1%) |
| Blocks made as CIL | Short shell script | 3 to 4 | not run | none there | +0.1% (−0.1%) |
| Blocks made as CIL | `zlib.js` | 3 to 4 | not run | none there | +0.1% (−0.9%) |
| Blocks made as CIL | Node.js script | 2 | not run | none there | not run (−0.7%) |

On Native AOT nothing separates the two, and the rounds of the blocks made as CIL are too few and
too far apart (−1.4% to +2.7% for `zlib.js`) to say that the form gave them anything. On the JIT
hosts the form in the first tier cost processor time:

- **The runtime has to compile it.** `WholeRun` is one method of 5 KB of IL. Timed alone with
  `RuntimeHelpers.PrepareMethod`, the JIT of .NET 10 and of .NET 11 took 5 to 7 ms for it at the
  first tier and 25 to 39 ms optimized (10 KB of machine code). A process that only starts the base
  system and runs `uname -r` compiled it at the first tier on every engine, because the C library
  there uses `DUP` and `MOVI`, and the summary of the JIT (`DOTNET_JitDisasmSummary`) showed both
  compilations in the shell script's run.
- **It shows in a short run.** With each thread's processor time read from `/proc` while the three
  builds ran together, the short shell script on machine code took +0.3% (.NET 10, 24 rounds) and
  +0.9% (.NET 11, 16 rounds) with the form in the first tier, and 0.0% and +0.4% with the form off.
  The guest's own threads took +0.3% and +0.6%, against 0.0% and 0.0% with it off. `zlib.js` on
  .NET 10 read +0.6% against +0.2% (12 rounds). That is 20 to 60 ms of a process of six to ten
  seconds. The Node.js script (a process of 22 to 25 s) and the SDK showed nothing.

So the decoder makes the form only where the engine makes no blocks. Measured again that way against
the same baseline, with the form in the first tier beside it, the short shell script on machine code
read −0.1% on .NET 11 and 0.0% on .NET 10 for the whole process (16 rounds each; +0.3% and +0.1%
with the form in the first tier), and the interpreter as the engine kept its gain (`zlib.js` on
.NET 11, 4 rounds: −5.3%, and −4.9% for `f21951f`).

One thing in the table above is not the change. On the .NET 10 JIT the runtime's tiered-compilation
thread took 0.9 to 1.3 s in most runs of the short shell script on machine code and 1.6 to 1.8 s in
some, whichever build ran: 4 of 30 runs of the baseline, 4 of 30 with the form in the first tier and
6 of 30 with the form off. One such run moves a round by 5%, and the medians of six or eight rounds
in the .NET 10 column are made of such rounds: four of the eight behind +2.8% read +5% to +6%, and
three of the six behind −2.7% read −5% to −8%. .NET 11 showed two such runs in 96.

### Start-up

`eng/bench check` on `start.base` (the CLI starts the base system and runs `uname -r`, with
`--precompile`), the branch as merged against `5ec378a`, 10 rounds, milliseconds before and after:

| Engine | 1 CPU | 2 CPUs |
| --- | ---: | ---: |
| Machine code | 368.9 → 371.4 | 447.7 → 451.3 |
| Blocks made as CIL | 417.9 → 409.5 | 492.3 → 496.2 |
| Interpreter | 361.3 → 367.0 | 431.8 → 426.5 |

Native AOT, 40 alternating pairs of each, medians:

| Engine | 1 CPU | 2 CPUs |
| --- | ---: | ---: |
| Machine code | 67.7 → 64.8 | 111.7 → 111.4 |
| Interpreter | 59.4 → 57.6 | 100.9 → 100.4 |

No difference is resolved. The spread of a cell of the first table is 2% to 6%, and the quartiles of
each pair of the second overlap. On Native AOT `--cpu-engine il` is the interpreter, because the
runtime compiles no dynamic methods there.

### After the merge of main

Main moved twice while this was measured, to the kernel of #120 (Linux 7.4) and to the blocks made
as CIL of #121. The branch merged both, and the saved kernel assemblies and the profile were saved
again. The Native AOT executable as merged against one of `5ec378a`:

| Engine | Guest workload | Rounds | Change |
| --- | --- | ---: | ---: |
| Interpreter | `zlib.js` | 6 | −4.1% |
| Interpreter | Node.js script | 3 | −2.5% |
| Interpreter | Short shell script | 8 | −1.0% |
| Machine code | Short shell script | 8 | −0.2% (−0.4%) |
| Machine code | `zlib.js` | 8 | −0.4% (−0.6%) |
| Machine code | Node.js script | 6 | −0.5% (−0.6%) |

In parentheses is the same executable with `RULIDOT_CPU_VEC_FORMS=1`. The interpreter was
below the baseline in each of its 17 rounds.

Timed one at a time on these two executables, the 82 instructions of the form took 6.0 to 13.3 ns,
3% to 52% of the time before. Scalar `FADD D` read 2.6 ns against 2.1. Its form is the same in both
but for the order of two blocks, which the compiler takes from the profile's counts: with this draw
of the profile the test for a sum that is zero is on the path of every other sum, and with the draw
of `5ec378a` it is off the path. The executable of `f21951f`, with its own draw, read 2.1 ns. The
scalar FP forms' speed on Native AOT moves by half a nanosecond with such draws, in both directions.

We did not run Windows, macOS, an arm64 host or the hypervisor. The host had no KVM. On an arm64
host the form runs the same `Vector128` code, which nothing here measured.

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

### Frames, checks, table sizes and whole-vector forms

The survey behind the four changes above tried more, on
[`4608f4a`](https://github.com/mayuki/Rulidot/commit/4608f4a) with the same simultaneous runs.
Ratios are CPU time relative to the baseline, so values below 1 are faster.

- **Forms without a stack frame.** Four designs kept the forms exact while avoiding the frame that a
  call to the slow path forces. They measured 1.00 to 1.02 on the shell script and 0.983 to 0.988 on
  three runs of `bench.js`. Variants that replaced a branch with a conditional move were 1.6 to 3.6%
  slower. A frame costs at most 2%, and staying exact used that up.
- **Smaller changes that resolved nothing.** Removing the count check at the end of a form, removing
  the load of `lap->Regs`, `CSEL` as a conditional move, other TLB sizes and the software TLBs on a
  huge page all stayed inside the A/A difference. A decoded-page limit of 8,192 took 0.5 to 0.9% off
  the SDK for 190 MiB more memory.
- **Crossing pages without the run loop.** Following a branch into another page inside the loop took
  1 to 2.3% off the shell script and 0.6% off Node.js, and added 0.8 to 0.9% to the SDK. A variant that
  skipped the interrupt check delayed interrupts by up to 8,192 guest instructions.
- **Vector instructions computed whole, inside the lane-by-lane code.** Computing `USHR` and similar
  instructions on the whole vector there took one of them from 164 to 5.6 ns and a further 3% off
  `zlib.js` and the shell script. The vector instructions it did not handle got slower (`UADDW` from
  44 to 63 ns). The decoded form under "AdvSIMD on whole vectors" above took its place.
- **Combined forms for instruction pairs** were only sized. The SDK costs 5.3 ns per guest
  instruction. By an estimate from samples (the host has no hardware counters), about 20% of its
  dispatches are mispredicted indirect jumps, against 2 to 8% in the other workloads. Fewer dispatches
  are the only lever found for that. Load pairs ranked above `CMP` with `B.cond`.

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

For example, to run the Node.js workload once from a checkout of that time (up to commit `8d2691d`), set `NODE_ARM64` to the directory
containing the unpacked Linux arm64 distribution and have the Debian image available locally.
The kernel was a WebAssembly file then, which the repository's history has and only such a checkout runs, and the separate copy keeps the JIT run
from picking up a saved assembly beside it.

```sh
export DOTNET_PROCESSOR_COUNT=4
dotnet build src/Rulidot.Cli -c Release
work=$(mktemp -d)
git show c973603:kernel/unkernel.wasm > "$work/guest.wasm"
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
