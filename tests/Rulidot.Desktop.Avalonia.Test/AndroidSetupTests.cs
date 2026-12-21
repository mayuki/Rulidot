using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public sealed class AndroidSetupTests : AndroidImageFixture
{
    private static IEnumerable<T> Visible<T>(Window window) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

    private static Button Button(Window window, string text) =>
        Assert.Single(Visible<Button>(window), b => Equals(b.Content, text));

    private static void Click(Window window, Control control)
    {
        Desk.Pump();
        var p = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Desk.Pump();
    }

    private static void Capture(Window window, string name)
    {
        Desk.Pump();
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_SETUP_CAPTURES") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
    }

    private static Task<AndroidSetupPlan> NoRetry(CancellationToken token) => throw new InvalidOperationException();

    [Theory]
    [InlineData("--live", true)]
    [InlineData("--counter", true)]
    [InlineData("--live-test", false)]
    [InlineData("--boot", false)]
    [InlineData("--setup", false)]
    [InlineData("--check", false)]
    public void OnlyDesktopLaunchesUseGraphicalSetup(string argument, bool desktop) =>
        Assert.Equal(desktop, AndroidLauncher.Parse([argument]).Desktop);

    [Fact]
    public Task FirstRunRequiresConsentBeforeAnyRequest() => Desk.RunAsync(async () =>
    {
        var handler = new Transport([]);
        AndroidImage Missing(AndroidImageSource source) => new(source, Path.Combine(_root.FullName, source.Name), _root.FullName, null);
        bool launched = false;
        var plan = new AndroidSetupPlan([Missing(Api37Images.System), Missing(Api37Images.Vendor)], () => { });
        var window = new AndroidSetupWindow(NoRetry, () => launched = true, false, plan, http: new HttpClient(handler));
        window.Show();
        Capture(window, "first-run");
        var button = Button(window, "Download and start");
        Assert.False(button.IsEnabled);
        Assert.False(Assert.Single(Visible<CheckBox>(window)).IsChecked);
        Assert.Equal(new Uri(Api37Images.System.SdkTerms!), Assert.Single(Visible<HyperlinkButton>(window)).NavigateUri);
        Click(window, button);
        Click(window, Button(window, "Cancel"));
        await window.Operation;
        Assert.False(window.IsVisible);
        Assert.False(launched);
        Assert.Equal(0, handler.Requests);
        Assert.Empty(_root.GetFiles());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DownloadAfterFixingAnOverrideHonorsTheLicenseChoice(bool accepted) => Desk.RunAsync(async () =>
    {
        var zip = Archive();
        var image = Select(zip);
        image = image with { Source = image.Source with { SdkTerms = "https://example.invalid/terms" } };
        var handler = new Transport(zip);
        int launches = 0;
        var plan = new AndroidSetupPlan([image], () => { });
        var window = new AndroidSetupWindow(_ => Task.FromResult(plan), () => launches++, accepted,
            error: new IOException("Missing image"), http: new HttpClient(handler));
        window.Show();
        Desk.Pump();
        Click(window, Button(window, "Try again"));
        await window.Operation;
        if (!accepted)
        {
            Desk.Pump();
            Assert.Equal(0, handler.Requests);
            Assert.False(Button(window, "Download and start").IsEnabled);
            Click(window, Assert.Single(Visible<CheckBox>(window)));
            Click(window, Button(window, "Download and start"));
            await window.Operation;
        }
        Assert.Equal(1, handler.Requests);
        Assert.Equal(Payload, File.ReadAllBytes(image.FilePath));
        Assert.Equal(1, launches);
        Assert.False(window.IsVisible);
    });

    [Fact]
    public Task RetryRechecksLocalFilesAndLaunchesOnlyAfterVerification() => Desk.RunAsync(async () =>
    {
        var zip = Archive();
        var image = Select(zip);
        image = image with { Source = image.Source with { SdkTerms = "https://example.invalid/terms" } };
        var handler = new Transport(zip) { Status = HttpStatusCode.ServiceUnavailable };
        int launches = 0;
        bool configured = false;
        AndroidSetupPlan Resolve() => new([image], () => configured = File.ReadAllBytes(image.FilePath).SequenceEqual(Payload));
        var window = new AndroidSetupWindow(_ => Task.FromResult(Resolve()), () => launches++, false, Resolve(), http: new HttpClient(handler));
        window.Show();
        Desk.Pump();
        Click(window, Assert.Single(Visible<CheckBox>(window)));
        Assert.True(Button(window, "Download and start").IsEnabled);
        Capture(window, "ready");
        Assert.Equal(0, handler.Requests);
        Click(window, Button(window, "Download and start"));
        await window.Operation;
        Capture(window, "retry");
        Assert.Contains("503", Assert.Single(Visible<SelectableTextBlock>(window)).Text);
        Assert.False(configured);
        Assert.Equal(0, launches);
        Assert.Equal(1, handler.Requests);
        var local = Path.Combine(_root.FullName, "image.zip");
        File.WriteAllBytes(local, zip);
        image = image with { LocalZip = local };
        Click(window, Button(window, "Try again"));
        await window.Operation;
        Assert.True(configured);
        Assert.Equal(1, launches);
        Assert.Equal(1, handler.Requests);
        Assert.False(window.IsVisible);
    });

    private sealed class InterruptedDownload : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Body(Started)) });

        private sealed class Body(TaskCompletionSource started) : MemoryStream(new byte[65536])
        {
            // Advertise the pinned length but stall after the first chunk.
            public override long Length => Api37Images.Vendor.ArchiveSize;
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position == 0) return await base.ReadAsync(buffer, cancellationToken);
                started.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }

    [Fact]
    public Task ClosingDuringVendorDownloadCleansUpBeforeExiting() => Desk.RunAsync(async () =>
    {
        var handler = new InterruptedDownload();
        var image = new AndroidImage(Api37Images.Vendor, Path.Combine(_root.FullName, "vendor.img"), _root.FullName, null);
        bool launched = false;
        var plan = new AndroidSetupPlan([image], () => { });
        var window = new AndroidSetupWindow(NoRetry, () => launched = true, false, plan, http: new HttpClient(handler));
        window.Show();
        Capture(window, "vendor");
        Assert.Empty(Visible<CheckBox>(window));
        Click(window, Button(window, "Download and start"));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Desk.Pump();
        var bar = Assert.Single(Visible<ProgressBar>(window));
        Assert.False(bar.IsIndeterminate);
        Assert.Equal(100.0 * 65536 / Api37Images.Vendor.ArchiveSize, bar.Value, 5);
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_SETUP_CAPTURES") != null)
            await Task.Delay(650, TestContext.Current.CancellationToken);
        Capture(window, "progress");
        Assert.Single(_root.GetFiles("*.part"));
        window.Close();
        await window.Operation;
        Assert.Empty(_root.GetFiles("*.part"));
        Assert.False(File.Exists(image.FilePath));
        Assert.False(window.IsVisible);
        Assert.False(launched);
    });
}
