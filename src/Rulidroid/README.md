# Rulidroid

Rulidroid runs an [Android 14 desktop](api34/README.md#live-desktop) in a Rulidot VM.
An Avalonia window shows Launcher3 and sends touch and keyboard events to Android.
Rulidroid uses the Binder-enabled kernel and matching CPU in
[`kernel/android`](../../kernel/android/). No Linux build is required.

For the [Android 17 preview](api37/README.md), use `build.sh --api37` and
`run.sh --api37 --live`. It has its own SDK image, host and user disk.
[Host composition and resume](api37/README.md#host-composition-and-resume)
are available with `--gpu --snapshot`. On a Metal host you can also try
[`--gpu-canvas`](api37/README.md#experimental-canvas-rasterization) for repeated
software Canvas geometry. For OpenGL ES applications, the experimental
[virtual GPU](api37/README.md#virtual-gpu) uses `--virgl` on a cold boot.
The commands below still default to Android 14.

Follow the [image and guest setup instructions](api34/README.md#run), including the
[Waydroid graphics files](api34/README.md#capture-the-android-14-display), then run the launcher from the repository root.
For an older guest without the [read-only APEX service](api34/README.md#read-only-apex-service),
run `src/Rulidroid/build.sh --apex` once. Start with a cold boot to load it.

```bash
src/Rulidroid/run.sh --live
```

Click a text field and type using the [host keyboard and IME](api34/README.md#keyboard-and-clipboard).
To add Unicode input and clipboard shortcuts to an older guest bundle, run
`src/Rulidroid/build.sh --keyboard` once before starting the VM.

After Android starts, [drop a standalone APK](api34/README.md#drop-an-apk) onto the
window. Swipe up on Home to find the app. Use `--live --persist` to keep it across boots.

To use [Android Debug Bridge](api34/README.md#android-debug-bridge), install SDK
Platform-Tools and refresh older guests with `src/Rulidroid/build.sh --adb`.
Run `src/Rulidroid/run.sh --live --adb`, then use the
`adb connect` command printed when the display starts. This also works offline.

To install and run the [Counter sample](api34/README.md#install-a-test-apk) in the
guest, build it once with `src/Rulidroid/build.sh --counter` and
append `--counter` to the live command.

The live desktop starts offline by default. For [IPv4 and HTTPS](api34/README.md#ipv4-and-https),
run `src/Rulidroid/build.sh --https` once. Append `--network` to the live
command for Launcher3 or `--https` to install the demo APK and fetch `https://example.com/`.

To navigate a public site in [Android WebView](api34/README.md#webview), build with
`src/Rulidroid/build.sh --webview` and append `--webview` to the live
command. To open the same page in the [standalone Chromium browser](api34/README.md#chromium),
use `--chromium` for both commands. Both modes enable IPv4 and use a pinned Chromium
development snapshot. The first build downloads about 450 MB.

To try [host GPU layer composition](api34/README.md#host-gpu-layer-composition),
run `src/Rulidroid/build.sh --gpu` once, then add `--gpu`
after the app option and before any storage options. The guest still renders
the apps. The desktop can combine their surfaces with browser and system UI.

Append [`--persist`](api34/README.md#saving-user-data) to keep installed apps,
their data and Android settings across boots. To resume the running apps as
well, append [`--snapshot`](api34/README.md#suspend-and-resume) and use the same
command next time. Both options use the same user disk. With neither option,
closing the window discards the session. Use only trusted test images and test
data. The guest runs with permissive SELinux and partial hardware services.

## Changing the Android target

Each desktop host builds for one Android release. Use `run.sh --live`
or `run.sh --live-test`. The explicit `--api34` prefix still works with this
checkout. The unprefixed Canvas, `--binder` and `--test` commands keep the
[older demo](#android-60-api-23). Prefix those three commands with `--api34`
to use the current image instead.

* [target.properties](target.properties) and the [preview profile](api37/target.properties)
  set the API and release. Bash, the guest and the embedded [host metadata](AndroidTarget.cs)
  read the same assignments. Keep them as plain, unquoted values. The API determines
  the source directory, staged guest paths and host build output. The release
  determines the window label and user disk name.
* [common/sdk.sh](common/sdk.sh) verifies and mounts the SDK disk and handles
  SdkSetup and the WebView provider. The [API 34](images/sdk/api34/image.sh)
  and [API 37](images/sdk/api37/image.sh) image profiles supply offsets and properties. Review the build ID, extents and policy digest together.
* [framework/api34/](framework/api34/) owns [APEX and ART](framework/api34/runtime.sh),
  [Zygote](framework/api34/zygote.sh), system services, JNI and private Android APIs.
  [DisplayPlatform](framework/api34/DisplayPlatform.java) adapts the display and
  input methods. Recheck [layers.c](framework/api34/layers.c) against the exact
  SurfaceFlinger build before enabling host composition.
* [vendor/](vendor/) configures the HALs and [VINTF overlays](vendor/vintf.sh)
  for the virtual device. [graphics.sh](vendor/graphics.sh) pins the external
  driver image. Verify the available HAL binaries, versions and VNDK against
  the system image on upgrades. This setup still needs the SDK vendor partition.
* [common/guest.sh](common/guest.sh) selects the boot stages and owns the guest
  processes. [LiveDisplay](common/LiveDisplay.java) handles frame credits and
  input commands. The [shared memory layout](common/display-frames.h),
  [display attachment](common/display.sh) and [ADB session](common/adb.sh)
  are shared across cold boots and resumes.
* The [apps](apps/) use public SDKs. Their manifest targets and the API 23
  compilation baseline are independent of the OS image. The privileged
  [Ethernet helper](api34/build-ethernet.sh) needs matching System API stubs.

[bundle.sh](bundle.sh) lists the scripts staged in `/demo/api<level>/`.
Keep their filenames unique. After editing shell modules, run `build.sh --scripts`
to refresh the bundle. The launcher checks the staged copies before booting.
Use `build.sh --apex` for the Android 14 Binder service, storage and logging helpers.
For the preview, refresh with `build.sh --api37` instead.

For an OS upgrade, update the image, framework, vendor configuration and target
together. Rebuild the guest and host, including the shared DEX.
Use a fresh disk and start with Binder, framework and live tests. Check
`--live-test --adb --gpu --snapshot` on a disposable disk before using
persistence. Never reuse a memory snapshot across OS builds.

Run `bash src/Rulidroid/tests/launcher.sh` to check command
routing, script packaging, output paths and image rejection with a synthetic
target and no VM. Run `sh src/Rulidroid/tests/vintf.sh` to
check the allocator and mapper version changes on a small manifest.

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
src/Rulidroid/build.sh
src/Rulidroid/run.sh
```

If you already have the prebuilt guest files, place `bridge.so`, `classes.dex`, `guest.sh` and `binder-test.sh` in `artifacts/android/demo/` at the repository root. You only need the system image and .NET SDK to run them. Skip `build.sh`.

The tested image is **API 23, default, arm64-v8a, revision 7** (build 8690019). The sample uses private interfaces specific to this image. Set `RULIDOT_ANDROID_IMAGE_DIR` to the absolute directory containing the raw ext4 `system.img` to override the SDK path. Only use a trusted image. The sample runs as guest root and the desktop guest has networking. Both that directory and `artifacts/android/demo` are shared read-only with the guest, including all files in them.

The desktop fetches Rulidot's Debian image on first use and uses a separate `artifacts/android/debian-data.img`. The Android data directory is temporary. Close the Android window to exit the DEX program and close the desktop launcher to shut down the guest.

## Run the Binder IPC test

After building the guest files above, build the experimental single-CPU kernel on Linux with the [kernel prerequisites](../../kernel/SOURCE.md). Skip the kernel build if the prebuilt Binder bundle is already in `artifacts/android/kernel/unkernel.wasm`.

```bash
eng/build-kernel.sh --binder
src/Rulidroid/run.sh --binder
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
RULIDOT_KERNEL="$PWD/artifacts/android/kernel/unkernel.wasm" src/Rulidroid/run.sh
```

## Verify without a display

After the build, run the Avalonia suite with the Android integration test enabled.

```bash
src/Rulidroid/run.sh --test
```

The desktop test boots a real guest with a fresh data disk, waits for the Wayland window, checks its dimensions and a day pixel, injects a left click, checks the night pixel, then closes the window and checks the guest process exit status. The rendered frames are saved in `artifacts/android/screenshots/{day,night}.png`. Normal test runs skip this test unless both `RULIDOT_ANDROID_IMAGE_DIR` and `RULIDOT_ANDROID_DEMO_DIR` are set.

## Android 6.0 desktop rendering

1. [guest.sh](api23/guest.sh) uses a private mount namespace to mount the system image read-only at `/system` through a loop device and a tmpfs at `/data`. It uses the boot class path from the image’s ramdisk. The default kernel runs `dalvikvm64`. With the Binder kernel it starts `servicemanager` and uses `app_process64` for the Canvas program.
2. [bridge.c](api23/bridge.c) maps ART's anonymous ashmem allocations to Linux memfd. It populates bionic's property area from `build.prop` and, only in the direct `dalvikvm64` path, calls `AndroidRuntime::startReg` to register the framework JNI methods. It provides no property service or ashmem pinning or purging.
3. [AndroidDemo.java](AndroidDemo.java) draws into an Android Bitmap. [Wayland.java](Wayland.java) uses Android LocalSocket to create an xdg-shell window, passes a shared file descriptor for a wl_shm buffer, waits for buffer release before reuse and handles pointer clicks. The existing Debian wlandr relay, kwshm and Rulidot compositor carry frames and events to and from Avalonia.

## Remaining work

The Java Binder test uses two standalone processes. The [API 34 guest](api34/README.md#boot-trace) can also start the framework, reach boot phase 1000 and display Launcher3 offline. It uses guest scripts in place of Android init. The [live desktop](api34/README.md#live-desktop) uses an Android virtual display, kwshm and Avalonia. The separate Canvas demo uses an app-specific Wayland client. Security enforcement and complete device services remain open.
