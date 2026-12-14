#!/usr/bin/env bash
# Publishes Rulidot's docker (src/Rulidot.Containers.DockerCli) with Native AOT, one directory per runtime
# identifier, where packing src/Rulidot.Aspire.Hosting takes them from (tools/docker/<rid>/ in the package):
#
#   eng/build-docker-cli.sh [RID...]
#
#   eng/build-docker-cli.sh                         # this machine's (linux-x64, osx-arm64, win-x64, ...)
#   eng/build-docker-cli.sh osx-arm64 osx-x64       # on macOS
#
# OUTPUT is RULIDOT_DOCKER_CLI_OUTPUT, default artifacts/docker-cli (<rid>/docker, <rid>/docker.exe). Native AOT
# builds for the operating system it runs on (other architectures of it with their toolchain: Xcode, Visual Studio's
# ARM64 tools, a Linux cross sysroot), so a release builds each platform on its own runner (.github/workflows).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="${RULIDOT_DOCKER_CLI_OUTPUT:-$root/artifacts/docker-cli}"

rids=("$@")
if [[ ${#rids[@]} -eq 0 ]]; then
  case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=osx ;;
    MINGW* | MSYS* | CYGWIN*) os=win ;;
    *) echo "unknown operating system $(uname -s): give the runtime identifier" >&2; exit 1 ;;
  esac
  case "$(uname -m)" in
    x86_64 | amd64) arch=x64 ;;
    aarch64 | arm64) arch=arm64 ;;
    *) echo "unknown architecture $(uname -m): give the runtime identifier" >&2; exit 1 ;;
  esac
  rids=("$os-$arch")
fi

for rid in "${rids[@]}"; do
  echo "::group::docker for $rid" >&2
  rm -rf "$output/$rid"
  dotnet publish "$root/src/Rulidot.Containers.DockerCli/Rulidot.Containers.DockerCli.csproj" -c Release -r "$rid" \
    -p:PublishAot=true -o "$output/$rid"
  # The native file alone (its symbols, docker.dbg or docker.pdb, are not packed)
  find "$output/$rid" -mindepth 1 -maxdepth 1 ! -name docker ! -name docker.exe -exec rm -rf {} +
  ls -l "$output/$rid"
  echo "::endgroup::" >&2
done
