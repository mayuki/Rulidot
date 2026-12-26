using Avalonia;
using SkiaSharp;

namespace Rulidroid;

// Copy the guest's RGBA plane straight into reusable upload storage on the
// UI thread. Only the render thread may use Avalonia's ANGLE context.
internal sealed class AngleDisplay : TextureDisplay
{
    internal AngleDisplay(PixelSize size)
    {
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (int i = 0; i < BufferCount; i++)
            Buffers.Add(new UploadBuffer(new SKBitmap(info), size));
    }

    private sealed class UploadBuffer(SKBitmap pixels, PixelSize size) : Buffer(pixels.GetPixels(), size)
    {
        protected override void Free() => pixels.Dispose();

        internal override SKImage? Texture(GRContext? context)
        {
            if (context?.Backend != GRBackend.OpenGL || context.IsAbandoned) return null;
            // Wrap the pixels without copying. The texture owns its storage
            // after upload, so the scene can release this buffer independently.
            using var source = SKImage.FromPixels(Info, Data);
            return source?.ToTextureImage(context, mipmapped: false, budgeted: true);
        }
    }
}
