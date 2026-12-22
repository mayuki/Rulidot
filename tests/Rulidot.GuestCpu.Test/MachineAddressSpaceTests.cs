using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// Address spaces that take turns on a CPU whose generated code runs in a virtual machine (<see cref="CpuEngine.SwitchSpace"/>):
/// each reads and writes its own pages as its page tables have them now, whatever the machine's page tables kept of
/// it. The Android CPU (src/Rulidroid/api34/spaces.patch) keeps them for each address space. The test plays
/// the kernel, which says nothing of what it changes in an address space that is not the CPU's.
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class MachineAddressSpaceTests
{
    private const ulong At = 0x50_0000, Data = TestMachine.DataAt;
    private const uint Svc = 0xD4000001;
    private const ulong Load = At, Store = At + 8;

    private static TestMachine NewMachine(bool spin)
    {
        Assert.SkipWhen(CpuEngine.HypervisorUnsupported is not null, $"generated code cannot run in a virtual machine here: {CpuEngine.HypervisorUnsupported}");
        var m = new TestMachine(new CpuEngineOptions { Complete = true, SvcExits = true, Hypervisor = true, HypervisorRequired = true, HypervisorEfficiency = !spin });
        // LDR X0, [X1]; SVC; STR X3, [X1]; SVC
        new uint[] { 0xF9400020, Svc, 0xF9000023, Svc }.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 4));
        m.Map(At, TestMachine.SparePage, execute: true);
        return m;
    }

    private readonly struct Freed(nint memory) : IDisposable
    {
        public void Dispose() => NativeMemory.AlignedFree((void*)memory);
    }

    private static CpuExit Access(TestMachine m, ulong program, ulong address, ulong value = 0)
    {
        m.Pc = program; m.X(1) = address; m.X(3) = value;
        return m.Run(out _);
    }

    /// <summary>
    /// Dozens of address spaces, a few of them often, with pages in every relation to each other (and beside the
    /// engine's own memory, which the machine has at the host's addresses): loads and stores against a model.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void EachReadsAndWritesWhatItsPageTablesSay(bool spin, int seed)
    {
        using var m = NewMachine(spin);
        var random = new Random(seed);
        // The machine has a guest's address less 2^47 at the host's. So these pages lie in tables that lead to the engine's
        // memory too: beside the register file, and where memory is that is nobody else's (a page of the engine's own
        // must not be there: the guest would find it, Hypervisor.cs)
        const int Room = 64 << 20;
        nint room = (nint)NativeMemory.AlignedAlloc(Room, 4096);
        using var free = new Freed(room);
        const ulong Up = 0x8000_0000_0000;
        ulong registers = (ulong)m.Regs + Up, empty = (ulong)room + Up;
        ulong[] places =
        [
            Data, Data + 0x1000, Data + 0x5000, Data + 0x20_0000, Data + 0x4000_0000, 0x7F_FFFF_F000, 0x5555_5555_4000, 0x7FFF_FFFF_F000,
            0xAAAA_AAAA_0000, 0xFFFF_9C66_7000, 0xFFFF_FFFF_F000, registers + 0x1000, registers + 0x5000, empty, empty + 0x21_0000, empty + 0x3FF_F000,
        ];
        // The pages, among them the one that the program is in (its stores go behind the code)
        int[] pages = [TestMachine.DataPage, TestMachine.SparePage, TestMachine.SparePage + 2, TestMachine.SparePage + 3, TestMachine.SparePage + 4, TestMachine.SparePage + 5];
        var memory = new ulong[TestMachine.Pages, 4];
        foreach (int page in pages)
            for (int i = 0; i < 4; i++) *(ulong*)(m.Page(page) + 2048 + i * 8) = memory[page, i] = (ulong)(page * 100 + i);

        var spaces = new Dictionary<ulong, (int Page, bool Write)>[90];
        for (int i = 0; i < spaces.Length; i++) spaces[i] = [];
        int now = 0;
        (int, bool)? Any() => random.Next(4) == 0 ? null : (pages[random.Next(pages.Length)], random.Next(3) != 0);
        void Change(int space, ulong place)
        {
            if (Any() is { } mapped) spaces[space][place] = mapped; else spaces[space].Remove(place);
            if (space == now) Tell(place);
        }
        void Tell(ulong place)
        {
            if (spaces[now].TryGetValue(place, out var mapped)) m.Map(place, mapped.Page, write: mapped.Write); else m.Unmap(place);
        }
        void Switch(int space)
        {
            now = space;
            foreach (ulong place in places) Tell(place);
            m.Engine.SwitchSpace((ulong)space + 1);
        }
        for (int i = 0; i < spaces.Length; i++) foreach (ulong place in places) Change(i, place);
        Switch(0);

        long loads = 0, stores = 0, faults = 0;
        for (int step = 0; step < 30_000; step++)
        {
            ulong place = places[random.Next(places.Length)];
            int what = random.Next(100);
            if (what < 20) Switch(random.Next(10) == 0 ? random.Next(spaces.Length) : random.Next(5));
            else if (what < 25) Change(random.Next(3) == 0 ? random.Next(spaces.Length) : random.Next(5), place);
            if (what < 20) continue;
            if (what < 25)
            {
                // (whichever address space it was of: a flush of the CPU's does no harm)
                if (random.Next(8) == 0) m.Engine.FlushAll(); else m.Engine.FlushRange(place, place + 4096);
                continue;
            }
            bool store = what < 60, mapped = spaces[now].TryGetValue(place, out var at);
            int slot = random.Next(4);
            ulong value = (ulong)random.NextInt64(), address = place + 2048 + (ulong)slot * 8;
            CpuExit exit = Access(m, store ? Store : Load, address, value);
            string where = $"step {step}, address space {now}, a {(store ? "store" : "load")} at {address:x}, mapped {(mapped ? at : null)}";
            if (!mapped || store && !at.Write)
            {
                Assert.True(exit == CpuExit.Fault && m.Engine.FaultAddress == address && m.Engine.FaultWrite == store, $"{where}: {exit} at {m.Engine.FaultAddress:x}");
                faults++;
                continue;
            }
            Assert.True(exit == CpuExit.Syscall, $"{where}: {exit} at {m.Engine.FaultAddress:x}");
            if (store) { memory[at.Page, slot] = value; stores++; }
            else { Assert.True(m.X(0) == memory[at.Page, slot], $"{where}: {m.X(0)} is not {memory[at.Page, slot]}"); loads++; }
            Assert.True(*(ulong*)(m.Page(at.Page) + 2048 + slot * 8) == memory[at.Page, slot], $"{where}: the page has something else");
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{loads:N0} loads, {stores:N0} stores, {faults:N0} faults\n{m.Engine.HypervisorReport}");
        Assert.True(loads > 1000 && stores > 1000 && faults > 1000);
    }

    /// <summary>One address space writes code that another runs, in turns: the one that writes finds its page writable, the other its code new.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeThatAnotherAddressSpaceWritesIsNewEachTurn(bool spin)
    {
        using var m = NewMachine(spin);
        const ulong Code = 0x60_0000;
        for (uint turn = 0; turn < 200; turn++)
        {
            m.Unmap(Code);
            m.Map(Data, TestMachine.SparePage + 2, write: true);
            m.Engine.SwitchSpace(1);
            Assert.Equal(CpuExit.Syscall, Access(m, Store, Data, (ulong)Svc << 32 | 0xD2800000 | turn << 5)); // MOVZ X0, #turn; SVC
            m.Unmap(Data);
            m.Map(Code, TestMachine.SparePage + 2, execute: true);
            m.Engine.SwitchSpace(2);
            m.Pc = Code;
            Assert.Equal(CpuExit.Syscall, m.Run(out _));
            Assert.Equal(turn, m.X(0));
        }
    }

    /// <summary>
    /// A page is writable at one address and code at another, of one address space that went and came back: from the time
    /// that code is made from it, each store into it is seen, whether its writable mapping is older or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeWrittenThroughAMappingThatCameBackIsNew(bool spin)
    {
        using var m = NewMachine(spin);
        for (uint turn = 0; turn < 200; turn++)
        {
            // Another page of code each turn (of four), with its writable address in use before its code is made
            int page = TestMachine.SparePage + 2 + (int)(turn / 50);
            ulong data = Data + 0x20_0000 + turn / 50 * 0x1000, code = 0x60_0000 + turn / 50 * 0x1000;
            m.Map(data, page, write: true);
            m.Map(code, page, execute: true);
            m.Engine.SwitchSpace(1);
            Assert.Equal(CpuExit.Syscall, Access(m, Store, data, (ulong)Svc << 32 | 0xD2800000 | turn << 5)); // MOVZ X0, #turn; SVC
            if (turn % 3 != 0) { m.Engine.SwitchSpace(2); m.Engine.SwitchSpace(1); }
            for (uint i = 0; i < 3; i++)
            {
                m.Pc = code;
                Assert.Equal(CpuExit.Syscall, m.Run(out _));
                Assert.Equal(turn + i * 1000, m.X(0));
                Assert.Equal(CpuExit.Syscall, Access(m, Store, data, (ulong)Svc << 32 | 0xD2800000 | turn + (i + 1) * 1000 << 5));
            }
        }
    }

#if RULIDOT_ANDROID_CPU
    /// <summary>What two address spaces use turn after turn is asked for once, however many pages apart it lies.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PagesInUseComeBackWithoutAPageFault(bool spin)
    {
        using var m = NewMachine(spin);
        ulong[] places = [Data, Data + 0x20_0000, Data + 0x4000_0000, 0xFFFF_9C66_7000];
        long fills = 0;
        for (int turn = 0; turn < 400; turn++)
        {
            for (int i = 0; i < places.Length; i++) m.Map(places[i], TestMachine.SparePage + 2 + (turn + i) % 2, write: true);
            m.Engine.SwitchSpace((ulong)(turn % 2) + 1);
            foreach (ulong place in places)
            {
                Assert.Equal(CpuExit.Syscall, Access(m, Store, place, (ulong)turn));
                Assert.Equal(CpuExit.Syscall, Access(m, Load, place));
                Assert.Equal((ulong)turn, m.X(0));
            }
            if (turn == 1) fills = m.Engine.Statistics.TlbFills;
        }
        Assert.Equal(fills, m.Engine.Statistics.TlbFills);
    }

    /// <summary>A page that is not used any more is let go after some turns, and one in use stays.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APageThatIsNotUsedIsLetGo(bool spin)
    {
        using var m = NewMachine(spin);
        const ulong Once = Data + 0x20_0000;
        m.Map(Once, TestMachine.SparePage + 2, write: true);
        m.Engine.SwitchSpace(1);
        Assert.Equal(CpuExit.Syscall, Access(m, Load, Data));
        Assert.Equal(CpuExit.Syscall, Access(m, Load, Once));
        long fills = m.Engine.Statistics.TlbFills;
        for (int turn = 0; turn < 300; turn++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
            Assert.Equal(CpuExit.Syscall, Access(m, Load, Data));
        }
        Assert.Equal(fills, m.Engine.Statistics.TlbFills);
        Assert.Contains(" 1 let go unused;", m.Engine.HypervisorReport);
        Assert.Equal(CpuExit.Syscall, Access(m, Load, Once));
        Assert.Equal(fills + 1, m.Engine.Statistics.TlbFills);
    }
#endif
}
