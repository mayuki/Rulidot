# Android 17 preview (API 37)

This is an opt-in Android 17 desktop on the prebuilt Rulidot Binder kernel.
The default [Android 14 desktop](../README.md) remains available during migration.
Use trusted images and APKs. The guest runs with permissive SELinux and an
emulated property service. It is intended for development and testing.

## Setup

Use Bash, the .NET 10 SDK, JDK 17 or 21, Zig 0.13.0 and the Android SDK.
Set `JAVA_HOME` and `ANDROID_HOME`, and put the tools on PATH. From the
repository root, install the SDK packages under their applicable terms.

```bash
export BUILD_TOOLS=35.0.1
sdkmanager "platforms;android-23" "build-tools;$BUILD_TOOLS" "platform-tools" \
  "system-images;android-37.0;default;arm64-v8a"
```

Use the **default ARM64 revision 6** from the [Android SDK image repository](https://dl.google.com/android/repository/sys-img/android/sys-img2-4.xml).
The pinned archive is [arm64-v8a-37.0_r06.zip](https://dl.google.com/android/repository/sys-img/android/arm64-v8a-37.0_r06.zip).
If installing manually, extract only `arm64-v8a/system.img` into
`artifacts/android/api37/`. This directory takes precedence over the SDK.
Unset an Android 14 `RULIDOT_ANDROID_IMAGE_DIR` override before starting.
The [image profile](../images/sdk/api37/image.sh) pins build 16571990, the
system image SHA-256, partition extents and SELinux policy digest.

Use the same [Waydroid vendor.img](../api34/README.md#capture-the-android-14-display)
as Android 14 in `artifacts/android/waydroid/`. No API 34 system image is needed.
The test APKs still compile against the public API 23 jar and target API 34.

```bash
src/Rulidroid/build.sh --api37
src/Rulidroid/run.sh --api37 --boot
src/Rulidroid/run.sh --api37 --live
```

On Apple Silicon set `RULIDOT_HYPERVISOR=required` to require Hypervisor.framework.
The launcher builds a separate host under `bin/api37/`. The guest bundle lives in
`artifacts/android/api37/demo/`. Run the build again after guest source changes.

## Live desktop

* Use `--live --counter` to install and interact with the example app. Drag a
  standalone APK onto the desktop to install it for user 0.
* Append `--persist` for a fresh Android 17 user disk at
  `artifacts/android/api37/userdata/android17.img`. Never reuse an Android 14
  user disk or memory snapshot. Automated tests use disposable disks.
* Append `--adb` to enable the authenticated, localhost-only [ADB bridge](../api34/README.md#android-debug-bridge).
* The default desktop is offline. All three network builds include an IPv4
  Ethernet agent compiled against pinned System API stubs. The WebView and
  browser builds use the same [Chromium ARM64 snapshot](../api34/README.md#chromium).
  The builds download any missing dependencies.

```bash
src/Rulidroid/build.sh --api37 --https
src/Rulidroid/run.sh --api37 --live --https
src/Rulidroid/build.sh --api37 --webview
src/Rulidroid/run.sh --api37 --live --webview
src/Rulidroid/build.sh --api37 --chromium
src/Rulidroid/run.sh --api37 --live --chromium
```

The Chromium build includes both SystemWebView and the standalone browser.
Use `--live --network` after any network build for a connected launcher.
The guest uses the existing single IPv4 link and DNS proxy. Packet accounting,
traffic filtering and network policy enforcement are incomplete.

## Host composition and resume

```bash
src/Rulidroid/build.sh --api37 --chromium
src/Rulidroid/run.sh --api37 --live --chromium --gpu --snapshot
```

* `--gpu` moves eligible opaque app and premultiplied UI layers to Avalonia.
  On macOS the renderer can use shared Metal textures. On Windows the host
  prefers ANGLE. The [SkiaGL adapter](../framework/api37/layers.c) matches
  the shaders, geometry and buffer layout of the pinned image. Other frames
  stay in SurfaceFlinger. Guest apps and web pages still rasterize in software.
  The terminal reports the renderer and the number of split frames.
* `--snapshot` includes persistence. Close the window normally after Android
  appears, wait for `Android snapshot saved`, then repeat the same command.
  Use the same image, guest bundle, network, ADB and layer settings. Android
  resumes the foreground app. An interrupted network request may need a retry.
  Use `--persist` alone for a cold boot that discards suspended memory and
  keeps the user disk. A launch without either option uses temporary storage.
* Allow several GiB of free space. The disk, generation file and memory image
  in `artifacts/android/api37/userdata/` belong together. Snapshots include
  plaintext guest memory. Use trusted local test data. The same [suspend
  precautions](../api34/README.md#suspend-and-resume) apply to both releases.

### Experimental Canvas rasterization

```bash
src/Rulidroid/run.sh --api37 --live --counter --gpu-canvas
```

`--gpu-canvas` includes `--gpu`. On macOS it also creates a Metal-backed Skia
surface for app drawing. The regular Counter APK runs unchanged. For installed
APKs omit `--counter`. Append `--snapshot` for a resumable session and keep
the same mode when resuming. Switching an existing profile requires a cold
boot with `--persist`, which discards its suspended session.

The [API 37 adapter](../framework/api37/canvas.c) observes software window
Canvas calls on the app's main thread. It recognizes antialiased solid fills
of circles, ovals, rounded rectangles and paths with positive axis-aligned
scales and pixel-aligned placements. The first draw uses Android's rasterizer.
A worker sends bounded geometry over guest vsock to the
[host](../CanvasRasterizer.cs), which renders an 8-bit coverage mask.
Subsequent draws reuse this bitmap with Android's original paint and clip.
Text, images, effects, strokes and unsupported transforms stay in Android.
The antialiased edges can differ slightly after a mask becomes available.

Each app caches up to eight masks of at most 1024 × 1024 bytes each. Paths
carry at most 256 verbs. The host validates coordinates and accepts only
the fixed geometry protocol. The guest keeps drawing locally if an operation
is unsupported or the host is unavailable. The cache lives in guest memory
and survives resume. The desktop reports the backend, first successful
delivery and total mask count. A new session can display cached shapes with
zero new requests.

The Metal context is separate from the platform-independent command parser.
Other hosts currently use the regular layer compositor. Hardware-accelerated
Android views, GLES, Vulkan, Chromium and WebView page rasterization are
outside this path. In the Chromium navigation test the Canvas request count
was zero.

## Verification

Replace `--live` with `--live-test` for a headless Avalonia test of the same
guest. Captures go to `artifacts/android/api37/screenshots/`. After the builds
above, run the following from the repository root.

```bash
for stage in binder zygote system-server boot; do
    src/Rulidroid/run.sh --api37 "--$stage" || exit 1
done
src/Rulidroid/run.sh --api37 --live-test
src/Rulidroid/run.sh --api37 --live-test --counter --persist
src/Rulidroid/run.sh --api37 --live-test --drop-apk --persist
src/Rulidroid/run.sh --api37 --live-test --adb
src/Rulidroid/run.sh --api37 --live-test --https
src/Rulidroid/run.sh --api37 --live-test --webview
src/Rulidroid/run.sh --api37 --live-test --chromium
src/Rulidroid/run.sh --api37 --live-test --gpu --snapshot
src/Rulidroid/run.sh --api37 --live-test --adb --gpu --snapshot
src/Rulidroid/run.sh --api37 --live-test --counter --gpu --snapshot
src/Rulidroid/run.sh --api37 --live-test --counter --gpu-canvas --snapshot
src/Rulidroid/run.sh --api37 --live-test --chromium --gpu --snapshot
```

The Chromium test checks that Android starts a native isolated renderer service.
It opens IANA over HTTPS, edits the address bar with the IME and clipboard,
follows a link, scrolls and navigates back.

### Measuring input to draw

Use the [Counter benchmark](../DisplayBenchmark.cs) with a real desktop
window. Leave it untouched until it closes. Run the pair again in reverse
order to check for warm-up effects.

```bash
export RULIDOT_ANDROID_BENCHMARK=1 RULIDOT_HYPERVISOR=required
export RULIDOT_ANDROID_RENDERER=metal
src/Rulidroid/run.sh --api37 --live --counter
src/Rulidroid/run.sh --api37 --live --counter --gpu
unset RULIDOT_ANDROID_BENCHMARK RULIDOT_HYPERVISOR RULIDOT_ANDROID_RENDERER
```

On one Apple silicon host, both modes used shared Metal textures. Each
run measured 60 taps after five warm-ups. Mean tap-to-draw time was
47.28 and 47.26 ms with guest composition and 44.87 and 45.06 ms with
`--gpu`. This measures through host draw submission. GPU completion and
physical scanout are outside the measurement. Results depend on the app.

### Repeated paths

Build the regular API 37 guest first. The following creates a separate
`canvas-demo` bundle and a test-only Counter variant. The launcher requires
temporary data in this mode. The [workload](../tests/CanvasWorkload.java)
draws the same curved icon with an even-odd hole at 128 positions per frame.

```bash
bash src/Rulidroid/apps/build.sh counter --api37 --canvas-benchmark
export RULIDOT_ANDROID_BENCHMARK=canvas RULIDOT_HYPERVISOR=required
export RULIDOT_ANDROID_RENDERER=metal
for mode in --gpu-canvas --gpu --gpu --gpu-canvas; do
    src/Rulidroid/run.sh --api37 --live --counter "$mode" || break
done
unset RULIDOT_ANDROID_BENCHMARK RULIDOT_HYPERVISOR RULIDOT_ANDROID_RENDERER
```

`canvas-benchmark` reports the frame number and elapsed nanoseconds inside
the guest view. The log reader can miss the last few frames on shutdown.
On one Apple silicon host, averaging frames 7–54 from each run gave
0.749 ms with `--gpu` and 0.149 ms with `--gpu-canvas` for the 128 icons.
This measures reuse after warm-up and includes the benefits of caching.
The first draw still incurs setup costs. The separate tap-to-draw measurement
averaged 44.43 and 43.32 ms respectively over 120 taps per mode. Timing
varies with frame scheduling and how often layer composition applies.

## Compatibility notes

* The [platform setup](../framework/api37/platform.sh) prepares vendor APEX
  services, VINTF fragments, aconfig defaults and process groups in the guest.
  Android's own system_server registers DeviceLock. The read-only APEX service
  exposes the mounted system modules to PackageManager.
* The checked-in kernel lacks IKCONFIG. [kernel-config.c](../framework/api37/kernel-config.c)
  serves the exact verified build config to Android's compressed config reader
  and reports unsupported GPU memory accounting as unavailable.
* The SDK minigbm allocator uses guest virtio-gpu DRM buffers. A small
  [gralloc bridge](../framework/api37/gralloc.c) delegates CPU buffer mapping
  to the SDK mapper. ANGLE and SwiftShader come from the same vendor image
  to avoid rendering artifacts in Launcher3 and Settings. The desktop mirrors
  display 0 using DisplayManager.
* The VM always provides a 2D virtio-gpu for minigbm, independently of `--gpu`.
  Snapshots preserve its queues and resources alongside guest memory. The
  [device snapshot](../../Rulidot.Host/Devices/VirtioGpuSnapshot.cs) excludes
  virgl 3D contexts.
* Live sessions start the SDK's `zygote_next` for native isolated services.
  The [guest launcher](../framework/api34/zygote.c) reserves the lowest free
  descriptor with `O_CLOEXEC` while opening the server socket. This lets
  liblog reopen its original descriptor after fork. Otherwise the log socket
  can reuse the closed listener's slot and the [child FD audit](https://android.googlesource.com/platform/system/zygote/+/refs/heads/android17-release/zygote/src/file_descriptors.rs#797)
  fails before the child can create its own epoll instance.
