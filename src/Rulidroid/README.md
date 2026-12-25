# Rulidroid

Rulidroid boots **Android 17 (API 37, ARM64)** in a Rulidot VM. The Avalonia
window mirrors SurfaceFlinger and sends touch, keyboard and IME input to Android.
Use trusted images, APKs and test data. The guest has permissive SELinux and
partial hardware and network services.

## Start from a checkout

Use the .NET 10 SDK and a graphical desktop. The [Binder kernel](../../kernel/android/)
and [guest binaries](api37/prebuilt/) are included. The default desktop needs
no Bash, Zig, JDK, Android build tools or kernel build. Linux needs the usual
[Avalonia desktop libraries](https://docs.avaloniaui.net/docs/platform-specific-guides/linux).
The Android 17 desktop has been tested on Apple silicon. Windows and Linux
still need end-to-end validation.

From the repository root on Windows, macOS or Linux, run

```sh
dotnet run --project src/Rulidroid -c Release
```

To keep several independent Android installations, open the
[virtual device manager](#virtual-devices) with `--devices`.
Use the [device controls](#device-controls) above the screen to sleep,
wake, adjust volume and rotate Android.

On first launch the **Set up Android 17** window shows the missing files,
their sources and download sizes. The defaults download about 1.36 GiB.
Allow 4 GiB of free space, plus space for user data and snapshots.

1. **System WebView** is selected by default. Select **Chromium browser**
   to add the browser to the app drawer as well. Both use the same 429 MiB
   download. Clear both to keep the SDK's original WebView and skip this ZIP.
   On supported hosts you can also select [VirGL](#virgl-graphics) for this launch.
2. If the Google system image needs downloading, select **Read terms** to
   review the [Android SDK License Agreement](https://developer.android.com/studio/terms).
   Check the box only if you agree.
3. Select **Download and start** or **Set up VirGL and start**. Rulidroid verifies and extracts the files,
   mounts the selected provider before Android scans system apps and installs
   Chromium if selected. Android opens on the home screen. Later launches
   reuse the verified files.

**Cancel** stops setup and removes partial files. Completed images remain
in the cache. If setup fails, fix the problem or supply a [local ZIP](#use-existing-images-or-zips),
then select **Try again** to recheck the files.

On Apple silicon, Rulidroid tries [Hypervisor.framework](api37/README.md#hypervisorframework-on-apple-silicon)
in `efficiency` mode by default. Set `RULIDOT_HYPERVISOR_MODE=latency` to use
the previous mode. Set `RULIDOT_HYPERVISOR=required` to fail if hardware
virtualization is unavailable.

### Windows GPU rendering

The desktop prefers Avalonia's bundled ANGLE renderer and falls back to
software. Use **GPU canvas** in the device manager or run the Counter demo
to accelerate compatible Android Canvas shapes as well as layer composition.
This mode uses Direct3D 11 and needs no separate renderer download.

```powershell
dotnet run --project src/Rulidroid -c Release -- --counter --gpu-canvas
dotnet run --project src/Rulidroid -c Release -- --check --gpu-canvas
```

Look for `Using ANGLE texture uploads` for the window and
`Android Canvas rasterizer: ANGLE` followed by the adapter name for Canvas.
`--check --gpu-canvas` renders a test mask and reads it back before checking
the local images. If Canvas acceleration is unavailable, normal launches
keep drawing the shapes in Android. Use `--gpu` for layer composition alone,
or [VirGL](#virgl-graphics) for guest OpenGL ES. See the
[Canvas guide](api37/README.md#experimental-canvas-rasterization) for coverage
and snapshot compatibility.

### VirGL graphics

VirGL lets Android's Mesa driver submit OpenGL ES work to the host GPU.
It is experimental. Use trusted guests and APKs because the native renderer
processes their commands inside Rulidroid.

* Choose **Use VirGL for this launch** in first-run setup or `--components`
  on a temporary desktop. Software rendering remains the default.
* For a saved device, select **VirGL** under **Graphics** in `--devices`.
  The manager shows whether the library is present. Start the device to
  review setup if it is missing. Resume with the same GPU, driver and
  renderer build used to save the session.
* Run `--virgl` to request it directly. Rulidroid will ask before running
  the setup script. It never switches the device to another mode on failure.

To prepare or diagnose a checkout without booting Android, run

```sh
dotnet run --project src/Rulidroid -c Release -- --setup --virgl
dotnet run --project src/Rulidroid -c Release -- --check --virgl
```

On Apple silicon, install Xcode Command Line Tools and Python 3 first.
Setup runs [the macOS build](../../eng/build-virglrenderer-macos.sh) using a
temporary Python environment. On Windows x64 or ARM64, setup runs
[the PowerShell script](../../eng/fetch-virglrenderer.ps1) for the current
process architecture. It uses Windows tar and pinned MSYS2 packages.
The native files go into `artifacts/virglrenderer/<RID>/`. A new checkout
can reuse them by setting `RULIDOT_VIRGLRENDERER` to a trusted directory
containing the library and its dependencies.

The offline check loads the library, creates a GL context and reports the
library path, GPU and OpenGL version. If a library is found but cannot start,
check the reported path and driver error. See the [Android 17 notes](api37/README.md#virtual-gpu)
for limitations and tests. Linux and Intel Macs can use Software or
GPU composition (`--gpu`).

### WebView and Chromium

Run the following command to change the selection and start a connected
desktop. Swipe up on Home to find Chromium. Guest networking stays off
unless you request it with `--network`, enable `--host-loopback` or run a network demo.

```sh
dotnet run --project src/Rulidroid -c Release -- --components --network
```

The selection is saved in `artifacts/android/api37/web-components.txt` in
this checkout. Reuse the same components when resuming a snapshot. Changing
the selection does not uninstall an existing browser from a persistent disk.
The pinned [Chromium ARM64 snapshot](https://storage.googleapis.com/chromium-browser-snapshots/Android_Arm64/1778589/chrome-android.zip)
is a development build. Use trusted test pages. Both APKs come from the
Chromium project. The .NET launcher checks the ZIP and each selected APK
against [pinned hashes](api34/chromium.sh).

To run the network demos directly, use one of the following commands.
Each requests its own components for this run without changing your preferences.

```sh
dotnet run --project src/Rulidroid -c Release -- --webview
dotnet run --project src/Rulidroid -c Release -- --chromium
```

To use the host GPU for Chromium or the WebView sample, run either command.

```sh
dotnet run --project src/Rulidroid -c Release -- --virgl --chromium
dotnet run --project src/Rulidroid -c Release -- --virgl --webview
```

On a cold boot, look for `Chromium graphics: VirGL` in the log. The same
driver selection applies when you open Chromium from Home. If the log says
`SwiftShader fallback`, check the [GLES requirements](api37/README.md#virtual-gpu).
On Apple silicon, older builds of virglrenderer lack multisample support.
Setup reuses installed libraries. Run `eng/build-virglrenderer-macos.sh`
from the repository root to update the checkout, then rebuild Rulidroid.
Keep the previous library if you need to resume a snapshot made with it.

The WebView sample requests Android hardware acceleration. Its `accelerated=true`
log entry describes the Android view. Check the `GLES:` line for `virgl` to
confirm the guest driver. `Android desktop renderer` refers to the host window.

### Prepare or check without booting

```sh
dotnet run --project src/Rulidroid -c Release -- --setup
dotnet run --project src/Rulidroid -c Release -- --check
```

* `--setup` uses the terminal to prepare missing or damaged cache entries and exits.
  It uses the saved selection and defaults to System WebView on a fresh checkout.
  Use `--setup --chromium` for both, `--setup --webview` for the provider only
  or `--setup --no-webview` to skip both. These choices apply to later launches.
  For unattended setup, add `--accept-sdk-license` only if you agree to the
  SDK terms. This flag applies to the current invocation. Rulidroid does
  not change Android SDK license files. If only the vendor image is missing,
  `--setup` downloads it directly.
* `--check` verifies the kernel, guest, images and saved components without downloading,
  extracting or modifying the image cache. The .NET SDK may still need to
  restore NuGet packages when building from source. Use `--check --chromium`
  to verify both APKs regardless of the saved choice.
* The launcher verifies the size and SHA-256 of each archive and image.
  Downloads are temporary. Only complete images enter the cache. After an
  interruption, rerun the command. Completed images are reused.
* Multiple checkouts share the [Rulidot cache](../Rulidot/DistroImages.cs)
  under `android/api37/<image-sha256>/`. The default root is
  `%LOCALAPPDATA%\Rulidot\cache` on Windows and `$XDG_CACHE_HOME/rulidot`
  or `~/.cache/rulidot` on macOS and Linux. Set `RULIDOT_CACHE_DIR` to an
  absolute path to choose a different root. User disks stay in the checkout.

### Use existing images or ZIPs

Rulidroid uses images from explicit `RULIDOT_ANDROID_IMAGE_DIR` and
`RULIDOT_ANDROID_WAYDROID_DIR` overrides first, then the following local files.
It also checks `ANDROID_HOME/system-images/android-37.0/default/arm64-v8a` for
the SDK image. A missing explicit override or a mismatched local image stops
setup. The launcher never overwrites these files.

| Pinned archive | ZIP entry | Optional local image path |
| --- | --- | --- |
| [Android SDK default ARM64 revision 6](https://dl.google.com/android/repository/sys-img/android/arm64-v8a-37.0_r06.zip) | `arm64-v8a/system.img` | `artifacts/android/api37/arm64-v8a/system.img` |
| [Waydroid ARM64 MAINLINE 20261022](https://sourceforge.net/projects/waydroid/files/images/vendor/waydroid_arm64/lineage-20.0-20261022-MAINLINE-waydroid_arm64-vendor.zip/download) ([OTA manifest](https://ota.waydro.id/vendor/waydroid_arm64/MAINLINE.json)) | `vendor.img` | `artifacts/android/waydroid/vendor.img` |

For offline setup, obtain the archives under their applicable terms and place
`arm64-v8a-37.0_r06.zip` in `artifacts/android/api37/` and
`lineage-20.0-20261022-MAINLINE-waydroid_arm64-vendor.zip` in
`artifacts/android/waydroid/`. For either Chromium component, place the snapshot
at `artifacts/android/chromium/1778589.zip` or `artifacts/android/chromium/chrome-android.zip`.
Start normally or run `--setup`. Each ZIP is used only when the cache needs filling.
Use a dedicated directory for a manually extracted vendor image since the
guest can read its entire directory. Unset any old `RULIDOT_KERNEL` override.

## Virtual devices

Open the manager from the repository root. Creating and editing profiles
works offline. Starting a device opens a separate window and runs the usual
first-time setup if any components are missing.

```sh
dotnet run --project src/Rulidroid -c Release -- --devices
```

Choose **New device**, enter a name and select **Create device**. **Start**
boots Android with its own persistent disk. Install APKs by dropping them
onto the Android window. Enable **Save a snapshot on close** to **Resume**
the running session after a normal close. **Copy settings** creates a new
device with an empty disk. Apps, accounts, files and snapshots stay with
the original device.

The CLI uses the same profiles. For example, create a connected device and
an offline copy, then start the first device.

```sh
dotnet run --project src/Rulidroid -c Release -- device create Work --memory=4096 --network --adb --snapshot
dotnet run --project src/Rulidroid -c Release -- device copy Work Offline
dotnet run --project src/Rulidroid -c Release -- device edit Offline --offline --no-adb --persist
dotnet run --project src/Rulidroid -c Release -- device list
dotnet run --project src/Rulidroid -c Release -- device show Work
dotnet run --project src/Rulidroid -c Release -- --device Work
```

Names are case-insensitive and may contain 1–48 letters, digits, hyphens
or underscores. Start with a letter or digit. Use these settings with
`device create` or `device edit`.

| Setting | Default | Options |
| --- | --- | --- |
| Memory | 3072 MiB | `--memory=3072` through `--memory=4096` |
| Graphics | `--software` | `--gpu`, `--gpu-canvas`, [`--virgl`](api37/README.md#virtual-gpu) |
| Network | `--offline` | `--network`, [`--host-loopback=8080,5173`](api37/README.md#development-networking) |
| ADB | `--no-adb` | `--adb` for an automatic port or `--adb-port=5556` for a fixed port |
| On close | `--persist` | `--snapshot` also saves memory |

The display defaults to 720 × 1280, 240 dpi. Distinct devices can run at
the same time. Use automatic ADB ports or assign a different port to each.
The window title shows the device name and the ADB address once ready.
Close the device before editing, resetting or deleting it.

After changing memory, graphics, networking, ADB or the guest build, a
saved session may no longer resume. Select **Cold boot** or use
`--device Work --cold-boot` once. This discards suspended memory, keeps the
disk and saves a fresh checkpoint on close if enabled. Launch flags such as
`--gpu`, `--network` and `--persist` override the profile for one run.
Using `--persist` discards any saved memory and skips saving a new snapshot.

**Reset data** (`device reset Work --yes`) permanently erases installed
apps, user files and snapshots. **Delete device** (`device delete Work --yes`)
also removes the profile. Each device keeps its JSON profile, disk and
optional snapshot in `artifacts/android/api37/devices/`. Snapshots contain
plaintext guest memory. System images, the WebView/Chromium selection and
the host ADB key are shared. The unnamed desktop still uses temporary
storage by default and its original disk with `--persist` or `--snapshot`.
`--live-test --device Work` uses a disposable disk.

## Device controls

The top bar of the Android 17 window has five buttons. Hover over a button
to see its shortcut. Some keyboards require holding Fn for function keys.

| Button | Key | Action |
| --- | --- | --- |
| Power | F4 | Put Android to sleep or wake it. The VM keeps running. |
| Volume down / up | F7 / F8 | Change the guest media volume by one step. |
| Rotate left / right | F5 / F6 | Turn the Android display by 90 degrees. |

F2 also wakes Android. The host volume stays unchanged. The status line
shows the current media level after a volume change. Close the window
to stop the VM or save a snapshot.

The desktop follows Android between 720 × 1280 and 1280 × 720. A normal
window swaps its screen dimensions. A maximized window keeps its size.
Touch, drag and wheel input follow the displayed orientation. Android may
letterbox apps that request a fixed orientation.

## Run an app

Drag a standalone APK onto the window. Swipe up on Home to find installed apps.
By default the desktop is offline and uses temporary storage. Append options
after `--` in any order.

```sh
dotnet run --project src/Rulidroid -c Release -- --counter
dotnet run --project src/Rulidroid -c Release -- --network --gpu --snapshot
dotnet run --project src/Rulidroid -c Release -- --help
```

* `--counter`, `--gles` and `--https` run individual test APKs. `--https`
  enables networking. Use `--network` for a connected home screen.
* `--host-loopback=8080,5173` enables networking and lets Android apps reach
  those TCP and UDP ports on the host's `127.0.0.1` via `10.0.2.2`. The
  [development networking guide](api37/README.md#development-networking)
  also covers `adb reverse` and `adb forward` for offline development.
* `--persist` keeps apps and data on `artifacts/android/api37/userdata/android17.img`
  and **discards any suspended session** on that disk. `--snapshot` keeps the
  disk and resumes memory after a normal close. Repeat the same command and
  keep the same guest build. Snapshots contain plaintext guest memory.
  After a kernel update (including the move to memory64), start once with
  `--persist` in place of `--snapshot` to cold boot with the existing apps and data.
  This discards the old suspended session. Close normally and switch back to
  `--snapshot` on the next launch to create a new checkpoint.
* `--adb` enables the [authenticated localhost bridge](api34/README.md#android-debug-bridge).
  Install SDK Platform-Tools for the client. Use the printed `adb connect` command.
  Android 17 apps and ADB share the guest's [emulated storage](api37/README.md#app-storage).
  Use `/sdcard/Download` to exchange files with the Android file picker.
* `--gpu` enables host layer composition. See the [Android 17 guide](api37/README.md)
  for `--gpu-canvas`, optional `--virgl`, Chromium, WebView and test commands.
* Apps can read [media metadata and decode audio and video](api37/README.md#media-apis)
  with the SDK's software codecs. Android plays through the host's default
  audio output. Set `RULIDOT_AUDIO=none` to mute the emulator. No microphone
  is connected.

## Changing the Android target

The desktop builds for one release at a time. [AndroidLauncher.cs](AndroidLauncher.cs)
handles the desktop, test runner and boot probes. [AndroidAssets.cs](AndroidAssets.cs)
selects the images and verifies the kernel and guest. [AndroidImageCache.cs](AndroidImageCache.cs)
checks and prepares the [pinned archives](api37/Images.cs). The shell
wrapper uses the same .NET launcher for Android 17. Use `run.sh --api34 --live`
for the [Android 14 developer setup](api34/README.md). Its disk and memory
snapshots are incompatible with Android 17.

* [API 37](api37/target.properties) and [API 34](api34/target.properties)
  set the API and release for the host and guest. Keep them as plain assignments.
* [common/sdk.sh](common/sdk.sh) mounts the disk and handles SdkSetup and the
  WebView provider. The [API 37](images/sdk/api37/image.sh) and
  [API 34](images/sdk/api34/image.sh) profiles pin the disk layout and build.
* [framework/api34/](framework/api34/) contains shared Android runtime and
  framework helpers. [framework/api37/](framework/api37/) supplies the Android 17
  platform and rendering adapters. [vendor/](vendor/) owns graphics and HAL setup.
* [common/guest.sh](common/guest.sh) runs inside the VM and starts guest services.
  [LiveDisplay](common/LiveDisplay.java) handles frame credits and input commands.
* [Rulidroid.csproj](Rulidroid.csproj) stages guest scripts and binaries under
  `guest/` in the .NET output. Only that directory is shared as `/demo`.
  [bundle.sh](bundle.sh) stages the equivalent scripts for developer builds.
  See [rebuilding the guest](api37/README.md#rebuilding-the-guest) after editing guest code.

Run the launcher, cache and graphical setup tests without an SDK image using

```sh
dotnet run --project tests/Rulidot.Desktop.Avalonia.Test -c Release -- -class Rulidot.Desktop.Avalonia.Test.AndroidLauncherTests
dotnet run --project tests/Rulidot.Desktop.Avalonia.Test -c Release -- -class Rulidot.Desktop.Avalonia.Test.AndroidImageCacheTests
dotnet run --project tests/Rulidot.Desktop.Avalonia.Test -c Release -- -class Rulidot.Desktop.Avalonia.Test.AndroidSetupTests
```

`bash src/Rulidroid/tests/launcher.sh` checks the shell wrapper and legacy routing.
`sh src/Rulidroid/tests/vintf.sh` checks the allocator and mapper manifest changes.

## Canvas demo

Run a standalone DEX program with the [Android 14](api34/README.md) or Android 6.0 AOSP arm64 system image. Click **Switch to night** in the Android window, then **Switch to day**. Android's software Canvas draws the landscape, Roboto text and a framework drawable. The label reads the Android version and ABI from the image and the ART version from the running VM.

The Canvas demo uses Debian for the Wayland relay. A separate Binder test boots the
base initramfs and runs Android’s servicemanager and two Java processes. The
[API 34 probes](api34/README.md#run) also exercise Zygote, system_server,
PackageManager, SurfaceFlinger and preinstalled system APKs.

![Day view captured from the Avalonia window](../../docs/images/android-canvas.png)

## Android 14 (API 34)

See the [API 34 guide](api34/README.md) for the Binder kernel, the included CPU and the `--api34` option.

![Android 14 captured from Avalonia](../../docs/images/android14-canvas.png)

## Android 6.0 (API 23)

Use Bash, .NET 10 SDK, JDK 17 or 21, Zig 0.13.0 and the Android SDK command-line tools. Set `ANDROID_HOME` to the SDK root and put `sdkmanager`, `java`, `zig` and `dotnet` on PATH. Tested on Linux x64. From the repository root, install the SDK packages under their applicable terms and run the sample.

```bash
sdkmanager "system-images;android-23;default;arm64-v8a" "platforms;android-23" "build-tools;30.0.3"
src/Rulidroid/build.sh --api34
src/Rulidroid/run.sh --api23
```

If you already have the prebuilt guest files, place `bridge.so`, `classes.dex`, `guest.sh` and `binder-test.sh` in `artifacts/android/demo/` at the repository root. You only need the system image and .NET SDK to run them. Skip `build.sh`.

The tested image is **API 23, default, arm64-v8a, revision 7** (build 8690019). The sample uses private interfaces specific to this image. Set `RULIDOT_ANDROID_IMAGE_DIR` to the absolute directory containing the raw ext4 `system.img` to override the SDK path. Only use a trusted image. The sample runs as guest root and the desktop guest has networking. Both that directory and `artifacts/android/demo` are shared read-only with the guest, including all files in them.

The desktop fetches Rulidot's Debian image on first use and uses a separate `artifacts/android/debian-data.img`. The Android data directory is temporary. Close the Android window to exit the DEX program and close the desktop launcher to shut down the guest.

## Run the Binder IPC test

After building the guest files above, build the experimental single-CPU kernel on Linux with the [kernel prerequisites](../../kernel/SOURCE.md). Skip the kernel build if the prebuilt Binder bundle is already in `artifacts/android/kernel/unkernel.wasm`.

```bash
eng/build-kernel.sh --binder
src/Rulidroid/run.sh --api23 --binder
```

The [opt-in patch](../../kernel/patches/android/0013-kernel-android-binder.patch) enables the in-kernel C Binder driver and two static devices, `/dev/binder` and `/dev/hwbinder`. The build uses `artifacts/android/kernel-build`, leaves the release kernel and manifest unchanged and needs no C# device emulation. The CLI can compile the Wasm bundle on startup. Set `RULIDOT_KERNEL` to select a different bundle.

The test uses a fresh 1536 MiB guest with networking disabled. It mounts `system.img` read-only as an ext4 disk, sets up bionic properties, reads `service_contexts` from the SDK ramdisk if present and starts the image's `/system/bin/servicemanager`. The services run as guest root, with no Android SELinux enforcement. The allocation shim for ART is still needed.

[BinderDemo.java](BinderDemo.java) runs twice under the stock `app_process64`. One process registers `rulidot.echo`. The other looks it up, checks the interface, sends an integer and pipe FD, then verifies the incremented reply, both PIDs and the byte written to the pipe. A one-way call asks the server to exit. The client must receive its Binder death notification. [binder-test.sh](binder-test.sh) checks completion and propagates failure to the host. Expected output includes the following lines with varying PIDs and values.

```text
Found 1 services:
0   rulidot.echo: [org.rulidot.IEcho]
Binder RPC OK: client=130 server=94 request=1130 reply=1131 FD transfer OK
Binder death notification OK
```

To launch the graphical demo with the same Binder kernel, set `RULIDOT_KERNEL` for the desktop command. This runs the Canvas program via `app_process64`. Add `--test` for headless verification.

```bash
RULIDOT_KERNEL="$PWD/artifacts/android/kernel/unkernel.wasm" src/Rulidroid/run.sh --api23
```

## Verify without a display

After the build, run the Avalonia suite with the Android integration test enabled.

```bash
src/Rulidroid/run.sh --api23 --test
```

The desktop test boots a real guest with a fresh data disk, waits for the Wayland window, checks its dimensions and a day pixel, injects a left click, checks the night pixel, then closes the window and checks the guest process exit status. The rendered frames are saved in `artifacts/android/screenshots/{day,night}.png`. Normal test runs skip this test unless both `RULIDOT_ANDROID_IMAGE_DIR` and `RULIDOT_ANDROID_DEMO_DIR` are set.

## Android 6.0 desktop rendering

1. [guest.sh](api23/guest.sh) uses a private mount namespace to mount the system image read-only at `/system` through a loop device and a tmpfs at `/data`. It uses the boot class path from the image’s ramdisk. The default kernel runs `dalvikvm64`. With the Binder kernel it starts `servicemanager` and uses `app_process64` for the Canvas program.
2. [bridge.c](api23/bridge.c) maps ART's anonymous ashmem allocations to Linux memfd. It populates bionic's property area from `build.prop` and, only in the direct `dalvikvm64` path, calls `AndroidRuntime::startReg` to register the framework JNI methods. It provides no property service or ashmem pinning or purging.
3. [AndroidDemo.java](AndroidDemo.java) draws into an Android Bitmap. [Wayland.java](Wayland.java) uses Android LocalSocket to create an xdg-shell window, passes a shared file descriptor for a wl_shm buffer, waits for buffer release before reuse and handles pointer clicks. The existing Debian wlandr relay, kwshm and Rulidot compositor carry frames and events to and from Avalonia.
