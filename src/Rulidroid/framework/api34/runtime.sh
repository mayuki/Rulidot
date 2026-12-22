select_apex_modules() {
    modules="runtime art i18n tzdata sdkext os.statsd conscrypt tethering"
    if [ -n "$probe" ]; then modules="$modules adbd"; fi
    if [ "$probe" = --system-server ]; then
        modules="$modules adservices appsearch btservices configinfrastructure devicelock healthfitness"
        modules="$modules ipsec media mediaprovider ondevicepersonalization permission scheduling uwb wifi"
        modules="$modules virt rkpd extservices cellbroadcast resolv neuralnetworks vndk.current"
    fi
}

prepare_runtime_files() {
    mkdir -p /apex /linkerconfig
    mkdir -p /data/dalvik-cache/arm64 /data/local/tmp /data/misc/zoneinfo /data/system \
        /data/misc/apexdata/com.android.art /storage
    cp /demo/classes.dex "$bundle/properties" /data/
    chmod +x /data/properties
}

mount_apex_modules() {
    # The CAPEX files contain a second ZIP. Keep the mounted ext4 payloads
    # in guest tmpfs, never modifying or unpacking anything into the host SDK.
    select_apex_modules
    apex_packages=
    apex_names=
    for module in $modules; do
        name=com.android.$module
        package=/system/apex/$name.apex
        if [ -f "$package" ]; then
            file=$package
        else
            package=/system/apex/$name.capex
            "$bb" unzip -p "$package" original_apex >/run/android/inner.apex
            file=/run/android/inner.apex
        fi
        "$bb" unzip -p "$file" apex_payload.img >/run/android/payload
        active=$(image_apex_name "$name")
        mkdir "/apex/$active"
        "$bb" mount -t ext4 -o loop,ro,noload /run/android/payload "/apex/$active"
        if [ "$active" != "$name" ]; then ln -s "$active" "/apex/$name"; fi
        # PackageManager reads AndroidManifest.xml from the outer archive.
        # The temporary inner APEX used for mounting won't exist by then.
        apex_packages="$apex_packages $active $package"
        apex_names="$apex_names $active"
        rm -f /run/android/inner.apex /run/android/payload
    done
}

configure_linker() {
    export ANDROID_ROOT=/system ANDROID_DATA=/data ANDROID_ASSETS=/system/app ANDROID_STORAGE=/storage
    export ANDROID_RUNTIME_ROOT=/apex/com.android.runtime ANDROID_ART_ROOT=/apex/com.android.art
    export ANDROID_I18N_ROOT=/apex/com.android.i18n ANDROID_TZDATA_ROOT=/apex/com.android.tzdata
    libs=/system/lib64:$ANDROID_RUNTIME_ROOT/lib64/bionic:$ANDROID_ART_ROOT/lib64:$ANDROID_I18N_ROOT/lib64
    libs=$libs:/system_ext/lib64:/apex/com.android.os.statsd/lib64:$ANDROID_RUNTIME_ROOT/lib64
    if [ -n "$probe" ]; then libs=$libs:/apex/com.android.adbd/lib64; fi
    export LD_LIBRARY_PATH=$libs:/apex/com.android.conscrypt/lib64${extra_libs:-}
    namespaces=
    for module in $modules; do
        ns=com_android_$(echo "$module" | tr . _)
        namespaces="${namespaces:+$namespaces,}$ns"
    done
    # Specific APEX binaries must be matched before the general /apex rule.
    : >/linkerconfig/ld.config.txt
    if [ -n "${swcodec:-}" ]; then echo "dir.swcodec = $swcodec/bin" >>/linkerconfig/ld.config.txt; fi
    cat >>/linkerconfig/ld.config.txt <<CONF
dir.sample = /system/bin
dir.sample = /apex
dir.sample = /vendor/bin
[sample]
namespace.default.isolated = false
namespace.default.visible = true
namespace.default.search.paths = $LD_LIBRARY_PATH
additional.namespaces = $namespaces
CONF
    for module in $modules; do
        ns=com_android_$(echo "$module" | tr . _)
        cat >>/linkerconfig/ld.config.txt <<CONF
namespace.$ns.isolated = false
namespace.$ns.search.paths = /apex/com.android.$module/lib64
namespace.$ns.visible = true
namespace.$ns.links = default
namespace.$ns.link.default.allow_all_shared_libs = true
CONF
    done
    if [ -n "${swcodec:-}" ]; then configure_swcodec_linker >>/linkerconfig/ld.config.txt; fi
}

# Only the system server tests run a property service. Desktop and standalone
# tests use a static area and still check the manager via an actual RPC.
boot_properties() {
    image_properties
    if [ "$trace" = --live ] && [ -f /dev/shm/android.adb ]; then
        . "$bundle/adb.sh"
        adb_properties
    fi
    echo ro.product.cpu.abilist=arm64-v8a
    echo ro.product.cpu.abilist64=arm64-v8a
    if [ "$probe" = --system-server ]; then
        echo dalvik.vm.heapsize=256m
        echo ro.property_service.version=2
        if [ -n "$framework" ]; then
            echo pm.dexopt.first-boot=skip
            echo sys.use_memfd=true
            graphics_properties "$@"
        fi
        device_properties
        if [ -n "${settings}${trace}" ]; then
            # Allow time for software composition and APK startup.
            if [ "$trace" = --boot-trace ] || [ "$trace" = --live ]; then
                echo ro.hw_timeout_multiplier=10
            else
                echo ro.hw_timeout_multiplier=4
            fi
            if [ "$trace" = --live ]; then
                # No physical power button. Use Android's default transitions.
                echo ro.lockscreen.disable.default=true
            else
                echo persist.wm.debug.shell_transit=false
            fi
        fi
    else
        echo servicemanager.ready=true
    fi
}

start_runtime() {
    boot_properties "$@" >/data/boot.props
    /data/properties </data/boot.props
    if [ -n "$base_guest" ]; then
        /system/bin/restorecon /dev/binder /dev/hwbinder
        /system/bin/ls -lZ /dev/binder /dev/hwbinder
    fi
    test "$(/system/bin/getprop ro.build.version.sdk)" = "$android_api"
    /apex/com.android.sdkext/bin/derive_classpath /data/classpath
    while read -r op key value; do
        case "$key" in
            BOOTCLASSPATH|DEX2OATBOOTCLASSPATH|SYSTEMSERVERCLASSPATH|STANDALONE_SYSTEMSERVER_JARS)
                export "$key=$value" ;;
        esac
    done </data/classpath
    test -n "$BOOTCLASSPATH"
    # artd inherits both classpaths from the property service when it starts.
    if [ "$probe" = --system-server ]; then start_properties; fi
    export CLASSPATH=/data/classes.dex
    if [ -n "$base_guest" ]; then
        /system/bin/servicemanager &
    else
        # The Wayland Canvas sample shares a Debian VM. Never replace its policy.
        cp "$bundle/manager.so" /data/
        LD_PRELOAD=/data/manager.so /system/bin/servicemanager &
    fi
    manager=$!
    "$bb" timeout 15 /system/bin/service list >/data/services
    grep -Fq 'manager: [android.os.IServiceManager]' /data/services || { cat /data/services; exit 1; }
    if [ -n "$base_guest" ]; then check_domain "$manager" servicemanager; fi
    echo "Android $android_release (API $android_api) servicemanager ready"
    export manager preload="" art_options="-Ximage:/system/framework/boot.art -Xnoimage-dex2oat"
}

run_binder_test() {
    cp "$bundle/binder-context" /data/
    chmod +x /data/binder-context
    "$bb" timeout 15 /data/binder-context
    "$bb" timeout 120 sh /demo/binder-test.sh
}

run_canvas() {
    /system/bin/app_process64 -Xnorelocate $art_options /system/bin AndroidDemo --app-process
}
