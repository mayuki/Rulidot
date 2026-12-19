using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Rulidot.Samples.Android;

namespace Rulidot.Desktop.Avalonia.Test;

public class AndroidLiveTests
{
    [Fact]
    public void ScaleTouchAndIgnoreBars()
    {
        Assert.Equal(new PixelPoint(220, 945), AndroidWindow.MapPoint(new Point(110, 472.5), new Size(360, 640), false));
        var wide = new Size(720, 640);
        Assert.Null(AndroidWindow.MapPoint(new Point(179, 12), wide, false));
        Assert.Null(AndroidWindow.MapPoint(new Point(540, 12), wide, false));
        Assert.Equal(new PixelPoint(360, 640), AndroidWindow.MapPoint(new Point(360, 320), wide, false));
        Assert.Equal(new PixelPoint(719, 0), AndroidWindow.MapPoint(new Point(600, -12), wide, true));
        Assert.Null(AndroidWindow.MapPoint(new Point(20, 50), new Size(360, 800), false));
        Assert.Null(AndroidWindow.MapPoint(default, default, true));
    }

    [Fact]
    public Task LauncherReceivesMouseAndHome()
    {
        var dir = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_LIVE_TEST");
        Assert.SkipUnless(!string.IsNullOrEmpty(dir), "Run samples/Rulidot.Samples.Android/run.sh --api34 --live-test");
        return Desk.RunAsync(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var clock = Stopwatch.StartNew();
            var window = new AndroidWindow();
            var events = new ConcurrentQueue<string>();
            window.Log += events.Enqueue;
            window.Show();

            Point At(int x, int y) =>
                window.ScreenImage.TranslatePoint(new Point(x / 2.0, y / 2.0), window)!.Value;
            uint Pixel(int x, int y)
            {
                var p = At(x, y);
                return Desk.PixelAt(window, new PixelPoint((int)p.X, (int)p.Y)) & 0xffffff;
            }
            bool Blue(int x, int y)
            {
                uint rgb = Pixel(x, y);
                return rgb >> 16 is > 45 and < 135 && (rgb & 255) > 210 && ((rgb >> 8) & 255) is > 100 and < 190;
            }
            bool Launcher() => Blue(196, 920) && Blue(624, 1140);
            void Capture(string name)
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
                Console.WriteLine($"Live display {name} at {clock.Elapsed.TotalSeconds:F1}s, frame {window.Frames}");
            }
            async Task Wait(string name, Func<bool> condition, int seconds)
            {
                var end = clock.Elapsed + TimeSpan.FromSeconds(seconds);
                for (;;)
                {
                    Desk.Pump();
                    if (window.Failure != null) throw window.Failure;
                    if (window.Frames > 0 && condition()) { Capture(name); return; }
                    if (clock.Elapsed >= end) Assert.Fail($"Timeout waiting for {name}");
                    await Task.Delay(100, timeout.Token);
                }
            }
            try
            {
                await Wait("home", Launcher, 480);
                var tap = At(220, 945);
                window.MouseDown(tap, MouseButton.Left);
                window.MouseUp(tap, MouseButton.Left);
                await Wait("gallery", () => Blue(268, 552) && Pixel(60, 300) == 0, 75);
                Assert.Contains(events, s => s.Contains("Android input 0 220 945"));
                Assert.Contains(events, s => s.Contains("Android input 1 220 945"));
                window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Home, RawInputModifiers.None);
                await Wait("return", Launcher, 105);
                Assert.Contains(events, s => s.Contains("Android input KEY 3"));
                Assert.Contains(events, s => s.Contains("ActivityTaskManager START") &&
                    s.Contains("com.android.gallery3d/.app.GalleryActivity") && s.Contains("result code=0"));
            }
            catch
            {
                Capture("failure");
                throw;
            }
            finally
            {
                window.Close();
                await window.Completion.WaitAsync(TimeSpan.FromSeconds(30));
                Desk.Pump();
                Assert.False(window.IsVisible);
            }
        });
    }
}
