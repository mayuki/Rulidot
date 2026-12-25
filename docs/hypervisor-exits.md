# Exits of the hypervisor modes

With `--hypervisor` the guest's code runs in a virtual machine of the host's hypervisor
([guest-cpu-engine.md](guest-cpu-engine.md): Generated code in a virtual machine on x64, The guest's code unchanged on
macOS and on Windows on Arm). Whatever the guest's code needs of the kernel takes it out of the machine: a system call,
a page fault that the machine cannot answer, the end of a slice. The latency mode never leaves: the virtual processor
stays in the machine on a thread of its own, the two sides hand work to each other through memory, and a second core
of the host's waits while the guest runs. The efficiency mode leaves by an exit, and on some hosts an exit takes tens of
microseconds.

This document gathers the ways to make the efficiency mode's exits cheaper or fewer, the latency mode's own way left
out, and says what has been done of them: on macOS, a virtual processor for each thread (Lanes on macOS, below), and the
stretches between system calls on the engine's own code (Stretches on macOS), which Windows has too (Stretches on
Windows on Arm, Stretches on Windows x64). What it says of a way not tried is an estimate, and says so.

## In short

- **"An exit is slow" is three problems, one for each kind of host.** On macOS an exit is cheap (0.62 to 0.65 µs), and
  the efficiency mode was slow because it handed every run to the processor's thread and back, two wakeups of a thread
  for each: 5.4 µs a system call. On Windows x64 an exit is 2.9 to 3.0 µs, about the platform's own floor: what helps
  there is fewer of them and less work around each. On Windows on Arm (22 to 26 µs) and on KVM nested in another
  virtual machine (23 to 28 µs) only not leaving helps.
- **Done: lanes on macOS.** In the efficiency mode a thread that runs the guest's code runs a virtual processor of its
  own, and a run is one exit with no thread woken: a system call takes 0.8 µs, code that computes runs as fast as in the
  latency mode, and the whole takes less of the host's time than any other way of running it.
- **Done: stretches on macOS (B5).** From a return of the kernel's on, the guest's code runs on the engine's own machine
  code, up to 16,384 instructions, and enters the machine only where it goes on longer: programs of many system calls
  run nearly as fast as on the engine alone (200,000 system calls in 23.0 ms, against 172 with lanes alone, 44.4 in the
  latency mode and 17.5 on the engine), code that computes as fast as in the machine, and the whole took less of the
  host's time than ever (3.1 s, against 4.3 with lanes alone and 5.2 in the latency mode). On macOS the efficiency mode
  is now faster than the latency mode where system calls come close together, and as fast within 1 to 4% elsewhere.
- **Stretches on Windows on Arm (B5) work with one or more CPUs.** On one CPU, leaving the machine for each system
  call cost about 30 µs. In efficiency mode 200,000 calls took 6.4 s and 300 processes took 0.73 s. With stretches
  the system calls take 32 ms (the latency mode 59, the engine alone 28), the processes 70 ms, and
  the whole as much of the host's CPU time as the latency mode (7.5 to 7.9 s against 7.75), with no second core
  waiting. Code that computes between calls of a pipe runs on the engine where the latency mode has it in the machine,
  and takes up to three times as long. With several CPUs the EL1 shim can tell all engines about new code without
  leaving the machine for each cache line.
- **Done: stretches on Windows x64 (B5).** The engine has code of two kinds there, the machine's and the host's own,
  and what comes after a return of the kernel's runs on the host's. 200,000 system calls take 31 ms (1,097 without
  stretches, 53 in the latency mode, 33 on the engine alone), 300 processes 71 ms (435, 93 and 54), and the whole takes
  10.0 s of the host's CPU time (20.5, 16.0 and 12.9), with no second core waiting. Code that leaves the machine for the
  engine's sake (run for the first time, or reading the clock) goes on on the host's too: a .NET workload
  takes 7 to 17% less time than without stretches, and Redis answers ten to twelve times as many GETs and SETs. Code
  that computes takes as long as without stretches, which on this host is up to twice the latency mode's time.
- **Next** is answering page faults inside the machine (B1). Running the kernel itself inside the machine (D1) would
  remove both exits and hand-overs between threads.

## What an exit costs

Measured (guest-cpu-engine.md, `eng/whp-arm64/README.md`, and Lanes on macOS below for macOS's last column):

| Host | An exit and the run again | System calls, efficiency mode | latency mode | no machine |
|---|---|---|---|---|
| macOS, Apple M4 (Hypervisor.framework) | 0.62 to 0.65 µs | 5.4 µs each; 0.8 with lanes; 0.12 with stretches | 0.23 µs | 0.10 µs |
| Windows x64, Ryzen 7 255 (WHP, VBS on) | 2.9 to 3.0 µs | 200,000 in 700 to 740 ms, 1,113 in a later session; 29 with stretches | 80 to 90 ms; 59 | 40 to 50 ms; 26 |
| Windows on Arm, Snapdragon X Elite (WHP) | 22 to 26 µs, of which 12 setting the PC past the HVC | 200,000 in 6.3 s | 84 ms | 27 ms |
| KVM nested in Azure's Hyper-V | 23 to 28 µs | the SDK's `dotnet build`: 20.7 s | 7.8 s | 6.2 s |
| KVM on hardware | not measured | | | |

On x64 an efficiency mode's call sets seven registers on WHP (one call of the platform, batched) and none on KVM,
where a loop at CPL 0 reads them from the mailbox. On Windows on Arm the platform's calls for registers take 12 to 21
µs each: arm64's Hyper-V has no page of registers shared with the host, as x64's has, and every access is a hypercall
(an inference from QEMU's and Linux's code for Hyper-V, not measured apart).

## The ways

### A. A cheaper exit

- **A1. macOS: a virtual processor for each thread (lanes). Done**, below. Hypervisor.framework runs a processor on
  the thread that made it and on no other, and the kernel's tasks are threads of the host each: so each CPU had a
  processor on a thread of its own, and a run took two wakeups. A thread that makes its own runs it itself.
- **A2. Windows on Arm: no setting of the PC.** Half of an exit is `WHvSetVirtualProcessorRegisters` for the PC past
  the HVC. The host could make the HVC a NOP in the machine's page of code after it exits instead (the Snapdragon's
  caches need no maintenance for it: CTR_EL0 has IDC and DIC), or ask for an interrupt (`WHvRequestInterrupt`, 3.1 µs
  for the call) so that the guest leaves by its vector. An estimate: 12 to 15 µs an exit, still two hundred times the
  mailbox's 77 ns. Not worth it alone.
- **A3. Windows x64: no registers set for a call.** KVM's way on WHP too: the loop at CPL 0 reads a call from the
  mailbox, and an exit (OUT) says that it is done. It saves the setting of seven registers, not measured apart (an
  estimate: 0.3 to 1 µs). Whether an exit can leave RIP past its instruction (HLT), so that nothing is set at all, is
  to be found out.
- **A4. KVM on hardware: measure it first.** A call is one `KVM_RUN` already, with no ioctl for registers; there is
  little left to take away.
- **A5. A cheaper hand-over between the two threads** (Mach's `semaphore_wait_signal`, a thread woken on the core of
  the one that wakes it as `TaskBaton` does on Linux). Below lanes in every way; only where a thread can have no
  processor of its own.

### B. Fewer exits

- **B1. Page faults answered inside the machine.** The code at EL1 of Windows on Arm walks the kernel's tables (Sv48)
  itself and leaves only for the guest's own faults. The same could be done by macOS's code at EL1 and by a handler at
  CPL 0 on x64, where it also has to know which pages hold code that the engine translated (those are kept
  write-protected).
- **B2. Page tables for each address space** on x64 (a change of the address space a change of CR3), and **B3. linked
  and indirect jumps looked up inside the machine**: both in guest-cpu-engine.md's Still to do. The SDK's build on
  nested KVM left the machine 1.4 million times, 237,000 of them for page faults.
- **B4. The simplest system calls answered by the code at EL1** (`getpid`, `gettid`, `getuid`, `rt_sigprocmask` that
  changes nothing pending). It depends on the kernel's structures, and gains little.
- **B5. Stretches of system calls run on the engine's own code.** macOS and Windows, on Arm and on x64, use this
  approach (below); KVM does not yet.
  After an exit the guest goes on in the engine's machine code or interpreter for a while instead of
  entering the machine again; a stretch with no system call in it enters the machine. A task's own record of how often
  it leaves chooses. Entering costs an exit E and the stretch's time T; the engine takes k·T for it. With E = 25 µs
  and k = 3.5 (Windows on Arm) the engine is ahead for stretches shorter than 10 µs; with E = 3 µs, 1.2 µs; with
  E = 0.65 µs, 0.26 µs. On an arm64 host the engine and the
  machine run on the same `struct kw_regs`, and snapshots already go from one to the other; a flush has to reach both.
  On x64 the machine's code (memory at `[R15 + address]`) is not the engine's (memory through the TLB): the engine
  makes both. Prior work: VMware's translation of instructions that exit, in
  clusters (Agesen et al., USENIX ATC 2012). It does not help where system calls come every 10 to 50 µs, but it makes
  the efficiency mode never slower than no machine.
- **B6. The mode chosen by an exit measured when the machine is made** (in Still to do too).

### C. Variants of the latency mode

Not this document's subject, noted for completeness: the waiting side on the other hardware thread of the same core
with MONITORX/MWAITX (AMD, at CPL 3) or UMWAIT/TPAUSE (Intel's WAITPKG), so that it takes little of the core; KVM's
halt polling; WHP's doorbell (`WHvRegisterPartitionDoorbellEvent`), which may wake the host without an exit of the
processor (not documented either way).

### D. Other designs

- **D1. The kernel inside the machine.** `unkernel.wasm` compiled to the host's machine code and run at EL1 (CPL 0):
  system calls, page faults and task switches stay in the machine, with neither an exit nor a second core, and .NET is
  the monitor and the devices; the machine leaves only for the kernel's imports of devices (block, vsock, network,
  console) and when it idles. It needs a compiler of Wasm to machine code (one of the engine's own, on `Asm.cs` and
  `Arm64Asm.cs`, or wasm2c and clang when the repository is built), task switches as switches of stacks inside the
  machine in place of `TaskSwitcher`'s threads, and the 83 imports parted into those inside and those outside.
  Snapshots fit: a parked task has all of its state in memory already. Against it: two ways to run the kernel, a
  compiler that would not be crossgen2's, and code that is not .NET's. The same machine code outside a machine, on
  stacks of its own, would switch tasks without handing over between threads. Prior work: gVisor's KVM platform,
  Solo5's hvt.
- **D2. A real arm64 Linux kernel in the machine** on arm64 hosts, as WSL 2 and Lima have it: the fastest, and not
  this project. A point of comparison.
- **D3. No machine, and the host's MMU**: a mirror of the guest's addresses in the host's (tried on a branch on Windows
  on Arm, guest-cpu-engine.md): no exits at all, but address spaces are dear (300 processes took 311 ms where the
  machine code took 69).
- **D4. The whole process in the machine** (Dune, gVisor's bluepill): CoreCLR's own system calls, its threads and its
  suspensions for the collector would all be the machine's to answer, on Windows and macOS. Not realistic.

## Lanes on macOS

`kernel/cpu/AppleProcessor.Lanes.cs`; on in the efficiency mode, off with `RULIDOT_CPU_HVF_LANES=0`; guest-cpu-engine.md
has how it is made.

- A thread that runs the guest's code makes a processor at its first run, sets it up for the CPU's code and box
  (again whenever it runs another CPU's), and runs it itself: the code at EL1 is the same, and its HVC that parks once
  the box's word is written is where the run returns. The lanes of a CPU run one at a time and share its box and tables;
  the code at EL1 keeps nothing but what is in the box, so any of them goes on from where another left.
- **What Hypervisor.framework does**, found with a program of a few lines: a thread has one processor at most (a second
  is refused as busy); neither the thread's end nor `hv_vm_destroy` gives a processor back (a process whose threads
  left 64 so has none, for ever, even in a virtual machine made again); `hv_vm_destroy` is refused while a thread that
  has a processor lives. So each thread destroys its own as it ends: a key of the thread's (`pthread_key_create`) whose
  destructor is `hv_vcpu_destroy` itself, called with the processor's number. (A key's value of 0 is none: the
  processor 0, if a lane has it, stays the process's, and then no other is 0. With the key 200 threads one after
  another made one each.) The virtual machine stays for the process's next machine while threads have processors.
- **64 processors.** A guest's thread is a thread of the host's, so a busy guest has more threads than the process has
  processors, and so have several machines at once (the tests run a dozen). Lanes leave 16 of the 64 for the
  processors of CPUs yet to be made, the CPUs' that there are counted too: without that, a machine made after others
  found none for its CPU and ran without the virtual machine, and an SMP machine one of whose CPUs had one and the
  other none could not start. A lane is counted until its thread has ended, which is all that can be known of it. A
  thread that finds none for it hands its runs over to the CPU's processor, which each CPU has on its own thread as
  before, and asks again a tenth of a second later. The two kinds share the box: the processor's thread goes
  on only for a run handed over to it, and a lane runs only while that thread sleeps.
- **Measured** on an Apple M4 (macOS 27.2): the base shell's programs (`eng/a64x/bench/programs.sh base 3`: three
  rounds in one boot, the median), ms, one CPU; the same output from each:

| | `jit` | latency | efficiency, handed over | efficiency, lanes |
|---|---|---|---|---|
| `dd`, 200,000 system calls | 20.4 | 47.1 | 1,100 | 170 |
| `dd` to `dd` through a pipe | 12.6 | 28.8 | 468 | 75.9 |
| Shell loop | 43.5 | 18.4 | 30.4 | 18.7 |
| awk | 275 | 111 | 164 | 113 |
| sort | 147 | 70.3 | 107 | 70.3 |
| md5sum of 32 MiB through a pipe | 136 | 67.2 | 77.7 | 59.4 |
| gzip | 78.2 | 33.2 | 43.0 | 33.0 |
| 300 processes | 23.1 | 41.1 | 280 | 70.0 |
| The process's CPU time (user and system), boot and all | 3.17 s | 3.22 s | 8.61 s | 2.74 s |

  On four CPUs, 200,000 system calls took 1,113 ms handed over and 169 with lanes, the pipe 279 and 47, 300 processes
  258 and 70, and the process's CPU time was 9.6 s and 3.3 s (the latency mode's 4.0 s, `jit`'s 4.0 s).

- **What is left** is the exit itself: a system call takes 0.8 µs with a lane against the latency mode's 0.23, and
  the HVC and the run again are 0.62 to 0.65 of it (which stretches, below, take away where calls come close
  together). Another CPU's interrupt is seen when the slice's timer next looks (every 30 µs), as before in the
  efficiency mode; the processor's run could be ended for it by `hv_vcpus_exit`.

## Stretches on macOS

`CpuEngine.Unchanged.cs` and `AppleProcessor.Watch.cs`; on in the efficiency mode, `RULIDOT_CPU_HVF_STRETCH` the most
instructions of a stretch (16,384; 0: none); guest-cpu-engine.md has how it is made.

- **A stretch.** After a system call or a fault that the kernel has answered, the guest's code goes on in the engine's
  machine code, as it does without a machine (the engine of such a CPU makes blocks again, where without stretches it
  made none). Where it calls the kernel again within the stretch's instructions, the machine was not entered for it at
  all; where not, the rest of the slice runs in the machine. A longer stretch makes the next returns of its address
  space go to the machine straight, one, then three, seven and so on to 64, and a shorter one halves that again. Code
  that has no block yet ends a stretch too, and the machine runs it, until stretches have come to it four times: most
  of a program's start runs a few times, and a block costs some 0.4 µs an instruction to make against an exit's 0.7
  (without that, a .NET program's run, its runtime's start and JIT, took a fifth longer with stretches than without,
  and with it as long). The engine and the machine run on the same `struct kw_regs`, and the guest's counter counts on
  from one to the other.
- **What the engine made code of, the machine may not write.** A store of the engine's into a page of its code comes
  by the engine (the write TLB never holds such a page) and has the page's code compared before it runs again; one of
  the machine's would not. So the page is read-only in the machine's own tables (stage 2, `hv_vm_protect`), which the
  code at EL1 knows nothing of, from before its code is read; a store there leaves the machine for the host, which makes
  the page writable again, tells every engine of the memory as of a store of its own, and lets the guest go on with the
  store. The other way round needs nothing new: the guest's IC IVAU on the engine's code drops the page from the host's
  instruction cache, which is the machine's too. Where the machine writes into the engine's code in more than one of
  eight stretches of a window of 256 (a JIT that writes beside code the engine has made), a store costs more than a
  stretch saves, and the next 4,096 returns go to the machine straight. A CPU told of more stores than it keeps (4,096,
  as of announcements) takes them for a store into every page of its code.
- **Another CPU's store, and its IC IVAU in the machine.** A store on one CPU's engine into code that another CPU's
  engine has made comes by neither: the engines see it at the IC IVAU that follows it, as without a machine. A stretch
  may end between the two, and the machine's IC IVAU reached nobody. So with several CPUs the machine leaves for EL0's
  cache maintenance (SCTLR_EL1.UCI clear), and the engine runs the instruction, which announces the page to the others.
  In the machine CTR_EL0 says DIC 0 and IDC 1, as the engine's does for IC IVAU: a guest makes IC IVAU and no DC CVAU.
- **An address space that comes back.** The machine's instruction cache goes at every change of the address space,
  so that a page that has other code with nothing said of it (a process that has the first table and the pages of one
  that has ended) runs what it holds now. The engine's code of the guest's pages is that cache now, and goes as it does:
  each page of it is compared with what it was made from, by its snapshot, before it runs again. Without that a unit
  test ran the old code 1,997 times in 1,999.
- **What Hypervisor.framework does**, found with a program of a few lines: `hv_vm_protect` works in the host's pages
  of 16 KiB (four of the guest's: a store into any of them leaves) and takes 0.25 to 0.36 µs; a store into a read-only
  page leaves as a fault of permission, and with the page writable again and the run again it took 2.6 µs more than a
  store that does not leave. A store into a read-only page that neither the host nor the guest has touched yet leaves
  as a fault of translation instead (and a read of it does not leave): the first build of this took only the other, and
  the kernel ended on Alpine's first program.
- **Measured** on an Apple M4 (macOS 27.2): the base shell's programs (`programs.sh base 5`: five rounds in one boot,
  the median), ms, one CPU; the same output from each:

| | `jit` | latency | efficiency, lanes | efficiency, lanes and stretches |
|---|---|---|---|---|
| `dd`, 200,000 system calls | 17.5 | 44.4 | 172 | 23.0 |
| `dd` to `dd` through a pipe | 11.5 | 23.3 | 73.5 | 14.4 |
| Shell loop | 44.2 | 19.3 | 18.9 | 18.9 |
| awk | 290 | 112 | 115 | 114 |
| sort | 150 | 74.2 | 74.1 | 75.1 |
| md5sum of 32 MiB through a pipe | 133 | 65.2 | 57.9 | 57.0 |
| gzip | 82.9 | 34.9 | 33.7 | 32.1 |
| 300 processes | 20.1 | 40.0 | 67.2 | 25.3 |
| The process's CPU time (user and system), boot and all | 5.0 s | 5.2 s | 4.3 s | 3.1 s |

  On four CPUs (three rounds), 200,000 system calls took 170 ms with lanes alone and 25.7 with stretches, the pipe 52.0
  and 13.8, 300 processes 71.4 and 41.3, and the process's CPU time was 3.4 s and 2.4 s (the latency mode's 4.1 s,
  `jit`'s 4.0 s). In none of these runs did the machine write into a page of the engine's code.
- **The most of a stretch.** 4,096, 16,384 and 65,536 instructions came out alike but for processes: 300 of them took
  45.0, 22.2 and 25.2 ms (a program's start, so it seems, goes longer than 4,096 instructions between calls of the
  kernel's, and mostly not longer than 16,384). That was a build before the two that follow (code not made yet, an
  address space that comes back), which take processes to the 25.3 ms above, and on four CPUs from 35.2 to 41.3.
- **What is left.** Another CPU's store into code that this CPU's engine runs is seen when the engine next looks at a
  block's start, as another CPU's IC IVAU is. A guest that keeps writing within 16 KiB of its code pays an exit for
  each store until the stretches pause; with several CPUs every IC IVAU in the machine is an exit too (a JIT's new
  page of code, 64 of them). Each CPU of the efficiency mode has the engine's cache of code again, memory
  that it had not with lanes alone.

## Stretches on Windows on Arm

Efficiency mode enables stretches by default for all supported CPU counts. `RULIDOT_CPU_WHP_STRETCH` sets the
instruction limit per stretch (16,384 by default, 0 to disable). Set `RULIDOT_CPU_WHP_STRETCH_CPUS=1` to keep
stretches on single-CPU machines only, or raise that limit to include larger machines.

- **The same stretches**, from the same code: after a return of the kernel's the guest's code goes on on the engine's
  machine code, and where it goes on longer than a stretch, in the machine. The engine's state of an address space
  (how many returns go to the machine straight) is kept by its key, since the machine's tables are of one address space
  at a time; at a change of the address space the machine's tables are made again, a page of code mapped again comes to
  the instruction cache as it is now, and the engine's code is compared with its snapshot before it runs again, as on
  macOS. Code that has no block yet is made at once: an exit is 25 µs here, longer than most blocks take to make.
- **What the engine made code of, the machine may not write**, in stage 2 as on macOS: the tables of stage 1 are the
  shim's, of each processor alone, and nothing reaches another processor's TLB at once. The platform has no call that
  changes the rights of a mapping: the page is taken out of the partition and mapped again, readable and executable
  (WHvUnmapGpaRange and WHvMapGpaRange of one page, 13 to 17 and 10 to 12 µs, eng/whp-arm64), and given to the
  hypervisor at once (populate), once for each page of code. A store there exits as an access of a page that the
  partition does not have (0x80000000); the host maps the page writable again, tells every engine of the memory as of
  a store of its own, and runs the processor again, which makes the store again. A processor that touches the page
  while another maps it again exits the same way, and runs again once the lock says the page is there. Stage 2's pages
  are the host's, of 4 KiB here.
- **Several CPUs.** A JIT can write code during a stretch and issue IC IVAU later in the machine. The store bypasses
  stage 2, so other engines need that notification even when no write fault occurred. With UCT and UCI clear,
  `Arm64Shim.asm` answers CTR_EL0 with the engine's value (IDC and DIC clear) so the guest still issues the instructions.
  When the virtual processor itself has both IDC and DIC, the shim checks DC CVAU against the kernel's read permissions
  and handles IC IVAU by setting one word per CPU in a shared page. Missing permissions or accessed bits, other cache
  operations and processors requiring explicit cache maintenance take the interpreter path.
- **Receiving the notification.** Each engine checks its word before a stretch, at each generated block and before
  interpreting instructions. It clears the word atomically, drops its page slots and checks cached code against
  memory as it uses each page again. This covers aliases and combines many cache lines into one notification.
  It can also cause an unrelated page to be checked again. The page stays mapped until the partition is destroyed,
  even if a CPU goes away while another is writing its word.
- **Measured** on a Snapdragon X Elite (Windows 11 on Arm, on the mains, HighQoS asked for the process): the base
  shell's programs (`programs.sh base 5`), the median of five rounds in one boot, ms, one CPU; the same output from each:

| | `jit` | latency | efficiency | efficiency and stretches |
|---|---|---|---|---|
| `dd`, 200,000 system calls | 27.7 | 59.2 | 6,383 | 31.7 |
| `dd` to `dd` through a pipe | 34.1 | 35.9 | 2,544 | 36.8 |
| Shell loop | 83.7 | 43.0 | 70.4 | 42.9 |
| awk | 608 | 184 | 526 | 542 |
| sort | 292 | 102 | 316 | 250 |
| md5sum of 32 MiB through a pipe | 458 | 90.6 | 211 | 162 |
| gzip | 153 | 45.7 | 95.5 | 65.7 |
| 300 processes | 60.7 | 39.5 | 732 | 70.1 |
| The process's CPU time (user and system), boot and all | 9.0 s | 7.75 s | 49.7 s | 7.9 s |

  A second run with stretches: 45.2, 35.5, 40.5, 498, 235, 155, 69.4 and 75.1 ms, 7.5 s. The machine made 138 pages
  read-only and wrote into none of them. On four CPUs with stretches (`RULIDOT_CPU_WHP_STRETCH_CPUS=4`, three rounds)
  200,000 system calls took 31.1 ms against 57.1 in the latency mode, the pipe 17.0 against 53.9, processes 75.6
  against 95.0, awk 225 against 115, and the process's CPU time was 5.5 s against 7.1 (`jit` 7.0).
- **The most of a stretch.** 1,024, 4,096, 16,384 and 65,536 instructions came out alike but for processes (280, 201,
  75 and 76 ms) and the CPU time (9.3, 8.4, 7.5 and 7.5 s). Neither moves awk, sort and md5sum: with no stretches at all
  the efficiency mode takes as long for them, so it is the mode's, not the stretches'.
- **A .NET program** (`artifacts/guest`'s, its runtime's start, JIT and checks, Debian), seven runs in one boot, one
  CPU: from the second run on 0.57 to 0.84 s with stretches and 0.65 to 0.84 without; the first 1.4 s against 0.9.
  Its runtime has the engine make code of some 4,100 pages, each made read-only in stage 2, and its JIT writes beside
  code 1,230 times.
- **Two CPUs on Windows on Arm.** Each row below is a separate boot of Debian with 1 GiB in efficiency mode.
  The guest ran `Rulidot.GuestApp` seven times from a read-only mount. All checks passed. Times are in milliseconds.
  The counts from `--verbose` include boot and all seven runs on both CPUs. “Other exceptions” includes instructions
  passed to the interpreter, including cache operations before the shim handled them.

| Configuration | First run | Median of runs 2–7 | WHP runs | Other exceptions |
|---|---:|---:|---:|---:|
| PR #75 default, stretches off | 1,252 | 662 | 114,214 | 7,071 |
| PR #75 with stretches enabled | 2,181 | 953 | 164,693 | 99,352 |
| Stretches with the EL1 notifications, now the default | 1,923 | 675 | 64,598 | 6,119 |

  The first run still pays for translating code and protecting pages. The median of later runs was within 2% of
  the run without stretches. Absolute times varied across sessions.
- **Four CPUs with the defaults of each build.** In efficiency mode with 512 MiB and the base shell,
  `programs.sh base 3 syscalls pipe processes` gave these medians over three rounds in one boot, in ms.

| Workload | PR #75 default | With stretches by default |
|---|---:|---:|
| 200,000 system calls | 5,283.2 | 102.0 |
| Pipe | 1,126.0 | 63.4 |
| 300 processes | 629.5 | 138.0 |

- **What is left.** A guest that writes beside its code pays two calls of the platform's and an exit for
  each store, some 50 µs, until the stretches pause. Code between the calls of a pipe that computes runs on the engine.

## Stretches on Windows x64

Efficiency mode has stretches by default, for any number of CPUs, with the same two knobs as on Windows on Arm:
`RULIDOT_CPU_WHP_STRETCH` (65,536 instructions by default, 0 for none) and `RULIDOT_CPU_WHP_STRETCH_CPUS`.
`RULIDOT_CPU_WHP_SPACES=64` has the machine keep the page tables of so many address spaces besides, as it does where
there are no stretches; not measured here, and off (0) by default.
`kernel/cpu/CpuEngine.HypervisorStretches.cs` has what is x64's own.

- **Two kinds of code.** On the other hosts the machine runs the guest's code and the engine its own; here the machine
  runs the engine's code too, made for it: memory at `[R15 + address]` by the machine's page tables, calls on the
  machine's stack. The host cannot run that. So an engine whose machine leaves by exits makes a page's blocks for the
  side that comes to run them (`CodeSide`): the machine's as before, and the host's as an engine without a machine
  makes them, on the TLB. Each side has a translator, slots and a jump cache of its own, and its blocks belong to a
  register map of its own, so neither side ever enters the other's code. Both are in the one code cache.
- **What is shared needs no telling.** A fill of the TLB maps the page in the machine too, and a flush takes it from
  both, as before. Code is made of a page only once neither the write TLB nor the machine's page tables let a store
  there pass; a store of the machine's into such a page is a page fault that this engine answers, and it empties the
  page's slots on both sides. There is no stage 2 to watch and no pause for stores, as on macOS and on Windows on Arm.
  The guest's registers, flags and exclusive monitor have the same form on both sides when no code runs, which is when
  they take turns.
- **When.** As on the other hosts: after a system call or a fault the guest goes on on the host's code, and on in the
  machine where the stretch is used up, and then the next returns of its address space go to the machine at once, up to
  64 of them. Code that the host's side has not run yet is interpreted until it is hot (`RULIDOT_CPU_HOT`), as without a
  machine; the machine's is made at once. Registers are chosen for each address space (`RULIDOT_CPU_ADAPT`) in the
  machine only: a stretch is short.
- **And where the machine is left again and again.** The machine's code leaves it for each jump that is not linked yet,
  each indirect jump and page that is not known yet (B3), each read of the counter and each IC IVAU, wherever the
  kernel's last return was. After four such exits in a row with fewer than 16,384 instructions before each (about an
  exit's time) the guest goes on on the host's code, for as long as a stretch at first, and for twice as long each time
  that the machine is left so again soon after (up to 2^24 instructions). The .NET workload below ran the machine 0.24
  million times with it, 1.34 million times with stretches after the kernel's returns alone, and 2.0 million times with
  none, and Redis answered 164,000 SETs a second for 41,000 before reads of the counter were counted (16 commands at a
  time).
- **The machine's page tables are made anew only when it is entered.** They are of one address space, so each change of
  it cleared them and mapped again what the TLB brought back. With stretches they are left behind until the machine runs
  next, and then made from the TLB (`VmCatchUp`): two processes that answer each other over a pipe took 230 ms for 395,
  over a Unix socket 273 for 351 and over TCP 229 for 299 (five boots each).
- **Measured** on a Ryzen 7 255 (Windows 11, VBS on): the base shell's programs (`programs.sh base 5`), the median of
  five rounds in one boot, ms, one CPU; the same output from each:

| | `jit` | latency | efficiency, no stretches | efficiency and stretches |
|---|---|---|---|---|
| `dd`, 200,000 system calls | 33.3 | 53.2 | 1,097 | 30.7 |
| `dd` to `dd` through a pipe | 29.1 | 34.0 | 484 | 22.8 |
| Shell loop | 157 | 56.0 | 110 | 86.7 |
| awk | 887 | 399 | 764 | 770 |
| sort | 463 | 425 | 439 | 413 |
| md5sum of 32 MiB through a pipe | 142 | 169 | 175 | 157 |
| gzip | 167 | 123 | 146 | 137 |
| 300 processes | 54.3 | 92.9 | 435 | 71.4 |
| The process's CPU time (user and system), boot and all | 12.9 s | 16.0 s | 20.5 s | 10.0 s |

- **Four CPUs** (three rounds): 200,000 system calls took 36.8 ms (1,129 without stretches, 59.9 in the latency mode,
  47.2 on the engine alone), the pipe 21.5 (274, 25.5, 35.7), processes 83.8 (387, 95.6, 85.0), and the process's CPU
  time was 8.0 s (14.9, 11.7, 11.9).
- **Other programs**, the median of three boots each, and of seven for .NET in the efficiency mode (Debian from the CLI;
  Redis 8 and nginx in containers with two CPUs, 50 and 8 clients). The servers' figures vary from boot to boot, up to
  twofold (GET with `jit` from 88,000 to 212,000):

| | `jit` | latency | efficiency, no stretches | efficiency and stretches |
|---|---|---|---|---|
| Perl, 10,000 round trips over a pipe, ms | 173 | 436 | 2,294 | 191 |
| The same over TCP on the loopback, ms | 206 | 329 | 2,726 | 164 |
| Nine loops of 150 starts of Debian's programs (30 of Perl), ms | 865 | 1,109 | 6,375 | 1,131 |
| Perl, a hash of strings, ms | 1,110 | 818 | 792 | 812 |
| Perl, regular expressions, ms | 1,959 | 1,376 | 1,218 | 1,182 |
| gzip -9, ms | 1,021 | 567 | 688 | 669 |
| sort -rn of a million lines, ms | 1,003 | 778 | 1,216 | 1,042 |
| .NET, two CPUs: JSON, regex, GC, threads, files, Kestrel, Roslyn; the whole, s | 14.6 | 12.9 | 21.7 | 20.1 |
| of it, the first compilation by Roslyn, s | 7.0 | 6.3 | 8.4 | 9.3 |
| Redis, GET, requests a second | 104,000 | 171,000 | 13,800 | 167,000 |
| Redis, SET, 16 commands at a time, requests a second | 234,000 | 267,000 | 39,800 | 163,000 |
| nginx through a published port, kept connections, requests a second | 10,300 | 13,100 | 8,000 | 10,400 |

- **A system call every so many instructions.** A Perl loop with a system call after each 10 to 10,000 rounds (550
  instructions each) took as long as without stretches or less, from 0.31 of the time at 10 rounds to 0.99 at 200 and
  300. Small files on 9P took 0.5 to 1.0 of the time.
- **The most of a stretch.** With the base shell's programs, 4,096, 16,384 and 65,536 instructions differed in processes
  alone (256, 99 and 101 ms), and those are BusyBox's, linked statically. A start of one of Debian's programs is longer:
  the loops above took 1,625, 1,274 and 1,187 ms with 16,384, 65,536 and 262,144. With 262,144 the Perl loop was slower
  than with 16,384 by a sixth to a third at 200 to 600 rounds (110,000 to 330,000 instructions), as those then run on
  the host's code to their end or nearly, and with 65,536 by an eighth at 100.
- **What it costs.** What runs on both sides is translated twice (109 to 113 MiB of code for the .NET workload's two
  CPUs against 87 to 91), and each CPU's state is 17 MiB larger, committed when the engine is made and in memory as it
  is touched.
- **Checked** by `HypervisorStretchTests` (what a call is followed by runs outside the machine, a longer stretch goes on
  in it; code written on one side is new on the other, by the kernel and by another CPU too; faults; address spaces that
  take turns; the machine's page tables after changes that came while it did not run; code that leaves the machine too
  often; the test programs in short slices, each begun outside the machine and gone on with in it, register by
  register against an engine without a machine) and by the tests that boot a kernel, with
  `RULIDOT_HYPERVISOR=auto` and `RULIDOT_HYPERVISOR_MODE=efficiency`, CoreCLR's checks among them.
- **What is left.** Code that computes is as slow as the efficiency mode is without stretches. A program's first run of
  much code (Roslyn's, above) takes 7 to 15% longer than without stretches, and 1.3 times as long as on the engine
  alone; a .NET program that prints a line and ends takes 6 to 17% longer (188 ms for 177).
  Most of that is not the exits, and has not been found: with stretches without end, and 0.12 million runs of the
  machine, it took 9.6 s for the engine's 7.3. KVM has the same machine and the same code, and has stretches off: they
  have not been run there.

## Next, by host

| Host | Next |
|---|---|
| macOS | B1; another CPU's interrupt by `hv_vcpus_exit` |
| Windows x64 | B2 and B3; A3 measured |
| Linux x64, KVM on hardware | an exit measured; B5 as on Windows x64; B2 and B3 |
| Windows on Arm | Reduce the cost of writes to watched pages, A2, and D1 in the long run |
| KVM nested | B5 as on Windows x64; D1 in the long run |

## References

- Apple, Hypervisor: `hv_vcpu_create` and vCPU management:
  <https://developer.apple.com/documentation/hypervisor/vcpu-management>
- O. Agesen, J. Mattson, R. Rugina, J. Sheldon, Software Techniques for Avoiding Hardware Virtualization Exits, USENIX
  ATC 2012: <https://www.usenix.org/conference/atc12/technical-sessions/presentation/agesen>
- gVisor's platforms (ptrace, systrap, KVM): <https://gvisor.dev/docs/architecture_guide/platforms>
- Solo5 (hvt): <https://github.com/Solo5/solo5>
- A. Belay et al., Dune: Safe User-level Access to Privileged CPU Features, OSDI 2012: <https://www.usenix.org/node/170864>
