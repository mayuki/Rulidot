#!/bin/sh
# Run inside the arm64 guest with the prepared directory mounted at /vp9.
set -eu
export LC_ALL=C
work=$(mktemp -d /tmp/vp9.XXXXXX)
trap 'rm -rf "$work"' EXIT
cd "$work"
cp /vp9/* .
chmod +x ld-linux-aarch64.so.1 vpxenc

expected=a720518335791df192183f50d7e3ece79ffc4454230bc2714506cdf8729efed1
for round in 1 2; do
    out="round-$round.ivf"
    read -r start _ < /proc/uptime
    ./ld-linux-aarch64.so.1 --library-path . ./vpxenc \
        --codec=vp9 --passes=1 --threads=1 --debug --ivf --quiet --limit=24 \
        --lag-in-frames=0 --end-usage=q --cq-level=32 --good --cpu-used=4 \
        --row-mt=0 --tile-columns=0 -o "$out" foreman.y4m
    read -r end _ < /proc/uptime

    # The IVF header stores the frame count as a little-endian uint32 at offset 24.
    frames=$(od -An -tu4 -j24 -N4 "$out" | tr -d ' ')
    sum=$(sha256sum "$out")
    sum=${sum%% *}
    if [ "$frames" != 24 ] || [ "$sum" != "$expected" ]; then
        echo "Unexpected VP9 output in round $round (frames=$frames, sha256=$sum)" >&2
        exit 1
    fi
    awk -v r="$round" -v a="$start" -v b="$end" 'BEGIN {printf "vp9 round %d: %.2f s\n", r, b-a}'
done
