// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;
using System.Text;

namespace Rulidot.GuestCpu;

// What is macOS's own in the engine on an arm64 host (Apple silicon): memory for generated code, whether the process
// may have any, the instruction cache, the CPU's extensions and the end of a thread's stack.
//
// No memory there is writable and executable at once. Apple's way for a JIT is MAP_JIT: such memory is executable or
// writable for a thread as a whole, and pthread_jit_write_protect_np changes which. That is no way for code in C#:
// the runtime's own code is in such memory too, so a thread that made it writable could not return to its caller.
// So the code cache is the same memory at two addresses, one that is written (read and write) and one that is run
// (read and execute). Nothing is switched for a block or a link, and no thread of the process is in the way of
// another. The engine's addresses are all of the second kind, and Writable gives the first.
public sealed unsafe partial class CpuEngine
{
    /// <summary>What to add to an address in the code cache to write there: 0 but on macOS.</summary>
    private readonly nint _toWritable;

    /// <summary>Where to write what generated code has at this address (<see cref="Arm64Asm.ToWritable"/>).</summary>
    internal T* Writable<T>(T* code) where T : unmanaged => (T*)((byte*)code + _toWritable);

    /// <summary>
    /// Whether macOS lets this process run code from memory that it wrote and no one signed, other than MAP_JIT's.
    /// It does unless it holds the process to its signatures: that is so with a hardened runtime (codesign
    /// --options runtime) without the entitlement com.apple.security.cs.allow-unsigned-executable-memory. The
    /// dotnet executable is such a program, so what is started as <c>dotnet app.dll</c> has no code of the engine's
    /// own; an application's own executable, as the SDK makes it, is not. It is asked and not tried, since mapping
    /// the memory succeeds either way, and running code from it ends the process where it is not allowed.
    /// </summary>
    internal static bool MacOSRunsUnsignedCode { get; } = OperatingSystem.IsMacOS() && !IsHeldToSignatures();

    /// <summary>Whether that is why this process has no code of the instruction set, which it could have on macOS otherwise.</summary>
    internal static bool MacOSForbids(Architecture host)
        => OperatingSystem.IsMacOS() && host == Architecture.Arm64 && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && !MacOSRunsUnsignedCode;

    private static bool IsHeldToSignatures()
    {
        const uint CS_OPS_STATUS = 0, CS_ENFORCEMENT = 0x1000;
        uint status = 0;
        try
        {
            return csops(Environment.ProcessId, CS_OPS_STATUS, &status, sizeof(uint)) != 0 || (status & CS_ENFORCEMENT) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            return true; // (not known: then blocks are made as CIL, which the runtime may have in any process)
        }
    }

    /// <summary>Memory for generated code: where it is run, and what to add to that to write it.</summary>
    private static byte* MapCodeMacOS(nuint size, out nint toWritable)
    {
        const int PROT_READ = 1, PROT_EXEC = 4, VM_FLAGS_ANYWHERE = 1, VM_INHERIT_NONE = 2;
        nint writable = MapMemoryMacOS(size, shared: true);
        // (a child process has no use for either: a fork would otherwise have to keep the two the same for it)
        _ = minherit(writable, size, VM_INHERIT_NONE);
        ulong run = 0;
        uint self = mach_task_self();
        int error = mach_vm_remap(self, &run, size, 0, VM_FLAGS_ANYWHERE, self, (ulong)writable, 0, out _, out _, VM_INHERIT_NONE);
        if (error != 0)
        {
            munmap(writable, size);
            throw new OutOfMemoryException($"mach_vm_remap of {size} bytes for generated code failed ({error})");
        }
        if (mprotect((nint)run, size, PROT_READ | PROT_EXEC) != 0)
        {
            error = Marshal.GetLastPInvokeError();
            munmap((nint)run, size);
            munmap(writable, size);
            throw new InvalidOperationException($"mprotect of {size} bytes for generated code failed ({error})");
        }
        toWritable = writable - (nint)run;
        return (byte*)run;
    }

    /// <summary>Memory that reads as zero, and is there once it is touched.</summary>
    private static nint MapMemoryMacOS(nuint size, bool shared = false)
    {
        const int PROT_READ = 1, PROT_WRITE = 2, MAP_SHARED = 1, MAP_PRIVATE = 2, MAP_ANON = 0x1000;
        nint p = mmap(0, size, PROT_READ | PROT_WRITE, (shared ? MAP_SHARED : MAP_PRIVATE) | MAP_ANON, -1, 0);
        if (p == -1) throw new OutOfMemoryException($"mmap of {size} bytes failed ({Marshal.GetLastPInvokeError()})");
        return p;
    }

    /// <summary>Whether the CPU has an extension, by its name in hw.optional.arm (FEAT_AES and so on).</summary>
    internal static bool MacOSHas(string feature)
    {
        int value = 0;
        nuint size = sizeof(int);
        fixed (byte* name = Encoding.ASCII.GetBytes($"hw.optional.arm.{feature}\0"))
            return sysctlbyname(name, &value, &size, null, 0) == 0 && value != 0;
    }

    /// <summary>The lowest address of this thread's stack.</summary>
    private static nuint StackEndMacOS()
    {
        nint self = pthread_self();
        return (nuint)pthread_get_stackaddr_np(self) - pthread_get_stacksize_np(self); // (the first is the stack's highest address)
    }

    [LibraryImport("libc")]
    private static partial int csops(int pid, uint operation, void* result, nuint size);

    [LibraryImport("libc")]
    private static partial uint mach_task_self();

    [LibraryImport("libc")]
    private static partial int mach_vm_remap(uint task, ulong* address, ulong size, ulong mask, int flags, uint sourceTask, ulong source, int copy,
        out int protection, out int mostProtection, uint inheritance);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(nint address, nuint size, int protection);

    [LibraryImport("libc")]
    private static partial int minherit(nint address, nuint size, int inheritance);

    [LibraryImport("libc")]
    private static partial void sys_icache_invalidate(void* start, nuint size);

    [LibraryImport("libc")]
    private static partial int sysctlbyname(byte* name, void* value, nuint* size, void* newValue, nuint newSize);

    [LibraryImport("libc")]
    private static partial nint pthread_self();

    [LibraryImport("libc")]
    private static partial nint pthread_get_stackaddr_np(nint thread);

    [LibraryImport("libc")]
    private static partial nuint pthread_get_stacksize_np(nint thread);
}
