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

    /// <summary>A kernel as WebAssembly, for what the host does with one: it compiles it. The repository has none.</summary>
    public static string WasmOrSkip()
    {
        string kernel = FindOrSkip();
        Assert.SkipUnless(File.Exists(kernel), "there is no kernel as WebAssembly (RULIDOT_KERNEL names one)");
        return kernel;
    }

    /// <summary>The module of a kernel's file, or the one its saved assembly keeps.</summary>
    public static WasmModule Module(string kernel)
        => File.Exists(kernel) ? WasmModule.Parse(File.ReadAllBytes(kernel)) : KeptOrSkip(KernelAssembly.GetPath(kernel));

    /// <summary>The module of the SMP kernel that several CPUs run.</summary>
    public static WasmModule SmpModuleOrSkip(string kernel)
    {
        if (!File.Exists(kernel)) return KeptOrSkip(KernelAssembly.GetSmpPath(kernel));
        byte[]? smp = KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(kernel));
        Assert.SkipWhen(smp is null, "this kernel file carries no SMP kernel");
        return WasmModule.Parse(smp);
    }

    private static WasmModule KeptOrSkip(string assembly)
    {
        Assert.SkipUnless(File.Exists(assembly), $"{assembly} is missing: run eng/update-kernel");
        var kept = KernelHost.KeptModule(assembly);
        Assert.SkipWhen(kept is null, $"{assembly} keeps no module: run eng/update-kernel to save it again");
        return kept;
    }
}
