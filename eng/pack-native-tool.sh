#!/usr/bin/env bash
# Packs the CLIs' packages of one runtime identifier, Native AOT executables with the kernel linked into them
# (eng/RulidotTool.targets, Native AOT): Rulidot.Cli.RID and rulic.RID, which the packages Rulidot.Cli and rulic
# (eng/pack.sh) point to.
#
#   eng/pack-native-tool.sh RID [OUTPUT] [MSBUILD ARGS...]
#
#   eng/pack-native-tool.sh osx-arm64 artifacts/packages -p:Version=0.1.0
#
# Native AOT builds for the operating system it runs on, so each runtime identifier is packed on a machine of its
# own (.github/workflows/release.yml). On macOS the executable is signed ad hoc with the hypervisor's entitlement
# (Directory.Build.targets), and is packed so. OUTPUT defaults to artifacts/packages.
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "usage: $0 RID [OUTPUT] [MSBUILD ARGS...]" >&2
  exit 2
fi
rid="$1"
shift
root="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$root/artifacts/packages}"
[[ $# -gt 0 ]] && shift
mkdir -p "$output"
output="$(cd "$output" && pwd)"

for project in Rulidot.Cli Rulidot.Containers.Cli; do
  echo "::group::pack $project for $rid" >&2
  dotnet pack "$root/src/$project/$project.csproj" -c Release -r "$rid" -o "$output" -p:RulidotAot=true "$@"
  echo "::endgroup::" >&2
done

ls -l "$output"
