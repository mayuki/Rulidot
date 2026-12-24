using System.Text.Json;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The virtio balloon of free page reporting, driven as the guest's virtio_balloon driver drives it.</summary>
public sealed class VirtioBalloonTests : IDisposable
{
    private const long Version1 = 1L << 32, Reporting = 1L << 5;
    private const int ReportingQueue = 2;
    private const int DescNext = 1, DescWrite = 2;
    // Pages of free memory reported below: past the driver's rings and buffers
    private const ulong Free = 0x100000, FreeBytes = 0x100000;

    private readonly LinearMemory _memory = LinearMemory.TryAllocateGuarded(64) ?? LinearMemory.Allocate(64);
    private readonly List<string> _log = [];

    public void Dispose() => _memory.Dispose();

    private (VirtioHost Host, VirtioBalloon Balloon, VirtioDriver Driver) Create()
    {
        VirtioDriver? driver = null;
        var host = new VirtioHost(() => _memory, irq => driver!.RaiseIrq(irq), _log.Add);
        var balloon = new VirtioBalloon(() => _memory);
        host.Add(balloon);
        driver = new VirtioDriver(_memory, host);
        return (host, balloon, driver);
    }

    /// <summary>A report as the driver makes one: a chain of device-writable buffers, each a range of free pages.</summary>
    private void Report(VirtioDriver driver, params (ulong Address, int Length)[] ranges)
    {
        for (int i = 0; i < ranges.Length; i++)
            driver.Descriptor(ReportingQueue, i, ranges[i].Address, ranges[i].Length, DescWrite | (i + 1 < ranges.Length ? DescNext : 0), i + 1);
        ulong avail = VirtioDriver.Avail(ReportingQueue);
        ushort index = _memory.ReadU16(avail + 2);
        _memory.WriteU16(avail + 4 + 2 * (ulong)(index % VirtioDriver.QueueSize), 0);
        _memory.WriteU16(avail + 2, (ushort)(index + 1));
        driver.Notify(ReportingQueue);
    }

    [Fact]
    public void OffersReportingAloneAndAnEmptyBalloon()
    {
        var (host, _, _) = Create();
        Assert.Equal(VirtioBalloon.Id, host.Init(0));
        Assert.Equal(Version1 | Reporting, host.Features(0));
        // inflate, deflate and reporting; the reporting queue holds PAGE_REPORTING_CAPACITY (32) buffers
        Assert.Equal(3, Enumerable.Range(0, 4).Count(q => host.QueueMax(0, q) > 0));
        Assert.True(host.QueueMax(0, ReportingQueue) >= 32);
        // num_pages 0: the driver never inflates
        _memory.GetSpan(0x800, 16).Fill(0xEE);
        host.ReadConfig(0, 0, _memory.GetSpan(0x800, 16));
        Assert.Equal(0u, _memory.ReadU32(0x800));
    }

    [Fact]
    public void AReportGivesTheMemoryBackAndReturnsTheChainAtOnce()
    {
        var (_, balloon, driver) = Create();
        driver.Start(3, Version1 | Reporting);
        _memory.GetSpan(Free - 0x1000, (int)FreeBytes + 0x2000).Fill(0x5A);

        Report(driver, (Free, (int)(FreeBytes / 2)), (Free + FreeBytes / 2, (int)(FreeBytes / 2)));

        var used = driver.Reap(ReportingQueue);
        Assert.NotNull(used);
        Assert.Equal(0, used.Value.Head);
        var statistics = balloon.Statistics;
        Assert.Equal(1, statistics.Reports);
        Assert.Equal((long)FreeBytes, statistics.ReportedBytes);
        if (_memory.IsGuarded || OperatingSystem.IsLinux())
        {
            Assert.Equal((long)FreeBytes, statistics.DiscardedBytes);
            // Linux reads private anonymous memory it was given back as zero; Windows leaves it undefined
            if (OperatingSystem.IsLinux()) Assert.True(_memory.GetSpan(Free, (int)FreeBytes).IndexOfAnyExcept((byte)0) < 0);
        }
        // What is around the range is not touched
        Assert.Equal(0x5A, _memory.ReadU8(Free - 1));
        Assert.Equal(0x5A, _memory.ReadU8(Free + FreeBytes));
        Assert.Empty(_log);
    }

    [Fact]
    public void OnlyWholeHostPagesAreGivenBack()
    {
        var (_, balloon, driver) = Create();
        driver.Start(3, Version1 | Reporting);
        ulong page = (ulong)Environment.SystemPageSize;
        _memory.GetSpan(Free, (int)(4 * page)).Fill(0x5A);

        // From the middle of a host page to the middle of another: the one between them alone
        Report(driver, (Free + page / 2, (int)(2 * page)));

        Assert.NotNull(driver.Reap(ReportingQueue));
        Assert.Equal((long)(2 * page), balloon.Statistics.ReportedBytes);
        if (_memory.IsGuarded || OperatingSystem.IsLinux()) Assert.Equal((long)page, balloon.Statistics.DiscardedBytes);
        Assert.Equal(0x5A, _memory.ReadU8(Free + page / 2));
        Assert.Equal(0x5A, _memory.ReadU8(Free + 2 * page + page / 2 - 1));
    }

    [Fact]
    public void ASnapshotKeepsTheQueuesWhereTheyWere()
    {
        var (host, balloon, driver) = Create();
        driver.Start(3, Version1 | Reporting);
        host.WriteConfig(0, 4, _memory.GetSpan(0x800, 4)); // actual (0)
        Report(driver, (Free, 0x10000));
        Assert.NotNull(driver.Reap(ReportingQueue));
        Assert.Null(host.SnapshotBlocker());

        var saved = new DeviceSnapshots { Balloon = new BalloonSnapshot(host.SaveState(0), balloon.Actual) };
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream)) saved.Write(json);
        var read = DeviceSnapshots.Read(JsonDocument.Parse(stream.ToArray()).RootElement);
        Assert.NotNull(read.Balloon);
        Assert.Equal(Version1 | Reporting, (long)read.Balloon.Transport.Features);
        Assert.Equal(3, read.Balloon.Transport.Queues.Count);
        Assert.Equal(1, read.Balloon.Transport.Queues.Single(q => q.Index == ReportingQueue).LastAvail);
        Assert.Null(read.Mismatch(vsock: false, network: false, default, shm: false, balloon: true));
        Assert.NotNull(read.Mismatch(vsock: false, network: false, default, shm: false, balloon: false));

        // A fresh transport in a "restored" machine takes the next report from where the old one left off
        var again = new VirtioHost(() => _memory, _ => { }, _log.Add);
        var againBalloon = new VirtioBalloon(() => _memory);
        again.Add(againBalloon);
        again.RestoreState(0, read.Balloon.Transport);
        Assert.True(again.Probed);
        Report(new VirtioDriver(_memory, again), (Free, 0x10000));
        Assert.Equal(2, driver.UsedIndex(ReportingQueue));
        Assert.Equal(1, againBalloon.Statistics.Reports);
    }
}
