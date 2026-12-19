# cpu-bench: micro-benchmarks of the guest CPU engine

`kernel/cpu` translates AArch64 user code to the host's machine code
([docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md)). What it costs to run that code is measured with a guest
(`eng/a64x`, the workloads in `eng/a64x/bench`); this project measures the engine's own work around it with
BenchmarkDotNet: how long it takes and what it allocates on the runtime's heap. Not part of the solution, as
`eng/a64x` is not. The engine makes machine code on x64 (Linux, Windows) and arm64 (Linux, Windows, macOS).

```bash
dotnet run -c Release -- --filter '*'                    # all of them (BenchmarkDotNet's options follow --)
dotnet run -c Release -- --filter '*MakeBlocks*' --job short
DOTNET_TieredPGO=0 dotnet run -c Release -- --filter '*Interpreter*' --job short
dotnet run -c Release -- --filter '*FindBlocks*' --disasm --disasmDepth 3   # and the JIT's code for it (DisassemblyDiagnoser)
```

The guest is code made by the benchmark (`GuestCode.cs`): pages of blocks of eight instructions, each of which ends
in a branch to the next, 128 to a page. The engine is made as the kernel's host makes it (`KernelCpu`): it runs
everything itself, and makes machine code of code that has been reached eight times. The `Interpreter` benchmarks
use `CpuBackend.None` and run all guest instructions in the interpreter.

| Benchmark | What it measures |
|---|---|
| `NewEngine.MakeAndDispose` | An engine made and let go, before it has made anything |
| `Interpreter.MakeAndDispose` | Create and dispose of an interpreter after the process has prepared the forms |
| `Interpreter.Run` | Time per guest instruction on 32 pages of already decoded code |
| `Interpreter.ChangeAndRun` | Change one ADD immediate, revalidate the page and run that instruction |
| `MakeBlocks.MakeAll` | Every block of 1,024 pages made (131,072 blocks); `Hot=8` asks for each eight times, as code is counted till it is hot (`CpuEngineOptions.NativeHot`) |
| `FindBlocks.FindAll` | A block that is made, found again: what the engine does at every way out of generated code (a page's slot, the block by its pc) |
| `ChangedCode.ChangeAndBack` | A word of a block changes, the page is checked, the word changes back, the page is checked, the block is made again |
| `AnnounceCode.CodeChanged` | New code announced on one of several CPUs (IC IVAU): the page checked, and the other engines told (`CpuEnginePeers`) |

`Interpreter.Run` executes 28,672 instructions per invocation. Each of the 32 × 128 blocks takes its B.NE and
skips one of its eight instructions. Setup checks X0 and the final PC. Set `RULIDOT_CPU_THREADED=0` for
`LoopAlone` or `RULIDOT_CPU_OWN_JUMPS=0` for `Loop`. The allocation column counts managed memory. For the
cost of touching mapped pages, measure the change in resident memory with several live engines.

The CLI disables dynamic PGO. Set `DOTNET_TieredPGO=0` for the same JIT settings when comparing the
interpreter's forms. For a separate check of the branch layout, set
`DOTNET_JitDisasm='Form_AddImm32 Form_Eor32'` and run the benchmark in process with `--inProcess`.
On .NET 10 and 11 x64, the usual path after decrementing the count should fall through to the
indirect tail jump. Enabling PGO can reverse this branch even when the method's size stays the same.

`--disasm` writes what the JIT made of a benchmark and of what it calls, to the depth given, into
`BenchmarkDotNet.Artifacts/results/*-asm.md`: that is how the question for a block was found to store its answer
by a call of the runtime's write barrier (an `out` parameter), to call a helper of one shift and one mask, and to
look at the bounds of every probe (docs/guest-cpu-engine.md, A second pass, by a profile).

Where the host's CPUs are in a workload, generated code and the kernel with it, `perf` says: `perf record -e
cpu-clock -F 1999 -g -- dotnet Rulidot.Cli.dll ...` with `DOTNET_PerfMapEnabled=1` and
`DOTNET_EnableWriteXorExecute=0` in the environment (the runtime's own mapping of its code hides the methods'
names from `perf` otherwise); addresses without a name in `[JIT]` are generated code. For the samples of each
instruction of a method the JIT compiled, record with `-k 1` too (the runtime writes `/tmp/jit-PID.dump` beside its
perf map), then `perf inject --input perf.data --jit --output perfjit.data` and `perf annotate --stdio2 -i
perfjit.data --percent-limit 0.25 -M intel`: a sample is at the instruction behind the one that waited, mostly.
That is how the decoder was found to wait for its own stores (a struct written by the byte and read back whole).

What the engine allocates as it runs a guest's workload is better seen in the workload itself: the host's
`RULIDOT_PROFILE=1` prints the collections and what was allocated, `dotnet-gcdump` shows the heap by type, and an
EventPipe trace with the runtime's GC events at the verbose level (`DOTNET_EnableEventPipe=1`,
`DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:0x1:5`) has what was allocated by type, in samples of
100 KB, and why each collection came.
