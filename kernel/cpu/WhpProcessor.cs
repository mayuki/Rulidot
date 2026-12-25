// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// A virtual processor of the Windows Hypervisor Platform, in the partition that the CPUs of one machine share: the
/// platform's calls, whatever the processors' instruction set and whatever runs on them. The first CPU's makes the
/// partition, with a virtual processor for each CPU the machine may have, and each CPU takes one of them. The host's
/// memory is the partition's as it is asked for (<see cref="GpaOf"/>), a reservation at a time, with nothing
/// copied. On x64 the engine's own code runs on it (Hypervisor.cs); on Arm64 the guest's could
/// (docs/guest-cpu-engine.md, "Or nothing translated"; eng/whp-arm64).
/// </summary>
/// <remarks>
/// <para>
/// What the CPUs of a machine share of the partition (<see cref="NewShare"/>) goes from one CPU's engine to the next
/// as the runtime's own types alone, since each CPU's engine is of a load of the kernel's assembly of its own
/// (CpuEnginePeers.Machine). The platform gives the memory of a process to one partition at a time: in a process
/// whose memory another machine's partition has, the first mapping fails.
/// </para>
/// <para>
/// Nothing of the engine's is used here, so that a program of its own can take this file.
/// </para>
/// </remarks>
internal sealed unsafe partial class WhpProcessor : IDisposable
{
    // What the CPUs of one machine share: a lock; the partition; the host's reservations that are the partition's
    // memory and where in guest-physical space each is; the next guest-physical address; which virtual processors
    // are taken (one for each CPU, made with the partition); how many CPUs have one; what is kept of the pages that
    // the processors may not write (Watches); the page for cache notifications on Arm64.
    private readonly object[] _share;
    private object ShareLock => _share[0];
    private StrongBox<nint> SharedPartition => (StrongBox<nint>)_share[1];
    private List<(nint Start, nint End, ulong Gpa)> Ranges => (List<(nint Start, nint End, ulong Gpa)>)_share[2];
    private StrongBox<ulong> NextGpa => (StrongBox<ulong>)_share[3];
    private StrongBox<bool[]?> Processors => (StrongBox<bool[]?>)_share[4];
    private StrongBox<int> Members => (StrongBox<int>)_share[5];
    private StrongBox<object[]?> SharedWatches => (StrongBox<object[]?>)_share[6];
    private StrongBox<nint> SharedPage => (StrongBox<nint>)_share[7];

    /// <summary>Where the host's reservations go in guest-physical space, from the first on.</summary>
    private const ulong FirstGpa = 1UL << 32;

    /// <summary>What the CPUs of a machine share of their partition: the first CPU's makes it, the others are given it.</summary>
    public static object[] NewShare() =>
        [new object(), new StrongBox<nint>(), new List<(nint Start, nint End, ulong Gpa)>(), new StrongBox<ulong>(FirstGpa), new StrongBox<bool[]?>(), new StrongBox<int>(), new StrongBox<object[]?>(), new StrongBox<nint>()];

    // The reservations this processor looked up (a copy, read without the lock), and those that are its CPU's own,
    // which leave the partition with it while the other CPUs go on
    private readonly List<(nint Start, nint End, ulong Gpa)> _known = [];
    private readonly List<nint> _private = [];

    // The registers to set before the next run (16 bytes a value), and the exit context of the last run
    private const int MaxPending = 64;
    private readonly uint* _names;
    private readonly ulong* _values;
    private int _pending;
    private readonly byte* _exit;
    private bool _joined, _disposed;

    /// <summary>The bytes of WHV_RUN_VP_EXIT_CONTEXT, which differ by the instruction set.</summary>
    private static uint ExitBytes => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 272u : 224u;

    /// <summary>The partition, as the platform knows it.</summary>
    public nint Partition { get; private set; }

    /// <summary>This processor's index in the partition.</summary>
    public uint Index { get; private set; } = uint.MaxValue;

    /// <summary>Runs, and the time in them (Stopwatch's ticks).</summary>
    public long Runs, Ticks;

    /// <summary>How many of the host's reservations this processor has looked up in the partition.</summary>
    public int Reservations => _known.Count;

    /// <summary>Whether this process can have a partition: Windows, with the platform's feature on and the hypervisor running.</summary>
    public static bool IsAvailable => Unavailable is null;

    /// <summary>Why this process cannot have a partition, for a host's log; null: it can (asked the first time this is).</summary>
    public static string? Unavailable => s_unavailable.Value;

    private static readonly Lazy<string?> s_unavailable = new(Probe);

    private static string? Probe()
    {
        if (!OperatingSystem.IsWindows()) return "the Windows Hypervisor Platform is Windows'";
        try
        {
            // WHvCapabilityCodeHypervisorPresent (the buffer as large as a 64-bit value, as the capabilities ask; this one is a BOOL)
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

    /// <param name="share">
    /// What the machine's other CPUs share of the partition (<see cref="NewShare"/>): made by the first of them, in
    /// which this one takes a virtual processor of its own; null: a machine of one CPU.
    /// </param>
    /// <param name="processors">The partition's virtual processors, where this makes it: one for each CPU the machine may have.</param>
    /// <param name="configure">
    /// The partition's properties (<see cref="SetProperty"/>), where this makes it: after the processor count and
    /// before WHvSetupPartition.
    /// </param>
    public WhpProcessor(object[]? share, int processors, Action<nint>? configure = null)
    {
        if (Unavailable is { } why) throw new PlatformNotSupportedException($"the Windows Hypervisor Platform is not available: {why}");
        _share = share ?? NewShare();
        _exit = (byte*)NativeMemory.AlignedAlloc(512, 64);
        _names = (uint*)NativeMemory.Alloc(MaxPending * sizeof(uint));
        _values = (ulong*)NativeMemory.AlignedAlloc(MaxPending * 16, 16);
        try
        {
            Join(Math.Max(processors, 1), configure);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The machine's partition, made if this is the first of its CPUs, and a virtual processor in it.</summary>
    private void Join(int processors, Action<nint>? configure)
    {
        lock (ShareLock)
        {
            if (SharedPartition.Value == 0)
            {
                nint partition;
                Check(WHvCreatePartition(&partition), "WHvCreatePartition");
                try
                {
                    uint count = (uint)processors;
                    SetProperty(partition, 0x1fff, &count, 4, "the processor count"); // WHvPartitionPropertyCodeProcessorCount
                    configure?.Invoke(partition);
                    Check(WHvSetupPartition(partition), "WHvSetupPartition");
                }
                catch
                {
                    WHvDeletePartition(partition);
                    throw;
                }
                SharedPartition.Value = partition;
                Processors.Value = new bool[processors];
            }
            Partition = SharedPartition.Value;
            bool[] taken = Processors.Value!;
            int index = Array.IndexOf(taken, false);
            if (index < 0) throw new InvalidOperationException($"the machine's {taken.Length} virtual processors are all taken");
            Check(WHvCreateVirtualProcessor(Partition, (uint)index, 0), "WHvCreateVirtualProcessor");
            taken[index] = true;
            Index = (uint)index;
            Members.Value++;
            _joined = true;
        }
    }

    /// <summary>A property of a partition that is made and not set up yet (WHvSetPartitionProperty).</summary>
    public static void SetProperty(nint partition, uint code, void* value, uint size, string what) =>
        Check(WHvSetPartitionProperty(partition, code, value, size), what);

    /// <summary>A capability of the platform (WHvGetCapability); false where it has none of that code.</summary>
    public static bool GetCapability(uint code, void* value, uint size)
    {
        uint written;
        return IsAvailable && WHvGetCapability(code, value, size, &written) >= 0;
    }

    // ---- guest-physical memory ----

    /// <summary>
    /// The guest-physical address of a byte of the host's: its reservation (VirtualAlloc's) is mapped whole, readable,
    /// writable and executable, the first time one of its bytes is asked for, committed or not; what is committed
    /// later is there as it is. The CPUs of the machine share the mappings (the kernel's memory, which they all use).
    /// </summary>
    public ulong GpaOf(void* host)
    {
        nint p = (nint)host;
        foreach (var (start, end, gpa) in _known)
            if (p >= start && p < end) return gpa + (ulong)(p - start);
        lock (ShareLock)
        {
            foreach (var range in Ranges)
            {
                if (p < range.Start || p >= range.End) continue;
                _known.Add(range);
                return range.Gpa + (ulong)(p - range.Start);
            }
            MemoryInformation info;
            if (VirtualQuery(p, &info, (nuint)sizeof(MemoryInformation)) == 0 || info.State == MemFree)
                throw new InvalidOperationException($"no reservation of the host's at {p:x} for the machine's memory");
            nint at = info.AllocationBase, reservation = info.AllocationBase;
            while (VirtualQuery(at, &info, (nuint)sizeof(MemoryInformation)) != 0 && info.AllocationBase == reservation && info.State != MemFree)
                at += (nint)info.RegionSize;
            ulong size = (ulong)(at - reservation), gpaStart = NextGpa.Value;
            Check(WHvMapGpaRange(Partition, reservation, gpaStart, size, MapRead | MapWrite | MapExecute), $"WHvMapGpaRange of {size:N0} bytes at {reservation:x}");
            NextGpa.Value = (gpaStart + size + (2UL << 20) - 1) & ~((2UL << 20) - 1);
            Ranges.Add((reservation, at, gpaStart));
            _known.Add((reservation, at, gpaStart));
            return gpaStart + (ulong)(p - reservation);
        }
    }

    /// <summary>The range of the host's memory that holds a byte and is one range of the machine's too, and where that begins (<see cref="GpaOf"/>).</summary>
    public (nint Start, nint End, ulong Gpa) RangeOf(void* host)
    {
        GpaOf(host);
        foreach (var range in _known)
            if ((nint)host >= range.Start && (nint)host < range.End) return (range.Start, range.End, range.Gpa);
        throw new InvalidOperationException($"no range of the machine's memory at {(nint)host:x}");
    }

    /// <summary>
    /// A reservation of this CPU's own (its code, its state, its stack): taken out of the partition when the
    /// processor goes, while the machine's other CPUs go on in it (and the host may use the address for something else).
    /// </summary>
    public void Private(void* host)
    {
        GpaOf(host);
        foreach (var (start, end, _) in _known)
            if ((nint)host >= start && (nint)host < end) { _private.Add(start); return; }
    }

    /// <summary>
    /// What the processors of the partition keep of the pages of the kernel's memory that they may not write
    /// (Arm64Machine.Watch.cs): { a bit for each page of 4 KiB from the memory's start, whether it is read-only in the
    /// partition; whom to tell when a processor writes one all the same (each an action of the page's host address) }.
    /// The array is the lock of both.
    /// </summary>
    public object[] Watches(ulong bytes)
    {
        lock (ShareLock)
            return SharedWatches.Value ??= [new ulong[(bytes / 4096 + 63) / 64], new List<Action<nint>>()];
    }

    /// <summary>
    /// A page for the Arm64 shims to notify the engines of new code. A processor can go away while another is
    /// writing its word, so the page belongs to the partition and stays mapped until the last processor goes.
    /// </summary>
    public byte* CacheNotifications()
    {
        lock (ShareLock)
        {
            if (SharedPage.Value == 0)
            {
                SharedPage.Value = VirtualAlloc(0, 4096, 0x3000, 0x04); // reserve and commit, read/write
                if (SharedPage.Value == 0) throw new OutOfMemoryException("could not allocate the partition's notification page");
            }
            return (byte*)SharedPage.Value;
        }
    }

    /// <summary>
    /// What the processors may do with whole pages of the host's that are the partition's (<see cref="GpaOf"/>): read
    /// and run them, and write them too where <paramref name="write"/>. The platform has no call that changes a
    /// mapping's rights: the pages are taken out and mapped again, and a processor that touches them in between exits
    /// as for a page that the partition does not have (the caller's to run again).
    /// </summary>
    public void Protect(void* host, ulong bytes, bool write)
    {
        ulong gpa = GpaOf(host);
        Check(WHvUnmapGpaRange(Partition, gpa, bytes), $"WHvUnmapGpaRange of {bytes:N0} bytes at {gpa:x}");
        Check(WHvMapGpaRange(Partition, (nint)host, gpa, bytes, MapRead | MapExecute | (write ? MapWrite : 0)), $"WHvMapGpaRange of {bytes:N0} bytes at {gpa:x}");
    }

    // ---- the processor ----

    /// <summary>A register to set before the processor runs next (<see cref="Commit"/>): its name as the platform has it, and its value's low and high 64 bits.</summary>
    public void Set(uint name, ulong low, ulong high = 0)
    {
        if (_pending == MaxPending) Commit();
        _names[_pending] = name;
        _values[2 * _pending] = low;
        _values[2 * _pending + 1] = high;
        _pending++;
    }

    /// <summary>The registers set since the last run, to the processor now.</summary>
    public void Commit()
    {
        if (_pending == 0) return;
        Check(WHvSetVirtualProcessorRegisters(Partition, Index, _names, (uint)_pending, _values), "WHvSetVirtualProcessorRegisters");
        _pending = 0;
    }

    /// <summary>A register's value, its low 64 bits, now (the processor is not running).</summary>
    public ulong Get(uint name)
    {
        ulong* value = stackalloc ulong[2];
        Check(WHvGetVirtualProcessorRegisters(Partition, Index, &name, 1, value), "WHvGetVirtualProcessorRegisters");
        return value[0];
    }

    /// <summary>
    /// Runs the processor, with the registers set first, until it exits: the exit's context as the platform writes
    /// it (WHV_RUN_VP_EXIT_CONTEXT: the reason in its first 32 bits), until the next run.
    /// </summary>
    public byte* Run()
    {
        Commit();
        long t = Stopwatch.GetTimestamp();
        Check(WHvRunVirtualProcessor(Partition, Index, _exit, ExitBytes), "WHvRunVirtualProcessor");
        Ticks += Stopwatch.GetTimestamp() - t;
        Runs++;
        return _exit;
    }

    /// <summary>The processor leaves its run, or its next one, at once (from any thread): an exit of the reason Canceled.</summary>
    public void Cancel()
    {
        if (_joined) WHvCancelRunVirtualProcessor(Partition, Index, 0);
    }

    /// <summary>The processor goes, and its CPU's own memory out of the partition; the partition goes with the last of the machine's CPUs.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_joined)
        {
            lock (ShareLock)
            {
                WHvDeleteVirtualProcessor(Partition, Index);
                Processors.Value![Index] = false;
                if (--Members.Value == 0)
                {
                    WHvDeletePartition(Partition);
                    SharedPartition.Value = 0;
                    Ranges.Clear();
                    NextGpa.Value = FirstGpa;
                    Processors.Value = null;
                    SharedWatches.Value = null;
                    if (SharedPage.Value != 0) VirtualFree(SharedPage.Value, 0, 0x8000); // MEM_RELEASE
                    SharedPage.Value = 0;
                }
                else
                {
                    foreach (nint start in _private)
                    {
                        int i = Ranges.FindIndex(r => r.Start == start);
                        if (i < 0) continue;
                        WHvUnmapGpaRange(Partition, Ranges[i].Gpa, (ulong)(Ranges[i].End - Ranges[i].Start));
                        Ranges.RemoveAt(i);
                    }
                }
            }
            _joined = false;
            Partition = 0;
        }
        NativeMemory.AlignedFree(_exit);
        NativeMemory.Free(_names);
        NativeMemory.AlignedFree(_values);
    }

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"the Windows Hypervisor Platform: {what} failed (0x{hr:x8})");
    }

    // ---- the threads that run processors ----

    /// <summary>
    /// The first logical processor of each of the host's cores (of the first processor group), as an affinity mask;
    /// 0: not known, or fewer than two cores. A processor runs on the thread that runs it, and two of them on the two
    /// logical processors of one core compute slower each (Hypervisor.Mailbox.cs).
    /// </summary>
    public static nuint FirstOfEachCore()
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

    /// <summary>The calling thread keeps to the logical processors of a mask (of the first processor group).</summary>
    public static void KeepThreadTo(nuint mask) => SetThreadAffinityMask(GetCurrentThread(), mask);

    // ---- the platform's API and the host's memory ----

    private const uint MapRead = 1, MapWrite = 2, MapExecute = 4;
    private const uint MemFree = 0x10000;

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
    [LibraryImport(Platform)] private static partial int WHvGetVirtualProcessorRegisters(nint partition, uint index, uint* names, uint count, void* values);
    [LibraryImport("kernel32")] private static partial nuint VirtualQuery(nint address, MemoryInformation* info, nuint length);
    [LibraryImport("kernel32")] private static partial nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
    [LibraryImport("kernel32")] private static partial int VirtualFree(nint address, nuint size, uint type);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int GetLogicalProcessorInformationEx(int relationship, void* buffer, uint* length);
    [LibraryImport("kernel32")] private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
}
