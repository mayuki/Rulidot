using System.Security.Cryptography;
using Rulidot;

namespace Rulidroid;

// The browser uses the matching WebView provider and guest compatibility libraries.
internal enum WebComponents { None, WebView, Chromium }

// Resolve only local files. A checkout, its build output and its mutable data
// directory have different lifetimes. Never mount the checkout as /demo.
internal sealed record AndroidAssets(string Root, AndroidImage SystemDisk, AndroidImage VendorDisk,
    AndroidImage WebView, AndroidImage Browser, string Guest, bool CanvasBenchmark)
{
    public string SystemImage => SystemDisk.FilePath;
    public string Vendor => Path.GetDirectoryName(VendorDisk.FilePath)!;
    public string Output => OutputAt(Root);
    internal static string OutputAt(string root) => Path.Combine(root, "artifacts", "android", AndroidTarget.Current.Bundle);
    private string WebPreference => Path.Combine(Output, "web-components.txt");
    public string Kernel => Path.Combine(Root, "kernel", "android", "unkernel.wasm");
    private static string ShippedGuest => Path.Combine(AppContext.BaseDirectory, "guest");

    public static AndroidAssets Resolve(AndroidLauncher request)
    {
        var paths = Resolve(request, Checkout(), Environment.GetEnvironmentVariable, DistroImages.DefaultCacheDirectory);
        var kernel = Environment.GetEnvironmentVariable("RULIDOT_KERNEL");
        if (!string.IsNullOrEmpty(kernel) && !Path.GetFullPath(kernel).Equals(paths.Kernel,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Android 17 requires kernel/android/unkernel.wasm. Unset RULIDOT_KERNEL.");
        return paths;
    }

    internal static string Checkout()
    {
        return FindCheckout(AppContext.BaseDirectory) ?? FindCheckout(Environment.CurrentDirectory)
            ?? throw new IOException("Run Rulidroid from its checkout. See src/Rulidroid/README.md.");

        static string? FindCheckout(string path)
        {
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "src", "Rulidroid", "Rulidroid.csproj")))
                    return dir.FullName;
            return null;
        }
    }

    internal static AndroidAssets Resolve(AndroidLauncher request, string root, Func<string, string?> get, string cacheRoot)
    {
        var shared = Path.Combine(root, "artifacts", "android");
        var output = Path.Combine(shared, AndroidTarget.Current.Bundle);
        var cache = Path.Combine(cacheRoot, "android", AndroidTarget.Current.Bundle);
        var sdk = get("ANDROID_HOME") is { Length: > 0 } home
            ? Path.Combine(home, "system-images", "android-" + Setting("script.image.sh", "sdk_api"), "default", "arm64-v8a")
            : null;
        var waydroid = Path.Combine(shared, "waydroid");
        var system = AndroidImage.Select(Api37Images.System, cache, get("RULIDOT_ANDROID_IMAGE_DIR"),
            Path.Combine(output, "arm64-v8a"), output, sdk);
        var vendor = AndroidImage.Select(Api37Images.Vendor, cache, get("RULIDOT_ANDROID_WAYDROID_DIR"),
            waydroid, waydroid);
        var canvas = get("RULIDOT_ANDROID_BENCHMARK") == "canvas";
        if (canvas && (request.App != "--counter" || request.Persistent))
            throw new ArgumentException("The Canvas benchmark requires --counter and temporary data.");
        var guest = canvas ? Path.Combine(output, "canvas-demo") :
            get("RULIDOT_ANDROID_DEMO_DIR") is { Length: > 0 } custom ? Path.GetFullPath(custom) : ShippedGuest;
        var chromium = Path.Combine(shared, "chromium");
        var archive = Path.Combine(chromium, Api37Images.ChromiumRevision + ".zip");
        AndroidImage Apk(AndroidImageSource source)
        {
            var apk = AndroidImage.Select(source, cache, null, Path.Combine(guest, AndroidTarget.Current.Bundle), chromium);
            return apk.Cache != null && File.Exists(archive) ? apk with { LocalZip = archive } : apk;
        }
        return new(root, system, vendor, Apk(Api37Images.WebView), Apk(Api37Images.Browser), guest, canvas);
    }

    public WebComponents? ReadComponents() => !File.Exists(WebPreference) ? null :
        File.ReadAllText(WebPreference).Trim() switch
        {
            "WebView" => WebComponents.WebView,
            "Chromium" => WebComponents.Chromium,
            "None" => WebComponents.None,
            _ => null
        };

    public void SaveComponents(WebComponents selection)
    {
        Directory.CreateDirectory(Output);
        string temp = WebPreference + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, selection.ToString());
            File.Move(temp, WebPreference, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public string CreateCaptureDirectory()
    {
        var path = Path.Combine(Output, "screenshots", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        Console.WriteLine($"Android captures: {path}");
        return path;
    }

    public void VerifyBundle(AndroidLauncher request)
    {
        VerifyManifest("kernel.sha256", name => Path.Combine(Path.GetDirectoryName(Kernel)!, name));
        VerifyGuest(request);
    }

    public void VerifyWebSupport() =>
        Require(Path.Combine(Guest, AndroidTarget.Current.Bundle, "chromium-memfd.so"));

    public AndroidImage[] RequiredImages(AndroidLauncher request, WebComponents components = WebComponents.None)
    {
        if (!request.Live) return request.Mode == "--boot" ? [SystemDisk, VendorDisk] : [SystemDisk];
        return components switch
        {
            WebComponents.Chromium => [SystemDisk, VendorDisk, WebView, Browser],
            WebComponents.WebView => [SystemDisk, VendorDisk, WebView],
            _ => [SystemDisk, VendorDisk]
        };
    }

    internal void VerifyGuest(AndroidLauncher request)
    {
        var directory = Path.Combine(Guest, AndroidTarget.Current.Bundle);
        // Local compilers and debug signing keys can differ, but all modules
        // must match the host that will boot or resume the guest.
        var assembly = typeof(AndroidAssets).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (resource != "target.properties" && !resource.StartsWith("script.", StringComparison.Ordinal)) continue;
            string path = Path.Combine(directory, resource == "target.properties" ? resource : resource["script.".Length..]);
            using var expected = assembly.GetManifestResourceStream(resource)!;
            if (!File.Exists(path) || !SHA256.HashData(expected).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
                throw new IOException($"Missing or stale guest module {path}. Rebuild the guest or unset RULIDOT_ANDROID_DEMO_DIR.");
        }
        if (request.Mode == "--binder") Require(Path.Combine(Guest, "binder-test.sh"));
        if (Guest == ShippedGuest)
        {
            VerifyManifest("guest.sha256", name => Path.Combine(name == "classes.dex" ? Guest : directory, name));
        }
        else
        {
            Require(Path.Combine(Guest, "classes.dex"));
            foreach (var file in new[] { "properties", "zygote", "apex.dex", "installd-storage.so", "kernel-config.so",
                "config.gz", "gralloc.so", "offline.so", "bootlog", "keyboard.apk" }) Required(file);
            if (request.Adb) Required("adb-init");
            if (request.Adb || request.Network) Required("ipv4.so");
            if (request.Live && AndroidTarget.Current.AudioOutput) Required("audio-primary.so");
            if (request.Network) { Required("ethernet.dex"); Required("dnsproxy"); }
            bool adbTest = request.AdbTest;
            if (adbTest && AndroidTarget.Current.Api == "37") Required("devnet.apk");
            if (AndroidTarget.Current.SoftwareCodecs)
            {
                Required("codec-buffers.so");
                if (adbTest) Required("media.apk");
            }
            if (request.App is "--counter" or "--drop-apk" || adbTest) Required("counter.apk");
            if (adbTest && AndroidTarget.Current.EmulatedStorage) Required("storage.apk");
            if (request.App is "--gles" or "--https" or "--webview") Required(request.App[2..] + ".apk");
            if (request.Renderer == "--virgl") Required("browser-angle.so");
            if (request.Renderer is "--gpu" or "--gpu-canvas") Required("layers.so");
            if (request.Renderer == "--gpu-canvas") Required("canvas.so");
            if (request.Mode == "--binder") Required("binder-context");
        }
        void Required(string name) => Require(Path.Combine(directory, name));
    }

    // Only read literal pins from trusted, embedded profiles. No shell evaluation.
    private static IEnumerable<string> Lines(string resource)
    {
        using var stream = typeof(AndroidAssets).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException($"Missing embedded Android profile {resource}.");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    internal static string Setting(string resource, string key) =>
        Lines(resource).Single(line => line.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..];

    private static void VerifyManifest(string resource, Func<string, string> path)
    {
        foreach (var line in Lines(resource))
            VerifyFile(path(line[66..]), line[..64], resource);
    }

    private static void Require(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing {path}. See src/Rulidroid/README.md for local setup.");
    }

    internal static void VerifyFile(string path, string expected, string source)
    {
        Require(path);
        using var stream = File.OpenRead(path);
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"SHA-256 mismatch for {path}. Expected the file from {source}.");
    }
}
