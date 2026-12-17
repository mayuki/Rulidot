using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host;

/// <summary>
/// The load context of a kernel assembly saved by <see cref="WasmCompiler.Save"/>. The generated code keeps its state in
/// static fields, so every instance needs its own copy of the assembly: one context per instance. (An SMP
/// kernel's code takes its state as an object, <see cref="WasmStateMode.Argument"/>: a machine's CPUs are instances
/// of one load, and a load is still one machine's at a time.)
/// </summary>
/// <remarks>
/// The context is not collectible: the runtime ignores ReadyToRun code in collectible contexts and would JIT-compile
/// the whole kernel instead (with the huge functions unoptimized).
/// <para>
/// It does the same to every load of an image but the first, whatever the context: an image's precompiled code
/// belongs to one module (the runtime's AcquireImage: "module already loaded in another assembly load context"), and
/// loads of one path share the image. So each load after the first is of a copy of the file, kept next to it.
/// </para>
/// <para>
/// That is for images with precompiled code. An assembly that is CIL only (the saved kernel assembly, as the
/// repository's <c>kernel/</c> has it) has none to lose: the JIT compiles every load of it, and every load is of the
/// file itself, so nothing is written next to it.
/// </para>
/// <para>
/// Since a context is never unloaded, a machine that has been taken apart (<see cref="KernelHost.TearDownAsync"/>)
/// hands its assembly back (<see cref="Return"/>), with its instance's static fields cleared, and the next machine of
/// the process that loads the same file takes it again instead of loading another copy: its code is compiled already
/// (and, being hot, recompiled at tier 1), and the process does not grow by a copy of the kernel's code per machine.
/// What is handed back is the compiled module, bound to its assembly as it is: a machine of the same parsed kernel
/// (a kernel file is parsed once for the process) takes it as it stands, and only one of another parse of the
/// file binds the assembly anew.
/// </para>
/// </remarks>
internal sealed class KernelLoadContext : AssemblyLoadContext
{
    private static readonly Assembly s_runtime = typeof(WasmCompiler).Assembly;
    private static readonly Dictionary<string, int> s_loads = new(StringComparer.OrdinalIgnoreCase);
    // Per file: the compiled modules of instances that have been released, for the next instances
    private static readonly Dictionary<string, Stack<CompiledModule>> s_released = new(StringComparer.OrdinalIgnoreCase);
    // Per file: a load that was started ahead of the first machine (Preload) and has not ended
    private static readonly Dictionary<string, Task> s_preloading = new(StringComparer.OrdinalIgnoreCase);
    private static int s_count, s_reused;

    /// <summary>The kernel assemblies loaded in this process (each in a context of its own).</summary>
    public static int Loads => Volatile.Read(ref s_count);

    /// <summary>How many times an assembly that had been handed back was taken again instead of loading one.</summary>
    public static int Reuses => Volatile.Read(ref s_reused);

    /// <summary>The assemblies handed back and not taken again yet.</summary>
    public static int Pooled
    {
        get { lock (s_released) return s_released.Values.Sum(stack => stack.Count); }
    }

    private KernelLoadContext() : base($"Rulidot kernel {Interlocked.Increment(ref s_count)}", isCollectible: false)
    {
    }

    /// <summary>
    /// Loads the kernel assembly at <paramref name="path"/> ahead of the first machine that will run it, on another
    /// thread, and keeps it as one that was handed back: the machine's start takes it loaded (and waits for a
    /// load that is still under way instead of loading the file a second time). Nothing is loaded when one waits
    /// already (a machine that was taken apart handed it back, or it was loaded ahead before), and a file that
    /// cannot be loaded is left for the machine's start to report.
    /// </summary>
    public static Task Preload(WasmModule module, string path)
    {
        path = Path.GetFullPath(path);
        lock (s_released)
        {
            if (s_released.TryGetValue(path, out var stack) && stack.Count > 0) return Task.CompletedTask;
            if (s_preloading.TryGetValue(path, out var running)) return running;
            var preload = new Task(() =>
            {
                try
                {
                    var compiled = LoadNew(module, path);
                    lock (s_released)
                    {
                        if (!s_released.TryGetValue(path, out var kept)) s_released[path] = kept = new();
                        kept.Push(compiled);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
                {
                }
                finally
                {
                    lock (s_released) s_preloading.Remove(path);
                }
            });
            s_preloading[path] = preload;
            preload.Start(TaskScheduler.Default);
            return preload;
        }
    }

    // Per file as it is (its path, length and time): the module it keeps, null for one that keeps none
    private static readonly Dictionary<string, WasmModule?> s_kept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The module that the kernel assembly at <paramref name="path"/> keeps
    /// (<see cref="WasmCompilerOptions.KeepModule"/>), for a machine to run the assembly with and no kernel file
    /// read. The assembly is loaded for it, as the machine's start would load it, bound to the module and kept as
    /// one that was handed back: the start takes it loaded. Null for an assembly that keeps no module (it is kept
    /// too, for a start to bind to its kernel file's module) or that this build of the compiler did not save.
    /// </summary>
    public static WasmModule? KeptModuleOf(string path)
    {
        path = Path.GetFullPath(path);
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        string key = $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        lock (s_kept)
        {
            if (s_kept.TryGetValue(key, out var known)) return known;
            WasmModule? kept = null;
            try
            {
                Assembly assembly;
                lock (s_released) assembly = (s_released.TryGetValue(path, out var stack) && stack.TryPeek(out var returned) ? returned.StateType.Assembly : null)!;
                bool loaded = assembly is null;
                assembly ??= LoadAssembly(path);
                kept = WasmCompiler.OpenKeptModule(assembly);
                if (loaded)
                {
                    if (kept is null) lock (s_released) s_unbound[path] = assembly;
                    else
                    {
                        var compiled = WasmCompiler.Load(kept, assembly);
                        lock (s_released)
                        {
                            if (!s_released.TryGetValue(path, out var stack)) s_released[path] = stack = new();
                            stack.Push(compiled);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
            {
                kept = null; // (the start says what is wrong with the file)
            }
            if (s_kept.Count >= 16) s_kept.Clear();
            return s_kept[key] = kept;
        }
    }

    // Per file: an assembly that was loaded to ask for its module and has none, for the load that binds it
    private static readonly Dictionary<string, Assembly> s_unbound = new(StringComparer.OrdinalIgnoreCase);

    /// <exception cref="InvalidDataException">The assembly was not compiled from this kernel by this build of Rulidot.</exception>
    public static CompiledModule Load(WasmModule module, string path)
    {
        path = Path.GetFullPath(path);
        Task? preloading;
        lock (s_released) s_preloading.TryGetValue(path, out preloading);
        // (the load that is under way is the one this machine was going to make)
        preloading?.Wait();
        while (TakeReturned(path) is { } returned)
        {
            if (ReferenceEquals(returned.Module, module))
            {
                Interlocked.Increment(ref s_reused);
                return returned;
            }
            try
            {
                var reused = WasmCompiler.Load(module, returned.StateType.Assembly);
                Interlocked.Increment(ref s_reused);
                return reused;
            }
            catch (InvalidDataException)
            {
                // Of another kernel or compiler (the file was replaced since it was loaded): not taken, nor kept
            }
        }
        return LoadNew(module, path);
    }

    private static CompiledModule LoadNew(WasmModule module, string path)
    {
        Assembly? unbound;
        lock (s_released) s_unbound.Remove(path, out unbound);
        return WasmCompiler.Load(module, unbound ?? LoadAssembly(path));
    }

    private static Assembly LoadAssembly(string path)
    {
        int load;
        lock (s_loads) s_loads[path] = load = s_loads.GetValueOrDefault(path) + 1;
        // Contexts are never unloaded, so a process that starts machine after machine keeps loading: past what one
        // machine's CPUs need, a load is of the image itself again (compiled by the JIT, as all were) and the cache
        // stays a few copies large
        string file = load == 1 || load > KernelHost.MaxCpus || !HasPrecompiledCode(path) ? path : CopyOf(path, load);
        return new KernelLoadContext().LoadFromAssemblyPath(file);
    }

    /// <summary>
    /// Takes back a compiled module that <see cref="Load"/> made from <paramref name="path"/>, for the next instance.
    /// Its instance must be released (<see cref="KernelHost.ReleaseState"/>) and no thread may run its code; a
    /// module of another origin is ignored.
    /// </summary>
    public static void Return(CompiledModule compiled, string path)
    {
        var assembly = compiled.StateType.Assembly;
        if (assembly.IsDynamic || GetLoadContext(assembly) is not KernelLoadContext) return;
        path = Path.GetFullPath(path);
        lock (s_released)
        {
            if (!s_released.TryGetValue(path, out var stack)) s_released[path] = stack = new();
            if (stack.Any(kept => kept.StateType.Assembly == assembly)) return;
            compiled.MarkReleased();
            stack.Push(compiled);
        }
    }

    private static CompiledModule? TakeReturned(string path)
    {
        lock (s_released) return s_released.TryGetValue(path, out var stack) && stack.TryPop(out var compiled) ? compiled : null;
    }

    /// <summary>Whether the assembly file is a ReadyToRun image: its CLI header then names a native header.</summary>
    private static bool HasPrecompiledCode(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            return pe.PEHeaders.CorHeader is { ManagedNativeHeaderDirectory.Size: > 0 };
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false; // the load itself says what is wrong with the file
        }
    }

    /// <summary>
    /// The file's copy for its <paramref name="load"/>th load in this process (kernel.2.dll for kernel.dll), made when
    /// there is none of the file as it is now. A copy, not a hard link: a link is the same file, which the system's
    /// loader may take for the image it already has (not tried).
    /// </summary>
    private static string CopyOf(string path, int load)
    {
        string copy = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.{load}{Path.GetExtension(path)}");
        var source = new FileInfo(path);
        try
        {
            var existing = new FileInfo(copy);
            if (existing.Exists && existing.Length == source.Length && existing.LastWriteTimeUtc == source.LastWriteTimeUtc) return copy;
            string temp = $"{copy}.{Guid.NewGuid():N}.tmp";
            File.Copy(path, temp);
            File.SetLastWriteTimeUtc(temp, source.LastWriteTimeUtc);
            try
            {
                File.Move(temp, copy, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No copy (a directory that cannot be written, or a stale copy another process runs): the image itself,
            // whose code the runtime compiles again for this load
            return path;
        }
    }

    // The generated code calls Rulidot.Runtime's helpers: bind it to the copy the host uses, whatever context that is in
    protected override Assembly? Load(AssemblyName assemblyName)
        => AssemblyName.ReferenceMatchesDefinition(assemblyName, s_runtime.GetName()) ? s_runtime : null;
}
