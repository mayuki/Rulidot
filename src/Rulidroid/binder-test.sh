#!/bin/sh
# Runs only in the Rulidot base guest with the system image on /dev/wda.
set -eu
LD_PRELOAD="${preload-/data/bridge.so}" /system/bin/app_process64 -Xnorelocate ${art_options:-} /system/bin BinderDemo server &
server=$!
trap 'kill "$server" 2>/dev/null || true' EXIT
while [ ! -e /data/ready ]; do
    kill -0 "$manager" || { echo "servicemanager exited" >&2; exit 1; }
    kill -0 "$server" || { echo "Binder server exited" >&2; exit 1; }
    sleep 0.1
done
/system/bin/service list
LD_PRELOAD="${preload-/data/bridge.so}" /system/bin/app_process64 -Xnorelocate ${art_options:-} /system/bin BinderDemo "$server"
# app_process can also exit zero on a startup failure before main runs.
test -f /data/passed || { echo "Client did not complete the Binder transaction" >&2; exit 1; }
wait "$server"
trap - EXIT
