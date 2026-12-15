// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Rulidot.GuestCpu;

// The machine without exits (Hypervisor(spin: true)): an exit of the Windows Hypervisor Platform costs microseconds,
// a way out of generated code costs a fraction of one, and the guest's system calls are such ways out. So the
// virtual processor stays in the machine, on a thread of its own, at CPL 0: a loop there waits for a call in a
// mailbox (a page that the host and the machine share), makes it, and writes back what it returned; a page fault
// is taken by a handler in the machine, which writes the fault to the mailbox and waits for the host's word (go on,
// or go on elsewhere). The host waits for the mailbox in turn. Both wait by spinning, which takes a core of the
// host's while the other one works; the loop in the machine leaves (an exit, and the thread sleeps) when it has
// waited long without a call.
internal sealed unsafe partial class Hypervisor
{
    /// <summary>Calls and page faults go by the mailbox, without exits (the constructor's spin).</summary>
    public readonly bool Spinning;

    // The machine's own page (the GDT, the IDT, the loop, the page fault handler) and the mailbox, at their own addresses
    private byte* _system, _box;
    private ulong _loop;
    private Thread? _thread;
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile bool _quit;
    private Exit _failure;
    public long Parks, SpunFaults, Calls;

    // The mailbox: its state word, what a call returned, its arguments, a word that has the machine flush its TLB
    // before the call; a page fault's address, error code, RIP (and the RIP to go on at) and RFLAGS, and a word that
    // has the handler flush the TLB before it goes on; whether the machine's thread sleeps
    private const int BoxState = 0x00, BoxRax = 0x08, BoxArgs = 0x10, BoxFunction = 0x30, BoxRsp = 0x38, BoxFlush = 0x40,
        BoxFaultAddress = 0x48, BoxFaultError = 0x50, BoxFaultRip = 0x58, BoxFaultFlags = 0x60, BoxParked = 0x68, BoxFaultFlush = 0x70,
        BoxHostSleeps = 0x78;
    private const int StateIdle = 0, StateGo = 1, StateRunning = 2, StateDone = 3, StateFault = 4, StateResume = 5, StateRedirect = 6, StateFailed = 8;
    private const int PortPark = 0x11, PortWake = 0x12;
    // How long the loop waits for a call before its thread sleeps: iterations of a PAUSE each, some ten nanoseconds
    private const int Spins = 20_000;
    // Where the loop and the page fault handler wait with PAUSE, and whether they do
    private const int LoopPause = 0x0C, HandlerPause = 0x3D;
    private static readonly bool s_pause = Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_PAUSE") != "0";
    // How long the host waits by spinning for a call to return before it sleeps, and the machine wakes it by an exit
    // when the call returns (RULIDOT_CPU_WHP_SPIN_US; less than 0: it never sleeps). A long slice of the guest's
    // then costs no core of the host's beside the machine's, and an exit and a wakeup, which it is long enough for.
    private static readonly long s_hostSpinTicks = long.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_SPIN_US"), out long us)
        ? (us < 0 ? long.MaxValue : us * System.Diagnostics.Stopwatch.Frequency / 1_000_000) : 50 * System.Diagnostics.Stopwatch.Frequency / 1_000_000;
    private readonly AutoResetEvent _hostWake = new(false);
    public long HostSleeps, Wakes;

    /// <summary>A page fault in the machine, as its handler wrote it to the mailbox.</summary>
    public struct Fault
    {
        public ulong Address, Rip, Rflags;
        public uint ErrorCode;
    }

    private void StartSpinning()
    {
        _system = (byte*)VirtualAlloc(0, 8192, MemReserve | MemCommit, 0x40);
        if (_system == null) throw new OutOfMemoryException("the machine's own page");
        _box = _system + 4096;
        // The GDT: a 64-bit code segment (0x08) and a data segment (0x10), accessed, so that the processor never writes them
        ulong* gdt = (ulong*)_system;
        gdt[1] = 0x00AF_9B00_0000_FFFF;
        gdt[2] = 0x00CF_9300_0000_FFFF;
        // The loop at +0x400, the page fault handler at +0x500, its gate in the IDT at +0x100
        byte* loop = _system + 0x400, handler = _system + 0x500;
        LoopCode.CopyTo(new Span<byte>(loop, LoopCode.Length));
        *(int*)(loop + 1) = Spins;
        HandlerCode.CopyTo(new Span<byte>(handler, HandlerCode.Length));
        *(ulong*)(handler + 4) = (ulong)_box;
        if (!s_pause)
        {
            // (RULIDOT_CPU_WHP_PAUSE=0: the waits without PAUSE, a NOP of its length in its place)
            loop[LoopPause] = 0x66;
            handler[HandlerPause] = 0x66;
        }
        ulong* gate = (ulong*)(_system + 0x100 + ExceptionPageFault * 16);
        ulong h = (ulong)handler;
        gate[0] = (h & 0xFFFF) | 0x08UL << 16 | 0x8EUL << 40 | ((h >> 16) & 0xFFFF) << 48; // present, DPL 0, an interrupt gate
        gate[1] = h >> 32;
        MapOwn(_system, 4096, write: true, execute: true);
        MapOwn(_box, 4096, write: true, execute: false);
        Private(_system);
        _loop = (ulong)loop;

        Segment(0x13, 0x08, 0xA09B);                                    // CS: 64-bit code, DPL 0
        foreach (uint s in (ReadOnlySpan<uint>)[0x14, 0x15, 0x12, 0x16, 0x17]) Segment(s, 0x10, 0xC093); // SS, DS, ES, FS, GS
        Set(0x1B, (ulong)23 << 48, (ulong)_system);                     // GDTR
        Set(0x1A, (ulong)(32 * 16 - 1) << 48, (ulong)_system + 0x100);  // IDTR
        Set(0x11, 0x2);                                                 // RFLAGS: no interrupts
        Set(0x03, (ulong)_box);                                         // RBX: the mailbox, for the loop
        Set(0x10, _loop);
        Commit();
        _thread = new Thread(Machine) { IsBackground = true, Name = "Rulidot guest CPU (virtual machine)" };
        _thread.Start();
    }

    /// <summary>
    /// The first logical processor of each of the host's cores (of the first processor group), as an affinity mask;
    /// 0: not known. The machine's threads keep to them: the virtual processor runs on the thread that runs it, and
    /// two of them on the two logical processors of one core computed a third slower each (two guest CPUs, each
    /// with a computation: 390 to 590 ms where one alone took 290; 270 for 260 kept apart). RULIDOT_CPU_WHP_CORES=0:
    /// anywhere.
    /// </summary>
    private static readonly nuint s_firstOfEachCore = Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_CORES") == "0" ? 0 : FirstOfEachCore();

    private static nuint FirstOfEachCore()
    {
        uint length = 0;
        GetLogicalProcessorInformationEx(0, null, &length); // RelationProcessorCore
        if (length == 0) return 0;
        byte* buffer = (byte*)NativeMemory.Alloc(length);
        try
        {
            if (GetLogicalProcessorInformationEx(0, buffer, &length) == 0) return 0;
            nuint mask = 0;
            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: Relationship, Size; PROCESSOR_RELATIONSHIP: Flags,
            // EfficiencyClass, Reserved[20], GroupCount, then GROUP_AFFINITY (Mask, Group) at 32 from it
            for (uint at = 0; at < length;)
            {
                byte* entry = buffer + at;
                uint size = *(uint*)(entry + 4);
                nuint cores = *(nuint*)(entry + 8 + 24);
                ushort group = *(ushort*)(entry + 8 + 24 + 8);
                if (group == 0 && cores != 0) mask |= cores & (nuint)(-(nint)cores); // (the lowest of the core's)
                at += size;
            }
            return BitOperations.PopCount(mask) >= 2 ? mask : 0;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    /// <summary>The machine's thread: runs the virtual processor, and sleeps when the loop in the machine has waited too long.</summary>
    private void Machine()
    {
        if (s_firstOfEachCore != 0) SetThreadAffinityMask(GetCurrentThread(), s_firstOfEachCore);
        int* parked = (int*)(_box + BoxParked), state = (int*)(_box + BoxState);
        while (!_quit)
        {
            Exit e = Run();
            if (e.Reason == ExitIoPort && *(ushort*)(_exit + 72) == PortPark)
            {
                Parks++;
                Volatile.Write(ref *parked, 1);
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref *state) != StateGo && !_quit) _wake.Wait();
                _wake.Reset();
                Volatile.Write(ref *parked, 0);
                Jump(_loop);
                continue;
            }
            if (e.Reason == ExitIoPort && *(ushort*)(_exit + 72) == PortWake)
            {
                // The host sleeps, and what it waits for is in the mailbox: it is woken, and the machine goes on behind the OUT
                Wakes++;
                _hostWake.Set();
                Jump(e.Rip + (ulong)(_exit[10] & 0xF));
                continue;
            }
            if (e.Reason == ExitCanceled && _quit) return;
            _failure = e;
            Volatile.Write(ref *state, StateFailed);
            _hostWake.Set();
            return;
        }
    }

    /// <summary>A call of generated code (Windows' convention: four arguments), on the stack at rsp, which the loop in the machine makes.</summary>
    public void Post(ulong function, ulong rsp, ulong a0, ulong a1, ulong a2, ulong a3)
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

    /// <summary>Waits for the call to return (true, with what it returned) or for a page fault in it (false), which the host answers by <see cref="Resume"/> or <see cref="Redirect"/>.</summary>
    public bool Await(out ulong rax, out Fault fault)
    {
        int* state = (int*)(_box + BoxState), sleeps = (int*)(_box + BoxHostSleeps);
        long until = System.Diagnostics.Stopwatch.GetTimestamp() + s_hostSpinTicks;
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
                until = System.Diagnostics.Stopwatch.GetTimestamp() + s_hostSpinTicks;
                continue;
            }
            if (s == StateDone)
            {
                rax = *(ulong*)(_box + BoxRax);
                Volatile.Write(ref *state, StateIdle);
                fault = default;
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
                rax = 0;
                return false;
            }
            if (s == StateFailed)
                throw new InvalidOperationException($"generated code in the virtual machine: exit {_failure.Reason:x}, exception {_failure.Exception} (error {_failure.ErrorCode:x}, {_failure.Address:x}) at {_failure.Rip:x}");
            if (X86Base.IsSupported) X86Base.Pause();
        }
    }

    /// <summary>The faulting instruction runs again (its page is mapped now).</summary>
    public void Resume() => Answer(StateResume);

    /// <summary>The machine goes on at rip, not at the faulting instruction.</summary>
    public void Redirect(ulong rip)
    {
        *(ulong*)(_box + BoxFaultRip) = rip;
        Answer(StateRedirect);
    }

    private void Answer(int state)
    {
        if (_flushPending) { *(int*)(_box + BoxFaultFlush) = 1; _flushPending = false; Flushes++; }
        Volatile.Write(ref *(int*)(_box + BoxState), state);
    }

    private void StopSpinning()
    {
        if (_thread is null) return;
        _quit = true;
        _wake.Set();
        WHvCancelRunVirtualProcessor(_partition, _vp, 0);
        _thread.Join();
        _thread = null;
    }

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
    //             call [rbx+0x30]               (generated code keeps RBX, as Windows' convention has it)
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

    // The page fault handler (an interrupt gate at CPL 0, on the stack of the code it interrupts):
    //   push rax; push rbx; mov rbx, <mailbox>
    //   mov rax, cr2; mov [rbx+0x48], rax; mov rax, [rsp+0x10]; mov [rbx+0x50], rax     (the address, the error code)
    //   mov rax, [rsp+0x18]; mov [rbx+0x58], rax; mov rax, [rsp+0x28]; mov [rbx+0x60], rax (RIP, RFLAGS)
    //   mov eax, FAULT; xchg [rbx], eax; cmp dword [rbx+0x78], 0; je spin; out 0x12, al   (as the loop's DONE)
    //   spin:     pause; mov eax, [rbx]; cmp eax, FAULT; je spin
    //             cmp eax, REDIRECT; jne on; mov rax, [rbx+0x58]; mov [rsp+0x18], rax
    //   on:       cmp dword [rbx+0x70], 0; je back; mov dword [rbx+0x70], 0; mov rax, cr3; mov cr3, rax
    //   back:     mov dword [rbx], RUNNING; pop rbx; pop rax; add rsp, 8; iretq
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

    [LibraryImport("kernel32", SetLastError = true)] private static partial int GetLogicalProcessorInformationEx(int relationship, void* buffer, uint* length);
    [LibraryImport("kernel32")] private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
}
