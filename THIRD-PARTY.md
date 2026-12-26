# Licenses and third-party software

Rulidot's own code is under the MIT license ([LICENSE](LICENSE)). Everything that comes from elsewhere keeps the
license of where it comes from. This file lists what the repository holds that is not only Rulidot's own, what it
downloads, and under which license each is.

| Where | What | License |
|---|---|---|
| `src/`, `tests/`, `eng/`, `docs/`, the build files | Rulidot's own code, except as below: the host, the runtime the kernel's CIL runs on, the tools | MIT ([LICENSE](LICENSE)) |
| `src/Rulidot.Host`, `src/Rulidot` (the parts listed [below](#ports-of-unkernels-javascript-sdk)) | Ports of upstream unkernel's JavaScript SDK to C# | MIT: Rulidot's and unkernel's notices ([below](#ports-of-unkernels-javascript-sdk)) |
| `kernel/unkernel.link` | The upstream unkernel kernel for one CPU and for several, built from source as LLVM bitcode without its emulator of the guest's CPU (kwemu), with imports of the `rulidot_cpu`, `rulidot_input`, `rulidot_net`, `rulidot_vsock`, `rulidot_virtio`, `rulidot_snd`, `rulidot_shm`, `rulidot_fb`, `rulidot_usb`, `rulidot_bt`, `rulidot_cam`, `rulidot_blk`, `rulidot_serial` and `rulidot_modules` modules | GPL-2.0-only as a whole ([kernel/COPYING](kernel/COPYING)) |
| `kernel/unkernel.cil.dll`, `kernel/unkernel.smp.cil.dll` | The two kernels of `kernel/unkernel.link`, compiled to CIL by [Rilica](https://github.com/mayuki/Rilica), each with the CPU, input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial modules and the helpers of Rilica's runtime in the same assembly | GPL-2.0-only, as the kernels they are translated from (the CPU's part GPL-2.0-or-later, Rilica's runtime MIT, © Mayuki Sawatari) |
| `eng/kernel-modules/`, `kernel/modules/`, `kernel/samples/` | The tool that compiles the kernel with its modules, C# callback API, built-in drivers and example module | GPL-2.0-only |
| `kernel/patches/` | Rulidot's changes to unkernel's sources, as patches: the contract's header (`include/kw_emu.h`), and patches added to unkernel's Linux series ([kernel/SOURCE.md](kernel/SOURCE.md)) | GPL-2.0-or-later, as the file of unkernel it changes; the patches for Linux GPL-2.0-only, as Linux |
| `kernel/cpu/` | The kernel's CPU for guest code: Rulidot's engine in kwemu's place (docs/guest-cpu-engine.md), built as `Rulidot.Kernel.Cpu.dll` and linked into the saved kernels | GPL-2.0-or-later ([kernel/COPYING](kernel/COPYING)): a part of the kernel, © Mayuki Sawatari |
| `upstream/manifest.json` | The upstream commit and release the kernel is built from, and hashes | Facts about upstream; MIT as the rest |
| `eng/a64x/bench/kb.c` | Micro-benchmarks for the translator prototype; four of its kernels are from upstream unkernel's `test/guest/kbench.c` and one from `test/guest/a64/bench.c` | GPL-2.0-or-later, as the files they come from |

## Ports of unkernel's JavaScript SDK

The host of the kernel is a C# rewrite of the host in upstream unkernel's JavaScript SDK
(<https://github.com/pithings/unkernel>, `js/`), which is MIT-licensed. The ports follow the upstream files named in
their documentation comments:

- `src/Rulidot.Host/WasiHost.cs` (`js/core/wasi.ts`), `KernelHost.cs` and `KernelTypes.cs` (`js/core/kernel.ts`),
  `SecondaryCpu.cs` (`js/core/cpu.ts`), `KernelPatch.cs` (`js/core/kpatch.ts`,
  `js/core/kremap.ts`)
- `src/Rulidot.Host/Devices/`: `BlockHost.cs` (`js/core/block.ts`), `VsockHost.cs`, `VsockDevice.cs`
  (`js/core/vsock.ts`), `P9Server.cs` (`js/core/9p.ts`), `P9FileSystem.cs` (the SDK's `node/nodefs.ts`),
  `VirtualInput.cs` (`js/core/input.ts`), `VirtualFramebuffer.cs` (`js/core/display.ts`), `VirtualSerialPort.cs` (`js/core/serial.ts`), `BluetoothHost.cs` (the transport of `js/core/bluetooth.ts`), `KwsparseImage.cs` (upstream's kwsparse format), `ShmDevice.cs` (`js/core/shm.ts`), `VirtioHost.cs`
  (`js/core/virtio.ts`), `VirtioGpu.cs` (`js/core/virtio-gpu.ts`; its 3D commands map to virglrenderer's calls as
  QEMU's `hw/display/virtio-gpu-virgl.c` maps them, with none of QEMU's code)
- `src/Rulidot.Host/Networking/`: `NetStack.cs`, `INetworkBackend.cs`, `TcpConnection.cs`, `NetDevice.cs`
  (`js/core/net.ts`, `js/core/kernel.ts`), `SocketNetworkBackend.cs` (the SDK's `node/net.ts`)
- `src/Rulidot.Host/Devices/Usb/UsbController.cs` (`js/core/usb.ts`: the driver's end of the controller; the devices are C# objects in place of upstream's WebUSB backends)
- `src/Rulidot/GuestProcess.cs` (`js/core/tty.ts`), `DistroImages.cs` (upstream's distro release layout)
- The CLI's options and exit codes follow upstream's CLI.

These files are under Rulidot's MIT license and, for what they take from upstream, under unkernel's:

```
MIT License

Copyright (c) 2026 Pooya Parsa <pooya@pi0.io>

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

The host communicates with the kernel's drivers (`arch/wasm`, `drivers/block/rulidot_blk.c`, `drivers/net/rulidot_net.c`, ...)
and the guest's tools (`guest/src/kwtty.c`) through the interfaces they define. Those components are GPL upstream.
Rulidot implements the interfaces and copies none of their code.

`kernel/cpu`, the engine that runs the guest's code (docs/guest-cpu-engine.md), is a part of the kernel and not of
its host: it stands where kwemu stands in the kernel, answers kwemu's contract with the kernel (upstream's
`include/kw_emu.h`) and reads the kernel's structures, and it is under the kernel's license, GPL-2.0-or-later
(each of its files says so). The host (MIT) has no reference to its assembly. The saved kernel contains the module. The host also
finds it beside the application when compiling the Wasm at startup. The engine's unit tests
(`tests/Rulidot.GuestCpu.Test`) and its harness (`eng/a64x`) are Rulidot's own code under MIT, and programs
that are linked with the engine.

The engine's translators, its interpreter of the whole instruction set and its floating-point arithmetic are
written from the architecture's description (the Arm ARM); none of kwemu's code was read for them or copied. What
the guest's CPU says of itself (the values of the ID registers, the counter) is what kwemu's says, found by
running a program in a guest that reads them.

`src/Rulidot.Wayland` is the other end of the guest's Wayland relay, wlandr from wland
(<https://github.com/pithings/wland>): it implements the link protocol wland documents (`protocol/STREAM.md`, MIT, ©
Pooya Parsa) and the Wayland protocols, and copies no code of wland's compositor or relay (MPL-2.0).

## The kernel (`kernel/`)

`kernel/unkernel.link` is upstream unkernel's kernel, built by `eng/build-kernel.sh` from unkernel's source at the
commit pinned in [upstream/manifest.json](upstream/manifest.json) with the patches in `kernel/patches/` applied, without kwemu (unkernel's emulator of the
guest's CPU). The kernel imports the CPU through `rulidot_cpu`, input through `rulidot_input`,
Ethernet through `rulidot_net`, vsock through `rulidot_vsock`, virtio devices through `rulidot_virtio`, sound through `rulidot_snd`, shared memory through `rulidot_shm`, the framebuffer through `rulidot_fb`, USB through `rulidot_usb`, Bluetooth through `rulidot_bt`, the camera through `rulidot_cam`, block devices through `rulidot_blk`, serial ports through `rulidot_serial` and the hooks of C# libraries through `rulidot_modules` ([kernel/SOURCE.md](kernel/SOURCE.md)). The file has
the UP and the SMP kernel of that source, and the base initramfs, command line and data disk template from `dist/unkernel.wasm` of the pinned
npm package [`unkernel`](https://www.npmjs.com/package/unkernel). Rulidot updates the three input identifiers in the initramfs X.Org configuration
(`20-kw-input.conf`, © 2026 Pooya Parsa, GPL-2.0-or-later) and the camera's names in its `rc` script. It holds, of what upstream's own THIRD-PARTY.md lists for
its kernel:

- **Linux** 7.4, GPL-2.0-only, with unkernel's patches (`kernel/patches/linux`, GPL-2.0-only; `arch/wasm` grew
  from [linux-wasm](https://github.com/joelseverin/linux-wasm) by Joel Severin) and Rulidot's (`kernel/patches/`):
  among them the guest's vDSO, AArch64 code built from Linux's own `lib/vdso` and from files after `arch/arm64`'s
  vDSO (© ARM Limited), which the kernel holds as data and maps into the guest's processes
- **Linux input bindings and driver** in `kernel/patches/0014-kernel-managed-input.patch` and `kernel/modules/Input/`,
  GPL-2.0-only, based on unkernel's `drivers/input/kwinput.c` (© 2026 Pooya Parsa)
- **Linux Ethernet bindings and driver** in `kernel/patches/0015-kernel-managed-net.patch` and `kernel/modules/Net/`,
  GPL-2.0-only, based on unkernel's `drivers/net/kwnet.c` (© 2026 Pooya Parsa)
- **Linux vsock bindings and driver** in `kernel/patches/0017-kernel-managed-vsock.patch` and `kernel/modules/Vsock/`,
  GPL-2.0-only, based on unkernel's `net/vmw_vsock/kwvsock.c` (© 2026 Pooya Parsa)
- **Linux virtio bindings and driver** in `kernel/patches/0018-kernel-managed-virtio.patch` and `kernel/modules/Virtio/`,
  GPL-2.0-only, based on unkernel's `drivers/virtio/kwvirtio.c` (© 2026 Pooya Parsa)
- **Linux sound bindings and driver** in `kernel/patches/0019-kernel-managed-snd.patch` and `kernel/modules/Sound/`,
  GPL-2.0-only, based on unkernel's `sound/drivers/kwsnd.c` (© 2026 Pooya Parsa)
- **Linux shared memory bindings and driver** in `kernel/patches/0020-kernel-managed-shm.patch` and `kernel/modules/Shm/`,
  GPL-2.0-only, based on unkernel's `drivers/misc/kwshm.c` and `include/uapi/linux/kwshm.h` (© 2026 Pooya Parsa)
- **Linux framebuffer bindings and driver** in `kernel/patches/0022-kernel-managed-fb.patch` and `kernel/modules/Fb/`,
  GPL-2.0-only, based on unkernel's `drivers/video/fbdev/kwfb.c` (© 2026 Pooya Parsa)
- **Linux serial bindings and driver** in `kernel/patches/0023-kernel-managed-serial.patch` and `kernel/modules/Serial/`,
  GPL-2.0-only, based on unkernel's `drivers/tty/serial/kwserial.c` (© 2026 Pooya Parsa)
- **Linux USB host controller bindings and driver** in `kernel/patches/0024-kernel-managed-usb.patch` and `kernel/modules/Usb/`,
  GPL-2.0-only, based on unkernel's `drivers/usb/host/kwusb.c` (© 2026 Pooya Parsa)
- **Linux Bluetooth bindings and driver** in `kernel/patches/0025-kernel-managed-bt.patch` and `kernel/modules/Bt/`,
  GPL-2.0-only, based on unkernel's `drivers/bluetooth/kwbt.c` (© 2026 Pooya Parsa)
- **Linux camera bindings and driver** in `kernel/patches/0026-kernel-managed-cam.patch` and `kernel/modules/Cam/`,
  GPL-2.0-only, based on unkernel's `drivers/media/platform/kwcam.c` and `include/uapi/linux/kwcam.h`
  (© 2026 Pooya Parsa)
- **Linux block bindings and driver** in `kernel/patches/0021-kernel-managed-blk.patch` and `kernel/modules/Blk/`,
  GPL-2.0-only, based on unkernel's `drivers/block/kwblk.c` (© 2026 Pooya Parsa)
- **Linux bindings for the hooks of C# libraries** in `kernel/patches/0029-kernel-managed-modules.patch`, GPL-2.0-only
- **Linux CPU bindings** generated by `eng/kernel-modules/CpuContract.cs`, GPL-2.0-or-later: the functions of unkernel's contract between the
  kernel and its CPU (`include/kw_emu.h`, GPL-2.0-or-later, whose declarations and constants it is compiled with)
  as calls of imports. (kwemu, unkernel's aarch64 user-mode emulator and its JIT, GPL-2.0-or-later, is in
  upstream's kernel; it is not in this file.)
- the base initramfs: **BusyBox** 1.37.0 (Alpine Linux's `busybox-static`), GPL-2.0, and unkernel's own guest tools,
  GPL-2.0-or-later. Rulidot rebuilds `kwbox` with [a patch](kernel/guest/kwtty.patch) to the CPU wait in
  `guest/src/kwtty.c`. The [init helpers and patches](kernel/guest/init/) adapt unkernel's `guest/src/kwbox.c`,
  `guest/base/initramfs/init` and `guest/base/rootfs/usr/lib/kw/rc` (© 2026 Pooya Parsa, GPL-2.0-or-later).
- the kernel command line and the data disk template

`kernel/unkernel.cil.dll` is that kernel for one CPU compiled to CIL (a .NET assembly) by
[Rilica](https://github.com/mayuki/Rilica), and `kernel/unkernel.smp.cil.dll` the one for several CPUs. They are what a
machine runs. A mechanical translation is still the same work: they are under the kernel's license, GPL-2.0-only, like
`unkernel.link`. Each also holds Rilica's runtime (`Rilica.Runtime`), the helpers that the generated code calls: MIT,
Copyright (c) 2026 Mayuki Sawatari, the same terms as [LICENSE](LICENSE).

Where the corresponding source of all three is, and how to get it, is in [kernel/SOURCE.md](kernel/SOURCE.md).
The GPL-2.0 text is [kernel/COPYING](kernel/COPYING).

Rulidot's position is that it runs the kernel as a separate program, as an emulator runs a guest: the host talks to
it only through the kernel's import and export interface and contains none of its code, so the host's code stays
under the MIT license.

## Rulidroid guest binaries

The [Android 17 guest bundle](src/Rulidroid/api37/prebuilt/) is built from the
Rulidroid sources and [Android kernel configuration](kernel/android/linux.config).
The native helpers include code from [musl](src/Rulidroid/api37/licenses/musl.txt)
and [Zig](src/Rulidroid/api37/licenses/zig.txt). The linked files contain their
copyright and license notices. See [the rebuild instructions](src/Rulidroid/api37/README.md#rebuilding-the-guest).
The [image setup](src/Rulidroid/README.md#start-from-a-checkout) can download
the [Android SDK system image](https://developer.android.com/studio/terms) and
[Waydroid vendor image](https://ota.waydro.id/vendor/waydroid_arm64/MAINLINE.json)
from their distribution sites. These images and the optional upstream Chromium
and WebView APKs are obtained separately under their respective terms.

## Downloaded, not in the repository

These are downloaded by Rulidot or its scripts and are not distributed by this repository:

- **Distro images** (`DistroImages`, `--distro`): upstream unkernel's Alpine Linux and Debian images, from the upstream
  release. They hold those distributions' packages under their own licenses (Debian's in
  `/usr/share/doc/*/copyright` in the guest), and the files unkernel adds, listed in `/usr/share/licenses/unkernel`
  in the guest.
- **crossgen2** (`--precompile`): the `Microsoft.NETCore.App.Crossgen2` package of .NET, MIT. The precompiled
  kernel images it builds are kept in the local cache; they are translations of the kernel, GPL-2.0-only, as above.
- **The .NET SDK for linux-arm64** (`eng/fetch-guest-sdk.sh`), MIT, and **Debian's arm64 packages** for the Native AOT
  sysroot (`eng/build-guest-aot.sh`), under their own licenses.
- **NuGet packages** of the build and tests (xunit.v3, Apache-2.0, and its dependencies).
- **virglrenderer and what it loads** (`eng/fetch-virglrenderer.ps1`, `.sh`; OpenGL for the guest on Windows):
  [MSYS2](https://www.msys2.org)'s builds, for win-x64 and win-arm64, of
  [virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer) (MIT),
  [libepoxy](https://github.com/anholt/libepoxy) (MIT) and mingw-w64's winpthreads (MIT, with parts under a 3-clause
  BSD license), at the versions and SHA-256 pinned in `eng/virglrenderer.txt`. The script keeps each package's license
  text beside its DLL (`artifacts/virglrenderer/<rid>/licenses`). A build copies the DLLs that were fetched into its
  output: whoever passes such an output on passes these libraries on, under their licenses. Rulidot calls
  virglrenderer through its public C API (`virglrenderer.h`).
  On Apple silicon, `eng/build-virglrenderer-macos.sh` verifies source archives for the same virglrenderer and
  libepoxy projects, applies [a GLSL compatibility patch](eng/virglrenderer-cgl.patch), and links libepoxy
  statically into the renderer. Both projects' COPYING files accompany the dylib in the build output.
