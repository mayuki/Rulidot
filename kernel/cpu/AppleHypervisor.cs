// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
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
    // memory, and where in the machine's, how large, and how many users; which processors' ASIDs are taken }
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
            Share = [new long[] { 1 }, new Dictionary<nint, ulong[]>(), new bool[1 << 16 - AsidBits]];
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
            Share = null;
            hv_vm_destroy();
        }
    }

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
        }
    }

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

    /// <summary>The nanoseconds of a tick of <see cref="mach_absolute_time"/>.</summary>
    public static double NanosecondsPerTick { get; } = IsHost ? Timebase() : 1;

    private static double Timebase()
    {
        uint* info = stackalloc uint[2];
        return mach_timebase_info(info) == 0 && info[1] != 0 ? (double)info[0] / info[1] : 1;
    }
}
