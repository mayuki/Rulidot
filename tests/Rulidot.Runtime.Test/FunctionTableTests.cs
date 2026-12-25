using System.Runtime.InteropServices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Runtime.Test;

/// <summary>The function table: entry points and type IDs side by side, where compiled code reads them through an address.</summary>
public class FunctionTableTests
{
    [Fact]
    public void ANewTablesEntriesAreEmpty()
    {
        var table = new FunctionTable(4);
        Assert.Equal(4, table.Length);
        for (int i = 0; i < table.Length; i++)
        {
            Assert.Equal(0, table[i]);
            Assert.Equal(FunctionTable.NoType, table.TypeId(i));
        }
        Assert.Equal(0, new FunctionTable(0).Length);
    }

    [Fact]
    public void AnEntryIsItsEntryPointAndItsTypeAtAFixedAddress()
    {
        var table = new FunctionTable(3);
        table.Set(2, 0x1234_5678, typeId: 7);
        nint address = table.Address;
        Assert.NotEqual(0, address);

        // What compiled code reads: the index times the entry's size, the type beside the entry point
        nint entry = address + 2 * FunctionTable.EntrySize;
        Assert.Equal(0x1234_5678, Marshal.ReadIntPtr(entry));
        Assert.Equal(7, Marshal.ReadInt32(entry + FunctionTable.TypeIdOffset));
        Assert.Equal(FunctionTable.NoType, Marshal.ReadInt32(address + FunctionTable.EntrySize + FunctionTable.TypeIdOffset));

        // The table does not move
        Churn();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.Equal(address, table.Address);
        Assert.Equal(0x1234_5678, Marshal.ReadIntPtr(entry));
        Assert.Equal(7, table.TypeId(2));

        static void Churn()
        {
            var garbage = new byte[64][];
            for (int i = 0; i < 20_000; i++) garbage[i % garbage.Length] = new byte[512];
        }
    }

    [Fact]
    public void AnEntryNeverStraddlesACacheLine()
    {
        // Entries are as large as their alignment, a divisor of a cache line's size: whatever came before on the heap
        var tables = new List<FunctionTable>();
        for (int i = 0; i < 64; i++)
        {
            tables.Add(new FunctionTable(1 + i % 5));
            GC.KeepAlive(GC.AllocateArray<byte>(8 * (1 + i % 3), pinned: true));
        }
        Assert.All(tables, table => Assert.Equal(0, table.Address % FunctionTable.EntrySize));
        Assert.Equal(0, 64 % FunctionTable.EntrySize);
    }

    [Fact]
    public void AnEntryPointIsReplacedInPlace()
    {
        var table = new FunctionTable(2);
        table.Set(1, 100, typeId: 3);
        table[1] = 200;
        Assert.Equal(200, table[1]);
        Assert.Equal(3, table.TypeId(1)); // the type stays: only code of the same type takes an entry's place
        Assert.Equal(200, Volatile.Read(ref table[1]));
        Assert.Equal(200, Marshal.ReadIntPtr(table.Address + FunctionTable.EntrySize));
    }

    [Fact]
    public void IndicesOutsideTheTableAreRefused()
    {
        var table = new FunctionTable(2);
        Assert.Throws<IndexOutOfRangeException>(() => table[2]);
        Assert.Throws<IndexOutOfRangeException>(() => table[-1]);
        Assert.Throws<IndexOutOfRangeException>(() => table.TypeId(2));
        Assert.Throws<IndexOutOfRangeException>(() => table.Set(2, 1, 1));
    }

    /// <summary>Why an indirect call found no callee, as compiled code asks (<see cref="WasmOps.IndirectCallTrap64"/>).</summary>
    [Theory]
    [InlineData(0, "uninitialized element 0"), InlineData(1, "type mismatch (element 1)"), InlineData(2, "undefined element 2 ")]
    [InlineData(-1, "undefined element 18446744073709551615 "), InlineData(1L << 32, "undefined element 4294967296 ")]
    public void AnIndirectCallWithoutACalleeTellsWhy(long index, string why)
    {
        var table = new FunctionTable(2);
        table.Set(1, 100, typeId: 3);
        Assert.Contains(why, Assert.IsType<WasmTrapException>(WasmOps.IndirectCallTrap64(index, table.Address, table.Length)).Message);
    }
}
