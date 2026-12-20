using System.Runtime.InteropServices;
using Avalonia;
using Rulidot.Samples.Android;
using SkiaSharp;

namespace Rulidot.Desktop.Avalonia.Test;

public class AndroidMetalTests
{
    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")]
    private static extern nint MTLCreateSystemDefaultDevice();
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern nint sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern nint objc_msgSend(nint obj, nint op);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern void objc_release(nint obj);

    [Fact]
    public void SharedTexturesPreservePixelsThroughDeferredDraws()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
            "Requires an Apple silicon GPU");
        nint device = MTLCreateSystemDefaultDevice();
        Assert.SkipUnless(device != 0, "No Metal device");
        nint queue = objc_msgSend(device, sel_registerName("newCommandQueue"));
        try
        {
            using var backend = new GRMtlBackendContext { DeviceHandle = device, QueueHandle = queue };
            using var context = GRContext.CreateMetal(backend);
            Assert.NotNull(context);
            const int width = AndroidSession.Width, height = AndroidSession.Height;
            var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var surface = SKSurface.Create(context, false, info);
            using var pixels = new SKBitmap(info);
            using var display = MetalDisplay.Create(new PixelSize(width, height));
            Assert.NotNull(display);

            MetalDisplay.DrawTexture Capture(uint color)
            {
                var frame = MemoryMarshal.Cast<byte, uint>(display.BeginFrame());
                Assert.Equal(width * height, frame.Length);
                frame.Fill(color);
                frame[^1] = 0xff00ff00;
                return Assert.IsType<MetalDisplay.DrawTexture>(display.CreateDraw(new Rect(0, 0, width, height)));
            }

            void Check(MetalDisplay.DrawTexture draw, SKColor color)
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
                Check(white, SKColors.White);
            }
            using var black = Capture(0xff000000);
            // The scene graph can outlive the control and replay frames.
            display.Dispose();
            Check(blue, SKColors.Blue);
            Check(black, SKColors.Black);
            Check(red, SKColors.Red);
        }
        finally
        {
            objc_release(queue);
            objc_release(device);
        }
    }
}
