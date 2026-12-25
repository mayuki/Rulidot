using System.Runtime.InteropServices;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using SkiaSharp;
using static Avalonia.OpenGL.Egl.EglConsts;

namespace Rulidroid;

// Use the ANGLE runtime shipped with Avalonia. Give each VM its own D3D11
// device so terminating its EGL display cannot tear down the desktop's.
internal sealed class AngleContext : IDisposable
{
    private const string Angle = "av_libglesv2.dll";

    [DllImport(Angle)] private static extern nint EGL_GetProcAddress(string name);
    [DllImport(Angle)] private static extern nint EGL_CreateDeviceANGLE(int type, nint device, nint attributes);
    [DllImport(Angle)] private static extern int EGL_ReleaseDeviceANGLE(nint device);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        nint levels, uint count, uint sdkVersion, out nint device, nint level, nint immediateContext);

    private readonly EglContext _gl;
    private nint _device;
    internal string Renderer => _gl.GlInterface.Renderer ?? "ANGLE";

    private AngleContext(EglContext gl, nint device) => (_gl, _device) = (gl, device);

    internal static AngleContext? TryCreate()
    {
        var egl = new EglInterface(EGL_GetProcAddress);
        const int hardware = 1, sdkVersion = 7;
        int result = D3D11CreateDevice(0, hardware, 0, 0, 0, 0, sdkVersion, out var device, 0, 0);
        if (result < 0)
        {
            Console.WriteLine($"D3D11CreateDevice failed (0x{result:x8})");
            return null;
        }
        nint native;
        try { native = EGL_CreateDeviceANGLE(EGL_D3D11_DEVICE_ANGLE, device, 0); }
        finally { Marshal.Release(device); }
        if (native == 0) throw new OpenGlException("Cannot create an ANGLE device");

        nint handle = 0;
        EglDisplay? display = null;
        try
        {
            handle = egl.GetPlatformDisplayExt(EGL_PLATFORM_DEVICE_EXT, native, null);
            if (handle == 0) throw OpenGlException.GetFormattedEglException("eglGetPlatformDisplayEXT", egl.GetError());
            display = new EglDisplay(handle, new EglDisplayOptions
            {
                Egl = egl, AllowPbufferOnlyConfigs = true,
                GlVersions = [new GlVersion(GlProfileType.OpenGLES, 3, 0)]
            });
            return new(display.CreateContext(null), native);
        }
        catch
        {
            if (display != null) display.Dispose();
            else if (handle != 0) egl.Terminate(handle);
            EGL_ReleaseDeviceANGLE(native);
            throw;
        }
    }

    // A vsock request can resume on any thread. Bind only for synchronous
    // Skia operations and restore the caller's context before the next await.
    internal IDisposable MakeCurrent() => _gl.MakeCurrent();

    internal GRContext? CreateContext()
    {
        using var api = GRGlInterface.CreateGles(_gl.GlInterface.GetProcAddress);
        return api == null ? null : GRContext.CreateGl(api);
    }

    public void Dispose()
    {
        if (_device == 0) return;
        _gl.Display.Dispose();
        EGL_ReleaseDeviceANGLE(_device);
        _device = 0;
    }
}
