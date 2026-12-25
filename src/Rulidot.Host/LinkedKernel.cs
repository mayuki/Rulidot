using System.Reflection;
using System.Runtime.CompilerServices;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host;

/// <summary>
/// A kernel's saved assembly that is linked into the application instead of loaded by it: what a process has that
/// loads no assembly (Native AOT). The application references the saved assembly
/// (<c>kernel/unkernel.cil.dll</c>), keeps all of it (<c>TrimmerRootAssembly</c>) and names it in its own assembly's metadata (<see cref="MetadataKey"/>: the saved
/// assembly's name, which is its file's as eng/update-kernel leaves it, <c>unkernel.cil.dll</c>). The compiler that
/// makes the application's code then makes the kernel's with it: nothing is loaded, compiled or bound to its
/// callers when a machine starts. The SMP kernel's saved assembly (<c>kernel/unkernel.smp.cil.dll</c>) may be linked
/// beside it the same way (<see cref="SmpMetadataKey"/>), for machines of more than one CPU.
/// </summary>
/// <remarks>
/// Each linked kernel is reserved for one machine at a time. UP keeps its state in static fields.
/// SMP passes a state object per CPU. Both open a fresh CPU module on each instantiation.
/// Disposing the machine releases the reservation.
/// </remarks>
internal static class LinkedKernel
{
    /// <summary>The key of the assembly metadata by which an application names the kernel assembly that is linked into it.</summary>
    public const string MetadataKey = "Rulidot.LinkedKernel";

    /// <summary>The key of the assembly metadata by which an application names the SMP kernel's assembly that is linked into it beside the kernel's.</summary>
    public const string SmpMetadataKey = "Rulidot.LinkedKernel.Smp";

    private static readonly Lock s_lock = new();
    private static readonly Linked s_up = new(MetadataKey), s_smp = new(SmpMetadataKey);

    /// <summary>Whether this process can run only a kernel that is linked into it: it has no way to load one.</summary>
    public static bool IsTheOnlyWay => !RuntimeFeature.IsDynamicCodeSupported;

    // One of the linked kernels: its assembly, its module, and the compiled module a machine has of it
    private sealed class Linked(string key)
    {
        public string Key { get; } = key;
        public Assembly? Assembly;
        public WasmModule? Module;
        public bool Asked;
        public CompiledModule? Bound;
        public bool Taken;
    }

    private const string How = $"the application references the kernel's saved assembly, keeps all of it (TrimmerRootAssembly) and names it in its assembly metadata ({MetadataKey}; {SmpMetadataKey} for the SMP kernel's)";

    private static string? NameOf(Linked linked)
        => Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == linked.Key)?.Value;

    private static Assembly AssemblyOf(Linked linked)
    {
        if (linked.Assembly is { } assembly) return assembly;
        string name = NameOf(linked)
            ?? throw new PlatformNotSupportedException(linked == s_smp
                ? $"this process can load no kernel (Native AOT), and has no SMP kernel linked into it: it runs machines of one CPU ({How})"
                : $"this process can load no kernel (Native AOT), and names none that is linked into it: {How}");
        try
        {
            return linked.Assembly = Assembly.Load(new AssemblyName(name));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException($"this process can load no kernel (Native AOT), and the kernel it names, {name}, is not linked into it: {How}", ex);
        }
    }

    private static WasmModule? ModuleOf(Linked linked)
    {
        if (!IsTheOnlyWay) return null;
        lock (s_lock)
        {
            if (!linked.Asked)
            {
                linked.Asked = true;
                if (linked == s_up || NameOf(linked) is not null)
                {
                    try { linked.Module = SavedAssembly.OpenModule(AssemblyOf(linked)); }
                    catch (PlatformNotSupportedException) { }
                }
            }
            return linked.Module;
        }
    }

    /// <summary>The linked kernel's module. Null where no kernel is linked in.</summary>
    public static WasmModule? Module() => ModuleOf(s_up);

    /// <summary>The module of the SMP kernel that is linked beside the kernel (eng/update-kernel makes the two of one build). Null where no SMP kernel is linked in.</summary>
    public static WasmModule? SmpModule() => ModuleOf(s_smp);

    /// <summary>The linked kernel for a machine of <paramref name="module"/> (the SMP kernel's for an SMP kernel), until <see cref="Return"/> gives it back.</summary>
    /// <exception cref="PlatformNotSupportedException">No kernel, or no SMP kernel for an SMP module, is linked into the application.</exception>
    /// <exception cref="InvalidOperationException">Another machine of the process has it.</exception>
    /// <exception cref="InvalidDataException">The linked kernel was made for other sources of Rulidot.Runtime than this build's.</exception>
    public static CompiledModule Take(WasmModule module)
    {
        var linked = KernelHost.IsSmpKernel(module) ? s_smp : s_up;
        lock (s_lock)
        {
            if (linked.Taken) throw new InvalidOperationException($"this application has its {(linked == s_smp ? "SMP " : "")}kernel linked in, of which there is one: it runs one machine of it at a time");
            if (linked.Bound is null || !ReferenceEquals(linked.Bound.Module, module))
            {
                linked.Bound = SavedAssembly.Load(module, AssemblyOf(linked));
            }
            linked.Taken = true;
            return linked.Bound;
        }
    }

    /// <summary>Gives the linked kernel back for the next machine, its instance released; false for a module that is not it.</summary>
    public static bool Return(CompiledModule compiled)
    {
        lock (s_lock)
        {
            foreach (var linked in (ReadOnlySpan<Linked>)[s_up, s_smp])
            {
                if (!ReferenceEquals(compiled, linked.Bound)) continue;
                compiled.MarkReleased();
                linked.Taken = false;
                return true;
            }
            return false;
        }
    }
}
