# x86-64 guest code unchanged on an x64 host, without a hypervisor (a prototype)

On an x64 host the guest's x86-64 programs (linux/amd64) can run as they are, on the host's processor, under the
kernel as it is: the kernel's ABI stays arm64's, and only what x86-64's ABI is made of (system calls, structures,
signal frames, registers) is made arm64's in the kernel's CPU (`kernel/cpu`). The design note that this started from
(a handoff of 2026-12-17, "x64 のゲストコードをネイティブで実行し、ABI だけを変換する試作") planned it in a virtual
machine of KVM. This prototype asks first whether it can be done with no hypervisor at all, and it can: a process of
the host's runs the code, and signals end its stretches. What follows is how, and what it costs.

It is a prototype: off unless `RULIDOT_X64_NATIVE=1`, Linux on x64 only, one CPU, and not an isolation boundary
(What it is not, below).

## In short

| | host | arm64 on the engine (`jit`) | x86-64 unchanged |
|---|---|---|---|
| Code that computes (BusyBox's shell loop, awk, `sha256sum`, `sort`) | 1 | 2.5 to 4 | 1.1 to 1.5 |
| A system call (`getppid`) | 0.07 µs | 0.1 to 0.15 µs | 1.6 to 1.9 µs |
| A process started and ended (BusyBox's `true`) | 0.2 ms | 0.2 to 0.33 ms | 0.9 to 1.2 ms |
| Python 3.12, a sum of 3 million squares | 0.12 s (3.13) | 0.77 s | 0.17 s |
| .NET 8, a sieve and square roots (managed code) | 0.22 s (.NET 11) | 0.46 to 0.51 s | 0.26 s |

So code that computes runs at the host's speed, more or less, which is two to four times the engine's; every system
call, page fault and process start pays a signal of the host's and a hand-over between two processes, which is ten
times the engine's system call. A workload is faster as far as it computes more than it calls the kernel. The
handoff's KVM design (a VM exit only for what the kernel must see, none in its latency mode) would keep the first and
take most of the second away; the costs below say which parts are this design's.

What runs: static programs of glibc and of musl, BusyBox of Alpine's x86_64 (its shell, coreutils, `find`, `gzip`,
`awk`, `sed`, `tar`, jobs and traps, `timeout`), Alpine's x86_64 root file system in a chroot with its dynamic musl
(`apk update`, `apk add python3`, Python), and .NET 8 of Alpine's x86_64 (`dotnet --info`, an application with the
JIT, threads, the GC, `NullReferenceException` and `DivideByZeroException` from the processor's faults, `async`).

## How it is made

```text
the guest (arm64 kernel, unchanged)                       the host
  execve of an x86-64 ELF
   └ binfmt_misc → x64-loader (arm64, freestanding)
       maps the ELF and its interpreter below 2^47,
       makes the x86-64 stack and auxv, UDF #0x8664 ──────▶ KernelCpu: the task is one of x86-64 (_pad bit 0)
  kw_run(cpu, regs) ─────────────────────────────────────▶ X64Machine.Run
                                                             the address space's stub (a process of the host's)
                                                             │  registers into its signal frame, "run"
                                                             ▼
                                                           x64stub: sigreturn → the guest's code, unchanged
                                                             syscall → SIGSYS (Syscall User Dispatch)
                                                             page not mapped → SIGSEGV; #UD, #DE, int3...; kick
                                                             handler: "event", waits in shared memory
                                                             │
  KW_EV_SYSCALL (arm64's number and arguments) ◀────────── X64Syscalls: the call made arm64's
  KW_EV_FAULT, _ILLEGAL, _BUDGET... ◀──────────────────── a page the guest's tables allow is mapped here instead
```

**The task's switch.** The kernel's ELF loader takes arm64 alone, so an x86-64 executable reaches
`eng/x64native/x64-loader.c` by binfmt_misc (flags `PF`), or by hand (`x64-loader program args`). The loader is an
arm64 program without a C library. It makes everything from 2^47 up that it does not use itself (and the range the
stub has for itself, below) mappings of no access, since the kernel gives a process addresses up to 2^48 and maps from
the top down: what the program maps then comes below 2^47. It maps the ELF (PT_LOAD; the segments that are only read
at once, with `MAP_POPULATE`) and its interpreter, makes an 8 MiB stack with x86-64's auxv (`AT_PLATFORM` x86_64,
`AT_MINSIGSTKSZ` for the two frames of a signal), moves the break after the program and `/proc/self/cmdline` to the
program's arguments (`PR_SET_MM`, as root), and runs `UDF #0x8664` with x0 the entry and x1 the stack. The engine
stops there as at any undefined instruction, and `KernelCpu` sees the word: the task is one of x86-64 from then on,
in the same `kw_run`. A fork copies the mark, an exec clears it, as the handoff found.

**The stub.** `kernel/cpu/x64/stub.c` is a static executable of 9 KiB (`eng/gen-x64-stub.sh` makes
`X64Stub.g.cs` of it), linked at 0x7E00_0000_0000, in a range of 16 MiB that the loader keeps the guest out of. It is
started with `posix_spawn` from a memfd, and gives up everything of its process outside that range (its first stack,
the vDSO), so that the rest of the address space can be the guest's. Every page of the guest that it needs is mapped
at the guest's address, `MAP_SHARED | MAP_FIXED` from the kernel's memory: with `RULIDOT_X64_NATIVE=1` the host makes
that memory a memfd (`VirtualMemory.CommitShared`), whose descriptor the kernel's CPU finds by `/proc/self/maps` and
`/proc/self/fd` and gives the stub. The kernel's writes and the guest's are one memory.

Syscall User Dispatch (Linux 5.11, `PR_SET_SYSCALL_USER_DISPATCH`) makes every system call from outside the stub's
range a SIGSYS; a page that is not mapped is a SIGSEGV; the rest of what the processor raises is SIGILL, SIGFPE,
SIGTRAP, SIGBUS. The handler runs on a signal stack that is in a second memfd which the kernel's CPU maps too, with a
control block: it writes the event, counts a word up and waits (spinning 50 µs, then in a futex). The kernel's CPU
reads the registers from the frame where the handler has it, and writes them back there; the handler's return,
`rt_sigreturn`, is the guest's code going on with them. The FS and GS bases are not in a frame: the handler reads and
writes them (`rdfsbase`, `wrfsbase`). One stub serves an address space (a root table of the kernel's), whose threads
it runs one after the other; 16 stubs at most, then the one used longest ago is emptied (two `munmap`) for another.

**The registers.** struct kw_regs keeps what the kernel saves, restores and copies: x9 to x23 rax, rcx, rdx, rbx,
rbp, rsi, rdi, r8 to r15; sp is `rsp - 128`, so that the kernel's arm64 signal frame, which it puts right below sp,
does not overwrite x86-64's red zone; pc is rip; tpidr_el0 the FS base; x27 rflags; x28 the GS base; x25 the system
call that the kernel makes for the task and x26 the pc it was given back, by which a restart (pc − 4) and a signal's
handler (another pc) are told; x0 to x5, x8 a system call's, as the kernel reads them. x29 and x30 the kernel writes
at a signal, and fpcr and fpsr it masks, so they hold nothing. The FP state (XSAVE's, 2.7 KiB with AVX-512 on the
host at hand) has no room there: it is kept per task by the kernel's CPU, under a number in `_pad`'s upper bits. A
task whose number is another's and whose kw_regs are elsewhere is a fork's child or a new thread, and gets a copy. The
frame that a stub waits in has the FP state of the task that ran last; another task's is put in only when it runs.

**Pages.** A SIGSEGV of a page fault is looked up in the guest's tables (`IGuestPages`, as the engine does, the
accessed and dirty bits set as hardware sets them): where they allow the access, the page is mapped in the stub with
what they allow, and the 15 pages around it that are there already, in runs of pages that are next to each other in
the kernel's memory (6.5 pages a mapping, on the workloads below); where not, it is the guest's fault, and the page is
mapped once the kernel has answered. The kernel's flushes are `munmap` of the range in the stub, before it runs again.
An address space that comes back is looked up again page by page (the kernel says nothing of what it changed while
the space was not the CPU's); where most of it is other (a root table that a new process has from one that ended),
all of it goes at once.

**System calls.** `X64Syscalls.g.cs` (`eng/x64native/gen-syscalls.py`, from Linux's `syscall_64.tbl` and
`scripts/syscall.tbl`) maps x86-64's numbers to arm64's by name: 328 of 386. `X64Syscalls.cs` has the rest: the old
forms (`open`, `stat`, `access`, `pipe`, `dup2`, `fork`, `vfork`, `poll`, `select`, `alarm`, `pause`, `time`,
`utime`... as the `*at` calls and the others arm64 has), the flags of `open` and `fcntl` that are elsewhere on arm64
(`O_DIRECTORY`, `O_NOFOLLOW`, `O_DIRECT`, `O_LARGEFILE`), `struct stat` and the packed `struct epoll_event`,
`clone`'s order of arguments, `uname`'s machine, `MAP_32BIT`, a break that x86-64 cannot reach, and `arch_prctl`,
which the kernel's CPU answers itself. What the kernel needs in memory for a converted call is put below the stack's
red zone; where that page is not there yet, the kernel is asked to bring it (a fault) and the instruction runs again.

**Signals.** When the kernel has delivered a signal (pc is neither where the task stopped nor a restart), its arm64
frame has the task's registers as they were. An x86-64 frame (`rt_sigframe`: pretcode, ucontext with the general
registers and a pointer to the FP state, siginfo) is made of them and of the task's FP state, in the arm64 frame's
place, where x86-64's kernel would have put it: CoreCLR's alternate stack has no room for both. The handler is
entered as x86-64's is (rdi, rsi, rdx; a new FP state). x86-64's `rt_sigreturn` makes an arm64 frame again from the
x86-64 one (the handler's changes to the registers too, which .NET makes), below the stack, and the kernel's
`rt_sigreturn` takes the signal mask and the alternate stack from it. A system call that a signal interrupted is made
what it came to first (its result, or a restart). SIGFPE and the other exceptions that the kernel has no event for are
raised by the task for itself, `rt_tgsigqueueinfo` with the host's `si_code` (CoreCLR's `DivideByZeroException` needs
`FPE_INTDIV`).

## What it costs

Measured on the container this was made in: an Intel Xeon at 2.3 GHz, 4 virtual CPUs of a Firecracker VM, Linux 6.18,
.NET 10. Seconds by the guest's clock; the host's are the same BusyBox binary run on the host.

The pieces, by themselves (`eng/x64native` has the programs):

| | |
|---|---|
| A system call of the host's | 0.07 µs |
| SIGSYS by Syscall User Dispatch, handled in the same process (seccomp's trap: the same) | 0.92 to 0.97 µs |
| SIGSEGV, handled in the same process | 1.17 to 1.22 µs |
| A word to another process and back, both spinning; both sleeping in a futex | 0.03 to 0.06 µs; 18.7 µs |
| SIGSYS in the stub, handed to another process and back | 1.11 to 1.28 µs |
| The same, with AVX-512's state in use (a larger frame to save and restore) | + 0.07 µs |
| `mmap` of a page of a memfd; its first touch; 16 pages at once with `MAP_POPULATE`, a page | 0.88 µs; 0.11 µs; 0.26 µs |
| A stub started, until it is ready | 0.3 ms |

And under the kernel: `getppid` 1.6 to 1.9 µs, `arch_prctl` (which the kernel's CPU answers without the kernel)
1.5 to 1.8 µs, a `read` and a `write` of a byte 3.4 to 3.6 µs (the host: 0.07, 0.06, 0.16). The kernel's own part of
a call is a tenth of it; the rest is the signal and the hand-over. Floating point and integer loops in C run as fast
as on the host; SHA-256 in C, 0.268 s for 0.223.

BusyBox, two rounds each (`eng/x64native/tests/workloads.sh`):

| | host | arm64 (`jit`) | x86-64 |
|---|---|---|---|
| A shell loop, 400,000 times round | 0.80 | 2.74, 3.10 | 0.87, 1.01 |
| awk, three million additions of floats | 1.14, 1.39 | 4.97, 4.46 | 1.45, 1.53 |
| `sha256sum` of 64 MiB | 0.27, 0.34 | 0.61, 0.64 | 0.31, 0.33 |
| 600,000 numbers through `gzip -9` and back | 0.22 | 0.88, 0.87 | 0.51, 0.55 |
| awk and `sort -n` of 200,000 numbers | 1.09, 1.35 | 4.97, 3.38 | 1.96, 1.89 |
| `dd`, 400,000 system calls | 0.05 | 0.05, 0.08 | 0.83, 0.82 |
| `dd` to `dd` through a pipe, 50,000 blocks of 512 bytes | 0.05 | 0.04, 0.07 | 0.43, 0.43 |
| 1,000 processes, one after the other | 0.22 | 0.20, 0.33 | 1.27, 1.09 |

A process's start is where the design costs most. Each start of BusyBox's `true` from the shell took 45 runs of the
stub: 52 page faults (25 of them the guest's, which go through the kernel), 17 system calls, 66 mappings; and the
mappings are system calls of the host's in the stub, 2.2 µs each with the host's own work (a VMA each, page tables,
and a TLB shootdown to the other CPUs that the stub ran on, which in a virtual machine is an interrupt between
processors: with every stub on one CPU, `RULIDOT_X64_CPU=3`, the same 1,000 processes took 0.86 to 0.95 s). Mapping
fewer pages around a fault, or only those next to each other in memory, was slower (1.54 s with none around).

Python 3.12 (Alpine's, musl): `python3 -c 'print(sum(i*i for i in range(3*10**6)))'` 0.17 s, and arm64's 0.77 to
0.80 s; its start 19 ms, and arm64's 40 ms. .NET 8 (Alpine's runtime, the same IL for both): the whole application
0.70 to 0.76 s, and arm64's 1.06 to 1.33 s.

## What it is not

- **Isolation.** The stub has a descriptor of the kernel's whole memory and can make the host's system calls from its
  range: a guest program that finds the stub's code (its range is in the program's address space, as no access to the
  guest's kernel but mapped in the host's process) can map any of the guest's memory, the kernel's among it, and can
  write the control block. The stub runs as the host's user, so it is no worse than the host process for the host,
  but within the guest there is no boundary between an x86-64 program and the kernel. A seccomp filter that leaves
  the stub only its own calls would narrow it; the memory would still be all of it. KVM, or a hypervisor of any kind,
  is what gives that boundary back.
- **The host's resources.** A page that is not next to the one before it in the kernel's memory is a VMA of its own:
  a process of the host's may have 65,530 of them (`vm.max_map_count`), so a guest program with more than about
  256 MiB in pieces loses its mappings and maps them again as it goes. Each stub is a process of the host's.
- **More than one CPU.** One stub thread runs an address space; an SMP kernel runs a process's threads on several
  CPUs at once, which needs a thread of the stub for each CPU (and the FP state's keeping for each).
- **Snapshots.** The memory of a snapshot is mapped private from its file, which no stub can share.
- **What the loader cannot be.** `/proc/self/exe` is the loader (.NET's host finds its runtime from its own path:
  Alpine's `dotnet` works since its path is fixed); the break moves only as root; there is no vDSO, so the clock is a
  system call; no vsyscall page; `MAP_32BIT` is only a hint; `CPUID` is the host's (all of AVX-512 too, whose state
  is kept), not narrowed; ptrace, core dumps and `int 0x80` are not done; ioctls and the IPC structures are passed as
  they are.
- **Hosts.** Linux on x64 only. Windows has no Syscall User Dispatch and no signals; a process there would need a
  debugger's or a hypervisor's way of catching the code's system calls, and macOS on Intel the same.

## What would come next

- **System calls without a signal.** The one large cost that is the design's: 1.5 µs of signal and hand-over where
  the engine needs 0.1. Replacing `mov $n, %eax; syscall` in the guest's code with a call into the stub (gVisor's
  systrap does) needs a place within reach of every module's code, which the kernel would have to keep out of the
  guest's address space: a small patch of the kernel (the handoff's 6.5), together with x86-64's `STACK_TOP`, auxv,
  `/proc/self/exe` and the break, which the loader can only approximate.
- **KVM**, as the handoff planned it: the guest's code at ring 3 of a virtual machine, `syscall` to ring 0 of it, no
  signals, page tables of the machine's own made from the guest's (no VMAs, no shootdowns), and isolation. The
  stub's protocol (registers in kw_regs and a frame, the system calls, the signals, the pages) carries over as it
  is; only what runs the code changes.
- **An address space that comes back** compared by its tables, not page by page; a stub for each CPU; the stub on a
  CPU of its own.

## Reproducing

```bash
eng/x64native/build.sh          # the loader, test programs, BusyBox and Alpine's root file system (x86_64)
dotnet build src/Rulidot.Cli -c Release
RULIDOT_X64_NATIVE=1 dotnet src/Rulidot.Cli/bin/Release/net10.0/Rulidot.Cli.dll --user root \
    --mount artifacts/x64native:/x64 --exec '
  sh /x64/setup.sh                                   # binfmt_misc, and BusyBox of x86_64 in /opt/x64/bin
  /x64/x64-loader /x64/check                         # static glibc: files, epoll, fork, threads, signals
  PATH=/opt/x64/bin:$PATH sh /x64/workloads.sh x86-64
  sh /x64/alpine-chroot.sh && chroot /tmp/a64 sh     # Alpine x86_64 (apk over http)'
```

`eng/x64native/build.sh` puts the scripts that the guest runs (`setup.sh`, `alpine-chroot.sh`, `tests/workloads.sh`)
beside what it builds. Diagnostics: `RULIDOT_X64_TRACE=1`
(every system call and event), `RULIDOT_X64_PROFILE=1` (times, and where the slices ended, in `-v`'s report),
`RULIDOT_X64_UNKNOWN=1` (system calls without a translation), `RULIDOT_X64_SPIN_US`, `_STUBS`, `_AROUND`,
`_CONTIGUOUS`, `_SLICE`, `_CPU`.

The parts: `kernel/cpu/X64Machine.cs` (kw_run, registers, pages, signals), `X64Stub.cs` (the process and the hand-over),
`X64Syscalls.cs` and `.g.cs`, `KernelCpu.X64.cs`, `x64/stub.c`; `src/Rulidot.Runtime/Execution/VirtualMemory.cs`
(the memory as a memfd); `eng/x64native/` (the loader, the generator of the table, the tests).
