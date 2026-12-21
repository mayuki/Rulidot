#!/usr/bin/env bash
# Build the optional Android CPU into the Binder kernel's saved assembly.
# Keep the release kernel, its CPU sources and the regular CLI output intact.
set -euo pipefail
cd "$(dirname "$0")"
sample=$PWD
. ./target.properties
cd ../../..
out="$PWD/artifacts/android/kernel"
# Re-saving after changing the .NET compiler or CPU does not require a
# Linux build. Preserve a developer's explicitly rebuilt local kernel.
if [[ ! -f "$out/unkernel.wasm" ]]; then
    (cd kernel/android && sha256sum -c SHA256SUMS)
    mkdir -p "$out"
    cp kernel/android/unkernel.wasm "$out/"
fi
cpu="$PWD/artifacts/android/api$android_api-cpu"
mkdir -p "$cpu"
cp kernel/cpu/*.{cs,csproj} "$cpu/"
patch --batch -d "$cpu" -p1 < "$sample/tbi.patch"
patch --batch -d "$cpu" -p1 < "$sample/shadow.patch"
patch --batch -d "$cpu" -p1 < "$sample/efficiency.patch"
patch --batch -d "$cpu" -p1 < "$sample/counter.patch"
dotnet build "$cpu" -c Release -m:1
dotnet build src/Rulidot.Cli -c Release -m:1
dotnet tool restore
bin="$PWD/src/Rulidot.Cli/bin/Release/net10.0"
runtime=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^10\./ { v = $2; d = $3 } END { gsub(/[][]/, "", d); print d "/" v }')
[[ -e "$runtime/System.Private.CoreLib.dll" ]] || { echo "Need .NET 10 runtime" >&2; exit 1; }
# Follow eng/update-kernel.sh for the single experimental assembly.
saved="$cpu/saved"
mkdir -p "$saved"
name=unkernel.cil.dll
# The CLI normally rolls forward to the latest installed major. Save with
# the same .NET 10 CoreLib that ILRepack resolves, even on a newer SDK.
dotnet --fx-version "${runtime##*/}" "$bin/Rulidot.Cli.dll" --kernel "$out/unkernel.wasm" --save-assembly "$saved/$name" --cpu-in-assembly
dotnet tool run ilrepack "/out:$saved/$name.one" "/lib:$runtime" "/lib:$bin" \
    "$saved/$name" "$cpu/bin/Release/net10.0/Rulidot.Kernel.Cpu.dll"
mv "$saved/$name.one" "$out/$name"
