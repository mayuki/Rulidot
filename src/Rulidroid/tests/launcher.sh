#!/usr/bin/env bash
# A synthetic target catches accidental dependencies on the current image.
# No VMs, user disks or Android SDK are used.
set -euo pipefail
cd "$(dirname "$0")/../../.."
rulidroid=src/Rulidroid
root=$(mktemp -d)
root=$(cd "$root" && pwd)
trap 'rm -rf "$root"' EXIT
# Use the real script packager and image verifiers with fixture digests.
. "$rulidroid/target.properties"
mkdir -p "$root/bin" "$root/$rulidroid"/{api23,common,vendor,images/sdk/api99,framework/api99}
cp "$rulidroid"/{run,build,bundle,binder-test}.sh "$root/$rulidroid/"
cp "$rulidroid/api23/guest.sh" "$root/$rulidroid/api23/"
cp "$rulidroid/common/"*.sh "$root/$rulidroid/common/"
cp "$rulidroid/vendor/"*.sh "$root/$rulidroid/vendor/"
cp "$rulidroid/framework/api$android_api/"*.sh "$root/$rulidroid/framework/api99/"
cp "$rulidroid/images/sdk/api$android_api/image.sh" "$root/$rulidroid/images/sdk/api99/"
mkdir -p "$root/$rulidroid"/{api37,framework/api34,framework/api37,images/sdk/api37}
cp "$rulidroid/api37/target.properties" "$root/$rulidroid/api37/"
cp "$rulidroid/framework/api34/"*.sh "$root/$rulidroid/framework/api34/"
cp "$rulidroid/framework/api37/platform.sh" "$root/$rulidroid/framework/api37/"
cp "$rulidroid/images/sdk/api37/image.sh" "$root/$rulidroid/images/sdk/api37/"
cd "$root"
export PATH="$root/bin:$PATH"
unset RULIDOT_ANDROID_IMAGE_DIR RULIDOT_ANDROID_WAYDROID_DIR RULIDOT_ANDROID_NO_BUILD
export ANDROID_HOME="$root/sdk" RULIDOT_KERNEL="$root/unkernel.wasm"
out=artifacts/android
bundle=$out/demo/api99
mkdir -p "$bundle" "$out/arm64-v8a" "$out/waydroid" "$ANDROID_HOME/system-images/android-23/default/arm64-v8a"
touch unkernel.wasm unkernel.cil.dll "$out/demo"/{bridge.so,guest.sh,classes.dex,binder-test.sh}
touch "$bundle"/{properties,zygote,offline.so,bootlog,layers.so,binder-context}
touch "$ANDROID_HOME/system-images/android-23/default/arm64-v8a/system.img"
printf 'android_api=99\nandroid_release=70\n' > "$rulidroid/target.properties"
printf system > "$out/arm64-v8a/system.img"
printf vendor > "$out/waydroid/vendor.img"
image="$rulidroid/images/sdk/api99/image.sh"
graphics="$rulidroid/vendor/graphics.sh"
echo "system_sha256=$(sha256sum "$out/arm64-v8a/system.img"|cut -d' ' -f1)
system_archive=fixture" >>"$image"
echo "vendor_sha256=$(sha256sum "$out/waydroid/vendor.img"|cut -d' ' -f1)
vendor_description=fixture" >>"$graphics"

# Exercise the portable launch path and report the selected host and disk.
cat >bin/dotnet <<'STUB'
#!/usr/bin/env bash
echo "$RULIDOT_ANDROID_API $RULIDOT_ANDROID_IMAGE_DIR ${RULIDOT_ANDROID_DATA:-none} $*"
echo "virgl=${RULIDOT_ANDROID_VIRGL:-0} gles=${RULIDOT_ANDROID_GLES:-0}"
STUB
printf '#!/bin/sh\necho Linux\n' >bin/uname
chmod +x bin/*

check() {
    local pattern=$1
    shift
    "$rulidroid/run.sh" "$@" >launch.log
    grep -F -- "$pattern" launch.log || { cat launch.log; exit 1; }
}
reject() {
    local pattern=$1
    shift
    if "$rulidroid/run.sh" "$@" >launch.log 2>&1; then exit 1; fi
    grep -F -- "$pattern" launch.log
}

check 'sh /demo/guest.sh --binder' --binder
check 'unshare -m sh /demo/guest.sh'
check 'test --project' --test
# The original handoff contains a standalone entry point and no modules.
touch "$bundle/guest.sh" "$bundle/selinux.sh"
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
"$rulidroid/build.sh" --scripts
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
reject '--virgl requires --api37' --api99 --live --virgl
reject '--gpu-canvas requires --api37' --api99 --live --gpu-canvas
reject 'build.sh --apex' --system-server
printf dex >"$bundle/apex.dex"
reject 'build.sh --apex' --live
printf lib >"$bundle/installd-storage.so"
check 'src/Rulidroid/bin/api99/Release/net10.0/Rulidroid.dll' --live
check 'userdata/android70.img' --live --gpu --snapshot
check 'userdata/android70.img' --api99 --live --persist
check '/android70.img ' --live-test --persist
if grep -q 'userdata/' launch.log; then exit 1; fi
reject 'Unsupported target' --api98 --live
reject 'Unsupported target' --api../ --live

printf bad >"$bundle/image.sh"
reject 'Guest target changed' --live
cp "$image" "$bundle/"
printf bad >"$bundle/target.properties"
reject 'Guest target changed' --live
cp "$rulidroid/target.properties" "$bundle/"
printf stale >"$bundle/vintf.sh"
reject 'vendor/vintf.sh' --live
"$rulidroid/build.sh" --scripts
mv "$bundle/runtime.sh" "$bundle/runtime.old"
reject 'framework/api99/runtime.sh' --api99 --binder
"$rulidroid/build.sh" --scripts
check 'src/Rulidroid/bin/api99/Release/net10.0/Rulidroid.dll' --live
printf bad >"$out/waydroid/vendor.img"
reject 'Expected fixture vendor.img' --live
printf bad >"$out/arm64-v8a/system.img"
reject 'Expected the fixture system image' --live

# The preview must never fall through to the default SDK or data disk.
unset RULIDOT_KERNEL
mkdir -p kernel/android "$out/api37/arm64-v8a"
touch kernel/android/{unkernel.wasm,unkernel.cil.dll,linux.config}
(cd kernel/android && sha256sum unkernel.wasm unkernel.cil.dll linux.config >SHA256SUMS)
printf preview > "$out/api37/arm64-v8a/system.img"
printf vendor > "$out/waydroid/vendor.img"
echo "system_sha256=$(sha256sum "$out/api37/arm64-v8a/system.img" | cut -d' ' -f1)" >> "$rulidroid/images/sdk/api37/image.sh"
target=api37
. "$rulidroid/bundle.sh"
bundle=$out/api37/demo/api37
mkdir -p "$bundle"
cp "${guest_sources[@]}" "$bundle/"
touch "$bundle"/{../classes.dex,properties,zygote,offline.so,bootlog,kernel-config.so,config.gz,gralloc.so}
printf dex >"$bundle/apex.dex"
printf lib >"$bundle/installd-storage.so"
check 'api37/userdata/android17.img' --api37 --live --persist
check 'src/Rulidroid/bin/api37/Release/net10.0/Rulidroid.dll' --api37 --live
check '--gpu --exec sh /demo/api37/guest.sh --boot' --api37 --boot
reject '--virgl requires --api37 without --snapshot' --api37 --live --virgl --snapshot
reject 'separate rendering mode' --api37 --live --gpu --virgl
reject 'separate rendering mode' --api37 --live --gpu-canvas --virgl
reject 'browser-angle.so' --api37 --live --virgl
touch "$bundle/browser-angle.so"
reject 'gles.apk' --api37 --live-test --gles --virgl
touch "$bundle/gles.apk"
check 'virgl=1 gles=1' --api37 --live-test --gles --virgl
check 'virgl=0 gles=1' --api37 --live --gles
check 'virgl=1 gles=0' --api37 --live --virgl --persist
RULIDOT_ANDROID_VIRGL=1 check 'virgl=0 gles=0' --api37 --live
touch "$bundle/layers.so"
reject 'canvas.so' --api37 --live --gpu-canvas
touch "$bundle/canvas.so"
check 'api37/userdata/android17.img' --api37 --live --gpu-canvas --snapshot
RULIDOT_ANDROID_BENCHMARK=canvas reject 'temporary data' --api37 --live --counter --gpu-canvas --persist
RULIDOT_ANDROID_BENCHMARK=canvas reject 'temporary data' --api37 --live --counter --gpu-canvas --snapshot
check 'api37/userdata/android17.img' --api37 --live --gpu --snapshot
reject 'build.sh --api37 --chromium' --api37 --live --chromium
mkdir -p "$rulidroid/api34"
cat >"$rulidroid/api34/chromium.sh" <<'STUB'
[[ $* == '--api37 --chromium --verify' ]]
STUB
touch "$bundle"/{dnsproxy,ipv4.so,ethernet.dex,chromium-memfd.so}
check 'src/Rulidroid/bin/api37/Release/net10.0/Rulidroid.dll' --api37 --live --chromium
check 'virgl=1 gles=0' --api37 --live --chromium --virgl
check '/android17.img ' --api37 --live-test --snapshot
if grep -q 'userdata/' launch.log; then exit 1; fi
printf stale >"$bundle/platform.sh"
reject 'framework/api37/platform.sh' --api37 --boot
