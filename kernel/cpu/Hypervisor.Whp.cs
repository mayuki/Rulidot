// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// The machine of the Windows Hypervisor Platform (<see cref="Hypervisor"/>): a partition, with a virtual processor
/// for each of the machine's CPUs. Without the mailbox (not <see cref="Hypervisor.Spinning"/>), generated code runs at
/// CPL 3: a way out of it returns to a trampoline whose OUT is an exit, and a page fault is an exception exit,
/// which the platform gives the host with what it was (the partition's exception exits).
/// </summary>
/// <remarks>
/// The platform gives the memory of a process to one partition at a time: a machine made while another machine of
/// the same process has the partition gets none (the first range mapped fails), and its engine runs its code as
/// ever.
/// </remarks>
internal sealed unsafe partial class WhpHypervisor : Hypervisor
{
    private const uint MapRead = 1, MapWrite = 2, MapExecute = 4;

    // Exit reasons (WHV_RUN_VP_EXIT_REASON)
    private const uint ExitIoPort = 2, ExitHalt = 8, ExitException = 0x1002, ExitCanceled = 0x2001;

    private readonly byte* _exit;
    private readonly uint* _names;
    private readonly ulong* _values; // 16 bytes a register
    private int _count;

    /// <summary>
    /// Whether this process can have such a machine: Windows on x64 with the platform's feature on and the hypervisor
    /// running (WHvCapabilityCodeHypervisorPresent). Null if so, else why not, for a host's log.
    /// </summary>
    internal static string? Probe()
    {
        try
        {
            // (the buffer as large as a 64-bit value, as the capabilities ask; this one is a BOOL)
            ulong present = 0;
            uint written;
            int result = WHvGetCapability(0, &present, sizeof(ulong), &written);
            return result < 0 ? $"WHvGetCapability(WHvCapabilityCodeHypervisorPresent) failed: {Marshal.GetExceptionForHR(result, -1)?.Message} (0x{result:X8})"
                : (uint)present == 0 ? "the Windows hypervisor is not running (the Windows Hypervisor Platform is on, but Windows has not been restarted since,"
                    + " virtualization is off in the firmware, or bcdedit's hypervisorlaunchtype is off)"
                : null;
        }
        catch (DllNotFoundException)
        {
            return "WinHvPlatform.dll is not there: turn on the Windows Hypervisor Platform in Windows features (optionalfeatures.exe) and restart Windows";
        }
        catch (EntryPointNotFoundException)
        {
            return "WinHvPlatform.dll has no WHvGetCapability (it is from Windows 10, version 1803)";
        }
    }

    /// <inheritdoc cref="Hypervisor(bool, object[])"/>
    /// <param name="processors">The partition's virtual processors, where this engine makes it: one for each CPU the machine may have.</param>
    public WhpHypervisor(bool spin, object[]? share, int processors) : base(spin, share)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"the Windows Hypervisor Platform is not available: {why}");
        _exit = (byte*)NativeMemory.AlignedAlloc(256, 64);
        _names = (uint*)NativeMemory.Alloc(64 * sizeof(uint));
        _values = (ulong*)NativeMemory.AlignedAlloc(64 * 16, 16);
        Open(processors);
    }

    protected override nint CreateMachine(int processors)
    {
        nint partition;
        Check(WHvCreatePartition(&partition), "WHvCreatePartition");
        try
        {
            uint count = (uint)processors;
            Check(WHvSetPartitionProperty(partition, 0x1fff, &count, 4), "the processor count");
            ulong exits = 1UL << 2; // exceptions come back as exits
            Check(WHvSetPartitionProperty(partition, 0x1, &exits, 8), "the extended exits");
            // #DE, #BP, #UD, #DF, #GP, #PF, #AC, #XM: none of them is the machine's to handle, and only #PF and #GP
            // (an access at a guest address of more than 48 bits) are expected (spinning: those are the machine's
            // own, its handler asks the host by the mailbox)
            ulong exceptions = 1UL << 0 | 1UL << 3 | 1UL << 6 | 1UL << 8 | (Spinning ? 0 : 1UL << 13 | 1UL << 14) | 1UL << 17 | 1UL << 19;
            Check(WHvSetPartitionProperty(partition, 0x2, &exceptions, 8), "the exception exits");
            Check(WHvSetupPartition(partition), "WHvSetupPartition");
        }
        catch
        {
            WHvDeletePartition(partition);
            throw;
        }
        return partition;
    }

    protected override void CreateProcessor(uint index) => Check(WHvCreateVirtualProcessor(_partition, index, 0), "WHvCreateVirtualProcessor");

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

    // ---- guest-physical memory ----

    protected override (nint Start, nint End) Reservation(nint address, nuint bytes)
    {
        // (VirtualAlloc's reservation, whole: a size the caller knows is that reservation's anyway)
        MemoryInformation info;
        if (VirtualQuery(address, &info, (nuint)sizeof(MemoryInformation)) == 0 || info.State == MemFree)
            throw new InvalidOperationException($"no reservation of the host's at {address:x} for the machine's memory");
        nint at = info.AllocationBase, reservation = info.AllocationBase;
        while (VirtualQuery(at, &info, (nuint)sizeof(MemoryInformation)) != 0 && info.AllocationBase == reservation && info.State != MemFree)
            at += (nint)info.RegionSize;
        return (reservation, at);
    }

    protected override int MapRange(nint start, ulong gpa, ulong size)
    {
        Check(WHvMapGpaRange(_partition, start, gpa, size, MapRead | MapWrite | MapExecute), $"WHvMapGpaRange of {size:N0} bytes at {start:x}");
        return 0;
    }

    protected override void UnmapRange((nint Start, nint End, ulong Gpa, int Slot) range) => WHvUnmapGpaRange(_partition, range.Gpa, (ulong)(range.End - range.Start));

    protected override void LeaveProcessor() => WHvDeleteVirtualProcessor(_partition, _vp);

    protected override void DeleteMachine() => WHvDeletePartition(_partition);

    protected override void DisposePlatform()
    {
        NativeMemory.AlignedFree(_exit);
        NativeMemory.Free(_names);
        NativeMemory.AlignedFree(_values);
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

    private void Set(uint name, ulong low, ulong high = 0)
    {
        _names[_count] = name;
        _values[2 * _count] = low;
        _values[2 * _count + 1] = high;
        _count++;
    }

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
        if (_count == 0) return;
        Check(WHvSetVirtualProcessorRegisters(_partition, _vp, _names, (uint)_count, _values), "WHvSetVirtualProcessorRegisters");
        _count = 0;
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
        long t = Stopwatch.GetTimestamp();
        Check(WHvRunVirtualProcessor(_partition, _vp, _exit, 224), "WHvRunVirtualProcessor");
        Ticks += Stopwatch.GetTimestamp() - t;
        Runs++;
        var e = new Exit { Reason = *(uint*)_exit, Rip = *(ulong*)(_exit + 32), Rflags = *(ulong*)(_exit + 40) };
        if (e.Reason == ExitIoPort)
        {
            IoExits++;
            e.Rax = *(ulong*)(_exit + 80);
        }
        else if (e.Reason == ExitException)
        {
            e.Exception = _exit[72];
            e.ErrorCode = *(uint*)(_exit + 76);
            e.Address = *(ulong*)(_exit + 80);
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

    protected override void CancelRun() => WHvCancelRunVirtualProcessor(_partition, _vp, 0);

    /// <summary>
    /// The first logical processor of each of the host's cores (of the first processor group), as an affinity mask;
    /// 0: not known. The machine's threads keep to them: the virtual processor runs on the thread that runs it, and
    /// two of them on the two logical processors of one core computed a third slower each (two guest CPUs, each
    /// with a computation: 390 to 590 ms where one alone took 290; 270 for 260 kept apart). RULIDOT_CPU_WHP_CORES=0:
    /// anywhere.
    /// </summary>
    private static readonly nuint s_firstOfEachCore = Setting("_CORES") == "0" ? 0 : FirstOfEachCore();

    protected override void KeepToCores()
    {
        if (s_firstOfEachCore != 0) SetThreadAffinityMask(GetCurrentThread(), s_firstOfEachCore);
    }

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

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"the Windows Hypervisor Platform: {what} failed (0x{hr:x8})");
    }

    // ---- the platform's API and the host's memory ----

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    private const string Platform = "WinHvPlatform.dll";
    [LibraryImport(Platform)] private static partial int WHvGetCapability(uint code, void* buffer, uint size, uint* written);
    [LibraryImport(Platform)] private static partial int WHvCreatePartition(nint* partition);
    [LibraryImport(Platform)] private static partial int WHvSetupPartition(nint partition);
    [LibraryImport(Platform)] private static partial int WHvDeletePartition(nint partition);
    [LibraryImport(Platform)] private static partial int WHvSetPartitionProperty(nint partition, uint code, void* buffer, uint size);
    [LibraryImport(Platform)] private static partial int WHvMapGpaRange(nint partition, nint source, ulong gpa, ulong size, uint flags);
    [LibraryImport(Platform)] private static partial int WHvUnmapGpaRange(nint partition, ulong gpa, ulong size);
    [LibraryImport(Platform)] private static partial int WHvCreateVirtualProcessor(nint partition, uint index, uint flags);
    [LibraryImport(Platform)] private static partial int WHvDeleteVirtualProcessor(nint partition, uint index);
    [LibraryImport(Platform)] private static partial int WHvRunVirtualProcessor(nint partition, uint index, void* exit, uint size);
    [LibraryImport(Platform)] private static partial int WHvCancelRunVirtualProcessor(nint partition, uint index, uint flags);
    [LibraryImport(Platform)] private static partial int WHvSetVirtualProcessorRegisters(nint partition, uint index, uint* names, uint count, void* values);
    [LibraryImport("kernel32")] private static partial nuint VirtualQuery(nint address, MemoryInformation* info, nuint length);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int GetLogicalProcessorInformationEx(int relationship, void* buffer, uint* length);
    [LibraryImport("kernel32")] private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
}
