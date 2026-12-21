# Linux GUI Apps

Rulidot includes a platform-independent Wayland compositor in C# (`src/Rulidot.Wayland`) and two desktop hosts:

- **`src/Rulidot.Desktop.Avalonia`** — Cross-platform Avalonia desktop host for **Windows**, **Linux** (X11 or XWayland), and **macOS**.
- **`src/Rulidot.Desktop.Windows`** — Native **Windows** WPF desktop host.

Each Linux GUI application window appears as its own native top-level window on your desktop — complete with menus, popups, keyboard and mouse input, high-DPI support, and window controls. Apps that draw their own window frame (such as GTK) open frameless so they move and resize themselves; others get system window chrome.

![Chromium (Debian arm64) and foot running as native windows via Rulidot Desktop on Windows](images/desktop-chromium.png)

## Quick Start

```bash
# Windows, Linux or macOS (Avalonia)
dotnet run --project src/Rulidot.Desktop.Avalonia -c Release -- \
  --run-root "apt-get update && apt-get install -y foot gtk-3-examples" \
  --run foot

# Windows (WPF)
dotnet run --project src/Rulidot.Desktop.Windows -c Release -- \
  --run-root "apt-get update && apt-get install -y foot gtk-3-examples" \
  --run foot
```

What happens:
- Boots Debian with the guest Wayland relay (`kw.wayland=1`), shared memory (`kwshm`), and networking.
- Opens a control window showing the guest console log and a command box. Commands run as `user` with the Wayland environment set (`apt-get ...` runs as `root`).
- Passes the host's IANA time zone (`TZ`, e.g. `Asia/Tokyo`) to guest commands so clocks and timestamps match your local time.
- Persists installed packages on `debian-data.img` (and writes `desktop.log`) in the per-platform desktop directory:
  - **Windows:** `%LOCALAPPDATA%\Rulidot\desktop` (shared by both the WPF and Avalonia apps — run one at a time)
  - **Linux:** `~/.local/share/Rulidot/desktop`
  - **macOS:** `~/Library/Application Support/Rulidot/desktop`

Tested workloads include `foot`, GTK 3 apps, `weston` clients, and (on Windows) GPU-accelerated Chromium.

[Rulidroid](../src/Rulidroid/) runs an [Android 17 desktop](../src/Rulidroid/README.md#start-from-a-checkout) in its own Avalonia window. It mirrors SurfaceFlinger through kwshm and sends pointer and key events to Android. The separate [Canvas demo](../src/Rulidroid/README.md#canvas-demo) runs a DEX program under Android 14 or 6.0 ART and displays its Canvas through the Debian Wayland relay.

## 3D Acceleration (`virglrenderer`)

By default, GUI apps render in software. On **Windows**, to run OpenGL apps (including Chromium hardware compositing and rasterization via `linux-dmabuf` and Mesa's `virgl` driver) on the host GPU, fetch the optional native `virglrenderer` DLLs:

```powershell
eng/fetch-virglrenderer.ps1
```

(From a POSIX shell, `eng/fetch-virglrenderer.sh` does the same.)

- Downloads the MSYS2 packages pinned in `eng/virglrenderer.txt` (`virglrenderer` 1.3.0, `libepoxy`, and `winpthreads`, ~1.3 MB per architecture), verifies SHA-256 hashes, and extracts the DLLs and licenses into `artifacts/virglrenderer/win-x64` and `artifacts/virglrenderer/win-arm64` (pass a single RID, e.g. `eng/fetch-virglrenderer.ps1 win-arm64`, to fetch only one).
- Subsequent builds copy them to `runtimes/<rid>/native` beside the app. Set `RULIDOT_VIRGLRENDERER` to load from a custom directory.
- When active, the log prints `GL apps render on <host OpenGL renderer>` and Chromium's `chrome://gpu` reports hardware compositing and rasterization on `virgl`.
- Pass `--no-gl` to force software rendering even when `virglrenderer` is present.

> Notes:
> - 3D `virglrenderer` support is built for both `win-x64` and `win-arm64`, though it has so far been verified on `win-x64`.
> - Linux and Intel Macs still use software rendering.

On **Apple silicon**, run `eng/build-virglrenderer-macos.sh` before building the host.
This requires the Xcode command line tools and Python 3. The script checks the source archives,
builds a CGL renderer under `artifacts/virglrenderer/osx-arm64` and keeps its licenses there.
The experimental backend uses accelerated OpenGL 4.1. It has been tested with the virtio-gpu
device tests and [Android 17](../src/Rulidroid/api37/README.md#virtual-gpu), on an M4.
Use trusted guests. Native virglrenderer processes guest commands in the host process.
The macOS driver lacks the GL robustness extension. Use `--no-gl` to disable 3D in the desktop app.

## Options

| Option | Description |
|---|---|
| `--run "COMMAND"` | Run a command as `user` once the guest is up (repeatable; each waits for the previous to finish) |
| `--run-root "COMMAND"` | Same as `--run`, executed as `root` |
| `--distro NAME\|FILE` | Distro image (default: `debian`) |
| `--mount-ro HOSTDIR GUESTPATH` | Share a host directory read-only over 9P before startup commands (Avalonia only, repeatable) |
| `--mem MiB` | Guest memory in MiB (default: `2048`) |
| `--cpus N` | Guest CPUs (default: `1`, max: `16`; > 1 uses the SMP kernel) |
| `--data FILE` | Path to the persistent data disk (default: `<platform desktop dir>/debian-data.img`) |
| `--keymap us\|jp` | (`Rulidot.Desktop.Avalonia`) Guest keyboard layout (default: host layout — Windows keyboard language, elsewhere `XKB_DEFAULT_LAYOUT` or UI language) |
| `--no-precompile` | Compile the kernel at startup instead of using the precompiled ReadyToRun kernel |
| `--hypervisor off\|auto\|required` | Run guest code in a host hypervisor VM (`auto`, `required`, or `off`; same as `rulidot`, default: `RULIDOT_HYPERVISOR` or `off`) |
| `--hypervisor-mode latency\|efficiency` | Hypervisor mode (`latency` or `efficiency`; default: `RULIDOT_HYPERVISOR_MODE` or `latency`) |
| `--no-gl` | Disable the 3D graphics card (force software rendering) |
| `--no-sound` | No sound card (by default the guest's sound card plays on the host's default output; see [Sound](sound.md)) |
| `--sound-in` | The sound card also records from the host's default input, opened only while a guest program records |
| `--tz NAME\|none` | IANA time zone for guest commands (e.g. `UTC`, `America/New_York`; default: host's time zone; `none` keeps guest UTC) |
| `--verbose` | Log Wayland compositor protocol traces (window, pointer, and state changes) |
| `--control` | Listen for automation commands (`run`, `exec CMD`, `windows`, `screenshot DIR`, `stats`, `counters`, `sound`, `type TEXT`, `key NAME`, `click X Y`, `wheel X Y VALUE120 [COUNT [INTERVAL]]`). Uses named pipe `rulidot-desktop` on Windows, and Unix socket `CoreFxPipe_rulidot-desktop` in the temporary directory on Linux and macOS |

## Current Limitations

- Host clipboard integration and input methods (IME) are not yet implemented.
- The guest's sound card plays one program at a time unless the guest mixes (an `asound.conf` with `dmix`, or PipeWire or PulseAudio in the guest); Firefox needs a Pulse server in the guest. See [Sound](sound.md#guest-user-space).
- 3D `virglrenderer` acceleration requires Windows or an Apple silicon Mac.
- `Rulidot.Wayland`, `Rulidot.Desktop.Windows`, and `Rulidot.Desktop.Avalonia` are not currently published as NuGet packages.
