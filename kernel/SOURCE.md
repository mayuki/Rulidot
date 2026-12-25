# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.link` | The UP and the SMP kernel as LLVM bitcode, linked by [Rilica](https://github.com/mayuki/Rilica): Linux with the `rulidot_cpu`, `rulidot_input`, `rulidot_net`, `rulidot_vsock`, `rulidot_virtio`, `rulidot_snd`, `rulidot_shm`, `rulidot_fb`, `rulidot_usb`, `rulidot_bt`, `rulidot_cam`, `rulidot_blk`, `rulidot_serial` and `rulidot_modules` imports; the base initramfs, command line and disk template. `eng/update-kernel` compiles it; a machine does not read it. See [the manifest](../upstream/manifest.json) and the build provenance below. | GPL-2.0-only |
| `unkernel.cil.dll` | The UP kernel compiled to CIL by Rilica (`eng/kernel-modules`, for a guarded memory), which is all that a machine of one CPU needs, with the CPU, input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial modules in the same assembly (`eng/update-kernel`) | GPL-2.0-only (the CPU's part GPL-2.0-or-later) |
| `unkernel.smp.cil.dll` | The SMP kernel, for several CPUs, compiled to CIL the same way | GPL-2.0-only (the CPU's part GPL-2.0-or-later) |
| `android/unkernel.wasm`, `android/unkernel.cil.dll` | Optional single-CPU Android kernel and matching saved assembly (see below). Rulidroid selects these for Android 17 and 14. | GPL-2.0-only |
| `cpu/` | The AArch64 CPU engine built into both saved kernels and available as `Rulidot.Kernel.Cpu.dll` for a WebAssembly kernel that is compiled at startup. | GPL-2.0-or-later |
| `guest/` | Guest patches and kwbox init helpers for the pinned release's initramfs | GPL-2.0-or-later |
| `patches/` | Rulidot's changes to unkernel's sources, as patches to the pinned commit: the contract with the kernel's CPU (the size of a CPU's block, and what the kernel and its CPU tell each other of code and of the clock), and patches added to unkernel's Linux series (rlcdev, free page reporting, the vDSO, the TCP relay, input, Ethernet, vsock, virtio, sound, shared memory, the framebuffer, USB, Bluetooth, the camera, block devices, serial ports, where a fork's child starts, the hooks of C# libraries), and one that lets upstream's build take Rilica's tools | GPL-2.0-or-later, as the file of unkernel it changes; a patch for Linux GPL-2.0-only, as Linux |
| `modules/`, `samples/` | Standard evdev, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial drivers, C# module API and example library for Linux initialization and procfs, put into the kernels by [the kernel's tool](../eng/kernel-modules/) ([instructions](../docs/kernel-modules.md)) | GPL-2.0-only |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## The kernel's CPU (`cpu/`)

Rulidot implements the Linux CPU contract in [KernelCpu](cpu/KernelCpu.cs). The engine translates
AArch64 guest code to the host's machine code or CIL and has its own interpreter. It was written
from the architecture specification and the upstream interface. It contains no upstream kwemu code.
See [the engine documentation](../docs/guest-cpu-engine.md).

[The kernel's tool](../eng/kernel-modules/) connects Linux to `rulidot_cpu`. Both saved kernels
call `KernelCpu.Seat` directly. Each CPU has its own instance and attaches the machine's memory.
The host sends options and receives reports through a shared page. The exports are
`rulidot_cpu_words`, `rulidot_cpu_option`, `rulidot_cpu_text` and `rulidot_cpu_close`.
The host uses the same module beside the application for a WebAssembly kernel, which it compiles at startup.

## Input (`modules/Input/`)

[RulidotInputDriver](modules/Input/RulidotInputDriver.cs) provides the keyboard, relative mouse and absolute pointer.
[InputImports](modules/Input/InputImports.cs) connects the managed driver to Linux. The saved
assemblies include both. A WebAssembly kernel uses `Rulidot.Kernel.Modules.dll`.
See [the module API](../docs/kernel-modules.md) for device configuration and replacement.

## Ethernet (`modules/Net/`)

[RulidotNetDriver](modules/Net/RulidotNetDriver.cs) owns device setup, interrupts, NAPI polling and TX.
[Linux](modules/Net/Linux.cs) binds calls to the current CPU's Linux instance.
[NetHost](modules/Net/NetHost.cs) binds the machine's network operations on CPU 0.

## Virtual sockets (`modules/Vsock/`)

[RulidotVsockDriver](modules/Vsock/RulidotVsockDriver.cs) manages the guest's AF_VSOCK
packet transport. [Linux](modules/Vsock/Linux.cs) provides per-CPU access to skbs and work queues.
[VsockHostServices](modules/Vsock/VsockHostServices.cs) binds the machine's device on CPU 0.

## Virtio transport (`modules/Virtio/`)

[RulidotVirtioDriver](modules/Virtio/RulidotVirtioDriver.cs) is the transport of the host's virtio
devices: it registers them, negotiates features and sets up, notifies and tears down virtqueues.
[Linux](modules/Virtio/Linux.cs) provides the platform device, the vrings and the interrupt line.
[VirtioHostServices](modules/Virtio/VirtioHostServices.cs) binds the machine's devices on CPU 0.

## Sound (`modules/Sound/`)

[RulidotSoundDriver](modules/Sound/RulidotSoundDriver.cs) registers the ALSA card and paces its
playback and capture streams. [Linux](modules/Sound/Linux.cs) provides per-CPU access to the card, the
streams' timers and the PCM core. [SoundHostServices](modules/Sound/SoundHostServices.cs) binds the
machine's sound card on CPU 0.

## Shared memory (`modules/Shm/`)

[RulidotShmDriver](modules/Shm/RulidotShmDriver.cs) keeps the exports of guest shmem files that
the host reads and writes in place, and answers the host's requests and the ioctls of `/dev/kwshm`.
[Linux](modules/Shm/Linux.cs) provides per-CPU access to the files, the pinned folios, the id table and the lock.
[ShmHostServices](modules/Shm/ShmHostServices.cs) binds the machine's device on every CPU.

## Framebuffer (`modules/Fb/`)

[RulidotFbDriver](modules/Fb/RulidotFbDriver.cs) gives the guest `/dev/fb0` when the machine has a display.
It chooses the mode, owns the life of the pixel buffer and checks mode changes and mappings.
[Linux](modules/Fb/Linux.cs) binds the calls to the current CPU's Linux instance and
[FbLayouts](modules/Fb/FbLayouts.cs) describes the state the driver keeps in Linux memory.
[FbHost](modules/Fb/FbHost.cs) binds the machine's display on CPU 0.

## Serial ports (`modules/Serial/`)

[RulidotSerialDriver](modules/Serial/RulidotSerialDriver.cs) serves `/dev/ttyACM0` to `ttyACM3`: it opens
the host's ports, moves the bytes and turns the host's status word into tty events.
[Linux](modules/Serial/Linux.cs) provides per-CPU access to the uart ports, the tty buffer and the transmit FIFO.
[SerialHostServices](modules/Serial/SerialHostServices.cs) binds the machine's ports on CPU 0.

## USB (`modules/Usb/`)

[RulidotUsbDriver](modules/Usb/RulidotUsbDriver.cs) is the guest's USB host controller: it models the
USB 2.0 and the USB 3 root hub over the same ports and hands every URB to the host whole.
[Linux](modules/Usb/Linux.cs) gives it the HCDs, the URB records and their lists on the current CPU.
[UsbHostServices](modules/Usb/UsbHostServices.cs) binds the machine's controller on CPU 0.

## Bluetooth (`modules/Bt/`)

[RulidotBtDriver](modules/Bt/RulidotBtDriver.cs) is the guest's HCI transport: it follows the host's
controller, orders what the kernel sends and checks what it receives. [Linux](modules/Bt/Linux.cs)
provides per-CPU access to the `hci_dev`, skbs and work items.
[BtHostServices](modules/Bt/BtHostServices.cs) binds the machine's controller on CPU 0.

## Camera (`modules/Cam/`)

[RulidotCamDriver](modules/Cam/RulidotCamDriver.cs) is the guest's V4L2 capture device. It negotiates
formats, runs the stream and fills the frames. [Linux](modules/Cam/Linux.cs) provides per-CPU access to
the video device, its buffers and the stream's timer. [CamHost](modules/Cam/CamHost.cs) binds the
machine's camera on CPU 0. [CamState](modules/Cam/CamState.cs) is the driver's record in Linux memory.

## Block devices (`modules/Blk/`)

[RulidotBlkDriver](modules/Blk/RulidotBlkDriver.cs) registers the machine's disks, submits their
requests and ends them. [Linux](modules/Blk/Linux.cs) binds calls to the current CPU's Linux instance.
[BlkHost](modules/Blk/BlkHost.cs) binds the machine's disks on CPU 0.
All twelve drivers ship in `Rulidot.Kernel.Modules.dll` too, for a WebAssembly kernel.

## Hooks of C# libraries (`modules/ModuleImports.cs`)

[ModuleImports](modules/ModuleImports.cs) has the hooks of the libraries that
[`eng/kernel-modules`](../docs/kernel-modules.md#link-your-own-library) puts into a kernel: functions that run while
Linux boots, and files under `/proc`. Linux asks for them at boot (patch `0029`), so the kernel is the same with
any libraries. The repository's has none.

## Provenance

Both kernels were built from Linux 7.4 by `eng/build-kernel.sh`. The Linux banner in
[the manifest](../upstream/manifest.json) names the commit of this repository, the compiler and the build's number. The
commit is of the branch that moved the kernel's build to Rilica: its sources are those of commit `c973603`, whose kernel
was linked by `wasm-ld`, with patches `0028` and `0029`. Both include the in-kernel TCP relay.
The compiler was clang 22.1.8 as apt.llvm.org packages it for Ubuntu 24.04, and Rilica brings LLVM 22.1.8 of its own.
The initramfs, command line and disk template came
from the pinned upstream release bundle. Rulidot adjusted the X.Org identifiers and the camera's
names in `rc`, rebuilt the guest's `kwbox`, and updated `/init` and `rc` as described below.

## What is changed of upstream (`patches/`)

In the contract's header, `0001` makes a CPU's block (`KW_CPU_SIZE`, which the kernel reserves in its
memory for each CPU) one page where upstream has 9 MiB, and up to 24 MiB that the kernel may choose
(`KW_CPU_SIZE_MAX`, which is the page too here: `kw.cache=` has nothing to choose). kwemu keeps its TLBs, its
decoded blocks and its JIT's tables there; this kernel's CPU keeps its own outside the kernel's memory and uses
144 bytes of the block (the public fields of `struct kw_cpu`, and the optional parts of the instruction set that
the kernel left on, for a snapshot). The guest has the 9 to 24 MiB again, for each CPU.

And `0007` adds a driver to Linux: rlcdev, the guest's side of managed devices
([../docs/managed-devices.md](../docs/managed-devices.md)): character devices that the host names and whose file
operations its C# code answers. It adds a patch to unkernel's Linux series (`kernel/patches/linux/`, after
`kw_defconfig`) with the driver (`drivers/char/rlcdev.c`), its wire format (`include/uapi/linux/virtio_rlcdev.h`)
and `CONFIG_RLCDEV=y`. The device is a virtio device of a private ID on the virtio transport (rulidot-virtio since
`0018`); a host that does not offer it
gets the kernel it had.

And `0008` turns on Linux's free page reporting: `CONFIG_VIRTIO_BALLOON=y` in `kw_defconfig` (which selects
`CONFIG_PAGE_REPORTING`), by a patch to unkernel's Linux series after rlcdev's. The stock `virtio_balloon` driver
then tells a host that offers a balloon over the virtio transport which blocks of pages are free, and Rulidot's host gives their
memory back to the operating system ([../docs/architecture.md](../docs/architecture.md), Free page reporting); a
host that does not offer it gets the kernel it had. The patch also has `virtio_balloon` report blocks of the
largest order, 4 MiB. Free page reporting follows the order of a pageblock unless a driver says otherwise, and
upstream's `kw_defconfig` has pageblocks of 256 KiB since Linux 7.4 (`CONFIG_PAGE_BLOCK_MAX_ORDER=6`): blocks that
small are taken again soon after the host gave their memory back, which it must then bring in anew, a page fault
at a time (a write of 32 MiB to a disk took 45 ms where it takes 17 ms). `page_reporting.page_reporting_order=6`
on the kernel's command line reports the small blocks all the same, for 6 to 9 MiB less of an idle machine's
memory.

And `0009` is the first of what Rulidot's CPU adds to the contract with the kernel's CPU, in the header and in a
patch added to unkernel's Linux series (`arch/wasm`). These additions have a version of their own,
`KW_RULIDOT_ABI_VERSION` (1 with `0009`, 2 with `0010`, 3 with `0011`), beside upstream's `KW_ABI_VERSION`, which
is 9 and which no patch here changes: a later version of upstream's contract then changes no number of
Rulidot's. A CPU that translates guest code may run what it made of a page's code only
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

And `0010` is version 2 of Rulidot's additions, with a vDSO for the guest, again in the header and in a patch added to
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

And `0011` is version 3 of Rulidot's additions, with the kernel's CRC-32C computed by its CPU, in the header and in a
patch added to unkernel's Linux series. The kernel is Wasm without SIMD and without an instruction for a CRC, so
Linux's `crc32c()` was the generic one there, a table and a byte at a time (upstream's own is tables and eight
bytes at a time since its series for Linux 7.4), and ext4 and its journal compute it over
every block of metadata they read or write: from a fifth to two thirds of the kernel's time where a file system
is busy with files. Every architecture that has such an instruction gives it to Linux by the same hook (`CONFIG_CRC32_ARCH` and
`lib/crc/<arch>/crc32.h`; arm64's uses the CRC32C instructions of its CPU), and `arch/wasm` now does too: `crc32c()`
of 16 bytes or more is `kw_crc32c(crc, p, len)`, which the CPU answers with the CRC32C instructions of the host's
processor. Shorter ones are the table's, where the way out of the kernel's code would cost more than the bytes.
`crc32_le()` stays upstream's, eight bytes at a time, and `crc32_be()` the generic one, since nothing that was
measured computes them much ([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md), The kernel's CRC-32C).

And `0012` gives the kernel its memory barriers again, by a patch added to unkernel's Linux series. They were
`__atomic_thread_fence()`, which is `atomic.fence` in Wasm, and upstream's build lowers the kernel to a 32-bit
memory with `wasm-opt -O2`, whose optimizer takes
every `atomic.fence` out: the kernel for several CPUs had 6,869
before the lowering and none after it. `smp_mb()` then did nothing on any host, and on a host that does not order
stores (arm64) `smp_wmb()` and `smp_rmb()` did nothing either, so a seqcount's reader could see new data under the
old count: on four CPUs of a Mac a clock that the guest reads from the vDSO went back by a tick's 10 ms now and
then. A barrier is now an atomic read-modify-write of a word of the stack, as x86's is a locked operation there:
an optimizer keeps it, and it is a full barrier on every host (`Interlocked.Or` in the kernel's CIL). The kernel
for one CPU is built without atomics and has nothing for it, as before. (Rilica, which builds the kernel now, takes
no barrier out.)

Rulidot's CPU answers version 9 of upstream's contract and version 3 of these additions
(`KernelCpu.AbiVersion`, `KernelCpu.RulidotAbiVersion`): the kernel passes both to `kw_cpu_init`, and a CPU of
another version of either refuses to start. Two parts of upstream's contract it does not do yet. It offers none
of the optional instruction sets that the contract names since its versions 5, 6 and 8 (JSCVT, DOTPROD, LRCPC,
FP16), so the kernel does not tell programs of them. And it does not read the top byte of a tagged `pc` as zero
(version 7, for a branch to an address with a tag).

`0013` adds a TCP relay to the Linux series (`net/vmw_vsock/kwrelay.c`, `CONFIG_KWRELAY=y`). When
rulidot-vsock has a host, the relay listens on vsock port 1017. Only the host (CID 2) may request a connection to
`127.0.0.1` in the guest's initial network namespace. Each vsock stream carries `RLT1` and a TCP port, then the
reply (zero or a positive Linux errno), then the TCP data in both directions. The port and reply are little-endian
32-bit words. A work item wakes on either socket and buffers up to 64 KiB per direction, as kwtty does: a page at a
time made every loopback segment and every vsock packet of a bulk transfer 4 KiB, and the relay slower than kwtty. A half-close leaves
the other direction open. Once the host closes both directions, the relay gives a stalled TCP receiver up to
eight seconds to drain the remaining data. The Wasm export `kw_tcp_relay_v1` identifies kernels that support this
protocol so the host can still use kwtty with older kernels.

`0014` replaces the upstream Linux patch for `kwinput.c` by Pooya Parsa.
It selects `CONFIG_INPUT_RULIDOT` in the Wasm defconfig and builds
`drivers/input/rulidot_input.c`. That file owns the Linux
objects and exposes typed operations to the C# input module. Device configuration,
registration, the open mask transitions and interrupt processing are in C#.
The host wire protocol and IRQ number stay unchanged. The standard driver uses
`Rulidot` device names and `rulidot-input/inputN` physical paths.

`0015` replaces the upstream Linux patch for `kwnet.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_RULIDOT_NET` and builds `drivers/net/rulidot_net.c`.
Linux keeps the netdev, NAPI and skb structures and supplies the scatter/gather
array address to the linked driver. The driver calls the host through typed
delegates for batch RX and scatter/gather TX. IRQ 2 is unchanged.

`0016` lets the kernel have more than 16 GiB. The kernel as upstream builds it is a wasm64 module, whose memory
is a memory64 (and whose table is a table64); upstream lowers it to a 32-bit memory and table for the engines
without memory64, and this repository runs it as it is built, since only a memory64 can be larger than 4 GiB.
Upstream's linker wrapper (`kernel/tools/fake-llvm`) gives a wasm64 module's memory a maximum of 16 GiB,
the usual limit of a JavaScript engine; the patch makes it 1 TiB. The maximum is all it changes: the kernel takes the
memory's size for its RAM, and Rulidot's host gives it the memory a machine is given. Rilica's tools take the place
of that wrapper in this repository's build (`0028`) and give the memory the same maximum; the patch is for a kernel
that is built with upstream's.

`0017` replaces the upstream Linux patch for `kwvsock.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_RULIDOT_VSOCK` and builds `net/vmw_vsock/rulidot_vsock.c`.
Linux owns the virtio-vsock transport table and socket state. The C# driver handles IRQ 6,
packet ordering, receive validation, retries and the host query for each established socket
on restore. The relay from `0013` starts after the transport registers.

`0018` replaces the upstream Linux patch for `kwvirtio.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_RULIDOT_VIRTIO` and builds `drivers/virtio/rulidot_virtio.c`.
Linux keeps the virtio devices, the vrings and the shared IRQ 10. The C# driver finds the host's devices,
negotiates features, gives the host the rings Linux made and answers the interrupt. A call from process
context runs on CPU 0, and another CPU's notification waits for CPU 0's interrupt handler, as upstream.
A device's parent is the platform device `rulidot-virtio.N` (upstream `kwvirtio.N`), and its DMA mask is
64 bits where upstream had 32: this kernel's memory can be larger than 4 GiB (`0016`). `0007` and `0008`
name the new transport (`depends on RULIDOT_VIRTIO`, and the defconfig line beside theirs).

`0019` replaces the upstream Linux patch for `kwsnd.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_SND_RULIDOT` and builds `sound/drivers/rulidot_snd.c`.
Linux owns the card, its PCM and each open stream with its timer, work item and state, and runs
open, prepare and close on CPU 0. The C# driver makes the card when the host has audio, paces the
streams, hands the frames to the host and tells it of every change in order. The card is `rulidot`
("Rulidot audio") where upstream's was `kwsnd` ("unkernel audio"). `hw:0,0` and `/dev/dsp` are unchanged.

`0020` replaces the upstream Linux patch for `kwshm.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_RULIDOT_SHM` and builds `drivers/misc/rulidot_shm.c`.
Linux owns the shmem files and their pinned folios, the id table, the lock, the work item and
the device node. The C# driver keeps the exports, handles IRQ 7 and the host's requests, answers
the ioctls and applies the limits. The device stays `/dev/kwshm` with upstream's
`include/uapi/linux/kwshm.h`, so the guest programs of the pinned release run unchanged, and
the host wire format of a request is upstream's. An export's pages reach the host as 64-bit
linear addresses where upstream's driver passed 32-bit ones, which named other memory for a
page past 4 GiB of a larger kernel.

`0021` replaces the upstream Linux patch for `kwblk.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_BLK_DEV_RULIDOT` and builds `drivers/block/rulidot_blk.c`.
Linux owns the tag sets, the disks, each request's record and the list of requests that wait for CPU 0.
The C# driver registers the disks the host lists, submits requests in order and ends them on IRQ 3.
The disks keep their names (`wda`, `wdb`, ...); the interrupt and the block major are named `rulidot-blk`.

`0022` replaces the upstream Linux patch for `kwfb.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_FB_RULIDOT` and builds `drivers/video/fbdev/rulidot_fb.c`.
Linux owns the `fb_info`, its platform device, the pages of the pixel buffer and the counts of what uses them:
mappings, and reads and writes under way, which fbdev runs under no lock (upstream's fix of 2026-12-23, `1cb7fb2`).
The C# driver decides whether the device exists, fits the mode, allocates the buffer at the first open and
frees it at the last close, keeps the display to one program and tells the host where the pixels are, again after
a restore. Open, release and mode changes run on CPU 0 in process context. The host services are typed delegates
of the `rulidot_fb` module in place of upstream's `wasm_driver_fb_*` imports, which Rulidot's host never served.

`0023` replaces the upstream Linux patch for `kwserial.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_SERIAL_RULIDOT` and builds `drivers/tty/serial/rulidot_serial.c`.
Linux keeps the `serial_core` ports, the ttys and each port's lock, and applies termios. The C# driver
handles IRQ 12, flow control toward the tty, modem signal edges, receive errors and hangup. Its
words for a port are in Linux memory. After a restore it hangs up the ports that were open.

`0024` replaces the upstream Linux patch for `kwusb.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_USB_RULIDOT_HCD` and builds `drivers/usb/host/rulidot_usb.c`.
Linux owns the two HCDs of the controller (`rulidot-usb`), a record per URB with its place in the pending, in-flight
and cancelling lists, the id table, the port table and the lock around them. The C# driver models the root hubs'
ports, answers the hub requests, orders the URBs of all CPUs for the host on CPU 0, reaps completions on IRQ 13 and
handles a restore. It tells Linux which root hubs to poll, and Linux gives finished URBs back after it has dropped
the lock. The bindings check at build time every Linux constant and layout the driver has as a number. The host's
wire records (a transfer with its segments, a completion, a port's status word) and the IRQ are upstream's. The
kernel no longer imports `wasm_driver_usb_*`, whose probe Rulidot's host answered with no device: the driver calls
seven typed services of the controller the host has now. One difference in behaviour: a disconnection keeps the
power bit of a port on the USB 3 root hub, which upstream's clears with the USB 2.0 speed bits.

`0025` replaces the upstream Linux patch for `kwbt.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_BT_RULIDOT` and builds `drivers/bluetooth/rulidot_bt.c`.
Linux owns the `hci_dev`, the send queue, the work items and the driver's state. The C# driver handles
IRQ 14, the attach and detach of the host's controller, packet ordering, receive validation and retries.
The host protocol is upstream's (a status word with the controller's id, H4 packets), through eight typed
services of `rulidot_bt` in place of the `wasm_driver_bt_*` imports. A kernel without a host for it logs
`rulidot-bt: no host Bluetooth`.
The patch also renames the driver in the defconfig's comment, and in the copy of that line that the relay's
Linux patch (`0013`) has as context.

`0026` replaces the upstream Linux patch for `kwcam.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_VIDEO_RULIDOT` and builds `drivers/media/platform/rulidot_cam.c`.
Linux owns the V4L2 device, the videobuf2 queue and its dma-contig buffers, the controls, the
stream's timer and the tracking of writable mappings. The C# driver names the device, negotiates
formats, frame rates and buffer counts, paces raw frames and H.264 chunks and answers `KWCAM_IOC_FRAME`.
`include/uapi/linux/kwcam.h` keeps upstream's ABI. The device is named `rulidot-cam`.

`0027` has a fork's child start on the idlest CPU again, by a patch at the end of the Linux series. unkernel's
series for Linux 7.4 has a parameter for it, `kw_fork_local`, whose default, 1, keeps a child process on its
parent's CPU while the parent is all that CPU runs: a wakeup across CPUs is dear where the CPUs are workers of a
JavaScript host. Rulidot's CPUs are threads of one process, and there the placement Linux makes, and this kernel
made before, is the faster one. On two CPUs a shell that starts 600 processes one after another took 260 ms with
0 and 350 ms with 1 (as a Native AOT executable 190 ms and 290 ms), 300 command substitutions 240 ms and 300 ms,
and pipelines of two or three programs the same to a tenth less. So 0 is the default here;
`kw_fork_local=1` or `2` on the kernel's command line, or written to
`/sys/module/kernel/parameters/kw_fork_local`, chooses unkernel's placements.

`0028` lets upstream's `kernel/build.sh` build with another toolchain than its own: `KW_TOOLCHAIN=DIR` names a
directory of tools that Kbuild runs as they are, in place of clang with the wrapper of upstream's patched `wasm-ld`.
What they link is the build's `vmlinux`, and the script neither builds `wasm-ld` nor lowers the kernel to a 32-bit
memory. `eng/build-kernel.sh` gives it the directory that Rilica's `eng/kbuild/setup-toolchain.sh` makes, so that
clang leaves LLVM bitcode and `rilica ld` links it.

`0029` adds the hooks of C# libraries to Linux, by a patch at the end of the Linux series
(`arch/wasm/kernel/rulidot_modules.c`). At boot, after the initcalls that make `/proc`, Linux asks the host's side
(`rulidot_modules`, [above](#hooks-of-c-libraries-modulesmoduleimportscs)) how many hooks there are and for the name
of each. It runs those without a name, prints what they leave in the buffer, and makes a file under `/proc` of each
of the others. Without a library there is one call, which answers 0.

Until the kernel was built without kwemu, `patches/` held six changes to kwemu itself (a larger nursery and block
table, a later compile threshold, the interpreter's loop apart from its cold paths, a larger exec TLB, the next
block read ahead, shared data-TLB lookups in compiled code). They went with kwemu; the repository's history has
them, and [../docs/dotnet-guest-performance.md](../docs/dotnet-guest-performance.md) what each was measured to
give. Upstream's own kernel, which has kwemu in it, does not run on Rulidot's host any more: the host serves no
JIT of kwemu's.

## Corresponding source

The complete corresponding source of `unkernel.link` is:

- **unkernel** at the commit `kernel.commit` of [../upstream/manifest.json](../upstream/manifest.json):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), the
  contract with the kernel's CPU (`include/kw_emu.h`) and the script that builds the kernel (`kernel/build.sh`).
  (kwemu, in its `src/`, and the patches to `wasm-ld` are no part of this kernel.)
- [Rulidot's patches](patches/), [the generator of the kernel's calls to its CPU and modules](../eng/kernel-modules/),
  [the CPU module](cpu/), [the input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial modules](modules/) and [the build script](../eng/build-kernel.sh).
- **Rilica** at the commit `rilica.commit` of the manifest: <https://github.com/mayuki/Rilica>, the tools that link
  the kernel. Nothing of them is in the links.
- **Linux** 7.4, the release from <https://www.kernel.org/>, to which unkernel's patches apply.
- For the base initramfs, command line and data disk template from `dist/unkernel.wasm`
  (upstream's own bundle) of the pinned npm package `unkernel`, see **unkernel** at
  that release's commit (`release.commit`; the guest tools and the base initramfs are in `guest/`), and **BusyBox**
  1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

Before it packs the file, `eng/build-kernel.sh` updates the three X.Org device identifiers
in `kw/layer/etc/X11/xorg.conf.d/20-kw-input.conf` and replaces `kw/layer/usr/bin/kwbox`.
[The guest build](../eng/build-kwbox.sh) uses the sources and build flags from `release.commit`
with [a patch to kwtty](guest/kwtty.patch). On a two-CPU machine with a 5 ms idle threshold
(`kw.smp=5000000`), `kwtty serve` checks CPU readiness every 15 ms. Other deferred starts retain
the 25 ms interval.

[The init applet](guest/init/kwinit.c) is linked into kwbox and registered by
[kwbox.patch](guest/init/kwbox.patch). [The script for the initramfs](../eng/guest-init/prepare.py)
applies [group.patch](guest/init/group.patch) and [fast.patch](guest/init/fast.patch)
to the scripts in the release archive. The early mounts and common device setup run once
per stage. One read per disk covers both ext4 and EROFS labels, in the original device order.
The evdev paths, command line and data disk template are unchanged.

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.link` above
together with this repository at the same commit and Rilica at `rilica.commit`: Rilica compiles the two links with
`src/Rulidot.Runtime`, and `eng/kernel-modules` puts the CPU and the modules into each assembly
(`eng/update-kernel.sh` or `eng/update-kernel.ps1`). Each assembly holds a part of Rilica's own runtime (what LLVM's
operations become that CIL has no instruction for), which is under the [MIT License](../THIRD-PARTY.md).

## Building

The kernel is built in two steps, by two scripts.

**`eng/build-kernel.sh`** makes `unkernel.link` of the sources of Linux. It checks out `kernel.commit`, applies
`patches/*.patch`, and builds [Rilica](https://github.com/mayuki/Rilica) at `rilica.commit` (in `artifacts/rilica`).
`eng/kernel-modules` writes the C by which the kernel calls its CPU, from `include/kw_emu.h`, and by which the host
speaks with each module; clang compiles it into an archive for UP and one for SMP, which upstream's `KWEMU` and
`KWEMU_SMP` variables select for `kernel/build.sh kernel` and `kernel/build.sh smp`. Clang leaves LLVM bitcode for
every file of Linux, and `rilica ld` takes the place of the linker: the `vmlinux` of each build is an archive of the
bitcode that the kernel has, with the linker script and the symbols. There is no WebAssembly of the kernel, and no
Binaryen or `wasm-ld`. The script packs both links with the base initramfs, the command line and the disk template
(a tar archive, compressed with Brotli) and records the file's hash and the Linux banner in the manifest.

**`eng/update-kernel.sh`** (or `eng/update-kernel.ps1`) makes the two assemblies of `unkernel.link`. Rilica optimizes
the bitcode as one module with LLVM and compiles it to CIL for this checkout's `src/Rulidot.Runtime`, bound to the
methods of the C# modules; the CPU and the modules are then put into the same assembly. It takes half a minute, and
a minute more for the profile of the Native AOT executables. It runs wherever Rilica does, which brings its own LLVM
library: it needs neither clang nor the sources of Linux.

Both need the .NET 10 SDK, git and the network at their first run, for Rilica (or `RILICA_DIR`, a checkout of it).
The build from source runs on Linux and also needs clang, `ld.lld` and the LLVM tools of version 21 or 22 (not
newer: Rilica reads their bitcode with LLVM 22), gcc, make, flex, bison, bc, perl, python3, curl and tar, and Zig 0.16.0
(`zig` on PATH or the path to the executable in `ZIG`) to cross-compile the guest's `kwbox` for AArch64 Linux with
musl. Clang must have the AArch64 target as well as the WebAssembly one, for the vDSO (LLVM's release binaries and the
distributions' packages do). The first run fetches Linux and compiles it twice, 14 minutes on 4 cores.

A different compiler version changes the Linux banner and the hash even when the kernel's sources are the same.

Fresh builds derive a common build number for UP and SMP from the upstream commit,
Rulidot patches, Linux patch series, compiler version, Rilica's commit and the generated C. Rilica gives the kernel's
data its addresses when it compiles the links, so the same banner can stand for two layouts: a snapshot is also
matched against the build of Rilica and the C# libraries of the kernel (the section `rulidot.link` of the
assembly's module).

The kernel's release (`uname -r`, and the banner's `Linux version ...`) names the commit of this repository the
kernel was built from, where upstream's has a `+`: `7.4.0-rulidot-g<12 hex digits of the commit>`, with `-dirty`
when `patches/`, `modules/`, `eng/kernel-modules` or `eng/build-kernel.sh` differ from that commit. It does not name Rulidot's
version, which is decided when a release is made, after the kernel was built, and which a kernel outlives. So a
build of the same sources at another commit of this repository differs from the committed file in that string. `LOCALVERSION` in the environment takes precedence (empty for `7.4.0` alone).

## Experimental Binder build

Rulidroid runs Android 17 and 14 directly with the pair in [android/](android/). Verify the files with
`(cd kernel/android && sha256sum -c SHA256SUMS)`. The stock kernel and NuGet package do not use them.
The Android bundle still uses Linux 7.3, the WebAssembly build and CPU ABI 7.
Its [manifest](https://github.com/mayuki/Rulidot/blob/a20dbdfe4b98aa1f74ab577644b6b9a9924a601f/upstream/manifest.json),
kernel patches, module sources and CPU come from commit `a20dbdfe4b98aa1f74ab577644b6b9a9924a601f`.
The build scripts extract those sources with `git archive` and require that commit in the local clone.
They compile the saved assembly with the current checkout's Wasm compiler.
The Android [configuration](android/linux.config) and Binder patch are independent of the stock Rilica build.
The single-CPU memory64 kernel uses the standard `rulidot_cpu`, `rulidot_input`
and `rulidot_net` modules. [kernel.sh](../src/Rulidroid/api34/kernel.sh) saves
their providers into the Android assembly. Only older local builds importing
`kw_emu` need the [CPU adapter](../src/Rulidroid/api34/KwEmu.cs.in) and the
host's single-frame network callbacks.

The saved assembly includes Android CPU patches for [tagged pointers](../src/Rulidroid/api34/tbi.patch),
[Hypervisor.framework shadow mappings](../src/Rulidroid/api34/shadow.patch),
[shared processor handovers](../src/Rulidroid/api34/efficiency.patch),
[guest clock reads at EL1](../src/Rulidroid/api34/counter.patch),
[CRC32 and CRC32C on x64](../src/Rulidroid/api34/crc32.patch) and
[page tables kept for each address space in an x64 virtual machine](../src/Rulidroid/api34/spaces.patch).
The bundled kernel is `7.3.8-rulidot-gfc0a9b33bf32-binder`, build `#47075204504382`.
It was built on Ubuntu 26.04 arm64 with Ubuntu Clang and LLVM 22.1.2, Binaryen 133
and the patched LLD sources at `llvmorg-22.1.8` built standalone against that LLVM.
The build used `LOCALVERSION=-rulidot-gfc0a9b33bf32` and
`KBUILD_BUILD_TIMESTAMP=@1797902485` (the source commit's timestamp).
The toolchain, timestamps and build paths affect the bytes.
See [COPYING](COPYING) and the source instructions above.

For a Linux rebuild, use the prerequisites in the pinned `eng/build-kernel.sh`, including
CMake, Ninja and Node.js with TypeScript support. Run `eng/build-kernel.sh --binder`
from this checkout. To update the saved assembly alone after a compiler change, run
`src/Rulidroid/api34/kernel.sh` with the bundled Wasm and update just
`kernel/android/unkernel.cil.dll` and its entry in `SHA256SUMS`.

For `--binder` builds, `eng/build-kernel.sh` writes the 48-bit build ID in decimal
and keeps upstream's reproducible English UTC timestamp. Settings looks for
both the numeric build number and the weekday in `uname -v` before displaying
the release from `uname -r`. Numeric `KBUILD_BUILD_VERSION` overrides are kept,
and other labels become deterministic numbers derived from their SHA-256.
An explicit `KBUILD_BUILD_TIMESTAMP` is parsed by GNU date and formatted in
UTC. The script checks the resulting Linux banner before bundling. Changing
the banner requires a cold boot because snapshots identify the kernel by it.

`eng/build-kernel.sh --binder` adds the patch under `patches/android/` for separate
`/dev/binder` and `/dev/hwbinder` contexts. The configuration includes Linux audit,
the security hooks and SELinux in permissive mode. The guest loads its SDK policy
for per-transaction Binder sender labels. No policy is embedded in the kernel.
See the [Rulidroid Binder test](../src/Rulidroid/README.md#run-the-binder-ipc-test).

The Linux build writes `unkernel.wasm` and the matching `linux.config` into
`artifacts/android/kernel/`. To update the checked-in Android build, run the
following from the repository root after the Linux build. The API 37 guest
serves a compressed copy of that exact configuration as `/proc/config.gz`.

```bash
src/Rulidroid/api34/kernel.sh
cp artifacts/android/kernel/{unkernel.wasm,unkernel.cil.dll,linux.config} kernel/android/
(cd kernel/android && sha256sum unkernel.wasm unkernel.cil.dll linux.config > SHA256SUMS)
gzip -n -c kernel/android/linux.config > src/Rulidroid/api37/prebuilt/config.gz
(cd src/Rulidroid/api37/prebuilt &&
    sed "s/^.*  config[.]gz$/$(sha256sum config.gz)/" SHA256SUMS > SHA256SUMS.new &&
    sha256sum -c SHA256SUMS.new && mv SHA256SUMS.new SHA256SUMS)
dotnet run -c Release --project src/Rulidroid -- --binder
```

## Updating

1. For a newer upstream (Linux, its patches, the contract): set `kernel.commit` in `upstream/manifest.json`. A
   contract of another version (`KW_ABI_VERSION`) is one that `cpu/` must answer first (`KernelCpu.AbiVersion`);
   Rulidot's own additions keep their version (`KW_RULIDOT_ABI_VERSION`, `KernelCpu.RulidotAbiVersion`).
   When a patch of `patches/` no longer applies, apply it by hand in a checkout of that commit and export it
   again (`git format-patch`). The patches of the drivers (`0014`, `0015`, `0017` to `0026`) are written by hand
   with one line of context: move their hunks on `series` and on `wasm-add-kw_defconfig.patch` to where those
   files have the lines, and the hunks of their Linux patches to where the new Linux has them. What upstream
   changed in a driver that a C# one replaced (`kw*.c`) is carried by hand into `modules/` and the driver's
   binding.
2. For a newer upstream release (the base initramfs and the distro images that go with it): set `release` in the
   manifest (npm version, commit, hashes) and `DistroImages.DefaultReleaseUrl`, and update the versions above and in
   [../THIRD-PARTY.md](../THIRD-PARTY.md). Check `guest/kwtty.patch`, `guest/init/` and the tool list and build
   flags in `eng/build-kwbox.sh` against the new release's `guest/base/build.sh`.
3. For a newer Rilica: set `rilica.commit`. A change to its compiler alone needs step 5 and not step 4.
4. Run `eng/build-kernel.sh`.
5. Run `eng/update-kernel.sh` (or `eng/update-kernel.ps1`), which saves
   `unkernel.cil.dll` and `unkernel.smp.cil.dll` again, and makes the profile of the Native AOT executables of
   them (`../eng/aot-pgo.mibc`) again.
6. Commit `kernel/`, `eng/aot-pgo.mibc` and `upstream/manifest.json`.

`unkernel.cil.dll` and `unkernel.smp.cil.dll` are tied to the source of `src/Rulidot.Runtime`: after any change to
it, or to `cpu/` or `modules/`, the files are stale, and a machine does not start until they are saved again: there is
no WebAssembly of the kernel to compile at start-up instead. `eng/update-kernel.sh --no-profile` does it in half a
minute, without the profile, while you work. The integration tests `TheRepositorysKernelAssemblyIsCurrent` and
`TheRepositorysSmpKernelAssemblyIsCurrent` report stale files as skipped. Commit the files with the change that made
them stale, and once for a branch rather than with every commit: each version stays in the history.
