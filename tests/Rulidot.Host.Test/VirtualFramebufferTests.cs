using System.Buffers.Binary;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

public class VirtualFramebufferTests
{
    private const int Xrgb8888 = 0x34325258;

    private sealed class Driver(KernelHostServices services)
    {
        private readonly Func<string, Delegate> _resolve = services.For("rulidot_fb", 0)!;
        public int Init() => ((Func<int>)_resolve("Init"))();
        public (int Width, int Height) Mode()
        {
            uint mode = (uint)((Func<int>)_resolve("Mode"))();
            return ((int)(mode >> 16), (int)(mode & 0xffff));
        }
        public (int Width, int Height) Attach(long pixels, int width, int height, int stride, int format = Xrgb8888)
        {
            uint mm = (uint)((Func<long, int, int, int, int, int>)_resolve("Attach"))(pixels, width, height, stride, format);
            return ((int)(mm >> 16), (int)(mm & 0xffff));
        }
    }

    private static (VirtualFramebuffer?, Driver) Create(LinearMemory memory, FramebufferOptions? options, List<string>? log = null)
    {
        var services = new KernelHostServices();
        var framebuffer = options is null ? null : new VirtualFramebuffer(options, () => memory, message => log?.Add(message));
        VirtualFramebuffer.RegisterServices(services, framebuffer);
        return (framebuffer, new Driver(services));
    }

    [Fact]
    public void AMachineWithoutAFramebufferAnswersTheDriverThatThereIsNoDisplay()
    {
        using var memory = LinearMemory.Allocate(1);
        var services = new KernelHostServices();
        VirtualFramebuffer.RegisterServices(services, null);
        Assert.Null(services.For("rulidot_fb", 1));
        var driver = new Driver(services);
        Assert.Equal(-19, driver.Init());
        // A restored kernel whose driver has pixels is answered without a device
        Assert.Equal((0, 0), driver.Mode());
        Assert.Equal((0, 0), driver.Attach(4096, 64, 64, 256));
        Assert.Throws<MissingMethodException>(() => services.For("rulidot_fb", 0)!("Close"));
        Assert.Throws<ArgumentException>(() => services.Register("rulidot_fb", 0, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void TheDriverGetsTheSizeWantedAndTheHostReadsThePixelsWhileTheyAreAttached()
    {
        using var memory = LinearMemory.Allocate(1);
        var (framebuffer, driver) = Create(memory, new FramebufferOptions());
        Assert.NotNull(framebuffer);
        var changes = new List<FramebufferMode?>();
        framebuffer.ModeChanged += changes.Add;
        Assert.Equal(0, driver.Init());
        Assert.Equal((0, 0), driver.Mode()); // the driver's default
        Assert.Null(framebuffer.Mode);
        byte[] copy = new byte[64];
        Assert.False(framebuffer.TryCopyPixels(copy, out _));
        Assert.False(framebuffer.TryCopyRgba(copy, out _));

        framebuffer.SetSize(1920, 1080, 96);
        Assert.Equal((1920, 1080), driver.Mode());

        // Three rows of two pixels with four bytes of padding each
        const ulong Pixels = 8192;
        for (int i = 0; i < 36; i++) memory.WriteU8(Pixels + (ulong)i, (byte)(i + 1));
        memory.WriteU32(Pixels, 0x00112233);
        memory.WriteU32(Pixels + 28, 0xffa0b0c0);
        // Shown 360 times as large in the 1920x1080 pixels wanted, at 96 of them per inch
        Assert.Equal((191, 286), driver.Attach((long)Pixels, 2, 3, 12));
        var mode = new FramebufferMode(2, 3, 12, VirtualFramebuffer.Xrgb8888);
        Assert.Equal(mode, framebuffer.Mode);
        Assert.Equal([mode], changes);

        Assert.False(framebuffer.TryCopyPixels(copy.AsSpan(0, 35), out var reported));
        Assert.Equal(mode, reported);
        Assert.True(framebuffer.TryCopyPixels(copy, out reported));
        Assert.Equal(mode, reported);
        Assert.Equal(memory.GetSpan(Pixels, 36).ToArray(), copy[..36]);

        byte[] rgba = new byte[24];
        Assert.False(framebuffer.TryCopyRgba(rgba.AsSpan(0, 23), out _));
        Assert.True(framebuffer.TryCopyRgba(rgba, out reported));
        Assert.Equal(mode, reported);
        // B, G, R, X in the guest become R, G, B and an opaque alpha. The padding is left out.
        Assert.Equal([0x11, 0x22, 0x33, 0xff], rgba[..4]);
        Assert.Equal([7, 6, 5, 0xff], rgba[4..8]);
        Assert.Equal([15, 14, 13, 0xff], rgba[8..12]);
        Assert.Equal([0xa0, 0xb0, 0xc0, 0xff], rgba[20..24]);

        Assert.Equal((0, 0), driver.Attach(0, 0, 0, 0, 0));
        Assert.Null(framebuffer.Mode);
        Assert.Equal([mode, null], changes);
        Assert.False(framebuffer.TryCopyPixels(copy, out _));
        Assert.Equal((1L, 1L), framebuffer.Statistics);
    }

    [Theory]
    [InlineData(640, 480, 96, 640, 480, 169, 127)] // 640 pixels at 96 per inch are 169 mm
    [InlineData(1920, 1080, 96, 960, 540, 508, 286)] // a divided mode is shown at the size wanted
    [InlineData(800, 800, 100, 400, 200, 203, 102)] // and fitted with its aspect kept
    [InlineData(0, 0, 96, 640, 480, 169, 127)] // the default size
    [InlineData(640, 480, 0, 640, 480, 0, 0)] // unknown without a density
    [InlineData(640, 480, 0.001, 640, 480, 65535, 65535)]
    public void ThePhysicalSizeIsTheModeFittedIntoTheSizeWanted(int wantedWidth, int wantedHeight, double dpi, int width, int height, int mmWidth, int mmHeight)
    {
        using var memory = LinearMemory.Allocate(40);
        var (_, driver) = Create(memory, new FramebufferOptions { Width = wantedWidth, Height = wantedHeight, Dpi = dpi });
        driver.Mode();
        Assert.Equal((mmWidth, mmHeight), driver.Attach(65536, width, height, width * 4));
    }

    [Fact]
    public void ARestoredKernelIsShownAtThisHostsSize()
    {
        using var memory = LinearMemory.Allocate(1);
        var (framebuffer, driver) = Create(memory, new FramebufferOptions { Width = 320, Height = 16, Dpi = 25.4 });
        // No first open in this host: the driver of a restored kernel only says where its pixels are.
        Assert.Equal((320, 16), driver.Attach(4096, 320, 16, 1280));
        Assert.Equal(new FramebufferMode(320, 16, 1280, VirtualFramebuffer.Xrgb8888), framebuffer!.Mode);
    }

    [Fact]
    public void UnusablePixelsAreRefusedAndNothingIsReadAfterTheKernelExits()
    {
        using var memory = LinearMemory.Allocate(1);
        var log = new List<string>();
        var (framebuffer, driver) = Create(memory, new FramebufferOptions { Dpi = 96 }, log);
        long size = (long)memory.Size;
        Assert.Equal((0, 0), driver.Attach(4096, 16, 16, 64, format: 0x34324752)); // RG24
        Assert.Equal((0, 0), driver.Attach(4096, 16, 16, 63)); // rows shorter than their pixels
        Assert.Equal((0, 0), driver.Attach(4098, 16, 16, 64)); // not aligned
        Assert.Equal((0, 0), driver.Attach(size - 1020, 16, 16, 64)); // past the end of the memory
        Assert.Equal((0, 0), driver.Attach(size + 4096, 16, 16, 64));
        Assert.Equal((0, 0), driver.Attach(-4096, 16, 16, 64));
        Assert.Equal((0, 0), driver.Attach(4096, -16, 16, 64));
        Assert.Equal((0, 0), driver.Attach(4096, 16, int.MaxValue, 1 << 20));
        Assert.Equal(8, log.Count);
        Assert.All(log, line => Assert.Contains("unusable pixels", line));
        Assert.Null(framebuffer!.Mode);

        Assert.NotEqual((0, 0), driver.Attach(size - 1024, 16, 16, 64)); // the last bytes of the memory
        framebuffer.ModeChanged += _ => throw new InvalidOperationException("handler");
        Assert.NotEqual((0, 0), driver.Attach(4096, 16, 16, 64));
        Assert.Contains("handler", log[^1]);
        byte[] copy = new byte[1024];
        Assert.True(framebuffer.TryCopyPixels(copy, out _));

        framebuffer.Close();
        Assert.Null(framebuffer.Mode);
        Assert.False(framebuffer.TryCopyPixels(copy, out _));
        Assert.Equal((0, 0), driver.Attach(4096, 16, 16, 64));
        Assert.Null(framebuffer.Mode);
    }

    [Fact]
    public void SizesAreChecked()
    {
        using var memory = LinearMemory.Allocate(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(memory, new FramebufferOptions { Width = -1, Height = 480 }));
        Assert.Throws<ArgumentException>(() => Create(memory, new FramebufferOptions { Width = 640 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(memory, new FramebufferOptions { Dpi = double.NaN }));
        var (framebuffer, driver) = Create(memory, new FramebufferOptions { Width = 100000, Height = 70000 });
        Assert.Equal((65535, 65535), driver.Mode());
        Assert.Throws<ArgumentException>(() => framebuffer!.SetSize(0, 480));
        Assert.Throws<ArgumentOutOfRangeException>(() => framebuffer!.SetSize(640, 480, double.PositiveInfinity));
        Assert.Equal((65535, 65535), driver.Mode());
        framebuffer!.SetSize(0, 0);
        Assert.Equal((0, 0), driver.Mode());
    }

    [Fact]
    public void ASnapshotSaysWhetherItsMachineHadAFramebuffer()
    {
        var with = new DeviceSnapshots { Framebuffer = true };
        var without = new DeviceSnapshots();
        Assert.Null(with.Mismatch(false, false, default, false, false, false, false, input: false, framebuffer: true));
        Assert.Null(without.Mismatch(false, false, default, false, false, false, false, input: false, framebuffer: false));
        Assert.Null(without.Mismatch(false, false, default, false, false, false, false, input: false));
        Assert.Equal("the snapshot has a framebuffer device, which this machine is not given",
            with.Mismatch(false, false, default, false, false, false, false, input: false, framebuffer: false));
        Assert.Equal("the snapshot has a framebuffer device, which this machine is not given",
            with.Mismatch(false, false, default, false, false, false, false, input: false));
        Assert.Equal("the snapshot has no framebuffer device, but this machine is given one",
            without.Mismatch(false, false, default, false, false, false, false, input: false, framebuffer: true));
    }
}
