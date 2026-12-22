using System.Runtime.InteropServices;

namespace Rulidroid;

// ADB drives the guest without sending macOS input to the window. App Nap can
// otherwise change the host's scheduling midway through a benchmark.
internal sealed class MacBenchmarkActivity : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const nuint UserInitiatedAllowingIdleSystemSleep = 0x00ffffff & ~(1u << 20);

    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC)] private static extern nint objc_retain(nint value);
    [DllImport(ObjC)] private static extern void objc_release(nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op, string text);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint obj, nint op, nuint options, nint reason);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void End(nint obj, nint op, nint token);

    private readonly nint _processInfo;
    private nint _token;

    private MacBenchmarkActivity(nint processInfo, nint token)
    {
        _processInfo = processInfo;
        // The window's autorelease pool drains while the guest is running.
        _token = objc_retain(token);
    }

    internal static MacBenchmarkActivity? Begin(string? benchmark)
    {
        if (benchmark != "1" || !OperatingSystem.IsMacOS()) return null;
        var info = Send(objc_getClass("NSProcessInfo"), sel_registerName("processInfo"));
        var reason = Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"),
            "Running a Rulidroid benchmark");
        var token = Send(info, sel_registerName("beginActivityWithOptions:reason:"),
            UserInitiatedAllowingIdleSystemSleep, reason);
        if (token == 0) throw new InvalidOperationException("Cannot start the macOS benchmark activity.");
        return new MacBenchmarkActivity(info, token);
    }

    public void Dispose()
    {
        var token = Interlocked.Exchange(ref _token, 0);
        if (token == 0) return;
        End(_processInfo, sel_registerName("endActivity:"), token);
        objc_release(token);
    }
}
