// SPDX-License-Identifier: GPL-2.0-only
using System.Reflection;
using Rulidot.GuestCpu;
using Rulidot.Kernel.Modules;
using Rulidot.Runtime.Wasm;

/// <summary>
/// Open() supplies the state of one CPU. Its public methods are called directly by the saved
/// assembly. Only the host attaches memory, so Attach is outside the kernel's Wasm interface.
/// </summary>
internal sealed record KernelModule(string Name, Type Provider)
{
    public static readonly KernelModule Cpu = new(KernelCpu.ImportModule, typeof(KernelCpu));
    public static readonly KernelModule Proc = new("rulidot_proc", typeof(ProcImports));

    public IReadOnlyDictionary<string, FuncType> Signatures { get; } =
        Provider.GetMethod("Open", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!.ReturnType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.Name != "Attach").ToDictionary(m => m.Name, Signature);

    private static FuncType Signature(MethodInfo method)
    {
        static ValType Value(Type type) => type == typeof(int) ? ValType.I32 : type == typeof(long) ? ValType.I64
            : throw new InvalidDataException($"Unsupported kernel ABI type {type}");
        return new([.. method.GetParameters().Select(p => Value(p.ParameterType))],
            method.ReturnType == typeof(void) ? [] : [Value(method.ReturnType)]);
    }

    public void Validate(WasmModule kernel)
    {
        var expected = new Dictionary<string, FuncType>(Signatures);
        foreach (var import in kernel.FunctionImports.Where(f => f.Module == Name))
            if (!expected.Remove(import.Name, out var signature) || kernel.Types[import.TypeIndex] != signature)
                throw new InvalidDataException($"Unexpected kernel import {Name}.{import.Name}");
        if (expected.Count != 0)
            throw new InvalidDataException($"Missing kernel imports for {Name}: {string.Join(", ", expected.Keys)}");

        Check("words", new([], [ValType.I64]));
        Check("option", new([], [ValType.I32]));
        Check("text", new([ValType.I32, ValType.I32], [ValType.I32]));
        Check("close", new([], []));

        void Check(string suffix, FuncType signature)
        {
            var export = kernel.Exports.SingleOrDefault(e => e.Name == $"{Name}_{suffix}");
            if (export?.Kind != ExternalKind.Function || kernel.GetFunctionType(export.Index) != signature)
                throw new InvalidDataException($"Expected kernel export {Name}_{suffix} {signature}");
        }
    }
}
