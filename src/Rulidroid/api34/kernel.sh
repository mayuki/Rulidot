#!/usr/bin/env bash
# Build the optional Android CPU into the Binder kernel's saved assembly.
# Keep the release kernel, its CPU sources and the regular CLI output intact.
set -euo pipefail
cd "$(dirname "$0")"
sample=$PWD
. ./target.properties
cd ../../..
out="$PWD/artifacts/android/kernel"
# This Wasm kernel speaks CPU ABI 7. Keep its Linux toolchain, module sources
# and CPU tests together while using today's Wasm compiler to save the CIL.
pin=b84fc20cad18cc65adecec25eaca3942d2150382
sources="$PWD/artifacts/android/binder-sources"
mkdir -p "$sources" "$out"
if ! git cat-file -e "$pin^{commit}" 2>/dev/null; then
    echo "Binder sources missing. Fetch commit $pin before rebuilding." >&2
    exit 1
fi
if [[ ${1:-} == --build-linux ]]; then
    git -c core.autocrlf=false archive "$pin" Directory.Build.props Directory.Build.targets Directory.Packages.props upstream/manifest.json \
        eng/build-kernel.sh eng/fetch-unkernel.sh eng/kernel-modules src/Rulidot.Host src/Rulidot.Runtime \
        kernel/SourceHash.targets kernel/cpu kernel/modules kernel/samples kernel/patches | tar -x -C "$sources"
    LOCALVERSION="${LOCALVERSION--rulidot-g${pin:0:12}}" "$sources/eng/build-kernel.sh" --binder "$2"
    cp "$sources"/artifacts/android/kernel/{unkernel.wasm,linux.config} "$out/"
    exit 0
fi
git -c core.autocrlf=false archive "$pin" kernel/SourceHash.targets kernel/cpu kernel/modules tests/Rulidot.GuestCpu.Test | tar -x -C "$sources"
# Re-saving after changing the .NET compiler or CPU does not require a
# Linux build. Preserve a developer's explicitly rebuilt local kernel.
if [[ ! -f "$out/unkernel.wasm" ]]; then
    (cd kernel/android && sha256sum -c SHA256SUMS)
    mkdir -p "$out"
    cp kernel/android/unkernel.wasm "$out/"
fi
cpu="$PWD/artifacts/android/api$android_api-cpu"
mkdir -p "$cpu"
cp "$sources"/kernel/cpu/*.cs "$cpu/"
# tbi.patch and counter.patch change the shim of Windows on Arm's virtual
# machine: the source and the code made of it (Arm64Shim.g.cs). Keep them side
# by side. Only Windows can make the code again:
# pwsh eng/gen-arm64-shim.ps1 artifacts/android/api34-cpu
cp "$sources/kernel/cpu/Arm64Shim.asm" "$cpu/"
cp "$sources/kernel/SourceHash.targets" "$cpu/../"
project=Rulidot.Kernel.Cpu.csproj
legacy=0
if LC_ALL=C grep -aqF kw_emu_words "$out/unkernel.wasm"; then
    legacy=1
    cp "$sample/KwEmu.cs.in" "$cpu/KwEmu.cs"
    sed 's/rulidot_cpu=Rulidot.GuestCpu.KernelCpu/kw_emu=Rulidot.GuestCpu.KwEmu/' \
        "$sources/kernel/cpu/$project" > "$cpu/$project"
    grep -qF 'kw_emu=Rulidot.GuestCpu.KwEmu' "$cpu/$project" || { echo "Missing kw_emu provider" >&2; exit 1; }
elif LC_ALL=C grep -aqF rulidot_cpu_words "$out/unkernel.wasm"; then
    rm -f "$cpu/KwEmu.cs"
    cp "$sources/kernel/cpu/$project" "$cpu/"
else
    echo "$out/unkernel.wasm: unrecognized kernel CPU imports" >&2
    exit 1
fi
patch --batch -d "$cpu" -p1 < "$sample/tbi.patch"
patch --batch -d "$cpu" -p1 < "$sample/shadow.patch"
patch --batch -d "$cpu" -p1 < "$sample/efficiency.patch"
patch --batch -d "$cpu" -p1 < "$sample/counter.patch"
patch --batch -d "$cpu" -p1 < "$sample/crc32.patch"
patch --batch -d "$cpu" -p1 < "$sample/spaces.patch"
dotnet build "$cpu" -c Release -m:1
# Save from a private CLI directory. The compiler discovers every provider
# beside it and the assembly must contain exactly the ones this Wasm uses.
bin=$(mktemp -d)
trap 'rm -rf "${bin:?}"' EXIT
dotnet build src/Rulidot.Cli -c Release -m:1 -o "$bin" -p:RulidotExternalKernel=true -p:RulidotKernelCpuBeside=false
cp "$cpu/bin/Release/net10.0/Rulidot.Kernel.Cpu.dll" "$bin/"
if (( ! legacy )); then
    dotnet build "$sources/kernel/modules" -c Release -m:1 -o "$bin"
fi
dotnet tool restore
# (the folder is in brackets, and may have spaces: C:\Program Files)
runtime=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^10\./ { v = $2; d = $0 } END { sub(/^[^[]*\[/, "", d); sub(/\][[:space:]]*$/, "", d); print d "/" v }')
[[ -e "$runtime/System.Private.CoreLib.dll" ]] || { echo "Need .NET 10 runtime" >&2; exit 1; }
# Follow eng/update-kernel.sh for the single experimental assembly.
saved="$cpu/saved"
mkdir -p "$saved"
name=unkernel.cil.dll
# The CLI normally rolls forward to the latest installed major. Save with
# the same .NET 10 CoreLib that ILRepack resolves, even on a newer SDK.
dotnet --fx-version "${runtime##*/}" "$bin/Rulidot.Cli.dll" --kernel "$out/unkernel.wasm" --save-assembly "$saved/$name" --cpu-in-assembly
dotnet tool run ilrepack "-out:$saved/$name.one" "-lib:$runtime" "-lib:$bin" \
    "$saved/$name" "$bin"/Rulidot.Kernel.*.dll
mv "$saved/$name.one" "$out/$name"
