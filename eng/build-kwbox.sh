#!/usr/bin/env bash
# Rebuild only the pinned release's kwbox, using its guest/base/build.sh flags
# and tool order. Its source revision can differ from the Linux checkout's.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
src=$1
release=$2
output=$3
stage=$(mktemp -d)
trap 'rm -rf "${stage:?}"' EXIT
git -C "$src" archive "$release" guest/src guest/lib/env.sh kernel/tools/env.sh gl/bridge/vtest-bridge.c |
  tar -x -C "$stage"
git -C "$stage" apply --no-index "$here/../kernel/guest/kwtty.patch"

source "$stage/guest/lib/env.sh"
need_zig
objects=()
for tool in kwvsock kwshm kwtty kw9p kwwasi kwcmd kwhotplug; do
  "${cc_guest[@]}" -c "-Dmain=${tool}_main" -o "$stage/$tool.o" "$guest/src/$tool.c"
  objects+=("$stage/$tool.o")
done
"${cc_guest[@]}" -c -DVTEST_BRIDGE_STREAM_ONLY -Dmain=vtest_bridge_main \
  -o "$stage/vtest-bridge.o" "$stage/gl/bridge/vtest-bridge.c"
# The guest-init benchmark also builds the previous tool set for comparison.
if [[ ${4:-} != --baseline ]]; then
  git -C "$stage" apply --no-index "$here/../kernel/guest/init/kwbox.patch"
  "${cc_guest[@]}" -c -Wall -Wextra -o "$stage/kwinit.o" "$here/../kernel/guest/init/kwinit.c"
  objects+=("$stage/kwinit.o")
fi
"${cc_guest[@]}" -o "$output" "$guest/src/kwbox.c" "${objects[@]}" "$stage/vtest-bridge.o"
