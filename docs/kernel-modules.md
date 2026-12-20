# Built-in C# kernel modules

The standard Rulidot kernel uses a built-in C# module for its AArch64 CPU engine. Optional C#
libraries can register Linux initialization callbacks and read-only files in procfs. The modules
share the same per-CPU setup, memory attachment and shutdown protocol. The guest needs no .NET
installation.

The set of modules is fixed at build time. There is no `insmod` interface for DLLs or Linux
`.ko` files. A module runs with the privileges of the **host process**. Build only trusted code.

## Run the standard kernel

From the repository root with the .NET 10 SDK and runtime, run

```sh
dotnet run --project src/Rulidot.Cli -c Release -- \
  --cpus 2 --distro none --exec 'nproc; uname -m; uname -v'
```

Expect `2`, `aarch64` and the Linux build number. Use `--cpus 1` for the uniprocessor kernel.
Add `--cpu-engine interpreter` before `--exec` to disable translation of guest instructions into
host code. The shipped assemblies already contain the CPU module. Setting
`LinuxMachineOptions.UseKernelAssembly = false` compiles Wasm at startup and uses
`Rulidot.Kernel.Cpu.dll` beside the application.

`eng/update-kernel.sh` and `eng/update-kernel.ps1` refresh the checked-in assemblies and
Native AOT profile. To build a separate pair for local tests, run

```sh
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- --cpu-only
dotnet run --project src/Rulidot.Cli -c Release -p:RulidotKernelModules=cpu-only -- \
  --kernel artifacts/kernel-modules/cpu-only/unkernel --cpus 2 --distro none --exec 'nproc; uname -m'
```

## Include the example module

```sh
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release
dotnet run --project src/Rulidot.Cli -c Release -p:RulidotKernelModules=true -- \
  --kernel artifacts/kernel-modules/unkernel --distro none \
  --exec 'cat /proc/rulidot_hello /proc/rulidot_clock'
```

Example output

```text
Hello from a C# kernel module!
monotonic_ns 719930287
```

The [example](../kernel/samples/Example.cs) also logs `Rulidot C# example initialized` once
per boot. Read it with `dmesg` in the guest. The argument to `--kernel` is the base path. Its
saved assemblies, `unkernel.cil.dll` and `unkernel.smp.cil.dll`, each contain the kernel,
selected modules and base initramfs. Use the
default guarded memory and kernel function splitting. Rebuild after changes to the runtime,
kernel, linker, CPU or modules. The files under `kernel/` stay unchanged.

The CLI build property `RulidotKernelModules` skips the stock kernel package and the standalone
`Rulidot.Kernel.Cpu.dll`. On CoreCLR the path selects the kernel, so an ordinary CLI build
can also run either set of assemblies. Omit the property for stock builds and packaging.

## Native AOT

CoreCLR JIT-compiles the saved CIL. Native AOT compiles the modules and kernel ahead of time
with the CLI. On Linux x64 with the [Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/),
publish the standard executable with the checked-in assemblies and profile.

```sh
dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -o artifacts/kernel-modules/standard-native
artifacts/kernel-modules/standard-native/Rulidot.Cli --cpus 2 --distro none --exec 'nproc; uname -m'
```

For the separate builds, generate the desired pair of assemblies above before publishing.

```sh
dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -p:RulidotKernelModules=cpu-only -p:RulidotAotPgo=false -o artifacts/kernel-modules/cpu-only/native
artifacts/kernel-modules/cpu-only/native/Rulidot.Cli --kernel artifacts/kernel-modules/cpu-only/unkernel \
  --cpus 2 --distro none --exec 'nproc; uname -m'

dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -p:RulidotKernelModules=true -p:RulidotAotPgo=false -o artifacts/kernel-modules/native
artifacts/kernel-modules/native/Rulidot.Cli --kernel artifacts/kernel-modules/unkernel \
  --distro none --exec 'cat /proc/rulidot_hello /proc/rulidot_clock'
```

The executable runs only its linked kernels. For an experimental build in the checkout,
specify the matching base path to avoid auto-selecting the stock kernel. If both the executable and the working directory
are outside the checkout and the host finds no other kernel, omit `--kernel`. The CPU engine
can still translate AArch64 user code at runtime independently of .NET's JIT.

## How the CPU is linked

1. [The Linux build](../eng/build-kernel.sh) runs the module linker with `--emit-cpu`.
   [CpuContract](../eng/kernel-modules/CpuContract.cs) reads the patched `include/kw_emu.h`
   and generates an archive input for the twelve Linux CPU operations. Clang checks the C
   declarations. For example, the kernel's `kw_run` calls `rulidot_cpu.Run`.
   The Linux layouts, the ABI version check, the profiler stub and a 4 KiB message page remain.
   The upstream build variables `KWEMU` and `KWEMU_SMP` select the generated archives.
2. After lowering, `--link-cpu` runs [KernelLinker](../eng/kernel-modules/KernelLinker.cs)
   on each kernel. It adds the three control calls and generates the exports for options,
   reporting and shutdown. [KernelPart](../src/Rulidot.Host/KernelPart.cs) uses these and the
   page address exported by Linux. It serializes access to the page across CPUs and modules.
   The upstream bundler then computes the SMP patch.
3. When saving the kernel, [KernelModule](../eng/kernel-modules/KernelModule.cs) checks
   the Wasm signatures against the public instance methods returned by `Open()`.
   `WasmCompiler.Save` binds the methods via `StaticImports`. UP keeps its state in static
   fields to avoid an extra argument on every kernel call. SMP passes one state object per CPU.
   With `OpenImportProviders` both modes open a fresh `KernelCpu.Seat` per CPU and attach its
   memory. The generated CIL calls
   methods such as `Seat.Run` directly. ILRepack combines the kernel and module implementations.
4. Compiling the Wasm at startup uses the same `KernelCpu.Open()` and `Seat.Imports`. This
   path needs the standalone CPU assembly. Old Wasm files importing `kw_emu` need relinking.

The standard assemblies keep the pinned kernel's identity and the CPU's source hash. Adding
callback imports shifts Wasm function indices while preserving the original table slots. The custom
kernel identity includes the selected assemblies' hashes. Its Linux build number changes so that
a snapshot from another build cannot silently reuse a different callback table. Recheck symbols
and Wasm layout after a kernel update.

## Link your own library

Create a .NET 10 class library. Reference
[`Rulidot.Kernel.Modules.csproj`](../kernel/modules/Rulidot.Kernel.Modules.csproj). The library
needs no reference to the linker, CPU, host or Linux headers. For example, from the repository root
on Linux, create a library in a temporary directory.

```sh
work=$(mktemp -d)
dotnet new classlib --name GuestInfo --output "$work" -f net10.0
dotnet add "$work/GuestInfo.csproj" reference kernel/modules/Rulidot.Kernel.Modules.csproj
```

Save this as `$work/GuestInfo.cs`.

```csharp
using System;
using System.Globalization;
using Rulidot.Kernel.Modules;

public static class GuestInfoHooks
{
    [KernelInit]
    public static int Start(Span<byte> output, long monotonicNanoseconds)
    {
        ReadOnlySpan<byte> line = "GuestInfo ready"u8;
        line.CopyTo(output);
        return line.Length;
    }

    [ProcFile("rulidot_seconds")]
    public static int Seconds(Span<byte> output, long monotonicNanoseconds)
        => System.Text.Unicode.Utf8.TryWrite(output, CultureInfo.InvariantCulture,
            $"{monotonicNanoseconds / 1_000_000_000}\n", out int written) ? written : -28;
}
```

Build the library and pass its DLL to the linker. With explicit `--module` arguments only the
listed libraries are included alongside the CPU. Repeat the argument to combine libraries.
Use a distinct output directory for each configuration.

```sh
dotnet build "$work/GuestInfo.csproj" -c Release
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- \
  --module "$work/bin/Release/net10.0/GuestInfo.dll" --output "$work/kernels"
dotnet run --project src/Rulidot.Cli -c Release -- \
  --kernel "$work/kernels/unkernel" --cpus 2 --distro none \
  --exec 'cat /proc/rulidot_seconds; dmesg | grep "GuestInfo ready"'
```

For the experimental Native AOT command above, use the default output directory by omitting
`--output`. This replaces the example kernels in `artifacts/kernel-modules`. Rebuild the
example before running its integration tests. The linker merges the module libraries and the
shared API. Keep module dependencies to the API and .NET framework libraries. Rebuild the
kernels after changing a library.

### Callback contract

- Use one attribute per public static method on a public, non-generic type. The linker checks
  the signature shown above. The time is the guest kernel's `ktime_get()` in nanoseconds.
- Write UTF-8 into the supplied span and return the byte count or a negative Linux errno.
  The bridge clears the buffer before every call. Exceptions and invalid counts become `-EIO`.
- `[KernelInit]` runs during Linux boot after `proc_version_init`, once per machine. It does
  not run again on snapshot restore. Up to 511 bytes become one kernel log message. Omit the
  final newline and embedded NUL bytes. Zero produces no message. A negative return ends the
  initcall before any module files are registered. Linux can continue booting after an error.
- `[ProcFile("name")]` registers a file under `/proc` with mode 0444 and a 512-byte buffer.
  Linux handles partial reads, seeks and copying to user memory. Choose an unused root name
  with up to 255 ASCII letters, digits, dots, underscores or hyphens. Duplicate names within
  the selected libraries, numeric names, `.` and `..` are rejected at link time.
- Keep callbacks short, synchronous and stateless. Linux can repeat reads or issue them
  concurrently on multiple CPUs. The buffer is valid only during the call. The .NET heap
  lives outside snapshots and the kernel assembly can be reused across machines.

[ModuleCatalog](../eng/kernel-modules/ModuleCatalog.cs) discovers hooks in library order, then
by type name and method metadata order. It generates a provider with direct references to the
callbacks. [HookLinker](../eng/kernel-modules/HookLinker.cs) wraps the original initcall,
runs the init hooks and registers the files with `proc_create_single_data`. A fixed format
string passes init messages to `_printk`. Each procfs callback gets a Linux table slot and uses
`seq_write` for the returned bytes. Module code never needs the layout of a Linux structure.

## Tests

Run `dotnet test --project tests/Rulidot.Kernel.Modules.Test -c Release` for registration
and buffer checks. The [integration tests](../tests/Rulidot.Test/KernelModuleTests.cs) run the
standard CPU module both from the saved assemblies and from Wasm. Build the example above
to enable the optional tests.

```sh
dotnet test --project tests/Rulidot.Test -c Release -- --filter-class Rulidot.Test.KernelModuleTests
```

## Startup measurements

This comparison covers the **standard CPU-only kernels** before the module link (`a9930ab`)
and after restoring static UP state (`4d22e09`). Both revisions run the C# CPU engine.
The test host ran Linux x64 on a Xeon Platinum 8573C with a two-CPU quota, .NET 10.0.16
and Release builds. The guests used 256 MiB, the saved kernels and the base initramfs.
The runs alternated which revision went first and discarded one warm-up pair. The host
file cache was warm. CoreCLR used workstation GC with tiered PGO disabled.

| Measurement | Guest CPUs | Pairs | Median ms, before → after | p90 ms, before → after |
|---|---:|---:|---:|---:|
| CoreCLR first machine | 1 | 20 | 1436.4 → 1445.3 | 1615.9 → 1612.0 |
| CoreCLR first machine | 2 | 20 | 2112.5 → 2108.1 | 2243.8 → 2345.7 |
| CoreCLR repeated boot | 1 | 66 | 176.2 → 168.7 | 279.3 → 215.8 |
| CoreCLR restore after boot | 1 | 360 | 17.1 → 17.3 | 31.8 → 29.8 |
| CoreCLR restore after workload | 1 | 66 | 19.0 → 20.6 | 31.9 → 41.6 |
| Native AOT process | 1 | 80 | 91.8 → 89.6 | 141.3 → 141.4 |
| Native AOT process | 2 | 80 | 345.1 → 324.5 | 847.3 → 885.0 |

CoreCLR times run from `LinuxMachine.Create` through the result of `/bin/true`. Each
first-machine sample starts in a fresh .NET process. Native AOT times include launching
the standalone CLI with `--cpus N --distro none --exec true` and waiting for it to exit.
Each build used its own checked-in Native AOT profile.

With two CPUs, p90 rose by about 4.5% on both runtimes. The 95% paired bootstrap
intervals for the change in p90 were −5.0% to +14.6% for CoreCLR and −3.0% to +11.3%
for Native AOT. The Native AOT median also varied widely (−28.6% to +21.2%). Recheck
on a dedicated host before drawing conclusions about SMP latency.

The repeated boots and post-workload restores used six process pairs with eleven samples
per process after the first boot or restore. The last machine in each process ran
`seq 1 120000 | awk '{sum += $1} END{printf "%.0f\n",sum}'` before taking the snapshot.
The median command time over 36 pairs after warm-up was 650.0 → 560.2 ms. Variation between
processes was high for this workload and the subsequent restores. A separate test took
the snapshot immediately after the first `/bin/true`. Across twelve process pairs with
thirty restores each after warm-up, the median changed by 0.2 ms.

To check first and repeated CoreCLR starts and snapshot restores locally, run

```sh
dotnet run --file eng/start-bench.cs -c Release -- machines --cpus 1 --count 11
dotnet run --file eng/start-bench.cs -c Release -- machines --cpus 2 --count 11
```
