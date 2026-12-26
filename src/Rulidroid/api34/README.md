# Android 14 on Rulidroid

On Linux x64, the Android 14 ARM64 system image can run the [Canvas demo](../AndroidDemo.java) and [Binder test](../BinderDemo.java) under its own ART and `app_process64`. The headless probes also start Zygote, system_server and Binder services. With an extra software graphics driver image, the framework test queries PackageManager, checks WindowManager and captures two Android surfaces through SurfaceFlinger. The app probes run the preinstalled SystemUI, PermissionController and Settings APKs. The guest stops after verification. The offline boot probes can reach the unlocked primary user and bring Launcher3 to the foreground. The [live desktop](#live-desktop) mirrors that display to Avalonia and feeds touches and key presses back to Android. The [Counter sample](#install-a-test-apk) exercises the Android package installer with a locally built APK.

![Rendered Android 14 window](../../../docs/images/android14-canvas.png)

## Run

Use Bash, .NET 10 SDK and a trusted Android SDK image. The tested **default** image is [arm64-v8a-34_r04.zip](https://dl.google.com/android/repository/sys-img/android/arm64-v8a-34_r04.zip), build 11228894. Obtain it under the Android SDK terms. The script uses [the pinned image layout](../images/sdk/api34/image.sh) to check the SHA-256 of the extracted `system.img` because it uses the positions of the linear extents in this specific super partition. Other API 34 images may have different layouts.

From the root of this checkout, set `ANDROID_HOME` and install the image.

```bash
sdkmanager "system-images;android-34;default;arm64-v8a"
```

Alternatively set `RULIDOT_ANDROID_IMAGE_DIR` to the absolute directory containing the extracted `system.img`. Use a dedicated directory. The guest has read-only access to all files there and in `artifacts/android/demo`. Unset any override pointing to API 23.

For a checkout with the prebuilt guest, the following layout also works without
environment variables. Extract only the two images to these directories. See
[graphics files](#capture-the-android-14-display) for the exact vendor archive.
Explicit image directory settings take precedence over these paths. The SDK
under `ANDROID_HOME` is the fallback for the system image.

```text
artifacts/android/arm64-v8a/system.img
artifacts/android/waydroid/vendor.img
artifacts/android/demo/
```

If the bundle predates the [read-only APEX service](#read-only-apex-service),
run `src/Rulidroid/build.sh --apex` once with the build tools below. This also
refreshes the shell scripts. For later changes to shell scripts alone, use
`--scripts` without a toolchain. Use [`--keyboard`](#keyboard-and-clipboard)
to add host IME support.

```bash
src/Rulidroid/build.sh --scripts
src/Rulidroid/run.sh --api34 --live-test --counter
src/Rulidroid/run.sh --api34 --live-test
```

The [Android kernel](../../../kernel/android/) and its matching saved CPU are in the checkout.
No Linux build is needed. Leave `RULIDOT_KERNEL` unset to use this verified pair. You only need
the guest files in `artifacts/android/demo`. Extract them from the matching test bundle or build
them using JDK 17 or 21 and Zig 0.13.0. For offline modes use a Linux or macOS JDK with JNI headers.
Set `JNI_INCLUDE_DIR` to its `include` directory if it is outside `JAVA_HOME`.
The shared guest code targets API 23 at compile time so the same DEX works on both images.
The keyboard APK build also uses `keytool` and `zip`.

```bash
sdkmanager "platforms;android-23" "build-tools;30.0.3"
src/Rulidroid/build.sh --api34
```

Only for changes to Linux itself, install the [kernel prerequisites](../../../kernel/SOURCE.md) and run
`eng/build-kernel.sh --binder`. To refresh the saved assembly after changing the kernel,
CPU or Rulidot.Runtime, use GNU patch or macOS patch and run the commands below.
The script takes the .NET 10 runtime for the saved assembly even if a newer runtime is installed.
It uses a local kernel in `artifacts/android/kernel/` if present. Otherwise it copies the checked-in Wasm.
The [shadow mapping patch](shadow.patch) applies only to the Android CPU's
Hypervisor.framework path. It limits repeated page-table walks during Binder
calls by mapping isolated data pages on demand and looking ahead for sequential
reads. With one guest CPU, it checks the saved Sv48 entries on return to an
address space and resolves changed pages again. A change to an upper-level
table or an incomplete record triggers a full check.
The [efficiency patch](efficiency.patch) lets the shared
processor wait briefly for another run when all thread-local processors
are in use. The [counter patch](counter.patch) handles Android clock reads
inside the virtual CPU on compatible Apple silicon hosts. On Windows on Arm
with the Windows Hypervisor Platform it handles them in the machine's code at
EL1, for a guest with one CPU. A read used to leave the machine for the
engine, and a quarter of all such ways out during an Android 17 boot were
clock reads. On a Snapdragon X Elite in `efficiency` mode, where each one is an
exit of 25 µs or more, the boot went from 40.5 s to 34 s with half as many
exits. `latency` mode took 14.1 s either way. The machine cannot ask the
hypervisor how its counter relates to the host's clock, so the host compares
the two around calls. What the guest reads is never behind the kernel's clock.
It can be ahead by the time a return from the machine takes. Compared with the
host's clock once a call had returned, it was not ahead in `latency` mode. In
`efficiency` mode one read in forty was ahead, by 0.1 µs as a rule and by 4 to
6 µs at the most.
Two patches are for generated code on x64, above all in a virtual machine
(Windows Hypervisor Platform or KVM), where each way out of it is an exit.
The [CRC patch](crc32.patch) translates CRC32 and CRC32C, which Android runs
all the time, instead of leaving them to the interpreter. The
[address space patch](spaces.patch) keeps the virtual machine's page tables for
up to 64 address spaces. When a process gets the CPU back, each of its
mapped pages is checked against the guest page tables. Every 16 turns of a
process the pages that it did not use in them are counted. Such a page is
unmapped the fourth time in a row, or the first time if it was mapped only
because it lies near a page that was used. Set `RULIDOT_CPU_WHP_SPACES` or
`RULIDOT_CPU_KVM_SPACES` for another number of address spaces (0 starts every
turn with nothing mapped, as before).
The [Android 17 IPC benchmark](../api37/README.md#measuring-binder-round-trips)
exercises both a direct transaction and a framework lookup.

```bash
src/Rulidroid/api34/kernel.sh
export RULIDOT_KERNEL="$PWD/artifacts/android/kernel/unkernel.wasm"
```

After running `kernel.sh`, test the generated Android CPU copy on Apple silicon
from the checkout root. The default test project still uses `kernel/cpu`.

```bash
dotnet run --project tests/Rulidot.GuestCpu.Test -c Release -p:RulidotTestAndroidCpu=true -- -class Rulidot.GuestCpu.Test.UnchangedTests
```

On an x64 host with the Windows Hypervisor Platform or KVM, test tagged
addresses, CRCs, address spaces and generated code in the virtual machine instead.

```bash
dotnet run --project tests/Rulidot.GuestCpu.Test -c Release -p:RulidotTestAndroidCpu=true -- -class Rulidot.GuestCpu.Test.TaggedAddressTests -class Rulidot.GuestCpu.Test.CrcTests -class Rulidot.GuestCpu.Test.MachineAddressSpaceTests -class Rulidot.GuestCpu.Test.KernelContractTests -class Rulidot.GuestCpu.Test.HypervisorTests
```

On Windows on Arm with the Windows Hypervisor Platform, test tagged addresses on
the TLB and in the virtual machine that runs the guest's code unchanged.

```bash
dotnet run --project tests/Rulidot.GuestCpu.Test -c Release -p:RulidotTestAndroidCpu=true -- -class Rulidot.GuestCpu.Test.TaggedAddressTests -class Rulidot.GuestCpu.Test.UnchangedTests
```

That machine's code at EL1 is assembled ahead of time. [tbi.patch](tbi.patch)
and [counter.patch](counter.patch) each change its source (`Arm64Shim.asm`) and
the code made of it (`Arm64Shim.g.cs`) alike, and `kernel.sh` applies both on
any host. After changing the source, make the code again on Windows with the
MSVC ARM64 build tools and put both differences into the patch that the change
belongs to.

```powershell
pwsh eng/gen-arm64-shim.ps1 artifacts/android/api34-cpu
```

Run one command at a time. The last command opens the interactive desktop. The desktop fetches the Debian image on first use and enables guest networking. The service tests use the base initramfs with networking disabled.

```bash
demo=src/Rulidroid/run.sh
"$demo" --api34 --binder
"$demo" --api34 --zygote
"$demo" --api34 --system-server
"$demo" --api34 --test
"$demo" --api34
```

| Mode | What a pass establishes |
| --- | --- |
| `--binder` | Verify the kernel-supplied sender label on /dev/hwbinder. Two Java processes use the image's `servicemanager` to register and look up an echo service, check both PIDs and an integer reply, transfer a pipe FD and receive a Binder death notification. |
| `--zygote` | The actual Zygote command socket returns `arm64-v8a` and the PID of the child started by the probe. Preloading is lazy. |
| `--system-server` | Zygote forks system_server. The test checks its identity, acknowledged startup properties and ownership of the compatibility, activity task, power and lights services. It stops before display initialization. |
| `--framework` | With the extra image below, the same checks extend to activity, display, package, input, window and device policy services. The test also checks for vold and storaged. The test queries installed APK paths and verifies the composed display. |
| `--offline` | Extends the framework test past the wait for netd. Checks the owners of network, notification, audio and launcher services, queries the real ConnectivityService and finds Launcher3 among the home activities. |
| `--apps` | Verifies the running APK services and the SystemUI window during startup, and captures a diagnostic screen. |
| `--settings` | Launches the Android Settings app and captures its foreground activity. |
| `--boot` | Check boot phase 1000, system_server’s boot property, unlocked user 0, live WindowManager and enabled input dispatch. |
| `--boot-trace` | Start the emulator GNSS service and check Android boot, user unlock and the foreground home activity. |
| `--live` | Open an Avalonia window on the Android display. |
| `--live --adb` | Enable authenticated ADB on host loopback. |
| `--live-test --adb --snapshot` | Install and control Counter with ADB, suspend, reconnect and check its state and a transferred file. |
| `--live --gpu` | Use experimental host composition for compatible Android display layers. |
| `--live --persist` | Boot Launcher3 with a saved user data disk. Append `--persist` last to use this disk with any live app. |
| `--live --snapshot` | Resume the last suspended VM or boot with the saved user disk. Save memory on normal window close. |
| `--live-test --snapshot` | Suspend inside Settings, resume in a second VM and return to Home. |
| `--live-test --counter --persist` | Start two VMs on an isolated test disk and check that Counter remembers the first click. |
| `--live-test --drop-apk --persist` | Drop an APK, place its launcher icon on Home and open it from there after a reboot. |
| `--live-test` | Check Launcher3, Gallery, Home, the app drawer, Settings, Back and keyboard input in Avalonia Headless. |
| `--live --network` | Start Launcher3 with the VM's Ethernet link as Android's default IPv4 network. |
| `--live --https` | Install a signed APK, query ConnectivityManager and fetch a public page over HTTPS. |
| `--live-test --https` | Check Android network validation, callbacks and two HTTPS requests from the installed app. |
| `--live --chromium` | Install Chromium and open IANA's Example Domains page in a browser tab. |
| `--live-test --chromium` | Edit Unicode text, check clipboard shortcuts, navigate by URL and link, scroll and go back. |
| `--live --webview` | Use the pinned Chromium provider in a sample APK and open IANA's Example Domains page over HTTPS. |
| `--live-test --webview` | Tap a link, scroll the linked page, go back and reload the original page. |
| `--test` | Headless Avalonia checks the reported API, title, size, day pixel, click, night pixel and clean exit. Frames are in `artifacts/android/screenshots/`. |
| Interactive | The Android Canvas draws a landscape, text and framework icon. Click the switch to alternate between day and night. |

## Live desktop

<img src="../../../docs/images/android14-live.png" width="360" alt="Android 14 app drawer in the Avalonia window after a swipe">

Set the SDK and Waydroid paths as in [Capture the Android 14 display](#capture-the-android-14-display).
With the guest files prepared, run one of the following from the repository root.

```bash
src/Rulidroid/run.sh --api34 --live
src/Rulidroid/run.sh --api34 --live-test
```

Use the explicit `--api34` prefix for this image. The default is Android 17. See [Changing the Android target](../README.md#changing-the-android-target)
for the shared and version-specific code.

On Apple silicon, the live desktop uses the signed .NET apphost and defaults to
`RULIDOT_HYPERVISOR=auto` with the bundled kernel. Check the `Guest CPU` line for
`Hypervisor.framework`. Use `RULIDOT_HYPERVISOR=required` to fail if unavailable,
or `off` for software execution. When overriding `RULIDOT_KERNEL`, enable the
hypervisor only if that kernel's CPU supports tagged addresses on this host.
The guest still uses software rendering at 720 × 1280. Apple silicon hosts
can present the resulting frames with [shared Metal textures](#desktop-rendering-and-latency).
Add [`--gpu`](#host-gpu-layer-composition) to move part of the display composition to the host.

For timing, compare `Live event` and `Live display` lines from fresh runs of the
same test. They use one host stopwatch, starting before the window opens and
excluding host builds and image verification. The test samples the rendered
window every 100 ms. The interval between returning home and detecting the
drawer includes a 1.5 s pause before the drag and 1.2 s for Launcher3 to settle
after each swipe. The Back check follows a five-second pause in Settings.

The desktop boots the SDK in a fresh 3072 MiB VM with permissive SELinux.
By default networking is off and user data is temporary. Do not use personal data
or credentials. It may take several minutes for the first frame on a software CPU.
Startup times out after eight minutes. No Debian image or external display server
is needed in the guest.

* Click to tap and hold the left mouse button to drag. The guest accepts a single touch.
  The window preserves the 720 × 1280 aspect ratio when resized. Clicks on the margins are ignored.
* Right-click or Escape goes back. Home and F3 request the home screen and recent apps.
  The bottom bar sends those same keys. Use a mouse wheel or trackpad to scroll
  in apps that handle Android mouse scroll events.
* The headless test drives the same window using Avalonia mouse and key events.
  It looks for the launcher's icons, clicks Gallery, checks for its splash screen and
  the activity start event, presses Home and requires a new HOME activity event.
  A drag then opens the app drawer. If Launcher3 returns to the workspace after
  showing the drawer, the test records `workspace-returned` and swipes once more.
  The test clicks Settings, checks its foreground
  UI and sends Back with the right mouse button. When the keyboard APK is
  installed, it enters English and Japanese text in Launcher3's app search
  and checks the selection with Ctrl+A and Ctrl+C. It never responds to permission dialogs.
  Rendered windows are saved under
  `artifacts/android/screenshots/live-test.XXXXXX/`.

[LiveDisplay.java](../common/LiveDisplay.java) runs under Android's app_process. A non-secure SurfaceControl
virtual display mirrors the default layer stack into an ImageReader. It copies the latest RGBA
image to a single file in guest tmpfs, handling row padding. The [host](../AndroidSession.cs)
pins that file with kwshm. A message on stdout tells Avalonia to copy the frame, then
the host sends a credit on stdin so the guest can reuse the frame. This avoids launching
screencap or encoding PNGs in the display loop. Touch, wheel and hardware key
events go through InputManagerGlobal.
The [platform adapter](../framework/api34/DisplayPlatform.java) uses private APIs of this exact SDK build. The Canvas demo still uses Wayland.

The boot probes and live mode enable Android's USB host service with the SDK example
USB HAL and an empty bus. No host device is connected. This allows Settings to query
the port list after unlocking. The live session alone also finishes the two emulator
setup settings of the initial user after Android reports boot completion and unlock.
The SDK setup APK would normally do this. WindowManager ignores Home until that
step. The guest starts without a lock screen and uses a 30-minute screen timeout.
Press F2 to wake it after inactivity. While asleep the display client ignores
ordinary keys and text so they cannot delay the wake command. The live session
uses Android's default animation scales and preserves any saved settings.

### Android Debug Bridge

Install [SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools)
and put `adb` on your PATH. For an older guest bundle run `build.sh --adb` once
with Zig on your PATH. A full guest build already includes these helpers.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --adb
"$rulidroid/run.sh" --api34 --live --adb
```

Wait for the terminal to print `Android ADB: adb connect ...`. The window title
also shows the endpoint. From another terminal in this checkout, try the following
with the [Counter APK](#install-a-test-apk) built locally.

```bash
device=127.0.0.1:5555
adb connect "$device"
adb devices -l
adb -s "$device" shell id
adb -s "$device" install -r artifacts/android/demo/api34/counter.apk
adb -s "$device" shell am start -W -n org.rulidot.counter/.CounterActivity
adb -s "$device" shell input tap 360 1030
adb -s "$device" logcat -d -s ActivityTaskManager
adb -s "$device" push README.md /sdcard/readme.txt
adb -s "$device" pull /sdcard/readme.txt artifacts/android/readme-copy.txt
adb disconnect "$device"
```

* The host binds only to IPv4 loopback. Set `RULIDOT_ANDROID_ADB_PORT` to a
  different port if 5555 is busy, or to `0` to pick a free one. The host forwards
  connections over vsock to the SDK's `adbd`. Neither guest Ethernet nor USB
  is required. Combine with `--live --network --adb` for Internet access.
* On first use the launcher can run `adb start-server` to provision the normal
  SDK key. It looks for the client under `ANDROID_HOME`, in
  `artifacts/android/sdk/platform-tools`, then on PATH. Set `RULIDOT_ADB` to
  override the executable. The launcher preauthorizes one public key from
  `$ANDROID_USER_HOME/adbkey.pub` (default `~/.android/adbkey.pub`).
  Set `RULIDOT_ANDROID_ADB_KEY` to select another public key used by your ADB
  server. The private key stays on the host. Android runs the shell as UID 2000.
  Only use trusted apps and test data in this permissive SELinux guest.
* [adb-init.c](../framework/api34/adb-init.c) supplies the Android init sockets for `adbd` and
  `logd`. The boot checks read startup events from `logd` while `adb logcat`
  can access the Android log buffers. For transfers use `/data/local/tmp`
  or `/sdcard`. On Android 14, the latter maps to a shell-only directory
  under `/data/local` in ADB mode. Android 17 uses
  [shared storage](../api37/README.md#app-storage) instead.
* The guest loads the IPv4 compatibility library for ADB and apps even
  without Ethernet. See the [Android 17 TCP tunnel examples](../api37/README.md#tcp-tunnels-with-adb).
* Use `--persist` to keep packages and files. To [resume](#suspend-and-resume)
  with `--snapshot`, keep the same `--adb` setting. The daemon restarts on
  resume, so reconnect using the printed endpoint. The host port and public
  key may change.

Run `"$rulidroid/run.sh" --api34 --live-test --adb --snapshot` to exercise the SDK
client on a separate test disk. Replace `--snapshot` with `--persist` to check
a cold reboot. Both tests verify the shell UID, a log message, a file round
trip, installation, launch and a tap by checking the rendered Counter UI.

### Saving user data

Append `--persist` to a live command to share one local Android user across
boots. Close the window between commands. The window title includes *Persistent*.

```bash
rulidroid=src/Rulidroid
"$rulidroid/run.sh" --api34 --live --counter --persist
"$rulidroid/run.sh" --api34 --live --persist
"$rulidroid/run.sh" --api34 --live --chromium --persist
```

The first launch creates `artifacts/android/userdata/android14.img`, a sparse
4 GiB ext4 disk for `/data`. Installed packages, app files, browser profiles and
Android settings stay on this disk. The SDK and vendor images stay read-only.
With `--persist` alone Android boots from scratch. Use the corresponding network
or browser mode each time you need its services. Omitting both `--persist` and
`--snapshot` leaves the saved disk and suspended session alone.

Close the window normally and wait for `Android user data synced` before copying
or moving the image. A lock prevents a second live session from sharing it.
To start over, move the image to a backup location while the VM is stopped.
The disk has no additional encryption. Avoid setting a screen lock, as startup
requires user 0 to unlock automatically. A forced exit can lose recent changes.

Refresh older guest scripts with `"$rulidroid/build.sh" --scripts`. Build the
[Counter APK](#install-a-test-apk) from this checkout for the persistence test.
`"$rulidroid/run.sh" --api34 --live-test --counter --persist` taps once, closes the
window, boots again, checks the restored value before sending any input and
then holds to reset. Each `--live-test --persist` invocation keeps its own
disk with the screenshots, separate from the interactive user.

### Suspend and resume

Append `--snapshot` last to keep the running Android system and foreground app
along with the [saved user disk](#saving-user-data). For example, with the
[Chromium guest](#chromium) installed, run the following from the repository root.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --scripts
"$rulidroid/run.sh" --api34 --live --chromium --snapshot
```

1. The first run boots Android. Wait for the display, then use the apps normally.
2. Close the window and wait for *Saving snapshot* to finish. The terminal prints
   `Android snapshot saved` with the size, task count and write time.
3. Repeat the same run command. The desktop reconnects to the running framework
   and reuses its framebuffer. App selection and setup only run on a cold boot.
   Existing TCP connections can break, so retry interrupted requests.

There is one suspended session per user disk. A successful start consumes it.
Force quitting or closing before the first frame can leave only the disk.
Use the same kernel, images, network mode, `--adb` and `--gpu` settings when resuming. If validation fails,
retry with the original options. To discard suspended memory and cold boot with
the same app data, run once with `--persist` alone. Do this before changing guest
files or switching modes. The next `--snapshot` run starts a new session.

Keep `android14.img`, its generation file `android14.img.kwsnap` and the memory
file `android14.img.snap` together in `artifacts/android/userdata/`. Only back
them up while stopped. Preserve modification times. A snapshot contains guest
memory in plaintext, including possible credentials. Use trusted local test
data only and allow several GiB of free space for the file and its replacement.
On the bundled kernel, snapshot mode passes `audit=0` inside this VM because
`kauditd` cannot suspend. It stops Android's low memory killer during suspension
to release its pressure monitor and restarts it on resume.

To test with a separate disk, run `"$rulidroid/run.sh" --api34 --live-test --snapshot`.
Add `--counter`, `--https`, `--webview`, `--chromium` or `--drop-apk` before
`--snapshot` to exercise that case across two VMs. The HTTPS test checks a fresh
connection from the same app process after resume. Each run saves its own disk,
snapshot and screenshots in the reported capture directory.

### Drop an APK

Start the desktop with the [saved user disk](#saving-user-data) to keep installed apps.
For an app that needs Internet access, use `--live --network --persist` instead.

```bash
src/Rulidroid/run.sh --api34 --live --persist
```

1. Wait for the Android screen. Drag one trusted, signed local `.apk` file from
   your file manager onto the window. A banner shows the result.
2. Swipe up on Home to open the app drawer. Tap the app to launch it, or press
   and hold its icon and drag it to an empty spot on Home.
3. Close the window normally. Start again with `--persist` and tap the saved
   shortcut or find the app in the drawer. Dropping the file again requests
   an update, subject to Android's signature and version checks.

This works in all live modes. Without `--persist` or `--snapshot`, installations last only
until the window closes. The host streams the file to Android's package
installer for user 0 over a separate pipe. Its containing directory is never
shared by the drop. Android handles package validation. Use single APKs
compatible with this ARM64 Android 14 image. Split bundles (`.apks`, `.xapk`)
are unsupported. Only apps with a launcher activity appear in the drawer.

With the [Counter APK](#install-a-test-apk) built, run the following test.
It uses Avalonia Headless drag events and a separate user disk. It rejects
a non-APK and a corrupt file, then drops a renamed Counter APK, pins its icon
on Home, reboots and checks the launcher intent and a tap in Counter.

```bash
src/Rulidroid/run.sh --api34 --live-test --drop-apk --persist
```

### Keyboard and clipboard

The full build and the `--https`, `--webview` and `--chromium` builds include
the keyboard. To upgrade just the input support in an existing guest bundle,
use the JDK and SDK tools listed [above](#run). This refreshes the guest scripts,
display DEX and locally signed `keyboard.apk`. The kernel and system image stay unchanged.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --keyboard
"$rulidroid/run.sh" --api34 --live
```

Click an Android text field and type with the desktop keyboard layout. With
the Japanese IME on macOS, the text being converted appears at the bottom
of the window. Confirm the conversion to send the resulting text to Android.
Enter then invokes the field's action, such as Search or Go. Tab, Backspace,
Delete and the arrow keys work as hardware keys. In Chromium use Cmd+L or
Ctrl+L to focus the address bar.

Use Cmd or Ctrl with A to select all, C to copy, X to cut and V to paste.
Copy and cut read only the current selection in an editable Android field.
The bridge skips fields marked as passwords. Paste reads plain text from
the desktop clipboard. Each transfer is limited to 16,384 UTF-16 code units.
The desktop and guest clipboards do not synchronize in the background.

The live session installs [HostKeyboard](../apps/keyboard/HostKeyboard.java) for
user 0 after unlock. This input method has no network permission or
on-screen keyboard. It accepts commands from the guest's root display process
over a local socket. The display checks the installed keyboard UID before
sending text. With an older bundle that lacks this APK, basic keys still work.

### Desktop rendering and latency

The SDK's [placeholder display](https://android.googlesource.com/device/generic/goldfish-opengl/+/refs/heads/android14-release/system/hwc3/DisplayFinder.cpp)
in `gem5` / `noop` mode runs at 30 Hz. Changing `ro.boot.qemu.vsync` has no
effect on this display. In live mode the guest now schedules the application
and SurfaceFlinger callbacks at 1 and 9 ms into the cycle. This gives the app
8 ms to supply a new buffer before composition. If the guest misses that
window it can still wait an extra cycle. Set `RULIDOT_ANDROID_TIMING=stock`
to compare with the original schedule. Refresh an older guest bundle with
`src/Rulidroid/build.sh --scripts`.

[Avalonia](https://docs.avaloniaui.net/docs/platform-specific-guides/macos)
already prefers Metal on macOS. On Apple silicon the first desktop frame
identifies the active backend. When it is Metal, [AndroidScreen](../AndroidScreen.cs)
copies the next guest frames directly into a pool of three shared Metal buffers.
Each [linear texture](https://developer.apple.com/documentation/metal/mtlbuffer/maketexture(descriptor:offset:bytesperrow:))
uses the corresponding buffer's storage. Skia samples it during presentation.
The pool waits for both the scene and Skia to release a frame before reusing
it. If all buffers are busy or texture import is unavailable, the host uses
the bitmap path. Look for `Android desktop renderer: Metal` and
`Using shared Metal textures` in the log. Android still runs ANGLE and
SwiftShader in the VM. The host does not receive guest GLES or Vulkan commands.

To compare the paths on an Apple silicon Mac, use the same window size and
leave the demo in the foreground. Each invocation opens a fresh guest, runs
five warm-up taps and 60 measured taps on Counter, then closes the window.

```bash
rulidroid=src/Rulidroid
export RULIDOT_ANDROID_BENCHMARK=1 RULIDOT_HYPERVISOR=required
RULIDOT_ANDROID_TIMING=stock RULIDOT_ANDROID_RENDERER=bitmap "$rulidroid/run.sh" --api34 --live --counter
RULIDOT_ANDROID_RENDERER=bitmap "$rulidroid/run.sh" --api34 --live --counter
RULIDOT_ANDROID_RENDERER=metal "$rulidroid/run.sh" --api34 --live --counter
RULIDOT_ANDROID_RENDERER=metal "$rulidroid/run.sh" --api34 --live --counter --gpu
RULIDOT_ANDROID_RENDERER=software "$rulidroid/run.sh" --api34 --live --counter
unset RULIDOT_ANDROID_BENCHMARK RULIDOT_HYPERVISOR
```

Both `bitmap` and `metal` request the Metal backend. The former uses the
original WriteableBitmap upload. The latter allows shared textures.
`software` requests CPU presentation. Leave the renderer unset for normal
use with platform fallbacks. The headless tests use software presentation.

[DisplayBenchmark](../DisplayBenchmark.cs) varies the intervals with a fixed seed.
It times each touch command until the number changes in the guest buffer
(`tap-to-buffer`) and until Avalonia draws that image (`tap-to-draw`).
`host-copy+draw` sums the elapsed time spent copying and issuing the draw on
the host, excluding the wait between the two. The render marker runs on the
CPU. GPU completion, display scanout and physical input latency are outside
this measurement. Compare the frame counters to check which path was used.

### Host GPU layer composition

Start with a working live desktop. Use the same Zig, JDK and Android SDK
as for the guest build. The bundled kernel works unchanged. For example,
with Chromium already installed in the demo bundle, run

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --gpu
"$rulidroid/run.sh" --api34 --live --chromium --gpu
"$rulidroid/run.sh" --api34 --live-test --chromium --gpu --snapshot
```

Place `--gpu` after the app option and before `--persist` or `--snapshot`.
Omit it to return to the default compositor. A saved session requires its
original display layout. Use a disposable boot to try the other mode while
keeping a suspended session intact.

This experimental mode targets only the pinned API 34 arm64 image and its
720 × 1280 non-secure mirror. SurfaceFlinger uses its GLES render engine
with [a small interposer](../framework/api34/layers.c). It recognizes an unscaled opaque app
surface and, when present, a full-size premultiplied UI layer over it.
It copies readable, unprotected buffers in order. Remaining draws still run
in the guest over transparent black. For a status bar alone only the top
36 rows need to travel with the app. When the first draw does not qualify,
the guest sends a complete frame. App shaders, Vulkan and web content
rasterization still run inside the VM.

[LiveDisplay](../common/LiveDisplay.java) holds the matching output buffer until
the host copies the frame and returns its credit. A [single shared file](../common/display-frames.h)
occupies about 32 MiB and includes four pairs of surface slots and one
output plane. [AndroidFrame](../AndroidFrame.cs) validates the indices
and row count. The host receives pixels only. [AndroidScreen](../AndroidScreen.cs)
draws the app, browser UI and remaining overlay in order using Avalonia.
Unchanged overlays reuse the previous bitmap. Copies and uploads can outweigh
the savings for some scenes.

The same draw operations work on Metal, Windows ANGLE and software Skia.
On Apple silicon the opaque surface can use the shared textures described
above. Windows prefers ANGLE texture uploads with software fallback.
Set `RULIDOT_ANDROID_RENDERER=angle` or `software` to force a backend for
testing, or `bitmap` to use bitmap uploads with ANGLE. The Windows upload
tests run offscreen. Live Android 14 GPU testing has used Apple silicon only.

Check `Android desktop renderer` for the active backend and
`Android layer composition active` for the first split frame. On exit
`Android layer frames` reports split frames out of all frames presented,
how many included separate UI and the total number of overlay rows.
The headless tests verify the same composition and input paths in software.

### IPv4 and HTTPS

Start with the [live desktop](#live-desktop) files. Use Zig 0.13.0 plus the
[Counter build tools](#install-a-test-apk). The build refreshes the guest scripts, DEX and
networking helpers and signs the [HTTPS APK](../apps/https/HTTPSActivity.java). With the prebuilt
guest you can skip JNI headers and use the checked-in kernel unchanged.

On the first build, [build-ethernet.sh](build-ethernet.sh) uses curl and base64 to fetch
the [API 34 System API stubs](https://android.googlesource.com/platform/prebuilts/sdk/+/refs/heads/android14-release/34/system/framework-connectivity.jar).
It checks the SHA-256 and caches the file in `artifacts/android/framework-connectivity.jar`.
Only the privileged Ethernet helper compiles against these stubs. The APK uses public APIs.

Run the build once, then choose one of the launch commands. Network modes let Android's
NetworkMonitor perform its normal Internet checks, including HTTP and HTTPS probes to Google.
The HTTPS demo also contacts example.com on startup and whenever you tap **Request again**.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --api34 --https
"$rulidroid/run.sh" --api34 --live --network       # Launcher3, no APK installation
"$rulidroid/run.sh" --api34 --live --https         # install and open the HTTPS app
"$rulidroid/run.sh" --api34 --live-test --https    # automated Internet test
```

The app [requests INTERNET and ACCESS_NETWORK_STATE](../apps/https/AndroidManifest.xml). Before each
request it obtains the default network from [ConnectivityManager](https://developer.android.com/reference/android/net/ConnectivityManager),
waits for a matching `NetworkCallback.onAvailable`, and checks the connected state, Ethernet
transport, Internet capability, interface and DNS servers. It displays the validation status
reported by Android. If the validation endpoint is unreachable, the app still tries HTTPS
after a short wait. The automated test requires `NET_CAPABILITY_VALIDATED`.

The first GET uses `URL.openConnection()`. The retry uses `Network.openConnection()` on the
network returned by Android. Both use `HttpsURLConnection` with default certificate and
hostname checks. Each requires HTTP 200 from `https://example.com/` and `Example Domain`
in the body. The test matches both network IDs to the system default and the PID and UID to
the installed package. It checks Rulidot's DNS and TCP counters, clicks the retry button and
saves `https.png` and `https-again.png` in the reported capture directory.

[EthernetAgent](../framework/api34/EthernetAgent.java) runs in a separate guest process. It reads the live
interface address and MTU and publishes the existing routes and DNS to ConnectivityService
through the SDK's NetworkAgent. Android selects the default network and validates it.
[OfflineNetd](../framework/api34/OfflineNetd.java) accepts the registration calls for this single preconfigured
link. The normal offline modes keep returning an empty interface list.

The guest uses `eth0` through Rulidot’s user-mode NAT. The gateway is `10.0.2.2` and
DNS is `10.0.2.3`. [dnsproxy](../framework/api34/dnsproxy.c) handles bionic's `getaddrinfo` requests and
the asynchronous `resnsend` queries from NetworkMonitor on `/dev/socket/dnsproxyd`.
The prebuilt kernel lacks IPv6. When a dual-stack socket fails with `EAFNOSUPPORT`,
the [library loaded into Zygote](../framework/api34/ipv4.c) retries TCP and UDP socket creation with IPv4.

**Use trusted test code only.** Network modes enable outbound networking for the whole guest,
which may reach services on the host's LAN. The gateway's host-loopback alias stays off
in the legacy Android 14 launcher. The .NET desktop offers an
[explicit opt-in](../api37/README.md#development-networking).
The guest still uses [partial netd and BPF implementations](#offline-test), permissive
SELinux and no Android BPF firewall. The single IPv4 link lasts for the VM session.
IPv6, Wi-Fi, network switching, private DNS and per-network routing are unsupported.

### Chromium

Use the guest and build tools from [IPv4 and HTTPS](#ipv4-and-https), plus `unzip`.
The browser and [WebView](#webview) modes share one
[Chromium Android ARM64 snapshot](https://commondatastorage.googleapis.com/chromium-browser-snapshots/index.html?prefix=Android_Arm64/1778589/).
[chromium.sh](chromium.sh) downloads the 450 MB archive once to
`artifacts/android/chromium/1778589.zip`. It verifies the archive and individual APKs
against pinned SHA-256 hashes, then checks APK signatures with the SDK's `apksigner`.
Launch also checks the hashes of the required Chromium APKs. The offline modes and
the HTTPS request demo do not need this download.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --api34 --chromium
"$rulidroid/run.sh" --api34 --live --chromium
"$rulidroid/run.sh" --api34 --live-test --chromium
```

The build stages both `ChromePublic.apk` (org.chromium.chrome) and `SystemWebView.apk`
(com.android.webview), version 162.0.8228.0, and builds the WebView sample. On each
boot in these two modes the guest mounts the provider from temporary storage over
the SDK's WebView directory before PackageManager scans it. It checks the selected
version with `dumpsys webviewupdate`. The SDK image stays read-only. The [compatibility
library](../framework/api34/chromium-memfd.c) sets kernel size seals on Chromium's named shared memory
regions in the API 34 guest. The kernel and the upstream APKs remain unchanged.

In `--chromium` mode the Android package installer adds the standalone browser for
user 0. Its first tab opens [Example Domains](https://www.iana.org/help/example-domains).
Select **No thanks** if Chromium offers notifications. The guest uses CPU rasterization
to draw SVGs, skips the first-run wizard and raises the temporary `/data` limit to
2 GiB for installation. The VM still has 3 GiB of RAM. Use `--chromium --persist`
to keep the profile on the 4 GiB disk. Both browser tests depend on the live site and its layout.

In this guest, `ro.hardware.egl=angle` selects ANGLE over SwiftShader. Chromium
tries to use Android native fences to signal when a buffer is ready, but
`eglCreateSyncKHR` fails. The browser can then show the previous page or mix
tiles from different scroll positions. [The launch script](../framework/api34/check-apps.sh)
sets `--disable-android-native-fence-sync-for-testing` for the standalone browser.
This selects Chromium's [fallback for software GL](https://chromium.googlesource.com/chromium/src/+/137.0.7151.68/ui/gl/gl_switches.cc)
and keeps it off the [SurfaceControl path that requires working fences](https://chromium.googlesource.com/chromium/src/+/HEAD/gpu/config/gpu_finch_features.cc#743).
The host's Metal presentation and the WebView APK are unchanged.

When updating an existing guest, run `"$rulidroid/build.sh" --api34 --chromium` (or
`--webview` for the WebView demo alone) and restart the VM. The property
service binary must be updated along with the scripts.

Both browser modes start the SDK's media player, extractor and ClearKey service.
The SDK advertises two [Codec2 stores](https://android.googlesource.com/platform/frameworks/av/+/aa71b5c2c1/media/codec2/hal/client/client.cpp)
that this VM cannot use. Goldfish requires the emulator transport and the guest
does not load the software codec APEX. Waiting for these services during
[codec discovery](https://chromium.googlesource.com/chromium/src/+/master/media/base/android/java/src/org/chromium/media/MediaCodecUtil.java)
can leave a video black without an error. [The VINTF overlay](../vendor/vintf.sh) masks just
those two manifest fragments in its temporary mount namespace. Chromium can
then use its built-in decoders. Video support depends on the format. This
sample has no audio output to the host.

Before launching either app, the guest checks the player and extractor
Binder services and verifies that system_server finished the codec query
and published `sys.fuse.transcode_enabled=false`. The property service also
lets the system UID update `debug.tracing.battery_stats.audio` when playback
starts or stops. Rejecting that write terminates system_server.

To check playback manually, open [Big Buck Bunny](https://www.youtube.com/watch?v=aqz-KE-bpKQ)
in Chromium. Tap the video to unmute it, pause and resume, then check that
the picture advances while scrolling the recommendations. Press Escape to
return to the previous page.

The Chromium test types Latin and Japanese text into the address bar and
checks the edited selection using Avalonia Headless's in-memory clipboard.
It pastes the IANA URL, presses Enter, scrolls with the wheel and returns
with Escape. It also checks touch navigation, dragging and Android Back.
Both trips must show the expected page without reloading. The test also
fails if the guest reports a Chromium native fence creation error.
Address bar suggestions can send the test text to the configured search engine.

The [snapshot](https://www.chromium.org/getting-involved/download-chromium/) is for development.
Use trusted test pages only. The browser can visit other sites and Chromium may also
make background requests. Never enter personal information or credentials. The
[WebView integration guide](https://chromium.googlesource.com/chromium/src/+/HEAD/android_webview/docs/aosp-system-integration.md)
recommends a recent stable release for distribution.

### WebView

Use the [Chromium](#chromium) prerequisites. If you already built with `--chromium`,
skip the `--webview` build. Building only `--webview` skips the standalone browser APK.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --api34 --webview
"$rulidroid/run.sh" --api34 --live --webview
"$rulidroid/run.sh" --api34 --live-test --webview
```

This installs [a standalone APK](../apps/webview/WebViewActivity.java) with Android's package
installer. The pinned Chromium provider runs the renderer in a separate process.
The app loads [Example Domains](https://www.iana.org/help/example-domains) directly in
`android.webkit.WebView`. Click **IANA-managed Reserved Domains** under **Further Reading**,
then drag upward to scroll the [linked page](https://www.iana.org/domains/reserved).
Use **Back**, Escape or a right-click to return, and **Reload** to refresh the page.

The test checks the provider, renderer, app PID and UID, and WebView's visual state
callbacks with the expected URL, title and history state. It locates the blue link on
the rendered page and uses Avalonia pointer events for navigation and scrolling. It
saves the five stages as `webview*.png` in the reported capture directory. The test
depends on the external site's availability, layout and link text.

This demo limits page navigation to HTTPS on `www.iana.org`. JavaScript, local file
and content access are disabled. The APK uses software drawing because the guest's
accelerated path rendered an incomplete SVG logo on the tested image.

### Install a test APK

<img src="../../../docs/images/android14-counter.png" width="360" alt="Counter after one tap in the Android 14 guest">

[Counter](../apps/counter/CounterActivity.java) is a standalone Java Activity with no Rulidot
dependencies. Its [manifest](../apps/counter/AndroidManifest.xml) targets API 34 and requests
no permissions. It uses a software Canvas. Rotated paths showed rendering artifacts
with the SDK graphics stack in this guest. Use the same SDK tools as for the DEX build, plus `keytool` and `zip`.
The demo build keeps a separate local debug key for each app in
`artifacts/android/signing/`, outside the mounted demo folder. Keep these keys
to update saved installations. Rebuilding with a different key causes Android
to reject the upgrade. The launcher never uninstalls an app to bypass this check.
Use the keys for testing only.
On Apple silicon the Counter build also works with JDK 21, the API 23 platform
and `BUILD_TOOLS=35.0.1` for native macOS tools.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --counter
"$rulidroid/run.sh" --api34 --live --counter
```

Tap to increment the counter. Press and hold to reset it. Counter stores the
value in Android SharedPreferences. Home returns to Launcher3.
Run `"$rulidroid/run.sh" --api34 --live-test --counter` for the headless test.
The normal live mode skips Counter installation, even if its APK has already been built.

The command streams `artifacts/android/demo/api34/counter.apk` into Android's
`cmd package install` for the unlocked user 0. The app is installed under
`/data/app`. The guest checks its resumed activity and displayed window, the UID
assigned by PackageManager and its Zygote parent. Zygote starts from `/` so the
relative path components in PackageManager resolve to the Android data tree.
The live guest reads `ro.zygote` and `dalvik.vm.dex2oat64.enabled` from the SDK
vendor properties. The ART APEX contains only the 64-bit compiler. Look for
`ArtService Dexopt result` and `status=PERFORMED` in the log for a fresh install.
The host checks the button
color on the actual rendered display before and after a click and a long press.
With `--persist`, the guest reuses identical APKs and requests an in-place
update for changed APKs. Without it the APK and app data disappear on close.
Use the provided demo only. The guest is unsuitable for untrusted code.

### Short development cycle

After the first build, edit host code and use the normal run command to rebuild the .NET
host incrementally. It omits the kernel package and the normal kernel CPU project.
For guest-only changes, update only the affected files, then reuse that host.

```bash
rulidroid=src/Rulidroid
"$rulidroid/build.sh" --scripts  # shell files only, no SDK or compiler
"$rulidroid/build.sh" --apex     # APEX service, installd helper, bootlog and scripts
"$rulidroid/build.sh" --adb      # scripts, ADB and logging helpers, needs Zig
"$rulidroid/build.sh" --dex      # shared DEX only, needs JDK and Android SDK tools
"$rulidroid/build.sh" --gpu      # layer library, scripts and shared DEX
"$rulidroid/build.sh" --keyboard # scripts, shared DEX and keyboard APK
RULIDOT_ANDROID_NO_BUILD=1 "$rulidroid/run.sh" --api34 --live
```

Check the shared memory layout, slot reuse and plane copies on macOS or Linux
without booting a guest.

```bash
cc -std=c11 -Wall -Wextra -Werror "$rulidroid/tests/display-frames.c" -o artifacts/android/check-frames
artifacts/android/check-frames
```

The small property test can also run on Linux without booting a guest.

```bash
cc -Wall -Wextra -Werror "$rulidroid/framework/api34/tests/properties.c" -o artifacts/android/check-properties
artifacts/android/check-properties
```

Use the full `build.sh` after changing C code. The image and bundled kernel checks
still run with `RULIDOT_ANDROID_NO_BUILD=1`. Unset it after changing any .NET code.

## Capture the Android 14 display

The graphics and app probes need the [Waydroid ARM64 MAINLINE vendor archive](https://sourceforge.net/projects/waydroid/files/images/vendor/waydroid_arm64/lineage-20.0-20261022-MAINLINE-waydroid_arm64-vendor.zip/download). The [Waydroid OTA list](https://ota.waydro.id/vendor/waydroid_arm64/MAINLINE.json) publishes the ZIP checksum. Extract only `vendor.img` to a dedicated directory. The guest mounts the whole directory read-only. Both image hashes are checked before launch.

```bash
archive=lineage-20.0-20261022-MAINLINE-waydroid_arm64-vendor.zip
echo "89d5fb9a5c977adcc9fc7755483d3762c397b9c8579524f9d1df052b51c83fb3  $archive" | sha256sum -c -
export RULIDOT_ANDROID_WAYDROID_DIR="$PWD/artifacts/android/waydroid"
mkdir -p "$RULIDOT_ANDROID_WAYDROID_DIR"
unzip "$archive" vendor.img -d "$RULIDOT_ANDROID_WAYDROID_DIR"
src/Rulidroid/run.sh --api34 --framework
src/Rulidroid/run.sh --api34 --offline
src/Rulidroid/run.sh --api34 --apps
src/Rulidroid/run.sh --api34 --settings
```

`--system-server` and `--framework` use 2048 MiB of guest RAM. The other graphics probes use 3072 MiB. The capture probes share a fresh writable directory printed on startup, such as `artifacts/android/screenshots/settings.XXXXXX/`. Diagnostic screens show the service and package counts at capture time. They can vary with startup timing.

[graphics.sh](../vendor/graphics.sh) mounts the Android 13 vendor image just long enough to copy five files into guest RAM. Those supply the software Vulkan driver (SwiftShader), gralloc, the allocator and mapper. [vintf.sh](../vendor/vintf.sh) checks for allocator and mapper 3.0 before overlaying versions 2.0 and 2.1 respectively in guest memory. Android 14 supplies ANGLE, the ranchu composer in no-op mode, SurfaceFlinger and the rest of the framework. The display is virtual. The sensor HAL has an empty plugin list because there is no emulator sensor transport.

[check-services.sh](../framework/api34/check-services.sh) uses `dumpsys --pid`, `service list` and `cmd package` from the SDK. It checks the paths of the framework, SystemUI and Launcher3 APKs. Finding a package says nothing about whether its UI can start. [SurfaceDemo.java](../framework/api34/SurfaceDemo.java) runs in a standalone `app_process64` and posts two Canvas buffers through the private API 34 SurfaceControl and BLASTBufferQueue interfaces. The image's own `screencap` reads the composed display. The probe checks its dimensions and a pixel from each layer before exporting it. This static diagnostic image is independent of the interactive Wayland window.

### Framework test

`--framework` waits for the Smartspace service before querying the framework. At this point the system has installed its built-in content providers. In an observed run, the service list had 114 entries and PackageManager returned 169 packages. The SDK's `vold` and `storaged` run in the guest, but the disk layout is temporary and there is no device fstab. The probe skips first-boot dex optimization. SELinux file labeling, persistent app data, app sandboxing and Android boot completion are outside this test.

Startup reached `StartNetworkManagementService` and waited for `netd`. The probe leaves networking disabled. In a separate experiment, running Android's cgroup setup as PID 1 in a temporary PID namespace produced `/dev/cgroup_info/cgroup.rc` and let `netd` enter `libnetd_updatable_init`. No `netd` Binder service appeared during that check. The kernel lacks `CONFIG_BPF_SYSCALL` and IPv6. The Android BPF loader exited with status 1 because `/proc/sys/kernel/unprivileged_bpf_disabled` was missing. Further work includes cgroup controllers, the BPF filesystem and programs, and the init-provided network sockets. The regular probe does not run that experiment.

### Offline test

`--offline` uses the same Binder kernel and launches the guest with `--no-net`. It is a short startup test. The following changes are local to the disposable guest.

* [OfflineNetd.java](../framework/api34/OfflineNetd.java) publishes two Binder endpoints, `netd` and `dnsresolver`. They accept listener registration, and `INetd.interfaceGetList` returns an empty list. They send no events and implement no routing, DNS lookups or policy changes. The transaction IDs and private interfaces are specific to this image.
* [offline.sh](../framework/api34/offline.sh) overlays two tethering JNI libraries in the guest. [offline.c](../framework/api34/offline.c) keeps a small table of settings in system_server memory for the lifetime of the cached map descriptors. Traffic counters are zero. No kernel BPF program is loaded and no firewall policy is enforced. The host-only map test runs with `src/Rulidroid/framework/api34/tests/offline-map.sh` on Linux or macOS with a C compiler and the JDK.
* [hardware.sh](../vendor/hardware.sh) marks radios, Ethernet, facial recognition and fingerprint hardware as unavailable. [media.sh](../vendor/media.sh) starts the SDK's mock thermal HAL and the legacy audio HAL with the default primary driver. The framework starts mediametrics and audioserver. Starting mediametrics before audioserver avoids repeated five-second Binder timeouts while audio policy starts. The test checks that media.metrics, AudioFlinger and audio policy are registered. It does not play sound.

The probe verifies that system_server itself requested the interface list and registered a listener. A second process queries the SDK's ConnectivityService through Binder and requires an empty network list and no active network. The probe checks Launcher3 against a MAIN/HOME query that includes both direct-boot-aware and unaware components for user 0. This includes activities that might be unavailable until unlock. The captured screen shows the two diagnostic layers. No launcher activity is started.

A verified run listed 199 Binder services in total, checked the system_server PID for 21 of them, and reported 169 packages. The SDK tries to start the missing authsecret HAL via `ctl.interface_start`. The guest rejects these requests. These messages are expected in the log.

### Starting SDK apps

The app probes extend the temporary offline guest. They are isolated startup checks for the pinned SDK image. Use trusted code only. The guest kernel has no SELinux enforcement. It has no safe place for credentials or sensitive data. Each test exits and discards application state.

* [apps.sh](../framework/api34/apps.sh) sets the SDK's directory labels as extended attributes in tmpfs. Zygote needs them when building its per-app mount namespaces. The script creates the primary user's data mirror, external storage and vendor paths. It bind-mounts /data/data at /data/user/0 because vold needs a directory there. The app probes let guest APK UIDs open both Binder devices, including hardware Binder for the gralloc mapper.
* The guest starts the image's example AuthSecret service, software Gatekeeper, gatekeeperd, KeyMint and keystore2. KeyMint waits for the vendor security patch property even though the SDK ships an empty value. [zygote.c](../framework/api34/zygote.c) uses full preloading in these modes. It connects the child's standard streams to /dev/null to avoid inherited CLI pipes that fail Zygote's descriptor checks.
* [bootlog.c](../framework/api34/bootlog.c) receives selected guest startup messages from the Android logging socket. [check-apps.sh](../framework/api34/check-apps.sh) cross-checks the processes and windows using /proc, Android shell commands and Binder. The test does not start ADB.
* `--settings` requests `android.settings.SETTINGS` when the permission controller starts for user 0. The probe checks the foreground activity, window draw state, Settings process and SurfaceFlinger layer. The guest's `screencap` saves the actual display as `settings.png`. The verification process checks that the image is 720 by 1280 and has contrast. It creates no diagnostic layers in this mode. This test uses a hardware timeout multiplier of 4 and legacy window transitions to accommodate the single emulated CPU.
* `--apps` waits for entry into phase 600. It verifies the SystemUI wallpaper and PermissionController services and the SystemUI drag target in both WindowManager and SurfaceFlinger. The drag target is normally hidden. The test also checks the PID of each APK again after capturing the two diagnostic layers in `surfaceflinger.png`. One run returned 219 Binder services and 169 packages.

Both app tests deliberately leave the emulator GNSS HAL stopped. This gives the probe a short window to inspect live apps while LocationManager waits during phase 600. The Android watchdog will eventually terminate a blocked system_server. Neither mode is a long-running desktop. In a separate test, Android still had input dispatch disabled when Settings was visible and dropped the injected tap.

<img src="../../../docs/images/android14-settings.png" width="360" alt="Settings activity on the Android 14 SDK image running under Rulidot">

### Boot trace

Use the same API 34 and Waydroid images as for `--settings`. Both boot modes run the SDK GNSS service and the real Android low memory killer daemon (lmkd). The guest opens the init-style seqpacket socket with credential passing before running lmkd. Without that socket, priority updates take about three seconds each. Like the other test daemons, lmkd runs as guest root. The service is in the lmkd SELinux domain. These tests hide the SDK's SdkSetup APK with an empty bind mount just for the package scan. Its first-run HOME activity crashes on this image when it calls WifiManager.addNetwork without a Wi-Fi service. Android can instead select the normal Launcher3 HOME activity. This does not change any SDK file. They run the Android framework in the isolated base VM with a temporary data partition, software rendering, offline network stubs and permissive SELinux. A timeout of 420 seconds bounds the Zygote probe in these two modes.

```bash
src/Rulidroid/run.sh --api34 --boot
src/Rulidroid/run.sh --api34 --boot-trace
```

The short test checks that the PID and UID writing `sys.boot_completed=1` belong to system_server. It also verifies phase 1000, the state of the only user (0), enabled input dispatch and the live WindowManager owner. User 0 starts without credentials in a fresh VM. No lock screen credentials are created by the test. Android initialization uses the SDK's KeyMint and Keystore2 services. The guest script never sets the boot completion flag or changes a user to the unlocked state.

The longer diagnostic waits for Launcher3's QuickstepLauncher to be the foreground activity. It verifies its input focus, full-screen touchable region and compositor layer before saving `boot.png`. It gives the emulated CPU extra time with a hardware timeout multiplier of 10. It injects one tap at the default Gallery icon on this 720 by 1280 image. The test checks for an Android activity start in the Gallery package and leaves permission prompts untouched. The verified run started GalleryActivity and captured the Gallery splash screen in `gallery.png`. We did not test browsing photos.

<img src="../../../docs/images/android14-home.png" width="360" alt="Android 14 Launcher3 with Gallery on the offline Rulidot guest">

The image above is a screencap from an offline diagnostic run. During startup the first frame can contain only the wallpaper, even when the launcher has focus. The test is timing sensitive. Earlier runs saw Launcher3 stop responding and restart. The separate `--settings` probe still captures Settings earlier, before the user has finished unlocking. No personal data should be used here.

### Read-only APEX service

Boots with system_server use the SDK's `ro.apex.updatable=true` to enable the
framework's APEX scan. The [guest service](../framework/api34/ReadOnlyApexService.java)
exposes only the preinstalled modules actually mounted by the boot script.
It checks each mounted `apex_manifest.pb` and supplies its name and version.
PackageManager reads the outer `.apex` or `.capex` archive from the read-only SDK.
This lets system_server start the SDK's own DeviceLockService before the
Controller receives the locked-boot broadcast. APEX updates, staged installs,
rollback and APEX data snapshots are unsupported.

On this unencrypted guest, installd tries to mark default storage even for
packages that cannot own app data. Its [storage helper](../framework/api34/installd-storage.c)
keeps that empty attribute in guest tmpfs for mounted APEX containers and
the SDK sandbox only when both user 0 data paths are absent. APKs inside
the modules retain their normal storage. Run the path checks on Linux or macOS with

```bash
cc -Wall -Wextra -Werror src/Rulidroid/framework/api34/tests/installd-storage.c -o artifacts/android/check-storage
artifacts/android/check-storage
```

After upgrading, use `--persist` once to cold boot an existing user disk.
This discards suspended memory. A pre-upgrade snapshot contains the previous
system_server and cannot load new services on resume.
The `--live-test --adb --gpu --snapshot` test checks both archive formats,
the owner of `device_lock` and the crash buffer before and after resume.
Look for `DeviceLockControllerApplication Policies enforced` on a cold boot.
On an unprovisioned emulator, the Controller can also log
`Setup parameters does not exist!` while reading optional device management
settings. No kiosk configuration is supplied.

## How the sample boots

* The [single-CPU Binder kernel](../../../kernel/patches/android/) supplies separate `/dev/binder` and `/dev/hwbinder` devices. Android 14 opens the latter even at `app_process64` shutdown. The Java RPC uses /dev/binder and the sender label test uses /dev/hwbinder.
* The [CPU patch](tbi.patch) implements AArch64 Top Byte Ignore for user data accesses. The software CPU keeps tagged addresses in its TLB and walks untagged pages. The patch also updates fault addresses, cross-page accesses, invalidation and address-space history. On Apple silicon it sets TBI0 and TBID0 for user data and removes the tag from data fault addresses before looking up shadow mappings or reporting a Linux fault. On Windows on Arm with the Windows Hypervisor Platform (`RULIDOT_HYPERVISOR`) it sets the same two bits for the virtual machine that runs the guest's code unchanged. The code at EL1 there removes the tag from a data abort's address before it walks the kernel's page tables, and the Linux fault has none. In an x64 virtual machine (Windows Hypervisor Platform or KVM) generated code clears the top byte before each access. Accesses through SP and to literals are not masked, since they carry no tag. A tagged SP still works through the interpreter, slowly. It provides no MTE or tagged syscall ABI. [kernel.sh](kernel.sh) works on a copy and embeds the CPU in the experimental saved kernel assembly. The host uses a separate build with `RulidotKernelCpuBeside=false` so the regular CPU cannot replace it. Re-run that script when the Binder kernel or runtime changes.
* [guest.sh](../common/guest.sh) sequences the boot. The [SDK image script](../images/sdk/api34/image.sh) mounts four logical partitions read-only. [runtime.sh](../framework/api34/runtime.sh) extracts APEX payloads in guest tmpfs, configures linker namespaces and runs Android's `derive_classpath`. The Zygote tests also mount the adbd APEX for its client library. Only live sessions with [`--adb`](#android-debug-bridge) start the daemon.
* [properties.c](../framework/api34/properties.c) builds a short-value bionic property area. The system_server probes run a single writer on the v2 property socket. It checks the peer UID and a per-UID key list, publishes serial changes and wakes readers. All properties live in guest memory. In framework mode, the writer can start the two fixed binaries `idmap2d` and `artd` on specific requests from the system and root UIDs respectively. For vold, requests from UID 0 to relabel a fixed list of user 0 directories run the SDK restorecon recursively before publishing the completed path. Other init control requests are rejected. Warnings for boot animation and unavailable services are expected. Other probes use a static property area. [zygote.c](../framework/api34/zygote.c) supplies the inherited sockets, verifies the ABI and PID and keeps Zygote alive for the service checks.
* In the single-use base VM, [selinux.sh](../framework/api34/selinux.sh) verifies the pinned vendor policy and its platform mapping digest, mounts selinuxfs and loads the SDK's precompiled policy. The service-launch shell enters the init domain. The SDK executable labels and policy select the domains of Zygote, both service managers and keystore2. Zygote makes the transition to system_server. The probes check these domains in /proc. The kernel runs in permissive mode. Denials are logged, with no SELinux enforcement. Only run the trusted SDK image in this guest.
* In `--binder`, [binder-context.c](../framework/api34/binder-context.c) uses the otherwise idle /dev/hwbinder. It requests a sender context with BINDER_SET_CONTEXT_MGR_EXT, sends a one-way call from a separate process in the shell domain and checks the returned BR_TRANSACTION_SEC_CTX before the Java RPC test.
* The Wayland Canvas demo shares a Debian kernel with other guest processes. It does not load an Android policy. Only this demo uses [manager.c](../framework/api34/manager.c) for placeholder labels and legacy Binder manager registration.
* The desktop launches the program directly, initializes Android's preinstalled font map and passes its software bitmap to the [Wayland client](../Wayland.java). The window uses the Debian relay and Avalonia compositor. It is independent of the Zygote probes.
