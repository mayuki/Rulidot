#!/usr/bin/env bash
# Saves kernel/unkernel.cil.dll and kernel/unkernel.smp.cil.dll again: the repository's kernels for one CPU and for
# several (kernel/unkernel.link, LLVM bitcode linked by eng/build-kernel.sh), each compiled to CIL by Rilica for this
# checkout's Rulidot.Runtime and a guarded memory, with the kernel's CPU for guest code (kernel/cpu) and its drivers
# (kernel/modules) in the same assembly (eng/kernel-modules). It needs neither clang nor Linux's sources. The first run
# fetches the commit of Rilica that upstream/manifest.json pins (RILICA_DIR names a checkout to use instead).
#
#   eng/update-kernel.sh [--no-profile]
#
# Run it after eng/build-kernel.sh, and after a change to src/Rulidot.Runtime, kernel/cpu or kernel/modules: the host
# runs the kernel from these assemblies alone, and refuses them where they are of other sources than it is (the
# integration tests TheRepositorysKernelAssemblyIsCurrent, TheRepositorysSmpKernelAssemblyIsCurrent and
# TheRepositorysKernelAssembliesHoldTheKernelsCpu report stale ones). It refuses a kernel file that is not the one
# upstream/manifest.json names (kernel.sha256). Then it makes the profile of the Native AOT executables again
# (eng/aot-pgo.mibc, by eng/aot-pgo.cs: about a minute), which is of the code it was counted on and so of these
# assemblies. --no-profile leaves that out, for a kernel to try a change with: run it in full before a commit. Commit
# kernel/, eng/aot-pgo.mibc and upstream/manifest.json together.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
case "$*" in
  "") profile=1 ;;
  --no-profile) profile= ;;
  *) echo "usage: eng/update-kernel.sh [--no-profile]" >&2; exit 2 ;;
esac
# On the projects' TargetFramework's runtime where it is installed, whatever newer one is there
export DOTNET_ROLL_FORWARD=Major
cd "$root"
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- --standard --output kernel
[[ -n "$profile" ]] || exit 0
# The profile of the Native AOT executables (eng/LinkedKernel.targets), counted on the assemblies just saved: the
# workloads run the build that the publish compiles, which links them
if ! dotnet run --file eng/aot-pgo.cs -c Release; then
  echo "the kernel's assemblies are saved, but the profile of the Native AOT executables is not made again: run" >&2
  echo "  dotnet run --file eng/aot-pgo.cs -c Release" >&2
  exit 1
fi
