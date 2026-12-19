namespace Rulidot.GuestCpu.Test;

public unsafe class WideningDifferenceTests
{
    [Fact]
    public void WideningAbsoluteDifferencesUseUnsignedMagnitudesAndReadAliasedSourcesFirst()
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "requires a native translator");
        using var m = new TestMachine(new CpuEngineOptions { SvcExits = true });
        m.Pc = TestMachine.CodeAt;
        uint* w = (uint*)m.At(m.Pc);
        w[0] = 0x0E227020; // SABDL V0.8H, V1.8B, V2.8B
        w[1] = 0x2E227023; // UABDL V3.8H, V1.8B, V2.8B
        w[2] = 0x4EA25021; // SABAL2 V1.2D, V1.4S, V2.4S
        w[3] = 0xD4000001; // SVC #0
        m.V(1) = 0x80;
        m.V(2) = 0x7f;
        m.V(1, 1) = 0x80000000;
        m.V(2, 1) = 0x7fffffff;
        Assert.Equal(CpuExit.Syscall, m.Run(out long used));
        Assert.Equal(4, used);
        Assert.Equal(255UL, m.V(0));
        Assert.Equal(1UL, m.V(3));
        Assert.Equal(0x1_0000_007fUL, m.V(1));
        Assert.Equal(0x80000000UL, m.V(1, 1));
    }
}
