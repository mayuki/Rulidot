// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot.GuestCpu;

/// <summary>
/// The machine of the Windows Hypervisor Platform (<see cref="Hypervisor"/>): a partition, with a virtual processor
/// for each of the machine's CPUs (<see cref="WhpProcessor"/>, the platform's calls). Without the mailbox (not
/// <see cref="Hypervisor.Spinning"/>), generated code runs at CPL 3: a way out of it returns to a trampoline whose
/// OUT is an exit, and a page fault or a general protection fault is an exception exit, which the platform gives the
/// host with what it was (the partition's exception exits).
/// </summary>
/// <remarks>
/// The platform gives the memory of a process to one partition at a time: a machine made while another machine of
/// the same process has the partition gets none (the first range mapped fails), and its engine runs its code as
/// ever.
/// </remarks>
internal sealed unsafe partial class WhpHypervisor : Hypervisor
{
    // Exit reasons (WHV_RUN_VP_EXIT_REASON)
    private const uint ExitIoPort = 2, ExitHalt = 8, ExitException = 0x1002, ExitCanceled = 0x2001;

    // This engine's virtual processor, in the partition that the machine's CPUs share; the last run's exit context
    private readonly WhpProcessor _cpu;
    private byte* _exit;

    /// <inheritdoc cref="Hypervisor.Create"/>
    public WhpHypervisor(bool spin, object[]? share, int processors) : base(spin)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"the Windows Hypervisor Platform is not available: {why}");
        _cpu = new WhpProcessor(share, processors, partition =>
        {
            ulong exits = 1UL << 2; // exceptions come back as exits
            WhpProcessor.SetProperty(partition, 0x1, &exits, 8, "the extended exits");
            // #DE, #BP, #UD, #DF, #GP, #PF, #AC, #XM: none of them is the machine's to handle, and only #PF and #GP
            // (an access at a guest address of more than 48 bits) are expected (spinning: those are the machine's
            // own, its handlers ask the host by the mailbox)
            ulong exceptions = 1UL << 0 | 1UL << 3 | 1UL << 6 | 1UL << 8 | (spin ? 0 : 1UL << 13 | 1UL << 14) | 1UL << 17 | 1UL << 19;
            WhpProcessor.SetProperty(partition, 0x2, &exceptions, 8, "the exception exits");
        });
        Open();
    }

    public override ulong GpaOf(void* host) => _cpu.GpaOf(host);
    protected override (nint Start, nint End, ulong Gpa) RangeOf(void* host) => _cpu.RangeOf(host);

    // (a reservation of VirtualAlloc's is mapped whole: its size is the reservation's anyway)
    public override void Private(void* host, nuint bytes) => _cpu.Private(host);

    public override uint Processor => _cpu.Index;
    public override long Runs => _cpu.Runs;
    public override long Ticks => _cpu.Ticks;
    protected override int Reservations => _cpu.Reservations;

    protected override void DisposeProcessor() => _cpu.Dispose();

    protected override void StartProcessor()
    {
        Set(0x1C, 0x8001_0033);                                         // CR0: PG, WP, NE, ET, MP, PE
        Set(0x1E, _root);                                               // CR3
        Set(0x1F, 1UL << 5 | 1UL << 9 | 1UL << 10 | 1UL << 18);         // CR4: PAE, OSFXSR, OSXMMEXCPT, OSXSAVE
        Set(0x2001, 1UL << 8 | 1UL << 10 | 1UL << 11);                  // EFER: LME, LMA, NXE
        Set(0x27, 7);                                                   // XCR0: x87, SSE, AVX
        Set(0x2004, 0x0007_0406_0007_0406);                             // PAT: write-back
        Set(0x19, 0, 0x67UL | 0x28UL << 32 | 0x8BUL << 48);             // TR: a busy TSS, never read
        if (!Spinning)
        {
            // 64-bit mode at CPL 3: whatever generated code does that it should not (a privileged instruction) is
            // an exception, which comes back. No interrupts, no descriptor tables: nothing is delivered in the machine.
            Segment(0x13, 0x1B, 0xA0FB);                                // CS: 64-bit code, DPL 3
            foreach (uint s in (ReadOnlySpan<uint>)[0x14, 0x15, 0x12, 0x16, 0x17]) Segment(s, 0x23, 0xC0F3); // SS, DS, ES, FS, GS
            Set(0x11, 0x3002);                                          // RFLAGS: IOPL 3 (OUT is the way back)
            Commit();
            return;
        }
        Segment(0x13, SelectorCode, 0xA09B);                            // CS: 64-bit code, DPL 0
        foreach (uint s in (ReadOnlySpan<uint>)[0x14, 0x15, 0x12, 0x16, 0x17]) Segment(s, SelectorData, 0xC093); // SS, DS, ES, FS, GS
        Set(0x1B, (ulong)GdtLimit << 48, (ulong)(_system + SystemGdt)); // GDTR
        Set(0x1A, (ulong)IdtLimit << 48, (ulong)(_system + SystemIdt)); // IDTR
        Set(0x11, 0x2);                                                 // RFLAGS: no interrupts
        Set(0x03, (ulong)_box);                                         // RBX: the mailbox, for the loop
        Set(0x10, _loop);
        Commit();
    }

    // ---- the virtual processor ----

    /// <summary>What a run of the virtual processor came back with.</summary>
    private struct Exit
    {
        public uint Reason;
        public ulong Rip, Rflags;
        /// <summary>An I/O port exit: RAX.</summary>
        public ulong Rax;
        /// <summary>An exception: which, its error code, and its parameter (CR2 of a page fault).</summary>
        public int Exception;
        public uint ErrorCode;
        public ulong Address;
    }

    private void Set(uint name, ulong low, ulong high = 0) => _cpu.Set(name, low, high);

    private void Segment(uint name, ushort selector, ushort attributes) => Set(name, 0, 0xFFFF_FFFFUL | (ulong)selector << 32 | (ulong)attributes << 48);

    private void Commit()
    {
        // (spinning, the machine's thread commits registers of its own, and the TLB is flushed by the mailbox's word)
        if (_flushPending && !Spinning)
        {
            Set(0x1E, _root); // CR3 again: the processor forgets every translation (no global pages here)
            _flushPending = false;
            Flushes++;
        }
        _cpu.Commit();
    }

    /// <summary>
    /// A call into generated code: by the mailbox (<see cref="Hypervisor.Spinning"/>), or RIP at the trampoline
    /// (`call r11`, then the port's OUT), the stack, the four arguments of Windows' convention and the function in R11.
    /// </summary>
    public override void Call(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3)
    {
        if (Spinning) { Post(function, rsp, a0, a1, a2, a3); return; }
        Set(0x10, (ulong)(_system + SystemTrampoline));
        Set(0x04, rsp);
        Set(0x0B, function);
        Set(0x01, a0);
        Set(0x02, a1);
        Set(0x08, a2);
        Set(0x09, a3);
    }

    public override bool Await(out ulong rax, out Fault fault)
    {
        if (Spinning) return AwaitSpinning(out rax, out fault);
        Exit e = Run();
        if (e.Reason == ExitIoPort)
        {
            rax = e.Rax;
            fault = default;
            return true;
        }
        if (e.Reason != ExitException || e.Exception is not (ExceptionPageFault or ExceptionGeneral))
            throw new HypervisorException($"generated code in the virtual machine: exit {e.Reason:x}, exception {e.Exception} (error {e.ErrorCode:x}, {e.Address:x}) at {e.Rip:x}", e.Rip);
        rax = 0;
        fault = e.Exception == ExceptionGeneral
            ? new Fault { Rip = e.Rip, Rflags = e.Rflags, ErrorCode = e.ErrorCode | ErrorGeneral }
            : new Fault { Address = e.Address, Rip = e.Rip, Rflags = e.Rflags, ErrorCode = e.ErrorCode };
        return false;
    }

    // (with exits the faulting instruction runs again when the processor does, unless it is told to go on elsewhere)
    public override void Resume()
    {
        if (Spinning) ResumeByMailbox();
    }

    public override void Redirect(ulong rip)
    {
        if (Spinning) RedirectByMailbox(rip);
        else Set(0x10, rip);
    }

    /// <summary>Runs the virtual processor until it exits.</summary>
    private Exit Run()
    {
        Commit();
        // WHV_RUN_VP_EXIT_CONTEXT of x64: the reason; WHV_VP_EXIT_CONTEXT at 8 (the instruction's length in the low
        // bits of the byte at 10, RIP at 32, RFLAGS at 40); then, at 48, an I/O port access (its port at 72, RAX at
        // 80) or an exception (its type at 72, error code at 76, parameter at 80)
        byte* exit = _exit = _cpu.Run();
        var e = new Exit { Reason = *(uint*)exit, Rip = *(ulong*)(exit + 32), Rflags = *(ulong*)(exit + 40) };
        if (e.Reason == ExitIoPort)
        {
            IoExits++;
            e.Rax = *(ulong*)(exit + 80);
        }
        else if (e.Reason == ExitException)
        {
            e.Exception = exit[72];
            e.ErrorCode = *(uint*)(exit + 76);
            e.Address = *(ulong*)(exit + 80);
            if (e.Exception == ExceptionPageFault) PageFaults++;
        }
        return e;
    }

    protected override Stop RunProcessor()
    {
        Exit e = Run();
        if (e.Reason == ExitIoPort && *(ushort*)(_exit + 72) == PortPark)
        {
            Set(0x10, _loop);
            return Stop.Park;
        }
        if (e.Reason == ExitIoPort && *(ushort*)(_exit + 72) == PortWake)
        {
            // (the platform leaves RIP at the OUT: the machine goes on behind it)
            Set(0x10, e.Rip + (ulong)(_exit[10] & 0xF));
            return Stop.Wake;
        }
        if (e.Reason == ExitCanceled) return Stop.Interrupted;
        if (e.Reason == ExitHalt) return Stop.Halted;
        _failure = $"exit {e.Reason:x}, exception {e.Exception} (error {e.ErrorCode:x}, {e.Address:x}) at {e.Rip:x}";
        _failureRip = e.Rip;
        return Stop.Failed;
    }

    protected override void CancelRun() => _cpu.Cancel();

    /// <summary>
    /// The first logical processor of each of the host's cores (<see cref="WhpProcessor.FirstOfEachCore"/>); 0: not
    /// known. The machine's threads keep to them: the virtual processor runs on the thread that runs it, and two of
    /// them on the two logical processors of one core computed a third slower each (two guest CPUs, each with a
    /// computation: 390 to 590 ms where one alone took 290; 270 for 260 kept apart). RULIDOT_CPU_WHP_CORES=0: anywhere.
    /// </summary>
    private static readonly nuint s_firstOfEachCore = Setting("_CORES") == "0" ? 0 : WhpProcessor.FirstOfEachCore();

    protected override void KeepToCores()
    {
        if (s_firstOfEachCore != 0) WhpProcessor.KeepThreadTo(s_firstOfEachCore);
    }
}
