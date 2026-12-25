using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Test;

/// <summary>
/// A saved assembly as Rilica lays one out (<see cref="SavedAssembly"/>), with <c>Wasm.State</c>'s literals and the
/// module's description, whose <c>Wasm.Binding</c> is <see cref="TestBinding"/>: it runs no code of a module, and tells
/// what the runtime asked of it.
/// </summary>
internal sealed record TestAssembly(byte[] Description)
{
    public string Id { get; init; } = "a module";
    public string RuntimeSourceHash { get; init; } = SavedAssembly.RuntimeSourceHash;
    public bool GuardedMemory { get; init; } = true;
    /// <summary>Whether the code takes its instance's state as an object: <c>Wasm.State</c> is then a class to make objects of, else a static one.</summary>
    public bool HasStateObject { get; init; } = true;
    public string StaticImports { get; init; } = "";
    /// <summary>A type of the assembly for <see cref="StaticImports"/> to name.</summary>
    public string? ProviderType { get; init; }

    public byte[] Build()
    {
        const TypeAttributes staticClass = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed;
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Rulidot.Test.Saved"), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("Rulidot.Test.Saved.dll");
        var state = module.DefineType("Wasm.State", HasStateObject ? TypeAttributes.Public | TypeAttributes.Sealed : staticClass);
        Literal("__compilation", Id);
        Literal("__moduleCompiler", RuntimeSourceHash);
        Literal("__guardedMemory", GuardedMemory);
        Literal("StaticImports", StaticImports);
        state.CreateType();
        var binding = module.DefineType("Wasm.Binding", TypeAttributes.Public | TypeAttributes.Sealed, HasStateObject ? typeof(TestBinding) : typeof(StaticTestBinding));
        binding.DefineDefaultConstructor(MethodAttributes.Public);
        binding.CreateType();
        if (ProviderType is not null) module.DefineType(ProviderType, staticClass).CreateType();

        var metadata = assembly.GenerateMetadata(out var il, out var fieldData);
        var resources = new BlobBuilder();
        resources.WriteInt32(Description.Length);
        resources.WriteBytes(Description);
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString("Wasm.Module"), default, 0);
        var file = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), il, fieldData, resources).Serialize(file);
        return file.ToArray();

        void Literal(string name, object value)
            => state.DefineField(name, value.GetType(), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal).SetConstant(value);
    }

    /// <summary>The assembly, loaded into a context of its own.</summary>
    public Assembly Load() => new AssemblyLoadContext("Rulidot.Test.Saved", isCollectible: true).LoadFromStream(new MemoryStream(Build()));

    /// <summary>The assembly, loaded and bound to the module it holds.</summary>
    public CompiledModule Open()
    {
        var assembly = Load();
        return SavedAssembly.Load(SavedAssembly.OpenModule(assembly)!, assembly);
    }

    public static CompiledModule Open(WasmModuleBuilder module) => new TestAssembly(module.Build()).Open();
}

/// <summary>
/// The binding of a <see cref="TestAssembly"/>. The module's functions, imported and defined, are of i32 to i32: an
/// import is called as a <see cref="Func{Int32, Int32}"/>, and an export of the function n returns what the import 0
/// returns, plus n.
/// </summary>
public unsafe class TestBinding : WasmBinding
{
    /// <summary>The state that the runtime set for an instance.</summary>
    public sealed class State
    {
        public nint Memory;
        public ulong Size, AddressMask;
        public ulong[] Limits = [];
        public readonly Dictionary<int, Delegate> Imports = [];
        public readonly Dictionary<int, (string Message, long Value, bool Returns)> Stubs = [];
        public readonly SortedDictionary<int, object> Globals = [];
        public FunctionTable? Table;
        public nint TableAddress;
        public byte[]?[]? PassiveData;
        public int Starts;
    }

    /// <summary>The instances' states, in the order of the instances.</summary>
    public List<State> States { get; } = [];

    /// <summary>Whether an import can be a stub: Rilica makes none for a function of several results.</summary>
    public bool HasStubs { get; set; } = true;

    /// <summary>What a function's entry point is given as.</summary>
    public static nint EntryOf(int function) => 0x1000 + function;

    public override object? NewState()
    {
        States.Add(new State());
        return States[^1];
    }

    private protected virtual State Of(object? state) => (State)state!;

    public override void SetMemory(object? state, byte* memory, ulong size, ulong limit1, ulong limit2, ulong limit4, ulong limit8, ulong addressMask)
    {
        var s = Of(state);
        (s.Memory, s.Size, s.Limits, s.AddressMask) = ((nint)memory, size, [limit1, limit2, limit4, limit8], addressMask);
    }

    public override bool SetImport(object? state, int import, Delegate function)
    {
        if (function is not Func<int, int>) return false;
        Of(state).Imports[import] = function;
        return true;
    }

    public override Type? ImportType(int import) => typeof(Func<int, int>);

    public override bool SetImportStub(object? state, int import, string message, long value, bool returns)
    {
        if (HasStubs) Of(state).Stubs[import] = (message, value, returns);
        return HasStubs;
    }

    public override void OpenStaticImports(object? state, Dictionary<string, object> opened) => opened["bound"] = this;

    public override object GetGlobal(object? state, int global) => Of(state).Globals[global];

    public override void SetGlobal(object? state, int global, object value) => Of(state).Globals[global] = value;

    public override void Fill(nint[] functions)
    {
        for (int i = 0; i < functions.Length; i++) functions[i] = EntryOf(i);
    }

    public override void SetTable(object? state, FunctionTable table, nint address) => (Of(state).Table, Of(state).TableAddress) = (table, address);

    public override void SetPassiveData(object? state, byte[]?[] data) => Of(state).PassiveData = data;

    public override void Start(object? state) => Of(state).Starts++;

    public override Delegate? Export(object? state, int export)
    {
        var s = Of(state);
        return (Func<int, int>)(x => ((Func<int, int>)s.Imports[0])(x) + export);
    }

    public override void Clear(object? state) { }
}

/// <summary>The binding of code whose state is static fields: the runtime is given no state object.</summary>
public class StaticTestBinding : TestBinding
{
    public override object? NewState()
    {
        base.NewState();
        return null;
    }

    private protected override State Of(object? state)
    {
        Assert.Null(state);
        return States[^1];
    }
}
