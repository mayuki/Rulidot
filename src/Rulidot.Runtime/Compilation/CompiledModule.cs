using System.Reflection;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Compilation;

/// <summary>A module compiled to CIL. Generated types are looked up by name.</summary>
public sealed class CompiledModule
{
    private const BindingFlags StaticPublic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private const BindingFlags AnyPublic = StaticPublic | BindingFlags.Instance;
    // A function's method is looked up when it is asked for (the start function, the exports a host calls), and
    // kept. A kernel has 14,000 functions and a host calls a dozen: a MethodInfo for each, made when the assembly
    // was bound to its module, was most of what binding took (10 ms and more of every process's first machine)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, MethodInfo> _methods = new();
    private readonly int _functionsPerClass;
    private int _instantiated;

    internal CompiledModule(WasmModule module, Type stateType, Type[] functionClasses, int[] canonicalTypeIds,
        Type[] importDelegateTypes, FunctionNames names, WasmTypeRegistry typeRegistry, int functionsPerClass)
    {
        TypeRegistry = typeRegistry;
        Module = module;
        StateType = stateType;
        // (a static class is abstract and sealed; with a state object per instance, the class is one to make objects of)
        StateMode = stateType.IsAbstract ? WasmStateMode.Static : WasmStateMode.Argument;
        FunctionClasses = functionClasses;
        CanonicalTypeIds = canonicalTypeIds;
        ImportDelegateTypes = importDelegateTypes;
        Names = names;
        _functionsPerClass = Math.Max(1, functionsPerClass);
    }

    public WasmModule Module { get; }
    public Type StateType { get; }
    /// <summary>Where the code keeps its instance's state: in static fields, the module has one instance at a time; in an object per instance, any number.</summary>
    public WasmStateMode StateMode { get; }
    public IReadOnlyList<Type> FunctionClasses { get; }
    public int[] CanonicalTypeIds { get; }
    public Type[] ImportDelegateTypes { get; }
    public FunctionNames Names { get; }
    /// <summary>The canonical type IDs.</summary>
    public WasmTypeRegistry TypeRegistry { get; }
    public TimeSpan EmitTime { get; init; }
    public TimeSpan CreateTypeTime { get; init; }
    /// <summary>Blocks, loops and sequences of huge functions compiled into methods of their own (<see cref="WasmCompilerOptions.SplitFunctions"/>).</summary>
    public int SplitRegions { get; init; }
    /// <summary>
    /// The code does not check its memory accesses (<see cref="WasmCompilerOptions.GuardedMemory"/>): it runs only on a
    /// guarded memory.
    /// </summary>
    public bool GuardedMemory { get; init; }
    /// <summary>
    /// The import modules whose functions the code calls as static methods of a type, by the module's name
    /// (<see cref="WasmCompilerOptions.StaticImports"/>): nothing is bound for them when the module is instantiated.
    /// </summary>
    public IReadOnlyDictionary<string, Type> StaticImports { get; init; } = new Dictionary<string, Type>();

    /// <summary>The length of the module's function table (it does not grow), 0 without one.</summary>
    public int TableSize => Module.Tables.Count > 0 ? checked((int)Module.Tables[0].Limits.Min) : 0;

    public FieldInfo StateField(string name)
        => StateType.GetField(name, AnyPublic) ?? throw new MissingFieldException(StateType.FullName, name);

    /// <summary>The method of a function, by its index in the module (imports first: their wrappers).</summary>
    /// <exception cref="MissingMethodException">The assembly has no such method: it is not whole (trimmed, perhaps), though it says it was compiled from this module.</exception>
    public MethodInfo GetFunctionMethod(int funcIndex) => _methods.GetOrAdd(funcIndex, FindFunctionMethod);

    private MethodInfo FindFunctionMethod(int funcIndex)
    {
        string name = Names[funcIndex];
        int defined = funcIndex - Module.ImportedFunctionCount;
        if (defined >= 0 && name != WasmCompiler.FillMethodName)
        {
            // In the class that the compiler put it in, where the classes are as large as this module was told
            // (WasmCompilerOptions.FunctionsPerClass, which a saved assembly records); else in whichever has it
            int expected = defined / _functionsPerClass;
            if (expected < FunctionClasses.Count && Find(FunctionClasses[expected], name) is { } there) return there;
            for (int c = FunctionClasses.Count - 1; c >= 0; c--)
                if (c != expected && Find(FunctionClasses[c], name) is { } found) return found;
        }
        return Find(StateType, name) ?? throw new MissingMethodException(StateType.FullName, name);
    }

    private static MethodInfo? Find(Type type, string name)
    {
        try
        {
            return type.GetMethod(name, StaticPublic);
        }
        catch (AmbiguousMatchException)
        {
            return (MethodInfo)type.GetMember(name, MemberTypes.Method, StaticPublic)[0];
        }
    }

    /// <summary>
    /// Generated code that keeps its state in static fields backs exactly one instance
    /// (<see cref="WasmStateMode.Static"/>); with a state object per instance there is no such limit.
    /// </summary>
    internal void MarkInstantiated()
    {
        if (Interlocked.Exchange(ref _instantiated, 1) != 0 && StateMode == WasmStateMode.Static)
            throw new InvalidOperationException("this compiled module has already been instantiated; compile the module again for another instance");
    }

    /// <summary>
    /// The module's instance is gone: no thread runs its code, and its state (the static fields of the generated
    /// code) is the caller's to clear. The module can then be instantiated again as it is, which spares binding
    /// the assembly to its module anew (<see cref="WasmCompiler.Load"/>: some thousands of methods looked up by
    /// name, milliseconds for a kernel).
    /// </summary>
    public void MarkReleased() => Volatile.Write(ref _instantiated, 0);
}
