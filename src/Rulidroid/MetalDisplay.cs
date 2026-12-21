using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Rulidroid;

// A linear texture shares storage with its MTLBuffer on Apple silicon.
// Only the UI thread takes a free buffer. The scene graph and Skia can
// release their references on other threads, even after the window closes.
internal sealed class MetalDisplay : IDisposable
{
    internal static bool IsSupported(GRBackend? backend) =>
        backend == GRBackend.Metal && OperatingSystem.IsMacOS() &&
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
        Environment.GetEnvironmentVariable("RULIDOT_ANDROID_RENDERER") != "bitmap";

    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")]
    private static extern nint MTLCreateSystemDefaultDevice();
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern void objc_release(nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op, nint a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op, nint a, nint b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op, nint a, nint b, nint c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void Set(nint obj, nint op, nint value);

    internal static GRContext? CreateContext()
    {
        nint device = MTLCreateSystemDefaultDevice();
        if (device == 0) return null;
        nint queue = Send(device, sel_registerName("newCommandQueue"));
        try
        {
            if (queue == 0) return null;
            using var backend = new GRMtlBackendContext { DeviceHandle = device, QueueHandle = queue };
            return GRContext.CreateMetal(backend);
        }
        finally
        {
            objc_release(queue);
            objc_release(device);
        }
    }

    private const int Rgba8 = 70;
    private readonly List<Buffer> _buffers = [];
    private Buffer? _current;
    private volatile bool _failed;

    internal sealed class Buffer(nint handle, nint data, nint texture, PixelSize size)
    {
        // The pool owns one reference throughout its lifetime.
        private int _references = 1;
        public readonly nint Data = data, Texture = texture;
        public readonly PixelSize Size = size;
        public bool Available => Volatile.Read(ref _references) == 1;
        public void Retain() => Interlocked.Increment(ref _references);
        public void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            objc_release(Texture);
            objc_release(handle);
        }
    }

    internal static MetalDisplay? Create(PixelSize size)
    {
        int row = size.Width * 4;
        nint device = MTLCreateSystemDefaultDevice();
        if (device == 0) return null;
        nint desc = Send(objc_getClass("MTLTextureDescriptor"), sel_registerName("new"));
        var display = new MetalDisplay();
        try
        {
            nint align = Send(device, sel_registerName("minimumLinearTextureAlignmentForPixelFormat:"), Rgba8);
            if (desc == 0 || align == 0 || row % align != 0) return null;
            Set(desc, sel_registerName("setWidth:"), size.Width);
            Set(desc, sel_registerName("setHeight:"), size.Height);
            Set(desc, sel_registerName("setPixelFormat:"), Rgba8);
            Set(desc, sel_registerName("setStorageMode:"), 0); // shared
            Set(desc, sel_registerName("setUsage:"), 1); // shader read
            for (int i = 0; i < 3; i++)
            {
                nint buffer = Send(device, sel_registerName("newBufferWithLength:options:"), row * size.Height, 0);
                if (buffer == 0) break;
                nint texture = Send(buffer, sel_registerName("newTextureWithDescriptor:offset:bytesPerRow:"), desc, 0, row);
                if (texture == 0)
                {
                    objc_release(buffer);
                    break;
                }
                display._buffers.Add(new(buffer, Send(buffer, sel_registerName("contents")), texture, size));
            }
            if (display._buffers.Count == 3) return display;
            display.Dispose();
            return null;
        }
        finally
        {
            objc_release(desc);
            objc_release(device);
        }
    }

    // The span is for the UI thread only, until the next draw or capture.
    internal unsafe Span<byte> BeginFrame()
    {
        _current = _failed ? null : _buffers.Find(static b => b.Available);
        return _current == null ? default :
            new Span<byte>((void*)_current.Data, _current.Size.Width * _current.Size.Height * 4);
    }

    public void Dispose()
    {
        _current = null;
        foreach (var buffer in _buffers) buffer.Release();
        _buffers.Clear();
    }

    internal DrawTexture? CreateDraw(Rect target) => _current == null ? null : new(target, _current, this);

    internal sealed class DrawTexture : ICustomDrawOperation
    {
        private readonly Buffer _buffer;
        private readonly MetalDisplay _owner;
        public Rect Bounds { get; }

        internal DrawTexture(Rect target, Buffer buffer, MetalDisplay owner)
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
            using var image = Borrow(context) ?? Copy();
            canvas.DrawImage(image, new SKRect((float)Bounds.Left, (float)Bounds.Top,
                (float)Bounds.Right, (float)Bounds.Bottom), new SKSamplingOptions(SKFilterMode.Linear));
        }

        private SKImage? Borrow(GRContext? context)
        {
            if (context?.Backend != GRBackend.Metal) return null;
            using var backend = new GRBackendTexture(_buffer.Size.Width, _buffer.Size.Height,
                false, new GRMtlTextureInfo(_buffer.Texture));
            // Skia may retain the image beyond both DrawImage and the scene
            // graph node. Wait for its release callback before reusing pixels.
            _buffer.Retain();
            return SKImage.FromTexture(context, backend, GRSurfaceOrigin.TopLeft,
                SKColorType.Rgba8888, SKAlphaType.Opaque, null, static value => ((Buffer)value).Release(), _buffer);
        }

        private SKImage Copy()
        {
            _owner._failed = true;
            Console.WriteLine("Metal texture import unavailable, switching to bitmap");
            return SKImage.FromPixelCopy(new SKImageInfo(_buffer.Size.Width, _buffer.Size.Height,
                SKColorType.Rgba8888, SKAlphaType.Opaque), _buffer.Data);
        }
    }
}
