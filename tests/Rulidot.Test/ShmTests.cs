using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Test;

/// <summary>
/// Guest shmem files read and written in place by the host (<see cref="ShmDevice"/>, /dev/kwshm in the guest): by
/// name in /dev/shm, and by the id of an export a guest program made (kwbox shm, upstream's guest/src/kwshm.c).
/// </summary>
public partial class ShmTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheGuestHasNoDeviceUnlessItIsOffered()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(Token);
        Assert.Null(machine.Shm);
        var r = await machine.ExecuteAsync("sh", ["-c", "test ! -e /dev/kwshm && kwbox shm memfd 4096 < /dev/null"], cancellationToken: Token);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("kwshm: open /dev/kwshm: No such device", r.StandardError);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task TheHostReadsAndWritesFilesOfDevShmByName(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { EnableShm = true, Cpus = cpus, UseKernelAssembly = saved });
        await machine.StartAsync(Token);
        var shm = Assert.IsType<ShmDevice>(machine.Shm);
        await Sh(machine, "test -c /dev/kwshm && grep -q rulidot-shm /proc/interrupts");
        Assert.True(shm.Ready);

        // A file the guest made: the host reads what the guest wrote, and the guest what the host writes
        const int Big = 3 << 20;
        await Sh(machine, $"dd if=/dev/urandom of=/dev/shm/big bs=65536 count={Big / 65536} 2>/dev/null");
        var big = await shm.OpenAsync("big", cancellationToken: Token);
        Assert.Equal((ulong)Big, big.Size);
        Assert.Equal(Big / 4096, big.Pages);
        Assert.True(big.Writable);
        Assert.False(big.Guest);
        Assert.Equal(1u, big.Generation);
        Assert.Same(big, shm.Find(big.Id));
        byte[] content = big.ReadAll();
        Assert.Equal(await GuestSha(machine, "/dev/shm/big"), Sha(content));
        byte[] patch = Pattern(1048576 + 777, 99);
        big.Write(123457, patch);
        patch.CopyTo(content, 123457);
        Assert.Equal(await GuestSha(machine, "/dev/shm/big"), Sha(content));
        var part = new byte[10000];
        big.Read(4096 * 3 - 5, part);
        SameBytes(content.AsSpan(4096 * 3 - 5, part.Length), part);
        Assert.Equal("EINVAL", Assert.Throws<ShmException>(() => big.Read(Big - 1, new byte[2])).Code);

        // A file the host makes
        const int Made = 100_000;
        var created = await shm.CreateAsync("fromhost", Made, mode: 0x1A4, cancellationToken: Token);
        Assert.Equal((ulong)Made, created.Size);
        Assert.Equal(25, created.Pages);
        Assert.All(created.ReadAll(), b => Assert.Equal(0, b));
        byte[] fromHost = Pattern(Made, 5);
        created.Write(0, fromHost);
        Assert.Equal($"{Made} 644\n", await Sh(machine, "stat -c '%s %a' /dev/shm/fromhost"));
        Assert.Equal(await GuestSha(machine, "/dev/shm/fromhost"), Sha(fromHost));
        Assert.Equal("EEXIST", (await Assert.ThrowsAsync<ShmException>(() => shm.CreateAsync("fromhost", 10, cancellationToken: Token))).Code);

        // Holes are allocated by the export: every page the host sees is the file's
        await Sh(machine, "truncate -s 16M /dev/shm/sparse && printf X | dd of=/dev/shm/sparse bs=1 seek=8388608 conv=notrunc 2>/dev/null");
        Assert.True(await GuestKilobytes(machine, "/dev/shm/sparse") < 100);
        var sparse = await shm.OpenAsync("sparse", cancellationToken: Token);
        Assert.Equal(16UL << 20, sparse.Size);
        var one = new byte[3];
        sparse.Read(8388607, one);
        Assert.Equal([0, (byte)'X', 0], one);
        Assert.Equal(16384, await GuestKilobytes(machine, "/dev/shm/sparse"));
        await shm.CloseAsync(sparse.Id, cancellationToken: Token);
        Assert.True(sparse.IsReleased);
        Assert.Null(shm.Find(sparse.Id));
        Assert.Equal("ESTALE", Assert.Throws<ShmException>(() => sparse.Read(0, one)).Code);
        await Sh(machine, "rm /dev/shm/sparse");

        // A file that shrinks under an export: the host keeps the pages it had until it refreshes
        Assert.False(await shm.IsStaleAsync(big.Id, cancellationToken: Token));
        Assert.Same(big, await shm.RefreshAsync(big.Id, cancellationToken: Token));
        await Sh(machine, "truncate -s 1M /dev/shm/big");
        Assert.True(await shm.IsStaleAsync(big.Id, cancellationToken: Token));
        Assert.Equal(content, big.ReadAll());
        var shrunk = await shm.RefreshAsync(big.Id, cancellationToken: Token);
        Assert.NotSame(big, shrunk);
        Assert.True(big.IsReleased);
        Assert.Equal(big.Id, shrunk.Id);
        Assert.Equal(2u, shrunk.Generation);
        Assert.Equal(1UL << 20, shrunk.Size);
        SameBytes(content.AsSpan(0, 1 << 20), shrunk.ReadAll());
        // And grows again: zeros after what was left
        await Sh(machine, "truncate -s 2M /dev/shm/big");
        Assert.True(await shm.IsStaleAsync(big.Id, cancellationToken: Token));
        var grown = await shm.RefreshAsync(big.Id, cancellationToken: Token);
        Assert.Equal(3u, grown.Generation);
        Assert.Equal(2UL << 20, grown.Size);
        byte[] expected = new byte[2 << 20];
        content.AsSpan(0, 1 << 20).CopyTo(expected);
        Assert.Equal(expected, grown.ReadAll());
        Assert.Equal(await GuestSha(machine, "/dev/shm/big"), Sha(expected));
        // A refresh that is forced takes the pages again though nothing changed
        var forced = await shm.RefreshAsync(big.Id, force: true, cancellationToken: Token);
        Assert.Equal(4u, forced.Generation);
        Assert.True(grown.IsReleased);
        Assert.Equal(expected, forced.ReadAll());

        // What is not a regular shmem file of /dev/shm is refused
        await Sh(machine, "mkdir /dev/shm/dir && ln -s big /dev/shm/link && mkfifo /dev/shm/fifo && touch /dev/shm/pv && mount --bind /proc/version /dev/shm/pv && echo x > /tmp/notshm");
        foreach (var (name, code) in ((string, string)[])[("../x", "EINVAL"), ("../../tmp/notshm", "EINVAL"), ("dir/x", "EINVAL"), ("..", "EINVAL"),
            ("", "EINVAL"), ("dir", "EISDIR"), ("link", "EINVAL"), ("fifo", "EINVAL"), ("pv", "EOPNOTSUPP"), ("missing", "ENOENT"), (new string('x', 256), "ENAMETOOLONG")])
            Assert.Equal(code, (await Assert.ThrowsAsync<ShmException>(() => shm.OpenAsync(name, cancellationToken: Token))).Code);
        Assert.Equal("ENOENT", (await Assert.ThrowsAsync<ShmException>(() => shm.RefreshAsync(987654, cancellationToken: Token))).Code);
        Assert.Equal("ENOENT", (await Assert.ThrowsAsync<ShmException>(() => shm.IsStaleAsync(987654, cancellationToken: Token))).Code);

        // The same file twice is two exports of the same pages
        var again = await shm.OpenAsync("big", cancellationToken: Token);
        Assert.NotEqual(forced.Id, again.Id);
        again.Write(0, "again"u8);
        var head = new byte[5];
        forced.Read(0, head);
        Assert.Equal("again"u8, head);

        var statistics = shm.Statistics;
        Assert.Equal(3, statistics.Exports);
        Assert.Equal((7, 1), (statistics.Attaches, statistics.Detaches));
        Assert.True(statistics.Failed >= 12 && statistics.Requests > statistics.Failed + 10, statistics.ToString());
        Assert.Equal(cpus, machine.CpusStarted);

        await machine.StopAsync();
        Assert.True(again.IsReleased);
        Assert.Equal("ECONNABORTED", (await Assert.ThrowsAsync<ShmException>(() => shm.OpenAsync("big", cancellationToken: Token))).Code);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task TheHostReadsAndWritesWhatAGuestProgramExports(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { EnableShm = true, Cpus = cpus, UseKernelAssembly = saved });
        await machine.StartAsync(Token);
        var shm = Assert.IsType<ShmDevice>(machine.Shm);
        var attached = new List<uint>();
        var detached = new List<uint>();
        shm.Attached += e => { lock (attached) attached.Add(e.Id); };
        shm.Detached += id => { lock (detached) detached.Add(id); };

        // A memfd: the export is announced before the guest's ioctl returns
        const int Size = 300_000;
        // (on any CPU: programs are started until each CPU has run one, a few times at most)
        var ran = new HashSet<string>();
        for (int round = 0; round < 8 && ran.Count < cpus; round++)
        {
            await using var memfd = await machine.SpawnAsync("kwbox", ["shm", "memfd", $"{Size}", "7"], cancellationToken: Token);
            var lines = new StreamReader(memfd.StandardOutput);
            var said = Exported().Match(await ReadLine(lines));
            Assert.True(said.Success);
            uint id = uint.Parse(said.Groups[1].Value);
            Assert.Equal($"{Size}", said.Groups[2].Value);
            Assert.Equal("74", said.Groups[3].Value);
            var export = Assert.IsType<ShmExport>(shm.Find(id));
            Assert.True(export.Guest);
            Assert.True(export.Writable);
            Assert.Equal((ulong)Size, export.Size);
            Assert.Equal(74, export.Pages);
            byte[] data = export.ReadAll();
            Assert.Equal(Pattern(Size, 7), data);
            Assert.Equal(said.Groups[4].Value, Fnv(data));
            lock (attached) Assert.Contains(id, attached);
            ran.Add((await Sh(machine, $"cut -d' ' -f39 /proc/{memfd.Pid}/stat")).Trim());

            // The guest sees the host's write in its memfd
            byte[] patch = Pattern(70_000, 3);
            export.Write(5000, patch);
            patch.CopyTo(data, 5000);
            await memfd.StandardInput.WriteAsync("\n"u8.ToArray(), Token);
            Assert.Equal($"kwshm: fnv={Fnv(data)} size={Size}", await ReadLine(lines));

            // The guest's exports are the guest's to release, and its file's size is followed by a refresh
            Assert.Equal("EPERM", (await Assert.ThrowsAsync<ShmException>(() => RequestClose(shm, id))).Code);
            Assert.False(await shm.IsStaleAsync(id, cancellationToken: Token));
            await memfd.StandardInput.WriteAsync("truncate 8192\n\n"u8.ToArray(), Token);
            Assert.Equal($"kwshm: fnv={Fnv(data.AsSpan(0, 8192))} size=8192", await ReadLine(lines));
            Assert.True(await shm.IsStaleAsync(id, cancellationToken: Token));
            var smaller = await shm.RefreshAsync(id, cancellationToken: Token);
            Assert.True(export.IsReleased);
            Assert.Equal(8192UL, smaller.Size);
            Assert.Equal(2u, smaller.Generation);
            SameBytes(data.AsSpan(0, 8192), smaller.ReadAll());

            // The export dies with the /dev/kwshm file that made it
            await memfd.StandardInput.WriteAsync("q\n"u8.ToArray(), Token);
            Assert.Equal(0, (await memfd.Exited.WaitAsync(Wait, Token)).ExitCode);
            Assert.True(smaller.IsReleased);
            Assert.Null(shm.Find(id));
            lock (detached) Assert.Contains(id, detached);
        }

        // A range of an unlinked file, read-only for the host, released by the ioctl while the program runs
        await Sh(machine, "dd if=/dev/urandom of=/dev/shm/ranged bs=65536 count=4 2>/dev/null");
        var whole = await shm.OpenAsync("ranged", cancellationToken: Token);
        await using var range = await machine.SpawnAsync("kwbox", ["shm", "export", "/dev/shm/ranged", "-u", "-r", "-o", "8192", "-l", "50000"], cancellationToken: Token);
        var output = new StreamReader(range.StandardOutput);
        var ranged = Exported().Match(await ReadLine(output));
        Assert.True(ranged.Success);
        Assert.Equal(("50000", "13"), (ranged.Groups[2].Value, ranged.Groups[3].Value));
        var view = Assert.IsType<ShmExport>(shm.Find(uint.Parse(ranged.Groups[1].Value)));
        Assert.True(view.Guest);
        Assert.False(view.Writable);
        Assert.Equal(50000UL, view.Size);
        SameBytes(whole.ReadAll().AsSpan(8192, 50000), view.ReadAll());
        Assert.Equal(ranged.Groups[4].Value, Fnv(view.ReadAll()));
        Assert.Equal("EACCES", Assert.Throws<ShmException>(() => view.Write(0, [1])).Code);
        whole.Write(8192 + 40000, "seen through the other export"u8);
        var seen = new byte[29];
        view.Read(40000, seen);
        Assert.Equal("seen through the other export"u8, seen);
        await range.StandardInput.WriteAsync("release\n"u8.ToArray(), Token);
        Assert.Equal("kwshm: released", await ReadLine(output));
        Assert.True(view.IsReleased);
        Assert.Null(shm.Find(view.Id));
        Assert.False(whole.IsReleased);
        // (a second release finds nothing: the program fails)
        await range.StandardInput.WriteAsync("release\n"u8.ToArray(), Token);
        Assert.Equal(1, (await range.Exited.WaitAsync(Wait, Token)).ExitCode);

        // What the ioctl refuses: a file that is not shmem, a range outside the file, an offset inside a page
        var refused = await machine.ExecuteAsync("sh", ["-c", """
            echo x > /dev/shm/small
            kwbox shm export /proc/version < /dev/null
            kwbox shm export /dev/shm/small -l 4097 < /dev/null
            kwbox shm export /dev/shm/small -o 100 < /dev/null
            kwbox shm export /dev/shm/small -o 4096 < /dev/null
            kwbox shm export /dev/shm/small -o 0 -l 2 < /dev/null
            """.ReplaceLineEndings("\n")], cancellationToken: Token);
        Assert.Equal(4, Regex.Count(refused.StandardError, "kwshm: (open|export): (Invalid argument|Permission denied|Read-only file system)"));
        Assert.Matches(@"^kwshm: id=\d+ size=2 pages=1 fnv=[0-9a-f]{8}\n$", refused.StandardOutput);
        Assert.Equal(1, shm.Statistics.Exports);
        Assert.Equal(cpus, machine.CpusStarted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARestoredKernelKeepsItsExports(int cpus)
    {
        using var data = new MemoryStream();
        uint id;
        byte[] content;
        await using (var machine = BootedMachine.CreateOrSkip(o => o with { EnableShm = true, Cpus = cpus }))
        {
            await machine.StartAsync(Token);
            await Sh(machine, "dd if=/dev/urandom of=/dev/shm/kept bs=4096 count=40 2>/dev/null");
            var kept = await machine.Shm!.OpenAsync("kept", cancellationToken: Token);
            id = kept.Id;
            content = kept.ReadAll();
            var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            snapshot.WriteTo(data);
        }
        data.Position = 0;
        var saved = KernelSnapshot.ReadFrom(data);
        Assert.Equal(id, Assert.Single(saved.Devices.Shm!.Exports).Id);

        await using var restored = BootedMachine.CreateOrSkip(o => o with { EnableShm = true, Cpus = cpus, Restore = saved });
        await restored.StartAsync(Token);
        var shm = restored.Shm!;
        Assert.True(shm.Ready);
        // The export is the host's again without the kernel announcing it, and the kernel still holds its pages
        var export = Assert.IsType<ShmExport>(shm.Find(id));
        Assert.Equal(content, export.ReadAll());
        Assert.Equal(await GuestSha(restored, "/dev/shm/kept"), Sha(content));
        Assert.False(await shm.IsStaleAsync(id, cancellationToken: Token));
        export.Write(4000, "after the restore"u8);
        "after the restore"u8.CopyTo(content.AsSpan(4000));
        Assert.Equal(await GuestSha(restored, "/dev/shm/kept"), Sha(content));
        // The driver goes on where the snapshot's left: the next page list of the export, the next id
        var refreshed = await shm.RefreshAsync(id, force: true, cancellationToken: Token);
        Assert.Equal(2u, refreshed.Generation);
        Assert.Equal(content, refreshed.ReadAll());
        var other = await shm.CreateAsync("other", 4096, cancellationToken: Token);
        Assert.NotEqual(id, other.Id);
        await using var memfd = await restored.SpawnAsync("kwbox", ["shm", "memfd", "8192", "1"], cancellationToken: Token);
        var said = Exported().Match(await ReadLine(new StreamReader(memfd.StandardOutput)));
        Assert.True(said.Success);
        Assert.Equal(Pattern(8192, 1), shm.Find(uint.Parse(said.Groups[1].Value))!.ReadAll());
        await shm.CloseAsync(id, cancellationToken: Token);
        Assert.Null(shm.Find(id));
        Assert.Equal(cpus, restored.CpusStarted);
    }

    /// <summary>
    /// Pages past 4 GiB, which only a kernel whose memory is a memory64 one has: an export's page list names them
    /// whole (upstream's driver lists 32-bit addresses, as its lowered kernel has).
    /// </summary>
    [Fact]
    public async Task AnExportsPagesMayLiePast4GiB()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        Assert.SkipUnless(Environment.Is64BitProcess, "a 32-bit process cannot have the memory");
        Assert.SkipUnless(WasmModule.OpenWithoutCode(File.ReadAllBytes(kernel)).IsMemory64, "the kernel's memory is a 32-bit one");
        Assert.SkipUnless(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 8L << 30, "the files may take more than 4 GiB of the host's memory");
        // 2 GiB of the memory is past 4 GiB (of a little more than 4 GiB, Linux's own tables take most of that part)
        await using var machine = BootedMachine.CreateOrSkip(o => o with { EnableShm = true, MemoryMiB = 6144 });
        await machine.StartAsync(Token);
        var shm = machine.Shm!;

        // Linux hands out its memory in the order of its free lists, usually some of the end with the first file.
        // Files of more than the 4 GiB below must have a page past them
        await Sh(machine, "mount -o remount,size=100% /dev/shm");
        ShmExport? high = null;
        string path = "";
        for (int i = 0; i < 18 && high is null; i++)
        {
            path = $"/dev/shm/fill{i}";
            await Sh(machine, $"dd if=/dev/zero of={path} bs=1M count=256 2>/dev/null");
            var export = await shm.OpenAsync($"fill{i}", cancellationToken: Token);
            if (export.PageList.Any(page => page >= 1UL << 32)) high = export;
            else await shm.CloseAsync(export.Id, cancellationToken: Token);
        }
        Assert.NotNull(high);

        // The host writes those pages and the guest reads them, and the other way around
        int at = Array.FindIndex(high.PageList, page => page >= 1UL << 32);
        int pages = Math.Min(3, high.Pages - at);
        byte[] patch = Pattern(pages * 4096, 11);
        high.Write((ulong)at * 4096, patch);
        Assert.Equal(Sha(patch), (await Sh(machine, $"dd if={path} bs=4096 skip={at} count={pages} 2>/dev/null | sha256sum"))[..64]);
        await Sh(machine, $"dd if=/dev/urandom of={path} bs=4096 seek={at} count={pages} conv=notrunc 2>/dev/null");
        Assert.Equal(await GuestSha(machine, path), Sha(high.ReadAll()));
    }

    private static async Task<string> Sh(LinuxMachine machine, string script)
    {
        var r = await machine.ExecuteAsync("sh", ["-c", script], cancellationToken: Token);
        Assert.True(r.ExitCode == 0, $"{script}: {r.Status} {r.StandardError}");
        return r.StandardOutput;
    }

    private static async Task<string> GuestSha(LinuxMachine machine, string path) => (await Sh(machine, $"sha256sum {path}"))[..64];

    private static async Task<int> GuestKilobytes(LinuxMachine machine, string path) => int.Parse((await Sh(machine, $"du -k {path}")).Split('\t')[0]);

    private static void SameBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
        => Assert.True(expected.SequenceEqual(actual), $"{actual.Length} bytes differ from the {expected.Length} expected");

    private static string Sha(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static async Task<string> ReadLine(StreamReader reader)
        => await reader.ReadLineAsync(Token).AsTask().WaitAsync(Wait, Token) ?? throw new EndOfStreamException("the guest program's output ended");

    // (ShmDevice.CloseAsync leaves an export it does not know alone; the kernel is asked through it for one it knows)
    private static Task RequestClose(ShmDevice shm, uint id) => shm.CloseAsync(id, cancellationToken: Token);

    /// <summary>kwbox shm's test pattern: byte i is x >> 24 of x = x * 1103515245 + 12345, x starting at the seed.</summary>
    private static byte[] Pattern(int length, uint seed)
    {
        var data = new byte[length];
        uint x = seed;
        for (int i = 0; i < length; i++) data[i] = (byte)((x = x * 1103515245u + 12345u) >> 24);
        return data;
    }

    /// <summary>FNV-1a 32 as kwbox shm prints it.</summary>
    private static string Fnv(ReadOnlySpan<byte> data)
    {
        uint h = 2166136261u;
        foreach (byte b in data) h = (h ^ b) * 16777619u;
        return h.ToString("x8");
    }

    [GeneratedRegex(@"^kwshm: id=(\d+) size=(\d+) pages=(\d+) fnv=([0-9a-f]{8})$")]
    private static partial Regex Exported();
}
