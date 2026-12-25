using System.Runtime.InteropServices;
using Avalonia;
using Rulidroid;
using SkiaSharp;

namespace Rulidot.Desktop.Avalonia.Test;

public class AndroidTextureTests
{
    [Fact]
    public void OnlyTheActiveGpuBackendEnablesTextures()
    {
        Assert.False(TextureDisplay.IsSupported(null, null));
        Assert.False(TextureDisplay.IsSupported(GRBackend.OpenGL, "bitmap"));
        Assert.False(TextureDisplay.IsSupported(GRBackend.OpenGL, "software"));
        Assert.False(TextureDisplay.IsSupported(GRBackend.Metal, "bitmap"));
        Assert.Equal(OperatingSystem.IsWindows(), TextureDisplay.IsSupported(GRBackend.OpenGL, null));
        Assert.Equal(OperatingSystem.IsWindows(), TextureDisplay.IsSupported(GRBackend.OpenGL, "angle"));
        Assert.Equal(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
            TextureDisplay.IsSupported(GRBackend.Metal, null));
    }

    [Fact]
    public void SharedMetalTexturesPreservePixelsThroughDeferredDraws()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
            "Requires an Apple silicon GPU");
        using var context = MetalDisplay.CreateContext();
        Assert.SkipUnless(context != null, "No Metal device");
        var size = new PixelSize(AndroidSession.Width, AndroidSession.Height);
        using var display = MetalDisplay.Create(size);
        Assert.NotNull(display);
        CheckDeferredDraws(context, display, size);
    }

    [Theory]
    [InlineData(AndroidSession.Width, AndroidSession.Height)]
    [InlineData(AndroidSession.Height, AndroidSession.Width)]
    public void AngleUploadsDeferredFramesInEitherOrientation(int width, int height)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows ANGLE");
        using var angle = AngleContext.TryCreate();
        Assert.SkipUnless(angle != null, "No D3D11 hardware device");
        using var current = angle.MakeCurrent();
        using var context = angle.CreateContext();
        Assert.NotNull(context);
        Assert.Equal(GRBackend.OpenGL, context.Backend);
        var size = new PixelSize(width, height);
        using var display = new AngleDisplay(size);
        CheckDeferredDraws(context, display, size);
    }

    private static void CheckDeferredDraws(GRContext context, TextureDisplay display, PixelSize size)
    {
        int width = size.Width, height = size.Height;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(context, false, info);
        using var pixels = new SKBitmap(info);

        TextureDisplay.DrawTexture Capture(uint color)
        {
            var frame = MemoryMarshal.Cast<byte, uint>(display.BeginFrame());
            Assert.Equal(width * height, frame.Length);
            frame.Fill(color);
            frame[^1] = 0xff00ff00;
            return Assert.IsType<TextureDisplay.DrawTexture>(display.CreateDraw(new Rect(0, 0, width, height)));
        }

        void Check(TextureDisplay.DrawTexture draw, SKColor color)
        {
            draw.Draw(surface.Canvas, context);
            Assert.True(surface.ReadPixels(info, pixels.GetPixels(), pixels.RowBytes, 0, 0));
            Assert.Equal(color, pixels.GetPixel(0, 0));
            Assert.Equal(SKColors.Lime, pixels.GetPixel(width - 1, height - 1));
        }

        using var red = Capture(0xff0000ff);
        using var blue = Capture(0xffff0000);
        using (var white = Capture(0xffffffff))
        {
            Assert.True(display.BeginFrame().IsEmpty);
            Assert.Null(display.CreateDraw(default));
            Check(white, SKColors.White);
        }
        // An upload failure would permanently switch back to bitmap here.
        using var black = Capture(0xff000000);
        display.Dispose();
        Check(blue, SKColors.Blue);
        Check(black, SKColors.Black);
        Check(red, SKColors.Red);
    }

    [Fact]
    public void MissingContextPreservesTheFrameAndSwitchesToBitmap()
    {
        using var display = new AngleDisplay(new PixelSize(3, 2));
        MemoryMarshal.Cast<byte, uint>(display.BeginFrame()).Fill(0xff0000ff);
        using var draw = display.CreateDraw(new Rect(0, 0, 3, 2));
        Assert.NotNull(draw);
        using var surface = SKSurface.Create(new SKImageInfo(3, 2));
        draw.Draw(surface.Canvas, null);
        using var pixels = surface.PeekPixels();
        Assert.Equal(SKColors.Red, pixels.GetPixelColor(2, 1));
        Assert.True(display.BeginFrame().IsEmpty);
        Assert.Null(display.CreateDraw(default));
    }
}
