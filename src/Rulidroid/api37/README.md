# Android 17 (API 37)

## Setup

Follow [Start from a checkout](../README.md#start-from-a-checkout) to run the default
desktop with the .NET 10 SDK. First launch prepares the missing images.
Use `--setup` to prepare them separately or `--check` to verify them offline. The launcher
verifies the [Android 17 image profile](../images/sdk/api37/image.sh), including
the system image digest for build 16571990. No API 34 system image is needed.
On Apple silicon set `RULIDOT_HYPERVISOR=required` to require Hypervisor.framework.
Use trusted apps and test data. SELinux is permissive.

### Hypervisor.framework on Apple silicon

Rulidroid defaults to `efficiency`. Short runs after a system call or fault
can execute in the JIT for up to 256 instructions. This keeps tight read/write
loops in the JIT and limits compilation during Android startup. Override
the limit with `RULIDOT_CPU_HVF_STRETCH` (0 disables this path).

The single-CPU Android guest can use up to 47 thread-local virtual processors.
Rulidot reserves 16 of the process's 64 slots and uses one for the shared
processor. Android fills the remaining slots early in boot. A thread with a
slot runs directly and returns via HVC. Other threads hand their runs to
the shared processor. The [Android CPU patch](../api34/efficiency.patch)
lets both sides poll for up to 20 µs before sleeping on these handovers. This trades
some host CPU time for fewer semaphore waits on page faults and Binder calls.
Set `RULIDOT_CPU_HVF_SPIN_US=0` for immediate sleep on handover.

The [Android counter patch](../api34/counter.patch) handles a trapped
`MRS CNTVCT_EL0` at EL1, the virtual CPU's exception handler. It converts
the host counter to nanoseconds, applies the guest clock's current offset
and resumes the same time slice. Restoring a snapshot updates this offset.
Rulidroid checks the conversion against .NET's `Stopwatch` at startup.
If that check fails, a virtual processor cannot use the host timebase, or
the counter tracks execution time, the CPU engine handles the read as before.

To compare with the previous default, repeat the
[IPC benchmark](#measuring-binder-round-trips) with
`RULIDOT_HYPERVISOR_MODE=latency` and leave the two tuning variables unset.
The defaults of the regular Rulidot CLI and other host platforms are unchanged.

On one Apple M4, a diagnostic run with the original efficiency settings
handed over 11.8 million of 12.1 million virtual processor runs before the
display connected. The engine slept on 99.97% of handovers. With the new
settings it slept on 0.78%. This matters especially during boot, when page
faults in the virtual machine outnumber system calls.

## Rebuilding the guest

Only guest developers need Bash, JDK 17 or 21, Zig 0.13.0, zip, gzip and Android
SDK tools. Set `JAVA_HOME` and `ANDROID_HOME` and put the tools on PATH.
The demos compile against the public API 23 jar. The storage and media
instrumentation APKs target API 37.

```bash
export BUILD_TOOLS=35.0.1
sdkmanager "platforms;android-23" "build-tools;$BUILD_TOOLS" "platform-tools"
src/Rulidroid/build.sh
src/Rulidroid/run.sh --api37 --live
```

The builder defaults to Android 17. The explicit `run.sh --api37` wrapper uses
`artifacts/android/api37/demo/` when present. Set `RULIDOT_ANDROID_DEMO_DIR`
to that directory for the equivalent developer run via `dotnet run`. Otherwise
the .NET launcher uses the files shipped in this checkout. Keep each directory
dedicated to guest files. The guest can read its entire contents.

To update the tracked ARM64 helpers, DEX files, test APKs and kernel configuration
run `src/Rulidroid/build.sh --api37 --prebuilt` and review the updated
[SHA-256 manifest](prebuilt/SHA256SUMS). This also builds the network helper
using pinned System API stubs. It excludes third-party APKs and signing keys.
Keep the local debug signing keys under `artifacts/android/signing/` for updates.
A build signed with different keys needs a fresh test profile. Use temporary
storage when testing a different build against an existing installation.

## Live desktop

Launcher3 uses round adaptive icons on Home and in the app drawer. Each cold
boot applies the `android_icon_mask` path from [target.properties](target.properties)
through Android's overlay service. Resume keeps the shape from the snapshot.

* Use `--live --counter` to install and interact with the example app. Drag a
  standalone APK onto the desktop to install it for user 0.
* Append `--persist` for a fresh Android 17 user disk at
  `artifacts/android/api37/userdata/android17.img`. Never reuse an Android 14
  user disk or memory snapshot. Automated tests use disposable disks.
* Append `--adb` to enable the authenticated, localhost-only [ADB bridge](../api34/README.md#android-debug-bridge).
* The default desktop is offline. The packaged guest supports `--network`,
  `--https`, `--webview` and `--chromium` without rebuilding. The
  [first-run chooser](../README.md#webview-and-chromium) installs the selected
  Chromium components independently of the demo to launch.

```bash
dotnet run --project src/Rulidroid -c Release -- --https
dotnet run --project src/Rulidroid -c Release -- --webview
dotnet run --project src/Rulidroid -c Release -- --chromium
```

Use `--setup --chromium` to prepare both SystemWebView and the standalone browser.
Use `--network` with the packaged guest for a connected launcher.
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

## App storage

Apps can use `getExternalFilesDir()`, `getExternalCacheDir()` and MediaStore.
The Android 17 desktop mounts user 0's emulated volume at `/storage/emulated/0`.
Android's own vold and MediaProvider services manage the FUSE mount. With
`--adb`, the shell and Android apps see the same volume through `/sdcard`.
Apps still need the appropriate Android access to each file.
Apps can request a document with `ACTION_OPEN_DOCUMENT`. Click a file once
to return its content URI to the calling app. The display client sends a
finger contact so DocumentsUI can recognize the tap.

To try a file in the Android picker, connect ADB and replace `$device` with
the printed endpoint. The guest stores its own copy of the file.

```sh
adb -s "$device" push README.md /sdcard/Download/readme.txt
adb -s "$device" shell am start -a android.intent.action.VIEW_DOWNLOADS
```

The default session uses a fresh ext4 data disk in memory. This supports the
project IDs vold sets on app directories. Memory use grows as the guest writes
data. Closing the window discards that disk. Use `--persist` or `--snapshot`
to keep downloads and app files. Old ADB transfers on a persistent disk remain
at `/data/local/adb-storage`. Copy files you want to share to `/sdcard/Download`.

## Media APIs

The Android 17 desktop starts `media.extractor`, `media.player` and the SDK's
software Codec2 service even with `--no-webview`. Apps can use
`MediaExtractor`, `MediaMetadataRetriever`, `MediaCodec` and `MediaPlayer` offline.
The codecs run on the guest CPU.

The [platform script](../framework/api37/platform.sh) mounts the image's
`com.android.media.swcodec` APEX and uses its linker configuration. The
Goldfish store stays hidden because it requires the Android Emulator transport.
The bundled kernel has no system DMA heap. The [buffer adapter](../framework/api37/codec-buffers.cpp)
exports fixed-size memfd storage through the guest's `/dev/udmabuf` for
ordinary Codec2 linear buffers. It depends on the pinned arm64 allocator ABI
and the kernel's 4 KiB pages. Review both when updating the image or kernel.

### Speaker output

The [primary audio adapter](../framework/api37/audio-primary.c) sends Android's
48 kHz stereo PCM mix to the bundled kernel's `/dev/dsp`. [Rulidot.Audio](../../../docs/sound.md)
plays it through the host's default output. The VM has no microphone input.
Use `RULIDOT_AUDIO=none` for silent playback. A snapshot saved before audio
support keeps its original devices. Cold boot once with `--persist` to use
audio with that disk. This discards the suspended session.

On macOS, if a virtual output device stalls, select a Core Audio output
UID for this process. For example, on a Mac with built-in speakers, run
the following without changing the system default or volume.

```sh
RULIDOT_AUDIO_OUTPUT_UID=BuiltInSpeakerDevice dotnet run --project src/Rulidroid -c Release
```

## Host composition and resume

```bash
dotnet run --project src/Rulidroid -c Release -- --chromium --gpu --snapshot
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

Run `dotnet run --project src/Rulidroid -c Release -- --live-test` to test the
packaged desktop with headless Avalonia. The .NET launcher also accepts the
boot probes below. For a locally rebuilt guest, use the shell wrapper. Captures go to `artifacts/android/api37/screenshots/`. After the builds
above, run the following from the repository root.

```bash
for stage in binder zygote system-server boot; do
    src/Rulidroid/run.sh --api37 "--$stage" || exit 1
done
src/Rulidroid/run.sh --api37 --live-test
src/Rulidroid/run.sh --api37 --live-test --counter --persist
src/Rulidroid/run.sh --api37 --live-test --drop-apk --persist
src/Rulidroid/run.sh --api37 --live-test --adb
src/Rulidroid/run.sh --api37 --live-test --adb --persist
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

The ADB test installs a [storage test APK](../apps/storage/StorageTest.java)
without storage permissions on a disposable guest. It checks the mounted
volume, app files, cache and a published MediaStore download. ADB reads the
same download. With `--persist` or `--snapshot`, a second run verifies the
original contents after a cold boot or resume.

The same test runs a [media test APK](../apps/media/MediaTest.java). It reads
the first PCM sample and duration from a WAV file, waits for
`MediaPlayer` to complete playback, verifies every decoded G.711 μ-law
sample and checks the dimensions and color of a decoded VP8 frame.
The headless test checks the 500 Hz tone on both channels at the host
sound card without playing it through physical speakers.
It repeats these checks on the installed APK after a cold boot or resume.

The Chromium test checks that Android starts a native isolated renderer service.
It opens IANA over HTTPS, edits the address bar with the IME and clipboard,
follows a link, scrolls and navigates back.

### Measuring Binder round trips

The optional [IPC benchmark](../apps/ipc/IpcTest.java) runs on Rulidroid and
on an Android emulator with the same system image. It needs the JDK and Android
SDK tools listed above to build. Normal launches do not install it.

```bash
BUILD_TOOLS=35.0.1 bash src/Rulidroid/apps/build.sh ipc --api37
RULIDOT_ANDROID_BENCHMARK=1 RULIDOT_HYPERVISOR=required RULIDOT_AUDIO=none \
  dotnet run --project src/Rulidroid -c Release -- --adb --no-webview
```

On Apple silicon this requires Hypervisor.framework. In another terminal
set `serial` to the printed `127.0.0.1:port` and run `adb connect "$serial"`.
For an existing Android emulator use its serial from `adb devices` directly.
Use a fresh disposable profile for each run. Wait a few seconds for the
desktop to settle after connecting.

On macOS use the same `RULIDOT_ANDROID_BENCHMARK=1` setting for every
desktop run in a comparison, including the Settings measurements below.
An ADB tap reaches Android without activating the desktop window.
[App Nap](https://developer.apple.com/library/archive/documentation/Performance/Conceptual/power_efficiency_guidelines_osx/AppNap.html)
can reduce the host process's priority during these unattended runs.
Benchmark mode declares a user-initiated activity for the guest session
and [allows idle system sleep](https://developer.apple.com/documentation/foundation/processinfo/activityoptions/userinitiatedallowingidlesystemsleep).
Close the window after measuring. Ordinary launches, including `--adb`
alone, leave macOS power management unchanged. The setting does not
select a CPU core, fix its clock rate or change the hypervisor mode.

```bash
adb -s "$serial" install -r artifacts/android/api37/demo/api37/ipc.apk
adb -s "$serial" shell 'sleep 4
  for i in 1 2 3; do am instrument -w org.rulidot.ipc/.IpcTest; done
  sleep 3
  am start -W -a android.settings.SETTINGS
  sleep 4
  for i in 1 2 3; do
    am start -W -a android.settings.DEVICE_INFO_SETTINGS
    sleep 2
    input keyevent BACK
    sleep 4
  done'
```

Check for `INSTRUMENTATION_CODE: -1` each time. After 30 warmups per operation,
`echo` verifies 500 synchronous transactions with a service in a separate
process. `missing` measures 200 unsuccessful lookups of an unregistered
authority through ContentResolver, including the framework work. Both report
mean, p50 and p95 in whole microseconds on the guest's monotonic clock.

For changes to the clock itself, repeat with two timestamps per batch.
Each result is the median of 11 batch averages in nanoseconds per call.
Every transaction still checks its reply.

```bash
adb -s "$serial" shell 'am instrument -w -e batch true org.rulidot.ipc/.IpcTest'
```

For a short syscall loop, run the following after the IPC and Settings tests.
Discard the first sample and take the median time of the next five.

```bash
adb -s "$serial" shell 'for i in 0 1 2 3 4 5; do dd if=/dev/zero of=/dev/null bs=512 count=100000; done'
```

One pair of clean boots on the same Apple M4 at `8507b4a`, before the
change to data page prefetching below, gave these results. Display
time runs from process start until the display connects, sampled at
one-second intervals. The IPC columns use the median of three p50s. Small
differences can vary from run to run. These timings do not measure power use.

| Mode | Display | Read/write loop | Echo | Missing authority | Device info (direct) |
| --- | ---: | ---: | ---: | ---: | ---: |
| latency | 32 s | 47 ms | 31 µs | 234 µs | 597 ms |
| efficiency (Android defaults) | 32 s | 29 ms | 32 µs | 270 µs | 593 ms |

On Apple silicon the [Android CPU patch](../api34/shadow.patch) maps
isolated data pages on demand. When the next data miss is one page ahead,
it fills the rest of the aligned 16-page group where permissions allow.
A miss at the start of the next group continues the sequence. Switching
address spaces resets this prediction. Each retained mapping is checked
against the guest page tables on return. The process's shadow mappings
are discarded on the next switch after 131,072 successful checks.
This reduces the number of speculative pages checked on every Binder round trip.

In a separate comparison on the M4, both versions ran in `efficiency` mode.
Each had two fresh boots with three IPC sets per boot. The table shows
the median of the six values for each percentile. Every echo checked the
reply from the remote service. The read/write loop took 29 ms in both cases.

| Data page prefetch | Echo p50 | Echo p95 | Missing authority p50 | Missing authority p95 |
| --- | ---: | ---: | ---: | ---: |
| Every data miss (`8507b4a`) | 30.5 µs | 72.5 µs | 244 µs | 501 µs |
| Sequential misses | 22 µs | 49.5 µs | 212.5 µs | 336.5 µs |

The next comparison kept sequential prefetching and `efficiency` on the M4.
It used the same APK on three fresh boots per version, with three sets per
boot. Each cell is the median of the nine per-set percentiles.

| Clock read | Echo p50 | Echo p95 | Missing authority p50 | Missing authority p95 |
| --- | ---: | ---: | ---: | ---: |
| CPU engine (`cbadefa`) | 22 µs | 51 µs | 210 µs | 373 µs |
| Virtual CPU at EL1 | 21 µs | 57 µs | 193 µs | 338 µs |

For 32 consecutive clock reads followed by a system call, the number of
virtual CPU entries fell from 33 to one. The median time for this sequence
fell from 28.4 to 2.0 µs. The effect on IPC was smaller. Echo p95 increased
and the batch test across two boots per version showed no consistent echo
speedup (25.6 to 25.9 µs per call). The corresponding batch averages for a
missing authority fell from 232.4 to 207.7 µs. The read/write loop took
29 ms in both versions.

In a separate diagnostic build, 16 test intervals on one boot alternated
between the two clock paths in balanced pairs. During runs of at least 12
switches between the same two address spaces, virtual CPU entries per
switch fell from 4.53 to 2.87 (median of the interval means). All eight
pairs showed fewer entries. Batch echo time improved in only three pairs
and batch lookup time also varied. These counts include other tasks that
alternate between two address spaces. The diagnostic switch and counters
are absent from the bundled assembly.

### Checking page table changes on return

The kernel can change an inactive process's mappings without sending the
current CPU a flush. On Apple silicon with one guest CPU, Rulidroid saves
the exact Sv48 entries behind each shadow mapping, including read-ahead.
On return it checks the root, the guest memory range and the shared parent
entries before reading the saved leaf locations. Each unchanged leaf entry
avoids a new page table walk. Each changed entry goes through the usual
address and permission checks, including instruction cache handling when
executable code moves. A range flush removes the affected records.

The first return, a different parent, a missing table or an incomplete
record requires a full check. Tracking is bounded to 16,384 page entries
and the same limit for parent entries per address space. Larger sets use
full checks until the shadow is cleared. Multiple guest CPUs also use full
checks because another CPU can modify the tables during inspection.

On an Apple M4, each version ran three IPC sets on each of two fresh
Android 17 boots in `efficiency` mode. The same IPC APK verified every
reply. Values are medians of the six per-set percentiles.

| Recheck | Echo p50 | Echo p95 | Missing authority p50 | Missing authority p95 |
| --- | ---: | ---: | ---: | ---: |
| Full walk (`7f57b6a`) | 22 µs | 56.5 µs | 183.5 µs | 364 µs |
| Compare entries first | 14 µs | 43.5 µs | 117.5 µs | 305 µs |

Timing 500 echoes together gave 26.3 and 19.0 µs per call, respectively.
Direct launches of device information showed no corresponding speedup
(538 and 572.5 ms). The short read/write loop took 31 and 31.5 ms.

A separate diagnostic build switched between both paths on one boot in
eight balanced pairs. During runs of at least 12 alternating address space
switches, the median of the interval means fell from 319.6 to 0.83 full
page walks per switch. The shadow switch itself, including comparisons,
took 4.43 and 0.77 µs respectively. The new path reduced switch time and
echo p50 in all eight pairs. Other tasks can contribute to these intervals.

### Timing About emulated device

The commands above open `Settings$MyDeviceInfoActivity` directly. Record its
`TotalTime` in milliseconds separately from the IPC timings. For the normal
UI path, open Settings from Launcher3, scroll to **About emulated device**
and tap it. Check the corresponding `ActivityTaskManager Displayed` line in
the Rulidroid console. The list opens `.SubSettings`, which hosts multiple
screens. Confirm the title or look for `MyDeviceInfoFragment` in logcat.
Both timings cover Android's launch through first draw. They exclude
scrolling to the item and presentation on the host display.

Keep results from different sessions separate. On one Apple M4 the median
direct launch time was 5.08 seconds over six runs with `4415ddb`. In a later
session with the same build, five taps took 501–674 ms and four direct
launches took 573–624 ms.
The cause of the session-to-session difference is unknown. Record the
individual times and compare both paths in the same guest.

In a separate repeat of the automated sequence, the median of three `echo`
p50s fell from 220 µs with `f1d1397` to 31 µs with `4415ddb`. Median direct
launch time was 751 ms and 797 ms respectively. Faster IPC alone does not
predict the time to display this screen.

#### Splitting a Settings launch into phases

Use a disposable guest for this test. The example clears its log buffers.
Open Settings first and wait for the list to settle. Capture one new
activity per file pair, before pressing Back. For the UI path, replace
the `am start` line with a tap on the visible list item. Allow the new
screen to settle before collecting logs, especially on slower boots.

```bash
adb -s "$serial" logcat -b events -b main -b system -c
adb -s "$serial" shell am start -W -a android.settings.DEVICE_INFO_SETTINGS
sleep 2
adb -s "$serial" logcat -b events -b main -b system -v monotonic -v usec -d > about.log
adb -s "$serial" shell dumpsys gfxinfo com.android.settings framestats > about.gfx
python3 src/Rulidroid/tests/settings_launch.py about.log > about.csv
```

The optional Python 3 script accepts multiple log paths. It matches the
activity token and window, including the first HWUI frame even when its
flags exclude it from jank statistics. Check the `fragment` column for
`MyDeviceInfoFragment`. The ten intervals from `to_restart_ms` through
`to_launch_event_ms` add up to `observed_ms`, the log timestamps from
`wm_create_activity` to `wm_activity_launch_time`. Android reports its own
duration in `android_ms`. The estimated start of `performCreate` uses the
integer duration in `wm_on_create_called`. Optional input, focus, fragment
and second-frame measurements can overlap these intervals. Missing
landmarks leave empty cells. Focus indicates delivery of a window focus
event to the app. It does not measure when a subsequent tap is handled.

To check which window drew first, keep the Settings homepage in the
framestats dump. `frame_interval_ms` gives the nominal period of the
first target frame. A negative `intended_vsync_from_create_end_ms` means
the target vsync preceded the end of `performCreate`. The actual draw
can start much later. `homepage_minus_target_draw_ms` compares the two
`DrawStart` timestamps. Negative values indicate the homepage drew first.
This column stays empty unless exactly one homepage frame matches both
`FrameTimelineVsyncId` and `IntendedVsync`. Compare these values with
`theme_second_traversal` to identify repeated work on the second frame.

On an Apple M4 at `0d6bc90` in efficiency mode, eight taps on one boot and
six on a second boot gave median Android launch times of 394 and 382 ms.
Across the 14 taps, the mean log interval was 395 ms. Activity creation
(`performCreate`) took 157 ms and the first traversal up to `DrawStart`
took 96 ms on average. Only 9 ms elapsed from there to `FrameCompleted`.
The second traversal had already begun at the launch event on every tap.
Its median duration was 129 ms. The main thread logged 475–478 failed
Setup Wizard theme lookups before the first frame completed and another
48 during the second traversal. The counts alone do not give IPC time.

In a separate M4 experiment at `dc2f149`, a diagnostic build alternated
the macOS activity off, on, off and on in a single boot. The four median
launch times for taps on About emulated device were 3,138, 406, 2,517 and
371 ms (3, 5, 3 and 3 taps). Host CPU time accrued in the background QoS
class with the activity off and in utility with it on. The guest used
`efficiency` throughout. This isolates a source of variation in unattended
measurements. It does not predict a speedup for an active window.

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

* The desktop uses display 0. The guest hides the SDK's MultiDisplayProvider
  during package scanning. Otherwise it continually retries an unavailable
  secondary display pipe and fills logcat with errors.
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
