using Rulidot.Host;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Test;

/// <summary>The kernels that the tests run: the repository's saved assemblies, or the kernel that RULIDOT_KERNEL names.</summary>
internal static class TestKernels
{
    public static string FindOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        return kernel;
    }

    /// <summary>The module of a kernel, which its assembly holds.</summary>
    public static WasmModule Module(string kernel) => KernelHost.OpenModule(KernelAssembly.GetPath(kernel));

    /// <summary>The module of the SMP kernel that several CPUs run.</summary>
    public static WasmModule SmpModuleOrSkip(string kernel)
    {
        string assembly = KernelAssembly.GetSmpPath(kernel);
        Assert.SkipUnless(File.Exists(assembly), $"{assembly} is missing: run eng/update-kernel");
        return KernelHost.OpenModule(assembly);
    }
}
