using System.Reflection;
using System.Runtime.CompilerServices;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host;

/// <summary>
/// A kernel's saved assembly that is linked into the application instead of loaded by it: what a process has that
/// can neither load an assembly nor compile one (Native AOT). The application references the saved assembly
/// (<c>kernel/unkernel.cil.dll</c>), keeps all of it (<c>TrimmerRootAssembly</c>: the host finds the kernel's
/// functions by their names) and names it in its own assembly's metadata (<see cref="MetadataKey"/>: the saved
/// assembly's name, which is its file's as eng/update-kernel leaves it, <c>unkernel.cil.dll</c>). The compiler that
/// makes the application's code then makes the kernel's with it: nothing is loaded, compiled or bound to its
/// callers when a machine starts.
/// </summary>
/// <remarks>
/// The kernel's code keeps its instance's state in static fields, and a linked assembly is there once: such a
/// process runs one machine at a time, on one CPU (every CPU of an SMP kernel is an instance of its own). A machine
/// that is taken apart leaves the kernel for the next. The linked assembly must be the one that was saved from the
/// kernel file; where it keeps the kernel's module and the file is noted as that one, nothing of the file is read
/// (<see cref="KeptModule"/>).
/// </remarks>
internal static class LinkedKernel
{
    /// <summary>The key of the assembly metadata by which an application names the kernel assembly that is linked into it.</summary>
    public const string MetadataKey = "Rulidot.LinkedKernel";

    private static readonly Lock s_lock = new();
    private static CompiledModule? s_bound;
    private static bool s_taken;

    /// <summary>Whether this process can run only a kernel that is linked into it: it has no way to load or compile one.</summary>
    public static bool IsTheOnlyWay => !RuntimeFeature.IsDynamicCodeSupported;

    private static Assembly? s_assembly;
    private static WasmModule? s_kept;
    private static bool s_asked;
    private static int s_keptOf;

    private static Assembly Linked()
    {
        if (s_assembly is { } linked) return linked;
        const string how = $"the application references the kernel's saved assembly, keeps all of it (TrimmerRootAssembly) and names it in its assembly metadata ({MetadataKey})";
        string name = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == MetadataKey)?.Value
            ?? throw new PlatformNotSupportedException($"this process can neither load nor compile a kernel (Native AOT), and names none that is linked into it: {how}");
        try
        {
            return s_assembly = Assembly.Load(new AssemblyName(name));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException($"this process can neither load nor compile a kernel (Native AOT), and the kernel it names, {name}, is not linked into it: {how}", ex);
        }
    }

    /// <summary>
    /// The module that the linked kernel keeps (<see cref="WasmCompilerOptions.KeepModule"/>), when the kernel it
    /// was saved from is the one of this length and these digests (<see cref="ModuleIdentity.PieceDigests"/>: a
    /// kernel file's, as somebody noted them): the kernel file is then not read. Null where no kernel is linked
    /// in, it keeps no module, or it is another's.
    /// </summary>
    public static WasmModule? KeptModule(long length, string pieceDigests)
        => KeptModule() is { } kept && s_keptOf == length && WasmCompiler.GetIdentity(kept).PieceDigests == pieceDigests ? kept : null;

    /// <summary>The module that the linked kernel keeps, whatever kernel file there is: for a process that has none. Null where no kernel is linked in or it keeps no module.</summary>
    public static WasmModule? KeptModule()
    {
        if (!IsTheOnlyWay) return null;
        lock (s_lock)
        {
            if (!s_asked)
            {
                s_asked = true;
                try { s_kept = WasmCompiler.OpenKeptModule(Linked(), out s_keptOf); }
                catch (PlatformNotSupportedException) { }
            }
            return s_kept;
        }
    }

    /// <summary>The linked kernel for a machine of <paramref name="module"/>, until <see cref="Return"/> gives it back.</summary>
    /// <exception cref="PlatformNotSupportedException">No kernel is linked into the application.</exception>
    /// <exception cref="InvalidOperationException">Another machine of the process has it.</exception>
    /// <exception cref="InvalidDataException">The linked kernel was not saved from this kernel file by this build of the compiler.</exception>
    public static CompiledModule Take(WasmModule module)
    {
        lock (s_lock)
        {
            if (s_taken) throw new InvalidOperationException("this application has its kernel linked in, of which there is one instance: it runs one machine at a time");
            if (s_bound is null || !ReferenceEquals(s_bound.Module, module))
            {
                s_bound = WasmCompiler.Load(module, Linked());
            }
            s_taken = true;
            return s_bound;
        }
    }

    /// <summary>Gives the linked kernel back for the next machine, its instance released; false for a module that is not it.</summary>
    public static bool Return(CompiledModule compiled)
    {
        lock (s_lock)
        {
            if (!ReferenceEquals(compiled, s_bound)) return false;
            compiled.MarkReleased();
            s_taken = false;
            return true;
        }
    }
}
