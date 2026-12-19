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
stretches between system calls on the engine's own code (Stretches on macOS). On x64 the machine keeps page tables
for each address space and looks up more jumps itself (B2 and B3, below). Their effect on KVM and WHP is still to
be measured.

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
- **Next**: B5 on the other hosts, where an exit costs more and it helps more (Windows on Arm first, whose machine's
  code is the guest's as on macOS; x64 needs a second cache of the engine's code); answering page faults inside the
  machine (B1); and further on, the kernel itself inside the machine (D1), which takes the exits and the hand-overs
  between threads away together.

## What an exit costs

Measured (guest-cpu-engine.md, `eng/whp-arm64/README.md`, and Lanes on macOS below for macOS's last column):

| Host | An exit and the run again | System calls, efficiency mode | latency mode | no machine |
|---|---|---|---|---|
| macOS, Apple M4 (Hypervisor.framework) | 0.62 to 0.65 µs | 5.4 µs each; 0.8 with lanes; 0.12 with stretches | 0.23 µs | 0.10 µs |
| Windows x64, Ryzen 7 255 (WHP, VBS on) | 2.9 to 3.0 µs | 200,000 in 700 to 740 ms | 80 to 90 ms | 40 to 50 ms |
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
- **B2. Page tables for each address space on x64. Implemented, unmeasured.** A change of CR3 brings back the
  mappings that still agree with the guest's tables, including pages mapped ahead of a fault and pages displaced
  from the engine's TLB. The host checks them on return because the kernel may change an inactive space silently.
- **B3. Linked and indirect jumps looked up inside the machine on x64. Implemented, unmeasured.** A linked jump
  checks a second slot for its page before it leaves. An indirect jump that misses the inline cache looks up a
  translated block by pc and page id. Both leave for the host if the mapping or code needs checking.
  See [guest-cpu-engine.md](guest-cpu-engine.md) for the checks and memory costs. Before B2 and B3 the SDK's
  build on nested KVM left the machine 1.4 million times, 237,000 of them for page faults.
- **B4. The simplest system calls answered by the code at EL1** (`getpid`, `gettid`, `getuid`, `rt_sigprocmask` that
  changes nothing pending). It depends on the kernel's structures, and gains little.
- **B5. Stretches of system calls run on the engine's own code. Done on macOS**, below. After an exit the guest goes on
  in the engine's machine code or interpreter for a while instead of entering the machine again; a stretch with no
  system call in it enters the machine. A task's own record of how often it leaves chooses. Entering costs an exit E and
  the stretch's time T; the engine takes k·T for it. With E = 25 µs and k = 3.5 (Windows on Arm) the engine is ahead for
  stretches shorter than 10 µs; with E = 3 µs, 1.2 µs; with E = 0.65 µs, 0.26 µs. On an arm64 host the engine and the
  machine run on the same `struct kw_regs`, and snapshots already go from one to the other; a flush has to reach both.
  On x64 the machine's code (memory at `[R15 + address]`) is not the engine's (memory through the TLB): a second cache
  of code, or the interpreter for those stretches. Prior work: VMware's translation of instructions that exit, in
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

## Next, by host

| Host | Next |
|---|---|
| macOS | B1; another CPU's interrupt by `hv_vcpus_exit` |
| Windows x64 | measure B2 and B3; then B5, with a second cache of code; A3 measured |
| Linux x64, KVM on hardware | measure an exit and the effect of B2 and B3 |
| Windows on Arm | B5 as on macOS; A2; D1 in the long run |
| KVM nested | measure B2 and B3 on the SDK build; B5; D1 in the long run |

## References

- Apple, Hypervisor: `hv_vcpu_create` and vCPU management:
  <https://developer.apple.com/documentation/hypervisor/vcpu-management>
- O. Agesen, J. Mattson, R. Rugina, J. Sheldon, Software Techniques for Avoiding Hardware Virtualization Exits, USENIX
  ATC 2012: <https://www.usenix.org/conference/atc12/technical-sessions/presentation/agesen>
- gVisor's platforms (ptrace, systrap, KVM): <https://gvisor.dev/docs/architecture_guide/platforms>
- Solo5 (hvt): <https://github.com/Solo5/solo5>
- A. Belay et al., Dune: Safe User-level Access to Privileged CPU Features, OSDI 2012: <https://www.usenix.org/node/170864>
