using System.Collections.Concurrent;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>The guest's /dev/fb0 on the C# framebuffer driver, with the host reading its pixels in place.</summary>
public class FramebufferTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FramebufferOptions Display = new() { Width = 320, Height = 200, Dpi = 96 };
    private static readonly FramebufferMode Mode = new(320, 200, 1280, VirtualFramebuffer.Xrgb8888);

    private static async Task<string> RunAsync(LinuxMachine machine, string script)
    {
        var result = await machine.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.StandardError}{result.StandardOutput}");
        return result.StandardOutput;
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(BootedMachine.CommandTimeout);
        try
        {
            while (!condition()) await Task.Delay(5, timeout.Token);
        }
        catch (OperationCanceledException) when (!Token.IsCancellationRequested)
        {
            Assert.Fail($"Timed out waiting for {what}");
        }
    }

    [Fact]
    public async Task WithoutADisplayTheGuestHasNoFramebuffer()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(Token);
        Assert.Null(machine.Framebuffer);
        string output = await RunAsync(machine, "cat /proc/fb; test ! -e /dev/fb0 && dmesg | grep rulidot-fb");
        Assert.Contains("rulidot-fb: no host display", output);
        Assert.DoesNotContain("0 rulidot-fb", output);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task TheHostReadsWhatAGuestProgramDrawsWhileItHasTheDeviceOpen(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { Framebuffer = Display, Cpus = cpus, UseKernelAssembly = saved });
        await machine.StartAsync(Token);
        var framebuffer = Assert.IsType<VirtualFramebuffer>(machine.Framebuffer);
        var modes = new ConcurrentQueue<FramebufferMode?>();
        framebuffer.ModeChanged += modes.Enqueue;

        // Registered on the platform bus, with the default mode and no memory until the first open
        string[] device = (await RunAsync(machine, """
            cat /proc/fb
            readlink /sys/class/graphics/fb0/device/subsystem
            cd /sys/class/graphics/fb0 && cat name virtual_size bits_per_pixel stride
            dmesg | grep -c 'rulidot-fb host display, mode chosen at open (up to 4096 KiB)'
            """)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("0 rulidot-fb", device[0]);
        Assert.EndsWith("/bus/platform", device[1]);
        Assert.Equal(["rulidot-fb", "640,480", "32", "2560", "1"], device[2..]);
        Assert.Null(framebuffer.Mode);
        byte[] pixels = new byte[Mode.Stride * Mode.Height];
        Assert.False(framebuffer.TryCopyPixels(pixels, out _));

        // A program draws the first pixel of two rows through write(2) and keeps the device open.
        var program = machine.ExecuteAsync("sh", ["-c", BootedMachine.Script("""
            exec 3<>/dev/fb0 || exit 9
            printf '\063\042\021\000' >&3
            head -c 1276 /dev/zero >&3
            printf '\001\002\003\004' >&3
            cat /sys/class/graphics/fb0/virtual_size /sys/class/graphics/fb0/stride
            while [ ! -e /tmp/fb-close ]; do usleep 10000; done
            """)], cancellationToken: Token);
        await UntilAsync(() => program.IsCompleted || (framebuffer.TryCopyPixels(pixels, out _) && pixels[1280] == 1), "the guest's pixels");
        Assert.False(program.IsCompleted, "The guest program could not open /dev/fb0");
        Assert.Equal(Mode, framebuffer.Mode);
        Assert.True(framebuffer.TryCopyPixels(pixels, out var mode));
        Assert.Equal(Mode, mode);
        Assert.Equal([0x33, 0x22, 0x11, 0, 0, 0, 0, 0], pixels[..8]);
        Assert.Equal([1, 2, 3, 4, 0, 0, 0, 0], pixels[1280..1288]);
        Assert.True(pixels.AsSpan(1288).IndexOfAnyExcept((byte)0) < 0, "The rest of a new buffer is zero");
        byte[] rgba = new byte[320 * 200 * 4];
        Assert.True(framebuffer.TryCopyRgba(rgba, out _));
        Assert.Equal([0x11, 0x22, 0x33, 0xff], rgba[..4]);
        Assert.Equal([3, 2, 1, 0xff], rgba[1280..1284]);

        // One program at a time has the display.
        await RefusedAsBusyAsync(machine);

        await RunAsync(machine, "touch /tmp/fb-close");
        var ended = await program;
        Assert.True(ended.ExitCode == 0, ended.StandardError);
        Assert.Equal("320,200\n1280\n", ended.StandardOutput);
        await UntilAsync(() => framebuffer.Mode is null, "the last close");
        Assert.False(framebuffer.TryCopyPixels(pixels, out _));
        Assert.Equal([Mode, null], modes);
        Assert.Equal((1L, 1L), framebuffer.Statistics);
        Assert.Equal(cpus, machine.CpusStarted);
    }

    /// <summary>artifacts/guest/fbmap/fbmap (eng/build-guest-fbmap.sh), found above the test's directory; null: not built.</summary>
    private static byte[]? MappingProgram()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "artifacts", "guest", "fbmap", "fbmap");
            if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
        }
        return null;
    }

    private static async Task RefusedAsBusyAsync(LinuxMachine machine)
    {
        var second = await machine.ExecuteAsync("sh", ["-c", "exec 4</dev/fb0"], cancellationToken: Token);
        Assert.NotEqual(0, second.ExitCode);
        Assert.Contains("busy", second.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    // The guest's program (tests/guest/fbmap) checks in the guest what a mapping may reach and that another size is
    // refused while a mapping lasts, or while a write or a read of the pixels sleeps in a page fault. The host reads
    // what it draws through its mappings.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AProgramDrawsThroughAMappingWhichOutlivesItsDescriptor(int cpus)
    {
        byte[]? program = MappingProgram();
        Assert.SkipWhen(program is null, "the guest's check of the mapped framebuffer was not built (eng/build-guest-fbmap.sh)");
        await using var machine = BootedMachine.CreateOrSkip(o => o with { Framebuffer = Display, Cpus = cpus });
        await machine.StartAsync(Token);
        var framebuffer = Assert.IsType<VirtualFramebuffer>(machine.Framebuffer);
        var modes = new ConcurrentQueue<FramebufferMode?>();
        framebuffer.ModeChanged += modes.Enqueue;
        var put = await machine.ExecuteAsync("sh", ["-c", "cat > /tmp/fbmap && chmod +x /tmp/fbmap"], new GuestProcessOptions { StandardInput = program }, Token);
        Assert.True(put.ExitCode == 0, put.StandardError);

        var run = machine.ExecuteAsync("/tmp/fbmap", cancellationToken: Token);
        async Task UntilDrawnAsync(FramebufferMode mode, byte[] pixels, int marker)
        {
            await UntilAsync(() => run.IsCompleted || (framebuffer.Mode == mode && framebuffer.TryCopyPixels(pixels, out _)
                && pixels.AsSpan(marker, 4).SequenceEqual<byte>([0xaa, 0x55, 0xaa, 0])), $"the picture of {mode.Width}x{mode.Height}");
            if (run.IsCompleted) Assert.Fail($"fbmap's check {(await run).ExitCode} failed");
        }

        // First the program changed the mode after a write and after a read, each time refused during the copy.
        // Then two mappings, of the whole picture and of its last page, and the descriptor
        var small = new FramebufferMode(128, 128, 512, VirtualFramebuffer.Xrgb8888);
        byte[] pixels = new byte[Mode.Stride * Mode.Height];
        await UntilDrawnAsync(Mode, pixels, 4);
        Assert.Equal([0x33, 0x22, 0x11, 0], pixels[..4]);
        Assert.Equal([1, 2, 3, 4], pixels[1280..1284]);
        Assert.Equal([0xef, 0xcd, 0xab, 0], pixels[(62 * 4096)..(62 * 4096 + 4)]);
        await RefusedAsBusyAsync(machine);
        Assert.Equal([Mode, small, Mode, small, Mode], modes);

        // The program unmapped both, set 400x300, mapped the new pixels and closed its descriptor: the mapping alone
        // keeps the display.
        var larger = new FramebufferMode(400, 300, 1600, VirtualFramebuffer.Xrgb8888);
        await RunAsync(machine, "touch /tmp/fb-a");
        pixels = new byte[larger.Stride * larger.Height];
        await UntilDrawnAsync(larger, pixels, 0);
        Assert.Equal([0x66, 0x55, 0x44, 0], pixels[^4..]);
        Assert.True(pixels.AsSpan(4, pixels.Length - 8).IndexOfAnyExcept((byte)0) < 0, "The rest of a new buffer is zero");
        await RefusedAsBusyAsync(machine);

        await RunAsync(machine, "touch /tmp/fb-b");
        var ended = await run;
        Assert.True(ended.ExitCode == 0, $"fbmap's check {ended.ExitCode} failed");
        await UntilAsync(() => framebuffer.Mode is null, "the unmapping");
        Assert.Equal([Mode, small, Mode, small, Mode, larger, null], modes);
        Assert.Equal((6L, 1L), framebuffer.Statistics);
        await RunAsync(machine, "exec 4</dev/fb0");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AProgramSetsItsOwnSizeAndTheNextStartsFromTheHosts(int cpus)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { Framebuffer = Display, Cpus = cpus });
        await machine.StartAsync(Token);
        var framebuffer = Assert.IsType<VirtualFramebuffer>(machine.Framebuffer);
        var modes = new ConcurrentQueue<FramebufferMode?>();
        framebuffer.ModeChanged += modes.Enqueue;

        // A program that has the device to itself gets the size it asks for, fitted to the driver's limits
        // (always 32 bits a pixel, at most 4096 a side and 4 MiB), and the next program starts from the host's size.
        string geometry = await RunAsync(machine, "fbset -g 800 600 800 600 16 && fbset -g 5000 64 5000 64 32 && fbset -g 2048 1024 2048 1024 32 && fbset");
        Assert.Contains("geometry 320 200 320 200 32", geometry);
        Assert.Equal(
        [
            Mode, new FramebufferMode(800, 600, 3200, VirtualFramebuffer.Xrgb8888), null,
            Mode, new FramebufferMode(4096, 64, 16384, VirtualFramebuffer.Xrgb8888), null,
            Mode, new FramebufferMode(1024, 512, 4096, VirtualFramebuffer.Xrgb8888), null,
            Mode, null,
        ], modes);
        Assert.Equal((7L, 4L), framebuffer.Statistics);

        // The host offers another size from the next first open on.
        framebuffer.SetSize(1024, 768);
        Assert.Contains("geometry 1024 768 1024 768 32", await RunAsync(machine, "fbset"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARestoredMachineReadsThePixelsOfAnOpenDevice(int cpus)
    {
        using var data = new MemoryStream();
        await using (var machine = BootedMachine.CreateOrSkip(o => o with { Framebuffer = Display, Cpus = cpus }))
        {
            await machine.StartAsync(Token);
            // A program of its own session, which outlives the connection that started it
            await RunAsync(machine, """
                setsid sh -c 'exec 3<>/dev/fb0 && printf "\141\142\143\144" >&3 && while [ ! -e /tmp/fb-close ]; do usleep 10000; done' </dev/null >/dev/null 2>&1 &
                """);
            byte[] before = new byte[Mode.Stride * Mode.Height];
            await UntilAsync(() => machine.Framebuffer!.TryCopyPixels(before, out _) && before[3] == 0x64, "the guest's pixels");
            var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            snapshot.WriteTo(data);
        }
        data.Position = 0;
        var saved = KernelSnapshot.ReadFrom(data);
        Assert.True(saved.Devices.Framebuffer);
        await using (var mismatch = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Restore = saved }))
        {
            var error = await Assert.ThrowsAsync<SnapshotException>(() => mismatch.StartAsync(Token));
            Assert.Contains("framebuffer", error.Message);
        }

        // The restored driver tells the new host where the pixels are, before any guest program runs again.
        var modes = new ConcurrentQueue<FramebufferMode?>();
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Framebuffer = Display with { Dpi = 0 }, Restore = saved });
        var framebuffer = Assert.IsType<VirtualFramebuffer>(restored.Framebuffer);
        framebuffer.ModeChanged += modes.Enqueue;
        await restored.StartAsync(Token);
        await UntilAsync(() => framebuffer.Mode is not null, "the restored driver");
        byte[] pixels = new byte[Mode.Stride * Mode.Height];
        Assert.True(framebuffer.TryCopyPixels(pixels, out var mode));
        Assert.Equal(Mode, mode);
        Assert.Equal("abcd"u8.ToArray(), pixels[..4]);

        await RefusedAsBusyAsync(restored);
        await RunAsync(restored, "touch /tmp/fb-close");
        await UntilAsync(() => framebuffer.Mode is null, "the last close");
        Assert.Equal([Mode, null], modes);
        Assert.Contains("geometry 320 200 320 200 32", await RunAsync(restored, "fbset"));
    }
}
