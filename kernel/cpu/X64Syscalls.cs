// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Buffers.Binary;
using System.Text;

namespace Rulidot.GuestCpu;

/// <summary>
/// The system calls of the guest's x86-64 code, as the kernel's own (arm64's, which the kernel's ABI is): the number,
/// the arguments in the registers the kernel reads them from, and where x86-64's differ from arm64's in what they mean
/// (flags, structures, calls that arm64 has only in a newer form), what they are made into before the kernel has them
/// and what is made of their result afterwards (docs/x64-native.md). A few the kernel's CPU answers itself
/// (arch_prctl). Of the rest, those of the same name are the same call (X64Syscalls.g.cs).
/// </summary>
/// <remarks>
/// Each call is made of the x86-64 registers, which stay in their homes in struct kw_regs while the kernel runs it
/// (<see cref="X64Machine"/>): x0 to x5 and x8 are what the kernel reads, and <see cref="X64Machine.SlotCall"/> keeps
/// what the call was for the way back (its x86-64 number and, in its upper half, what was made of it).
/// </remarks>
internal static unsafe partial class X64Syscalls
{
    // The kernel's numbers (arm64's)
    private const int KDup3 = 24, KFcntl = 25, KInotifyInit1 = 26, KEventfd2 = 19, KEpollCreate1 = 20, KEpollCtl = 21, KEpollPwait = 22,
        KMknodat = 33, KMkdirat = 34, KUnlinkat = 35, KSymlinkat = 36, KLinkat = 37, KRenameat = 38, KFaccessat = 48, KFchmodat = 53,
        KFchownat = 54, KOpenat = 56, KPipe2 = 59, KPselect6 = 72, KPpoll = 73, KSignalfd4 = 74, KReadlinkat = 78, KNewfstatat = 79,
        KFstat = 80, KUtimensat = 88, KExit = 93, KSetitimer = 103, KClockGettime = 113, KTkill = 130, KRtSigreturn = 139,
        KGetpgid = 155, KUname = 160, KGettid = 178, KBrk = 214, KClone = 220, KMmap = 222, KOpenat2 = 437, KEpollPwait2 = 441,
        KRestartSyscall = 128;

    // The x86-64 numbers that are more than another number
    private const int XOpen = 2, XStat = 4, XFstat = 5, XLstat = 6, XPoll = 7, XMmap = 9, XBrk = 12, XRtSigreturn = 15, XAccess = 21,
        XPipe = 22, XSelect = 23, XDup2 = 33, XPause = 34, XAlarm = 37, XClone = 56, XFork = 57, XVfork = 58, XFcntl = 72,
        XGetdents = 78, XRename = 82, XMkdir = 83, XRmdir = 84, XCreat = 85, XLink = 86, XUnlink = 87, XSymlink = 88,
        XReadlink = 89, XChmod = 90, XChown = 92, XLchown = 94, XGetpgrp = 111, XUtime = 132, XMknod = 133, XUname = 63,
        XArchPrctl = 158, XTime = 201, XEpollCreate = 213, XEpollWait = 232, XEpollCtl = 233, XUtimes = 235, XInotifyInit = 253,
        XOpenat = 257, XFutimesat = 261, XNewfstatat = 262, XEpollPwait = 281, XSignalfd = 282, XEventfd = 284, XOpenat2 = 437,
        XEpollPwait2 = 441, XRestartSyscall = 219, XClone3 = 435;

    /// <summary>The x86-64 number of restart_syscall: what a call that the kernel restarts so (x8) is again.</summary>
    public const int RestartSyscall = XRestartSyscall;
    /// <summary>The kernel's number of restart_syscall.</summary>
    public const int KernelRestartSyscall = KRestartSyscall;

    // What is made of a call, in the upper half of SlotCall
    private const ulong MadeStat = 1, MadeEpollWait = 2, MadeUname = 3, MadeDup2Same = 4, MadeAlarm = 5, MadeTime = 6,
        MadeFcntlGetfl = 7, MadeSelect = 8, MadeOpen = 9, MadeBrk = 10, MadeRaise = 11;

    private const long AtFdcwd = -100;
    private const int AtSymlinkNofollow = 0x100, AtRemovedir = 0x200;
    private const long Enosys = -38, Einval = -22, Efault = -14, Enomem = -12, Eperm = -1;

    // The x86-64 bits of open's flags that arm64 has elsewhere: O_DIRECT, O_LARGEFILE, O_DIRECTORY, O_NOFOLLOW
    private const long XODirect = 0x4000, XOLargefile = 0x8000, XODirectory = 0x10000, XONofollow = 0x20000;
    private const long KODirectory = 0x4000, KONofollow = 0x8000, KODirect = 0x10000, KOLargefile = 0x20000;
    private const long OCreat = 0x40, OWronly = 1, OTrunc = 0x200;

    public static string NameOf(long number) => (ulong)number < (ulong)Names.Length && Names[number] is { Length: > 0 } name ? name : $"#{number}";

    private static long ToKernelFlags(long x)
    {
        long k = x & ~(XODirect | XOLargefile | XODirectory | XONofollow);
        if ((x & XODirect) != 0) k |= KODirect;
        if ((x & XOLargefile) != 0) k |= KOLargefile;
        if ((x & XODirectory) != 0) k |= KODirectory;
        if ((x & XONofollow) != 0) k |= KONofollow;
        return k;
    }

    private static long FromKernelFlags(long k)
    {
        long x = k & ~(KODirect | KOLargefile | KODirectory | KONofollow);
        if ((k & KODirect) != 0) x |= XODirect;
        if ((k & KOLargefile) != 0) x |= XOLargefile;
        if ((k & KODirectory) != 0) x |= XODirectory;
        if ((k & KONofollow) != 0) x |= XONofollow;
        return x;
    }

    /// <summary>
    /// A system call of the guest's: rax its number, the arguments in rdi, rsi, rdx, r10, r8, r9. True: it is the
    /// kernel's now (x8, x0 to x5 and <see cref="X64Machine.SlotCall"/> set); false: it was answered here, and
    /// <paramref name="result"/> is rax.
    /// </summary>
    public static bool Enter(X64Machine m, ulong* regs, out long result)
    {
        long nr = (long)X64Machine.Home(regs, X64Machine.Rax);
        long a0 = (long)X64Machine.Home(regs, X64Machine.Rdi), a1 = (long)X64Machine.Home(regs, X64Machine.Rsi),
            a2 = (long)X64Machine.Home(regs, X64Machine.Rdx), a3 = (long)X64Machine.Home(regs, X64Machine.R10),
            a4 = (long)X64Machine.Home(regs, X64Machine.R8), a5 = (long)X64Machine.Home(regs, X64Machine.R9);
        ulong made = 0;
        int k;
        result = 0;
        switch (nr)
        {
            // ---- answered here ----
            case XArchPrctl:
                result = m.ArchPrctl(regs, a0, (ulong)a1);
                return false;
            case XRtSigreturn:
                return m.SignalReturn(regs, out result);

            // ---- the old forms, as the *at calls and the others that arm64 has ----
            case XOpen:
                k = KOpenat; (a0, a1, a2, a3) = (AtFdcwd, a0, ToKernelFlags(a1), a2); made = MadeOpen; break;
            case XCreat:
                k = KOpenat; (a0, a1, a2, a3) = (AtFdcwd, a0, OCreat | OWronly | OTrunc, a1); break;
            case XOpenat:
                k = KOpenat; a2 = ToKernelFlags(a2); break;
            case XOpenat2:
            {
                // struct open_how { u64 flags; u64 mode; u64 resolve; }: a copy with the flags made arm64's
                if (a3 < 24 || !m.Read((ulong)a2, out ulong how0) || !m.Read((ulong)a2 + 8, out ulong how1) || !m.Read((ulong)a2 + 16, out ulong how2))
                {
                    result = a3 < 24 ? Einval : Efault;
                    return false;
                }
                ulong copy = m.Scratch(regs, 24);
                if (!m.Write(copy, (ulong)ToKernelFlags((long)how0)) || !m.Write(copy + 8, how1) || !m.Write(copy + 16, how2)) { result = m.ScratchMissing(regs); return false; }
                k = KOpenat2; (a2, a3) = ((long)copy, 24); break;
            }
            case XStat:
                k = KNewfstatat; (a0, a1, a2, a3) = (AtFdcwd, a0, a1, 0); made = MadeStat; break;
            case XLstat:
                k = KNewfstatat; (a0, a1, a2, a3) = (AtFdcwd, a0, a1, AtSymlinkNofollow); made = MadeStat; break;
            case XFstat:
                k = KFstat; made = MadeStat; break;
            case XNewfstatat:
                k = KNewfstatat; made = MadeStat; break;
            case XAccess:
                k = KFaccessat; (a0, a1, a2) = (AtFdcwd, a0, a1); break;
            case XMkdir:
                k = KMkdirat; (a0, a1, a2) = (AtFdcwd, a0, a1); break;
            case XRmdir:
                k = KUnlinkat; (a0, a1, a2) = (AtFdcwd, a0, AtRemovedir); break;
            case XUnlink:
                k = KUnlinkat; (a0, a1, a2) = (AtFdcwd, a0, 0); break;
            case XRename:
                k = KRenameat; (a0, a1, a2, a3) = (AtFdcwd, a0, AtFdcwd, a1); break;
            case XLink:
                k = KLinkat; (a0, a1, a2, a3, a4) = (AtFdcwd, a0, AtFdcwd, a1, 0); break;
            case XSymlink:
                k = KSymlinkat; (a1, a2) = (AtFdcwd, a1); break;
            case XReadlink:
                k = KReadlinkat; (a0, a1, a2, a3) = (AtFdcwd, a0, a1, a2); break;
            case XChmod:
                k = KFchmodat; (a0, a1, a2) = (AtFdcwd, a0, a1); break;
            case XChown:
                k = KFchownat; (a0, a1, a2, a3, a4) = (AtFdcwd, a0, a1, a2, 0); break;
            case XLchown:
                k = KFchownat; (a0, a1, a2, a3, a4) = (AtFdcwd, a0, a1, a2, AtSymlinkNofollow); break;
            case XMknod:
                k = KMknodat; (a0, a1, a2, a3) = (AtFdcwd, a0, a1, a2); break;
            case XPipe:
                k = KPipe2; a1 = 0; break;
            case XDup2:
                // dup3 refuses the same descriptor twice, which dup2 gives back if it is open
                if (a0 == a1) { k = KFcntl; (a1, a2) = (1 /* F_GETFD */, 0); made = MadeDup2Same; }
                else { k = KDup3; a2 = 0; }
                break;
            case XFork:
                k = KClone; (a0, a1, a2, a3, a4) = (17 /* SIGCHLD */, 0, 0, 0, 0); break;
            case XVfork:
                k = KClone; (a0, a1, a2, a3, a4) = (0x4000 | 0x100 | 17 /* CLONE_VFORK | CLONE_VM | SIGCHLD */, 0, 0, 0, 0); break;
            case XClone:
                // x86-64: flags, stack, parent's tid, child's tid, tls; arm64: flags, stack, parent's tid, tls, child's tid
                k = KClone; (a3, a4) = (a4, a3); break;
            case XGetpgrp:
                k = KGetpgid; a0 = 0; break;
            case XEpollCreate:
                if (a0 <= 0) { result = Einval; return false; }
                k = KEpollCreate1; a0 = 0; break;
            case XInotifyInit:
                k = KInotifyInit1; a0 = 0; break;
            case XEventfd:
                k = KEventfd2; a1 = 0; break;
            case XSignalfd:
                k = KSignalfd4; a3 = 0; break;
            case XPause:
                k = KPpoll; (a0, a1, a2, a3, a4) = (0, 0, 0, 0, 0); break;
            case XPoll:
            {
                // ppoll with a timespec of the milliseconds, or none
                long timeout = 0;
                if (a2 >= 0)
                {
                    ulong ts = m.Scratch(regs, 16);
                    if (!m.Write(ts, (ulong)(a2 / 1000)) || !m.Write(ts + 8, (ulong)(a2 % 1000 * 1_000_000))) { result = m.ScratchMissing(regs); return false; }
                    timeout = (long)ts;
                }
                k = KPpoll; (a2, a3, a4) = (timeout, 0, 0); break;
            }
            case XSelect:
            {
                // pselect6 with a timespec of the timeval, which select gives back what is left of
                long timeout = 0;
                if (a4 != 0)
                {
                    if (!m.Read((ulong)a4, out ulong sec) || !m.Read((ulong)a4 + 8, out ulong usec)) { result = Efault; return false; }
                    ulong ts = m.Scratch(regs, 16);
                    if (!m.Write(ts, sec) || !m.Write(ts + 8, usec * 1000)) { result = m.ScratchMissing(regs); return false; }
                    timeout = (long)ts;
                }
                k = KPselect6; (a4, a5) = (timeout, 0); made = MadeSelect; break;
            }
            case XAlarm:
            {
                // setitimer(ITIMER_REAL), and what was left of the old one, in seconds rounded up
                ulong timers = m.Scratch(regs, 64);
                if (!m.Write(timers, 0UL) || !m.Write(timers + 8, 0UL) || !m.Write(timers + 16, (ulong)(uint)a0) || !m.Write(timers + 24, 0UL)) { result = m.ScratchMissing(regs); return false; }
                k = KSetitimer; (a0, a1, a2) = (0, (long)timers, (long)timers + 32); made = MadeAlarm; break;
            }
            case XTime:
            {
                ulong ts = m.Scratch(regs, 16);
                k = KClockGettime; (a0, a1) = (0, (long)ts); made = MadeTime; break;
            }
            case XUtime:
            case XUtimes:
            case XFutimesat:
            {
                // utimensat with a timespec[2] of the utimbuf or the timeval[2], or none
                long dir = nr == XFutimesat ? a0 : AtFdcwd, path = nr == XFutimesat ? a1 : a0, times = nr == XFutimesat ? a2 : a1;
                long converted = 0;
                if (times != 0)
                {
                    ulong ts = m.Scratch(regs, 32);
                    for (int i = 0; i < 2; i++)
                    {
                        ulong sec, frac = 0;
                        bool ok = nr == XUtime ? m.Read((ulong)times + (ulong)i * 8, out sec)
                            : m.Read((ulong)times + (ulong)i * 16, out sec) && m.Read((ulong)times + (ulong)i * 16 + 8, out frac);
                        if (!ok) { result = Efault; return false; }
                        if (!m.Write(ts + (ulong)i * 16, sec) || !m.Write(ts + (ulong)i * 16 + 8, frac * 1000)) { result = m.ScratchMissing(regs); return false; }
                    }
                    converted = (long)ts;
                }
                k = KUtimensat; (a0, a1, a2, a3) = (dir, path, converted, 0); break;
            }
            case XFcntl:
                k = KFcntl;
                if (a1 == 4 /* F_SETFL */) a2 = ToKernelFlags(a2);
                else if (a1 == 3 /* F_GETFL */) made = MadeFcntlGetfl;
                break;
            case XGetdents:
                result = Enosys;
                return false;
            case XUname:
                k = KUname; made = MadeUname; break;
            case XBrk:
                k = KBrk; made = MadeBrk; break;
            case XMmap:
                // MAP_32BIT: below 2 GiB, which is no more than a hint here
                k = KMmap;
                if ((a3 & 0x40) != 0)
                {
                    a3 &= ~0x40L;
                    if (a0 == 0) a0 = 0x4000_0000;
                }
                break;

            // ---- epoll: struct epoll_event is packed on x86-64 (12 bytes), and arm64's has 16 ----
            case XEpollCtl:
            {
                long eventAt = 0;
                if (a3 != 0)
                {
                    if (!m.Read((ulong)a3, out uint events) || !m.Read((ulong)a3 + 4, out ulong data)) { result = Efault; return false; }
                    ulong e = m.Scratch(regs, 16);
                    if (!m.Write(e, events) || !m.Write(e + 8, data)) { result = m.ScratchMissing(regs); return false; }
                    eventAt = (long)e;
                }
                k = KEpollCtl; a3 = eventAt; break;
            }
            case XEpollWait:
            case XEpollPwait:
            case XEpollPwait2:
            {
                if (a2 <= 0 || a2 > 65536) { result = Einval; return false; }
                ulong events = m.Scratch(regs, (ulong)a2 * 16);
                if (nr == XEpollWait) { k = KEpollPwait; (a4, a5) = (0, 8); }
                else k = nr == XEpollPwait ? KEpollPwait : KEpollPwait2;
                a1 = (long)events;
                made = MadeEpollWait;
                break;
            }

            default:
                if ((ulong)nr >= (ulong)ToKernel.Length || ToKernel[(int)nr] < 0)
                {
                    m.Unknown(nr);
                    result = Enosys;
                    return false;
                }
                k = ToKernel[(int)nr];
                break;
        }
        regs[8] = (ulong)k;
        regs[0] = (ulong)a0; regs[1] = (ulong)a1; regs[2] = (ulong)a2; regs[3] = (ulong)a3; regs[4] = (ulong)a4; regs[5] = (ulong)a5;
        regs[X64Machine.SlotCall] = (ulong)nr | made << 32;
        return true;
    }

    /// <summary>Whether a call that made a task (clone, clone3) gave it a stack of its own, which the kernel's sp of the child is.</summary>
    public static bool HadStack(X64Machine m, ulong* regs, ulong call)
    {
        long nr = (long)(uint)call;
        if (nr == XClone) return X64Machine.Home(regs, X64Machine.Rsi) != 0;
        if (nr == XClone3) return m.Read(X64Machine.Home(regs, X64Machine.Rdi) + 40, out ulong stack) && stack != 0;
        return false;
    }

    /// <summary>The kernel has made the call (its result in x0): what x86-64 has of it, in rax.</summary>
    public static long Exit(X64Machine m, ulong* regs)
    {
        ulong call = regs[X64Machine.SlotCall];
        long nr = (long)(uint)call, r = (long)regs[0];
        long a0 = (long)X64Machine.Home(regs, X64Machine.Rdi), a1 = (long)X64Machine.Home(regs, X64Machine.Rsi),
            a2 = (long)X64Machine.Home(regs, X64Machine.Rdx), a4 = (long)X64Machine.Home(regs, X64Machine.R8);
        switch (call >> 32)
        {
            case MadeStat when r == 0:
                ConvertStat(m, (ulong)(nr is XStat or XLstat or XFstat ? a1 : a2));
                break;
            case MadeEpollWait when r > 0:
            {
                // (16 bytes each in the scratch, 12 in the guest's array)
                ulong from = m.Scratch(regs, (ulong)a2 * 16), to = (ulong)a1;
                for (long i = 0; i < r; i++)
                {
                    if (!m.Read(from + (ulong)i * 16, out uint events) || !m.Read(from + (ulong)i * 16 + 8, out ulong data)
                        || !m.Write(to + (ulong)i * 12, events) || !m.Write(to + (ulong)i * 12 + 4, data))
                        return Efault;
                }
                break;
            }
            case MadeUname when r == 0:
                m.WriteBytes((ulong)a0 + 4 * 65, "x86_64\0"u8);
                break;
            case MadeDup2Same:
                return r < 0 ? r : a0;
            case MadeFcntlGetfl when r >= 0:
                return FromKernelFlags(r);
            case MadeAlarm when r == 0:
            {
                ulong old = m.Scratch(regs, 64) + 32;
                if (m.Read(old + 16, out ulong sec) && m.Read(old + 24, out ulong usec)) return (long)sec + (usec != 0 ? 1 : 0);
                return 0;
            }
            case MadeTime when r == 0:
            {
                if (!m.Read(m.Scratch(regs, 16), out ulong sec)) return Efault;
                if (a0 != 0 && !m.Write((ulong)a0, sec)) return Efault;
                return (long)sec;
            }
            case MadeSelect when a4 != 0:
            {
                // what is left of the time, back into the timeval
                ulong ts = m.Scratch(regs, 16);
                if (m.Read(ts, out ulong sec) && m.Read(ts + 8, out ulong nsec)) { m.Write((ulong)a4, sec); m.Write((ulong)a4 + 8, nsec / 1000); }
                break;
            }
            case MadeBrk:
                // The kernel's break is the loader's, which may be past what x86-64 addresses (then: no break at all)
                return (ulong)r >= X64Stub.AddressEnd ? 0 : r;
        }
        return r;
    }

    /// <summary>arm64's struct stat (asm-generic, 128 bytes) where x86-64's (144) is wanted, in place.</summary>
    private static void ConvertStat(X64Machine m, ulong at)
    {
        byte[] at64 = new byte[128];
        if (!m.ReadBytes(at, at64)) return;
        Span<byte> x = stackalloc byte[144];
        x.Clear();
        ulong U64(int o) => BinaryPrimitives.ReadUInt64LittleEndian(at64[o..]);
        uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(at64[o..]);
        BinaryPrimitives.WriteUInt64LittleEndian(x, U64(0));            // st_dev
        BinaryPrimitives.WriteUInt64LittleEndian(x[8..], U64(8));       // st_ino
        BinaryPrimitives.WriteUInt64LittleEndian(x[16..], U32(20));     // st_nlink
        BinaryPrimitives.WriteUInt32LittleEndian(x[24..], U32(16));     // st_mode
        BinaryPrimitives.WriteUInt32LittleEndian(x[28..], U32(24));     // st_uid
        BinaryPrimitives.WriteUInt32LittleEndian(x[32..], U32(28));     // st_gid
        BinaryPrimitives.WriteUInt64LittleEndian(x[40..], U64(32));     // st_rdev
        BinaryPrimitives.WriteUInt64LittleEndian(x[48..], U64(48));     // st_size
        BinaryPrimitives.WriteInt64LittleEndian(x[56..], (int)U32(56)); // st_blksize
        BinaryPrimitives.WriteUInt64LittleEndian(x[64..], U64(64));     // st_blocks
        for (int i = 0; i < 6; i++) BinaryPrimitives.WriteUInt64LittleEndian(x[(72 + 8 * i)..], U64(72 + 8 * i)); // the times
        m.WriteBytes(at, x);
    }
}
