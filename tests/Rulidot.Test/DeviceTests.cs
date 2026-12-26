using System.Net;
using System.Net.Sockets;
using System.Text;
using Rulidot.Devices;
using Rulidot.Networking;

namespace Rulidot.Test;

/// <summary>Block devices, the data disk, the network and distro images with the real kernel.</summary>
public class DeviceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheInMemoryDataDiskIsFreshForEachMachine()
    {
        for (int i = 0; i < 2; i++)
        {
            await using var machine = BootedMachine.CreateOrSkip(o => o with { InMemoryDataDisk = true });
            await machine.StartAsync(Token);
            var result = await machine.ExecuteAsync("sh",
                ["-c", "grep -q ' /data ext4 rw,' /proc/mounts && test ! -e /data/note && echo test > /data/note && sync && cat /data/note"],
                cancellationToken: Token);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal("test\n", result.StandardOutput);
        }
    }

    [Fact]
    public async Task TheDataDiskPersistsAcrossBoots()
    {
        string dir = Directory.CreateTempSubdirectory("rulidot-test-").FullName;
        try
        {
            string data = Path.Combine(dir, "data.img");
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                var r = await m.ExecuteAsync("sh", ["-c", "mountpoint /data && echo kept > /data/note && sync"], cancellationToken: Token);
                Assert.Equal(0, r.ExitCode);
                await m.ExecuteAsync("poweroff", cancellationToken: Token).ContinueWith(_ => { }, Token);
                await m.Completion.WaitAsync(BootedMachine.BootTimeout, Token);
            }
            Assert.True(new FileInfo(data).Length >= 1L << 30); // created from the bundled template (sparse)

            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                var r = await m.ExecuteAsync("cat", ["/data/note"], cancellationToken: Token);
                Assert.Equal("kept\n", r.StandardOutput);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// The kernel has its CPU compute the CRC-32C of ext4's and jbd2's metadata (kw_crc32c, version 3 of what
    /// Rulidot's CPU adds to the contract): what it then writes to the data disk, whose file system has metadata checksums, is what e2fsprogs
    /// computes for the same blocks, and what e2fsprogs wrote (the template) is what the kernel accepts.
    /// </summary>
    [Fact]
    public async Task TheKernelsChecksumsOnTheDataDiskAreE2fsprogss()
    {
        string? e2fsck = ((string[])[.. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator), "/usr/sbin", "/sbin"])
            .Select(d => Path.Combine(d, "e2fsck")).FirstOrDefault(File.Exists);
        string dir = Directory.CreateTempSubdirectory("rulidot-test-").FullName;
        try
        {
            string data = Path.Combine(dir, "data.img");
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                // Files and directories made, renamed and removed, a file larger than its inode holds extents for,
                // and the journal's blocks: metadata of every kind, checked by the kernel when it reads them again
                var r = await m.ExecuteAsync("sh", ["-c", BootedMachine.Script("""
                    set -e
                    mountpoint -q /data
                    mkdir -p /data/t/a /data/t/b
                    i=0; while [ $i -lt 600 ]; do echo $i > /data/t/a/f$i; i=$((i+1)); done
                    i=0; while [ $i -lt 600 ]; do mv /data/t/a/f$i /data/t/b/g$i; i=$((i+2)); done
                    i=1; while [ $i -lt 600 ]; do rm /data/t/a/f$i; i=$((i+4)); done
                    dd if=/dev/urandom of=/data/t/large bs=1M count=24 2>/dev/null
                    ln -s large /data/t/link; ln /data/t/large /data/t/hard
                    sync
                    echo 3 > /proc/sys/vm/drop_caches
                    ls /data/t/a | wc -l; ls /data/t/b | wc -l; cat /data/t/b/g10; md5sum < /data/t/hard | wc -c
                    """)], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
                Assert.True(r.ExitCode == 0, r.StandardError);
                Assert.Equal("150\n300\n10\n36\n", r.StandardOutput);
                // (the engine's own count of what the kernel asked it for: blocks of metadata, not a few bytes)
                var cpu = m.GuestCpuCounters;
                if (cpu is not null && cpu.TryGetValue("kernelCrc32cCalls", out long calls))
                {
                    Assert.True(calls > 1000, $"{calls} calls of kw_crc32c");
                    Assert.True(cpu["kernelCrc32cBytes"] > calls * 64, $"{cpu["kernelCrc32cBytes"]} bytes in {calls} calls");
                }
                await m.ExecuteAsync("poweroff", cancellationToken: Token).ContinueWith(_ => { }, Token);
                await m.Completion.WaitAsync(BootedMachine.BootTimeout, Token);
            }
            // And by e2fsprogs on the host, where it is installed: every checksum of the file system, not written to
            if (e2fsck is not null)
            {
                using var check = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e2fsck, ["-f", "-n", data]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
                string said = await check.StandardOutput.ReadToEndAsync(Token) + await check.StandardError.ReadToEndAsync(Token);
                await check.WaitForExitAsync(Token);
                Assert.True(check.ExitCode == 0, $"e2fsck -fn ended with {check.ExitCode}:\n{said}");
            }
            // The kernel reads it all again in another boot
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                var r = await m.ExecuteAsync("sh", ["-c", "ls /data/t/a | wc -l; ls /data/t/b | wc -l; cat /data/t/b/g598; cmp /data/t/large /data/t/hard && dmesg | grep -ci 'checksum\\|EXT4-fs error' || true"], cancellationToken: Token);
                Assert.Equal("150\n300\n598\n0\n", r.StandardOutput);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task TheGuestReachesTheHostThroughTheNat()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Token);
            var stream = client.GetStream();
            var buffer = new byte[4096];
            await stream.ReadAtLeastAsync(buffer, 16, throwOnEndOfStream: false, Token);
            await stream.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 15\r\n\r\nhello the guest"u8.ToArray(), Token);
        }, Token);

        using var network = new NetStack(new NetStackOptions { HostLoopback = true });
        await using var m = BootedMachine.CreateOrSkip(o => o with { Network = network });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", $"ip -4 addr show eth0 | grep -o 'inet [0-9.]*'; wget -qO- http://10.0.2.2:{port}/"],
            new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(60) }, Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("inet 10.0.2.15\nhello the guest", r.StandardOutput);
        await serve;
        Assert.True(network.Statistics.TcpOpened >= 1);
    }

    /// <summary>virtio-gpu over rulidot-virtio: the stock driver finds the card, on one CPU and on several.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheGuestGetsAGraphicsCardWhenItIsOfferedOne(int cpus)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Gpu = new VirtioGpuOptions { Width = 1024, Height = 600 } });
        await m.StartAsync(Token);
        // The connector's modes come from the host's EDID once it is probed
        var r = await m.ExecuteAsync("sh", ["-c", "ls /dev/dri; cd /sys/class/drm/card0-Virtual-1 && echo detect > status && cat status modes; " +
            "dmesg | grep -o 'Initialized virtio_gpu [0-9.]* for rulidot-virtio.0'"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Matches(@"^card0\nrenderD128\nconnected\n1024x600\nInitialized virtio_gpu [0-9.]+ for rulidot-virtio\.0\n$", r.StandardOutput);
        Assert.Equal((1024, 600, 96), m.Gpu!.DisplaySize);
        Assert.Equal(0, m.Gpu.Statistics.Errors);
        Assert.True(m.Gpu.Statistics.Commands >= 2); // the display info and the EDID at least
    }

    /// <summary>
    /// Free page reporting: the guest's virtio_balloon driver reports what its page allocator holds free, and the host
    /// gives that memory back to the operating system, so what the guest freed leaves the process's working set.
    /// </summary>
    [Fact]
    public async Task WhatTheGuestFreesIsGivenBackToTheHost()
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { MemoryMiB = 256 });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", "readlink /sys/bus/virtio/devices/*/driver | sed 's|.*/||'; " +
            "cat /sys/bus/virtio/devices/*/features | cut -c6"], cancellationToken: Token);
        Assert.Equal("virtio_balloon\n1\n", r.StandardOutput);
        var before = m.FreePageReporting!.Value;

        // 96 MiB in a tmpfs, deleted: the pages are free again, and reported once they have been for a while
        r = await m.ExecuteAsync("sh", ["-c", "dd if=/dev/zero of=/tmp/fill bs=1M count=96 2>/dev/null && rm /tmp/fill && echo ok"], cancellationToken: Token);
        Assert.Equal("ok\n", r.StandardOutput);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (m.FreePageReporting!.Value.DiscardedBytes - before.DiscardedBytes < 64L << 20 && DateTime.UtcNow < deadline)
            await Task.Delay(250, Token);
        var after = m.FreePageReporting!.Value;
        Assert.True(after.DiscardedBytes - before.DiscardedBytes >= 64L << 20,
            $"{(after.DiscardedBytes - before.DiscardedBytes) >> 20} MiB given back in {after.Reports - before.Reports} reports");
    }

    [Fact]
    public async Task AGuestThatIsOfferedNoGraphicsCardHasNone()
    {
        // (and no balloon: no virtio device at all)
        await using var m = BootedMachine.CreateOrSkip(o => o with { FreePageReporting = false });
        await m.StartAsync(Token);
        Assert.Null(m.Gpu);
        var r = await m.ExecuteAsync("sh", ["-c", "ls /dev/dri /sys/bus/virtio/devices 2>&1; dmesg | grep -c -i -E 'rulidot-virtio|rulidot_virtio|drm'"], cancellationToken: Token);
        Assert.Equal("ls: /dev/dri: No such file or directory\n/sys/bus/virtio/devices:\n0\n", r.StandardOutput);
    }
    [Fact]
    public async Task AlpineBootsFromItsDistroImage()
    {
        string image;
        try
        {
            image = await DistroImages.FetchAsync("alpine", cancellationToken: Token).WaitAsync(TimeSpan.FromMinutes(3), Token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            Assert.Skip($"the alpine image is not available: {ex.Message}");
            return;
        }
        await using var m = BootedMachine.CreateOrSkip(o => o with { DistroImage = image, MemoryMiB = 256 });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", "cat /etc/alpine-release; id -un; touch ~/written && echo writable"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        var lines = r.StandardOutput.Split('\n');
        Assert.Matches(@"^3\.\d+", lines[0]);
        Assert.Equal("user", lines[1]); // the distro images' default user
        Assert.Equal("writable", lines[2]); // the overlay root takes writes
        await m.WaitForConsoleOutputAsync("Welcome to Alpine Linux", BootedMachine.CommandTimeout, Token);
    }
}
