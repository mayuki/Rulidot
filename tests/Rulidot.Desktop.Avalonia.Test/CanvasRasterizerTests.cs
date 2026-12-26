using System.Buffers.Binary;
using Rulidroid;
using SkiaSharp;

namespace Rulidot.Desktop.Avalonia.Test;

public class CanvasRasterizerTests
{
    private static byte[] Round(int width = 32, int height = 32, float rx = 16, float ry = 16)
    {
        var data = new byte[CanvasShape.Length];
        "RCA1"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), height);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(12), rx);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(16), ry);
        return data;
    }

    private static void Verb(Span<byte> data, int index, int op, params float[] args)
    {
        data = data.Slice(index * CanvasShape.VerbBytes, CanvasShape.VerbBytes);
        data.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(data, op);
        for (int i = 0; i < args.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(data[(4 + 4 * i)..], args[i]);
    }

    [Fact]
    public void RejectMalformedRequests()
    {
        foreach (var data in new[] { Round(0), Round(-1), Round(1025), Round(32, int.MaxValue),
                     Round(rx: float.NaN), Round(ry: float.PositiveInfinity), Round(rx: 17), Round()[..19] })
            Assert.False(CanvasShape.TryRead(data, out _));
        var header = Round();
        header[0] = 0;
        Assert.False(CanvasShape.TryRead(header, out _));
        "RCP1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 2);
        Assert.False(CanvasShape.TryRead(header, out _)); // invalid fill
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), CanvasShape.MaxVerbs + 1);
        Assert.False(CanvasShape.TryRead(header, out _));
    }

    [Fact]
    public void PathCoveragePreservesHolesAndRejectsBadVerbs()
    {
        var header = Round();
        "RCP1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 10);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 1);
        Assert.True(CanvasShape.TryRead(header, out var path));
        var data = new byte[path.Verbs * CanvasShape.VerbBytes];
        for (int i = 0; i < 2; i++)
        {
            int n = 5 * i, a = i * 8, b = 32 - a;
            Verb(data, n, 0, a, a);
            Verb(data, n + 1, 1, b, a);
            Verb(data, n + 2, 1, b, b);
            Verb(data, n + 3, 1, a, b);
            Verb(data, n + 4, 5);
        }
        using var surface = SKSurface.Create(new SKImageInfo(32, 32));
        using var paint = new SKPaint { Color = SKColors.White };
        bool Draw() => path.Draw(surface.Canvas, paint, data);
        Assert.True(Draw());
        using var result = surface.PeekPixels();
        Assert.Equal(SKColors.White, result.GetPixelColor(3, 3));
        Assert.Equal((byte)0, result.GetPixelColor(16, 16).Alpha);
        Assert.False(path.Draw(surface.Canvas, paint, data.AsSpan(1)));
        Verb(data, 1, 3, 12, 0, 32, 0, float.NaN);
        Assert.False(Draw());
        Verb(data, 1, 3, 12, 0, 32, 0, 0);
        Assert.False(Draw());
        Verb(data, 1, 1, 33, 0);
        Assert.False(Draw());
        Verb(data, 1, 77);
        Assert.False(Draw());
        Verb(data, 1, 1, 32, 0);
        Verb(data, 0, 1, 0, 0);
        Assert.False(Draw());
    }

    [Fact]
    public void GpuReturnsOnlyTheRequestedAlphaMask()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Requires Metal or ANGLE");
        using var gpu = CanvasRasterizer.Create();
        Assert.SkipUnless(gpu != null, "No GPU device");
        Assert.True(CanvasShape.TryRead(Round(), out var circle));
        var alpha = gpu.Render(circle, []).ToArray();
        Assert.Equal(1024, alpha.Length);
        Assert.Equal(0, alpha[0]);
        Assert.Equal(255, alpha[16 * 32 + 16]);
        Assert.Contains(alpha, b => b is > 0 and < 255);
        Assert.True(CanvasShape.TryRead(Round(17, 19, 8, 9), out var oval));
        Assert.Equal(17 * 19, gpu.Render(oval, []).Length);
    }

    [Fact]
    public async Task WindowsCanvasCanMoveBetweenVsockThreads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows ANGLE");
        using var angle = AngleContext.TryCreate();
        Assert.SkipUnless(angle != null, "No D3D11 hardware device");
        using var gpu = CanvasRasterizer.Create();
        Assert.NotNull(gpu);
        Assert.True(CanvasShape.TryRead(Round(), out var circle));
        Assert.Equal(255, gpu.Render(circle, []).Span[16 * 32 + 16]);

        // A new thread must be able to bind the VM's context even while a
        // different EGL display is current. The path is deliberately asymmetric.
        await Task.Factory.StartNew(() =>
        {
            using var current = angle.MakeCurrent();
            using var context = angle.CreateContext();
            Assert.NotNull(context);
            var header = Round(17, 19);
            "RCP1"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 4);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 0);
            Assert.True(CanvasShape.TryRead(header, out var path));
            var body = new byte[path.Verbs * CanvasShape.VerbBytes];
            Verb(body, 0, 0, 0, 0);
            Verb(body, 1, 1, 17, 0);
            Verb(body, 2, 1, 0, 19);
            Verb(body, 3, 5);
            var alpha = gpu.Render(path, body).Span;
            Assert.Equal(17 * 19, alpha.Length);
            Assert.Equal(255, alpha[17 + 1]);
            Assert.Equal(0, alpha[17 * 17 + 15]);
            Assert.True(gpu.Render(path, body.AsSpan(1)).IsEmpty);

            // Rendering the mask must have restored the original EGL binding.
            using var surface = SKSurface.Create(context, false, new SKImageInfo(2, 2));
            Assert.NotNull(surface);
            surface.Canvas.Clear(SKColors.Blue);
            using var image = surface.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(SKColors.Blue, pixels.GetPixel(1, 1));
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.Equal(0, gpu.Render(circle, []).Span[0]);
    }
}
