using System.Globalization;
using Rulidot.Runtime.Execution;

namespace Rulidot.Runtime.Test;

/// <summary>
/// Memories with guard pages behind them (<see cref="LinearMemory.TryAllocateGuarded"/>), which code runs on without
/// bounds checks, and the host's accesses of them, which are checked.
/// </summary>
public class LinearMemoryTests
{
    private static void RequireGuards() => Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    [Fact]
    public void AGuardedMemoryIsZeroedAndKeepsHostAccessesChecked()
    {
        RequireGuards();
        using var memory = LinearMemory.TryAllocateGuarded(2);
        Assert.NotNull(memory);
        Assert.True(memory.IsGuarded);
        Assert.Equal(2 * LinearMemory.PageSize, memory.Size);
        Assert.Equal(0ul, memory.ReadU64(memory.Size - 8));
        memory.WriteU64(memory.Size - 8, 0x0102030405060708);
        Assert.Equal(0x0102030405060708ul, memory.ReadU64(memory.Size - 8));
        Assert.Throws<WasmTrapException>(() => { memory.ReadU8(memory.Size); });

        using var plain = LinearMemory.Allocate(1);
        Assert.False(plain.IsGuarded);
    }

    [Fact]
    public unsafe void TheReservationBehindAGuardedMemoryIsInaccessible()
    {
        RequireGuards();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads /proc/self/maps");
        using var memory = LinearMemory.TryAllocateGuarded(1)!;
        ulong start = (ulong)memory.Pointer, committed = start + memory.Size, end = start + LinearMemory.GuardedReservation;

        // The kernel may merge a mapping with a neighbour of the same protection, so only these hold: the memory is
        // readable and writable up to its size exactly, and everything from there to the reservation's end is mapped
        // with no access (so that nothing else can be mapped there either)
        var maps = File.ReadLines("/proc/self/maps").Select(line =>
        {
            var fields = line.Split(' ', 3);
            var range = fields[0].Split('-');
            return (Start: ulong.Parse(range[0], NumberStyles.HexNumber), End: ulong.Parse(range[1], NumberStyles.HexNumber), Access: fields[1]);
        }).Where(m => m.End > start && m.Start < end).OrderBy(m => m.Start).ToList();

        Assert.True(maps[0].Start <= start);
        Assert.Equal("rw-p", maps[0].Access);
        Assert.Equal(committed, maps[0].End);
        ulong covered = committed;
        foreach (var m in maps.Skip(1))
        {
            Assert.Equal(covered, m.Start);
            Assert.Equal("---p", m.Access);
            covered = m.End;
        }
        Assert.True(covered >= end);
    }

    [Fact]
    public unsafe void AGuardedMemoryAsksForLargePages()
    {
        RequireGuards();
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists("/sys/kernel/mm/transparent_hugepage/enabled"),
            "the request is Linux's (transparent huge pages)");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("RULIDOT_HUGEPAGES") == "0", "RULIDOT_HUGEPAGES=0 turns the request off");
        using var memory = LinearMemory.TryAllocateGuarded(64)!; // 4 MiB
        ulong start = (ulong)memory.Pointer;

        // Whether the kernel then finds 2 MiB pages depends on the machine; that it was asked shows in the mapping's
        // flags: "hg" (MADV_HUGEPAGE) in the VmFlags of /proc/self/smaps
        string? flags = null;
        bool inMapping = false;
        foreach (string line in File.ReadLines("/proc/self/smaps"))
        {
            int dash = line.IndexOf('-'), space = line.IndexOf(' ');
            if (dash > 0 && space > dash && ulong.TryParse(line.AsSpan(0, dash), NumberStyles.HexNumber, null, out ulong from)
                && ulong.TryParse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.HexNumber, null, out ulong to))
            {
                inMapping = from <= start && start < to;
            }
            else if (inMapping && line.StartsWith("VmFlags:", StringComparison.Ordinal))
            {
                flags = line;
                break;
            }
        }
        Assert.NotNull(flags);
        Assert.Contains(" hg", flags);
    }

    /// <summary>
    /// Compiled code masks an address to the span of the memory, which is reserved whole with 4 GiB behind it: no address
    /// that the code makes, with an offset of 32 bits, leaves the reservation.
    /// </summary>
    [Fact]
    public void AnAddressIsMaskedToASpanThatIsReserved()
    {
        RequireGuards();
        using var memory = LinearMemory.TryAllocateGuarded(2)!;
        Assert.Equal(1UL << 32, memory.AddressSpan);
        Assert.Equal(uint.MaxValue, memory.AddressMask);
        Assert.Equal(LinearMemory.GuardedReservation, LinearMemory.GuardedReservationOf(memory.Size));
        Assert.Equal(1UL << 33, LinearMemory.AddressSpanOf((1UL << 32) + 1));
        Assert.True(LinearMemory.GuardedReservationOf(1UL << 33) >= (1UL << 33) + (1UL << 32));
        using var plain = LinearMemory.Allocate(1);
        Assert.Equal(ulong.MaxValue, plain.AddressMask);
    }

    [Fact]
    public void AMemoryPast4GiBIsReachedAboveIt()
    {
        RequireGuards();
        // (only the pages touched take memory)
        using var memory = LinearMemory.TryAllocateGuarded((1UL << 32) / LinearMemory.PageSize + 1);
        Assert.SkipWhen(memory is null, "4 GiB cannot be committed here");
        Assert.Equal((1UL << 32) + LinearMemory.PageSize, memory.Size);
        Assert.Equal(1UL << 33, memory.AddressSpan);
        const ulong high = (1UL << 32) + 40;
        memory.WriteU64(high, 0x0123456789ABCDEF);
        Assert.Equal(0x0123456789ABCDEFul, memory.ReadU64(high));
        Assert.Equal(0ul, memory.ReadU64(40)); // not wrapped onto the first page
        memory.WriteU64(memory.Size - 8, ulong.MaxValue);
        Assert.Equal(ulong.MaxValue, memory.ReadU64(memory.Size - 8));
        Assert.Throws<WasmTrapException>(() => memory.WriteU64(memory.Size - 7, 0));
    }
}
