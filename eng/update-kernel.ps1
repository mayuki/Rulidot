# Saves kernel/unkernel.cil.dll and kernel/unkernel.smp.cil.dll again: the repository's kernels for one CPU and for
# several (kernel/unkernel.link, LLVM bitcode linked by eng/build-kernel.sh), each compiled to CIL by Rilica for this
# checkout's Rulidot.Runtime and a guarded memory, with the kernel's CPU for guest code (kernel/cpu) and its drivers
# (kernel/modules) in the same assembly (eng/kernel-modules). It needs neither clang nor Linux's sources. The first run
# fetches the commit of Rilica that upstream/manifest.json pins (RILICA_DIR names a checkout to use instead).
#
#   eng/update-kernel.ps1 [-NoProfile]
#
# Run it after eng/build-kernel.sh (on Linux), and after a change to src/Rulidot.Runtime, kernel/cpu or kernel/modules:
# the host runs the kernel from these assemblies alone, and refuses them where they are of other sources than it is
# (the integration tests TheRepositorysKernelAssemblyIsCurrent, TheRepositorysSmpKernelAssemblyIsCurrent and
# TheRepositorysKernelAssembliesHoldTheKernelsCpu report stale ones). It refuses a kernel file that is not the one
# upstream/manifest.json names (kernel.sha256). Then it makes the profile of the Native AOT executables again
# (eng/aot-pgo.mibc, by eng/aot-pgo.cs: about a minute), which is of the code it was counted on and so of these
# assemblies. -NoProfile leaves that out, for a kernel to try a change with: run it in full before a commit. Commit
# kernel/, eng/aot-pgo.mibc and upstream/manifest.json together.
param([switch]$NoProfile)
$ErrorActionPreference = 'Stop'
# On the projects' TargetFramework's runtime where it is installed, whatever newer one is there
$env:DOTNET_ROLL_FORWARD = 'Major'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw "restoring ILRepack failed ($LASTEXITCODE)" }
    dotnet run --project eng/kernel-modules -c Release -- --standard --output kernel
    if ($LASTEXITCODE -ne 0) { throw "compiling the kernel failed ($LASTEXITCODE): kernel/ is as it was" }
    if ($NoProfile) { return }
    # The profile of the Native AOT executables (eng/LinkedKernel.targets), counted on the assemblies just saved: the
    # workloads run the build that the publish compiles, which links them
    dotnet run --file eng/aot-pgo.cs -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "the kernel's assemblies are saved, but the profile of the Native AOT executables is not made again ($LASTEXITCODE): run dotnet run --file eng/aot-pgo.cs -c Release"
    }
}
finally {
    Pop-Location
    Remove-Item Env:DOTNET_ROLL_FORWARD
}
