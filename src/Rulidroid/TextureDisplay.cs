using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Rulidroid;

// Only the UI thread takes a free buffer. The scene graph and Skia can
// release their references on other threads, even after the window closes.
internal abstract class TextureDisplay : IDisposable
{
    internal static bool IsSupported(GRBackend? backend, string? mode) =>
        mode is not ("bitmap" or "software") && backend switch
        {
            GRBackend.OpenGL => OperatingSystem.IsWindows(),
            GRBackend.Metal => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
            _ => false
        };

    protected const int BufferCount = 3;
    protected readonly List<Buffer> Buffers = [];
    private Buffer? _current;
    private volatile bool _failed;

    internal abstract class Buffer(nint data, PixelSize size)
    {
        // The pool owns one reference throughout its lifetime.
        private int _references = 1;
        public readonly nint Data = data;
        public readonly SKImageInfo Info = new(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        public bool Available => Volatile.Read(ref _references) == 1;
        public void Retain() => Interlocked.Increment(ref _references);
        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) Free();
        }

        protected abstract void Free();
        internal abstract SKImage? Texture(GRContext? context);
    }

    // The span is for the UI thread only, until the next draw or capture.
    internal unsafe Span<byte> BeginFrame()
    {
        _current = _failed ? null : Buffers.Find(static b => b.Available);
        return _current == null ? default :
            new Span<byte>((void*)_current.Data, _current.Info.BytesSize);
    }

    public void Dispose()
    {
        _current = null;
        foreach (var buffer in Buffers) buffer.Release();
        Buffers.Clear();
    }

    internal DrawTexture? CreateDraw(Rect target) => _current == null ? null : new(target, _current, this);

    internal sealed class DrawTexture : ICustomDrawOperation
    {
        private readonly Buffer _buffer;
        private readonly TextureDisplay _owner;
        public Rect Bounds { get; }

        internal DrawTexture(Rect target, Buffer buffer, TextureDisplay owner)
        {
            Bounds = target;
            _buffer = buffer;
            _owner = owner;
            buffer.Retain();
        }

        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() => _buffer.Release();
        public void Render(ImmediateDrawingContext context)
        {
            using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
            if (lease == null) { _owner._failed = true; return; }
            Draw(lease.SkCanvas, lease.GrContext);
        }

        internal void Draw(SKCanvas canvas, GRContext? context)
        {
            using var image = _buffer.Texture(context) ?? Copy();
            canvas.DrawImage(image, new SKRect((float)Bounds.Left, (float)Bounds.Top,
                (float)Bounds.Right, (float)Bounds.Bottom), new SKSamplingOptions(SKFilterMode.Linear));
        }

        private SKImage Copy()
        {
            _owner._failed = true;
            Console.WriteLine("Texture upload unavailable, switching to bitmap");
            return SKImage.FromPixelCopy(_buffer.Info, _buffer.Data);
        }
    }
}
