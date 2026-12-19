using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu.Test;

/// <summary>The x64 tables and generated jumps, also on builders without KVM or WHP.</summary>
public unsafe class X64MachineTests
{
    private const ulong Code = TestMachine.CodeAt, Data = TestMachine.DataAt;

    // Guest-physical addresses are host pointers. We can inspect the real page tables and calls, and
    // run blocks that touch only the register file and the engine's own memory directly on the host.
    private sealed class Local : Hypervisor
    {
        public Local() : base(false) => Open();
        public override uint Processor => 0;
        public override long Runs => Calls;
        public override long Ticks => 0;
        protected override int Reservations => 0;
        protected override void StartProcessor() { }
        protected override void DisposeProcessor() { }
        protected override Stop RunProcessor() => throw new NotSupportedException();
        public override ulong GpaOf(void* host) => (ulong)host;
        public override void Private(void* host, nuint bytes) { }
        public override void Resume() => throw new NotSupportedException();
        public override void Redirect(ulong rip) => throw new NotSupportedException();

        public ulong NextRoot()
        {
            Post(0, 0, 0, 0, 0, 0);
            return *(ulong*)(_box + BoxRoot);
        }

        private int _result;
        public override void Call(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3)
        {
            Post(function, rsp, a0, a1, a2, a3);
            _result = ((delegate* unmanaged<ulong, ulong, ulong, ulong, int>)function)(a0, a1, a2, a3);
        }

        public override bool Await(out ulong rax, out Fault fault)
        {
            rax = (ulong)_result;
            fault = default;
            return true;
        }
    }

    private static TestMachine NewMachine(out Local vm, bool calls = false, int spaces = 2)
    {
        Assert.SkipUnless(CpuEngine.Supports(Architecture.X64), "x64 generated code");
        return new TestMachine(new CpuEngineOptions
        {
            Backend = CpuBackend.Native, HostArchitecture = Architecture.X64, CodeCacheBytes = 8 << 20, Spaces = spaces,
            CallRet = calls && !CpuEngine.ReturnsAreChecked,
        }, vm = new Local());
    }

    [Fact]
    public void RootsRetainOnlyMappingsThatTheGuestStillAllows()
    {
        using var m = NewMachine(out var vm);
        byte* data = m.Page(TestMachine.DataPage), other = m.Page(TestMachine.SparePage);
        const ulong v = Data >> 12;
        m.Engine.SwitchSpace(1);
        ulong first = vm.NextRoot();
        Assert.NotEqual(0UL, first);
        Assert.Equal(0UL, vm.NextRoot());
        Assert.True(vm.MapGuest(v, data, true));
        m.Engine.SwitchSpace(2);
        ulong second = vm.NextRoot();
        Assert.NotEqual(first, second);
        Assert.False(vm.IsGuestMapped(v, false));
        m.Map(Data, TestMachine.SparePage, write: true);
        Assert.True(vm.MapGuest(v, other, true));
        vm.WriteProtect(data);
        Assert.True(vm.IsGuestMapped(v, true));

        m.Map(Data, TestMachine.DataPage, write: true);
        m.Engine.SwitchSpace(1);
        Assert.Equal(first, vm.NextRoot());
        Assert.True(vm.IsGuestMapped(v, false));
        Assert.False(vm.IsGuestMapped(v, true));
        Assert.True(vm.MapGuest(v, data, true));
        m.Engine.SwitchSpace(2); // its old page is no longer mapped
        Assert.Equal(second, vm.NextRoot());
        Assert.False(vm.IsGuestMapped(v, false));
        m.Map(Data, TestMachine.DataPage);
        m.Engine.SwitchSpace(1); // write permission went away
        Assert.False(vm.IsGuestMapped(v, true));
        vm.MapGuest(v, data, false);
        m.Engine.SwitchSpace(3);
        Assert.Equal(second, vm.NextRoot()); // the least recently used root
        Assert.False(vm.IsGuestMapped(v, false));
        m.Engine.FlushAll();
        m.Engine.SwitchSpace(1);
        Assert.False(vm.IsGuestMapped(v, false));
    }

    [Fact]
    public void NoRememberedSpacesStartsEveryTurnEmpty()
    {
        using var m = NewMachine(out var vm, spaces: 0);
        m.Engine.SwitchSpace(1);
        vm.MapGuest(Data >> 12, m.Page(TestMachine.DataPage), true);
        m.Engine.SwitchSpace(2);
        m.Engine.SwitchSpace(1);
        Assert.False(vm.IsGuestMapped(Data >> 12, false));
    }

    [Fact]
    public void PrivateLeavesBesideTheEnginesOwnPagesStayPrivate()
    {
        using var m = NewMachine(out var vm);
        byte* own = m.Page(0), data = m.Page(1), later = m.Page(2);
        ulong v = ((ulong)data - Hypervisor.GuestBase) >> 12;
        m.Map(v << 12, 1);
        vm.MapOwn(own, 4096, false, false);
        m.Engine.SwitchSpace(1);
        Assert.False(vm.MapGuest(v - 1, data, false));
        Assert.True(vm.MapGuest(v, data, false));
        m.Engine.SwitchSpace(2);
        Assert.False(vm.IsGuestMapped(v, false));
        vm.MapOwn(later, 4096, true, false);
        m.Engine.SwitchSpace(1);
        Assert.True(vm.IsOwnMapped(own));
        Assert.True(vm.IsOwnMapped(later));
        Assert.True(vm.IsGuestMapped(v, false));
        m.Engine.FlushAll();
        Assert.True(vm.IsOwnMapped(own));
        Assert.True(vm.IsOwnMapped(later));
        Assert.False(vm.IsGuestMapped(v, false));

        // The private path to these engine pages survives the flush and can be used again.
        vm.MapGuest(v, data, true);
        m.Engine.FlushAll();
        Assert.False(vm.IsGuestMapped(v, false));
        Assert.True(vm.IsOwnMapped(later));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinkedCallsReachAnOlderPageWithoutLeavingTheMachine(bool calls)
    {
        using var m = NewMachine(out _, calls);
        m.Engine.SwitchSpace(1);
        long instructions = m.RunToEnd(Programs.CallFar);
        m.RunToEnd(Programs.CallFar);
        Assert.Equal(1011UL, m.X(0));
        // Age the target out of the primary slots.
        for (int i = 0; i < 8; i++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
        }
        Assert.Null(m.Engine.CurrentPage((Code >> 12) + 1));
        long exits = m.Engine.Statistics.NativeExits;
        Assert.Equal(instructions, m.RunToEnd(Programs.CallFar));
        Assert.Equal(1011UL, m.X(0));
        Assert.Equal(exits + 1, m.Engine.Statistics.NativeExits);

        // Neither a flush nor a change of the source may leave the old target usable.
        *(uint*)m.At(Code + Programs.Far) = 0xD28002C0; // mov x0, #22
        m.Engine.FlushRange(Code + 4096, Code + 8192);
        m.RunToEnd(Programs.CallFar);
        Assert.Equal(1022UL, m.X(0));
    }

    [Fact]
    public void TheSameIndirectTargetInAnotherSpaceNeedsItsOwnPageId()
    {
        using var m = NewMachine(out _);
        const ulong target = Code + 4096;
        *(uint*)m.At(Code + Programs.Sum) = 0xD61F0140; // br x10
        *(uint*)m.At(target) = 0xD2800020; // mov x0, #1
        *(uint*)m.Page(TestMachine.SparePage) = 0xD2800040; // mov x0, #2
        m.X(10) = target;

        for (int i = 0; i < 12; i++)
        {
            int space = i % 2;
            m.Map(target, space == 0 ? TestMachine.CodePage + 1 : TestMachine.SparePage, execute: true);
            m.Engine.SwitchSpace((ulong)space);
            long misses = m.Engine.Statistics.IndirectMisses;
            m.RunToEnd(Programs.Sum);
            Assert.Equal((ulong)space + 1, m.X(0));
            if (i >= 2) Assert.Equal(misses, m.Engine.Statistics.IndirectMisses);
        }
        m.Engine.SwitchSpace(0); // its target has changed while it was away
        m.RunToEnd(Programs.Sum);
        Assert.Equal(2UL, m.X(0));
        m.Unmap(target);
        m.Engine.FlushRange(target, target + 4096);
        m.Pc = Code + Programs.Sum;
        Assert.Equal(CpuExit.NoBlock, m.Run(out _));
        Assert.Equal(target, m.Pc);
    }

    [Fact]
    public void IndirectJumpsFindTranslatedTargetsEvenWhenBothWantTheSameSlot()
    {
        using var m = NewMachine(out _);
        const ulong target = Code + Programs.One, alias = target + (1UL << 32);
        m.Map(alias, TestMachine.SparePage, execute: true);
        *(uint*)m.At(alias) = 0xD2800040; // mov x0, #2
        *(uint*)m.At(Code + Programs.Sum) = 0xD61F0140; // br x10
        foreach (ulong pc in (ulong[])[alias, target, Code + Programs.Sum])
            Assert.Equal(TranslateResult.Native, m.Engine.Translate(pc));
        long misses = m.Engine.Statistics.IndirectMisses;
        for (int i = 0; i < 10; i++)
        {
            m.X(10) = (i & 1) == 0 ? target : alias;
            m.RunToEnd(Programs.Sum);
            Assert.Equal((ulong)(1 + (i & 1)), m.X(0));
        }
        Assert.Equal(misses, m.Engine.Statistics.IndirectMisses);
        *(uint*)m.At(alias) = 0xD2800060; // mov x0, #3
        m.Engine.ContentsChanged(m.Page(TestMachine.SparePage));
        m.RunToEnd(Programs.Sum);
        Assert.Equal(3UL, m.X(0));
        Assert.True(m.Engine.Statistics.IndirectMisses > misses);
        m.Engine.ForgetCode();
        m.X(10) = target + 1;
        m.Pc = Code + Programs.Sum;
        Assert.Equal(CpuExit.NoBlock, m.Run(out _));
        Assert.Equal(target + 1, m.Pc);
    }
}
