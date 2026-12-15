using System.Runtime.InteropServices;

namespace WhpArm64;

/// <summary>WinHvPlatform.dll and kernel32 as an arm64 process sees them (WinHvPlatformDefs.h, _ARM64_).</summary>
internal static unsafe class Native
{
    private const string Whp = "WinHvPlatform.dll";

    // WHV_CAPABILITY_CODE
    public const uint CapHypervisorPresent = 0x0000, CapFeatures = 0x0001, CapExtendedVmExits = 0x0002,
        CapProcessorVendor = 0x1000, CapProcessorFeatures = 0x1001, CapProcessorClFlushSize = 0x1002,
        CapProcessorClockFrequency = 0x1004, CapProcessorFeaturesBanks = 0x1006, CapPhysicalAddressWidth = 0x100A,
        CapGicLpiIntIdBits = 0x2011, CapMaxSveVectorLength = 0x2012;

    // WHV_PARTITION_PROPERTY_CODE
    public const uint PropExtendedVmExits = 0x0001, PropArm64IcParameters = 0x1012, PropProcessorCount = 0x1FFF;

    // WHV_EXTENDED_VM_EXITS: HypercallExit
    public const ulong HypercallExit = 1UL << 5;

    // WHV_CAPABILITY_FEATURES: Arm64Support (Windows 11 24H2 26100.3915 and later)
    public const ulong Arm64Support = 1UL << 11;

    // WHV_RUN_VP_EXIT_REASON on arm64
    public const uint ExitNone = 0, ExitUnmappedGpa = 0x80000000, ExitGpaIntercept = 0x80000001,
        ExitUnrecoverableException = 0x80000021, ExitInvalidVpRegisterValue = 0x80000020,
        ExitUnsupportedFeature = 0x80000022, ExitSynicSintDeliverable = 0x80000062, ExitRegisterIntercept = 0x80010006,
        ExitArm64Reset = 0x8001000C, ExitHypercall = 0x80000050, ExitCanceled = 0xFFFFFFFF;

    public const int ExitContextSize = 272;

    // WHV_MAP_GPA_RANGE_FLAGS
    public const uint MapRead = 1, MapWrite = 2, MapExecute = 4;

    // WHV_REGISTER_NAME on arm64
    public const uint X0 = 0x00020000, Pc = 0x00020022, Pstate = 0x00020023, Sp = 0x0002001F, SpEl0 = 0x00020020,
        SpEl1 = 0x00020021, SctlrEl1 = 0x00040002, CpacrEl1 = 0x00040004, Ttbr0El1 = 0x00040005,
        Ttbr1El1 = 0x00040006, TcrEl1 = 0x00040007, EsrEl1 = 0x00040008, FarEl1 = 0x00040009, MairEl1 = 0x0004000B,
        VbarEl1 = 0x0004000C, TpidrEl1 = 0x0004000E, SpsrEl1 = 0x00040014, ElrEl1 = 0x00040015,
        CntkctlEl1 = 0x00058008, CntvCtlEl0 = 0x0005800E, CntvCvalEl0 = 0x0005800F, GicrBaseGpa = 0x00063000,
        InternalActivityState = 0x00000004;

    [DllImport(Whp)] public static extern int WHvGetCapability(uint code, void* buffer, uint size, uint* written);
    [DllImport(Whp)] public static extern int WHvCreatePartition(nint* partition);
    [DllImport(Whp)] public static extern int WHvSetupPartition(nint partition);
    [DllImport(Whp)] public static extern int WHvDeletePartition(nint partition);
    [DllImport(Whp)] public static extern int WHvSetPartitionProperty(nint partition, uint code, void* buffer, uint size);
    [DllImport(Whp)] public static extern int WHvMapGpaRange(nint partition, void* source, ulong gpa, ulong size, uint flags);
    [DllImport(Whp)] public static extern int WHvUnmapGpaRange(nint partition, ulong gpa, ulong size);
    [DllImport(Whp)] public static extern int WHvCreateVirtualProcessor(nint partition, uint vp, uint flags);
    [DllImport(Whp)] public static extern int WHvDeleteVirtualProcessor(nint partition, uint vp);
    [DllImport(Whp)] public static extern int WHvRunVirtualProcessor(nint partition, uint vp, void* exit, uint size);
    [DllImport(Whp)] public static extern int WHvCancelRunVirtualProcessor(nint partition, uint vp, uint flags);
    [DllImport(Whp)] public static extern int WHvSetVirtualProcessorRegisters(nint partition, uint vp, uint* names, uint count, void* values);
    [DllImport(Whp)] public static extern int WHvGetVirtualProcessorRegisters(nint partition, uint vp, uint* names, uint count, void* values);

    public const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    public const uint PageReadWrite = 0x04, PageExecuteReadWrite = 0x40;

    [DllImport("kernel32.dll")] public static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll")] public static extern int VirtualFree(void* address, nuint size, uint type);
    [DllImport("kernel32.dll")] public static extern int FlushInstructionCache(nint process, void* address, nuint size);
    [DllImport("kernel32.dll")] public static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")] public static extern nuint SetThreadAffinityMask(nint thread, nuint mask);

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new WhpException(what, hr);
    }
}

internal sealed class WhpException(string what, int hr) : Exception($"{what} failed: 0x{hr:x8}")
{
    public int HResult2 { get; } = hr;
}
