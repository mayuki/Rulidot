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
. "$rulidroid/api34/target.properties"
mkdir -p "$root/bin" "$root/$rulidroid"/{api23,api34,common,vendor,images/sdk/api99,framework/api99}
cp "$rulidroid"/{run,build,bundle,binder-test}.sh "$root/$rulidroid/"
cp "$rulidroid/api23/guest.sh" "$root/$rulidroid/api23/"
cp "$rulidroid/common/"*.sh "$root/$rulidroid/common/"
cp "$rulidroid/vendor/"*.sh "$root/$rulidroid/vendor/"
cp "$rulidroid/framework/api$android_api/"*.sh "$root/$rulidroid/framework/api99/"
cp "$rulidroid/images/sdk/api$android_api/image.sh" "$root/$rulidroid/images/sdk/api99/"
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
printf 'android_api=99\nandroid_release=70\n' > "$rulidroid/api34/target.properties"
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
echo "${RULIDOT_ANDROID_API:-none} ${RULIDOT_ANDROID_IMAGE_DIR:-none} ${RULIDOT_ANDROID_DATA:-none} $*"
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

check 'sh /demo/guest.sh --binder' --api23 --binder
check 'unshare -m sh /demo/guest.sh' --api23
check 'test --project' --test
# The original handoff contains a standalone entry point and no modules.
touch "$bundle/guest.sh" "$bundle/selinux.sh"
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
"$rulidroid/build.sh" --scripts
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
reject '--virgl requires --api37' --api99 --live --virgl
reject '--gpu-canvas requires --api37' --api99 --live --gpu-canvas
reject 'build.sh --apex' --api99 --system-server
printf dex >"$bundle/apex.dex"
reject 'build.sh --apex' --api99 --live
printf lib >"$bundle/installd-storage.so"
check 'src/Rulidroid/bin/api99/Release/net10.0/Rulidroid.dll' --api99 --live
check 'userdata/android70.img' --api99 --live --gpu --snapshot
check 'userdata/android70.img' --api99 --live --persist
check '/android70.img ' --api99 --live-test --persist
if grep -q 'userdata/' launch.log; then exit 1; fi
reject 'Unsupported target' --api98 --live
reject 'Unsupported target' --api../ --live

printf bad >"$bundle/image.sh"
reject 'Guest target changed' --api99 --live
cp "$image" "$bundle/"
printf bad >"$bundle/target.properties"
reject 'Guest target changed' --api99 --live
cp "$rulidroid/api34/target.properties" "$bundle/"
printf stale >"$bundle/vintf.sh"
reject 'vendor/vintf.sh' --api99 --live
"$rulidroid/build.sh" --scripts
mv "$bundle/runtime.sh" "$bundle/runtime.old"
reject 'framework/api99/runtime.sh' --api99 --binder
"$rulidroid/build.sh" --scripts
check 'src/Rulidroid/bin/api99/Release/net10.0/Rulidroid.dll' --api99 --live
printf bad >"$out/waydroid/vendor.img"
reject 'Expected fixture vendor.img' --api99 --live
printf bad >"$out/arm64-v8a/system.img"
reject 'Expected the fixture system image' --api99 --live


# The standard desktop delegates all interpretation of its options to .NET.
check 'run --project src/Rulidroid -c Release --'
check 'run --project src/Rulidroid -c Release -- --live --gpu --snapshot' --live --gpu --snapshot
check 'run --project src/Rulidroid -c Release -- --boot' --api37 --boot
check 'run --project src/Rulidroid -c Release -- --live-test --gles --virgl' --api37 --live-test --gles --virgl
check 'run --project src/Rulidroid -c Release -- --live --virgl --snapshot' --api37 --live --virgl --snapshot
RULIDOT_ANDROID_NO_BUILD=1 check '--no-build -- --counter' --counter
