// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// Where the two threads of a guest CPU in a virtual machine run while they call each other all the time
/// (<see cref="Arm64Machine"/>, the latency mode): on cores that share a cache of their own, and not on the same one. The
/// kernel's thread and the processor's hand each other the guest's registers at every system call, which takes two to
/// three times as long from one cluster of cores to another. Windows does not know that they belong together: it puts
/// them anywhere, and moves them about while they run.
/// </summary>
/// <remarks>
/// <para>
/// They are kept there only for as long as the calls are many (<see cref="Many"/> between two ticks of the machine's timer,
/// so that no clock is read for it), and are free again when they become few. A program that waits and computes by turns
/// is better off where Windows has its threads: kept to a cluster all the time, a Node.js script's start took a quarter
/// longer, with single steps of a tenth of a second and more.
/// </para>
/// <para>
/// The cluster is the one the kernel's thread calls from when that begins. One half of its cores is for the kernel's
/// threads, the other for the processor's. The kernel has a thread for each of the guest's tasks: each is asked where it
/// runs at every call and sent there, and set free at its first call after the end. The means is their affinity; CPU
/// sets, which Windows may overrule, it does overrule where it has parked the cores for want of work, and two threads are
/// not enough of that for it.
/// </para>
/// <para>
/// For a machine of one CPU alone. With several, a task's thread goes from one guest CPU to another, and has to find a
/// core where it was kept before it can be sent to where it is to be: a browser on four CPUs took a fourth longer.
/// </para>
/// </remarks>
internal sealed unsafe partial class Arm64Placement : IDisposable
{
    /// <summary>The calls in a tick (100 µs) that are many, and for how many ticks more than not before the threads are kept, or set free.</summary>
    private const int Many = 30, Ticks = 8;

    // For each logical processor, those that share its last-level cache, itself among them
    private static readonly nuint[]? s_clusterOf = Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_CORES") == "0" ? null : Find();

    private nuint _home;                    // the cores for the kernel's threads; 0: they are free
    private int _calls, _score, _kept;      // calls since a tick; how it has been; the threads that are kept somewhere
    private nint _processor;                // the processor's thread
    private nuint _processorsOwn;           // and its affinity when it is free
    private long _times;

    [ThreadStatic] private static nuint t_own; // a kept thread's affinity when it is free; 0: it is

    private Arm64Placement()
    {
    }

    /// <summary>For the CPU of a machine that may have so many; null: its threads run where Windows has them (RULIDOT_CPU_WHP_CORES=0: always).</summary>
    public static Arm64Placement? Make(int cpus) => cpus == 1 && s_clusterOf is not null ? new() : null;

    /// <summary>The clusters, of the processors that this process may use; null where there are not two with a core for each side, or more than 64 processors.</summary>
    private static nuint[]? Find()
    {
        uint bytes = 0;
        GetSystemCpuSetInformation(null, 0, &bytes, 0, 0);
        nuint allowed, all;
        if (bytes == 0 || GetProcessAffinityMask(GetCurrentProcess(), &allowed, &all) == 0) return null;
        byte* information = (byte*)NativeMemory.Alloc(bytes);
        try
        {
            if (GetSystemCpuSetInformation(information, bytes, &bytes, 0, 0) == 0) return null;
            // SYSTEM_CPU_SET_INFORMATION: Size, Type, Id, Group (12), LogicalProcessorIndex (14), CoreIndex, LastLevelCacheIndex (16)
            var clusters = new Dictionary<int, nuint>();
            for (uint at = 0; at < bytes; at += *(uint*)(information + at))
            {
                byte* entry = information + at;
                if (*(ushort*)(entry + 12) != 0) return null;
                nuint processor = (nuint)1 << entry[14];
                if ((allowed & processor) != 0) clusters[entry[16]] = clusters.GetValueOrDefault(entry[16]) | processor;
            }
            if (clusters.Values.Count(c => nuint.PopCount(c) >= 2) < 2) return null;
            var of = new nuint[64];
            foreach (nuint cluster in clusters.Values)
                for (int p = 0; p < 64; p++)
                    if ((cluster >> p & 1) != 0) of[p] = cluster;
            return of;
        }
        finally
        {
            NativeMemory.Free(information);
        }
    }

    /// <summary>The calling thread is the processor's.</summary>
    public void Processor() => Volatile.Write(ref _processor, OpenThread(ThreadSetInformation | ThreadQueryInformation, 0, GetCurrentThreadId()));

    /// <summary>The calling thread is the kernel's, and is about to call the processor.</summary>
    public void Here()
    {
        _calls++;
        if (_kept != 0 || _home != 0) Look();
    }

    /// <summary>The call is done, and the guest's code saw so many ticks of the timer meanwhile.</summary>
    public void Ticked(long ticks)
    {
        _score = Math.Clamp(_calls >= Many * ticks ? _score + 1 : _score - 1, 0, Ticks);
        _calls = 0;
        if (_score == Ticks && _home == 0) Keep();
        else if (_score == 0 && _home != 0) Free();
    }

    private void Look()
    {
        if (_home == 0 ? t_own == 0 : (_home >> (int)GetCurrentProcessorNumber() & 1) != 0) return;
        nuint before = SetThreadAffinityMask(GetCurrentThread(), _home != 0 ? _home : t_own);
        if (_home == 0)
        {
            t_own = 0;
            _kept--;
        }
        else if (t_own == 0)
        {
            t_own = before;
            _kept++;
        }
    }

    private void Keep()
    {
        nuint cluster = s_clusterOf![(int)GetCurrentProcessorNumber()], kernel = cluster;
        if (nuint.PopCount(cluster) < 2 || Volatile.Read(ref _processor) == 0) return;
        for (nuint n = nuint.PopCount(cluster) / 2; n != 0; n--) kernel &= kernel - 1;  // (without its lowest half)
        _processorsOwn = SetThreadAffinityMask(_processor, cluster & ~kernel);
        if (_processorsOwn == 0) return;
        _home = kernel;
        _times++;
    }

    private void Free()
    {
        SetThreadAffinityMask(_processor, _processorsOwn);
        _home = 0;
    }

    public void Dispose()
    {
        if (_processor != 0) CloseHandle(_processor);
        _processor = 0;
    }

    public override string ToString() => $"{_times:N0} times the two threads kept to a cluster for a while";

    private const uint ThreadSetInformation = 0x0020, ThreadQueryInformation = 0x0040;
    [LibraryImport("kernel32")] private static partial int GetSystemCpuSetInformation(byte* information, uint length, uint* returned, nint process, uint flags);
    [LibraryImport("kernel32")] private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);
    [LibraryImport("kernel32")] private static partial int GetProcessAffinityMask(nint process, nuint* mask, nuint* system);
    [LibraryImport("kernel32")] private static partial nint OpenThread(uint access, int inherit, uint id);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32")] private static partial nint GetCurrentThread();
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] [SuppressGCTransition] private static partial uint GetCurrentProcessorNumber();
}
