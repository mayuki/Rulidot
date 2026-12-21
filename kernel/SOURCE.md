# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | The kernel Rulidot runs: upstream unkernel's kernel, built from source without kwemu, upstream's emulator of the guest's CPU: the kernel's end of its contract with its CPU (`cpu/kw_emu.c`) is linked in kwemu's place; and with a driver of Rulidot's own (`patches/`). With the base initramfs, the command line and the data disk template of an upstream release, and the SMP kernel of the same build as a patch. The commits, the release and the SHA-256 are in [../upstream/manifest.json](../upstream/manifest.json) | GPL-2.0-only |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Rulidot's compiler (`KernelAssembly.SaveAsync`, for a guarded memory, the functions too large for the JIT split), with the kernel's CPU of `cpu/` in the same assembly (`eng/update-kernel`) | GPL-2.0-only (the CPU's part GPL-2.0-or-later) |
| `unkernel.smp.cil.dll` | The SMP kernel that `unkernel.wasm` carries as a patch (its custom section `unkernel.kernel.smp.kwpatch`, applied by `KernelPatch`), compiled to CIL the same way | GPL-2.0-only |
| `android/unkernel.wasm`, `android/unkernel.cil.dll` | Optional single-CPU Android kernel and matching saved assembly (see below). Rulidroid selects these for Android 17 and 14. | GPL-2.0-only |
| `cpu/` | The kernel's CPU for guest code, in source: Rulidot's engine, which runs the guest's code where upstream's kernel has kwemu, built as `Rulidot.Kernel.Cpu.dll`; and `cpu/kw_emu.c`, by which the kernel calls it | GPL-2.0-or-later |
| `patches/` | Rulidot's changes to unkernel's sources, as patches to the pinned commit: the contract with the kernel's CPU (the size of a CPU's block, and what the kernel and its CPU tell each other of code and of the clock), and patches added to unkernel's Linux series (rlcdev, free page reporting, the vDSO) | GPL-2.0-or-later, as the file of unkernel it changes; a patch for Linux GPL-2.0-only, as Linux |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## The kernel's CPU (`cpu/`)

Upstream's kernel has its emulator of the guest's CPU, kwemu, linked into it, and calls it by a contract of ten
functions (`include/kw_emu.h` upstream: `kw_cpu_init`, `kw_run`, `kw_set_pgd`, the flushes, `kw_set_isa` and the
others; the register file, the events, the page tables). The repository's kernel has no kwemu. Its CPU is `cpu/`:
an engine that answers the same contract by translating the guest's AArch64 code to the host's machine code or to
CIL, and by an interpreter of its own for everything ([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md)).
It is a part of the kernel, written by Rulidot's author from the architecture's description and kwemu's
interface, with none of kwemu's code, and is under GPL-2.0-or-later like kwemu.

The kernel's Wasm and its CPU meet in `cpu/kw_emu.c`, which is linked into the kernel where upstream links kwemu
(upstream's `KWEMU=`): each function of the contract is there a call of an import of the module `kw_emu`, and the
imports are `cpu/`'s (`KernelCpu`). The kernel's own sources call the same ten functions as upstream's. It also
has what the kernel's host and the kernel's CPU say to each other, as exports of the kernel (`kw_emu_option`,
`kw_emu_text`, `kw_emu_close`, with a page of the kernel's memory for the words): a host knows the kernel by its
imports and exports, and nothing of its CPU.

The CPU is not in `unkernel.wasm`. It is built from `cpu/` as an assembly, `Rulidot.Kernel.Cpu.dll`, and
`eng/update-kernel` puts that assembly into the kernel's saved ones (`unkernel.cil.dll`, `unkernel.smp.cil.dll`):
the kernel and its CPU are one file there, in which the kernel's code calls its CPU's (the imports of `kw_emu`
are calls of `Rulidot.GuestCpu.KwEmu`'s methods, compiled so), and the host binds nothing of it. The assembly of its
own still lies beside the application, for a kernel that is compiled when the machine starts and has no saved
assembly to be in.

## What is changed of upstream (`patches/`)

Seven things. In the contract's header, `0001` makes a CPU's block (`KW_CPU_SIZE`, which the kernel reserves in its
memory for each CPU) one page where upstream has 9 MiB. kwemu keeps its TLBs, its decoded blocks and its JIT's
tables there; this kernel's CPU keeps its own outside the kernel's memory and uses 144 bytes of the block (the
public fields of `struct kw_cpu`, and the optional parts of the instruction set that the kernel left on, for a
snapshot). The guest has the 9 MiB again, for each CPU.

And `0007` adds a driver to Linux: rlcdev, the guest's side of managed devices
([../docs/managed-devices.md](../docs/managed-devices.md)): character devices that the host names and whose file
operations its C# code answers. It adds a patch to unkernel's Linux series (`kernel/patches/linux/`, after
`kw_defconfig`) with the driver (`drivers/char/rlcdev.c`), its wire format (`include/uapi/linux/virtio_rlcdev.h`)
and `CONFIG_RLCDEV=y`. The device is a virtio device of a private ID on kwvirtio; a host that does not offer it
gets the kernel it had.

And `0008` turns on Linux's free page reporting: `CONFIG_VIRTIO_BALLOON=y` in `kw_defconfig` (which selects
`CONFIG_PAGE_REPORTING`), by a patch to unkernel's Linux series after rlcdev's. The stock `virtio_balloon` driver
then tells a host that offers a balloon over kwvirtio which blocks of pages are free, and Rulidot's host gives their
memory back to the operating system ([../docs/architecture.md](../docs/architecture.md), Free page reporting); a
host that does not offer it gets the kernel it had.

And `0009` is version 5 of the contract with the kernel's CPU (`KW_ABI_VERSION`), in the header and in a patch added
to unkernel's Linux series (`arch/wasm`). A CPU that translates guest code may run what it made of a page's code only
while the page holds that code, and upstream's kernel has one word for "I wrote code myself": a flush of the mapping,
which it also makes for every page a fault maps, since a page that it freed and gave other contents arrives so. The
CPU then compared every page of code with what it had made of it in every new process, and all of them after every
fork. Now the kernel says which pages hold other contents: `kw_flush_icache(cpu, phys, size)`. It keeps a flag for
the folios the CPU has been told of, as arm64's kernel does for its instruction cache (`PG_dcache_clean`, which is
`PG_arch_1`: clear in a page that is allocated, cleared by `flush_dcache_folio()` where the kernel writes into a
folio users may map), and tells a folio without it when `set_ptes()` maps it for a user to execute; ptrace's writes
into code tell their page. A flush speaks of mappings alone, `update_mmu_cache_range()` calls nothing, and the CPU
may set the accessed and dirty bits of an entry that allows the access it makes, where it raised a fault for the
kernel to set them ([../docs/process-start-performance.md](../docs/process-start-performance.md), The kernel says
which pages hold other code).

And `0010` is version 6 of the contract, with a vDSO for the guest, again in the header and in a patch added to
unkernel's Linux series. Upstream's user mode has no vDSO: the counter that the guest's code can read
(`CNTVCT_EL0`) counts kwemu's instructions, which is no clock, so every `clock_gettime()` of a C library is a system
call. This kernel's CPU can make that counter the kernel's own monotonic clock, which it is told by the kernel's
host, and says so: `kw_counter_is_clock(cpu)`. The kernel then gives every process arm64's vDSO, Linux's generic one
(`lib/vdso`: `__kernel_clock_gettime`, `__kernel_gettimeofday` and `__kernel_clock_getres` of the version
`LINUX_2.6.39`, which musl and glibc look up), with the pages of its data before it (`[vvar]`, `[vdso]`,
`AT_SYSINFO_EHDR`), and has it read the time from the counter; where the CPU says that its counter is no clock,
the vDSO's functions make the system call themselves. The vDSO is the guest's code: AArch64, in a kernel that is
Wasm. `arch/wasm/kernel/vdso` builds it with the same clang called for `aarch64-linux-gnu`, as `arch/arm64` builds
its 32-bit vDSO with a second compiler, from the kernel's own headers, and the image is data of the kernel that is
copied into pages at boot. `kw.vdso=0` on the kernel's command line leaves it out, to compare
([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md), The guest's clocks without a system call).

And `0011` is version 7 of the contract, with the kernel's CRC-32C computed by its CPU, in the header and in a
patch added to unkernel's Linux series. The kernel is Wasm without SIMD and without an instruction for a CRC, so
Linux's `crc32c()` was the generic one there, a table and a byte at a time, and ext4 and its journal compute it over
every block of metadata they read or write: from a fifth to two thirds of the kernel's time where a file system
is busy with files. Every architecture that has such an instruction gives it to Linux by the same hook (`CONFIG_CRC32_ARCH` and
`lib/crc/<arch>/crc32.h`; arm64's uses the CRC32C instructions of its CPU), and `arch/wasm` now does too: `crc32c()`
of 16 bytes or more is `kw_crc32c(crc, p, len)`, which the CPU answers with the CRC32C instructions of the host's
processor. Shorter ones are the table's, where the way out of the kernel's code would cost more than the bytes, and
the other two CRC-32s (`crc32_le()`, `crc32_be()`) stay the generic ones, since nothing that was measured computes
them much ([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md), The kernel's CRC-32C).

And `0012` gives the kernel its memory barriers again, by a patch added to unkernel's Linux series. They were
`__atomic_thread_fence()`, which is `atomic.fence` in Wasm, and upstream's build lowers the kernel to a 32-bit
memory with `wasm-opt -O2`, whose optimizer takes every `atomic.fence` out: the kernel for several CPUs had 6,869
before the lowering and none after it. `smp_mb()` then did nothing on any host, and on a host that does not order
stores (arm64) `smp_wmb()` and `smp_rmb()` did nothing either, so a seqcount's reader could see new data under the
old count: on four CPUs of a Mac a clock that the guest reads from the vDSO went back by a tick's 10 ms now and
then. A barrier is now an atomic read-modify-write of a word of the stack, as x86's is a locked operation there:
the optimizer keeps it, and it is a full barrier on every host (`Interlocked.Or` in the kernel's CIL). The kernel
for one CPU is built without atomics and has nothing for it, as before.

kwemu answers none of these versions; Rulidot's CPU answers no other than the last. Linux but those six, the
base initramfs and everything else are as upstream has them.

Until the kernel was built without kwemu, `patches/` held six changes to kwemu itself (a larger nursery and block
table, a later compile threshold, the interpreter's loop apart from its cold paths, a larger exec TLB, the next
block read ahead, shared data-TLB lookups in compiled code). They went with kwemu; the repository's history has
them, and [../docs/dotnet-guest-performance.md](../docs/dotnet-guest-performance.md) what each was measured to
give. Upstream's own kernel, which has kwemu in it, does not run on Rulidot's host any more: the host serves no
JIT of kwemu's.

## Corresponding source

The complete corresponding source of `unkernel.wasm` is:

- **unkernel** at the commit `kernel.commit` of [../upstream/manifest.json](../upstream/manifest.json):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), the
  contract with the kernel's CPU (`include/kw_emu.h`), the patched toolchain (`kernel/patches/llvm`,
  `kernel/tools`) and the scripts that build the kernel (`kernel/build.sh`). (kwemu, in its `src/`, is no part of
  this kernel.)
- **Rulidot's patch** to that commit, [patches/](patches/), **the kernel's end of its CPU**,
  [cpu/kw_emu.c](cpu/kw_emu.c), which is linked into it, and the script that builds the file from all of this, [../eng/build-kernel.sh](../eng/build-kernel.sh).
- **Linux** 7.3.8, the stable release from <https://www.kernel.org/>, to which unkernel's patches apply.
- For the base initramfs, the command line and the data disk template, which are taken as they are from
  `dist/unkernel.wasm` of the upstream release `release` of the manifest (the npm package `unkernel`): **unkernel** at
  that release's commit (`release.commit`; the guest tools and the base initramfs are in `guest/`), and **BusyBox**
  1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

The CPU that the kernel calls through `cpu/kw_emu.c` is in source beside it, in [cpu/](cpu/).

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.wasm` above
together with this repository at the same commit: they are built from `unkernel.wasm` (the SMP kernel is the same
source tree built with `CONFIG_SMP`, carried in the file as a patch) by `src/Rulidot.Runtime` and
`src/Rulidot.Host` (`KernelPatch`) with `eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Building

`eng/build-kernel.sh` (Linux) builds `unkernel.wasm` from the above: it fetches unkernel at `kernel.commit`, applies
`patches/*.patch`, compiles `cpu/kw_emu.c` for the kernel (once for the UP kernel and once, with the features a shared memory asks
of every object, for the SMP kernel), runs unkernel's own `kernel/build.sh kernel` and `kernel/build.sh smp` with
those objects in kwemu's place (`KWEMU=`, `KWEMU_SMP=`: the UP kernel and the SMP kernel, each lowered to a 32-bit
memory and table), and has unkernel's own bundler (`kernel/tools/bundle.mjs`) put the UP kernel together with the
release bundle's base initramfs, command line and data disk template (the contents of its `unkernel.initrd`,
`unkernel.cmdline` and `unkernel.datadisk` custom sections) and the patch that turns the UP kernel into the SMP one
(`unkernel.kernel.smp.kwpatch`); then it records the file's SHA-256 and the kernel's banner in the manifest. It
needs what unkernel's `./setup.sh --check` lists for a kernel build but Zig (clang 21 or later with lld and the LLVM
tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3) and Node.js for the bundler; the clang must
have the AArch64 target as well as the WebAssembly one, and `ld.lld` beside it or on the path, for the vDSO
(LLVM's release binaries and the distributions' packages do). The first run
builds unkernel's patched wasm-ld, about 20 minutes on 4 cores; a run after that takes a few minutes.

unkernel's kernels are reproducible: the same sources built with the same toolchain give the same file. The
toolchain names itself in the kernel's banner (`kernel.linuxBanner`: the compiler and the linker with their
revisions, the linker's being a commit of the locally patched LLVM tree), so a build with another clang, or with
another build of the patched wasm-ld, differs from the committed file in that string and in what follows from its
length. The committed kernel was built with clang 22.1.8 from LLVM's release binaries and Binaryen 133.
The banner's build number, which upstream makes of the kernel tree and of kwemu's sources, is made here of
upstream's commit, `patches/`, its Linux patch series, its wasm-ld patches, the compiler's version and
`cpu/kw_emu.c`: it is
another than that of a kernel with kwemu from the same commit, and the same in every build of these sources, the
SMP kernel's included (its banner differs in the word SMP, which is what the bundler checks before it makes the
patch).

The kernel's release (`uname -r`, and the banner's `Linux version ...`) names the commit of this repository the
kernel was built from, where upstream's has a `+`: `7.3.8-rulidot-g<12 hex digits of the commit>`, with `-dirty`
when `patches/`, `cpu/kw_emu.c` or `eng/build-kernel.sh` differ from that commit. It does not name Rulidot's
version, which is decided when a release is made, after the kernel was built, and which a kernel outlives. So a
build of the same sources at another commit of this repository differs from the committed file in that string. `LOCALVERSION` in the environment takes precedence (empty for `7.3.8` alone).

## Experimental Binder build

Rulidroid runs Android 17 and 14 directly with the pair in [android/](android/). Verify the files with
`(cd kernel/android && sha256sum -c SHA256SUMS)`. The stock kernel and NuGet package do not use them.
This build uses the same pinned Linux and unkernel sources, base initramfs, command line and data template
as above, with the optional Binder patch and [configuration](android/linux.config).
The saved assembly includes Android CPU patches for [tagged pointers](../src/Rulidroid/api34/tbi.patch),
[Hypervisor.framework shadow mappings](../src/Rulidroid/api34/shadow.patch),
[shared processor handovers](../src/Rulidroid/api34/efficiency.patch) and
[guest clock reads at EL1](../src/Rulidroid/api34/counter.patch).
The Wasm was built with Debian Clang/LLD 22.1.8, Linux 7.3.8-rulidot-binder,
build number binder02. The toolchain, timestamps and build paths affect the bytes.
See [COPYING](COPYING) and the source instructions above.

Android Settings shows *Unavailable* for the bundled `#binder02` build. For new
`--binder` builds, `eng/build-kernel.sh` writes the 48-bit build ID in decimal
and keeps upstream's reproducible English UTC timestamp. Settings looks for
both the numeric build number and the weekday in `uname -v` before displaying
the release from `uname -r`. Numeric `KBUILD_BUILD_VERSION` overrides are kept,
and other labels become deterministic numbers derived from their SHA-256.
An explicit `KBUILD_BUILD_TIMESTAMP` is parsed by GNU date and formatted in
UTC. The script checks the resulting Linux banner before bundling. Changing
the banner requires a cold boot because snapshots identify the kernel by it.

`eng/build-kernel.sh --binder` adds the patch under `patches/android/` to the series for a separate single-CPU kernel with Android Binder IPC (separate /dev/binder and /dev/hwbinder contexts). This configuration includes Linux audit, the security hooks and SELinux in permissive mode. The API 34 base guest can load its SDK policy to enable per-transaction Binder sender labels. No policy is embedded in the kernel. The build writes `artifacts/android/kernel/unkernel.wasm` and leaves the bundled kernel, saved assemblies and manifest alone. See the [Rulidroid Binder test](../src/Rulidroid/README.md#run-the-binder-ipc-test) for the service and client test. The [API 34 build](../src/Rulidroid/api34/kernel.sh) also builds a private copy of kernel/cpu with the AArch64 Top Byte Ignore experiment and saves it with the Binder kernel.

## Updating

1. For a newer upstream (Linux, its patches, the contract): set `kernel.commit` in `upstream/manifest.json`. A
   contract of another version (`KW_ABI_VERSION`) is one that `cpu/` must answer first (`KernelCpu.AbiVersion`).
   When the patch of `patches/` no longer applies, apply it by hand in a checkout of that commit and export it
   again (`git format-patch`).
2. For a newer upstream release (the base initramfs and the distro images that go with it): set `release` in the
   manifest (npm version, commit, hashes) and `DistroImages.DefaultReleaseUrl`, and update the versions above and in
   [../THIRD-PARTY.md](../THIRD-PARTY.md).
3. Run `eng/build-kernel.sh`, then `eng/update-kernel.sh` (or `eng/update-kernel.ps1`), which saves
   `unkernel.cil.dll` and `unkernel.smp.cil.dll` again, and makes the profile of the Native AOT executables of
   them (`../eng/aot-pgo.mibc`) again.
4. Commit `kernel/`, `eng/aot-pgo.mibc` and `upstream/manifest.json`.

`unkernel.cil.dll` and `unkernel.smp.cil.dll` are tied to the source of `src/Rulidot.Runtime`: after any change to
it, the files are stale and Rulidot compiles the kernel at start-up as it would without them (the integration tests
`TheRepositorysKernelAssemblyIsCurrent` and `TheRepositorysSmpKernelAssemblyIsCurrent` report that as skipped). Save
them again with `eng/update-kernel` when they should be current, typically for a release, rather than with every
change: each version stays in the history.
