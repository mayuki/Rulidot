using Rulidroid;
using Rulidot.Host;

namespace Rulidot.Desktop.Avalonia.Test;

public sealed class AndroidLauncherTests
{
    [Fact]
    public async Task MissingVirglHistorySkipsSuspendWithoutRetryingOrHidingDiskErrors()
    {
        var session = new AndroidSession();
        List<string> events = [];
        session.Log += events.Add;
        int calls = 0;
        await session.SaveSnapshotAsync((_, _) =>
        {
            calls++;
            throw new VirglRecordingException("missing history");
        });
        Assert.Equal(1, calls);
        Assert.Contains(events, line => line.Contains("missing history") && line.Contains("cold boot"));
        Assert.DoesNotContain(events, line => line.StartsWith("Android snapshot saved"));

        // A transient blocker can still clear, and a real commit failure
        // must reach the window rather than look like a clean shutdown.
        calls = 0;
        await Assert.ThrowsAsync<SnapshotCommitException>(() => session.SaveSnapshotAsync((_, _) =>
        {
            if (++calls == 1) throw new SnapshotException("VirGL fences in flight");
            throw new SnapshotCommitException("disk full", timedOut: false);
        }));
        Assert.Equal(2, calls);
        Assert.Single(events, line => line.StartsWith("Retrying Android snapshot"));
    }

    [Fact]
    public void BenchmarkActivityIsOptInAndLimitedToMacOS()
    {
        Assert.Null(MacBenchmarkActivity.Begin(null));
        Assert.Null(MacBenchmarkActivity.Begin("0"));
        using var activity = MacBenchmarkActivity.Begin("1");
        if (OperatingSystem.IsMacOS())
        {
            Assert.NotNull(activity);
            activity.Dispose(); // Disposing the same token again must be safe.
        }
        else Assert.Null(activity);
    }

    [Fact]
    public void DefaultLaunchUsesPackagedAndroid17AndTemporaryStorage()
    {
        var launch = AndroidLauncher.Parse([]);
        var assets = AndroidAssets.Resolve(launch, AppContext.BaseDirectory, _ => null, AppContext.BaseDirectory);
        Assert.Equal("37", AndroidTarget.Current.Api);
        Assert.Equal("--live", launch.Mode);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "guest"), assets.Guest);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "android", "api37", Api37Images.System.Hash, "system.img"), assets.SystemImage);
        Assert.NotEqual(Path.GetDirectoryName(assets.SystemImage), assets.Vendor);
        Assert.Equal(2, assets.RequiredImages(launch).Length);
        Assert.Equal(assets.SystemDisk, Assert.Single(assets.RequiredImages(AndroidLauncher.Parse(["--binder"]))));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "kernel", "android", "unkernel.wasm"), assets.Kernel);
        assets.VerifyGuest(launch);
        var session = launch.SessionEnvironment(assets, null, null);
        foreach (var key in new[] { "DATA", "LIVE_TEST", "ADB_KEY", "NETWORK", "HOST_LOOPBACK", "VIRGL", "GPU", "COUNTER" })
            Assert.Null(session[key]);
    }

    [Theory]
    [InlineData("--components --chromium")]
    [InlineData("--components --setup")]
    [InlineData("--components --check")]
    [InlineData("--components --no-webview")]
    [InlineData("--webview --no-webview")]
    [InlineData("--api../")]
    [InlineData("--check --setup")]
    [InlineData("--accept-sdk-license --check")]
    [InlineData("--virgl --gpu")]
    [InlineData("--gpu-canvas --virgl")]
    [InlineData("--counter --network")]
    [InlineData("--binder --host-loopback")]
    [InlineData("--host-loopback=0")]
    [InlineData("--host-loopback=65536")]
    [InlineData("--host-loopback=80,")]
    [InlineData("--host-loopback=")]
    [InlineData("--host-loopback=example.org:80")]
    [InlineData("--host-loopback --host-loopback=8080")]
    [InlineData("--live --boot")]
    [InlineData("--binder --persist")]
    [InlineData("--drop-apk --persist")]
    [InlineData("--live-test --drop-apk")]
    public void RejectsInvalidCombinationsBeforeReadingFiles(string args) =>
        Assert.Throws<ArgumentException>(() => AndroidLauncher.Parse(args.Split(' ')));

    [Fact]
    public void HostLoopbackIsExplicitAndSeparateFromAdbAndInternetAccess()
    {
        var launch = AndroidLauncher.Parse(["--adb", "--network", "--snapshot"]);
        var assets = AndroidAssets.Resolve(launch, AppContext.BaseDirectory, _ => null, AppContext.BaseDirectory);
        var plain = launch.SessionEnvironment(assets, null, "adbkey.pub");
        Assert.Equal("1", plain["NETWORK"]);
        Assert.False(AndroidSession.NetworkOptions(plain["HOST_LOOPBACK"]).HostLoopback);
        var scoped = AndroidLauncher.Parse(["--host-loopback=8080,5173,8080", "--snapshot", "--counter"]);
        var values = scoped.SessionEnvironment(assets, null, null);
        Assert.Equal("1", values["NETWORK"]);
        Assert.Null(values["ADB_KEY"]);
        var policy = AndroidSession.NetworkOptions(values["HOST_LOOPBACK"]);
        Assert.True(policy.HostLoopback);
        Assert.Equal([5173, 8080], policy.HostLoopbackPorts);
        var all = AndroidLauncher.Parse(["--chromium", "--host-loopback"]);
        Assert.True(AndroidSession.NetworkOptions(all.HostLoopback).HostLoopback);
        Assert.Null(AndroidSession.NetworkOptions(all.HostLoopback).HostLoopbackPorts);
    }

    [Fact]
    public async Task ComponentsArePerCheckoutAndIndependentOfTheDemoAndNetwork()
    {
        var root = Directory.CreateTempSubdirectory("Rulidroid web ");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var launch = AndroidLauncher.Parse([]);
            AndroidAssets Resolve(AndroidLauncher request) =>
                AndroidAssets.Resolve(request, root.FullName, _ => null, Path.Combine(root.FullName, "cache"));
            var assets = Resolve(launch);
            var plan = await launch.PlanAsync(assets, token);
            Assert.Equal(WebComponents.WebView, plan.Selection);
            Assert.Contains(assets.WebView, plan.Pending);
            Assert.DoesNotContain(assets.Browser, plan.Pending);
            Assert.NotNull(plan.Choose);
            var both = plan.Choose(WebComponents.Chromium);
            Assert.Equal(4, both.Pending.Length);
            Assert.Equal(3, AndroidImageCache.Downloads(both.Pending).Length);
            Assert.Null(assets.ReadComponents());
            assets.SaveComponents(both.Selection);
            var next = await launch.PlanAsync(Resolve(launch), token);
            Assert.Null(next.Choose);
            Assert.Equal(both.Selection, next.Selection);
            var session = launch.SessionEnvironment(assets, null, null, next.Selection);
            Assert.NotNull(session["CHROMIUM_DIR"]);
            Assert.NotNull(session["WEBVIEW_DIR"]);
            Assert.Null(session["CHROMIUM"]);
            Assert.Null(session["WEBVIEW"]);
            Assert.Null(session["NETWORK"]);
            var edit = await AndroidLauncher.Parse(["--components"]).PlanAsync(assets, token);
            Assert.NotNull(edit.Choose);
            assets.SaveComponents(edit.Choose(WebComponents.None).Selection);
            var stock = await launch.PlanAsync(assets, token);
            Assert.Null(stock.Choose);
            Assert.Equal(2, stock.Pending.Length);
            Assert.Equal(WebComponents.WebView, AndroidLauncher.Parse(["--setup"]).SelectComponents(null));
            Assert.Equal(WebComponents.None, AndroidLauncher.Parse(["--setup", "--no-webview"]).SelectComponents(both.Selection));
            var demo = AndroidLauncher.Parse(["--chromium"]);
            Assert.Equal(assets.Guest, Resolve(demo).Guest);
            Assert.Equal(WebComponents.Chromium, demo.SelectComponents(assets.ReadComponents()));
            var archive = Path.Combine(root.FullName, "artifacts", "android", "chromium", Api37Images.ChromiumRevision + ".zip");
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            File.WriteAllBytes(archive, []);
            var local = Resolve(demo);
            Assert.Equal(archive, local.WebView.LocalZip);
            Assert.Equal(archive, local.Browser.LocalZip);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void GraphicsAndNetworkModesAreIndependentOfArgumentOrder()
    {
        var launch = AndroidLauncher.Parse(["--persist", "--virgl", "--gles", "--adb"]);
        var assets = AndroidAssets.Resolve(launch, AppContext.BaseDirectory, _ => null, AppContext.BaseDirectory);
        var session = launch.SessionEnvironment(assets, null, "adbkey.pub");
        Assert.Equal("1", session["VIRGL"]);
        Assert.Equal("1", session["GLES"]);
        Assert.Equal("adbkey.pub", session["ADB_KEY"]);
        Assert.Null(session["NETWORK"]);
        Assert.Null(session["GPU"]);
        Assert.Null(session["SNAPSHOT"]);

        var resume = AndroidLauncher.Parse(["--virgl", "--snapshot"]).SessionEnvironment(assets, null, null);
        Assert.Equal("1", resume["VIRGL"]);
        Assert.Equal("1", resume["SNAPSHOT"]);

        var web = AndroidLauncher.Parse(["--chromium", "--gpu"]);
        var values = web.SessionEnvironment(assets, null, null);
        Assert.Equal("1", values["NETWORK"]);
        Assert.Equal("1", values["CHROMIUM"]);
        Assert.Equal("1", values["GPU"]);
        Assert.Null(values["VIRGL"]);
    }

    [Fact]
    public void ATestNeverOpensTheInteractiveDisk()
    {
        var app = AndroidLauncher.Parse(["--snapshot", "--gpu-canvas", "--counter"]);
        var assets = AndroidAssets.Resolve(app, AppContext.BaseDirectory, _ => null, AppContext.BaseDirectory);
        var normal = app.SessionEnvironment(assets, null, null);
        Assert.Equal(Path.Combine(assets.Output, "userdata", "android17.img"), normal["DATA"]);
        Assert.Equal("1", normal["GPU"]);
        Assert.Equal("1", normal["CANVAS"]);
        Assert.Equal("1", normal["COUNTER"]);
        var test = AndroidLauncher.Parse(["--adb", "--live-test", "--snapshot"]);
        Assert.Throws<ArgumentException>(() => test.SessionEnvironment(assets, null, "adbkey.pub"));
        var values = test.SessionEnvironment(assets, "captures", "adbkey.pub");
        Assert.Equal(Path.Combine("captures", "android17.img"), values["DATA"]);
        Assert.Equal("1", values["ADB_TEST"]);
        Assert.Equal("1", values["SNAPSHOT"]);
    }

    [Fact]
    public void ReadsOnlyTheSelectedProfileAndVerifiesPins()
    {
        var dir = Directory.CreateTempSubdirectory("Rulidroid tests ");
        try
        {
            var launch = AndroidLauncher.Parse(["--api37", "--live", "--network"]);
            var env = new Dictionary<string, string?> { ["ANDROID_HOME"] = Path.Combine(dir.FullName, "sdk") };
            AndroidAssets Resolve() => AndroidAssets.Resolve(launch, dir.FullName, name => env.GetValueOrDefault(name), dir.FullName);
            Assert.NotNull(Resolve().SystemDisk.Cache);
            var installed = Directory.CreateDirectory(Path.Combine(env["ANDROID_HOME"]!, "system-images",
                "android-37.0", "default", "arm64-v8a"));
            var installedImage = Path.Combine(installed.FullName, "system.img");
            File.WriteAllText(installedImage, "fixture");
            var sdk = Resolve();
            Assert.Equal(installedImage, sdk.SystemImage);
            Assert.Null(sdk.SystemDisk.Cache);
            string local = Directory.CreateDirectory(Path.Combine(sdk.Output, "arm64-v8a")).FullName;
            var image = Path.Combine(local, "system.img");
            Assert.Throws<FileNotFoundException>(() => AndroidAssets.VerifyFile(image, "bad", "fixture"));
            File.WriteAllText(image, "wrong image");
            Assert.Equal(image, Resolve().SystemImage);
            Assert.Throws<IOException>(() => AndroidAssets.VerifyFile(image, "bad", "fixture"));
            env["RULIDOT_ANDROID_IMAGE_DIR"] = dir.FullName;
            Assert.Equal(Path.Combine(dir.FullName, "system.img"), Resolve().SystemImage);
            env["RULIDOT_ANDROID_DEMO_DIR"] = dir.FullName;
            Assert.Throws<IOException>(() => Resolve().VerifyGuest(launch));
            env["RULIDOT_ANDROID_BENCHMARK"] = "canvas";
            Assert.Throws<ArgumentException>(() => Resolve());
        }
        finally { dir.Delete(recursive: true); }
    }
}
