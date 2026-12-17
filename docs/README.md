# Rulidot Documentation

## User Guides

Start here if you want to install, run, or embed Rulidot:

| Guide | Topics |
|---|---|
| [CLI Reference (`rulidot`)](cli.md) | Booting Linux from the terminal, full option reference, snapshots, exit codes, and running .NET apps inside the guest |
| [Containers, Aspire & Testcontainers](containers-guide.md) | `rulic` CLI, Docker Engine API daemon, Dockerless Aspire (`Rulidot.Aspire.Hosting`), Dockerless Testcontainers (`Rulidot.Testcontainers`), and the `ContainerEngine` .NET API |
| [Using Rulidot as a .NET Library](library.md) | `LinuxMachine`, guest processes, port forwarding, host mounts, managed file systems, host commands, managed devices, snapshots, GPU, and runtime tuning |
| [Linux GUI Apps](desktop.md) | `Rulidot.Desktop.Avalonia` (Windows, Linux, macOS), `Rulidot.Desktop.Windows` (WPF), Wayland compositor, and 3D OpenGL setup via `virglrenderer` |
| [Building, Testing & Packaging](development.md) | Prerequisites, repository layout, running tests, building/updating the kernel, NuGet packages, and single-file binary releases |

## Architecture & Design Documents

Deep-dive technical notes, design rationale, and performance studies:

| Document | Topics |
|---|---|
| [Architecture & Design Decisions](architecture.md) | Wasm-to-CIL compiler, task switching, host devices, SMP, snapshots, Wayland desktop, and overall runtime design |
| [Guest CPU Engine](guest-cpu-engine.md) | The AArch64-to-x64/ARM64/CIL translation engine (`kernel/cpu`), interpreter, benchmarks, and macOS/Windows notes |
| [Containers: Research & Design](containers.md) | Micro-VM-per-container architecture, shared erofs layers, guest agent, networking, and Docker Engine API design |
| [Host Commands](host-commands.md) | Exposing C# methods as guest executables via `kwcmd` over vsock |
| [Managed File Systems](managed-file-systems.md) | Serving Plan 9-style C# file trees to the guest over 9P2000.L |
| [Managed Devices](managed-devices.md) | Serving guest `/dev/*` character devices from C# via the `rlcdev` virtio driver |
| [.NET Guest Performance Study](dotnet-guest-performance.md) | Profiling and performance investigation of .NET workloads inside the guest |
| [Process Starts & System Calls](process-start-performance.md) | Profiling and optimizing short process starts, system calls, and task hand-overs on the CPU engine |
| [x86-64 Guest Code Unchanged (prototype)](x64-native.md) | Running linux/amd64 programs on an x64 host's own processor under the unchanged kernel, without a hypervisor: the stub process, ABI translation, signals, and what it costs |
| [Kernel Source & Build](../kernel/SOURCE.md) | Upstream `unkernel` pinning, patches, GPL-2.0 corresponding source, and kernel build/update instructions |
| [Third-Party Software & Licenses](../THIRD-PARTY.md) | Full license breakdown for Rulidot, the Linux kernel, and downloaded components |
