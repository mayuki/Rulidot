# whp-arm64: what the Windows Hypervisor Platform costs on Windows on Arm

On an arm64 host the guest's AArch64 code could run in a virtual machine, unchanged, instead of being translated
([docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md), "Or nothing translated"). The plan needs an EL1 shim
in the machine. It takes the guest's SVCs and aborts, and passes the system calls to the kernel on the host. A
timer or the host ends the slices. Whether that pays depends on numbers that had not been measured on Arm. This
program measures them ([Measured](#measured), below). It is not part of the solution.

It makes a partition with one virtual processor and the GICv3 that WHP needs on Arm, in this process and without
administrator rights. Its memory holds the code of [guest.asm](guest.asm), stage-1 tables and a mailbox page.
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
| `svc` | SVC from EL0 to the shim and ERET back, inside the machine (the null system call) |
| `fault` | A data abort from EL0 that the shim answers by writing a descriptor, inside the machine |
| `spin` | A word through the mailbox from a host thread to EL1 spinning in the machine, and back: no exits |
| `syscall` | SVC from EL0 passed by the shim through the mailbox to a host thread and answered: a system call without an exit |
| `cancel` | How soon WHvCancelRunVirtualProcessor stops a running processor, and how soon WHvRunVirtualProcessor has it running again |
| `timer` | The virtual timer's interrupt (PPI 27 through the GICv3) taken from EL0 every 1 ms and every 100 µs. It reports how late each one comes and what EL0 loses to it. |
| `compute` | The same functions in this process and at EL0 in the machine: a dependent multiply, random reads in 1 MiB and in 64 MiB (TLB misses through both stages), sequential reads. It reports both times and checks that the results are the same. |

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
.\whp-arm64.exe --quick                          # a tenth of the counts
```

It prints the host, what WHP offers, each measurement, and at the end a table to paste back. When a measurement
fails, the program goes on with the next one. An exception the guest did not expect is reported with its vector, ESR,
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

On a Snapdragon X (Qualcomm Oryon) under Windows 11 on Arm, with no options:

| measurement | result | details |
|---|---|---|
| guest | EL1 | CNTFRQ 19200000 Hz, MIDR 0x511f0011, CTR 0xb444c004 |
| probe: HVC #0 PSCI_VERSION | hypervisor | handled by the hypervisor: X0 = 0x10001 |
| probe: HVC #0 SMCCC_VERSION | hypervisor | handled by the hypervisor: X0 = 0x10004 |
| probe: HVC #0 Hyper-V hypercall 0 | hypervisor | handled by the hypervisor: X0 = 0xffffffffffffffff |
| probe: HVC #0 vendor function 0x86000000 | hypervisor | handled by the hypervisor: X0 = 0xffffffff |
| probe: HVC #1 | exit | exit to this process: immediate 1, X0 0x0; the exit's PC at the HVC/SMC, the register at the HVC/SMC; the guest then saw X0 0x5a5a |
| probe: SMC #0 PSCI_VERSION | hypervisor | handled by the hypervisor: X0 = 0x10001 |
| HVC answered by the hypervisor (PSCI_VERSION) | 302 ns | 200000 calls; host's clock 302 ns |
| HVC #1: exit to this process and back | 25.1 μs | 20000 calls, the PC stepped by this process; host's clock 25.1 μs |
| write to an unmapped page: exit to this process and back | 24.7 μs | 20000 writes, the PC stepped by this process (the exit's PC at the store, syndrome 0x93df8046); host's clock 24.7 μs |
| set PC | 11.0 μs | 20000 times, the processor stopped |
| get PC | 11.3 μs |  |
| get X0-X17 at once | 20.2 μs |  |
| set X0-X17 at once | 16.5 μs |  |
| stage 2 fault: exit, map a page, run again | 37.3 μs | 256 pages; the map alone 10.3 μs, an unmap 15.0 μs |
| SVC from EL0 to EL1 and back in the VM | 19.6 ns | 5000000 calls; host's clock 19.6 ns |
| data abort from EL0 mapped by EL1, in the VM | 128 ns | 256 pages a round, best of 20; the read alone 2.4 ns |
| mailbox round trip, host thread to EL1 spinning in the VM | 89.7 ns | 200000 round trips, best of 3: 116 ns, 89.7 ns, 90.3 ns |
| SVC from EL0 answered by a host thread through the mailbox | 93.5 ns | 200000 calls, best of 3; host's clock 94.1 ns |
| WHvCancelRunVirtualProcessor until WHvRunVirtualProcessor returns | 8000 ns | 300 times: 10% 7700 ns, 90% 11.5 μs, max 1485.4 μs |
| WHvRunVirtualProcessor again until the guest runs | 18.0 μs | 10% 17.7 μs, 90% 25.0 μs, max 367.9 μs |
| virtual timer every 1000 μs: deadline to handler | 36.0 μs | 200 interrupts in 207194.7 μs; latest 4168.3 μs; EL0 lost -25643.4 ns an interrupt |
| virtual timer every 100 μs: deadline to handler | 15.4 μs | 1000 interrupts in 115393.6 μs; latest 2597.0 μs; EL0 lost 5750 ns an interrupt |
| compute: dependent multiply (no memory) | 1.088x | in the VM 409.3 ms, in this process 376.3 ms; same result |
| compute: random reads in 1 MiB | 1.084x | in the VM 195.1 ms, in this process 179.9 ms; same result |
| compute: random reads in 64 MiB | 1.251x | in the VM 1528.7 ms, in this process 1222.2 ms; same result |
| compute: sequential reads of 64 MiB | 1.080x | in the VM 92.3 ms, in this process 85.4 ms; same result |

What it means for the engine is in [docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md) ("Or nothing
translated"): only a design without exits can pay. How to read some of the rows:

- An exit and back costs 25 µs. About 11 µs of that is the call that steps the PC, which the exit leaves at the HVC
  or the store. HVC #0 never leaves the hypervisor and costs 0.3 µs.
- The timer's rows are means, and one late interrupt in each run pulls them up. Without it they are 15.2 µs and
  12.8 µs.
- "EL0 lost" compares the run with a run without interrupts, which was not steady. The negative value at 1 ms shows
  that it cannot be trusted.
- `compute` runs the host's side on the main thread, on no processor in particular. The machine's side runs on a
  thread of its own (on `--pin`'s first processor, if given). The 8 % with no memory at all may come from the two
  sides running on clusters with different clocks.

## What came from headers and QEMU

The layout follows WinHvPlatformDefs.h of SDK 10.0.26100.0 for _ARM64_: the exit reasons, the 272-byte exit
context, WHV_ARM64_IC_PARAMETERS and the register names. The partition is set up as QEMU's WHPX for Arm sets it up
(target/arm/whpx, hw/intc/arm_gicv3_whpx.c):

- GICD at 0x08000000, ITS at 0x08080000, GICR at 0x080A0000
- the timer's PPI 27 and the PMU's 23
- GicrBaseGpa set on the processor
- the PC stepped by the host after an MMIO exit

All of it worked as written on the Snapdragon X, and the GICv3 delivered the timer's PPI 27. `probe` found what HVC
does there. HVC #0 and SMC #0 are answered by the hypervisor (PSCI, SMCCC, Hyper-V's hypercalls). HVC #1 exits to
this process with the PC still at the HVC, so the host steps it, as after an MMIO exit.
