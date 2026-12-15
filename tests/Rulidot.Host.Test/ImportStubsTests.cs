using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host.Test;

/// <summary>The stubs for a kernel's imports that the host does not serve.</summary>
public class ImportStubsTests
{
    [Fact]
    public void AStubAnswersItsConstantAndIsMadeOnceForATypeAndAnAnswer()
    {
        var type = new FuncType([ValType.I32, ValType.I64], [ValType.I32]);
        var stub = ImportStubs.Constant(type, -19);
        Assert.Equal(-19, Assert.IsType<Func<int, long, int>>(stub)(1, 2));
        // (every machine of the process gets the same one: it holds nothing of a machine)
        Assert.Same(stub, ImportStubs.Constant(new FuncType([ValType.I32, ValType.I64], [ValType.I32]), -19));
        Assert.NotSame(stub, ImportStubs.Constant(type, 0));

        Assert.Equal(-19L, Assert.IsType<Func<long>>(ImportStubs.Constant(new FuncType([], [ValType.I64]), -19))());
        Assert.Equal(3f, Assert.IsType<Func<float, float>>(ImportStubs.Constant(new FuncType([ValType.F32], [ValType.F32]), 3))(1.5f));
        Assert.Equal(3d, Assert.IsType<Func<double>>(ImportStubs.Constant(new FuncType([], [ValType.F64]), 3))());
        Assert.IsType<Action<int, double>>(ImportStubs.Constant(new FuncType([ValType.I32, ValType.F64], []), 0))(5, 2.5);
    }

    [Fact]
    public void AnUnimplementedImportTrapsWithItsName()
    {
        var type = new FuncType([ValType.I64], [ValType.I32]);
        var stub = Assert.IsType<Func<long, int>>(ImportStubs.Throwing(type, "unkernel.wasm_driver_x"));
        var trap = Assert.Throws<WasmTrapException>(() => stub(1));
        Assert.Contains("unkernel.wasm_driver_x", trap.Message);
        Assert.Same(stub, ImportStubs.Throwing(type, "unkernel.wasm_driver_x"));
        Assert.NotSame(stub, ImportStubs.Throwing(type, "unkernel.wasm_driver_y"));
        Assert.Throws<WasmTrapException>(() => Assert.IsType<Action>(ImportStubs.Throwing(new FuncType([], []), "m.f"))());
    }
}
