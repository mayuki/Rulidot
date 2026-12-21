namespace Rulidroid;

// Pin the archives as well as the extracted images. Keep the latter in the
// existing profiles shared with the guest and the older development tools.
internal static class Api37Images
{
    public static readonly AndroidImageSource System = new(
        new Uri("https://dl.google.com/android/repository/sys-img/android/" +
            AndroidAssets.Setting("script.image.sh", "system_archive")),
        865756849, "ffccd67f6e26b1f4911854ba4e8510b2990ab6c71af33f71864d38bf5d80c57e",
        "arm64-v8a/system.img", 1898971136, AndroidAssets.Setting("script.image.sh", "system_sha256"),
        "https://developer.android.com/studio/terms");

    public static readonly AndroidImageSource Vendor = new(
        new Uri("https://downloads.sourceforge.net/project/waydroid/images/vendor/waydroid_arm64/" +
            "lineage-20.0-20261022-MAINLINE-waydroid_arm64-vendor.zip"),
        147676229, "89d5fb9a5c977adcc9fc7755483d3762c397b9c8579524f9d1df052b51c83fb3",
        "vendor.img", 421629952, AndroidAssets.Setting("script.graphics.sh", "vendor_sha256"));

    // The developer builder and the .NET launcher use the same ARM64 snapshot.
    public static readonly string ChromiumRevision = AndroidAssets.Setting("chromium.sh", "revision");
    public static readonly AndroidImageSource WebView = ChromiumApk("SystemWebView", 323575163, "webview_sha");
    public static readonly AndroidImageSource Browser = ChromiumApk("ChromePublic", 396757425, "browser_sha");

    private static AndroidImageSource ChromiumApk(string name, long size, string hash) => new(
        new Uri($"https://storage.googleapis.com/chromium-browser-snapshots/Android_Arm64/{ChromiumRevision}/chrome-android.zip"),
        449718118, AndroidAssets.Setting("chromium.sh", "zip_sha"),
        $"chrome-android/apks/{name}.apk", size, AndroidAssets.Setting("chromium.sh", hash));
}
