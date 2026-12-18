#!/usr/bin/env bash
# Saves kernel/unkernel.cil.dll and kernel/unkernel.smp.cil.dll again: the repository's kernel (kernel/unkernel.wasm,
# built by eng/build-kernel.sh) and the SMP kernel that file carries as a patch, which several CPUs run, each
# compiled to CIL by this checkout's Rulidot.Runtime, for a guarded memory, and with the kernel's CPU for guest
# code (kernel/cpu, as this checkout builds it) put into the same assembly: the kernel and its CPU are one file.
# Run it after eng/build-kernel.sh, or when Rulidot.Runtime or kernel/cpu has changed and the saved assemblies
# should be current again (the integration tests TheRepositorysKernelAssemblyIsCurrent,
# TheRepositorysSmpKernelAssemblyIsCurrent and TheRepositorysKernelAssembliesHoldTheKernelsCpu report stale ones). It refuses
# a kernel file that is not the one upstream/manifest.json names (kernel.sha256). Then it makes the profile of the
# Native AOT executables again (eng/aot-pgo.mibc, by eng/aot-pgo.cs: about a minute), which is of the code it was
# counted on and so of these assemblies. Commit kernel/, eng/aot-pgo.mibc and upstream/manifest.json together.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
wasm="$root/kernel/unkernel.wasm"
want=$(sed -n '/^  "kernel": {/,/^  }/s/.*"sha256": "\(.*\)".*/\1/p' "$root/upstream/manifest.json")
have=$(sha256sum "$wasm" | cut -d' ' -f1)
if [[ "$have" != "$want" ]]; then
  echo "kernel/unkernel.wasm ($have) is not the kernel upstream/manifest.json names ($want):" >&2
  echo "  build it with eng/build-kernel.sh, which records its hash, or restore the file" >&2
  exit 1
fi
# On the oldest runtime the project supports (.NET 10): the assembly references the System.Private.CoreLib it is
# saved on, and one saved on a newer runtime would not load on an older one
export DOTNET_ROLL_FORWARD=Major
# Where that runtime is not installed, the roll forward runs the CLI on a newer one, and the assemblies saved are
# for that one, without a word: refused here instead, before anything is saved. Its version is the TargetFramework
# of Directory.Build.props, and it is looked for where dotnet looks (dotnet --list-runtimes)
major=$(sed -n 's|.*<TargetFramework>net\([0-9][0-9]*\)\.[0-9][0-9]*</TargetFramework>.*|\1|p' "$root/Directory.Build.props")
if [[ -z "$major" ]]; then
  echo "no TargetFramework of the form netN.M in Directory.Build.props: the runtime to save on is not known" >&2
  exit 1
fi
# (the list taken whole first: grep -q may end before dotnet has written it, which pipefail would count as no match)
runtimes=$(dotnet --list-runtimes)
if ! grep -q "^Microsoft\.NETCore\.App $major\." <<< "$runtimes"; then
  echo "no .NET $major runtime (Microsoft.NETCore.App $major.x) in dotnet --list-runtimes: the assemblies would be saved on a" >&2
  echo "  newer runtime, and reference a System.Private.CoreLib that .NET $major does not load. Install the .NET $major" >&2
  echo "  runtime beside the SDK, and run this again" >&2
  exit 1
fi
dotnet run --project "$root/src/Rulidot.Cli" -c Release -- --kernel "$wasm" --save-assembly "$root/kernel/unkernel.cil.dll" --cpu-in-assembly
dotnet run --project "$root/src/Rulidot.Cli" -c Release --no-build -- --kernel "$wasm" --cpus 2 --save-assembly "$root/kernel/unkernel.smp.cil.dll" --cpu-in-assembly
# The kernel's CPU into each: its assembly as the build above laid it beside the application (ILRepack, a tool
# of the build alone: .config/dotnet-tools.json)
bin="$root/src/Rulidot.Cli/bin/Release/net10.0"
runtime=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { v = $2; d = $3 } END { gsub(/[][]/, "", d); print d "/" v }')
(cd "$root" && dotnet tool restore)
for assembly in "$root/kernel/unkernel.cil.dll" "$root/kernel/unkernel.smp.cil.dll"; do
  (cd "$root" && dotnet tool run ilrepack "/out:$assembly.one" "/lib:$runtime" "/lib:$bin" "$assembly" "$bin/Rulidot.Kernel.Cpu.dll") > /dev/null
  mv "$assembly.one" "$assembly"
done
# The profile of the Native AOT executables (eng/LinkedKernel.targets), counted on the assemblies just saved: the
# workloads run the build that the publish compiles, which links them
if ! dotnet run --file "$root/eng/aot-pgo.cs" -c Release; then
  echo "the kernel's assemblies are saved, but the profile of the Native AOT executables is not made again: run" >&2
  echo "  dotnet run --file eng/aot-pgo.cs -c Release" >&2
  exit 1
fi
