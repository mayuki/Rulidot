// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// macOS's Hypervisor.framework on Apple silicon, as the engine uses it to run the guest's code unchanged
/// (<see cref="CpuEngineOptions.Hypervisor"/>, CpuEngine.Unchanged.cs): the process's one virtual machine, the host's
/// memory in its physical address space, and the framework's functions. (Virtualization.framework, which is built on
/// it, starts whole machines with a kernel of their own and gives no way to a processor or to its memory.)
/// </summary>
/// <remarks>
/// A process has one virtual machine at a time, for whoever in it asks first. All the machines of Rulidot's in a
/// process share it: each CPU has a virtual processor of its own in it (<see cref="AppleProcessor"/>), with page
/// tables of its own, and each machine's memory is at a physical address of its own. What they share is kept for
/// the process, of the runtime's own types, since each CPU has this type from a load of the kernel's assembly of its
/// own. The virtual machine goes with the last of them.
/// </remarks>
internal static unsafe partial class AppleHypervisor
{
    /// <summary>The host's pages, which are what the framework maps.</summary>
    public const ulong PageSize = 16384;

    private const string ShareKey = "Rulidot.Kernel.Cpu.AppleHypervisor";

    // What the process's users of the virtual machine share, under the lock of the AppDomain (as what the CPUs of a
    // machine share, KernelCpu.Seat): { [how many users], the host's ranges that are mapped: where in the host's
    // memory, and where in the machine's, how large, and how many users; which processors' ASIDs are taken; what is
    // kept of each range's pages that the machine may not write (Watches) }
    private static object[]? Share
    {
        get => AppDomain.CurrentDomain.GetData(ShareKey) as object[];
        set => AppDomain.CurrentDomain.SetData(ShareKey, value);
    }

    // The machine's physical addresses that are given out: from 4 GiB on, below the most that it can have
    private const ulong FirstAddress = 1UL << 32;

    /// <summary>The bits of the machine's physical addresses: as many as the host's processor has for them, 40 at most.</summary>
    public static int AddressBits { get; } = IsHost ? Bits() : 0;

    /// <summary>Whether the host is one that has the framework, for the guest's instruction set.</summary>
    public static bool IsHost => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private static int Bits()
    {
        uint bits = 0;
        try
        {
            return hv_vm_config_get_max_ipa_size(&bits) == 0 ? (int)Math.Clamp(bits, 36, 40) : 36;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return 36; // (macOS before 13)
        }
    }

    /// <summary>
    /// Why this process can have no virtual machine, or null where it can: it is made, and goes again if nobody
    /// uses it. There is no other way to know: the entitlement is looked at when the machine is made.
    /// </summary>
    public static string? WhyNot()
    {
        if (!IsHost) return "it is macOS's Hypervisor.framework on Apple silicon that the guest's code runs in unchanged";
        try
        {
            Enter();
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
        Leave();
        return null;
    }

    /// <summary>One more user of the process's virtual machine, which is made for the first.</summary>
    public static void Enter()
    {
        lock (AppDomain.CurrentDomain)
        {
            if (Share is { } share)
            {
                ((long[])share[0])[0]++;
                return;
            }
            int result;
            nint config = 0;
            try
            {
                config = hv_vm_config_create();
                if (config != 0) hv_vm_config_set_ipa_size(config, (uint)AddressBits);
            }
            catch (EntryPointNotFoundException)
            {
                // (macOS before 13: no configuration, and 36 bits)
            }
            try
            {
                result = hv_vm_create(config);
            }
            catch (DllNotFoundException)
            {
                throw new InvalidOperationException("there is no Hypervisor.framework");
            }
            if (config != 0) os_release(config);
            if (result != 0) throw new InvalidOperationException(Refusal(result));
            Share = [new long[] { 1 }, new Dictionary<nint, ulong[]>(), new bool[1 << 16 - AsidBits], new Dictionary<nint, object[]>()];
        }
    }

    /// <summary>The bits of an ASID that a processor has for its own address spaces; those above say which processor's it is.</summary>
    public const int AsidBits = 6;

    /// <summary>
    /// The first of a processor's own ASIDs. A virtual machine's processors can hold each other's translations (they
    /// take turns on the host's cores), so no two of them have an address space of one ASID.
    /// </summary>
    public static int TakeAsids()
    {
        lock (AppDomain.CurrentDomain)
        {
            var taken = (bool[])Share![2];
            int at = Array.IndexOf(taken, false);
            if (at < 0) throw new InvalidOperationException("the process's virtual machine has no ASIDs left for another processor");
            taken[at] = true;
            return at << AsidBits;
        }
    }

    public static void GiveAsids(int first)
    {
        lock (AppDomain.CurrentDomain)
            if (Share is { } share) ((bool[])share[2])[first >> AsidBits] = false;
    }

    /// <summary>A user less; the virtual machine goes with the last.</summary>
    public static void Leave()
    {
        lock (AppDomain.CurrentDomain)
        {
            if (Share is not { } share || --((long[])share[0])[0] != 0) return;
            // (a machine whose threads made processors of their own (lanes) has them still, and only those threads can
            // destroy them: the virtual machine stays then, for the process's next user)
            if (hv_vm_destroy() != 0) return;
            Share = null;
        }
    }

    // ---- a thread's own virtual processor (a lane, AppleProcessor.Lanes.cs) ----

    private const string LanesKey = "Rulidot.Kernel.Cpu.AppleHypervisor.Lanes";

    /// <summary>The words of a lane: its processor, its exit's information, the serial of the processor of a CPU that it is set up for (<see cref="Serial"/>), whether an interrupt is pending, whether the timer is masked.</summary>
    public const int LaneVcpu = 0, LaneExit = 1, LaneOwner = 2, LaneInterrupt = 3, LaneMasked = 4, LaneWords = 5;

    /// <summary>The processors that macOS gives a process.</summary>
    public const int ProcessorsMost = 64;

    /// <summary>
    /// How many of them lanes leave for the processors of CPUs yet to be made (the processors of CPUs that there are
    /// count too): a busy guest has more threads than the process has processors, and a machine whose CPU has none
    /// runs without the virtual machine, or not at all where another of its CPUs has one.
    /// </summary>
    public const int ProcessorsKept = 16;

    // The process's: { the key of a thread's processor (its number, for the thread's end), the key of its lane (the
    // block of LaneWords), how many lanes were made, the last serial, how many CPUs' processors there are }, and the
    // threads that have lanes. Of the runtime's own types, as Share, and never dropped: a thread keeps its lane from one
    // machine to the next, and a load of the kernel's assembly to the next
    private const string LaneThreadsKey = "Rulidot.Kernel.Cpu.AppleHypervisor.LaneThreads";

    private static long[] Lanes
    {
        get
        {
            if (AppDomain.CurrentDomain.GetData(LanesKey) is long[] known) return known;
            lock (AppDomain.CurrentDomain)
            {
                if (AppDomain.CurrentDomain.GetData(LanesKey) is long[] made) return made;
                // A processor is the thread's that made it: none other can destroy it, and macOS gives it back neither when
                // the thread ends nor with the virtual machine (a process that leaves 64 so has none for ever). The thread
                // destroys it as it ends: the key's destructor is hv_vcpu_destroy itself, called with the key's value, the
                // processor's number. (A value of 0 is none, and has no destructor: the processor 0, if a lane has it,
                // stays the process's. Then no other is 0.)
                nuint processorKey, laneKey;
                nint destroy = NativeLibrary.GetExport(NativeLibrary.Load(Framework), "hv_vcpu_destroy");
                nint free = NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "free");
                if (pthread_key_create(&processorKey, destroy) != 0 || pthread_key_create(&laneKey, free) != 0)
                    throw new InvalidOperationException("pthread_key_create failed");
                long[] lanes = [(long)processorKey, (long)laneKey, 0, 0, 0];
                AppDomain.CurrentDomain.SetData(LaneThreadsKey, new List<Thread>());
                AppDomain.CurrentDomain.SetData(LanesKey, lanes);
                return lanes;
            }
        }
    }

    /// <summary>A number that no other processor of a CPU in the process has had (what a lane knows it by).</summary>
    public static ulong Serial() => (ulong)Interlocked.Increment(ref Lanes[3]);

    /// <summary>How many lanes the process has made.</summary>
    public static long LanesMade => Interlocked.Read(ref Lanes[2]);

    /// <summary>A processor of a CPU's (not a lane) is made (1), or destroyed (-1).</summary>
    public static void CountProcessor(int change) => Interlocked.Add(ref Lanes[4], change);

    /// <summary>The calling thread's lane (<see cref="LaneWords"/> words), or null where it has none.</summary>
    public static ulong* ThreadLane() => (ulong*)pthread_getspecific((nuint)Lanes[1]);

    /// <summary>
    /// A virtual processor for the calling thread, which destroys it as it ends; null where lanes would leave fewer than
    /// <see cref="ProcessorsKept"/> of the process's, where the process has none left, or where the thread has one already
    /// of other code's.
    /// </summary>
    public static ulong* NewThreadLane()
    {
        long[] lanes = Lanes;
        ulong vcpu;
        Exit* exit;
        lock (AppDomain.CurrentDomain)
        {
            // (a thread that has ended has destroyed its own, or is about to: the framework says nothing of how many there are)
            var threads = (List<Thread>)AppDomain.CurrentDomain.GetData(LaneThreadsKey)!;
            threads.RemoveAll(thread => !thread.IsAlive);
            if (threads.Count + Interlocked.Read(ref lanes[4]) >= ProcessorsMost - ProcessorsKept) return null;
            if (hv_vcpu_create(&vcpu, &exit, 0) != 0) return null;
            threads.Add(Thread.CurrentThread);
        }
        pthread_setspecific((nuint)lanes[0], (void*)vcpu);
        var lane = (ulong*)NativeMemory.AllocZeroed(LaneWords * sizeof(ulong)); // (calloc: the key's destructor is free)
        lane[LaneVcpu] = vcpu;
        lane[LaneExit] = (ulong)exit;
        pthread_setspecific((nuint)lanes[1], lane);
        Interlocked.Increment(ref lanes[2]);
        return lane;
    }

    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    [LibraryImport(LibSystem)]
    private static partial int pthread_key_create(nuint* key, nint destructor);

    [LibraryImport(LibSystem), SuppressGCTransition]
    private static partial void* pthread_getspecific(nuint key);

    [LibraryImport(LibSystem)]
    private static partial int pthread_setspecific(nuint key, void* value);

    private static string Refusal(int result) => unchecked((uint)result) switch
    {
        0xFAE94007 => "macOS lets only a process with the entitlement com.apple.security.hypervisor have a virtual machine, and this one's executable is not signed with it. "
            + "The repository's builds of the command line tools are; another executable is with: codesign --force --sign - --entitlements eng/hypervisor.entitlements EXECUTABLE (the dotnet command itself cannot be)",
        0xFAE94002 => "something else in this process has its virtual machine, of which macOS gives a process one",
        0xFAE9400F => "this Mac has no support for virtual machines (inside a virtual machine, mostly)",
        _ => $"hv_vm_create failed ({unchecked((uint)result):x})",
    };

    /// <summary>
    /// The host's memory at an address (pages of the host's) in the virtual machine too, and where it is there: at
    /// a multiple of the alignment. Memory that is mapped already is where it is, with one more user.
    /// </summary>
    public static ulong Map(byte* address, ulong size, ulong alignment)
    {
        if (((ulong)address | size) % PageSize != 0) throw new ArgumentException("memory for a virtual machine: whole pages of the host's");
        lock (AppDomain.CurrentDomain)
        {
            var ranges = (Dictionary<nint, ulong[]>)Share![1];
            if (ranges.TryGetValue((nint)address, out ulong[]? known))
            {
                if (known[1] < size) throw new InvalidOperationException("memory that a virtual machine has already, and less of it");
                known[2]++;
                return known[0];
            }
            // The first gap that holds it
            ulong at = FirstAddress;
            foreach (ulong[] range in ranges.Values.OrderBy(r => r[0]))
            {
                if (range[0] >= at + size) break;
                at = Math.Max(at, (range[0] + range[1] + alignment - 1) / alignment * alignment);
            }
            if (at + size > 1UL << AddressBits) throw new InvalidOperationException("the process's virtual machine has no address left for more memory");
            int result = hv_vm_map(address, at, (nuint)size, 7);
            if (result != 0) throw new InvalidOperationException($"hv_vm_map of {size} bytes failed ({unchecked((uint)result):x})");
            ranges[(nint)address] = [at, size, 1];
            return at;
        }
    }

    /// <summary>A user less of memory that <see cref="Map"/> gave the virtual machine; it leaves with the last.</summary>
    public static void Unmap(byte* address)
    {
        lock (AppDomain.CurrentDomain)
        {
            if (Share is not { } share || !((Dictionary<nint, ulong[]>)share[1]).TryGetValue((nint)address, out ulong[]? range) || --range[2] != 0) return;
            hv_vm_unmap(range[0], (nuint)range[1]);
            ((Dictionary<nint, ulong[]>)share[1]).Remove((nint)address);
            ((Dictionary<nint, object[]>)share[3]).Remove((nint)address);
        }
    }

    /// <summary>
    /// What the processors of a range that <see cref="Map"/> gave the virtual machine keep of its pages that the
    /// machine may not write (AppleProcessor.Watch.cs): { a bit for each page of the host's, whether it is read-only
    /// in the machine; whom to tell when the machine writes one all the same (each an action of the page's host
    /// address) }. The array is the lock of both.
    /// </summary>
    public static object[] Watches(byte* address, ulong size)
    {
        lock (AppDomain.CurrentDomain)
        {
            var all = (Dictionary<nint, object[]>)Share![3];
            if (!all.TryGetValue((nint)address, out object[]? watches))
                all[(nint)address] = watches = [new ulong[(size / PageSize + 63) / 64], new List<Action<nint>>()];
            return watches;
        }
    }

    /// <summary>What the machine may do in a range of its physical addresses (whole pages of the host's): read 1, write 2, run 4.</summary>
    [LibraryImport(Framework)]
    public static partial int hv_vm_protect(ulong physical, nuint size, ulong flags);

    // ---- Hypervisor.framework ----

    private const string Framework = "/System/Library/Frameworks/Hypervisor.framework/Hypervisor";

    public const int ExitCanceled = 0, ExitException = 1, ExitTimer = 2;
    // hv_reg_t
    public const int RegPc = 31, RegCpsr = 34;
    // hv_sys_reg_t: op0, op1, CRn, CRm and op2 of the register, in the order of its name
    public const ushort Sctlr = 0xC080, Cpacr = 0xC082, Ttbr0 = 0xC100, Ttbr1 = 0xC101, Tcr = 0xC102, Spsr = 0xC200, Elr = 0xC201,
        Esr = 0xC290, Far = 0xC300, Mair = 0xC510, Vbar = 0xC600, Tpidr1 = 0xC684, CntKctl = 0xC708, CntvCtl = 0xDF19, CntvCval = 0xDF1A,
        Tpidrro0 = 0xDE83;

    /// <summary>hv_vcpu_exit_t.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Exit
    {
        public uint Reason;
        public ulong Syndrome, VirtualAddress, PhysicalAddress;
    }

    [LibraryImport(Framework)]
    private static partial int hv_vm_create(nint config);

    [LibraryImport(Framework)]
    private static partial int hv_vm_destroy();

    [LibraryImport(Framework)]
    private static partial nint hv_vm_config_create();

    [LibraryImport(Framework)]
    private static partial int hv_vm_config_get_max_ipa_size(uint* bits);

    [LibraryImport(Framework)]
    private static partial int hv_vm_config_set_ipa_size(nint config, uint bits);

    [LibraryImport(Framework)]
    private static partial int hv_vm_map(void* address, ulong physical, nuint size, ulong flags);

    [LibraryImport(Framework)]
    private static partial int hv_vm_unmap(ulong physical, nuint size);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_create(ulong* vcpu, Exit** exit, nint config);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_destroy(ulong vcpu);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_run(ulong vcpu);

    [LibraryImport(Framework)]
    public static partial int hv_vcpus_exit(ulong* vcpus, uint count);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_get_reg(ulong vcpu, int register, ulong* value);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_set_reg(ulong vcpu, int register, ulong value);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_get_sys_reg(ulong vcpu, ushort register, ulong* value);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_set_sys_reg(ulong vcpu, ushort register, ulong value);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_set_pending_interrupt(ulong vcpu, int type, byte pending);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_set_vtimer_mask(ulong vcpu, byte masked);

    [LibraryImport(Framework)]
    public static partial int hv_vcpu_set_vtimer_offset(ulong vcpu, ulong offset);

    [LibraryImport("libc")]
    private static partial void os_release(nint value);

    [LibraryImport("libc")]
    public static partial nint dispatch_semaphore_create(nint value);

    [LibraryImport("libc")]
    public static partial nint dispatch_semaphore_signal(nint semaphore);

    [LibraryImport("libc")]
    public static partial nint dispatch_semaphore_wait(nint semaphore, ulong timeout);

    [LibraryImport("libc")]
    public static partial void dispatch_release(nint value);

    /// <summary>The host's clock, which is also the virtual processor's counter (CNTVCT_EL0).</summary>
    [LibraryImport("libc"), SuppressGCTransition]
    public static partial ulong mach_absolute_time();

    [LibraryImport("libc")]
    private static partial int mach_timebase_info(uint* info);

    private static readonly (uint Numerator, uint Denominator) s_scale = IsHost ? Timebase() : default;

    /// <summary>The nanoseconds of a tick of <see cref="mach_absolute_time"/>.</summary>
    public static double NanosecondsPerTick { get; } = s_scale == default ? 1 : (double)s_scale.Numerator / s_scale.Denominator;

    // GuestClock is defined in Stopwatch ticks. Only use the hardware counter if conversion
    // to nanoseconds gives the same epoch and rounding as this runtime's Stopwatch.
    internal static (uint Numerator, uint Denominator) ClockScale { get; } = CounterScale();

    private static (uint, uint) CounterScale()
    {
        if (s_scale == default || Stopwatch.Frequency != 1_000_000_000) return default;
        var (numer, denom) = s_scale;

        int exact = 0;
        for (int i = 0; i < 64; i++)
        {
            ulong before = mach_absolute_time();
            ulong sample = (ulong)Stopwatch.GetTimestamp();
            ulong after = mach_absolute_time();
            if (sample < (UInt128)before * numer / denom ||
                sample > (UInt128)after * numer / denom) return default;
            if (before == after) exact++;
        }
        return exact != 0 ? s_scale : default;
    }

    private static (uint, uint) Timebase()
    {
        uint* info = stackalloc uint[2];
        return mach_timebase_info(info) == 0 && info[0] != 0 && info[1] != 0 ? (info[0], info[1]) : default;
    }
}
