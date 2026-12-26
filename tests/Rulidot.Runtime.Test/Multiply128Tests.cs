using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Test.TestModule;

namespace Rulidot.Runtime.Test;

/// <summary>
/// A call of the function that multiplies two 128-bit integers (<see cref="WasmCompilerOptions.Multiply128Function"/>,
/// compiler-rt's <c>__multi3</c> in a kernel), compiled as a multiplication in the caller. The modules' own function
/// stores something else than a product, so what a caller finds at the address says which of the two ran: on a
/// checked and on a guarded memory, of 32 and of 64 bits.
/// </summary>
public class Multiply128Tests
{
    private const long Marker = 0x0123_4567_89AB_CDEF;

    public static TheoryData<bool, bool> Kinds => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    private static readonly (ulong Low, ulong High)[] s_values = Values();

    private static (ulong, ulong)[] Values()
    {
        ulong[] edges = [0, 1, 2, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFFF, 0x1_0000_0000, 0x7FFF_FFFF_FFFF_FFFF, 0x8000_0000_0000_0000, ulong.MaxValue];
        var values = new List<(ulong, ulong)>();
        foreach (ulong low in edges)
            foreach (ulong high in new[] { 0UL, 1UL, 0x8000_0000_0000_0000, ulong.MaxValue })
                values.Add((low, high));
        var random = new Random(20261222);
        for (int i = 0; i < 24; i++) values.Add(((ulong)random.NextInt64(long.MinValue, long.MaxValue), (ulong)random.NextInt64(long.MinValue, long.MaxValue)));
        return [.. values];
    }

    /// <summary>
    /// The module: its "multiplication" (function 0), which stores <see cref="Marker"/> and the low half of the first
    /// factor; a caller that does nothing but call it; a caller with a value below the call's operands; a caller by
    /// a tail call; and loads of the two halves.
    /// </summary>
    private static WasmModuleBuilder Module(bool memory64)
    {
        ValType address = memory64 ? ValType.I64 : ValType.I32;
        ValType[] product = [address, ValType.I64, ValType.I64, ValType.I64, ValType.I64];
        var b = memory64 ? new WasmModuleBuilder().Memory64(1) : new WasmModuleBuilder().Memory(1);
        int multiply = b.Function(product, None, c => c
            .Get(0).I64(Marker).Store(Op.I64Store)
            .Get(0).Get(1).Store(Op.I64Store, 8));
        b.Export("multiply", b.Function(product, None, c => c.Get(0).Get(1).Get(2).Get(3).Get(4).Call(multiply)));
        // (7 stays on the stack under the five operands, and the low half that was stored is added to it)
        b.Export("under", b.Function(product, I64, c => c
            .I64(7).Get(0).Get(1).Get(2).Get(3).Get(4).Call(multiply)
            .Get(0).Load(Op.I64Load).Op(Op.I64Add)));
        b.Export("tail", b.Function(product, None, c => c.Get(0).Get(1).Get(2).Get(3).Get(4).ReturnCall(multiply)));
        b.Export("low", b.Function([address], I64, c => c.Get(0).Load(Op.I64Load)));
        b.Export("high", b.Function([address], I64, c => c.Get(0).Load(Op.I64Load, 8)));
        return b;
    }

    private sealed class Calls(WasmInstance m, bool memory64)
    {
        public void Product(string name, long address, ulong aLow, ulong aHigh, ulong bLow, ulong bHigh)
        {
            if (memory64) m.GetFunction<Action<long, long, long, long, long>>(name)(address, (long)aLow, (long)aHigh, (long)bLow, (long)bHigh);
            else m.GetFunction<Action<int, long, long, long, long>>(name)((int)address, (long)aLow, (long)aHigh, (long)bLow, (long)bHigh);
        }

        public long Under(long address, ulong aLow, ulong aHigh, ulong bLow, ulong bHigh)
            => memory64 ? m.GetFunction<Func<long, long, long, long, long, long>>("under")(address, (long)aLow, (long)aHigh, (long)bLow, (long)bHigh)
                : m.GetFunction<Func<int, long, long, long, long, long>>("under")((int)address, (long)aLow, (long)aHigh, (long)bLow, (long)bHigh);

        public ulong Low(long address) => (ulong)(memory64 ? m.GetFunction<Func<long, long>>("low")(address) : m.GetFunction<Func<int, long>>("low")((int)address));
        public ulong High(long address) => (ulong)(memory64 ? m.GetFunction<Func<long, long>>("high")(address) : m.GetFunction<Func<int, long>>("high")((int)address));
    }

    private static void RequireGuardsIf(bool guarded)
        => Assert.SkipWhen(guarded && !LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ACallOfTheNamedFunctionStoresTheProduct(bool memory64, bool guarded)
    {
        RequireGuardsIf(guarded);
        var calls = new Calls(Instantiate(Module(memory64), guarded: guarded, multiply128Function: 0), memory64);
        // (an address that is not a multiple of 8, and the last 16 bytes of the memory)
        foreach (long address in new long[] { 64, 1021, 65536 - 16 })
        {
            foreach (var (aLow, aHigh) in s_values)
            {
                foreach (var (bLow, bHigh) in s_values)
                {
                    UInt128 expected = unchecked(new UInt128(aHigh, aLow) * new UInt128(bHigh, bLow));
                    calls.Product("multiply", address, aLow, aHigh, bLow, bHigh);
                    Assert.Equal((ulong)expected, calls.Low(address));
                    Assert.Equal((ulong)(expected >> 64), calls.High(address));
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatIsUnderTheCallsOperandsStays(bool memory64, bool guarded)
    {
        RequireGuardsIf(guarded);
        var calls = new Calls(Instantiate(Module(memory64), guarded: guarded, multiply128Function: 0), memory64);
        Assert.Equal(7 + 6 * 9, calls.Under(128, 6, 0, 9, 0));
        Assert.Equal(unchecked(7 + (long)(0xFFFF_FFFF_FFFF_FFFFUL * 3)), calls.Under(128, ulong.MaxValue, 5, 3, 0));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WithoutTheOptionTheFunctionIsCalled(bool memory64, bool guarded)
    {
        RequireGuardsIf(guarded);
        var calls = new Calls(Instantiate(Module(memory64), guarded: guarded), memory64);
        calls.Product("multiply", 64, 6, 0, 9, 0);
        Assert.Equal((ulong)Marker, calls.Low(64));
        Assert.Equal(6UL, calls.High(64));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ATailCallReachesTheFunctionItself(bool memory64, bool guarded)
    {
        RequireGuardsIf(guarded);
        var calls = new Calls(Instantiate(Module(memory64), guarded: guarded, multiply128Function: 0), memory64);
        calls.Product("tail", 64, 6, 0, 9, 0);
        Assert.Equal((ulong)Marker, calls.Low(64));
        Assert.Equal(6UL, calls.High(64));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProductPastTheMemorysEndTraps(bool memory64)
    {
        var calls = new Calls(Instantiate(Module(memory64), guarded: false, multiply128Function: 0), memory64);
        // (its high half does not fit; nothing of it is stored)
        Assert.Throws<WasmTrapException>(() => calls.Product("multiply", 65536 - 8, 2, 0, 3, 0));
        Assert.Equal(0UL, calls.Low(65536 - 8));
        Assert.Throws<WasmTrapException>(() => calls.Product("multiply", 65536, 2, 0, 3, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFunctionOfAnotherSignatureIsRefused(bool memory64)
    {
        var module = WasmModule.Parse(Module(memory64).Build());
        // (function 4 loads the low half: an address in, an i64 out; 6 is none of the module's)
        foreach (int function in new[] { 4, 6 })
            Assert.Throws<WasmCompileException>(() => WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = "Rulidot.Test.Refused", Collectible = true, Multiply128Function = function }));
    }
}
