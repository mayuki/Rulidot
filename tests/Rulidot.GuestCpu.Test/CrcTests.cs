namespace Rulidot.GuestCpu.Test;

/// <summary>
/// CRC32 and CRC32C (A64's CRC32B, H, W, X and CRC32CB, H, W, X) against a CRC made bit by bit: as generated code, in
/// a virtual machine of the host's hypervisor by exits and by the mailbox (skipped where the host has none), and as
/// the engine's interpreter runs them.
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class CrcTests
{
    private const ulong At = 0x50_0000;
    private const uint Svc = 0xD4000001;

    public enum Way { Interpreter, Generated, Exits, Mailbox }

    // Rd, Rn, Rm: registers that generated code may keep in the host's and others, the same one twice or thrice, and WZR
    private static readonly (int D, int N, int M)[] s_registers =
        [(0, 1, 2), (1, 1, 2), (2, 1, 2), (3, 3, 3), (19, 20, 21), (28, 28, 9), (30, 11, 30), (17, 26, 26), (4, 31, 5), (6, 7, 31), (8, 31, 31), (31, 1, 2)];

    private static uint Reference(uint crc, ulong value, int bits, bool castagnoli)
    {
        for (int i = 0; i < bits; i++)
        {
            uint low = (crc ^ (uint)(value >> i)) & 1;
            crc = crc >> 1 ^ (low != 0 ? castagnoli ? 0x82F63B78u : 0xEDB88320u : 0);
        }
        return crc;
    }

    [Theory]
    [InlineData(Way.Interpreter)]
    [InlineData(Way.Generated)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    public void EveryFormGivesTheChecksum(Way way)
    {
        var options = new CpuEngineOptions { Complete = true, SvcExits = true };
        if (way == Way.Interpreter)
        {
            Assert.SkipUnless(CpuEngine.AloneSupported, "the guest CPU engine needs a 64-bit process");
            options = new CpuEngineOptions { Complete = true, SvcExits = true, Backend = CpuBackend.None };
        }
        else if (way == Way.Generated) Assert.SkipUnless(CpuEngine.IsSupported, "no generated code on this host");
        else
        {
            Assert.SkipWhen(CpuEngine.HypervisorUnsupported is not null, $"generated code cannot run in a virtual machine here: {CpuEngine.HypervisorUnsupported}");
            options = new CpuEngineOptions { Complete = true, SvcExits = true, Hypervisor = true, HypervisorRequired = true, HypervisorEfficiency = way == Way.Exits };
        }
        using var m = new TestMachine(options);
        m.Map(At, TestMachine.SparePage, execute: true);

        // CMP X12, X13; the CRC; CSET X14, LO; CSET X15, GT; SVC: the flags live across it
        var forms = (from how in Enumerable.Range(0, 8) from r in s_registers
                     let word = ((how & 3) == 3 ? 0x9AC04000u : 0x1AC04000u) | (uint)r.M << 16 | (uint)how << 10 | (uint)r.N << 5 | (uint)r.D
                     select (How: how, r.D, r.N, r.M, Word: word)).ToArray();
        uint* code = (uint*)m.Page(TestMachine.SparePage);
        Assert.True(forms.Length * 5 <= 1024);
        foreach (var f in forms) { *code++ = 0xEB0D019F; *code++ = f.Word; *code++ = 0x9A9F27EE; *code++ = 0x9A9FD7EF; *code++ = Svc; }

        var random = new Random(32);
        ulong[] values = [0, 1, 0x80, 0xFFFF_FFFF, 0x8000_0000_0000_0000, ulong.MaxValue, 0x0123_4567_89AB_CDEF, .. Enumerable.Range(0, 25).Select(_ => (ulong)random.NextInt64(long.MinValue, long.MaxValue))];
        for (int i = 0; i < forms.Length; i++)
        {
            var f = forms[i];
            int bits = 8 << (f.How & 3);
#if RULIDOT_ANDROID_CPU
            if (way != Way.Interpreter && System.Runtime.Intrinsics.X86.Avx2.IsSupported) Assert.True(m.Engine.CanTranslate(f.Word), $"{f.Word:x8} is the interpreter's");
#endif
            foreach (ulong value in values)
            {
                for (int r = 0; r < 31; r++) m.X(r) = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
                if (f.M != 31) m.X(f.M) = value;
                m.X(12) = 3; m.X(13) = 9;
                ulong[] expected = [.. Enumerable.Range(0, 32).Select(r => m.X(r))];
                uint crc = Reference(f.N == 31 ? 0 : (uint)m.X(f.N), f.M == 31 ? 0 : m.X(f.M), bits, f.How >= 4);
                if (f.D != 31) expected[f.D] = crc;
                expected[14] = 1; expected[15] = 0;
                m.Pc = At + (ulong)i * 20;
                Assert.Equal(CpuExit.Syscall, m.Run(out long used));
                Assert.Equal(5, used);
                Assert.True(expected.AsSpan().SequenceEqual(new ReadOnlySpan<ulong>(m.Regs, 32)),
                    $"{f.Word:x8} of {value:x}: X{f.D} is {(f.D == 31 ? 0 : m.X(f.D)):x}, not {crc:x}, or another register changed");
            }
        }
    }

    /// <summary>What CRC-32 and CRC-32C give for "123456789", a byte at a time and by the widest forms.</summary>
    [Fact]
    public void TheReferenceIsTheKnownChecksum()
    {
        foreach (var (castagnoli, known) in (ReadOnlySpan<(bool, uint)>)[(false, 0xCBF43926), (true, 0xE3069283)])
        {
            uint crc = uint.MaxValue;
            foreach (byte b in "123456789"u8) crc = Reference(crc, b, 8, castagnoli);
            Assert.Equal(known, ~crc);
            crc = Reference(Reference(uint.MaxValue, BitConverter.ToUInt64("12345678"u8), 64, castagnoli), (byte)'9', 8, castagnoli);
            Assert.Equal(known, ~crc);
        }
    }
}
