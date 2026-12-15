# whp-arm64: what the Windows Hypervisor Platform costs on Windows on Arm

On an arm64 host the guest's AArch64 code could run in a virtual machine, unchanged, instead of being translated
([docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md), "Or nothing translated"). The plan needs an EL1 shim
in the machine. It takes the guest's SVCs and aborts, and passes the system calls to the kernel on the host. A
timer or the host ends the slices. Whether that pays depends on numbers nobody has measured on Arm. This program
measures them. It is not part of the solution.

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

## What is known only from headers and QEMU

None of this has run on Arm yet. The layout follows WinHvPlatformDefs.h of SDK 10.0.26100.0 for _ARM64_: the exit
reasons, the 272-byte exit context, WHV_ARM64_IC_PARAMETERS and the register names. The partition is set up as
QEMU's WHPX for Arm sets it up (target/arm/whpx, hw/intc/arm_gicv3_whpx.c):

- GICD at 0x08000000, ITS at 0x08080000, GICR at 0x080A0000
- the timer's PPI 27 and the PMU's 23
- GicrBaseGpa set on the processor
- the PC stepped by the host after an MMIO exit

What HVC does is left to the `probe` measurement to find out.
