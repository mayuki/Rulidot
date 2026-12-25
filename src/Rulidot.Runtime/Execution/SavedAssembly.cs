using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Execution;

/// <summary>What a saved assembly says of itself (<see cref="SavedAssembly.ReadInfo"/>).</summary>
/// <param name="Id">Identifies the module and the runtime's source that it was compiled from and for (<see cref="SavedAssembly.GetId"/>).</param>
/// <param name="RuntimeSourceHash">The <see cref="SavedAssembly.RuntimeSourceHash"/> of the runtime that it was compiled for.</param>
public sealed record SavedAssemblyInfo(string Id, string RuntimeSourceHash)
{
    /// <summary>Whether this process's runtime is the one that the assembly was compiled for: only then it loads (<see cref="SavedAssembly.Load"/>).</summary>
    public bool IsCurrent => RuntimeSourceHash == SavedAssembly.RuntimeSourceHash;
}

/// <summary>
/// An assembly that Rilica compiled for this runtime (<c>rilica compile --rulidot-runtime</c>, which
/// eng/update-kernel runs), with all that running it takes: the code, and the description of the module that the code
/// is of. Rilica writes, and this class and <see cref="WasmBinding"/> read:
/// <list type="bullet">
/// <item><c>Wasm.State</c>: the state of an instance (the memory, the table, the globals, the imports), as static fields
/// of a static class or as an object's (<see cref="CompiledModule.HasStateObject"/>), and what the assembly was made
/// of in literal fields.</item>
/// <item><c>Wasm.Binding</c>: the <see cref="WasmBinding"/> of the code.</item>
/// <item>The resource <c>Wasm.Module</c>: the module without its code, in WebAssembly's binary format
/// (<see cref="WasmModule"/>).</item>
/// <item><c>Wasm.F{n}</c>: the functions, as static methods named as the module names them.</item>
/// </list>
/// The code runs only on a guarded memory (<see cref="LinearMemory.TryAllocateGuarded"/>): it does not check the
/// addresses it accesses.
/// </summary>
public static class SavedAssembly
{
    private const string StateNamespace = "Wasm", StateName = "State", StateTypeName = $"{StateNamespace}.{StateName}";
    private const string BindingTypeName = "Wasm.Binding";
    private const string ModuleResourceName = "Wasm.Module";

    // The literal fields of Wasm.State: the assembly's ID, the runtime it was compiled for, whether its code runs on a
    // guarded memory, and the import modules bound when it was compiled with their types ("module=Namespace.Type;...")
    private const string IdFieldName = "__compilation", RuntimeFieldName = "__moduleCompiler", GuardedMemoryFieldName = "__guardedMemory",
        StaticImportsFieldName = "StaticImports";

    // The ID of the assembly that a module was opened from
    private static readonly ConditionalWeakTable<WasmModule, string> s_ids = [];

    /// <summary>
    /// A SHA-256 of the source of this assembly (Rulidot.Runtime: what a saved assembly's code is written against), with
    /// line endings normalized, computed by the build. Without it (a build outside the project), the assembly's MVID,
    /// which identifies this very build.
    /// </summary>
    /// <remarks>Rilica reads it of the assembly too, by the same metadata key: the key keeps its name.</remarks>
    public static string RuntimeSourceHash { get; } =
        typeof(SavedAssembly).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Rulidot.CompilerSourceHash" && !string.IsNullOrEmpty(a.Value))?.Value
        ?? $"mvid:{typeof(SavedAssembly).Module.ModuleVersionId:N}";

    /// <summary>
    /// The description of the module that a saved assembly holds, for <see cref="Load"/>. Its bytes are the assembly's
    /// own, where the assembly is: they are neither read nor copied. Null for an assembly that is no saved one.
    /// </summary>
    public static WasmModule? OpenModule(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (assembly.GetType(StateTypeName)?.GetField(IdFieldName)?.GetRawConstantValue() is not string id
            || assembly.GetManifestResourceStream(ModuleResourceName) is not { } stream) return null;
        ReadOnlyMemory<byte> bytes;
        if (stream is UnmanagedMemoryStream mapped)
            bytes = new MappedBytes(assembly, mapped).Memory;
        else
        {
            using (stream)
            {
                byte[] copy = new byte[stream.Length];
                stream.ReadExactly(copy);
                bytes = copy;
            }
        }
        var module = WasmModule.Open(bytes);
        s_ids.Add(module, id);
        return module;
    }

    // The bytes of a resource where the assembly has them, for as long as the assembly is there (which this keeps)
    private sealed unsafe class MappedBytes(Assembly assembly, UnmanagedMemoryStream stream) : System.Buffers.MemoryManager<byte>
    {
        private readonly Assembly _assembly = assembly;
        private readonly byte* _start = stream.PositionPointer;
        private readonly int _length = checked((int)(stream.Length - stream.Position));

        public override Span<byte> GetSpan() => new(_start, _length);
        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => new(_start + elementIndex);
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    /// <summary>
    /// The ID of the assembly that <paramref name="module"/> was opened from (<see cref="OpenModule"/>): the same for
    /// every copy of what Rilica compiled of one module for one source of the runtime. It names the caches of what is
    /// made of the assembly.
    /// </summary>
    /// <exception cref="ArgumentException">The module was not opened from a saved assembly.</exception>
    public static string GetId(WasmModule module)
        => s_ids.TryGetValue(module, out string? id) ? id : throw new ArgumentException("the module was not opened from a saved assembly", nameof(module));

    /// <summary>Binds a saved assembly (which the caller loaded) to the module it holds: the one opened from it, or from another load of the same assembly.</summary>
    /// <exception cref="InvalidDataException">The assembly is not a saved one, is one of another module, or was compiled for another source of this runtime.</exception>
    public static CompiledModule Load(WasmModule module, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(assembly);
        string name = assembly.GetName().Name ?? "the assembly";
        var stateType = assembly.GetType(StateTypeName) ?? throw new InvalidDataException($"{name} has no {StateTypeName}");
        if (Literal(RuntimeFieldName) as string != RuntimeSourceHash)
            throw new InvalidDataException($"{name} was compiled for another source of {typeof(SavedAssembly).Assembly.GetName().Name}");
        if (Literal(IdFieldName) as string != GetId(module)) throw new InvalidDataException($"{name} was not compiled from this module");
        if (Literal(GuardedMemoryFieldName) is not true) throw new InvalidDataException($"{name} was not compiled for a guarded memory");

        // Imports bound when the module was compiled: the types are to be in this very assembly, where the code calls them
        var staticImports = new Dictionary<string, Type>(StringComparer.Ordinal);
        if (Literal(StaticImportsFieldName) is string { Length: > 0 } bound)
        {
            foreach (string pair in bound.Split(';'))
            {
                int eq = pair.IndexOf('=');
                staticImports[pair[..eq]] = assembly.GetType(pair[(eq + 1)..])
                    ?? throw new InvalidDataException($"{name} calls the imports of \"{pair[..eq]}\" as methods of {pair[(eq + 1)..]}, which is not in it");
            }
        }

        var binding = (WasmBinding)Activator.CreateInstance(assembly.GetType(BindingTypeName)
            ?? throw new InvalidDataException($"{name} has no {BindingTypeName}"))!;
        return new CompiledModule(module, stateType, binding, CanonicalTypeIds(module), staticImports);

        object? Literal(string field) => stateType.GetField(field)?.GetRawConstantValue();
    }

    /// <summary>
    /// The IDs of the module's function types, which an indirect call compares: types that are the same in structure share
    /// one, and the IDs count up in the order of the types. The assembly's code has them as constants, by the same rule.
    /// </summary>
    private static int[] CanonicalTypeIds(WasmModule module)
    {
        var ids = new Dictionary<FuncType, int>();
        int[] canonical = new int[module.Types.Count];
        for (int i = 0; i < canonical.Length; i++)
        {
            if (!ids.TryGetValue(module.Types[i], out int id)) ids.Add(module.Types[i], id = ids.Count);
            canonical[i] = id;
        }
        return canonical;
    }

    /// <summary>Reads what a saved assembly's file says of itself, without loading it.</summary>
    /// <returns>Null when the file is not a saved assembly.</returns>
    public static SavedAssemblyInfo? ReadInfo(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return null;
            var md = pe.GetMetadataReader();
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                if (!md.StringComparer.Equals(type.Name, StateName) || !md.StringComparer.Equals(type.Namespace, StateNamespace)) continue;
                string? id = null, runtime = null;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if (field.GetDefaultValue() is not { IsNil: false } constantHandle) continue;
                    var constant = md.GetConstant(constantHandle);
                    if (constant.TypeCode != ConstantTypeCode.String) continue;
                    var blob = md.GetBlobReader(constant.Value);
                    if (md.StringComparer.Equals(field.Name, IdFieldName)) id = blob.ReadUTF16(blob.Length);
                    else if (md.StringComparer.Equals(field.Name, RuntimeFieldName)) runtime = blob.ReadUTF16(blob.Length);
                }
                return id is null || runtime is null ? null : new SavedAssemblyInfo(id, runtime);
            }
            return null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
}
