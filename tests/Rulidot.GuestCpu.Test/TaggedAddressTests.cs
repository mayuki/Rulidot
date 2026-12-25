namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The top byte of a data address is ignored, as AArch64 does with TBI and as Linux on arm64 has it for programs:
/// on the TLB, and in a virtual machine of the host's hypervisor by exits and by the mailbox. Those need a host that
/// has one for generated code, and are skipped elsewhere. Where the guest's code runs unchanged in the machine instead
/// (Windows on Arm, macOS on Apple silicon), the processor ignores the byte itself (TBI0), and the machine's page
/// tables and the fault are of the address without it: in both modes.
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class TaggedAddressTests
{
    private const ulong At = 0x50_0000, Data = TestMachine.DataAt, Tag = 0xB4UL << 56;
    private const uint Svc = 0xD4000001;

    public enum Way { Tlb, Exits, Mailbox, Unchanged, UnchangedExits }

    private static TestMachine NewMachine(Way way, params uint[] words)
    {
        bool unchanged = way is Way.Unchanged or Way.UnchangedExits;
        if (unchanged)
        {
            Assert.SkipUnless(CpuEngine.UnchangedHost, "the guest's code runs unchanged on macOS on Apple silicon and on Windows on Arm");
            Assert.SkipWhen(CpuEngine.WhyNoHypervisor() is not null, CpuEngine.WhyNoHypervisor() ?? "");
        }
        else if (way != Way.Tlb) Assert.SkipWhen(CpuEngine.HypervisorUnsupported is not null, $"generated code cannot run in a virtual machine here: {CpuEngine.HypervisorUnsupported}");
        else Assert.SkipUnless(CpuEngine.IsSupported, "no generated code on this host");
        // (the guest's code unchanged: every run enters the machine. A stretch on the engine's code, which the efficiency
        // mode has between the kernel's calls, is the TLB's way)
        long stretchMost = CpuEngine.StretchMost;
        if (unchanged) CpuEngine.StretchMost = 0;
        TestMachine m;
        try
        {
            m = new TestMachine(way == Way.Tlb ? new CpuEngineOptions { Complete = true, SvcExits = true }
                : new CpuEngineOptions { Complete = true, SvcExits = true, Hypervisor = true, HypervisorRequired = true, HypervisorEfficiency = way is Way.Exits or Way.UnchangedExits });
        }
        finally
        {
            CpuEngine.StretchMost = stretchMost;
        }
        Assert.Equal(unchanged, m.Engine.RunsUnchanged);
        Assert.Equal(way is Way.Exits or Way.Mailbox, m.Engine.InVm);
        // (the budget is time there: a run that is to end by itself gets ten seconds)
        if (unchanged) m.Budget = 10_000_000_000;
        words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(Data + 4096, TestMachine.SparePage + 1, write: true);
        m.Pc = At;
        return m;
    }

    /// <summary>Every form of access that has a translation, through X1; X2 is an offset of 16.</summary>
    private static readonly (string Name, uint Word)[] s_accesses =
    [
        ("LDR X0, [X1]", 0xF9400020), ("LDR X0, [X1, #8]", 0xF9400420), ("LDUR X0, [X1, #-8]", 0xF85F8020),
        ("LDR X0, [X1], #8", 0xF8408420), ("LDR X0, [X1, #8]!", 0xF8408C20), ("LDR X0, [X1, X2]", 0xF8626820),
        ("LDR X0, [X1, W2, UXTW #3]", 0xF8625820), ("LDR W0, [X1]", 0xB9400020), ("LDRH W0, [X1]", 0x79400020),
        ("LDRB W0, [X1]", 0x39400020), ("LDRSW X0, [X1]", 0xB9800020), ("LDRSB X0, [X1]", 0x39800020),
        ("STR X3, [X1]", 0xF9000023), ("STR X3, [X1], #8", 0xF8008423), ("STR X3, [X1, #8]!", 0xF8008C23),
        ("STR X3, [X1, X2]", 0xF8226823), ("STR W3, [X1]", 0xB9000023), ("STRH W3, [X1]", 0x79000023), ("STRB W3, [X1]", 0x39000023),
        ("LDP X0, X4, [X1]", 0xA9401020), ("LDP X0, X4, [X1], #16", 0xA8C11020), ("LDP X0, X4, [X1, #16]!", 0xA9C11020),
        ("LDP X1, X4, [X1]", 0xA9401021), ("LDP W0, W4, [X1]", 0x29401020), ("LDPSW X0, X4, [X1]", 0x69401020),
        ("STP X3, X4, [X1]", 0xA9001023), ("STP X3, X4, [X1, #-16]!", 0xA9BF1023), ("STP X3, X4, [X1], #16", 0xA8811023),
        ("LDR Q0, [X1]", 0x3DC00020), ("LDR Q0, [X1, X2, LSL #4]", 0x3CE27820), ("LDR Q0, [X1], #16", 0x3CC10420),
        ("LDR D0, [X1]", 0xFD400020), ("LDR S0, [X1]", 0xBD400020), ("LDR H0, [X1]", 0x7D400020), ("LDR B0, [X1]", 0x3D400020),
        ("STR Q3, [X1]", 0x3D800023), ("STR D3, [X1]", 0xFD000023), ("STR S3, [X1]", 0xBD000023),
        ("LDP Q0, Q4, [X1]", 0xAD401020), ("LDP D0, D4, [X1], #16", 0x6CC11020), ("STP Q3, Q4, [X1], #32", 0xAC811023),
        ("LD1 {V0.16B}, [X1]", 0x4C407020), ("LD1 {V0.16B-V3.16B}, [X1], #64", 0x4CDF2020), ("LD2 {V0.16B, V1.16B}, [X1]", 0x4C408020),
        ("LD4 {V0.4S-V3.4S}, [X1]", 0x4C400820), ("LD1R {V0.4S}, [X1]", 0x4D40C820), ("LD1 {V0.S}[1], [X1]", 0x0D409020),
        ("ST1 {V3.16B}, [X1]", 0x4C007023), ("ST2 {V3.16B, V4.16B}, [X1]", 0x4C008023), ("ST1 {V3.S}[1], [X1]", 0x0D009023),
        ("LDAR X0, [X1]", 0xC8DFFC20), ("STLR X3, [X1]", 0xC89FFC23), ("LDAPR X0, [X1]", 0xF8BFC020),
        ("LDADD X3, X0, [X1]", 0xF8230020), ("SWP X3, X0, [X1]", 0xF8238020), ("LDSMAX X3, X0, [X1]", 0xF8234020), ("CAS X0, X3, [X1]", 0xC8A07C23),
        ("DC ZVA, X1", 0xD50B7421),
    ];

    /// <summary>Through a tagged address each form does what it does through the plain one, and in the machine by itself.</summary>
    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void EveryAccessIgnoresTheTopByte(Way way)
    {
        // CMP X5, X6; the access; CSET X7, LO; CSET X8, GT: the flags live across the access
        uint[] words = [.. s_accesses.SelectMany(a => (uint[])[0xEB0600BF, a.Word, 0x9A9F27E7, 0x9A9FD7E8, Svc])];
        using var m = NewMachine(way, words);
        byte[]? RunOne(int index, ulong tag)
        {
            var data = new Span<byte>(m.Page(TestMachine.DataPage), 4096);
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 37 + (i >> 8));
            new Span<byte>(m.Regs, 800).Clear();
            m.X(1) = Data + 256 | tag; m.X(2) = 16; m.X(3) = 0x8123_4567_89AB_CDEF; m.X(4) = 0x1122_3344_5566_7788;
            m.X(5) = 3; m.X(6) = 9; m.X(31) = TestMachine.StackTop;
            for (int v = 3; v < 5; v++) { m.V(v) = 0x0102_0304_0506_0708UL * (ulong)v; m.V(v, 1) = 0x1112_1314_1516_1718UL * (ulong)v; }
            m.Pc = At + (ulong)index * 20;
            Assert.True(CpuExit.Syscall == m.Run(out _), $"{s_accesses[index].Name}, tag {tag:x}: a fault at {m.Engine.FaultAddress:x}");
            Assert.True((m.X(7), m.X(8)) == (1, 0), $"{s_accesses[index].Name}, tag {tag:x}: the flags after it say {m.X(7)}, {m.X(8)}");
            // (a base that is written back keeps its tag, one that is loaded has none)
            if ((m.X(1) ^ Data) >> 56 == tag >> 56) m.X(1) &= 0x00FF_FFFF_FFFF_FFFF;
            return [.. new ReadOnlySpan<byte>(m.Regs, 800), .. data];
        }
        for (int i = 0; i < s_accesses.Length; i++)
            Assert.True(RunOne(i, 0)!.AsSpan().SequenceEqual(RunOne(i, Tag)), $"{s_accesses[i].Name} does something else through a tagged address");
        // An access that leaves the machine for the interpreter costs thousands of others: the first tagged one alone
        if (way is Way.Exits or Way.Mailbox) Assert.Contains("; 1 guest faults,", m.Engine.HypervisorReport);
    }

    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void ALoadExclusiveAndItsStoreTakeATaggedAddress(Way way)
    {
        // LDXR X0, [X1]; ADD X0, X0, #1; STXR W2, X0, [X1]; LDXP X3, X4, [X1]; STXP W5, X3, X3, [X1]; SVC
        using var m = NewMachine(way, 0xC85F7C20, 0x91000400, 0xC8027C20, 0xC87F1023, 0xC8250C23, Svc);
        ulong* data = (ulong*)m.Page(TestMachine.DataPage);
        data[0] = 41; data[1] = 7;
        m.X(1) = Data | Tag; m.X(2) = m.X(5) = 9;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal((0UL, 42UL, 7UL, 0UL), (m.X(2), m.X(3), m.X(4), m.X(5)));
        Assert.Equal((42UL, 42UL), (data[0], data[1]));
    }

    /// <summary>Generated code in a machine takes SP as it is, since Linux wants no tag there: one that has a tag is the interpreter's.</summary>
    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void AStackPointerMayHaveATagToo(Way way)
    {
        // STP X3, X4, [SP, #-16]!; LDR X0, [SP, #8]; LDR Q0, [SP]; LDP X5, X6, [SP], #16; SVC
        using var m = NewMachine(way, 0xA9BF13E3, 0xF94007E0, 0x3DC003E0, 0xA8C11BE5, Svc);
        foreach (ulong tag in (ReadOnlySpan<ulong>)[0, Tag])
        {
            m.Pc = At; m.X(3) = 3 | tag; m.X(4) = 4 | tag; m.X(31) = TestMachine.StackTop | tag;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal((4 | tag, 3 | tag, 4 | tag), (m.X(0), m.X(5), m.X(6)));
            Assert.Equal((3 | tag, 4 | tag), (m.V(0), m.V(0, 1)));
            Assert.Equal(TestMachine.StackTop | tag, m.X(31));
        }
    }

    /// <summary>The fault has the address without its tag, which is what Linux looks for; bits 55..48 are part of it.</summary>
    [Theory]
    [InlineData(Way.Tlb, 0xB400_0000_7000_0010UL)]
    [InlineData(Way.Exits, 0xB400_0000_7000_0010UL)]
    [InlineData(Way.Mailbox, 0xB400_0000_7000_0010UL)]
    [InlineData(Way.Unchanged, 0xB400_0000_7000_0010UL)]
    [InlineData(Way.UnchangedExits, 0xB400_0000_7000_0010UL)]
    [InlineData(Way.Tlb, 0x0001_0000_0080_0000UL)]
    [InlineData(Way.Exits, 0x0001_0000_0080_0000UL)]
    [InlineData(Way.Mailbox, 0x0001_0000_0080_0000UL)]
    [InlineData(Way.Unchanged, 0x0001_0000_0080_0000UL)]
    [InlineData(Way.UnchangedExits, 0x0001_0000_0080_0000UL)]
    [InlineData(Way.Tlb, 0xB480_0000_0080_0000UL)]
    [InlineData(Way.Exits, 0xB480_0000_0080_0000UL)]
    [InlineData(Way.Mailbox, 0xB480_0000_0080_0000UL)]
    [InlineData(Way.Unchanged, 0xB480_0000_0080_0000UL)]
    [InlineData(Way.UnchangedExits, 0xB480_0000_0080_0000UL)]
    [InlineData(Way.Tlb, 0xFFFF_FFFF_FFFF_FFF0UL)]
    [InlineData(Way.Exits, 0xFFFF_FFFF_FFFF_FFF0UL)]
    [InlineData(Way.Mailbox, 0xFFFF_FFFF_FFFF_FFF0UL)]
    [InlineData(Way.Unchanged, 0xFFFF_FFFF_FFFF_FFF0UL)]
    [InlineData(Way.UnchangedExits, 0xFFFF_FFFF_FFFF_FFF0UL)]
    public void AFaultHasTheAddressWithoutItsTag(Way way, ulong address)
    {
        foreach (var (word, write) in (ReadOnlySpan<(uint, bool)>)[(0xF9400020, false), (0xF9000020, true), (0x3DC00020, false), (0xF8408C20, false)])
        {
            using var m = NewMachine(way, word, Svc);
            ulong first = word == 0xF8408C20 ? 8UL : 0; // (LDR X0, [X1, #8]!)
            m.X(1) = address - first;
            Assert.Equal(CpuExit.Fault, m.Run(out _));
            Assert.Equal((At, address & 0x00FF_FFFF_FFFF_FFFF, write, false), (m.Pc, m.Engine.FaultAddress, m.Engine.FaultWrite, m.Engine.FaultExec));
            Assert.Equal(address - first, m.X(1));
        }
    }

    /// <summary>The program counter is no data address: a branch to a tagged address is a fault there, tag and all.</summary>
    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void ABranchKeepsTheTopByte(Way way)
    {
        using var m = NewMachine(way, 0xD61F0020, Svc); // BR X1
        m.X(1) = (At + 4) | Tag;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal(((At + 4) | Tag, true), (m.Engine.FaultAddress, m.Engine.FaultExec));
    }

    /// <summary>
    /// Code made for a machine takes no time to take tags off before a program has one: an address that is no page's
    /// with a tag or without (a wild pointer) does not count, and neither do untagged accesses.
    /// </summary>
    [Theory]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    public void CodeTakesTagsOffOnceAProgramHasOne(Way way)
    {
        using var m = NewMachine(way, 0xF9400020, Svc); // LDR X0, [X1]
        CpuExit Load(ulong address)
        {
            m.Pc = At; m.X(1) = address;
            return m.Run(out _);
        }
        *(ulong*)m.Page(TestMachine.DataPage) = 7;
        Assert.Equal(CpuExit.Syscall, Load(Data));
        Assert.Equal(CpuExit.Fault, Load(0xB400_0000_7000_0010));
        Assert.Equal(CpuExit.Fault, Load(0x0001_0000_0000_0000 | Data));
        Assert.False(m.Engine.TakesTagsOff);
        Assert.Equal(CpuExit.Syscall, Load(Data | Tag));
        Assert.True(m.Engine.TakesTagsOff);
        Assert.Equal(7UL, m.X(0));
        m.X(0) = 0;
        Assert.Equal(CpuExit.Syscall, Load(Data | Tag));
        Assert.Equal(7UL, m.X(0));
        Assert.Equal(CpuExit.Syscall, Load(Data));
        Assert.Equal(CpuExit.Fault, Load(0xB400_0000_7000_0010));
        Assert.Equal(0x7000_0010UL, m.Engine.FaultAddress);
    }

    /// <summary>
    /// An entry of the TLB that another page has put out of its place is kept (CpuEngine.TlbSecond.cs), with its tag:
    /// a flush, which names the page without one, takes it from there too.
    /// </summary>
    [Theory]
    [InlineData(false, 0xF9400020u)] // LDR X0, [X1]
    [InlineData(true, 0xF9400020u)]
    [InlineData(false, 0xC87F1020u)] // LDXP X0, X4, [X1]
    [InlineData(true, 0xC87F1020u)]
    public void AFlushTakesATaggedEntryThatWasPutOut(bool alone, uint word)
    {
        Assert.SkipUnless(alone ? CpuEngine.AloneSupported : CpuEngine.IsSupported, "the engine does not run so on this host");
        var options = alone ? new CpuEngineOptions { Complete = true, SvcExits = true, Backend = CpuBackend.None } : new CpuEngineOptions { Complete = true, SvcExits = true };
        using var m = new TestMachine(options);
        new uint[] { word, Svc }.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 2));
        m.Map(At, TestMachine.SparePage, execute: true);
        ulong other = Data + (ulong)options.TlbEntries * 4096; // (the same place of the TLB)
        *(ulong*)m.Page(TestMachine.DataPage) = 1;
        *(ulong*)m.Page(TestMachine.SparePage + 1) = 2;
        *(ulong*)m.Page(TestMachine.SparePage + 2) = 3;
        m.Map(other, TestMachine.SparePage + 1, write: true);
        ulong Load(ulong address)
        {
            m.Pc = At; m.X(1) = address;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            return m.X(0);
        }
        for (int turn = 0; turn < 4; turn++)
        {
            m.Map(Data, turn % 2 == 0 ? TestMachine.DataPage : TestMachine.SparePage + 2, write: true);
            m.Engine.FlushRange(Data, Data + 4096);
            ulong expected = turn % 2 == 0 ? 1UL : 3;
            foreach (ulong tag in (ReadOnlySpan<ulong>)[Tag, 0, Tag, 0x5AUL << 56, Tag])
            {
                Assert.Equal(expected, Load(Data | tag));
                Assert.Equal(2UL, Load(other));
            }
        }
    }

    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void ATaggedAccessMayLieInTwoPages(Way way)
    {
        // STP X3, X4, [X1]; LDP X5, X6, [X1]; SVC
        using var m = NewMachine(way, 0xA9001023, 0xA9401825, Svc);
        m.X(1) = Data + 4096 - 8 - 4 | Tag; m.X(3) = 0x0102_0304_0506_0708; m.X(4) = 0x1112_1314_1516_1718;
        Assert.Equal(CpuExit.Syscall, m.Run(out _));
        Assert.Equal((m.X(3), m.X(4)), (m.X(5), m.X(6)));
        Assert.Equal((uint)(m.X(4) >> 32), *(uint*)(m.Page(TestMachine.SparePage + 1)));
    }

    /// <summary>
    /// A flush names the page without a tag: neither what generated code found through a tagged address nor what the
    /// interpreter did (LDXP is its own) is there afterwards.
    /// </summary>
    [Theory]
    [InlineData(Way.Tlb, 0xF9400020u)] // LDR X0, [X1]
    [InlineData(Way.Exits, 0xF9400020u)]
    [InlineData(Way.Mailbox, 0xF9400020u)]
    [InlineData(Way.Unchanged, 0xF9400020u)]
    [InlineData(Way.UnchangedExits, 0xF9400020u)]
    [InlineData(Way.Tlb, 0xC87F1020u)] // LDXP X0, X4, [X1]
    [InlineData(Way.Exits, 0xC87F1020u)]
    [InlineData(Way.Mailbox, 0xC87F1020u)]
    [InlineData(Way.Unchanged, 0xC87F1020u)]
    [InlineData(Way.UnchangedExits, 0xC87F1020u)]
    public void AFlushTakesWhatATaggedAccessFound(Way way, uint word)
    {
        using var m = NewMachine(way, word, 0xF9400043, Svc); // and LDR X3, [X2]
        *(ulong*)m.Page(TestMachine.DataPage) = 1;
        *(ulong*)m.Page(TestMachine.SparePage + 2) = 2;
        foreach (var (page, value) in (ReadOnlySpan<(int, ulong)>)[(TestMachine.DataPage, 1), (TestMachine.SparePage + 2, 2), (TestMachine.DataPage, 1)])
        {
            m.Map(Data, page, write: true);
            m.Engine.FlushRange(Data, Data + 4096);
            foreach (ulong tag in (ReadOnlySpan<ulong>)[Tag, 0, 0x5AUL << 56])
            {
                m.Pc = At; m.X(1) = Data | tag; m.X(2) = Data;
                Assert.Equal(CpuExit.Syscall, m.Run(out _));
                Assert.Equal((value, value), (m.X(0), m.X(3)));
            }
        }
        m.Unmap(Data);
        m.Engine.FlushRange(Data, Data + 4096);
        m.Pc = At; m.X(1) = Data | Tag;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal((At, Data), (m.Pc, m.Engine.FaultAddress));
    }

    /// <summary>What an address space had through tagged addresses is not taken for another's when it comes back.</summary>
    [Theory]
    [InlineData(Way.Tlb)]
    [InlineData(Way.Exits)]
    [InlineData(Way.Mailbox)]
    [InlineData(Way.Unchanged)]
    [InlineData(Way.UnchangedExits)]
    public void AnAddressSpaceThatComesBackReadsItsOwnPages(Way way)
    {
        using var m = NewMachine(way, 0xF9400020, Svc); // LDR X0, [X1]
        *(ulong*)m.Page(TestMachine.DataPage) = 1;
        *(ulong*)m.Page(TestMachine.SparePage + 2) = 2;
        for (int turn = 0; turn < 6; turn++)
        {
            m.Map(Data, turn % 2 == 0 ? TestMachine.DataPage : TestMachine.SparePage + 2, write: true);
            m.Engine.SwitchSpace((ulong)(turn % 2) + 1);
            m.Pc = At; m.X(1) = Data | Tag;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal((ulong)(turn % 2) + 1, m.X(0));
        }
    }
}
