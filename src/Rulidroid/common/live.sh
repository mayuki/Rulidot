#!/bin/sh
# A restored VM has new host pipes. Keep Android in its own session and
# attach a fresh display client to the running framework on each connection.
set -eu
bundle=${0%/*}
state=/run/rulidot-live
cd /
if [ "$1" = --live ]; then
    mkdir -m 700 "$state"
    export RULIDOT_DETACHED=1
    setsid sh "$bundle/guest.sh" "$@" </dev/null >"$state/log" 2>&1 &
    boot=$!
    tail -n +1 -f "$state/log" >&2 &
    watcher=$!
    trap 'kill "$watcher" 2>/dev/null || true' EXIT
    until [ -f "$state/ready" ]; do
        if ! kill -0 "$boot" 2>/dev/null; then
            tail -40 "$state/log" >&2
            exit 1
        fi
        sleep 0.1
    done
else
    test "$1" = --resume
fi
while IFS= read -r entry; do export "$entry"; done <"$state/env"
read -r keyboard_uid server lmkd <"$state/ready"
. "$bundle/selinux.sh"
check_domain "$server" system_server
grep -q '^/dev/wdb /data ext4 rw,' /proc/mounts
if [ "$1" = --resume ]; then
    . "$bundle/zygote.sh"
    resume_lmkd
    # Only report new events. Replaying the boot log would confuse the host.
    tail -n 0 -f /run/android/boot-events >&2 &
else
    tail -n +1 -f /run/android/boot-events >&2 &
fi
events=$!
trap 'kill "$events" ${watcher:-} 2>/dev/null || true' EXIT
echo "Android user data mounted"
echo "Attaching Android display to system_server PID=$server"
. "$bundle/display.sh"
attach_display
# Release lmkd's PSI trigger so the kernel can park its tasks.
kill "$lmkd"
while kill -0 "$lmkd" 2>/dev/null; do sleep 0.05; done
