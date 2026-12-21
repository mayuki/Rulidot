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

## Virtual GPU

The experimental `--virgl` mode gives Android the existing virtio-gpu device
with 3D enabled. The guest's [Mesa VirGL driver](https://docs.mesa3d.org/drivers/virgl.html)
submits commands through the kernel's DRM render node. Host virglrenderer
executes them on OpenGL. Android still owns the buffers and SurfaceFlinger
still composes the display. No kernel or system image changes are needed.

Use trusted images and apps. Native virglrenderer processes guest commands
in the host process. The Apple driver reports no ARB/KHR robustness support.
On Apple silicon, install the Xcode command line tools and Python 3. Run
the following from the repository root after the SDK and vendor setup above.

```bash
eng/build-virglrenderer-macos.sh
src/Rulidroid/build.sh --api37
RULIDOT_HYPERVISOR=required src/Rulidroid/run.sh --api37 --live --virgl
```

The build script verifies the source archives, links libepoxy into the dylib
and uses GLSL 1.50 for fragment coordinate layouts on CGL. It also keeps
integer vertex attributes for Skia's glyph atlas on OpenGL 4.1. On Windows, use
[`eng/fetch-virglrenderer.ps1`](../../../eng/fetch-virglrenderer.ps1) for the
WGL renderer instead. The Android path has been verified on Apple M4 only.

* The normal Android path still uses ANGLE and SwiftShader. With `--virgl`,
  the host requires a working renderer and the guest checks SurfaceFlinger's
  `GLES:` line for `virgl`. Look for `Android VirGL` at shutdown for command
  and error counts. Vulkan remains on SwiftShader. Apps that draw in software
  can still do so.
* The pinned Chromium build cannot create its ES3 context on this Mesa
  driver. A [guest adapter](../framework/api37/browser-angle.c) selects
  the system ANGLE and SwiftShader for `org.chromium.chrome` and its child
  processes, including launches from the home screen. The browser keeps its
  existing software page rasterizer. SurfaceFlinger still uses VirGL.
* Use one rendering mode per session. The `--gpu` and `--gpu-canvas` modes
  use a separate layer extraction path tuned for ANGLE. The 3D resource
  state lives on the host, so `--snapshot` is unavailable with `--virgl`.
  Append `--persist` for a cold boot with user data. This discards any
  suspended session on the same disk.

To compare the two drivers on the same device, run these commands separately.

```bash
src/Rulidroid/run.sh --api37 --live-test --gles
src/Rulidroid/run.sh --api37 --live-test --gles --virgl
src/Rulidroid/run.sh --api37 --live-test --virgl
```

The [GLES sample](../apps/gles/GlesActivity.java) draws a shaded triangle on
a GLSurfaceView. After five warmups it times 31 draws, each with a synchronous
one-pixel readback. `RulidroidGL` reports the renderer, size, median and p95
in microseconds. These times exclude presentation and input. The test also
checks the blue triangle on the mirrored display, taps it and verifies the
orange result. Use `--live --gles --virgl` to try it interactively. The last
test above exercises Launcher3, Gallery, Settings and the keyboard.

One local run on Apple M4 with Hypervisor.framework gave the following
results in milliseconds. The GLES window measured 720 × 1244. The second
workload used the [desktop input benchmark](#measuring-input-to-draw)
with Metal and 60 taps per mode. Counter itself uses software Canvas, so
the two measurements exercise different parts of the rendering pipeline.

| Workload | SwiftShader median | VirGL median | SwiftShader p95 | VirGL p95 |
| --- | ---: | ---: | ---: | ---: |
| GLES draw and pixel read | 4.646 | 1.135 | 16.072 | 3.548 |
| Counter tap to host draw | 45.266 | 42.916 | 66.998 | 57.391 |

Timings vary between runs. Neither benchmark measures physical scanout.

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
# With a host renderer installed as described in Virtual GPU
src/Rulidroid/run.sh --api37 --live-test --chromium --virgl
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
* By default the VM provides a 2D virtio-gpu for minigbm, independently of `--gpu`.
  Snapshots preserve its queues and resources alongside guest memory. The
  [device snapshot](../../Rulidot.Host/Devices/VirtioGpuSnapshot.cs) excludes
  virgl 3D contexts.
* Live sessions start the SDK's `zygote_next` for native isolated services.
  The [guest launcher](../framework/api34/zygote.c) reserves the lowest free
  descriptor with `O_CLOEXEC` while opening the server socket. This lets
  liblog reopen its original descriptor after fork. Otherwise the log socket
  can reuse the closed listener's slot and the [child FD audit](https://android.googlesource.com/platform/system/zygote/+/refs/heads/android17-release/zygote/src/file_descriptors.rs#797)
  fails before the child can create its own epoll instance.
