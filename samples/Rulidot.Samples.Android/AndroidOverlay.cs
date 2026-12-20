using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Rulidot.Devices;

namespace Rulidot.Samples.Android;

// Immutable premultiplied images keep deferred draws consistent with the
// background. Reuse the upload when only the web content underneath changes.
internal sealed class AndroidOverlay : IDisposable
{
    private byte[] _scratch = [], _last = [];
    private Bitmap? _bitmap;
    private int _rows;
    private const int Stride = AndroidSession.Width * 4;

    public void Update(ShmExport storage, ulong offset, int rows)
    {
        int bytes = rows * Stride;
        if (_scratch.Length < bytes) _scratch = new byte[bytes];
        if (rows != 0) storage.Read(offset, _scratch.AsSpan(0, bytes));
        SetImage(_scratch, rows);
    }

    // Takes ownership of the array. Swap the two buffers on a change so
    // even a full-screen browser UI needs no extra copy for comparison.
    internal unsafe void SetImage(byte[] pixels, int rows)
    {
        if ((uint)rows > AndroidSession.Height || pixels.Length < rows * Stride)
            throw new ArgumentException("Invalid Android overlay extent.");
        _rows = rows;
        if (rows == 0 || (_bitmap?.PixelSize.Height == rows &&
            pixels.AsSpan(0, rows * Stride).SequenceEqual(_last.AsSpan(0, rows * Stride)))) return;
        fixed (byte* ptr = pixels)
        {
            var bitmap = new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Premul, (nint)ptr,
                new PixelSize(AndroidSession.Width, rows), new Vector(96, 96), Stride);
            _bitmap?.Dispose();
            _bitmap = bitmap;
        }
        (_last, _scratch) = (pixels, _last);
    }

    public void Draw(DrawingContext context, Rect target)
    {
        if (_rows > 0)
            context.DrawImage(_bitmap!, new Rect(target.X, target.Y, target.Width,
                target.Height * _rows / AndroidSession.Height));
    }

    public void Dispose() => _bitmap?.Dispose();
}
