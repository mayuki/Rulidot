#!/usr/bin/env bash
# Publishes a CLI as a Native AOT executable for one RID, with the kernel linked into it, and archives it for a
# release (README.md, Releases; eng/RulidotTool.targets, Native AOT).
#
#   eng/publish-binary.sh TOOL RID VERSION [OUTPUT]
#
#   eng/publish-binary.sh rulidot linux-x64 0.1.0 artifacts/binaries
#   eng/publish-binary.sh rulic win-arm64 0.1.0 artifacts/binaries
#
# TOOL is rulidot (src/Rulidot.Cli) or rulic (src/Rulidot.Containers.Cli). Writes OUTPUT/TOOL-VERSION-RID.tar.gz
# (OUTPUT/TOOL-VERSION-RID.zip for Windows) with the executable, the licenses (LICENSE, THIRD-PARTY.md, and COPYING:
# the GPL of the kernel in it) and where the kernel's source is (SOURCE.md). OUTPUT defaults to artifacts/binaries.
#
# Native AOT builds for the operating system it runs on (other architectures of it with their toolchain), so each
# platform is built on a machine of its own (.github/workflows/release.yml). On macOS the executable is signed ad hoc
# with the hypervisor's entitlement (Directory.Build.targets). With SINGLE_FILE=1 the executable is a self-contained
# single file of the JIT's runtime instead (RulidotSingleFile): for a RID that has no Native AOT build (osx-x64).
set -euo pipefail

if [[ $# -lt 3 ]]; then
  echo "usage: $0 rulidot|rulic RID VERSION [OUTPUT]" >&2
  exit 2
fi
tool="$1" rid="$2" version="$3"
root="$(cd "$(dirname "$0")/.." && pwd)"
output="${4:-$root/artifacts/binaries}"

case "$tool" in
  rulidot) project="$root/src/Rulidot.Cli/Rulidot.Cli.csproj" executable="Rulidot.Cli" ;;
  rulic) project="$root/src/Rulidot.Containers.Cli/Rulidot.Containers.Cli.csproj" executable="rulic" ;;
  *) echo "unknown tool: $tool (rulidot or rulic)" >&2; exit 2 ;;
esac
suffix=""
[[ "$rid" == win-* ]] && suffix=".exe"

mkdir -p "$output"
output="$(cd "$output" && pwd)"
name="$tool-$version-$rid"
work="$output/.work/$name"
rm -rf "$work"
mkdir -p "$work/publish" "$work/$name"

if [[ "${SINGLE_FILE:-}" == "1" ]]; then
  # The symbols in the assemblies (DebugType=embedded), so that a stack trace of the single file has its lines
  dotnet publish "$project" -c Release -r "$rid" -o "$work/publish" \
    -p:RulidotSingleFile=true -p:Version="$version" -p:DebugType=embedded
else
  dotnet publish "$project" -c Release -r "$rid" -o "$work/publish" \
    -p:RulidotAot=true -p:Version="$version"
fi

cp "$work/publish/$executable$suffix" "$work/$name/$tool$suffix"
cp "$root/LICENSE" "$root/THIRD-PARTY.md" "$root/kernel/COPYING" "$root/kernel/SOURCE.md" "$work/$name/"

cd "$work/$name"
if [[ "$rid" == win-* ]]; then
  archive="$output/$name.zip"
  rm -f "$archive"
  if command -v zip > /dev/null; then
    zip -q -9 "$archive" *
  elif command -v 7z > /dev/null; then
    7z a -tzip -mx=9 "$archive" * > /dev/null
  else
    pwsh -NoProfile -Command "Compress-Archive -Path * -DestinationPath '$archive' -CompressionLevel Optimal"
  fi
else
  archive="$output/$name.tar.gz"
  tar -czf "$archive" *
fi
cd "$root"
rm -rf "$work"
rmdir "$output/.work" 2> /dev/null || true
ls -l "$archive"
