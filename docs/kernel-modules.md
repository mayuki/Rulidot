# Built-in C# kernel modules

The standard Rulidot kernel includes the AArch64 CPU engine and Linux input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB,
Bluetooth, camera, block and serial drivers written in C#. The CPU keeps its dedicated call path. A library can use the public module API to
replace the input driver, run Linux initialization callbacks or register read-only procfs files.
Modules share per-CPU setup, memory attachment and shutdown. The guest needs no .NET installation.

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
host code. The shipped assemblies already contain all thirteen modules. A kernel given as WebAssembly
(`LinuxMachineOptions.KernelPath`) is compiled at startup and uses
`Rulidot.Kernel.Cpu.dll` and `Rulidot.Kernel.Modules.dll` beside the application.

`eng/update-kernel.sh` and `eng/update-kernel.ps1` refresh the checked-in assemblies and
Native AOT profile. To build a separate pair for local tests, run

```sh
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- --standard
dotnet run --project src/Rulidot.Cli -c Release -p:RulidotKernelModules=standard -- \
  --kernel artifacts/kernel-modules/standard/unkernel --cpus 2 --distro none --exec 'nproc; uname -m'
```

The old `--cpu-only` option and `RulidotKernelModules=cpu-only` still work with their original
output directory. They also include the standard input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial drivers.

## Use Ethernet

Set `LinuxMachineOptions.Network` to a `NetStack` or another `INetworkDevice` to
create `eth0`. Without a host device, the driver leaves the interface absent.
The guest IRQ is named `rulidot-net`. The initial MTU can be set with
`rulidot_net.mtu=` on the Linux command line.

The shared API, including `IInputDriver`, remains in `Rulidot.Kernel.Modules`.
The built-in drivers live in the `Input`, `Net`, `Vsock`, `Virtio`, `Sound`, `Shm`, `Fb`, `Usb`, `Bt`, `Cam`, `Blk` and `Serial` subnamespaces of
that assembly. [RulidotNetDriver](../kernel/modules/Net/RulidotNetDriver.cs) handles
registration, interface lifecycle, NAPI, packet ordering and delivery.
[Linux bindings](../kernel/patches/0015-kernel-managed-net.patch) provide
access to Linux structures, macros and callbacks. Driver state lives in
Linux memory and survives snapshot restore. The host reattaches the network
device, with fresh connections. See [the packet path](architecture.md#network-rulidot-net)
and [the loopback measurements](../eng/network/README.md).

## Use vsock

The default [RulidotVsockDriver](../kernel/modules/Vsock/RulidotVsockDriver.cs)
connects guest CID 3 to host CID 2. Guest programs, 9p mounts and the
[in-kernel TCP relay](architecture.md#in-kernel-tcp-relay) use this transport
even when there is no Ethernet interface. The relay still advertises
`kw_tcp_relay_v1` and listens on vsock port 1017. Set
`LinuxMachineOptions.EnableVsock = false` to boot without the transport.

[Linux bindings](../kernel/patches/0017-kernel-managed-vsock.patch) own the
virtio-vsock transport table, skbs, transmit queue and work items. The C#
driver handles IRQ 6, sends on CPU 0 and queues packets from other CPUs.
It retries a blocked send before later packets. Each receive worker invocation
checks up to 64 packets and retries after 10 ms if Linux cannot allocate an skb.

[VsockDevice](../src/Rulidot.Host/Devices/VsockDevice.cs) registers five
[typed services](../kernel/modules/Vsock/VsockHostServices.cs) for
`rulidot_vsock` on CPU 0. Send and receive borrow spans of kernel memory
only during the call. On restore, Linux resumes with its queues intact and
the driver asks the new host which established connections belong to
restored mounts. Linux resets the remaining connections.

## Use virtio

[RulidotVirtioDriver](../kernel/modules/Virtio/RulidotVirtioDriver.cs) is the
transport of the host's virtio devices: the graphics card, the balloon that
reports free pages and [managed devices](managed-devices.md). At boot it asks the
host for its devices in order and registers each under a platform device,
`rulidot-virtio.N`. A host without devices gets no Linux call and no kernel message.

[Linux bindings](../kernel/patches/0018-kernel-managed-virtio.patch) own the
virtio devices, the vrings and the shared IRQ 10. The C# driver negotiates
features (only `VIRTIO_F_VERSION_1` devices are accepted), copies the config
space, creates the queues Linux names and gives the host their rings. Linux
sends a call from process context to CPU 0. A notification on another CPU is
left as a bit for CPU 0's interrupt handler, which delivers it before it asks
the host for the interrupt status.

[VirtioHost](../src/Rulidot.Host/Devices/VirtioHost.cs) registers ten
[typed services](../kernel/modules/Virtio/VirtioHostServices.cs) for
`rulidot_virtio` on CPU 0. The config space is a span of kernel memory borrowed
for the call. The transport's state (devices, queues, pending notifications) is
in Linux memory, so a restored kernel resumes with a fresh driver and the
host's restored devices. See [the device side](architecture.md#virtio-devices-rulidot-virtio).

## Use sound

Set `LinuxMachineOptions.Sound` to give the guest a sound card: ALSA card 0 (`rulidot`, `hw:0,0`) and
OSS `/dev/dsp`. Without it the driver registers no card and logs `rulidot-snd: no host audio`.
[Sound](sound.md) describes the sinks and sources, the host's audio and the CLI options.

[RulidotSoundDriver](../kernel/modules/Sound/RulidotSoundDriver.cs) decides whether there is a card,
paces each stream by the kernel's monotonic clock and tells the host of every change in order.
[Linux bindings](../kernel/patches/0019-kernel-managed-snd.patch) own the card, the PCM and each open
stream with its timer, work item and state. The driver keeps a stream's state in 64 bytes at the start
of Linux's stream, so a snapshot holds it and the fresh driver of a restored machine goes on with a
stream that runs. Linux sets the ring's address, rate, sizes and direction there. The rest is the driver's.

A timer on CPU 0 ticks every 2 to 10 ms. Each tick hands the host the frames that the elapsed time is
worth as spans over the stream's ring, or asks it for them and fills what it lacks with silence. A late
tick hands over at most three ticks' worth, or 15 ms' worth with short ticks, and skips the rest.

[SoundDevice](../src/Rulidot.Host/Devices/Sound/SoundDevice.cs) registers four
[typed services](../kernel/modules/Sound/SoundHostServices.cs) for `rulidot_snd` on CPU 0. Linux runs
open, prepare and close there. A start or stop on another CPU leaves its event in the stream's state
and queues a work item on CPU 0, which tells the host before anything else is said of that stream.

## Use shared memory

Set `LinuxMachineOptions.EnableShm = true` to let the host read and write guest
shmem files (a memfd, a file in `/dev/shm`) in place. `LinuxMachine.Shm` opens or
creates a file of `/dev/shm` by name. A guest program exports a file it holds with
an ioctl on `/dev/kwshm` and sends the id, as the Wayland relay does for its apps'
buffers. Without the option the driver registers nothing. See
[the device](architecture.md#shared-memory-rulidot-shm).

[RulidotShmDriver](../kernel/modules/Shm/RulidotShmDriver.cs) keeps the exports,
answers the host's requests and the ioctls, applies the limits (4096 exports,
half of RAM pinned) and tells the host where an export's pages are.
[Linux bindings](../kernel/patches/0020-kernel-managed-shm.patch) own the files,
the pinned folios, the id table, the lock, IRQ 7 (`rulidot-shm`), the work item
and the device node. The node and its ioctls keep the names and numbers of
unkernel's `kwshm` (`include/uapi/linux/kwshm.h`), so the guest programs of the
upstream release work unchanged.

[ShmDevice](../src/Rulidot.Host/Devices/ShmDevice.cs) registers five
[typed services](../kernel/modules/Shm/ShmHostServices.cs) for `rulidot_shm` on
every CPU. The work item that takes the host's requests runs on CPU 0. A guest
program's export or release tells the host on the CPU the program runs on, under
the Linux lock, without a hop to CPU 0. A page list is a span of 64-bit linear
addresses borrowed for the call, so an export may lie past 4 GiB of a large
guest's memory. The driver's state and records live in Linux memory. A restored
kernel keeps its exports, and the host gets their page lists from the snapshot.

## Use serial ports

Set `LinuxMachineOptions.SerialPorts` to a number from 1 to 4 to create
`/dev/ttyACM0` to `/dev/ttyACM3`. `LinuxMachine.SerialPorts` then has the
host's end of each port as a [VirtualSerialPort](../src/Rulidot.Host/Devices/VirtualSerialPort.cs).
With the default of 0, Linux registers no tty and no interrupt.

```csharp
await using var machine = LinuxMachine.Create(new LinuxMachineOptions { SerialPorts = 1 });
await machine.StartAsync();
var port = machine.SerialPorts[0];
await machine.ExecuteAsync("sh", ["-c", "stty -F /dev/ttyACM0 raw -echo 115200; echo hello > /dev/ttyACM0"]);
byte[] line = new byte[6];
await port.Stream.ReadExactlyAsync(line); // "hello\n"
Console.WriteLine(port.Settings.BaudRate); // 115200
```

`Stream` carries the bytes in both directions. Each direction holds up to
64 KiB. The writer then waits for the reader. Bytes the host writes while no
guest program has the tty open are lost, as on a line with nobody listening.
`Settings` has the guest's termios rate, character size, parity, stop bits
and `CRTSCTS`. The port reports the guest's DTR, RTS and break state, and the
host sets CTS, DSR, DCD and RI. `SendBreak` and `ReportErrors` deliver break,
framing, parity and overrun conditions. The tty applies `IGNBRK`, `BRKINT`,
`INPCK`, `IGNPAR` and `PARMRK` to them and counts them in
`/proc/tty/driver/rulidot-serial`. `HangUp` and `IsAttached = false` act as an
unplugged device. Readers get the end of input, and opening a detached port
fails with `ENODEV`. To connect a port to a device of the host, copy between
`Stream` and the device's stream and apply `Settings` on `Changed`.

[RulidotSerialDriver](../kernel/modules/Serial/RulidotSerialDriver.cs) is a
`serial_core` driver on IRQ 12. [Linux bindings](../kernel/patches/0023-kernel-managed-serial.patch)
own the `uart_port` structures, the tty and its transmit FIFO. The C# driver
opens and closes the host's port, moves bytes between Linux memory and the
host, and turns the host's status word into tty events. Its state for each
port lives in Linux memory. A request from another CPU reaches the host
through CPU 0.

[SerialDevice](../src/Rulidot.Host/Devices/SerialDevice.cs) registers eight
[typed services](../kernel/modules/Serial/SerialHostServices.cs) for
`rulidot_serial` on CPU 0. A snapshot keeps nothing of the host's end. In a
restored machine the ports that were open hang up, and programs open them
again. A hangup is the tty's work, as on any Linux serial port: a program
that waits in `read` finds the end of the input, and a `read` that enters
the kernel while the hangup runs can fail with `EIO` instead. Programs
treat both as the hangup. A machine restored with fewer ports keeps the
snapshot's ttys. The missing ones fail to open with `ENODEV`.

## Use USB

Set `LinuxMachineOptions.UsbPorts` (1 to 8) to give the guest a USB host
controller, and plug devices into `LinuxMachine.Usb`. A device is a C# object
derived from [UsbDevice](../src/Rulidot.Host/Devices/Usb/UsbDevice.cs). It
answers the transfers of the guest's own drivers and of usbfs programs.
[StandardUsbDevice](../src/Rulidot.Host/Devices/Usb/StandardUsbDevice.cs)
answers the standard requests of enumeration from descriptors and leaves
class and vendor requests and the other endpoints to a subclass.

```csharp
sealed class Loopback(byte[] device, byte[] configuration)
    : StandardUsbDevice(UsbSpeed.Full, device, configuration, "Example", "Loopback")
{
    private byte[] _last = [];

    // The endpoints other than the default one. Standard requests are answered from the descriptors.
    protected override void Transfer(UsbTransfer transfer)
    {
        if (transfer.IsIn)
        {
            transfer.Complete(_last); // at most transfer.Length bytes reach the guest
            return;
        }
        _last = transfer.Data.ToArray();
        transfer.Complete();
    }
}

await using var machine = LinuxMachine.Create(new LinuxMachineOptions { UsbPorts = 2 });
int port = machine.Usb!.Attach(new Loopback(device, configuration)); // before the boot or while the machine runs
await machine.StartAsync();
machine.Usb.Detach(port); // the guest sees the cable pulled
```

The guest has two root hubs with the same ports: `usb1` (USB 2.0) for low,
full and high speed devices and `usb2` (USB 3) for SuperSpeed ones. A device
in port N is `1-N` or `2-N`. `Submit` runs on a kernel thread and must not
block. A device finishes a transfer there or later from any thread
(`Complete`, `Stall`, `Fail`), and `Cancel` tells it that the guest withdrew
one. Without ports the driver registers nothing and the guest has no USB bus.
No hub is passed through, and the host's own USB devices are not offered:
a device is what the application implements.

[RulidotUsbDriver](../kernel/modules/Usb/RulidotUsbDriver.cs) models both
root hubs (port status, resets, hub descriptors) and decides where a URB
goes. [Linux bindings](../kernel/patches/0024-kernel-managed-usb.patch) own
the two HCDs, a record per URB with its place in three lists, the port table
and one lock, all in Linux memory. The driver sends a URB to the host on
CPU 0. Another CPU queues it and raises IRQ 13 there, so an endpoint's URBs
keep their order. The interrupt handler reaps up to 64 completions per call
and Linux gives the URBs back after it drops the lock.

[UsbController](../src/Rulidot.Host/Devices/Usb/UsbController.cs) registers
seven [typed services](../kernel/modules/Usb/UsbHostServices.cs) for
`rulidot_usb` on CPU 0. It reads a transfer and its OUT data from kernel
memory during `Submit` and writes IN data into the URB's own buffers during
`Reap`. A snapshot keeps the port count and no device. On restore Linux gives
every URB back with `-ESHUTDOWN`, disconnects every port and reads the ports
of the new machine, which must have the same number of them.

## Use Bluetooth

Set `LinuxMachineOptions.EnableBluetooth` and attach an `IBluetoothController`
to `LinuxMachine.Bluetooth` to give the guest `hci0`. [Bluetooth](bluetooth.md)
describes the API. Without the option the driver logs
`rulidot-bt: no host Bluetooth` and registers nothing.

[RulidotBtDriver](../kernel/modules/Bt/RulidotBtDriver.cs) is an HCI transport.
It handles IRQ 14, which the host raises when a packet waits, the controller has
room again or a controller came or went. A work item on CPU 0 follows the
host's controller: it unregisters the `hci_dev` of a controller that left and
registers one for a new controller, which carries a new id. The driver sends
the kernel's packets in order and keeps a refused packet first until the host
reports room. Each receive pass takes up to 64 packets, checks their type and
length, and retries after 10 ms if Linux cannot allocate an skb.

[Linux bindings](../kernel/patches/0025-kernel-managed-bt.patch) own the
`hci_dev`, the send queue, the work items and the driver's 32 bytes of state.
On SMP a send from another CPU queues the skb and raises the interrupt on CPU 0,
and the kernel's open and close calls run there through `kw_host_call`.

[BluetoothHost](../src/Rulidot.Host/Devices/BluetoothHost.cs) registers eight
[typed services](../kernel/modules/Bt/BtHostServices.cs) for `rulidot_bt` on
CPU 0. Send and receive borrow spans of kernel memory only during the call.
On restore the driver forgets the adapter of the snapshot and attaches again to
what the new host has.

## Use the camera

Set `LinuxMachineOptions.Camera` to an `ICameraSource` to give the guest a V4L2 capture
device, `/dev/video0`. Without a source, Linux registers none. The CLI option `--camera`
offers `CameraSources.TestPattern()`, color bars with a moving marker.

| Format | Offered | Sizes | Frames a second |
|---|---|---|---|
| `YU12` (planar 4:2:0, the default), `NV12`, `YUYV` | Always | 320x240, 640x480 (default), 1280x720 | 30 (default), 25, 20, 15, 10, 5 |
| `H264` | When the source is an `ICameraEncoder` | Same | Same |

Raw frames are BT.601 limited range. The stream's timer asks the source for one frame per
interval on CPU 0's kernel thread and passes the guest's buffer as a span. `ReadFrame` must
not block. Capture on a thread of the source and hand over the latest frame. When the source
has none, the guest gets a black frame and never waits for the host. An `ICameraEncoder` hands
over H.264 access units, which the guest copies. The V4L2 bitrate, GOP size and key frame
controls reach it through `CameraFormat` and `ReadChunk`.

```csharp
using Rulidot;
using Rulidot.Devices;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions { Camera = CameraSources.TestPattern() });
await machine.StartAsync();
// One frame of the default format through read(): 640x480 YU12 is 460,800 bytes
var read = await machine.ExecuteAsync("dd", ["if=/dev/video0", "bs=460800", "count=1"]);
byte[] frame = read.StandardOutputBytes;
Console.WriteLine(machine.Camera!.Statistics);
```

[RulidotCamDriver](../kernel/modules/Cam/RulidotCamDriver.cs) names the device, negotiates
formats, frame rates and buffer counts, runs the stream and fills the frames.
[Linux bindings](../kernel/patches/0026-kernel-managed-cam.patch) own the V4L2 device, the
videobuf2 queue (MMAP, DMABUF and `read`), the controls and the stream's timer. The driver's
record lives in Linux memory, so a snapshot keeps a running stream. The driver tells the
restored host of the stream with the first frame it asks for. Offer a camera on both
machines. A kernel that was offered H.264 needs an `ICameraEncoder` again.
[CameraDevice](../src/Rulidot.Host/Devices/Camera/CameraDevice.cs) registers four
[typed services](../kernel/modules/Cam/CamHost.cs) for `rulidot_cam` on CPU 0.
`machine.Camera` gives the running stream's format and counters.

The V4L2 driver, its platform device and the video device are named `rulidot-cam`, and the
card `Rulidot host camera`. The initramfs writes the camera's udev entry under these names,
with the link `/dev/v4l/by-path/platform-rulidot-cam-video-index0`. Guest scripts matching
upstream `kwcam` names must use the new values. `KWCAM_IOC_FRAME` of `<linux/kwcam.h>` is
unchanged. The host keeps no frames, so the frame ids it returns are zero.

## Use block devices

Each `IBlockDevice` in `LinuxMachineOptions.Disks` becomes a disk, `/dev/wda`, `/dev/wdb` and so on
in that order, up to 16. [RulidotBlkDriver](../kernel/modules/Blk/RulidotBlkDriver.cs)
registers the disks that the host lists at boot. It submits each request to the host and ends it,
at once or on IRQ 3 when the device completes it later. The guest IRQ and the block major are
named `rulidot-blk`. Guest scripts matching upstream's `kwblk` in the kernel log, `/proc/interrupts`
or `/proc/devices` must use the new name. Disk names are unchanged.

[Linux bindings](../kernel/patches/0021-kernel-managed-blk.patch) own the tag sets, disks, request
records and the list of requests waiting for CPU 0. Linux fills in a request's record, with one
address and length per run of contiguous pages, before it calls the driver. On SMP another CPU
queues its request and raises the interrupt on CPU 0. CPU 0 submits the list in order with
interrupts off, then its own request.

[BlockHost](../src/Rulidot.Host/Devices/BlockHost.cs) registers three typed services for
`rulidot_blk` on CPU 0. `Info` fills a 16-byte span with a disk's size, flags and block size.
`Submit` takes a request's address and returns its status, or 1 when the device completes it later.
`Reap` returns the next completed request with its status. The host reads the record and transfers
data in guest memory until the request ends. A snapshot waits until no request is in flight. On
restore Linux resumes with its disks and the driver gets fresh bindings without running `Init`.

## Direct host services

Linux calls `rulidot_net.Poll`, `Transmit` and `Drain` as before. The driver has
two sets of delegates, each bound to one running instance.

| Binding | Target | Examples |
|---|---|---|
| `BindExports` | This CPU's Linux instance | Allocate an skb, submit it to GRO, map a fragment |
| `BindHostServices` | This machine's network device on CPU 0 | Read the MAC, detach an RX batch, send a frame |

Each machine has its own [KernelHostServices](../src/Rulidot.Host/KernelHostServices.cs).
During construction, [NetDevice](../src/Rulidot.Host/Networking/NetDevice.cs)
registers its resolver for `rulidot_net` on CPU 0. Other devices can register
their own module and CPU pairs. Duplicate registrations fail at construction.
[KernelHost.StartParts](../src/Rulidot.Host/KernelHost.cs) looks up the exact
pair for each part. For a match, [KernelPart.Start](../src/Rulidot.Host/KernelPart.cs)
invokes the optional `BindHostServices(Func<string, Delegate> resolve)` after
memory attachment. The network resolver exposes only six operations.
[NetHost](../kernel/modules/Net/NetHost.cs) checks
their delegate types at binding time and keeps the typed delegates. The
packet path does no reflection or name lookup. Standard `Func` types work
across the saved kernel's load context and the standalone provider without
adding a reference from either driver to the host assembly.

Each start and restore creates fresh bindings, including when the compiled
kernel is reused. `Close` releases them. Linux passes the vector address
along with each TX or drain callback, so C# needs no private Linux layout.
Secondary CPUs have Linux bindings and can enqueue skbs. Only CPU 0 can
consume batches or send packets through the host.

To try another device, have the device call
`services.Register(module, cpu, resolve)` for each CPU it serves and cache
matching delegates in its provider. A new host operation
requires no Linux change when the driver already has its arguments.
The names and types still form a contract between host and provider.
The drivers check it at startup. Registration is internal to the host.
The CPU engine keeps its dedicated path.

Use the host, driver and kernel from the same build. The host provides
Ethernet, vsock, virtio, sound, shared memory, USB, block and serial services through the per-machine registry.

See [the comparison with the Wasm relay](../eng/network/host-services.md).

## Use virtual input

Set `LinuxMachineOptions.EnableInput = true` to offer the virtual devices. By default
`LinuxMachine.Input` is null and Linux registers none. The host application supplies all events.
Console input continues to use the tty. No host keyboard or mouse is captured.

| Device | Open flag | Methods | Values |
|---|---|---|---|
| `Rulidot keyboard` | `KeyboardOpen` | `Key` | Linux key codes 1–255 |
| `Rulidot mouse` | `MouseOpen` | `Move`, `Button`, `Wheel` | Signed relative deltas |
| `Rulidot tablet` | `TabletOpen` | `MoveTo`, `TabletButton`, `TabletWheel` | Normalized coordinates from the top left, mapped to 0–32767 |

The standard driver registers the keyboard, mouse and tablet in that order. Their
physical paths are `rulidot-input/input0`, `rulidot-input/input1` and `rulidot-input/input2`.
The bundled X.Org configuration opens `/dev/input/event0` through `event2` in the same order.
Guest udev rules or scripts matching upstream `kwinput` names or physical paths must
use the new values.

A guest program must open the corresponding evdev device first. For example, on a standard
machine the first device is the keyboard. The following reads a press and release of `KEY_A`,
each followed by `SYN_REPORT`, as four 24-byte AArch64 `input_event` records.

```csharp
using Rulidot;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var token = timeout.Token;
await using var machine = LinuxMachine.Create(new LinuxMachineOptions { EnableInput = true });
await machine.StartAsync(token);
var input = machine.Input!;
var read = machine.ExecuteAsync("dd", ["if=/dev/input/event0", "bs=24", "count=4"],
    cancellationToken: token);
while (!input.KeyboardOpen && !read.IsCompleted) await Task.Delay(5, token);
if (!input.Key(30, true) || !input.Key(30, false)) throw new IOException("Keyboard unavailable");
byte[] records = (await read).StandardOutputBytes;
```

Button codes are `0x110` (left), `0x111` (right) and `0x112` (middle). Positive wheel steps
scroll up. Calls return false when the device is closed or a queue limit prevents delivery.
Use `ReleaseAll()` when a window loses focus. The queue reserves room for releases. Snapshots
preserve the open mask and queued reports, then release held keys and buttons on restore.
Set the same `EnableInput` value on both machines.

## Use the framebuffer

Set `LinuxMachineOptions.Framebuffer` to offer a display. Linux then registers `/dev/fb0`
(`rulidot-fb`, 32-bit XRGB8888) for programs that draw with fbdev through `write` or `mmap`.
By default `LinuxMachine.Framebuffer` is null, the driver logs `rulidot-fb: no host display`
and Linux registers no framebuffer. There is no framebuffer console.

The pixels exist only while a guest program has the device open. The first open asks the host for
the size wanted then, and the last close or unmap frees the buffer. One program has the display at
a time. A second open fails with `EBUSY`. The host reads the pixels in place in kernel memory.
The guest draws without a flush or a vertical sync, so poll at the rate you display.

```csharp
using Rulidot;
using Rulidot.Devices;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var token = timeout.Token;
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    Framebuffer = new FramebufferOptions { Width = 320, Height = 200, Dpi = 96 },
});
await machine.StartAsync(token);
var framebuffer = machine.Framebuffer!;
// One blue pixel, kept on the display for a second
var draw = machine.ExecuteAsync("sh", ["-c", @"exec 3<>/dev/fb0 && printf '\377\000\000\000' >&3 && sleep 1"],
    cancellationToken: token);
byte[] rgba = new byte[320 * 200 * 4];
FramebufferMode mode = default;
while (!draw.IsCompleted && !(framebuffer.TryCopyRgba(rgba, out mode) && rgba[2] == 255)) await Task.Delay(5, token);
Console.WriteLine($"{mode.Width}x{mode.Height}: {rgba[0]} {rgba[1]} {rgba[2]} {rgba[3]}"); // 320x200: 0 0 255 255
await draw;
```

`Mode` is null while the device is closed. `ModeChanged` reports each open, size change and last
close on a kernel thread. `TryCopyPixels` copies the rows as the guest has them (B, G, R, X) and
`TryCopyRgba` converts them. `SetSize` changes the size offered to the next first open. A program
that already has the device keeps its mode, so scale its picture.

The driver fits a size to 64–4096 pixels per side and one buffer of at most 4 MiB. It divides a
larger size by the smallest integer that fits and halves it again when Linux has no contiguous
memory. A program can set another size with `FBIOPUT_VSCREENINFO` (`fbset -g`) while it is the
only user, has no mapping and no `read` or `write` of the pixels is under way. The depth is always
32 bits. With `Dpi`, the guest learns the physical size of its picture in millimetres.

[RulidotFbDriver](../kernel/modules/Fb/RulidotFbDriver.cs) chooses and fits the mode, allocates and
frees the buffer, applies the one-program and mode change rules and checks `mmap` requests.
[Linux bindings](../kernel/patches/0022-kernel-managed-fb.patch) own the `fb_info`, the platform
device and the pages, and count the mappings, reads and writes that use them. Open, release and
mode changes run on CPU 0 in process context.
[VirtualFramebuffer](../src/Rulidot.Host/Devices/VirtualFramebuffer.cs) registers three
[typed services](../kernel/modules/Fb/FbHost.cs) for `rulidot_fb` on CPU 0: `Init`, `Mode` and `Attach`.
It checks every address the driver passes before it reads memory.

A snapshot keeps an open device and its pixels. The restored driver tells the new host where the
pixels are before guest programs resume, so set `Framebuffer` on both machines. The driver
replaces unkernel's `kwfb.c` by Pooya Parsa, whose host calls Rulidot never served.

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
default guarded memory. Rebuild after changes to the runtime,
kernel, CPU or modules. The files under `kernel/` stay unchanged.

The CLI build property `RulidotKernelModules` skips the stock kernel package and both standalone
providers. On CoreCLR the path selects the kernel, so an ordinary CLI build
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
  -p:RulidotKernelModules=standard -p:RulidotAotPgo=false -o artifacts/kernel-modules/standard/native
artifacts/kernel-modules/standard/native/Rulidot.Cli --kernel artifacts/kernel-modules/standard/unkernel \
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

1. [The Linux build](../eng/build-kernel.sh) runs `eng/kernel-modules` with `--emit-glue`.
   [CpuContract](../eng/kernel-modules/CpuContract.cs) reads the patched `include/kw_emu.h`
   and generates C for the twelve Linux CPU operations. Clang checks the
   declarations. For example, the kernel's `kw_run` calls `rulidot_cpu.Run`.
   The Linux layouts, the ABI version check, the profiler stub and a 4 KiB message page remain.
   The same file has three control functions per built-in module, which Linux exports to the host for options, reporting
   and shutdown. [KernelPart](../src/Rulidot.Host/KernelPart.cs) uses these and the
   page address exported by Linux. It serializes access to the page across CPUs and modules.
   The upstream build variables `KWEMU` and `KWEMU_SMP` select the archives of it.
2. Clang leaves LLVM bitcode for Linux and for this file, and [Rilica](https://github.com/mayuki/Rilica) links them:
   `rilica ld` for each kernel, UP and SMP. `kernel/unkernel.link` has the two links.
3. `eng/update-kernel` runs `rilica compile` on each link, with `Rulidot.Runtime.dll` and the assemblies of the CPU and the
   modules as import providers. An assembly names its providers by its metadata
   (`[assembly: AssemblyMetadata("Rulidot.ImportProvider", "rulidot_cpu=Rulidot.Kernel.Cpu.KernelCpu")]`).
   Rilica binds each import of the kernel to a public instance method of what the provider's `Open()` returns. UP keeps its
   state in static fields to avoid an extra argument on every kernel call. SMP passes one state object per CPU.
   Both open a fresh `KernelCpu.Seat` per CPU and attach its memory. The generated CIL calls
   methods such as `Seat.Run` directly. ILRepack combines the kernel and module implementations, and
   [KernelModule](../eng/kernel-modules/KernelModule.cs) checks the kernel's imports against the modules' signatures.
4. A kernel given as WebAssembly is compiled at startup and uses the same `KernelCpu.Open()` and `Seat.Imports`. This
   path needs both standalone assemblies.

The assemblies carry the source hashes of the CPU's and the modules' assembly, and the host compares them with the ones
beside the application. A module can be replaced when the kernel is compiled, without clang: of two providers of one import
module, Rilica takes the later. The kernel names what linked it (Rilica's commit, and a hash of the libraries it was given)
in the custom section `rulidot.link`, and a snapshot is refused by a kernel that says another.

## Link your own library

Create a .NET 10 class library. Reference
[`Rulidot.Kernel.Modules.csproj`](../kernel/modules/Rulidot.Kernel.Modules.csproj). The library
needs no reference to the tool, CPU, host or Linux headers. For example, from the repository root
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

Build the library and pass its DLL to `eng/kernel-modules`. With explicit `--module` arguments only the
listed libraries supply optional hooks. The standard input driver stays in use unless a library
declares a replacement. Repeat the argument to combine libraries.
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
example before running its integration tests. The tool merges the module libraries and the
shared API. Keep module dependencies to the API and .NET framework libraries. Rebuild the
kernels after changing a library.

### Callback contract

- Use one attribute per public static method on a public, non-generic type. The tool checks
  the signature shown above. The time is the guest kernel's `ktime_get()` in nanoseconds.
- Write UTF-8 into the supplied span and return the byte count or a negative Linux errno.
  The bridge clears the buffer before every call. Exceptions and invalid counts become `-EIO`.
- `[KernelInit]` runs during Linux boot after the initcalls of `/proc`, once per machine. It does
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
callbacks, which takes the place of the standard kernel's (`ModulesProvider`, without hooks). Linux's side is
`arch/wasm/kernel/rulidot_modules.c` (patch `0029`). At boot it asks how many hooks there are and for each one's name,
runs the init hooks and registers the files with `proc_create_single_data`. It prints an init hook's message with
`pr_notice` and gives what a file's callback returned to `seq_write`. Module code never needs
the layout of a Linux structure.

### Replace the input driver

Use the same library project and `--module` command as above. Mark one public class with
`[KernelInput]`. It must implement [IInputDriver](../kernel/modules/InputDriver.cs) and have
a public parameterless constructor. A library may contain just the driver. For example, this
keyboard registers a single key and maps host `KEY_A` to guest `KEY_B`.

```csharp
using Rulidot.Kernel.Modules;

[KernelInput]
public sealed class MyInput : IInputDriver
{
    public void Configure(InputSetup devices)
    {
        var keys = devices.Create(0, "Custom keyboard", "custom/input0", 123, 456);
        keys.Key(48);
    }

    public int Change(int mask, int slot, bool open) => open ? 1 : 0;

    public void Interrupt(InputEvents events)
    {
        while (true)
        {
            var batch = events.Read();
            foreach (var e in batch)
                events.Report(e.Type == 1 && e.Code == 30 ? new InputEvent(e.Slot, e.Type, 48, e.Value) : e);
            if (batch.Length < InputEvents.BatchSize) break;
        }
    }
}
```

The tool selects one driver for both UP and SMP. [RulidotInputDriver](../kernel/modules/Input/RulidotInputDriver.cs)
is the standard implementation. It keeps the device IDs, capabilities and event codes of
unkernel's `kwinput.c` by Pooya Parsa. Linux patch `0014` selects `CONFIG_INPUT_RULIDOT`
and builds `rulidot_input.c`, which owns Linux objects, routes calls to CPU 0 and exports typed operations.
The C# module handles registration, cleanup on failure, the open mask and IRQ 5 processing.
It calls Linux through delegates bound to the current kernel instance.

- `Configure` declares slots 0 (keyboard), 1 (mouse) and 2 (tablet) or a subset. Each name
  and physical path must fit in 63 UTF-8 bytes. Linux registers the devices after setup.
- `Change` receives the current mask, slot and first open or last close. Return the next
  mask with one bit per device the host should accept input for.
- `Interrupt` runs synchronously in interrupt context. Avoid blocking. Read up to 64 host
  records per call, forward synchronization events, and drain until a short batch. The
  span is valid until the next read or the callback returns.
- Keep callbacks stateless. Restore creates a fresh driver and binds it to the restored
  Linux memory. The kernel resumes with the existing devices without calling `Configure`.

## Tests

Run `dotnet test --project tests/Rulidot.Kernel.Modules.Test -c Release` for registration
and buffer checks. The [integration tests](../tests/Rulidot.Test/KernelModuleTests.cs) run the
built-in modules from the saved assemblies, and from a WebAssembly kernel where `RULIDOT_KERNEL` names one. [Input tests](../tests/Rulidot.Test/InputTests.cs)
read real evdev records and exercise snapshot restore. Build the example above to enable the
optional procfs tests. [Ethernet tests](../tests/Rulidot.Test/ManagedNetTests.cs)
exercise interface restart and snapshot restore. [Vsock tests](../tests/Rulidot.Kernel.Modules.Test/RulidotVsockDriverTests.cs)
cover packet ordering, retries and malformed input. [Virtio tests](../tests/Rulidot.Kernel.Modules.Test/RulidotVirtioDriverTests.cs)
cover device discovery, queue setup and teardown, and notifications from other CPUs. [Sound driver tests](../tests/Rulidot.Kernel.Modules.Test/RulidotSoundDriverTests.cs)
cover pacing, late ticks, capture and the order of events from two CPUs. [Sound tests](../tests/Rulidot.Test/SoundTests.cs)
play and record through `/dev/dsp` on one and two CPUs and across a snapshot.
[Framebuffer tests](../tests/Rulidot.Test/FramebufferTests.cs)
draw through `write` and `mmap`, change the mode and restore a snapshot with the device open. The mapping test
runs a small guest program. Build it with `eng/build-guest-fbmap.sh`, or the test is skipped. [Relay tests](../tests/Rulidot.Test/KernelTcpRelayTests.cs)
exercise TCP half-close under backpressure on one and two CPUs.
[Shared memory tests](../tests/Rulidot.Kernel.Modules.Test/RulidotShmDriverTests.cs) cover the
requests, the ioctls, the limits and what a failure leaves held, and the
[integration tests](../tests/Rulidot.Test/ShmTests.cs) read and write real files from both
sides, across a snapshot and past 4 GiB. [Serial tests](../tests/Rulidot.Test/SerialTests.cs)
exchange bytes, modem signals and receive errors on one and two CPUs and restore a machine with an open port.
[USB driver tests](../tests/Rulidot.Kernel.Modules.Test/RulidotUsbDriverTests.cs)
cover the root hubs, URB ordering across CPUs and restore, [controller tests](../tests/Rulidot.Host.Test/UsbControllerTests.cs)
the host's end, and [USB tests](../tests/Rulidot.Test/UsbTests.cs) let the kernel's `ftdi_sio` driver bind a serial
adapter written in C# and carry bytes both ways. [Camera driver tests](../tests/Rulidot.Kernel.Modules.Test/RulidotCamDriverTests.cs)
cover format negotiation, the stream's timing and the controls, and [camera tests](../tests/Rulidot.Test/CameraTests.cs)
read frames in a guest on one and two CPUs and across a snapshot.
[Block driver tests](../tests/Rulidot.Kernel.Modules.Test/RulidotBlkDriverTests.cs)
cover cleanup on failed registration and request order across CPUs. [Disk tests](../tests/Rulidot.Test/ManagedBlkTests.cs)
exercise deferred completions on one and two CPUs and snapshot restore. To compare startup
and relay throughput with the current commit, run the benchmark once per CPU count.

```sh
dotnet test --project tests/Rulidot.Test -c Release -- --filter-class Rulidot.Test.KernelModuleTests --filter-class Rulidot.Test.InputTests --filter-class Rulidot.Test.FramebufferTests --filter-class Rulidot.Test.ManagedNetTests --filter-class Rulidot.Test.SerialTests --filter-class Rulidot.Test.KernelTcpRelayTests
dotnet run --project eng/bench -c Release -- check --base HEAD --workloads net.boot,net.relay --cpus 1
dotnet run --project eng/bench -c Release -- check --base HEAD --workloads net.boot,net.relay --cpus 2
```

## Startup with the built-in input driver

These runs compare the standard saved kernels before the change (`4982074`) and with the
driver linked (sources at `3d21e62`, build `098b60fe0b43`). Input was disabled, the default.
Each sample ran in a fresh CoreCLR process on Linux x64 with .NET 10.0.16, workstation GC,
tiered PGO disabled, a two-CPU quota, a 256 MiB guest and the base initramfs. The order of
the two builds alternated between pairs. The host file cache was warm. Each series discarded
one warm-up pair. Both times start just before `LinuxMachine.Create`. The first ends when
`StartAsync` returns, the second when the guest finishes `/bin/true`.

| Measurement | Guest CPUs | Pairs | Median ms, before → after | p90 ms, before → after |
|---|---:|---:|---:|---:|
| StartAsync | 1 | 80 | 262 → 260 | 326 → 328 |
| First command | 1 | 80 | 1546 → 1549 | 1692 → 1764 |
| StartAsync | 2 | 15 | 413 → 417 | 483 → 474 |
| First command | 2 | 15 | 2225 → 2267 | 2519 → 2468 |

The median changes were within 2%. The one-CPU first-command p90 rose by 4.3%.
A paired bootstrap over the 80 pairs put the 95% interval for that change at
−2.4% to +12.1%. The timings leave uncertainty about slower starts, especially
with only 15 pairs on SMP. This comparison measures the default startup path.
It does not measure input latency or throughput.

## Startup measurements before the input module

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
