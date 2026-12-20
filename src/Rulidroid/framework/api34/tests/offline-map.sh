#!/usr/bin/env bash
# Host-only test of the small in-process map used by the offline guest.
set -euo pipefail
cd "$(dirname "$0")"
jdk=${JAVA_HOME:-$(dirname "$(dirname "$(readlink -f "$(command -v java)")")")}
jni=${JNI_INCLUDE_DIR:-$jdk/include}
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
cc -std=c11 -D_GNU_SOURCE -D_DARWIN_C_SOURCE -fPIC -shared -Wall -Wextra -Wno-unused-parameter -Werror \
    -I"$jni" -I"$jni/linux" -I"$jni/darwin" -pthread -o "$out/offline.so" ../offline.c
java -m jdk.compiler/com.sun.tools.javac.Main -d "$out" BpfMap.java
java -ea -cp "$out" android.net.connectivity.com.android.net.module.util.BpfMap "$out/offline.so"
