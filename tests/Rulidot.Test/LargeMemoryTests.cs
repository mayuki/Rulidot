using System.Text.RegularExpressions;

namespace Rulidot.Test;

/// <summary>
/// More than 4 GiB of memory, which only a kernel whose memory is a memory64 one can have: the kernel as it is built,
/// before upstream lowers it to a 32-bit memory (vmlinux32.wasm).
/// </summary>
public partial class LargeMemoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // 4 GiB and a quarter: the guest's pages past 4 GiB are a sixteenth of them
    private const int MemoryMiB = 4096 + 256;

    [Fact]
    public async Task AMachineOfMoreThan4GiBHasItAll()
    {
        string kernel = TestKernels.FindOrSkip();
        Assert.SkipUnless(Environment.Is64BitProcess, "a 32-bit process cannot have the memory");
        Assert.SkipUnless(TestKernels.Module(kernel).IsMemory64, "the kernel's memory is a 32-bit one");
        await using var m = BootedMachine.CreateOrSkip(o => o with { MemoryMiB = MemoryMiB });
        await m.StartAsync(Token);

        var r = await m.ExecuteAsync("sh", ["-c", "cat /proc/meminfo; cat /proc/zoneinfo"], cancellationToken: Token);
        long total = long.Parse(MemTotal().Match(r.StandardOutput).Groups[1].Value);
        Assert.True(total > 4L << 20, $"MemTotal: {total} kB");
        // The page allocator's zone reaches past the 4 GiB a 32-bit memory has (2^20 pages of 4 KiB)
        long end = ZoneSpans().Matches(r.StandardOutput)
            .Select(z => long.Parse(z.Groups[1].Value) + long.Parse(z.Groups[2].Value))
            .DefaultIfEmpty(0).Max();
        Assert.True(end > 1L << 20, $"the zones end at page {end}");
    }

    [Fact]
    public async Task AKernelOfA32BitMemoryIsRefusedMoreThan4GiB()
    {
        string kernel = TestKernels.FindOrSkip();
        Assert.SkipWhen(TestKernels.Module(kernel).IsMemory64, "the kernel's memory is a memory64 one");
        await using var m = BootedMachine.CreateOrSkip(o => o with { MemoryMiB = MemoryMiB });
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => m.StartAsync(Token));
        Assert.Contains("memory64", ex.Message);
    }

    [GeneratedRegex(@"MemTotal:\s+(\d+) kB")]
    private static partial Regex MemTotal();

    // A zone's first page and the pages it spans, in /proc/zoneinfo's order: "spanned N" comes before "start_pfn: N"
    [GeneratedRegex(@"spanned\s+(\d+)[\s\S]*?start_pfn:\s+(\d+)")]
    private static partial Regex ZoneSpans();
}
