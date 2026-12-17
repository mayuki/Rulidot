// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Rulidot.GuestCpu;

/// <summary>
/// One process of the host's in which the guest's x86-64 code runs unchanged, for one address space of the guest
/// (docs/x64-native.md; the process's own code is x64/stub.c, whose image is <see cref="X64StubImage"/>). Its pages
/// are the guest's at the guest's addresses, mapped from the kernel's memory, which is a file in memory that this
/// process has too (the host makes it so with RULIDOT_X64_NATIVE=1). What ends a stretch of the guest's code is a
/// signal there, whose frame (the registers, the processor's whole state) is in memory that both processes map, the
/// control block's: it is read and written where it is, and the stub goes on when it is told to.
/// </summary>
/// <remarks>
/// Linux on x64 only. The stub needs Syscall User Dispatch (Linux 5.11), by which every system call of the guest's
/// code is a SIGSYS of its own and not one of the host's.
/// </remarks>
internal sealed unsafe class X64Stub : IDisposable
{
    /// <summary>The part of an address space that the stub has for itself (x64/stub.c): the guest's loader keeps the guest out of it.</summary>
    public const ulong RangeBase = 0x7E00_0000_0000, RangeSize = 0x100_0000;
    /// <summary>The guest's addresses end here, as x86-64's user addresses do (four levels of tables, and not the last page below 2^47).</summary>
    public const ulong AddressEnd = (1UL << 47) - 4096;
    private const ulong ControlAddress = RangeBase + 0x40_0000;
    private const int ControlSize = 0x40000, OpsOffset = 0x1000, OpsMost = 1920, OpSize = 32;

    // The control block (x64/stub.c, struct control)
    private const int CToCpu = 0, CToStub = 4, CCpuSleeps = 8, CStubSleeps = 12, CEvent = 16, CCode = 20, CAddr = 24, CUc = 32,
        CFsBase = 40, CGsBase = 48, CCommand = 56, CCount = 60, CResult = 64, CFailed = 72, CSpinUs = 76, CPid = 80, CFlags = 84;
    public const int EventFailed = 0xFFFF, EventSetup = 0xFFFE;
    private const int CommandRun = 1, CommandExit = 2;
    public const int OpMap = 1, OpUnmap = 2, OpProtect = 3;
    public const int ProtRead = 1, ProtWrite = 2, ProtExec = 4;
    public const int SigIll = 4, SigTrap = 5, SigBus = 7, SigFpe = 8, SigKick = 10, SigSegv = 11, SigSys = 31;

    private readonly byte* _control;
    private uint _seen;
    private int _ops;

    /// <summary>The process.</summary>
    public readonly int Pid;

    /// <summary>The address space of the guest's whose pages it has (its root table), or <see cref="ulong.MaxValue"/>: none yet.</summary>
    public ulong Space = ulong.MaxValue;
    /// <summary>When it was used last, for which goes first when the pool is full.</summary>
    public long Used;
    /// <summary>The task whose FP state is in the frame (<see cref="X64Machine"/>'s number of it), or 0.</summary>
    public uint Task;

    /// <summary>
    /// The guest's pages that are mapped here, by their page number: where in the kernel's memory, and how
    /// (offset | protection).
    /// </summary>
    public readonly Dictionary<ulong, ulong> Mapped = [];
    /// <summary>Mappings made since everything went, a bound of how many the process has (vm.max_map_count is 65,530).</summary>
    public int Mappings;

    private X64Stub(int pid, byte* control)
    {
        Pid = pid;
        _control = control;
    }

    /// <summary>An address of the stub's control block (its frames are there), in this process.</summary>
    public byte* Local(ulong stubAddress) => _control + (long)(stubAddress - ControlAddress);

    /// <summary>The frame of the signal that the stub waits in: its ucontext, in this process.</summary>
    public byte* Context => _control + (long)(*(ulong*)(_control + CUc) - ControlAddress);

    /// <summary>The signal of the last event, or <see cref="EventFailed"/>, <see cref="EventSetup"/>.</summary>
    public int Event => *(int*)(_control + CEvent);
    public int Code => *(int*)(_control + CCode);
    public ulong Address => *(ulong*)(_control + CAddr);
    public long Result => *(long*)(_control + CResult);
    public int Failed => *(int*)(_control + CFailed);
    public ref ulong FsBase => ref *(ulong*)(_control + CFsBase);
    public ref ulong GsBase => ref *(ulong*)(_control + CGsBase);
    /// <summary>The time-stamp counter's ticks that the stub spent in operations (diagnostics).</summary>
    public ulong OperationTicks => *(ulong*)(_control + 96);

    /// <summary>How many operations wait for the next <see cref="Run"/>.</summary>
    public int Pending => _ops;

    // ---- the process ----

    private static readonly Lock s_spawn = new();
    private static int s_image = -1;

    /// <summary>
    /// A new stub, ready: it has mapped its control block, given up everything outside its range, and waits in the
    /// frame of its first signal, whose processor state is a new process's (the guest's to begin with).
    /// </summary>
    /// <param name="memory">The descriptor of the kernel's memory in this process.</param>
    /// <param name="spinMicroseconds">How long the stub spins for the next command before it sleeps.</param>
    public static X64Stub Start(int memory, int spinMicroseconds)
    {
        int control = Native.memfd_create("rulidot-x64-control", 0);
        if (control < 0) throw new InvalidOperationException($"memfd_create: {Marshal.GetLastPInvokeError()}");
        byte* mapped = null;
        try
        {
            if (Native.ftruncate(control, ControlSize) != 0) throw new InvalidOperationException($"ftruncate: {Marshal.GetLastPInvokeError()}");
            mapped = (byte*)Native.mmap(0, ControlSize, ProtRead | ProtWrite, Native.MapShared, control, 0);
            if ((nint)mapped == -1) throw new InvalidOperationException($"mmap: {Marshal.GetLastPInvokeError()}");
            *(uint*)(mapped + CSpinUs) = (uint)spinMicroseconds;
            // (RULIDOT_X64_CPU=n: the stubs run on that CPU of the host's alone, to try)
            if (Environment.GetEnvironmentVariable("RULIDOT_X64_CPU") is { Length: > 0 } only) *(ulong*)(mapped + 112) = 1UL << int.Parse(only);
            int pid;
            lock (s_spawn)
            {
                if (s_image < 0)
                {
                    int image = Native.memfd_create("rulidot-x64-stub", Native.MfdCloexec);
                    ReadOnlySpan<byte> bytes = X64StubImage.Bytes;
                    fixed (byte* b = bytes)
                        if (image < 0 || Native.write(image, b, (nuint)bytes.Length) != bytes.Length)
                            throw new InvalidOperationException($"the stub's image: {Marshal.GetLastPInvokeError()}");
                    s_image = image;
                }
                // (the kernel's memory to the stub: a descriptor that is not closed at exec, for as long as it takes)
                int given = Native.dup(memory);
                if (given < 0) throw new InvalidOperationException($"dup: {Marshal.GetLastPInvokeError()}");
                try
                {
                    pid = Spawn($"/proc/self/fd/{s_image}", ["x64stub", control.ToString(), given.ToString()]);
                }
                finally
                {
                    Native.close(given);
                }
            }
            var stub = new X64Stub(pid, mapped);
            // (it says it is ready by its first signal: SIGILL, of its own ud2)
            long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            while (Volatile.Read(ref *(uint*)(mapped + CToCpu)) == 0)
            {
                if (Stopwatch.GetTimestamp() > until)
                {
                    stub.Dispose();
                    throw new InvalidOperationException("the process for x86-64 code did not start");
                }
                Thread.Yield();
            }
            stub._seen = *(uint*)(mapped + CToCpu);
            if (stub.Event != SigIll)
            {
                long result = stub.Result;
                stub.Dispose();
                throw new InvalidOperationException(result == -22
                    ? "the host's kernel has no Syscall User Dispatch (Linux 5.11)"
                    : $"the process for x86-64 code could not be made ready: {result}");
            }
            mapped = null;
            return stub;
        }
        finally
        {
            Native.close(control);
            if (mapped != null) Native.munmap((nint)mapped, ControlSize);
        }
    }

    private static int Spawn(string path, string[] args)
    {
        var strings = new List<nint>();
        try
        {
            nint Utf8(string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s + "\0");
                nint p = Marshal.AllocHGlobal(b.Length);
                Marshal.Copy(b, 0, p, b.Length);
                strings.Add(p);
                return p;
            }
            nint* argv = stackalloc nint[args.Length + 1];
            for (int i = 0; i < args.Length; i++) argv[i] = Utf8(args[i]);
            argv[args.Length] = 0;
            nint* envp = stackalloc nint[1];
            envp[0] = 0;
            int error = Native.posix_spawn(out int pid, Utf8(path), 0, 0, argv, envp);
            if (error != 0) throw new InvalidOperationException($"posix_spawn: {error}");
            return pid;
        }
        finally
        {
            foreach (nint p in strings) Marshal.FreeHGlobal(p);
        }
    }

    public void Dispose()
    {
        if (_control == null) return;
        Native.kill(Pid, 9);
        Native.waitpid(Pid, null, 0);
        Native.munmap((nint)_control, ControlSize);
    }

    // ---- what the stub is to do ----

    /// <summary>An operation on the stub's mappings, made before the next <see cref="Run"/>.</summary>
    public void Operation(int kind, ulong address, ulong length, int protection = 0, ulong offset = 0)
    {
        if (_ops == OpsMost) throw new InvalidOperationException("too many operations for the stub at once");
        byte* op = _control + OpsOffset + _ops * OpSize;
        *(uint*)op = (uint)kind;
        *(uint*)(op + 4) = (uint)protection;
        *(ulong*)(op + 8) = address;
        *(ulong*)(op + 16) = length;
        *(ulong*)(op + 24) = offset;
        _ops++;
    }

    /// <summary>Whether so many operations more fit before the next <see cref="Run"/>.</summary>
    public bool HasRoom(int count) => _ops + count <= OpsMost;

    /// <summary>Every page of the guest's goes from the stub (and nothing of its own).</summary>
    public void UnmapAll()
    {
        Operation(OpUnmap, 0, RangeBase);
        Operation(OpUnmap, RangeBase + RangeSize, AddressEnd - (RangeBase + RangeSize));
        Mapped.Clear();
        Mappings = 0;
    }

    /// <summary>The operations, and the guest's code goes on with the registers of the frame.</summary>
    public void Run() => Command(CommandRun);

    private void Command(int command)
    {
        *(uint*)(_control + CCommand) = (uint)command;
        *(uint*)(_control + CCount) = (uint)_ops;
        _ops = 0;
        Interlocked.Increment(ref *(uint*)(_control + CToStub));
        if (Volatile.Read(ref *(int*)(_control + CStubSleeps)) != 0) Native.Futex((uint*)(_control + CToStub), Native.FutexWake, 1, null);
    }

    /// <summary>
    /// Waits for the stub's next event: spinning first for <paramref name="spinTicks"/>, then asleep. Where an
    /// interrupt waits (<paramref name="interrupt"/>), or the time is up (<paramref name="deadline"/>, of the
    /// Stopwatch), the stub is kicked, once: its next event is then that one, or another that came first.
    /// </summary>
    public void Wait(long deadline, uint* interrupt, long spinTicks)
    {
        uint* word = (uint*)(_control + CToCpu);
        // (the event mostly comes within a few microseconds: looked for at once, the clock only now and then)
        for (int i = 0; i < 256; i++)
        {
            if (Volatile.Read(ref *word) != _seen) { _seen = Volatile.Read(ref *word); return; }
            if (System.Runtime.Intrinsics.X86.X86Base.IsSupported) System.Runtime.Intrinsics.X86.X86Base.Pause();
        }
        long* timeout = stackalloc long[2];
        bool kicked = false;
        long start = Stopwatch.GetTimestamp();
        while (Volatile.Read(ref *word) == _seen)
        {
            long now = Stopwatch.GetTimestamp();
            if (!kicked && (now >= deadline || (interrupt != null && Volatile.Read(ref *interrupt) != 0)))
            {
                Native.tgkill(Pid, Pid, SigKick);
                kicked = true;
            }
            if (now - start < spinTicks)
            {
                for (int i = 0; i < 64 && Volatile.Read(ref *word) == _seen; i++)
                    if (System.Runtime.Intrinsics.X86.X86Base.IsSupported) System.Runtime.Intrinsics.X86.X86Base.Pause();
                continue;
            }
            // Asleep: until the event, or the end of the slice, or a while (an interrupt is looked for then)
            long left = kicked ? Stopwatch.Frequency / 100 : Math.Min(deadline - now, Stopwatch.Frequency / 1000);
            if (left <= 0) continue;
            long ns = (long)(left * (1e9 / Stopwatch.Frequency));
            Volatile.Write(ref *(int*)(_control + CCpuSleeps), 1);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref *word) == _seen)
            {
                timeout[0] = ns / 1_000_000_000;
                timeout[1] = ns % 1_000_000_000;
                Native.Futex(word, Native.FutexWait, _seen, timeout);
            }
            Volatile.Write(ref *(int*)(_control + CCpuSleeps), 0);
            if (!kicked && Native.kill(Pid, 0) != 0) throw new InvalidOperationException($"the process for x86-64 code ({Pid}) is gone");
        }
        _seen = Volatile.Read(ref *word);
    }

    private static class Native
    {
        public const int MapShared = 1;
        public const uint MfdCloexec = 1;
        public const int FutexWait = 0, FutexWake = 1;
        private const long SysFutex = 202, SysTgkill = 234;

        [DllImport("libc", SetLastError = true)]
        public static extern int memfd_create(string name, uint flags);

        [DllImport("libc", SetLastError = true)]
        public static extern int ftruncate(int fd, long length);

        [DllImport("libc", SetLastError = true)]
        public static extern nint mmap(nint address, nuint length, int protection, int flags, int fd, long offset);

        [DllImport("libc", SetLastError = true)]
        public static extern int munmap(nint address, nuint length);

        [DllImport("libc", SetLastError = true)]
        public static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern int dup(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern nint write(int fd, byte* buffer, nuint count);

        [DllImport("libc")]
        public static extern int posix_spawn(out int pid, nint path, nint fileActions, nint attributes, nint* argv, nint* envp);

        [DllImport("libc", SetLastError = true)]
        public static extern int kill(int pid, int signal);

        [DllImport("libc", SetLastError = true)]
        public static extern int waitpid(int pid, int* status, int options);

        [DllImport("libc", SetLastError = true)]
        private static extern long syscall(long number, long a, long b, long c, long d, long e, long f);

        public static long Futex(uint* word, int op, uint value, long* timeout) => syscall(SysFutex, (long)word, op, value, (long)timeout, 0, 0);

        public static long tgkill(int tgid, int tid, int signal) => syscall(SysTgkill, tgid, tid, signal, 0, 0, 0);
    }
}
