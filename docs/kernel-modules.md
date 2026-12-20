# Built-in C# kernel modules

The standard Rulidot kernel uses a built-in C# module for its AArch64 CPU engine. The optional
procfs module adds read-only files to the guest. The modules share the same per-CPU setup,
memory attachment and shutdown protocol. The guest needs no .NET installation.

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

## Include the experimental procfs module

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

The argument to `--kernel` is the base path. Its saved assemblies, `unkernel.cil.dll` and
`unkernel.smp.cil.dll`, each contain the kernel, selected modules and base initramfs. Use the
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
procfs imports shifts Wasm function indices while preserving the original table slots. The custom
kernel identity includes the selected assemblies' hashes. Its Linux build number changes so that
a snapshot from another build cannot silently reuse a different callback table. Recheck symbols
and Wasm layout after a kernel update.

## Add a procfs file

In [Builtins.cs](../kernel/modules/Builtins.cs), add an entry to `s_files` and supply its method.
For example, add `new("rulidot_seconds", Seconds),` and the following method, then rebuild.

```csharp
private static int Seconds(Span<byte> output, long monotonicNanoseconds)
    => System.Text.Unicode.Utf8.TryWrite(output, CultureInfo.InvariantCulture,
        $"{monotonicNanoseconds / 1_000_000_000}\n", out int written) ? written : -28;
```

- Choose an unused name in the root of `/proc`. Use up to 255 ASCII letters, digits, dots, underscores
  or hyphens. The linker rejects duplicates within the list, numeric names, `.` and `..`.
- Write at most 512 bytes into the supplied span. Return the byte count or a negative Linux errno.
  The bridge clears the buffer before each call and maps invalid counts and exceptions to `-EIO`.
- Use short, synchronous, stateless callbacks. Linux can call them again on a seek or concurrently
  on different CPUs. The span is valid only during the call. Avoid blocking, host I/O, mutable static
  fields and allocations. The .NET heap lives outside snapshots and kernel assembly loads can be reused.
- The time argument is the guest kernel's `ktime_get()` in nanoseconds. Linux handles partial reads,
  seeking and copying to user memory.

[ProcLinker](../eng/kernel-modules/ProcLinker.cs) wraps Linux's existing `proc_version_init` initcall
in the function table. After the original initcall registers `/proc/version`, the wrapper calls
`proc_create_single_data` for each entry with mode 0444 and a new table slot for its show callback.
Each callback uses a temporary kernel stack buffer, calls [ProcImports](../kernel/modules/ProcImports.cs)
and passes the resulting bytes to `seq_write`. No Linux structure offsets are needed for the callback.

## Tests

The [integration tests](../tests/Rulidot.Test/KernelModuleTests.cs) run the standard CPU module both
from the saved assemblies and from Wasm. Build the procfs variant above to enable the optional tests.

```sh
dotnet test --project tests/Rulidot.Test -c Release -- --filter-class Rulidot.Test.KernelModuleTests
```
