using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Test;

/// <summary>The descriptions of modules (<see cref="WasmModule.Open"/>).</summary>
public class WasmModuleTests
{
    private static readonly ValType[] I32 = [ValType.I32], None = [];

    [Fact]
    public void ADescriptionIsReadSectionBySection()
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", new Limits(2, 65536, Shared: true, Is64: true));
        int imported = b.ImportFunction("host", "scale", I32, I32);
        int f = b.Function(I32, I32), g = b.Function([ValType.I64, ValType.F64], None);
        b.Table(new Limits(3, null, Shared: false, Is64: false));
        b.Global(ValType.I32, mutable: false, Const.I32(-5));
        b.Global(ValType.F32, mutable: true, Const.F32(1.5f));
        b.Global(ValType.F64, mutable: true, Const.F64(-2.25));
        b.Export("f", ExternalKind.Function, f).Export("memory", ExternalKind.Memory, 0);
        b.Start(g).Elements(Const.I32(1), f, g);
        b.ActiveData(Const.I64(1L << 33), [1, 2, 3]).PassiveData([4, 5]);
        b.Custom("unkernel.cmdline", [6, 7]);
        var module = WasmModule.Open(b.Build());

        Assert.Equal([new FuncType(I32, I32), new FuncType([ValType.I64, ValType.F64], None)], module.Types);
        Assert.Equal([("env", "memory", ExternalKind.Memory), ("host", "scale", ExternalKind.Function)], module.Imports.Select(i => (i.Module, i.Name, i.Kind)));
        Assert.Equal(1, module.ImportedFunctionCount);
        Assert.Equal(3, module.TotalFunctionCount);
        Assert.Equal([0, 0, 1], new[] { imported, f, g }.Select(module.GetFunctionTypeIndex));
        Assert.Equal("(i64, f64) -> ()", module.GetFunctionType(g).ToString());
        Assert.Equal(new Limits(2, 65536, Shared: true, Is64: true), module.MemoryLimits);
        Assert.True(module.IsMemory64);
        Assert.Equal(new Limits(3, null, Shared: false, Is64: false), module.TableLimits);
        Assert.False(module.IsTable64);
        Assert.Equal(["i32.const -5", "f32.const 1.5", "f64.const -2.25"], module.Globals.Select(d => d.Init.ToString()));
        Assert.Equal([new Export("f", ExternalKind.Function, f), new Export("memory", ExternalKind.Memory, 0)], module.Exports);
        Assert.Equal(g, module.StartFunction);
        var elements = Assert.Single(module.Elements);
        Assert.Equal((SegmentMode.Active, 1L), (elements.Mode, elements.Offset.Value));
        Assert.Equal([f, g], elements.Items.Select(i => i.Index));
        Assert.Equal([SegmentMode.Active, SegmentMode.Passive], module.Data.Select(d => d.Mode));
        Assert.Equal(1L << 33, module.Data[0].Offset.Value);
        Assert.Equal([4, 5], module.Data[1].Data.ToArray());
        Assert.Equal([6, 7], module.GetCustomSection("unkernel.cmdline")!.Data.ToArray());
        Assert.Null(module.GetCustomSection("unkernel.initrd"));
    }

    [Fact]
    public void AModulesOwnMemoryAndTableHaveTheLimitsOfAnImportsPlace()
    {
        var module = WasmModule.Open(new WasmModuleBuilder().Memory(new Limits(1, null, Shared: false, Is64: false)).Table(new Limits(9, 9, Shared: false, Is64: true)).Build());
        Assert.Equal(1ul, module.MemoryLimits!.Value.Min);
        Assert.False(module.IsMemory64);
        Assert.True(module.IsTable64);
        var empty = WasmModule.Open(new WasmModuleBuilder().Build());
        Assert.Null(empty.MemoryLimits);
        Assert.Null(empty.TableLimits);
    }

    [Fact]
    public void FunctionsAreNamedByTheNameSection()
    {
        var b = new WasmModuleBuilder();
        for (int i = 0; i < 3; i++) b.Function(None, None);
        var module = WasmModule.Open(b.Names((0, "start_kernel"), (2, "é")).Build());
        Assert.Equal(new Dictionary<int, string> { [0] = "start_kernel", [2] = "é" }, module.FunctionNames);
        Assert.Empty(WasmModule.Open(new WasmModuleBuilder().Build()).FunctionNames);

        // One that ends before its last name does names what comes before it: the names are for a person to read
        byte[] cut = new WasmModuleBuilder().Names((0, "a"), (1, "b"), (2, "long-enough")).Build();
        cut[^12] = 100;
        Assert.Equal(["a", "b"], WasmModule.Open(cut).FunctionNames.Values);
    }

    [Fact]
    public void WhatIsNoDescriptionIsRefused()
    {
        byte[] empty = new WasmModuleBuilder().Build();
        Assert.Throws<WasmFormatException>(() => WasmModule.Open("MZ and no module"u8.ToArray()));
        Assert.Contains("version 2", Assert.Throws<WasmFormatException>(() => WasmModule.Open((byte[])[.. empty[..4], 2, 0, 0, 0])).Message);
        Assert.Contains("section id 14", Refused(14).Message);
        // WebAssembly to compile (a kernel of an earlier Rulidot, or upstream's)
        Assert.Contains("code section", Refused(10).Message);

        WasmFormatException Refused(byte section) => Assert.Throws<WasmFormatException>(() => WasmModule.Open((byte[])[.. empty, .. new Bytes().Section(section, [0]).ToArray()]));
    }
}
