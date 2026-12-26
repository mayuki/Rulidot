using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;

namespace Rulidroid;

internal sealed class AndroidScreen : Control, IDisposable
{
    private static WriteableBitmap CreateBitmap(bool landscape) => new(
        landscape ? new PixelSize(AndroidSession.Height, AndroidSession.Width) : new PixelSize(AndroidSession.Width, AndroidSession.Height),
        new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
    private WriteableBitmap _bitmap = CreateBitmap(false);
    public bool Landscape => _bitmap.PixelSize.Width > _bitmap.PixelSize.Height;
    private readonly AndroidOverlay _ui = new(), _overlay = new();
    internal int LayerFrames { get; private set; }
    internal int UiFrames { get; private set; }
    private long _totalRows;
    private TextureDisplay? _display;
    private volatile bool _enableTextures;
    private bool _ready, _identified;
    private int _textureFrames, _bitmapFrames;
    internal DisplayBenchmark? Benchmark { get; set; }

    public unsafe void Present(AndroidFrame frame)
    {
        Benchmark?.Receiving(frame);
        if (frame.Landscape != Landscape)
        {
            _bitmap.Dispose();
            _bitmap = CreateBitmap(frame.Landscape);
            if (_display != null)
            {
                _display.Dispose();
                _display = null;
                _enableTextures = true;
            }
        }
        if (_enableTextures)
        {
            _enableTextures = false;
            _display = OperatingSystem.IsWindows() ? new AngleDisplay(_bitmap.PixelSize) : MetalDisplay.Create(_bitmap.PixelSize);
            Console.WriteLine(_display switch
            {
                AngleDisplay => "Using ANGLE texture uploads",
                MetalDisplay => "Using shared Metal textures",
                _ => "Metal shared textures unavailable"
            });
        }

        var destination = _display == null ? default : _display.BeginFrame();
        if (!destination.IsEmpty)
        {
            frame.Read(0, destination);
            _textureFrames++;
        }
        else
        {
            // Also used while the render thread identifies its backend, or
            // if it has not finished with any of the buffers yet.
            using var pixels = _bitmap.Lock();
            if (pixels.RowBytes != _bitmap.PixelSize.Width * 4) throw new InvalidOperationException("Unexpected display stride");
            frame.Read(0, new Span<byte>((void*)pixels.Address, AndroidFrame.Bytes));
            _bitmapFrames++;
        }
        if (frame.Layered) LayerFrames++;
        if (frame.HasUi) UiFrames++;
        _ui.Update(frame.Storage, frame.UiOffset, frame.HasUi ? AndroidSession.Height : 0);
        _overlay.Update(frame.Storage, 0, frame.OverlayRows);
        _totalRows += frame.OverlayRows;
        Benchmark?.Copied();
        _ready = true;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!_ready) return;
        var target = new Rect(Bounds.Size).CenterRect(new Rect(Stretch.Uniform.CalculateSize(Bounds.Size, _bitmap.Size)));
        var markers = Benchmark?.Markers();
        if (markers != null) context.Custom(new Marker(target, null, markers.Value.Before));
        if (_display?.CreateDraw(target) is { } draw)
            context.Custom(draw);
        else
            context.DrawImage(_bitmap, target);
        // The same source-over draw uses the active Avalonia backend on
        // every OS, independent of how the opaque image was uploaded.
        _ui.Draw(context, target);
        _overlay.Draw(context, target);
        if (!_identified || markers != null)
            context.Custom(new Marker(target, _identified ? null : this, markers?.After));
        _identified = true;
    }

    private sealed class Marker(Rect bounds, AndroidScreen? screen, Action? painted) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context)
        {
            if (screen != null)
            {
                using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
                var backend = lease?.GrContext?.Backend;
                Console.WriteLine($"Android desktop renderer: {backend?.ToString() ?? "software"}");
                screen._enableTextures = TextureDisplay.IsSupported(backend,
                    Environment.GetEnvironmentVariable("RULIDOT_ANDROID_RENDERER"));
            }
            painted?.Invoke();
        }
    }

    public void Dispose()
    {
        if (Benchmark != null)
            Console.WriteLine($"Display frames: textures={_textureFrames} bitmap={_bitmapFrames}");
        if (LayerFrames != 0)
            Console.WriteLine($"Android layer frames: {LayerFrames}/{_textureFrames + _bitmapFrames}, UI={UiFrames}, overlay rows={_totalRows}");
        _ui.Dispose();
        _overlay.Dispose();
        _display?.Dispose();
        _bitmap.Dispose();
    }
}
