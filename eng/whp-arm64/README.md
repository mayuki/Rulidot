# whp-arm64: what the Windows Hypervisor Platform costs on Windows on Arm

On an arm64 host the guest's AArch64 code could run in a virtual machine, unchanged, instead of being translated
([docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md), "Or nothing translated"). The plan needs an EL1 shim
in the machine. It takes the guest's SVCs and aborts, and passes the system calls to the kernel on the host. A
timer or the host ends the slices. Whether that pays depends on numbers that had not been measured on Arm. This
program measures them ([Measured](#measured), below). It is not part of the solution.

It makes a partition with two virtual processors (most measurements use the first alone) and the GICv3 that WHP needs on Arm, in this process and without
administrator rights. Its memory holds the code of [guest.asm](guest.asm), stage-1 tables and a mailbox page for each processor.
Every address there is both the virtual and the guest physical one. The code runs at EL1 with the MMU on: vectors,
calls into EL0, and handlers for SVC, data aborts and the virtual timer's interrupt.

| name | what is measured |
|---|---|
| `info` | What the guest sees: its EL, CNTFRQ_EL0, MIDR_EL1, the ID registers, CTR_EL0. Every other measurement needs this one. |
| `probe` | What HVC #0 (PSCI_VERSION, SMCCC_VERSION, Hyper-V's hypercall, a vendor function), HVC #1 and SMC #0 do from EL1. Each one is answered by the hypervisor, becomes an exit to this process (with HypercallExit on), or is an exception in the guest. |
| `hvc` | An HVC the hypervisor answers, and one that exits to this process, many times |
| `mmio` | A write to a page the partition does not have: an exit, the PC stepped, and a run again (what an emulated device costs) |
| `regs` | WHvSet/GetVirtualProcessorRegisters: the PC alone, and X0-X17 at once |
| `s2` | A read of a page the partition does not have yet. The host maps that one page and runs again. |
| `touch` | The first access to a page of the partition's memory, which no exit tells of; and WHvAdviseGpaRange, which gives the hypervisor pages beforehand |
| `sysreg` | The privileged instructions of a way into EL0 and back, one by one: which of them the hypervisor takes shows in the time |
| `svc` | SVC from EL0 to the shim and ERET back, inside the machine (the null system call) |
| `fault` | A data abort from EL0 that the shim answers by writing a descriptor, inside the machine |
| `spin` | A word through the mailbox from a host thread to EL1 spinning in the machine, and back: no exits |
| `syscall` | SVC from EL0 passed by the shim through the mailbox to a host thread and answered: a system call without an exit; then on both processors at once, with a host thread each |
| `cancel` | How soon WHvCancelRunVirtualProcessor stops a running processor, and how soon WHvRunVirtualProcessor has it running again |
| `kick` | WHvRequestInterrupt to a processor that runs EL0: an SGI, and an SPI that the guest has routed to itself; and the SPI to a processor that sleeps in WFI |
| `timer` | The virtual timer's interrupt (PPI 27 through the GICv3) taken from EL0 every 1 ms and every 100 µs: how late each one comes, and what EL0 loses to it, by runs of the same work with and without interrupts by turns |
| `broadcast` | One broadcast TLB invalidation (TLBI ...IS, DSB ISH) by what the other processor does meanwhile, in a partition of its own each time: whether it ends, and when |
| `tlbi` | TLB invalidations of a page and of everything, local and broadcast, many times; and a page taken from a processor that reads it all the time, until that one has faulted and mapped it again |
| `compute` | The same functions in this process and at EL0 in the machine, by turns on one logical processor after another: a dependent multiply, random reads in 1 MiB and in 64 MiB (with pages and with 2 MiB blocks in stage 1, and on the host's large pages where the process may have them), sequential reads. It checks that the results are the same, and says how much of either's time something else took. |

The guest's own times come from CNTVCT_EL0, which keeps counting while the processor is out. A time per exit
therefore includes the exit. The host's times come from Stopwatch. Each measurement is the best of several rounds.

## Running it

Run it on Windows 11 24H2 on Arm, build 26100.3915 or later, with "Windows Hypervisor Platform" turned on. The
feature is in Windows features, or turned on by the command below and a restart:

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform
```

Build it on any machine with the .NET 10 SDK and Visual Studio's C++ ARM64 build tools (for Native AOT). The output
is a single executable that needs no .NET on the device:

```powershell
dotnet publish eng/whp-arm64 -c Release -r win-arm64 -o artifacts/whp-arm64
```

If vswhere is not found, add `${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer` to PATH. Without Native
AOT, `-p:PublishAot=false --self-contained` works too.

On the device:

```powershell
.\whp-arm64.exe | Tee-Object whp-arm64.txt
.\whp-arm64.exe --only spin,syscall --pin 2,4     # the processor's thread on logical processor 2, the host's on 4
.\whp-arm64.exe --pin 1,2,5,6                    # and the second processor's on 5 and 6
.\whp-arm64.exe --only compute --on 5,9          # compute on these logical processors (default: one in four)
.\whp-arm64.exe --quick                          # a tenth of the counts
```

The program asks Windows for the high quality of service (`--qos high`, the default). Without it Windows may run a
process at a lower clock to save power, and it does that to one side of a comparison only (`--qos eco` has it do so
always: 2.9 times as long for the dependent multiply). The host's large pages need the right to lock pages in memory
(SeLockMemoryPrivilege), which nobody has by default; without it those rows are left out.

It prints the host, what WHP offers, each measurement, and at the end a table to paste back. When a measurement
fails, the program goes on with the next one, in a new partition. An exception the guest did not expect is reported with its vector, ESR,
and the label in guest.asm where it happened. A run that hangs is stopped after a timeout and reported with the
label where the processor was.

## Changing the guest's code

`Guest.g.cs` is generated from `guest.asm` by Visual Studio's armasm64 (the ARM64 build tools). The generated file
is checked in, so building the program does not need armasm64.

```powershell
pwsh eng/whp-arm64/gen-guest.ps1
```

The mailbox's offsets are in `guest.asm` (MB_*) and in `Machine.cs` (`Mb`). The two must stay the same.

## Measured

On a Snapdragon X Elite (X1E80100, 12 Oryon cores in three clusters) under Windows 11 (26300), `--pin 1,2,5,6`, high
quality of service. Where two whole runs differ by more than a tenth both are given. The rows of `kick`, `timer` and
`tlbi` are from a third run on quieter processors (`--pin 9,10,5,6`).

| measurement | result | details |
|---|---|---|
| HVC #0: PSCI_VERSION, SMCCC_VERSION, Hyper-V's hypercall, a vendor function; SMC #0 | the hypervisor answers | 284–327 ns for PSCI_VERSION |
| HVC #1: exit to this process and back | 22–25 µs | the exit's PC is at the HVC; stepped by this process |
| write to an unmapped page: exit to this process and back | 26 µs | the same |
| set PC; get PC; get X0-X17 at once; set X0-X17 at once | 12, 12, 21 and 18 µs | the processor stopped |
| stage 2 fault: exit, map a page, run again | 38–44 µs | the map alone 10–12 µs, an unmap 13–17 µs |
| first read of a page in the VM | 17–18 µs | whether the host has written it before or not |
| WHvAdviseGpaRange (populate), and the first read then | 15 µs for 16 pages, 4.6 µs for one; 60 ns | 0.8–1.2 µs a page for 16 pages and more |
| MRS CNTVCT_EL0; MSR CNTV_CVAL_EL0; MSR CNTV_CTL_EL0, at EL1 in the VM | 0.32, 0.35 and 0.37 µs | the hypervisor takes them |
| ISB; MSR FPCR; MSR TPIDR_EL0; MRS ICC_IAR1_EL1; DMB ISH | 8, 3, 2, 3 and 2 ns | it does not take these |
| SVC from EL0 to EL1 and back in the VM | 22 ns | |
| data abort from EL0 mapped by EL1, in the VM | 127 ns | |
| mailbox round trip, host thread to EL1 spinning in the VM | 77 ns | |
| SVC from EL0 answered by a host thread through the mailbox | 77 ns | median 83–94 ns |
| the same on two processors at once, a host thread each | 92–102 ns | the slower of the two; median 134–148 ns |
| WHvCancelRunVirtualProcessor until WHvRunVirtualProcessor returns | 10 µs | 90% 12 µs, max 0.5 ms |
| WHvRunVirtualProcessor again until the guest runs | 19 µs | 90% 20–23 µs |
| WHvRequestInterrupt, SGI 1 | no interrupt | accepted; nothing came in 1 s, with DestinationAddress the processor's MPIDR affinity |
| WHvRequestInterrupt, SPI 32 to a processor at EL0, until its handler has run | 4.0 µs | 90% 4.1 µs, max 55 µs; the call alone 3.1 µs |
| the same to a processor in WFI | 270 µs | 90% 310 µs, max 7.9 ms; on the busier processors a median of 320–440 µs and 90% at 3.8–4.9 ms |
| virtual timer every 1 ms: deadline to handler | 0.57 µs | 90% 0.63 µs, 99% 10 µs, max 8.3 ms |
| virtual timer every 100 µs: deadline to handler | 0.52 µs | 99% 0.63 µs, max 80 µs |
| what EL0 loses to one timer interrupt | 1.4 µs | 15 runs, 1.2 to 1.6 µs (every 100 µs; every 1 ms is too few to say) |
| one TLBI VAE1IS or VMALLE1IS with DSB ISH, the other processor never run, computing or in WFI | 1–9 µs | the first of its kind in a partition, by a counter of 52 ns |
| the same, the other processor stopped by an exit or by a cancel | **never ends** | not in the 2 s it was given; when the other one is run again, after 200 ms, it ends then |
| TLBI VAE1, DSB NSH, ISB | 55–92 ns | |
| TLBI VAE1IS, DSB ISH, ISB | 0.2–0.6 µs | while the other processor computes 0.3–0.7 µs |
| TLBI VMALLE1, DSB NSH, ISB | 1.4 µs | while the other processor computes 1.4–4.4 µs |
| TLBI VMALLE1IS, DSB ISH, ISB | 1.6–1.7 µs | while the other processor computes 1.7–5.1 µs |
| IC IVAU, DSB ISH, ISB | 12 ns | it does not wait for a processor that is stopped; the first one takes 60–190 µs |
| a page taken from a processor that reads it, until it has faulted and mapped the page again | 1.0–1.6 µs | 100,000 times, as many faults: the broadcast arrives |
| compute on processors 5 and 9: dependent multiply | 1.007x | in the VM for in this process, medians of 7 by turns; 1.006–1.011 in the four |
| random reads in 1 MiB | 1.006x | 1.003–1.007 |
| random reads in 64 MiB | 1.008x | 0.93–1.011 |
| random reads in 64 MiB, 2 MiB blocks in stage 1 | 1.011x | 0.986–1.020 |
| sequential reads of 64 MiB | 1.008x | 1.007–1.016 |
| time taken away by something else | 0.9–1.1% in the VM, 0.1–1.0% in this process | 600 gaps of more than 1 µs a second in either |

What it means for the engine is in [docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md) ("Or nothing
translated", and "The guest's code unchanged on Windows on Arm", which is made by these numbers): only a design without
exits can pay, and it pays. How to read some of the rows:

- An exit and back costs 22 to 26 µs. About 12 µs of that is the call that steps the PC, which the exit leaves at the
  HVC or the store. HVC #0 never leaves the hypervisor and costs 0.3 µs.
- **The machine does not slow a computation.** An earlier version of this program, without pinning, had 1.08 times
  for everything and 1.25 times for random reads in 64 MiB. By turns on one processor that is gone, and the machine
  takes 1% more; the same multiply takes 355 ms at one time and 730 ms at another, in the machine and in the process
  alike, so what the earlier version compared was most likely two clocks. Something else takes about as much from the
  machine (the gaps) as it is behind. Blocks in stage 1 change nothing at 64 MiB. Processor 1, where this machine's other programs run, has the same ratios with more noise (0.95–1.09).
- **A broadcast TLBI waits for every processor that has run and is not running.** Its DSB ends only when that one runs
  again. A processor that has never run, runs, or sleeps in WFI does not hold it up.
- The timer is as good as the processor it is on: the late ones are the host's own work in between. The earlier
  version reported means (36 and 15 µs), which a few of these pulled up.

## What came from headers and QEMU

The layout follows WinHvPlatformDefs.h of SDK 10.0.26100.0 for _ARM64_: the exit reasons, the 272-byte exit
context, WHV_ARM64_IC_PARAMETERS and the register names. The partition is set up as QEMU's WHPX for Arm sets it up
(target/arm/whpx, hw/intc/arm_gicv3_whpx.c):

- GICD at 0x08000000, ITS at 0x08080000, GICR at 0x080A0000
- the timer's PPI 27 and the PMU's 23
- GicrBaseGpa set on the processor
- the PC stepped by the host after an MMIO exit

WHV_INTERRUPT_CONTROL for Arm (32 bytes; Asserted is bit 34 of the second word) is from WHvRequestInterrupt's page in
Microsoft's documentation, and QEMU and OpenVMM fill it in so for SPIs. None of them says how an SGI names its
processor, and it did not work with the affinity in DestinationAddress.

All of it but the SGI worked as written on the Snapdragon X, and the GICv3 delivered the timer's PPI 27. `probe` found what HVC
does there. HVC #0 and SMC #0 are answered by the hypervisor (PSCI, SMCCC, Hyper-V's hypercalls). HVC #1 exits to
this process with the PC still at the HVC, so the host steps it, as after an MMIO exit.
