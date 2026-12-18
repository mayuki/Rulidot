#!/usr/bin/env bash
# Packs Rulidot's NuGet packages (README.md, Packages) into a directory.
#
#   eng/pack.sh [OUTPUT] [MSBUILD ARGS...]
#
#   eng/pack.sh artifacts/packages -p:Version=0.1.0
#
# OUTPUT defaults to artifacts/packages. The projects are packed one by one: the solution has a Windows-only project
# (src/Rulidot.Desktop.Windows) that is not packed and does not build elsewhere. Rulidot.Aspire.Hosting takes the
# native builds of its docker that are in artifacts/docker-cli (eng/build-docker-cli.sh; or
# -p:RulidotDockerCliNativeDirectory=...), and has the framework-dependent one in any case.
#
# The CLIs (Rulidot.Cli, rulic) are tools of a package for each runtime identifier (eng/RulidotTool.targets, Native
# AOT): here the package that points to them and the framework-dependent one for any other machine (Rulidot.Cli.any,
# rulic.any). The native ones are packed on a machine of each operating system, by eng/pack-native-tool.sh. With
# RULIDOT_AOT=false the CLIs are one framework-dependent package each, as a .NET SDK before 10 installs them.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$root/artifacts/packages}"
[[ $# -gt 0 ]] && shift
mkdir -p "$output"
output="$(cd "$output" && pwd)"

projects=(
  Rulidot.Runtime
  Rulidot.Host
  Rulidot.Kernel
  Rulidot
  Rulidot.Containers
  Rulidot.Containers.DockerApi
  Rulidot.Aspire.Hosting
  Rulidot.Testcontainers
)
tools=(
  Rulidot.Cli
  Rulidot.Containers.Cli
)

for project in "${projects[@]}"; do
  echo "::group::pack $project" >&2
  dotnet pack "$root/src/$project/$project.csproj" -c Release -o "$output" "$@"
  echo "::endgroup::" >&2
done

for project in "${tools[@]}"; do
  echo "::group::pack $project" >&2
  if [[ "${RULIDOT_AOT:-true}" == "false" ]]; then
    dotnet pack "$root/src/$project/$project.csproj" -c Release -o "$output" "$@"
  else
    dotnet pack "$root/src/$project/$project.csproj" -c Release -o "$output" -p:RulidotAot=true "$@"
    dotnet pack "$root/src/$project/$project.csproj" -c Release -r any -o "$output" -p:RulidotAot=true "$@"
  fi
  echo "::endgroup::" >&2
done

ls -l "$output"
