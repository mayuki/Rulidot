using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Rulidot.Samples.Android;

namespace Rulidot.Desktop.Avalonia.Test;

public class AndroidTests
{
    [Fact]
    public Task AndroidCanvasReceivesWaylandClick()
    {
        string? image = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_IMAGE_DIR");
        string? demo = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DEMO_DIR");
        Assert.SkipUnless(image != null && demo != null, "See samples/Rulidot.Samples.Android for the guest files");
        return Desk.RunAsync(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var token = timeout.Token;
            var temp = Directory.CreateTempSubdirectory();
            var clock = new Window();
            clock.Show();
            var host = new CompositorHost(Dispatcher.UIThread, clock);
            host.Log += Console.WriteLine;
            try
            {
                await using var guest = new GuestSession(host);
                guest.Log += line => { if (!line.StartsWith("[console]")) Console.WriteLine(line); };
                await guest.StartAsync(new SessionOptions
                {
                    ReadOnlyMounts = [(image, "/images"), (demo, "/demo")],
                    DataDisk = Path.Combine(temp.FullName, "data.img"),
                    Gl = false, Sound = false, Precompile = false
                }, token);
                var target = AndroidTarget.Current;
                var api = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_API") ?? "23";
                bool legacy = api == "23";
                if (!legacy) target.CheckApi(api);
                var script = legacy ? "/demo/guest.sh" : target.GuestScript(false);
                var version = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var run = guest.RunAsync($"unshare -m sh {script}", line =>
                {
                    Console.WriteLine(line);
                    if (line.StartsWith("Android ", StringComparison.Ordinal) && line.Contains(" / ART "))
                        version.TrySetResult(line);
                }, user: "root", cancellationToken: token);

                async Task WaitForFrame(long commits)
                {
                    while (host.WindowCount == 0 || host.Compositor.Counters.Commits < commits)
                    {
                        if (run.IsCompleted) Assert.Fail($"Guest exited early with status {await run}");
                        await Task.Delay(20, token);
                    }
                    Desk.Pump();
                }

                await WaitForFrame(1);
                var window = Assert.Single(host.Toplevels);
                Assert.Equal("Android on Rulidot", window.Title);
                Assert.Equal(new Size(480, 540), window.ClientSize);
                var pixel = new PixelPoint(10, 300);
                void Capture(string name)
                {
                    if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_SCREENSHOTS") is not { Length: > 0 } dir) return;
                    Directory.CreateDirectory(dir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(dir, name), new PngBitmapEncoderOptions());
                }

                Assert.Equal(0xfff4fbf8u, Desk.PixelAt(window, pixel));
                Capture("day.png");
                long next = host.Compositor.Counters.Commits + 1;
                window.View.InjectPointer(new Point(220, 470), SurfaceView.BtnLeft);
                await WaitForFrame(next);
                Assert.Equal(0xff101c33u, Desk.PixelAt(window, pixel));
                Capture("night.png");
                window.Close();
                Assert.Equal(0, await run.WaitAsync(token));
                Assert.True(version.Task.IsCompletedSuccessfully, "No Android runtime version was reported");
                Assert.Contains(legacy ? $" API {api} /" : $"{target.Name} API {target.Api} /", await version.Task);
            }
            finally
            {
                host.CloseAll();
                clock.Close();
                temp.Delete(true);
            }
        });
    }
}
