#!/bin/sh
# Test only the stream transformation. No guest mount or Android image needed.
set -eu
cd "$(dirname "$0")/.."
. ./vendor/vintf.sh
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# A different HAL with the same version must be left alone.
manifest() {
    echo '<manifest version="1.0" type="device">'
    for entry in "$@"; do
        echo '    <hal format="hidl">'
        echo "        <name>android.hardware.graphics.${entry%:*}</name>"
        echo "        <version>${entry#*:}</version>"
        echo '    </hal>'
    done
    echo '</manifest>'
}

manifest mapper:3.0 other:3.0 allocator:3.0 >"$tmp/in"
manifest mapper:2.1 other:3.0 allocator:2.0 >"$tmp/expected"
rewrite_gralloc_manifest "$tmp/in" >"$tmp/out"
diff -u "$tmp/expected" "$tmp/out"

reject() {
    manifest "$@" >"$tmp/in"
    if rewrite_gralloc_manifest "$tmp/in" >/dev/null; then
        echo "Unexpectedly accepted $*" >&2
        exit 1
    fi
}
reject mapper:3.0
reject allocator:3.0 mapper:4.0
reject allocator:3.0 mapper:3.0 mapper:3.0
