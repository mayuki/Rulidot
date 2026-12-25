using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Test;

/// <summary>What instantiating a module sets up of its description (<see cref="WasmInstance.Instantiate"/>).</summary>
public class WasmInstanceTests
{
    private static readonly ValType[] I32 = [ValType.I32], I64 = [ValType.I64];
    private static readonly Limits OnePage = Of(1);

    public WasmInstanceTests() => Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    private static Limits Of(ulong min, ulong? max = null, bool is64 = false) => new(min, max, Shared: false, is64);

    private static TestBinding.State StateOf(WasmInstance instance) => ((TestBinding)instance.Compiled.Binding).States[^1];

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AnInstanceHasTheModulesMemoryGlobalsTableAndData(bool is64)
    {
        byte[] Offset(int n) => is64 ? Const.I64(n) : Const.I32(n);
        var b = new WasmModuleBuilder().Memory(Of(2, is64: is64)).Table(Of(5, is64: is64));
        // (two types that are the same, and a third)
        int one = b.Type(I32, I32), other = b.Type(I64, I32), same = b.Type(I32, I32);
        int f = b.Function(one), g = b.Function(other), h = b.Function(same);
        int first = b.Global(ValType.I32, mutable: false, Const.I32(-7));
        b.Global(ValType.I64, mutable: true, Const.I64(long.MaxValue));
        b.Global(ValType.F32, mutable: true, Const.F32(0.5f));
        b.Global(ValType.F64, mutable: true, Const.F64(-0.25));
        b.Global(ValType.I32, mutable: true, Const.GlobalGet(first));
        b.Export("global", ExternalKind.Global, 1);
        b.Elements(Offset(1), f, g, h);
        b.ActiveData(Offset(65536 + 8), [0x78, 0x56, 0x34, 0x12]).PassiveData([9, 8]).Start(f);
        var instance = WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports());
        var state = StateOf(instance);

        var memory = instance.Memory;
        Assert.True(memory.IsGuarded);
        Assert.Equal(2 * LinearMemory.PageSize, memory.Size);
        unsafe { Assert.Equal((nint)memory.Pointer, state.Memory); }
        Assert.Equal((memory.Size, memory.AddressMask), (state.Size, state.AddressMask));
        Assert.Equal([memory.Size - 1, memory.Size - 2, memory.Size - 4, memory.Size - 8], state.Limits);
        Assert.Equal(0x12345678u, memory.ReadU32(65536 + 8));
        Assert.Null(state.PassiveData![0]);
        Assert.Equal([9, 8], state.PassiveData[1]!);

        Assert.Equal([-7, long.MaxValue, 0.5f, -0.25, -7], state.Globals.Values);
        Assert.Equal(long.MaxValue, instance.GetGlobal("global"));
        instance.SetGlobal(1, 12L);
        Assert.Equal(12L, instance.GetGlobal(1));

        var table = instance.Table;
        Assert.Same(table, state.Table);
        Assert.Equal(table.Address, state.TableAddress);
        Assert.Equal(5, instance.TableSize);
        Assert.Equal([0, TestBinding.EntryOf(f), TestBinding.EntryOf(g), TestBinding.EntryOf(h), 0], Enumerable.Range(0, 5).Select(i => table[i]));
        // The IDs that an indirect call compares: types of one structure are one, counted in the order of the types
        Assert.Equal([FunctionTable.NoType, 0, 1, 0, FunctionTable.NoType], Enumerable.Range(0, 5).Select(table.TypeId));
        Assert.Equal(1, state.Starts);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void ASegmentPastTheEndTraps(bool is64)
    {
        // (an offset is unsigned)
        foreach (int offset in (int[])[4, int.MaxValue, -1])
        {
            byte[] at = is64 ? Const.I64(offset) : Const.I32(offset);
            var elements = new WasmModuleBuilder().Table(Of(5, is64: is64));
            elements.Elements(at, elements.Function(I32, I32), elements.Function(I32, I32));
            Assert.Contains("element segment", Assert.Throws<WasmTrapException>(() => WasmInstance.Instantiate(TestAssembly.Open(elements), new WasmImports())).Message);
        }
        foreach (int offset in (int[])[65533, int.MaxValue, -1])
        {
            byte[] at = is64 ? Const.I64(offset) : Const.I32(offset);
            var data = new WasmModuleBuilder().Memory(Of(1, is64: is64)).ActiveData(at, [1, 2, 3, 4]);
            Assert.Throws<WasmTrapException>(() => WasmInstance.Instantiate(TestAssembly.Open(data), new WasmImports()));
        }
    }

    [Fact]
    public void AnImportIsTheHostsFunction()
    {
        var b = new WasmModuleBuilder();
        b.ImportFunction("host", "f", I32, I32);
        b.Export("same", ExternalKind.Function, 0).Export("next", ExternalKind.Function, 0);
        // A delegate of another type is made one of the type that the code calls, if the signature is the same
        foreach (Delegate function in (Delegate[])[(Func<int, int>)(x => x * 2), new Converter<int, int>(x => x * 2)])
        {
            var instance = WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports().AddFunction("host", "f", function));
            Assert.Equal(10, instance.GetFunction<Func<int, int>>("same")(5));
            Assert.Equal(11, instance.GetFunction<Converter<int, int>>("next")(5));
            Assert.True(instance.HasExport("same"));
            Assert.False(instance.HasExport("f"));
            Assert.Throws<KeyNotFoundException>(() => instance.GetFunction<Func<int, int>>("f"));
        }
        var error = Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports().AddFunction("host", "f", (Func<long, int>)(x => 0))));
        Assert.Contains("import host.f has type", error.Message);
    }

    [Fact]
    public void AnImportThatTheHostDoesNotServeIsAStub()
    {
        var b = new WasmModuleBuilder();
        foreach (string name in (string[])["missing", "told", "probe"]) b.ImportFunction("host", name, I32, I32);
        var imports = new WasmImports().AddTrap("host", "missing").AddTrap("host", "told", "nobody serves host.told").AddConstant("host", "probe", -19);
        var stubs = StateOf(WasmInstance.Instantiate(TestAssembly.Open(b), imports)).Stubs;
        Assert.Equal(("unimplemented import host.missing called", 0L, false), stubs[0]);
        Assert.Equal(("nobody serves host.told", 0L, false), stubs[1]);
        Assert.Equal((-19L, true), (stubs[2].Value, stubs[2].Returns));

        // A function takes a stub's place, and a stub a function's
        imports.AddFunction("host", "told", (Func<int, int>)(x => x));
        var state = StateOf(WasmInstance.Instantiate(TestAssembly.Open(b), imports));
        Assert.Equal([1], state.Imports.Keys);
        Assert.Equal([0, 2], state.Stubs.Keys.Order());
        Assert.True(imports.Has("host", "probe"));
        Assert.False(imports.TryGetFunction("host", "probe", out _));

        // (the code has none for a function of several results)
        var compiled = TestAssembly.Open(b);
        ((TestBinding)compiled.Binding).HasStubs = false;
        Assert.Contains("host.missing", Assert.Throws<NotSupportedException>(() => WasmInstance.Instantiate(compiled, imports)).Message);
    }

    [Fact]
    public void TheImportsThatAreMissingAreNamed()
    {
        var b = new WasmModuleBuilder();
        foreach (string name in (string[])["served", "one", "two"]) b.ImportFunction("host", name, I32, I32);
        var error = Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports().AddFunction("host", "served", (Func<int, int>)(x => x))));
        Assert.Equal("unresolved imports: host.one (i32) -> (i32), host.two (i32) -> (i32)", error.Message);
    }

    [Fact]
    public void AnImportModuleThatIsInTheAssemblyNeedsNothingOfTheHost()
    {
        var b = new WasmModuleBuilder();
        b.ImportFunction("bound", "f", I32, I32);
        b.ImportFunction("host", "g", I32, I32);
        var compiled = new TestAssembly(b.Build()) { StaticImports = "bound=Bound.Provider", ProviderType = "Bound.Provider" }.Open();
        var instance = WasmInstance.Instantiate(compiled, new WasmImports().AddFunction("host", "g", (Func<int, int>)(x => x)));
        Assert.Equal([1], StateOf(instance).Imports.Keys);
        Assert.Same(compiled.Binding, instance.GetStaticImports("bound")); // (what the binding opened)
        Assert.Null(instance.GetStaticImports("host"));
    }

    [Fact]
    public void AnImportedMemoryIsAGuardedOneWithinItsLimits()
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", Of(2, 3));
        Assert.Contains("env.memory was not provided", Refused(null));
        using var small = LinearMemory.TryAllocateGuarded(1)!;
        Assert.Contains("1 pages does not match", Refused(small));
        using var large = LinearMemory.TryAllocateGuarded(4)!;
        Assert.Contains("4 pages does not match", Refused(large));
        // The code does not check its addresses
        using var plain = LinearMemory.Allocate(2);
        Assert.Contains("not guarded", Refused(plain));

        using var memory = LinearMemory.TryAllocateGuarded(3)!;
        Assert.Same(memory, WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports { Memory = memory }).Memory);

        string Refused(LinearMemory? given) => Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(TestAssembly.Open(b), new WasmImports { Memory = given })).Message;
    }

    [Fact]
    public void CodeWithAStateObjectHasAnyNumberOfInstances()
    {
        var compiled = TestAssembly.Open(new WasmModuleBuilder().Memory(OnePage));
        Assert.True(compiled.HasStateObject);
        var one = WasmInstance.Instantiate(compiled, new WasmImports());
        var two = WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.NotSame(one.Memory, two.Memory);
        one.SetGlobal(0, 1);
        two.SetGlobal(0, 2);
        Assert.Equal((1, 2), (one.GetGlobal(0), two.GetGlobal(0)));
    }

    [Fact]
    public void CodeWithItsStateInStaticFieldsHasOneInstanceAtATime()
    {
        var compiled = new TestAssembly(new WasmModuleBuilder().Memory(OnePage).Build()) { HasStateObject = false }.Open();
        Assert.False(compiled.HasStateObject);
        WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(compiled, new WasmImports()));
        compiled.MarkReleased();
        WasmInstance.Instantiate(compiled, new WasmImports());
    }
}
