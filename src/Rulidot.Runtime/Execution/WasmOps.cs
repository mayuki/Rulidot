using System.ComponentModel;

namespace Rulidot.Runtime.Execution;

/// <summary>
/// What a saved assembly's code calls that is not in the assembly: the traps it throws and the waits of a shared
/// memory. The assembly names these methods by their names and signatures (Rilica writes the references), so they
/// change with it only. Public for that; not meant to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class WasmOps
{
    // ---- Traps (return the exception; the code throws it) ----

    public static Exception Unreachable() => new WasmTrapException("unreachable executed");

    /// <summary>
    /// Why an indirect call found no callee: the index is outside the table, or the entry is empty or holds a
    /// function of another type. <paramref name="table"/> is the address of the table's first entry
    /// (<see cref="FunctionTable.Address"/>) and <paramref name="size"/> its length.
    /// </summary>
    public static Exception IndirectCallTrap64(long index, nint table, int size)
    {
        if ((ulong)index >= (ulong)size) return new WasmTrapException($"undefined element {(ulong)index} (table index out of bounds)");
        int actualType = *(int*)(table + (nint)index * FunctionTable.EntrySize + FunctionTable.TypeIdOffset);
        return actualType == FunctionTable.NoType
            ? new WasmTrapException($"uninitialized element {index} (call_indirect)")
            : new WasmTrapException($"indirect call type mismatch (element {index})");
    }

    // ---- Waits of a shared memory (AtomicWaiters), on a native address ----

    /// <summary>memory.atomic.wait32: 0 when notified, 1 when the value is not the expected one, 2 after the timeout (nanoseconds; negative: none).</summary>
    public static int AtomicWait32(byte* p, int expected, long timeout)
    {
        ThrowIfUnaligned(p);
        return AtomicWaiters.Wait32((int*)p, expected, timeout);
    }

    /// <summary>memory.atomic.notify: wakes up to <paramref name="count"/> (unsigned) waiters at the address; returns how many.</summary>
    public static int AtomicNotify(byte* p, int count)
    {
        ThrowIfUnaligned(p);
        return AtomicWaiters.Notify(p, count);
    }

    private static void ThrowIfUnaligned(byte* p)
    {
        if (((nint)p & (sizeof(int) - 1)) != 0) throw new WasmTrapException("unaligned atomic access");
    }
}
