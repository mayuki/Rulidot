using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host;

/// <summary>
/// Creates stubs for imports of any function type. A stub holds nothing of a machine, and compiling one takes about
/// 0.1 ms, of which a kernel has some fifty: each is made once for the process and given to every machine.
/// </summary>
internal static class ImportStubs
{
    private static readonly ConcurrentDictionary<(FuncType Type, long Value), Delegate> s_constant = new();
    private static readonly ConcurrentDictionary<(FuncType Type, string Name), Delegate> s_throwing = new();

    /// <summary>A stub returning a constant (e.g. a probe answering that there is no device).</summary>
    public static Delegate Constant(FuncType type, long value) => s_constant.GetOrAdd((type, value), static key => MakeConstant(key.Type, key.Value));

    /// <summary>A stub that traps when called.</summary>
    public static Delegate Throwing(FuncType type, string name) => s_throwing.GetOrAdd((type, name), static key => MakeThrowing(key.Type, key.Name));

    // (IL written out, not an expression tree: compiling the first tree of a process takes 20 ms of the JIT's time
    // for the tree compiler itself, which is more than a machine's start should spend on stubs)
    private static Delegate MakeConstant(FuncType type, long value)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled) return Interpreted.Constant(type, value);
        var stub = new DynamicMethod("constant", WasmClrTypes.ReturnType(type), WasmClrTypes.ParamTypes(type), typeof(ImportStubs).Module, skipVisibility: true);
        var il = stub.GetILGenerator();
        switch (type.Results)
        {
            case []: break;
            case [ValType.I32]: il.Emit(OpCodes.Ldc_I4, (int)value); break;
            case [ValType.I64]: il.Emit(OpCodes.Ldc_I8, value); break;
            case [ValType.F32]: il.Emit(OpCodes.Ldc_R4, (float)value); break;
            case [ValType.F64]: il.Emit(OpCodes.Ldc_R8, (double)value); break;
            default: throw new NotSupportedException($"an import that returns {type}");
        }
        il.Emit(OpCodes.Ret);
        return stub.CreateDelegate(DelegateType(type));
    }

    private static Delegate MakeThrowing(FuncType type, string name)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled) return Interpreted.Throwing(type, name);
        var stub = new DynamicMethod("unimplemented", WasmClrTypes.ReturnType(type), WasmClrTypes.ParamTypes(type), typeof(ImportStubs).Module, skipVisibility: true);
        var il = stub.GetILGenerator();
        il.Emit(OpCodes.Ldstr, $"unimplemented import {name} called");
        il.Emit(OpCodes.Newobj, typeof(Rulidot.Runtime.Execution.WasmTrapException).GetConstructor([typeof(string)])!);
        il.Emit(OpCodes.Throw);
        return stub.CreateDelegate(DelegateType(type));
    }

    private static Type DelegateType(FuncType t) => WasmClrTypes.DelegateType(t);

    /// <summary>The same stubs as expression trees, which a runtime that compiles no dynamic methods interprets.</summary>
    private static class Interpreted
    {
        public static Delegate Constant(FuncType type, long value)
        {
            var ps = type.Params.Select(p => Expression.Parameter(WasmClrTypes.ClrType(p))).ToArray();
            Expression body = type.Results.Length switch
            {
                0 => Expression.Empty(),
                1 => Expression.Constant(System.Convert.ChangeType(value, WasmClrTypes.ClrType(type.Results[0])), WasmClrTypes.ClrType(type.Results[0])),
                _ => throw new NotSupportedException("multi-value import"),
            };
            return Expression.Lambda(DelegateType(type), body, ps).Compile();
        }

        public static Delegate Throwing(FuncType type, string name)
        {
            var ps = type.Params.Select(p => Expression.Parameter(WasmClrTypes.ClrType(p))).ToArray();
            var ex = Expression.New(typeof(Rulidot.Runtime.Execution.WasmTrapException).GetConstructor([typeof(string)])!,
                Expression.Constant($"unimplemented import {name} called"));
            return Expression.Lambda(DelegateType(type), Expression.Throw(ex, WasmClrTypes.ReturnType(type)), ps).Compile();
        }
    }
}
