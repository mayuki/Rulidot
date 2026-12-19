// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot.GuestCpu;

// Pages that the virtual machine may not write: those that the engine has made code of, where stretches of the guest's
// code run on the engine's own code (CpuEngine.Unchanged.cs; AppleProcessor.Watch.cs is the same on macOS). A store of
// the engine's into such a page comes by the engine, which has the page's code compared before it runs again; one of
// the machine's would not. The machine's tables of stage 1 are the shim's, of each processor alone, and nothing reaches
// another processor's TLB at once; so the page is read-only in stage 2, the partition's, which the shim knows nothing of.
// The platform has no call that changes a mapping's rights: the page is taken out of the partition and mapped again,
// readable and executable (some 25 µs, once for each page of code: eng/whp-arm64, s2). A store there leaves the machine
// for the host as an access of a page that the partition does not have; the page is mapped writable again, every
// engine of the memory is told, as of a store of its own, and the guest goes on with the store, which it makes again.
internal sealed unsafe partial class Arm64Machine
{
    // WhpProcessor.Watches: a bit for each page of the memory, and whom to tell; the lock of both
    private object[]? _watches;

    /// <summary>The page of the machine's stage 2, which watches are of.</summary>
    public const int WatchPageBytes = 4096;

    /// <summary>Pages made read-only; stores that came there all the same.</summary>
    public long Watched, WatchHits;

    /// <summary>Whom to tell, with the page's host address, when the machine writes into a page that it may not.</summary>
    public void Tell(Action<nint> tell)
    {
        object[] watches = _watches ??= _cpu.Watches(_memoryBytes);
        lock (watches) ((List<Action<nint>>)watches[1]).Add(tell);
    }

    public void Untell(Action<nint> tell)
    {
        if (_watches is { } watches) lock (watches) ((List<Action<nint>>)watches[1]).Remove(tell);
    }

    /// <summary>A page of the guest's memory that the machine may not write from now on, until it does.</summary>
    public void Watch(byte* page)
    {
        object[] watches = _watches ??= _cpu.Watches(_memoryBytes);
        ulong at = (ulong)(page - _memory) / WatchPageBytes;
        if (at >= _memoryBytes / WatchPageBytes) return;
        ref ulong word = ref ((ulong[])watches[0])[at >> 6];
        ulong bit = 1UL << (int)(at & 63);
        if ((Volatile.Read(ref word) & bit) != 0) return;
        lock (watches)
        {
            if ((word & bit) != 0) return;
            _cpu.Protect(_memory + at * WatchPageBytes, WatchPageBytes, write: false);
            // (a page mapped again is the hypervisor's to bring in at its next access, slowly where it is not told so)
            Populate(_memoryGpa + at * WatchPageBytes, WatchPageBytes);
            Volatile.Write(ref word, word | bit);
            Watched++;
        }
    }

    /// <summary>
    /// An exit for an access of a page that the partition does not have, or not for that (its context): where it is a
    /// page of the guest's memory that is watched, the page may be written from now on, whoever keeps code of it is
    /// told, and true: the guest goes on with the access, which it makes again. True also where another processor is
    /// mapping a page again, which this one touched in between.
    /// </summary>
    /// <param name="strays">Such exits that found the page as it is to be, one after the other in this run.</param>
    private bool Written(byte* exit, ref int strays)
    {
        // (WHV_MEMORY_ACCESS_CONTEXT on Arm64: the guest-physical address at 64)
        ulong physical = *(ulong*)(exit + 64);
        if (_watches is not { } watches || physical < _memoryGpa || physical - _memoryGpa >= _memoryBytes) return false;
        ulong at = (physical - _memoryGpa) / WatchPageBytes;
        ref ulong word = ref ((ulong[])watches[0])[at >> 6];
        ulong bit = 1UL << (int)(at & 63);
        lock (watches)
        {
            if ((word & bit) == 0)
            {
                // (another processor's store came first, or the page was being mapped again: it is there now, as the
                // lock says. Where that comes again and again, it is something else)
                return ++strays < 100;
            }
            _cpu.Protect(_memory + at * WatchPageBytes, WatchPageBytes, write: true);
            Populate(_memoryGpa + at * WatchPageBytes, WatchPageBytes);
            Volatile.Write(ref word, word & ~bit);
            WatchHits++;
            foreach (Action<nint> tell in (List<Action<nint>>)watches[1]) tell((nint)(_memory + at * WatchPageBytes));
        }
        strays = 0;
        return true;
    }
}
