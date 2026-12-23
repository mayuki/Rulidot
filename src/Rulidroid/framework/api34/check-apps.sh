# Sourced after checking system_server's PID and UID. The outer Zygote
# timeout also covers stalled framework calls.
check_activity_service() {
    package=$1
    component=$2
    pid=$(/system/bin/pidof "$package")
    test "$pid" -gt 1
    uid=$(sed -n "s/^package:$package uid://p" /data/packages-uids)
    test "$uid" -ge 10000
    grep -Eq "^Uid:[[:space:]]+$uid[[:space:]]+$uid[[:space:]]" "/proc/$pid/status"
    grep -Eq "^PPid:[[:space:]]+$zygote$" "/proc/$pid/status"
    "$dumpsys" activity services "$package" >"/data/$package.services"
    grep -Fq "u0 $package/$component}" "/data/$package.services"
    grep -F "app=ProcessRecord{" "/data/$package.services" | grep -Fq " $pid:$package/"
    echo "Running APK: $package PID=$pid UID=$uid parent=$zygote service=$component"
}

check_apps() {
    if [ -n "$trace" ]; then
        check_boot
        return
    fi
    # Phase 600 follows the initial permissions callback from the APK.
    echo "Waiting for Android boot phase 600"
    until grep -qx 'SystemServerTiming OnBootPhase_600' /run/android/boot-events; do
        kill -0 "$server"
        kill -0 "$zygote"
        sleep 0.25
    done
    # Only a live window from SystemUI counts. Its drag target is normally
    # hidden and by itself is not evidence of a visible launcher.
    until "$dumpsys" window windows > /data/window-state &&
        grep -Fq 'u0 ShellDropTarget}' /data/window-state; do
        kill -0 "$server"
        sleep 0.25
    done
    /system/bin/cmd package list packages -U >/data/packages-uids
    check_activity_service com.android.systemui .wallpapers.ImageWallpaper
    ui_pid=$pid
    ui_uid=$uid
    check_activity_service com.android.permissioncontroller .permission.service.PermissionControllerServiceImpl
    permission_pid=$pid
    test "$uid" != "$ui_uid"
    grep -F "mOwnerUid=$ui_uid " /data/window-state | grep -Fq "package=com.android.systemui "
    "$dumpsys" SurfaceFlinger --list >/data/layers
    grep -F 'ShellDropTarget#' /data/layers
    echo "WindowManager and SurfaceFlinger OK: SystemUI UID=$ui_uid"
    cat /run/android/boot-events
}

# This is a separate test from the two Canvas layers. Start Settings during
# the user-0 permissions callback, while ActivityManager can still dispatch
# an activity before LocationManager blocks the main thread on the GPS HAL.
check_settings() {
    activity=com.android.settings/.homepage.SettingsHomepageActivity
    echo "Waiting for PermissionController"
    until /system/bin/pidof com.android.permissioncontroller >/dev/null; do
        kill -0 "$server"
        sleep 0.25
    done
    /system/bin/cmd activity start-activity --user 0 -a android.settings.SETTINGS
    for attempt in $(seq 1 48); do
        sleep 1
        kill -0 "$server"
        "$dumpsys" activity activities >/data/activities
        if grep -F 'topResumedActivity=' /data/activities | grep -Fq "$activity" &&
           grep -Fq 'reportedDrawn=true reportedVisible=true' /data/activities; then
            break
        fi
    done
    grep -F 'topResumedActivity=' /data/activities | grep -F "$activity"
    grep -F 'reportedDrawn=true reportedVisible=true' /data/activities
    settings_pid=$(/system/bin/pidof com.android.settings)
    test "$settings_pid" -gt 1
    grep -Eq "^PPid:[[:space:]]+$zygote$" "/proc/$settings_pid/status"
    grep -Eq '^Uid:[[:space:]]+1000[[:space:]]+1000[[:space:]]' "/proc/$settings_pid/status"
    echo "Settings APK PID=$settings_pid UID=1000 parent=$zygote"
    "$dumpsys" SurfaceFlinger --list >/data/layers
    grep -F 'com.android.settings/com.android.settings.homepage.SettingsHomepageActivity#' /data/layers
    # Allow the window transition to settle. A solid black screencap of
    # the virtual display is about 6 KiB. Verify frame content below.
    for attempt in 1 2 3 4; do
        sleep 1
        /system/bin/screencap -p >/data/settings.png
        if [ "$(wc -c </data/settings.png)" -gt 10000 ]; then break; fi
    done
    /system/bin/app_process64 -Xnorelocate $art_options /system/bin SurfaceDemo --settings
    test "$(/system/bin/pidof com.android.settings)" = "$settings_pid"
    test "$("$dumpsys" --pid window)" = "$server"
    test "$("$getprop" sys.system_server.crash_java)" != 1
    cp /data/settings.png /frames/settings.png
    cat /run/android/boot-events
}

# The boot property can precede a user-storage failure. Check the writer,
# the user state, and the live service owner before reporting success.
check_boot() {
    check_domain "$lmkd" lmkd
    # Launcher3 can cache drawer icons before user unlock, while vold is
    # mounting storage. Recreate the shell overlay before the launcher starts.
    if [ "$trace" = --live ] && [ -n "${android_icon_mask:-}" ]; then
        wait_for_service overlay
        /system/bin/cmd overlay fabricate --target android --name RulidroidIcons \
            android:string/config_icon_mask 0x03 "$android_icon_mask" &&
            /system/bin/cmd overlay enable --user 0 com.android.shell:RulidroidIcons ||
            echo "Could not apply the icon mask, keeping the system default" >&2
    fi
    echo "Waiting for Android boot completion"
    until [ "$("$getprop" sys.boot_completed)" = 1 ]; do
        kill -0 "$server"
        kill -0 "$zygote"
        sleep 0.5
    done
    grep -Fx "Property set: pid=$server uid=1000 sys.boot_completed=1" /run/android/property.log
    echo "Waiting for Android user 0 to unlock"
    until "$dumpsys" user >/data/user-state &&
            grep -Fq 'State: RUNNING_UNLOCKED' /data/user-state; do
        kill -0 "$server"
        kill -0 "$zygote"
        sleep 0.5
    done
    grep -F 'State: RUNNING_UNLOCKED' /data/user-state
    test "$("$dumpsys" --pid window)" = "$server"
    test "$("$getprop" sys.system_server.crash_java)" != 1
    echo "Android reported sys.boot_completed=1, user 0 unlocked"
    kill -0 "$lmkd"
    grep -Fqx 'SystemServiceManager Starting phase 1000' /run/android/boot-events
    "$dumpsys" input >/data/input-state
    grep -F 'DispatchEnabled: true' /data/input-state
    test "$("$dumpsys" --pid usb)" = "$server"
    echo "USB service registered in system_server"
    test "$("$dumpsys" --pid device_lock)" = "$server"
    echo "DeviceLock service registered in system_server"
    if [ "${RULIDOT_VIRGL:-}" = 1 ]; then
        "$dumpsys" SurfaceFlinger >/data/compositor
        grep -E '^GLES: .*virgl' /data/compositor
        sed -n '/activeMode=/{p;q;}' /data/compositor
    fi
    if [ "$trace" = --live ]; then
        configure_chromium
        # SdkSetup normally finishes the initial setup of this empty emulator.
        # Without that step WindowManager ignores HOME and Recents. The boot
        # flag and user unlock above must come from Android before this runs.
        if [ -z "$persist" ] || [ "$(/system/bin/cmd settings get secure user_setup_complete)" != 1 ]; then
            # No physical power button. Leave animation scales to Android.
            /system/bin/cmd settings put system screen_off_timeout 1800000
            /system/bin/cmd settings put global device_provisioned 1
            /system/bin/cmd settings put secure user_setup_complete 1
        else
            echo "Reusing Android settings for user 0"
        fi
        test "$(/system/bin/cmd settings get global device_provisioned)" = 1
        test "$(/system/bin/cmd settings get secure user_setup_complete)" = 1
        test "$(/system/bin/cmd lock_settings get-disabled)" = true
        /system/bin/cmd input keyevent KEYCODE_WAKEUP
        echo "Android emulator setup complete"
    fi
    if [ "$trace" = --boot ]; then
        cat /run/android/boot-events
        if grep -q 'FATAL EXCEPTION IN SYSTEM PROCESS' /run/android/boot-events; then return 1; fi
        echo "Android $android_release boot and user 0 checks passed"
        return
    fi
    echo "Waiting for Launcher3"
    launcher=com.android.launcher3/.uioverrides.QuickstepLauncher
    window=com.android.launcher3/com.android.launcher3.uioverrides.QuickstepLauncher
    # FallbackHome may still report a drawn window during the handoff.
    # Match the launcher itself in both input focus and the layer list.
    until "$dumpsys" input >/data/input-state &&
            grep -A1 'FocusedWindows:' /data/input-state | grep -Fq "$window" &&
            grep -F "$window" /data/input-state | grep -Eq 'touchableRegion=\[0,0\]\[(720,1280|1280,720)\]' &&
            "$dumpsys" activity activities >/data/activities &&
            grep -F 'topResumedActivity=' /data/activities | grep -Fq "$launcher" &&
            "$dumpsys" SurfaceFlinger --list >/data/layers &&
            grep -Fq "$window#" /data/layers; do
        kill -0 "$server"
        sleep 1
    done
    grep -F 'topResumedActivity=' /data/activities | grep -F "$launcher"
    grep -A1 'FocusedWindows:' /data/input-state | grep -F "$window"
    grep -F "$window#" /data/layers
    if [ "$trace" = --live ]; then
        # The host has pinned this file through kwshm. Keep app_process
        # attached to the host's stdin for touch events and frame credits.
        test -f /dev/shm/android.rgba
        # Keep boot messages separate from frame and clipboard replies.
        if [ -z "${RULIDOT_DETACHED:-}" ]; then
            tail -n +1 -f /run/android/boot-events >&2 &
            watcher=$!
        fi
        # Older prebuilt demos still work without the optional host IME.
        keyboard_uid=0
        if [ -f "$bundle/keyboard.apk" ]; then
            install_apk keyboard Keyboard
            ime=org.rulidot.keyboard/.HostKeyboard
            if [ -z "$installed" ]; then
                # Package discovery by InputMethodManager is asynchronous.
                for n in $(seq 1 50); do
                    /system/bin/cmd input_method ime list -a -s --user 0 | grep -Fxq "$ime" && break
                    sleep 0.1
                done
                /system/bin/cmd input_method ime enable --user 0 "$ime"
                /system/bin/cmd input_method ime set --user 0 "$ime"
                test "$(/system/bin/cmd settings get secure default_input_method)" = "$ime"
            fi
            if [ "$(/system/bin/cmd settings get secure default_input_method)" = "$ime" ]; then
                keyboard_uid=$(/system/bin/cmd package list packages -U org.rulidot.keyboard |
                    sed -n 's/^package:org[.]rulidot[.]keyboard uid://p')
                test "$keyboard_uid" -ge 10000 && test "$keyboard_uid" -lt 20000 || return 1
            fi
        fi
        if [ -n "$network" ]; then start_ethernet; fi
        if [ -n "$counter" ]; then start_apk counter Counter; fi
        if [ -n "${gles:-}" ]; then start_apk gles Gles; fi
        if [ -n "$https" ]; then start_apk https HTTPS; fi
        if [ -n "$webview" ]; then
            # Android 14 publishes this property after codec discovery.
            # Newer images have removed the transcode property.
            if [ "$android_api" = 34 ]; then
                grep -Fx "Property set: pid=$server uid=1000 sys.fuse.transcode_enabled=false" /run/android/property.log
            fi
            test "$("$dumpsys" --pid media.player)" -gt 1
            test "$("$dumpsys" --pid media.extractor)" -gt 1
            "$dumpsys" webviewupdate >/run/android/provider-info
            cat /run/android/provider-info
            grep -Fq 'Current WebView package (name, version): (com.android.webview, 162.0.8228.0)' /run/android/provider-info
            if [ -n "$chromium" ]; then
                start_apk ChromePublic Chromium
            elif [ "$web_demo" = webview ]; then
                start_apk webview WebView
            fi
        fi
        if [ -n "${RULIDOT_DETACHED:-}" ]; then
            # Keep Zygote's supervisor alive without a host connection.
            state=/run/rulidot-live
            env | grep -E '^(ANDROID_[A-Z0-9_]+|[A-Z0-9_]*CLASSPATH|LD_LIBRARY_PATH|LD_PRELOAD|art_options)=' >"$state/env"
            echo "$keyboard_uid $server $lmkd" >"$state/ready.tmp"
            mv "$state/ready.tmp" "$state/ready"
            while kill -0 "$server"; do sleep 30; done
            exit 1
        fi
        . "$bundle/display.sh"
        attach_display
        kill "$watcher" 2>/dev/null || true
        return
    fi
    sleep 12
    /system/bin/screencap -p >/data/boot.png
    cp /data/boot.png /frames/boot.png
    test "$("$dumpsys" --pid window)" = "$server"
    cat /run/android/boot-events
    if grep -q 'FATAL EXCEPTION IN SYSTEM PROCESS' /run/android/boot-events; then return 1; fi
    echo "Launcher3 foreground and focus verified, display captured"
    check_tap
}

# The pinned SDK's default workspace places Gallery at (220,945).
# Leave any permission dialog untouched. Only a real activity launch counts.
check_tap() {
    echo "Injecting Android tap at 220 945"
    /system/bin/cmd input tap 220 945
    for attempt in $(seq 1 45); do
        kill -0 "$server"
        if grep -F 'ActivityTaskManager START u0' /run/android/boot-events | grep -Fq 'com.android.gallery3d/'; then
            grep -F 'ActivityTaskManager START u0' /run/android/boot-events | grep -F 'com.android.gallery3d/'
            sleep 8
            /system/bin/screencap -p >/data/gallery.png
            cp /data/gallery.png /frames/gallery.png
            echo "Android tap launched Gallery"
            return 0
        fi
        sleep 1
    done
    echo "No Gallery activity after tap" >&2
    return 1
}

start_ethernet() {
    gateway=$(/bin/busybox ip route | awk '$1 == "default" && $5 == "eth0" {print $3; exit}')
    dns=$(awk '$1 == "nameserver" {print $2; exit}' /etc/resolv.conf)
    test -n "$gateway"
    test -n "$dns"
    cp "$bundle/ethernet.dex" /data/
    CLASSPATH=/data/ethernet.dex /system/bin/app_process64 -Xnorelocate $art_options \
        /system/bin EthernetAgent "$gateway" "$dns" </dev/null &
    ethernet=$!
    for n in $(seq 1 200); do
        if [ -f /data/ethernet.ready ]; then cat /run/android/netd.log; return 0; fi
        kill -0 "$ethernet" 2>/dev/null || break
        sleep 0.1
    done
    cat /run/android/netd.log >&2
    "$dumpsys" connectivity | head -60 >&2
    echo "Ethernet registration failed" >&2
    return 1
}

# Reuse identical APKs and let Android check the signer on upgrades.
install_apk() {
    apk="$bundle/$1.apk"
    if [ "$1" = ChromePublic ]; then apk="$chromium_dir/ChromePublic.apk"; fi
    installed=
    if [ -n "$persist" ]; then
        name=org.rulidot.$1
        if [ "$1" = ChromePublic ]; then name=org.chromium.chrome; fi
        installed=$(/system/bin/cmd package path --user 0 "$name" | sed -n '1s/^package://p')
        if [ -n "$installed" ] && cmp -s "$apk" "$installed"; then
            echo "Reusing $2 for user 0"
            return
        fi
    fi
    echo "Installing $2 into user 0"
    /system/bin/restorecon /data/app
    /system/bin/cmd package install -r --user 0 -S "$(wc -c <"$apk")" <"$apk"
}

configure_chromium() {
    # Keep the native fence workaround for both drivers. Let Chromium
    # select GPU rasterization normally on compatible VirGL devices.
    command_file=/data/local/tmp/chrome-command-line
    common='_ --no-first-run --disable-fre --disable-background-networking --disable-sync --disable-android-native-fence-sync-for-testing'
    software="$common --disable-gpu-rasterization --disable-features=SkiaGraphite"
    accelerated="$common --disable-features=SkiaGraphite"
    # Refresh our own flags when switching a persistent device's renderer,
    # even if this boot will only launch Chromium from the home screen.
    if [ -z "$chromium" ]; then
        [ -n "$persist" ] && [ -f "$command_file" ] || return 0
        case "$(cat "$command_file")" in
            "$software"|"$accelerated") ;;
            *) return 0 ;;
        esac
    fi
    if [ "${RULIDOT_CHROMIUM_VIRGL:-}" = 1 ]; then
        echo "$accelerated" >"$command_file"
    else
        echo "$software" >"$command_file"
    fi
    chmod 644 "$command_file"
}

start_apk() {
    install_apk "$1" "$2"
    if [ "$1" = ChromePublic ]; then
        package=org.chromium.chrome
        component=$package/.browser.ChromeTabbedActivity
        # Setup installs the launcher entry. Only the explicit demo should
        # open a browser tab or navigate to an external site.
        if [ "$web_demo" != chromium ]; then
            /system/bin/cmd package path "$package" | grep -F 'package:/data/app/'
            echo "Chromium installed for user 0"
            return
        fi
        /system/bin/cmd activity start-activity --user 0 -p "$package" -a android.intent.action.VIEW \
            -d https://www.iana.org/help/example-domains
    else
        package=org.rulidot.$1
        component=$package/.${2}Activity
        /system/bin/cmd activity start-activity --user 0 -n "$component"
    fi
    /system/bin/cmd package path "$package" | grep -F 'package:/data/app/'
    until "$dumpsys" activity activities >/data/activities &&
        grep -F 'topResumedActivity=' /data/activities | grep -Fq "$component" &&
        grep -F 'ActivityTaskManager Displayed ' /run/android/boot-events | grep -Fq "$component"; do
        kill -0 "$server"
        if grep -Fq "Process: $package," /run/android/boot-events || grep -Fq ">>> $package <<<" /run/android/boot-events; then
            tail -40 /run/android/boot-events >&2
            return 1
        fi
        sleep 1
    done
    pid=$(/system/bin/pidof "$package")
    uid=$(/system/bin/cmd package list packages -U "$package" | grep -F "package:$package uid:" | sed 's/.*uid://')
    test "$uid" -ge 10000 && test "$uid" -lt 20000 || return 1
    grep -Eq "^Uid:[[:space:]]+$uid[[:space:]]+$uid[[:space:]]" "/proc/$pid/status"
    grep -Eq "^PPid:[[:space:]]+$zygote$" "/proc/$pid/status"
    echo "$2 APK PID=$pid UID=$uid parent=$zygote"
    if [ -n "$network" ]; then
        grep -E '^Groups:.*[[:space:]]3003([[:space:]]|$)' "/proc/$pid/status"
    fi
}
