using System.Buffers.Binary;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Rulidot.Devices;
using SkiaSharp;

namespace Rulidroid;

// Native Canvas coverage requests contain only a shape and device-space bounds.
// Never forward guest shaders, handles, pointers or serialized Skia objects.
internal readonly record struct CanvasShape(int Width, int Height, float Rx, float Ry)
{
    internal const int Length = 20, Limit = 1024, MaxVerbs = 256, VerbBytes = 28;
    internal int Verbs { get; private init; }
    internal bool EvenOdd { get; private init; }

    internal static bool TryRead(ReadOnlySpan<byte> data, out CanvasShape shape)
    {
        shape = default;
        if (data.Length != Length) return false;
        int w = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        int h = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        if (w is < 1 or > Limit || h is < 1 or > Limit) return false;
        if (data[..4].SequenceEqual("RCP1"u8))
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
            int fill = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
            if (count is < 2 or > MaxVerbs || fill is not (0 or 1)) return false;
            shape = new(w, h, 0, 0) { Verbs = count, EvenOdd = fill != 0 };
            return true;
        }
        float rx = BinaryPrimitives.ReadSingleLittleEndian(data[12..]);
        float ry = BinaryPrimitives.ReadSingleLittleEndian(data[16..]);
        if (!data[..4].SequenceEqual(CanvasRasterizer.Version) || !(rx > 0 && rx <= w * 0.5f && ry > 0 && ry <= h * 0.5f)) return false;
        shape = new(w, h, rx, ry);
        return true;
    }

    // Each verb carries up to three points in local pixels. Accept only
    // bounded coordinates, finite weights and contours starting with a move.
    internal bool Draw(SKCanvas canvas, SKPaint fill, ReadOnlySpan<byte> body)
    {
        if (body.Length != Verbs * VerbBytes) return false;
        canvas.Clear(SKColors.Transparent);
        if (Verbs == 0)
        {
            canvas.DrawRoundRect(new SKRect(0, 0, Width, Height), Rx, Ry, fill);
            return true;
        }
        using var path = new SKPath { FillType = EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding };
        bool contour = false;
        Span<float> p = stackalloc float[6];
        for (int n = 0; n < Verbs; n++, body = body[VerbBytes..])
        {
            int op = BinaryPrimitives.ReadInt32LittleEndian(body);
            if (op != 0 && !contour) return false;
            for (int i = 0; i < p.Length; i++)
            {
                p[i] = BinaryPrimitives.ReadSingleLittleEndian(body[(4 + i * 4)..]);
                if (!(p[i] >= 0 && p[i] <= (i % 2 == 0 ? Width : Height))) return false;
            }
            switch (op)
            {
                case 0: path.MoveTo(p[0], p[1]); contour = true; break;
                case 1: path.LineTo(p[0], p[1]); break;
                case 2: path.QuadTo(p[0], p[1], p[2], p[3]); break;
                case 3 when p[4] is >= 0.01f and <= 16: path.ConicTo(p[0], p[1], p[2], p[3], p[4]); break;
                case 4: path.CubicTo(p[0], p[1], p[2], p[3], p[4], p[5]); break;
                case 5: path.Close(); contour = false; break;
                default: return false;
            }
        }
        canvas.DrawPath(path, fill);
        return true;
    }
}

// One independent GPU context per VM. The transport and command interpreter
// have no dependence on the host's window system or presentation backend.
internal sealed class CanvasRasterizer : IDisposable
{
    internal static ReadOnlySpan<byte> Version => "RCA1"u8;
    private readonly AngleContext? _angle;
    private readonly GRContext _context;
    private readonly SKSurface _surface;
    private readonly SKPaint _fill = new() { IsAntialias = true, Color = SKColors.White };
    private readonly byte[] _coverage = new byte[CanvasShape.Limit * CanvasShape.Limit];
    private int _draws, _paths;
    private long _bytes;
    private bool _disposed;

    private CanvasRasterizer(GRContext context, SKSurface surface, AngleContext? angle)
    {
        _angle = angle;
        _context = context;
        _surface = surface;
        Console.WriteLine($"Android Canvas rasterizer: {angle?.Renderer ?? context.Backend.ToString()}");
    }

    internal static CanvasRasterizer? Create()
    {
        AngleContext? angle = null;
        CanvasRasterizer? rasterizer = null;
        try
        {
            if (OperatingSystem.IsWindows()) angle = AngleContext.TryCreate();
            using var current = angle?.MakeCurrent();
            var context = OperatingSystem.IsMacOS() ? MetalDisplay.CreateContext() : angle?.CreateContext();
            if (context == null) return null;
            try
            {
                var surface = SKSurface.Create(context, false, Info(CanvasShape.Limit, CanvasShape.Limit));
                if (surface != null) rasterizer = new CanvasRasterizer(context, surface, angle);
                return rasterizer;
            }
            finally { if (rasterizer == null) context.Dispose(); }
        }
        catch (Exception ex) when (ex is OpenGlException or PlatformGraphicsContextLostException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Console.WriteLine($"Android Canvas GPU unavailable: {ex.Message}");
            return null;
        }
        finally { if (rasterizer == null) angle?.Dispose(); }
    }

    internal static void Check()
    {
        using var gpu = Create()
            ?? throw new InvalidOperationException("Canvas GPU unavailable. Use --gpu for layer composition only.");
        try
        {
            var mask = gpu.Render(new CanvasShape(32, 32, 16, 16), []).Span;
            if (mask.Length != 32 * 32 || mask[0] != 0 || mask[16 * 32 + 16] != 255)
                throw new IOException("Canvas GPU returned an incorrect coverage mask.");
            Console.WriteLine("Android Canvas GPU readback verified");
        }
        catch (Exception ex) when (ex is OpenGlException or PlatformGraphicsContextLostException)
        {
            throw new IOException($"Canvas GPU readback failed: {ex.Message}", ex);
        }
    }

    private static SKImageInfo Info(int width, int height) =>
        new(width, height, SKColorType.Alpha8, SKAlphaType.Premul);

    internal unsafe ReadOnlyMemory<byte> Render(CanvasShape shape, ReadOnlySpan<byte> body)
    {
        using var current = _angle?.MakeCurrent();
        if (!shape.Draw(_surface.Canvas, _fill, body)) return default;
        if (shape.Verbs != 0) _paths++;
        fixed (byte* ptr = _coverage)
        {
            if (!_surface.ReadPixels(Info(shape.Width, shape.Height), (nint)ptr, shape.Width, 0, 0))
                throw new IOException("Cannot read GPU coverage.");
        }
        int size = shape.Width * shape.Height;
        _draws++;
        _bytes += size;
        return _coverage.AsMemory(0, size);
    }

    internal async Task ServeAsync(VsockHost vsock, Action<string> report, CancellationToken stop)
    {
        using var listener = vsock.Listen(7301);
        bool reported = false;
        var buffer = new byte[CanvasShape.Length];
        var path = new byte[CanvasShape.MaxVerbs * CanvasShape.VerbBytes];
        try
        {
            while (await listener.AcceptAsync(stop) is { } connection)
            {
                await using var client = connection;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    var stream = client.AsStream();
                    await stream.ReadExactlyAsync(buffer, deadline.Token);
                    if (!CanvasShape.TryRead(buffer, out var shape)) continue;
                    var body = path.AsMemory(0, shape.Verbs * CanvasShape.VerbBytes);
                    if (!body.IsEmpty) await stream.ReadExactlyAsync(body, deadline.Token);
                    var output = Render(shape, body.Span);
                    if (output.IsEmpty) continue;
                    await client.WriteAsync(output, deadline.Token);
                    if (!reported)
                    {
                        report("Android Canvas GPU coverage delivered");
                        reported = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or VsockException or OperationCanceledException)
                {
                    client.Reset();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OpenGlException or PlatformGraphicsContextLostException)
        {
            report($"Android Canvas GPU lost, using guest rendering: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Console.WriteLine($"Android Canvas GPU masks: {_draws}, paths={_paths}, coverage bytes={_bytes}");
        IDisposable? current = null;
        try
        {
            try { current = _angle?.MakeCurrent(); }
            catch (Exception ex) when (ex is OpenGlException or PlatformGraphicsContextLostException)
            {
                _context.AbandonContext();
            }
            _fill.Dispose();
            _surface.Dispose();
            _context.Dispose();
        }
        finally
        {
            current?.Dispose();
            _angle?.Dispose();
        }
    }
}
