using System.Collections.Concurrent;
using System.Diagnostics;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The guest's camera (rulidot-cam, docs/kernel-modules.md) with the real kernel: the base shell reads frames of
/// /dev/video0 with read(), in the driver's default format.
/// </summary>
public class CameraTests
{
    // The driver's default format: planar 4:2:0, 640x480 at 30 frames a second
    private const int Width = 640, Height = 480, FrameBytes = Width * Height * 3 / 2;
    private static readonly CameraFormat Default = new(CameraPixelFormat.Yuv420, Width, Height, 30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A source whose frames are filled with their number (from <paramref name="first"/>), and which keeps the streams it is told of.</summary>
    private sealed class NumberedSource(int first = 1) : ICameraSource
    {
        private int _next = first;
        public ConcurrentQueue<CameraFormat?> Streams { get; } = new();
        public volatile bool HasFrame = true;

        public void OnStream(CameraFormat? format) => Streams.Enqueue(format);

        public bool ReadFrame(Span<byte> destination, CameraFormat format)
        {
            if (!HasFrame) return false;
            destination.Fill((byte)Math.Min(Interlocked.Increment(ref _next) - 1, 255));
            return true;
        }
    }

    private static async Task<LinuxMachine> BootAsync(ICameraSource? source, int cpus = 1, bool saved = true)
    {
        var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Camera = source, UseKernelAssembly = saved });
        await machine.StartAsync(Token);
        return machine;
    }

    // Frames of the default format, each read() one frame
    private static Task<GuestExecResult> ReadFramesAsync(LinuxMachine machine, int count)
        => machine.ExecuteAsync("dd", ["if=/dev/video0", $"bs={FrameBytes}", $"count={count}"], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(1) }, Token);

    [Fact]
    public async Task TheCameraIsThereWithASource()
    {
        await using var machine = await BootAsync(CameraSources.TestPattern());
        var r = await machine.ExecuteAsync("sh", ["-c", "cat /sys/class/video4linux/video0/name; dmesg | grep rulidot-cam; ls /dev/video0 /dev/v4l/by-path; cat /run/udev/data/c$(cat /sys/class/video4linux/video0/dev)"], cancellationToken: Token);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.StartsWith("rulidot-cam\n", r.StandardOutput);
        Assert.Contains("rulidot-cam: video0, YUV420, NV12, YUYV up to 1280x720 at 30 fps", r.StandardOutput);
        Assert.Contains("platform-rulidot-cam-video-index0", r.StandardOutput);
        Assert.Contains("E:ID_V4L_PRODUCT=Rulidot host camera", r.StandardOutput);
        Assert.NotNull(machine.Camera);
        Assert.False(machine.Camera.OffersH264);
        Assert.Null(machine.Camera.Format);
    }

    [Fact]
    public async Task AMachineWithoutACameraHasNoDevice()
    {
        await using var machine = await BootAsync(null);
        var r = await machine.ExecuteAsync("sh", ["-c", "ls /sys/class/video4linux /dev/video0 2>&1; dmesg | grep rulidot-cam"], cancellationToken: Token);
        Assert.DoesNotContain("video0\n", r.StandardOutput);
        Assert.Contains("rulidot-cam: no host camera", r.StandardOutput);
        Assert.Null(machine.Camera);
    }

    // (saved: the kernel's saved assembly, or the kernel compiled at startup with the modules beside the application)
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task AProgramReadsTheSourcesFramesInOrder(int cpus, bool saved)
    {
        var source = new NumberedSource();
        await using var machine = await BootAsync(source, cpus, saved);
        var started = Stopwatch.StartNew();
        var r = await ReadFramesAsync(machine, 4);
        Assert.True(r.ExitCode == 0, r.StandardError);
        byte[] frames = r.StandardOutputBytes;
        Assert.Equal(4 * FrameBytes, frames.Length);

        // Each frame is one of the source's, whole, and later ones follow earlier ones (a slow host skips some)
        int last = 0;
        for (int i = 0; i < 4; i++)
        {
            var frame = frames.AsSpan(i * FrameBytes, FrameBytes);
            int number = frame[0];
            Assert.False(frame.ContainsAnyExcept((byte)number), $"frame {i} is not one frame of the source");
            Assert.True(number > last, $"frame {i} is the source's {number} after {last}");
            last = number;
        }
        // Frames come by the kernel's clock: the fourth no sooner than three intervals after the first
        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(90), started.Elapsed.ToString());

        // The stream ran in the default format and stopped with the program
        Assert.Equal([Default, null], source.Streams);
        Assert.Null(machine.Camera!.Format);
        var stats = machine.Camera.Statistics;
        Assert.True(stats is { Starts: 1, Stops: 1, Frames: >= 4, Chunks: 0 }, stats.ToString());
    }

    [Fact]
    public async Task WithoutAFrameOfTheSourceTheGuestGetsABlackOne()
    {
        var source = new NumberedSource { HasFrame = false };
        await using var machine = await BootAsync(source);
        var r = await ReadFramesAsync(machine, 1);
        Assert.True(r.ExitCode == 0, r.StandardError);
        byte[] frame = r.StandardOutputBytes;
        Assert.Equal(FrameBytes, frame.Length);
        // BT.601 limited range black: luma 16, chroma 128
        Assert.False(frame.AsSpan(0, Width * Height).ContainsAnyExcept((byte)16));
        Assert.False(frame.AsSpan(Width * Height).ContainsAnyExcept((byte)128));
        Assert.True(machine.Camera!.Statistics.BlackFrames >= 1);
    }

    [Fact]
    public async Task ASnapshotTakenWhileStreamingGoesOnWithTheRestoredMachinesSource()
    {
        KernelSnapshot snapshot;
        var first = new NumberedSource();
        var machine = await BootAsync(first);
        await using (machine)
        {
            await BootedMachine.WaitForShellAsync(machine);
            // Read by the console's shell (programs run through vsock do not survive a restore) until it is stopped
            machine.SendConsoleInput($"dd if=/dev/video0 of=/dev/null bs={FrameBytes} count=1000000 &\r");
            var deadline = Stopwatch.StartNew();
            while (machine.Camera!.Statistics.Frames < 3 && deadline.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20, Token);
            Assert.Equal(Default, machine.Camera.Format);
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }
        Assert.Equal(new CameraSnapshot(false), snapshot.Devices.Camera);

        // The restored host was not told of the stream: the driver tells it with the first frame it asks for
        var second = new NumberedSource(first: 100);
        await using (var restored = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, Camera = second }))
        {
            await restored.StartAsync(Token);
            var waited = Stopwatch.StartNew();
            while (restored.Camera!.Statistics.Frames < 3 && waited.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20, Token);
            Assert.True(restored.Camera.Statistics.Frames >= 3, restored.Camera.Statistics.ToString());
            Assert.Equal(Default, restored.Camera.Format);
            Assert.Equal(Default, Assert.Single(second.Streams));

            // The reader ends, and the stream with it
            var r = await restored.ExecuteAsync("killall", ["dd"], cancellationToken: Token);
            Assert.True(r.ExitCode == 0, r.StandardError);
            waited.Restart();
            while (restored.Camera.Format is not null && waited.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20, Token);
            Assert.Null(restored.Camera.Format);
            Assert.Equal([Default, null], second.Streams);
        }

        // A machine without the camera cannot resume it
        await using var without = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot });
        var e = await Assert.ThrowsAsync<SnapshotException>(() => without.StartAsync(Token));
        Assert.Contains("camera", e.Message);
    }
}
