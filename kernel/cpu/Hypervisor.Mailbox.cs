// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.Intrinsics.X86;

namespace Rulidot.GuestCpu;

// The mailbox: an exit costs microseconds, a way out of generated code costs a fraction of one, and the guest's
// system calls are such ways out. So the virtual processor can stay in the machine (Spinning), on a thread of its
// own, at CPL 0: a loop there waits for a call in a mailbox (a page that the host and the machine share), makes it,
// and writes back what it returned; a page fault is taken by a handler in the machine, which writes the fault to
// the mailbox and waits for the host's word (go on, or go on elsewhere). The host waits for the mailbox in turn.
// Both wait by spinning, which takes a core of the host's while the other one works; the loop in the machine leaves
// (an exit, and the thread sleeps) when it has waited long without a call.
//
// The same loop and handler serve KVM with exits (KvmHypervisor, not Spinning): KVM gives the exceptions of a
// machine to the machine's own IDT and none to the host, so a page fault is the handler's there too. The machine
// then runs on the host's thread, which tells it to wake the host after every call and fault (BoxHostSleeps stays
// set): an exit each, which the host takes as the machine's word.
internal abstract unsafe partial class Hypervisor
{
    /// <summary>The virtual processor stays in the machine, on a thread of its own: calls and page faults go by the mailbox, without exits.</summary>
    public readonly bool Spinning;

    /// <summary>Calls and page faults go by the mailbox (<see cref="Spinning"/>, or the platform's way with exits too).</summary>
    public virtual bool Mailbox => Spinning;

    // The machine's own page (the GDT, the IDT, the loop, the handlers) and the mailbox, at their own addresses
    protected byte* _system, _box;
    protected ulong _loop;
    private const nuint SystemBytes = 8192;
    private Thread? _thread;
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile bool _quit;
    /// <summary>How the machine stopped, where it did otherwise than by the mailbox (the machine's thread, or the platform's Await).</summary>
    protected string? _failure;
    protected ulong _failureRip;
    public long Parks, SpunFaults, Calls;

    // The mailbox: its state word, what a call returned, its arguments, a word that has the machine flush its TLB
    // before the call; a page fault's address, error code, RIP (and the RIP to go on at) and RFLAGS, and a word that
    // has the handler flush the TLB before it goes on; whether the machine's thread sleeps; whether the host does;
    // an exception that the machine could not take: which, its error code, RIP and CR2
    protected const int BoxState = 0x00, BoxRax = 0x08, BoxArgs = 0x10, BoxFunction = 0x30, BoxRsp = 0x38, BoxFlush = 0x40,
        BoxFaultAddress = 0x48, BoxFaultError = 0x50, BoxFaultRip = 0x58, BoxFaultFlags = 0x60, BoxParked = 0x68, BoxFaultFlush = 0x70,
        BoxHostSleeps = 0x78, BoxFailVector = 0x80, BoxFailError = 0x88, BoxFailRip = 0x90, BoxFailCr2 = 0x98;
    protected const int StateIdle = 0, StateGo = 1, StateRunning = 2, StateDone = 3, StateFault = 4, StateResume = 5, StateRedirect = 6, StateFailed = 8;
    protected const int PortExit = 0x10, PortPark = 0x11, PortWake = 0x12;
    // How long the loop waits for a call before its thread sleeps: iterations of a PAUSE each, some ten nanoseconds
    private const int Spins = 20_000;
    // Where the loop and the page fault handler wait with PAUSE, and whether they do
    private const int LoopPause = 0x0C, HandlerPause = 0x3D;
    private static readonly bool s_pause = Setting("_PAUSE") != "0";
    // How long the host waits by spinning for a call to return before it sleeps, and the machine wakes it by an exit
    // when the call returns (RULIDOT_CPU_WHP_SPIN_US, RULIDOT_CPU_KVM_SPIN_US; less than 0: it never sleeps). A long
    // slice of the guest's then costs no core of the host's beside the machine's, and an exit and a wakeup, which it
    // is long enough for.
    private static readonly long s_hostSpinTicks = long.TryParse(Setting("_SPIN_US"), out long us)
        ? (us < 0 ? long.MaxValue : us * System.Diagnostics.Stopwatch.Frequency / 1_000_000) : 50 * System.Diagnostics.Stopwatch.Frequency / 1_000_000;
    private readonly AutoResetEvent _hostWake = new(false);
    public long HostSleeps, Wakes;

    // The machine's own page: the GDT at 0, the IDT at 0x100 (a gate for each of the 32 exceptions), the trampoline
    // of calls with exits at 0x300 (WhpHypervisor), a HLT at 0x310, the loop at 0x400, the page fault handler at
    // 0x500, the other exceptions' at 0x600 (16 bytes each) and what they go on to at 0x800
    protected const int SystemGdt = 0, SystemIdt = 0x100, SystemTrampoline = 0x300, SystemHalt = 0x310, SystemLoop = 0x400, SystemHandler = 0x500,
        SystemStubs = 0x600, SystemFailed = 0x800;
    /// <summary>The selectors of the GDT's code and data segments (64-bit, DPL 0).</summary>
    protected const ushort SelectorCode = 0x08, SelectorData = 0x10;

    /// <summary>The machine's own page and the mailbox, mapped at their own addresses: what the processor's registers point at (<see cref="StartProcessor"/>).</summary>
    private void MakeSystem()
    {
        _system = AllocateOwn(SystemBytes, exec: true);
        if (_system == null) _system = AllocateHost(SystemBytes, commit: true, exec: true);
        if (_system == null) throw new OutOfMemoryException("the machine's own page");
        _box = _system + 4096;
        // The GDT: a 64-bit code segment (0x08) and a data segment (0x10), accessed, so that the processor never writes them
        ulong* gdt = (ulong*)(_system + SystemGdt);
        gdt[1] = 0x00AF_9B00_0000_FFFF;
        gdt[2] = 0x00CF_9300_0000_FFFF;
        // The trampoline of a call with exits: call r11; out 0x10, al; int3. A HLT for a machine that is done: hlt; jmp $-1
        Trampoline.CopyTo(new Span<byte>(_system + SystemTrampoline, Trampoline.Length));
        _system[SystemHalt] = 0xF4; _system[SystemHalt + 1] = 0xEB; _system[SystemHalt + 2] = 0xFD;
        byte* loop = _system + SystemLoop, handler = _system + SystemHandler;
        LoopCode.CopyTo(new Span<byte>(loop, LoopCode.Length));
        *(int*)(loop + 1) = Spins;
        if (!OperatingSystem.IsWindows())
        {
            // (the System V convention: the arguments in RDI, RSI, RDX and RCX, where Windows' has RCX, RDX, R8 and R9)
            SysVArguments.CopyTo(new Span<byte>(loop + LoopArguments, SysVArguments.Length));
        }
        HandlerCode.CopyTo(new Span<byte>(handler, HandlerCode.Length));
        *(ulong*)(handler + 4) = (ulong)_box;
        if (!s_pause)
        {
            // (RULIDOT_CPU_WHP_PAUSE=0: the waits without PAUSE, a NOP of its length in its place)
            loop[LoopPause] = 0x66;
            handler[HandlerPause] = 0x66;
        }
        // The other exceptions: each pushes its number (and an error code of 0 where the processor pushes none) and
        // goes on to write the exception to the mailbox, say so, and halt. Exceptions that a platform takes as exits
        // (WHP's) never come here. But a general protection fault is generated code's access at a guest address of
        // more than 48 bits (not canonical in the machine), which is the guest's fault as a page fault is: to the
        // page fault's handler, its error code marked (or dword [rsp], ErrorGeneral; jmp handler)
        byte* failed = _system + SystemFailed;
        FailedCode.CopyTo(new Span<byte>(failed, FailedCode.Length));
        *(ulong*)(failed + 2) = (ulong)_box;
        for (int vector = 0; vector < 32; vector++)
        {
            byte* at = vector == ExceptionPageFault ? handler : _system + SystemStubs + vector * 16;
            if (vector == ExceptionGeneral)
            {
                byte* p = at;
                *p++ = 0x81; *p++ = 0x0C; *p++ = 0x24; *(uint*)p = ErrorGeneral; p += 4;
                *p++ = 0xE9; *(int*)p = (int)(handler - (p + 4));
            }
            else if (vector != ExceptionPageFault)
            {
                byte* p = at;
                if (!HasErrorCode(vector)) { *p++ = 0x6A; *p++ = 0; } // push 0
                *p++ = 0x6A; *p++ = (byte)vector;                     // push vector
                *p++ = 0xE9; *(int*)p = (int)(failed - (p + 4));       // jmp failed
            }
            ulong h = (ulong)at;
            ulong* gate = (ulong*)(_system + SystemIdt + vector * 16);
            gate[0] = (h & 0xFFFF) | (ulong)SelectorCode << 16 | 0x8EUL << 40 | ((h >> 16) & 0xFFFF) << 48; // present, DPL 0, an interrupt gate
            gate[1] = h >> 32;
        }
        _loop = (ulong)loop;
        Private(_system, SystemBytes);
        MapOwn(_system, 4096, write: true, execute: true);
        MapOwn(_box, 4096, write: true, execute: false);
    }

    private static bool HasErrorCode(int vector) => vector is 8 or 10 or 11 or 12 or 13 or 14 or 17 or 21 or 29 or 30;

    /// <summary>The GDT's limit and the IDT's, for the registers that say where they are.</summary>
    protected const ushort GdtLimit = 23, IdtLimit = 32 * 16 - 1;

    // ---- the host's side ----

    /// <summary>Posts a call of generated code (the host's convention: four arguments), on the stack at rsp, which the loop in the machine makes.</summary>
    protected void Post(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3)
    {
        ulong* args = (ulong*)(_box + BoxArgs);
        args[0] = a0; args[1] = a1; args[2] = a2; args[3] = a3;
        *(ulong*)(_box + BoxFunction) = function;
        *(ulong*)(_box + BoxRsp) = rsp;
        if (_flushPending) { *(int*)(_box + BoxFlush) = 1; _flushPending = false; Flushes++; }
        Calls++;
        Volatile.Write(ref *(int*)(_box + BoxState), StateGo);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref *(int*)(_box + BoxParked)) != 0) _wake.Set();
    }

    /// <summary>
    /// What the mailbox says, if the machine is done with what it was given: the call returned (true, with what it
    /// returned), or faulted (false); null: it is not done yet.
    /// </summary>
    protected bool? Take(out ulong rax, out Fault fault)
    {
        int s = Volatile.Read(ref *(int*)(_box + BoxState));
        rax = 0;
        fault = default;
        if (s == StateDone)
        {
            rax = *(ulong*)(_box + BoxRax);
            Volatile.Write(ref *(int*)(_box + BoxState), StateIdle);
            return true;
        }
        if (s == StateFault)
        {
            SpunFaults++;
            fault = new Fault
            {
                Address = *(ulong*)(_box + BoxFaultAddress), ErrorCode = (uint)*(ulong*)(_box + BoxFaultError),
                Rip = *(ulong*)(_box + BoxFaultRip), Rflags = *(ulong*)(_box + BoxFaultFlags),
            };
            return false;
        }
        if (s == StateFailed) throw Failure();
        return null;
    }

    /// <summary>Waits for the machine's thread to be done with the call (<see cref="Await"/>, <see cref="Spinning"/>).</summary>
    protected bool AwaitSpinning(out ulong rax, out Fault fault)
    {
        int* state = (int*)(_box + BoxState), sleeps = (int*)(_box + BoxHostSleeps);
        long until = SpinUntil();
        int spun = 0;
        while (true)
        {
            int s = Volatile.Read(ref *state);
            if ((s is StateGo or StateRunning or StateResume or StateRedirect) && ++spun % 64 == 0 && System.Diagnostics.Stopwatch.GetTimestamp() > until)
            {
                // Long enough: sleep until the machine says, unless it has said so meanwhile (the two sides each
                // write their word and then read the other's, with a barrier between, so one of them sees the other)
                Volatile.Write(ref *sleeps, 1);
                Interlocked.MemoryBarrier();
                s = Volatile.Read(ref *state);
                if (s is StateGo or StateRunning or StateResume or StateRedirect)
                {
                    HostSleeps++;
                    _hostWake.WaitOne();
                }
                Volatile.Write(ref *sleeps, 0);
                until = SpinUntil();
                continue;
            }
            if (Take(out rax, out fault) is { } done) return done;
            if (X86Base.IsSupported) X86Base.Pause();
        }
    }

    // (when the host stops spinning for a call: never, where it is not to sleep, and not a time past the end of time)
    private static long SpinUntil()
        => s_hostSpinTicks == long.MaxValue ? long.MaxValue : System.Diagnostics.Stopwatch.GetTimestamp() + s_hostSpinTicks;

    /// <summary>The faulting instruction runs again (its page is mapped now), by the mailbox.</summary>
    protected void ResumeByMailbox() => Answer(StateResume);

    /// <summary>The machine goes on at rip, not at the faulting instruction, by the mailbox.</summary>
    protected void RedirectByMailbox(ulong rip)
    {
        *(ulong*)(_box + BoxFaultRip) = rip;
        Answer(StateRedirect);
    }

    private void Answer(int state)
    {
        if (_flushPending) { *(int*)(_box + BoxFaultFlush) = 1; _flushPending = false; Flushes++; }
        Volatile.Write(ref *(int*)(_box + BoxState), state);
    }

    /// <summary>How the machine stopped, as an exception: an exit it should not have made, or an exception that its handlers wrote to the mailbox.</summary>
    protected HypervisorException Failure()
    {
        if (_failure is not null) return new HypervisorException($"generated code in the virtual machine: {_failure}", _failureRip);
        ulong vector = *(ulong*)(_box + BoxFailVector), rip = *(ulong*)(_box + BoxFailRip);
        return new HypervisorException($"generated code in the virtual machine: exception {vector} (error {*(ulong*)(_box + BoxFailError):x}, CR2 {*(ulong*)(_box + BoxFailCr2):x}) at {rip:x}", rip);
    }

    // ---- the machine's thread ----

    /// <summary>Why a run of the virtual processor stopped (<see cref="RunProcessor"/>).</summary>
    protected enum Stop
    {
        /// <summary>The loop waited too long for a call: the thread sleeps. The machine goes on at the loop when it runs next.</summary>
        Park,
        /// <summary>The machine has something for the host, which sleeps. It goes on behind the OUT when it runs next.</summary>
        Wake,
        /// <summary>The run was cut short (a signal, a cancel): it is to be run again.</summary>
        Interrupted,
        /// <summary>The machine halted: it wrote why to the mailbox (an exception its handlers took), or it is done.</summary>
        Halted,
        /// <summary>Anything else (<see cref="_failure"/> says what).</summary>
        Failed,
    }

    /// <summary>Runs the virtual processor until it stops, and says why; where it goes on when run again, the platform has seen to.</summary>
    protected abstract Stop RunProcessor();

    /// <summary>The machine's thread keeps to some of the host's processors (affinity), where the platform knows which.</summary>
    protected virtual void KeepToCores() { }

    /// <summary>A run of the virtual processor on the machine's thread is cut short, to stop the thread (<see cref="StopSpinning"/>).</summary>
    protected virtual void CancelRun() { }

    private void StartThread()
    {
        _thread = new Thread(Machine) { IsBackground = true, Name = "Rulidot guest CPU (virtual machine)" };
        _thread.Start();
    }

    /// <summary>The machine's thread: runs the virtual processor, and sleeps when the loop in the machine has waited too long.</summary>
    private void Machine()
    {
        KeepToCores();
        int* parked = (int*)(_box + BoxParked), state = (int*)(_box + BoxState);
        while (!_quit)
        {
            switch (RunProcessor())
            {
                case Stop.Park:
                    Parks++;
                    Volatile.Write(ref *parked, 1);
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref *state) != StateGo && !_quit) _wake.Wait();
                    _wake.Reset();
                    Volatile.Write(ref *parked, 0);
                    continue;
                case Stop.Wake:
                    // The host sleeps, and what it waits for is in the mailbox: it is woken, and the machine goes on behind the OUT
                    Wakes++;
                    _hostWake.Set();
                    continue;
                case Stop.Interrupted:
                    continue;
                case Stop.Halted when _quit:
                    return;
                case Stop.Halted when Volatile.Read(ref *state) == StateFailed:
                    // (an exception that the machine's handlers wrote to the mailbox: the host reads it there)
                    _hostWake.Set();
                    return;
                default:
                    _failure ??= "it halted";
                    Volatile.Write(ref *state, StateFailed);
                    _hostWake.Set();
                    return;
            }
        }
    }

    /// <summary>The machine's thread stops; false: it would not (and what it may use stays).</summary>
    private bool StopSpinning()
    {
        if (_thread is null) return true;
        _quit = true;
        _wake.Set();
        // (a page fault that waits for the host's word goes on at the HLT, which ends the run)
        if (_box != null && Volatile.Read(ref *(int*)(_box + BoxState)) == StateFault) RedirectByMailbox((ulong)(_system + SystemHalt));
        CancelRun();
        if (!_thread.Join(TimeSpan.FromSeconds(10))) return false;
        _thread = null;
        return true;
    }

    // ---- the machine's code ----

    /// <summary>The trampoline's bytes (calls with exits, WhpHypervisor): call r11; out 0x10, al; int3.</summary>
    public static ReadOnlySpan<byte> Trampoline => [0x41, 0xFF, 0xD3, 0xE6, PortExit, 0xCC];

    // The loop, with RBX at the mailbox:
    //   loop:     mov ecx, Spins
    //   wait:     mov eax, [rbx]; cmp eax, GO; je go; pause; dec ecx; jnz wait
    //             out 0x11, al                  (waited too long: the thread sleeps, and the machine goes on at loop)
    //             jmp loop
    // (PAUSE gives the core to its other logical processor while the loop waits: with several CPUs the threads
    // that wait share cores with those that compute, and without it the computing ones lost a third)
    //   go:       mov dword [rbx], RUNNING
    //             cmp dword [rbx+0x40], 0; je call; mov dword [rbx+0x40], 0; mov rax, cr3; mov cr3, rax
    //   call:     mov rsp, [rbx+0x38]; mov rcx, [rbx+0x10]; mov rdx, [rbx+0x18]; mov r8, [rbx+0x20]; mov r9, [rbx+0x28]
    //             (System V: mov rdi, [rbx+0x10]; mov rsi, [rbx+0x18]; mov rdx, [rbx+0x20]; mov rcx, [rbx+0x28])
    //             call [rbx+0x30]               (generated code keeps RBX, as both conventions have it)
    //             mov [rbx+8], rax; mov eax, DONE; xchg [rbx], eax   (a barrier: the host's word is read after)
    //             cmp dword [rbx+0x78], 0; je loop; out 0x12, al      (the host sleeps: its thread is woken)
    //             jmp loop
    private static ReadOnlySpan<byte> LoopCode =>
    [
        0xB9, 0, 0, 0, 0,
        0x8B, 0x03, 0x83, 0xF8, StateGo, 0x74, 0x0A, 0xF3, 0x90, 0xFF, 0xC9, 0x75, 0xF3,
        0xE6, PortPark,
        0xEB, 0xEA,
        0xC7, 0x03, StateRunning, 0, 0, 0,
        0x83, 0x7B, BoxFlush, 0x00, 0x74, 0x0D, 0xC7, 0x43, BoxFlush, 0, 0, 0, 0, 0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8,
        0x48, 0x8B, 0x63, BoxRsp, 0x48, 0x8B, 0x4B, BoxArgs, 0x48, 0x8B, 0x53, BoxArgs + 8, 0x4C, 0x8B, 0x43, BoxArgs + 16, 0x4C, 0x8B, 0x4B, BoxArgs + 24,
        0xFF, 0x53, BoxFunction,
        0x48, 0x89, 0x43, BoxRax, 0xB8, StateDone, 0, 0, 0, 0x87, 0x03,
        0x83, 0x7B, BoxHostSleeps, 0x00, 0x74, 0x02, 0xE6, PortWake,
        0xEB, 0xA5,
    ];

    // Where the loop loads the four arguments (after mov rsp), and the same loads in the System V convention, of the same length
    private const int LoopArguments = 51;
    private static ReadOnlySpan<byte> SysVArguments =>
        [0x48, 0x8B, 0x7B, BoxArgs, 0x48, 0x8B, 0x73, BoxArgs + 8, 0x48, 0x8B, 0x53, BoxArgs + 16, 0x48, 0x8B, 0x4B, BoxArgs + 24];

    // The page fault handler (an interrupt gate at CPL 0, on the stack of the code it interrupts):
    //   push rax; push rbx; mov rbx, <mailbox>
    //   mov rax, cr2; mov [rbx+0x48], rax; mov rax, [rsp+0x10]; mov [rbx+0x50], rax     (the address, the error code)
    //   mov rax, [rsp+0x18]; mov [rbx+0x58], rax; mov rax, [rsp+0x28]; mov [rbx+0x60], rax (RIP, RFLAGS)
    //   mov eax, FAULT; xchg [rbx], eax; cmp dword [rbx+0x78], 0; je spin; out 0x12, al   (as the loop's DONE)
    //   spin:     pause; mov eax, [rbx]; cmp eax, FAULT; je spin
    //             cmp eax, REDIRECT; jne on; mov rax, [rbx+0x58]; mov [rsp+0x18], rax
    //   on:       cmp dword [rbx+0x70], 0; je back; mov dword [rbx+0x70], 0; mov rax, cr3; mov cr3, rax
    //   back:     mov dword [rbx], RUNNING; pop rbx; pop rax; add rsp, 8; iretq
    // (generated code uses no memory below RSP, in either convention: what the processor and the handler push there
    // takes nothing of it)
    private static ReadOnlySpan<byte> HandlerCode =>
    [
        0x50, 0x53, 0x48, 0xBB, 0, 0, 0, 0, 0, 0, 0, 0,
        0x0F, 0x20, 0xD0, 0x48, 0x89, 0x43, BoxFaultAddress, 0x48, 0x8B, 0x44, 0x24, 0x10, 0x48, 0x89, 0x43, BoxFaultError,
        0x48, 0x8B, 0x44, 0x24, 0x18, 0x48, 0x89, 0x43, BoxFaultRip, 0x48, 0x8B, 0x44, 0x24, 0x28, 0x48, 0x89, 0x43, BoxFaultFlags,
        0xB8, StateFault, 0, 0, 0, 0x87, 0x03, 0x83, 0x7B, BoxHostSleeps, 0x00, 0x74, 0x02, 0xE6, PortWake,
        0xF3, 0x90, 0x8B, 0x03, 0x83, 0xF8, StateFault, 0x74, 0xF7,
        0x83, 0xF8, StateRedirect, 0x75, 0x09, 0x48, 0x8B, 0x43, BoxFaultRip, 0x48, 0x89, 0x44, 0x24, 0x18,
        0x83, 0x7B, BoxFaultFlush, 0x00, 0x74, 0x0D, 0xC7, 0x43, BoxFaultFlush, 0, 0, 0, 0, 0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8,
        0xC7, 0x03, StateRunning, 0, 0, 0, 0x5B, 0x58, 0x48, 0x83, 0xC4, 0x08, 0x48, 0xCF,
    ];

    // What an exception other than a page fault goes on to, its number and error code pushed:
    //   mov rbx, <mailbox>
    //   pop rax; mov [rbx+0x80], rax; pop rax; mov [rbx+0x88], rax; pop rax; mov [rbx+0x90], rax   (which, its error code, RIP)
    //   mov rax, cr2; mov [rbx+0x98], rax
    //   mov eax, FAILED; xchg [rbx], eax; out 0x12, al    (the host is told, asleep or not)
    //   hlt; jmp $-1
    private static ReadOnlySpan<byte> FailedCode =>
    [
        0x48, 0xBB, 0, 0, 0, 0, 0, 0, 0, 0,
        0x58, 0x48, 0x89, 0x83, BoxFailVector, 0, 0, 0,
        0x58, 0x48, 0x89, 0x83, BoxFailError, 0, 0, 0,
        0x58, 0x48, 0x89, 0x83, BoxFailRip, 0, 0, 0,
        0x0F, 0x20, 0xD0, 0x48, 0x89, 0x83, BoxFailCr2, 0, 0, 0,
        0xB8, StateFailed, 0, 0, 0, 0x87, 0x03, 0xE6, PortWake,
        0xF4, 0xEB, 0xFD,
    ];
}
