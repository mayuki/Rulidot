# The direct and resumable launch paths use the same client and ADB session.
attach_display() {
    if [ -f /dev/shm/android.adb ]; then
        . "$bundle/adb.sh"
        start_adb
    fi
    # Resumed guests may have an older copy of the client in /data.
    cp /demo/classes.dex /run/android/display.dex
    CLASSPATH=/run/android/display.dex /system/bin/app_process64 -Xnorelocate $art_options /system/bin LiveDisplay "$keyboard_uid"
    if [ -n "${adbd:-}" ]; then stop_adb; fi
}
