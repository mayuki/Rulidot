using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Execution;

/// <summary>
/// A saved assembly bound to the module it holds (<see cref="SavedAssembly.Load"/>): what
/// <see cref="WasmInstance.Instantiate"/> makes instances of.
/// </summary>
public sealed class CompiledModule
{
    private int _instantiated;

    internal CompiledModule(WasmModule module, Type stateType, WasmBinding binding, int[] canonicalTypeIds, IReadOnlyDictionary<string, Type> staticImports)
    {
        Module = module;
        StateType = stateType;
        Binding = binding;
        CanonicalTypeIds = canonicalTypeIds;
        StaticImports = staticImports;
    }

    /// <summary>The description of the module: its types, imports, exports, table, globals and data.</summary>
    public WasmModule Module { get; }

    /// <summary>The assembly's class of an instance's state (<c>Wasm.State</c>).</summary>
    public Type StateType { get; }

    /// <summary>
    /// Whether the code takes its instance's state (the memory, the table, the globals and the imports) as an object
    /// that every function has as its last argument: any number of instances then run the one code, as the CPUs of an
    /// SMP kernel do, for a register and a load per access. False: the state is static fields, which the code reads
    /// at fixed addresses, and the module has one instance at a time.
    /// </summary>
    /// <remarks>(a static class is abstract and sealed; with a state object per instance, the class is one to make objects of)</remarks>
    public bool HasStateObject => !StateType.IsAbstract;

    /// <summary>
    /// The assembly's binding (<see cref="WasmBinding"/>): what instantiates the module and serves a host's calls
    /// of an instance, with nothing of the assembly's types looked up by name.
    /// </summary>
    public WasmBinding Binding { get; }

    /// <summary>By the module's type indices: the ID that a table's entry holds and an indirect call compares (<see cref="SavedAssembly.Load"/>).</summary>
    internal int[] CanonicalTypeIds { get; }

    /// <summary>
    /// The import modules whose functions the code calls as methods of a type in the assembly, by the module's name:
    /// nothing is bound for them when the module is instantiated, and an instance that has an object of the type gives
    /// it with <see cref="WasmInstance.GetStaticImports"/>.
    /// </summary>
    public IReadOnlyDictionary<string, Type> StaticImports { get; }

    /// <summary>The length of the module's function table (it does not grow), 0 without one.</summary>
    public int TableSize => Module.Tables.Count > 0 ? checked((int)Module.Tables[0].Limits.Min) : 0;

    /// <summary>
    /// Code that keeps its state in static fields backs exactly one instance; with a state object per instance there
    /// is no such limit (<see cref="HasStateObject"/>).
    /// </summary>
    internal void MarkInstantiated()
    {
        if (Interlocked.Exchange(ref _instantiated, 1) != 0 && !HasStateObject)
            throw new InvalidOperationException("this module has an instance already, whose state is in static fields; load the assembly again for another instance");
    }

    /// <summary>
    /// The module's instance is gone: no thread runs its code, and its state (the static fields of the assembly) is the
    /// caller's to clear. The module can then be instantiated again as it is, without loading its assembly anew.
    /// </summary>
    public void MarkReleased() => Volatile.Write(ref _instantiated, 0);
}
