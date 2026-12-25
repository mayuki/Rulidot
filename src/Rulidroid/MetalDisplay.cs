using System.Runtime.InteropServices;
using Avalonia;
using SkiaSharp;

namespace Rulidroid;

// A linear texture shares storage with its MTLBuffer on Apple silicon.
internal sealed class MetalDisplay : TextureDisplay
{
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
    private sealed class MetalBuffer(nint handle, nint data, nint texture, PixelSize size) : Buffer(data, size)
    {
        protected override void Free()
        {
            objc_release(texture);
            objc_release(handle);
        }

        internal override SKImage? Texture(GRContext? context)
        {
            if (context?.Backend != GRBackend.Metal) return null;
            using var backend = new GRBackendTexture(Info.Width, Info.Height, false, new GRMtlTextureInfo(texture));
            // Skia may retain the image beyond both DrawImage and the scene
            // graph node. Wait for its release callback before reusing pixels.
            Retain();
            return SKImage.FromTexture(context, backend, GRSurfaceOrigin.TopLeft,
                SKColorType.Rgba8888, SKAlphaType.Opaque, null, static value => ((Buffer)value).Release(), this);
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
            for (int i = 0; i < BufferCount; i++)
            {
                nint buffer = Send(device, sel_registerName("newBufferWithLength:options:"), row * size.Height, 0);
                if (buffer == 0) break;
                nint texture = Send(buffer, sel_registerName("newTextureWithDescriptor:offset:bytesPerRow:"), desc, 0, row);
                if (texture == 0)
                {
                    objc_release(buffer);
                    break;
                }
                display.Buffers.Add(new MetalBuffer(buffer, Send(buffer, sel_registerName("contents")), texture, size));
            }
            if (display.Buffers.Count == BufferCount) return display;
            display.Dispose();
            return null;
        }
        finally
        {
            objc_release(desc);
            objc_release(device);
        }
    }
}
