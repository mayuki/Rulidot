// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Rulidot.GuestCpu.AppleHypervisor;

namespace Rulidot.GuestCpu;

// Pages that the virtual machine may not write: those that the engine has made code of, where stretches of the guest's
// code run on the engine's own code (CpuEngine.Unchanged.cs). A store of the engine's into such a page comes by the
// engine, which has the page's code compared before it runs again; one of the machine's would not. So the page is
// read-only in the machine's own tables (stage 2, which the code at EL1 knows nothing of, by hv_vm_protect), and a
// store there leaves the machine for the host: the page is writable again, every engine of the memory is told, as of a
// store of its own, and the guest goes on with the store. The framework's pages are the host's, of 16 KiB: four of the
// guest's at a time.
internal sealed unsafe partial class AppleProcessor
{
    // AppleHypervisor.Watches: a bit for each page of the host's in the memory, and whom to tell; the lock of both
    private object[]? _watches;

    /// <summary>Pages made read-only; stores that came there all the same.</summary>
    public long Watched, WatchHits;

    /// <summary>Whom to tell, with the page's host address (of the host's 16 KiB), when the machine writes into a page that it may not.</summary>
    public void Tell(Action<nint> tell)
    {
        object[] watches = _watches ??= Watches(_memory, _memoryBytes);
        lock (watches) ((List<Action<nint>>)watches[1]).Add(tell);
    }

    public void Untell(Action<nint> tell)
    {
        if (_watches is { } watches) lock (watches) ((List<Action<nint>>)watches[1]).Remove(tell);
    }

    /// <summary>A page of the guest's memory that the machine may not write from now on, until it does.</summary>
    public void Watch(byte* page)
    {
        object[] watches = _watches ??= Watches(_memory, _memoryBytes);
        ulong at = (ulong)(page - _memory) / PageSize;
        ref ulong word = ref ((ulong[])watches[0])[at >> 6];
        ulong bit = 1UL << (int)(at & 63);
        if ((Volatile.Read(ref word) & bit) != 0) return;
        lock (watches)
        {
            if ((word & bit) != 0) return;
            int result = hv_vm_protect(_memoryAt + at * PageSize, (nuint)PageSize, 5);
            if (result != 0) throw new InvalidOperationException($"hv_vm_protect failed ({unchecked((uint)result):x})");
            word |= bit;
            Watched++;
        }
    }

    /// <summary>
    /// An exit for a data abort that stage 2 raised (ESR_EL2, its physical address): where it is a store into a watched
    /// page, the page may be written from now on, whoever keeps code of it is told, and true: the guest goes on with the store.
    /// </summary>
    private bool Written(ulong syndrome, ulong physical)
    {
        // (a data abort from a lower level, in the guest's memory: a fault of permission; or of translation, which a
        // store into a read-only page that the host has never had memory behind is, a page beside the code's)
        if (syndrome >> 26 != 0x24 || (syndrome & 0x3F) is < 0x04 or > 0x0F || _watches is not { } watches
            || physical < _memoryAt || physical - _memoryAt >= _memoryBytes) return false;
        ulong at = (physical - _memoryAt) / PageSize;
        ref ulong word = ref ((ulong[])watches[0])[at >> 6];
        ulong bit = 1UL << (int)(at & 63);
        lock (watches)
        {
            // (another processor's store may have come first: then the page is writable already)
            if ((word & bit) == 0) return true;
            int result = hv_vm_protect(_memoryAt + at * PageSize, (nuint)PageSize, 7);
            if (result != 0) return false;
            word &= ~bit;
            WatchHits++;
            foreach (Action<nint> tell in (List<Action<nint>>)watches[1]) tell((nint)(_memory + at * PageSize));
        }
        return true;
    }
}
