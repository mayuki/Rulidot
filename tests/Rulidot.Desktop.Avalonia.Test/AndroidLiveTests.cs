using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Rulidot.Devices;
using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public partial class AndroidLiveTests
{
    [Fact]
    public void LiveTargetOwnsTheGuestPathsAndBootMessages()
    {
        var target = new AndroidTarget("99", "Future");
        Assert.Equal("/demo/api99/guest.sh", target.GuestScript(false));
        Assert.Equal("/demo/api99/live.sh", target.GuestScript(true));
        Assert.Equal("Android Future SELinux policy loaded (permissive)", target.PolicyLoaded);
        Assert.Equal("Android Future (API 99) servicemanager ready", target.ServicesReady);
        target.CheckApi("99");
        Assert.Throws<InvalidOperationException>(() => target.CheckApi("98"));
    }

    [Fact]
    public void BoundDisplayPlanesAndAcceptSingleFrameFallback()
    {
        Assert.Equal((-1, false, 0, false), AndroidFrame.Parse("RULIDOT_FRAME", false));
        Assert.Equal((-1, false, 0, false), AndroidFrame.Parse("RULIDOT_FRAME", true));
        Assert.Equal((-1, false, 0, true), AndroidFrame.Parse("RULIDOT_FRAME L", true));
        Assert.Equal((-1, false, 0, true), AndroidFrame.Parse("RULIDOT_FRAME L", false));
        Assert.Throws<IOException>(() => AndroidFrame.Parse("RULIDOT_FRAME L 0 1 36", true));
        Assert.Equal((0, false, 36, false), AndroidFrame.Parse("RULIDOT_FRAME 0 1 36", true));
        Assert.Equal((3, true, 1280, false), AndroidFrame.Parse("RULIDOT_FRAME 3 2 1280", true));
        Assert.Throws<IOException>(() => AndroidFrame.Parse("RULIDOT_FRAME 1 1 0", false));
        foreach (string bad in new[] { "-1 1 0", "4 1 0", "0 0 36", "0 3 0", "1 2 -1", "3 2 1281", "0 1 0 1" })
            Assert.Throws<IOException>(() => AndroidFrame.Parse($"RULIDOT_FRAME {bad}", true));
    }

    [Fact]
    public void AdbUsesOnePublicKeyAndALocalPort()
    {
        var key = Convert.ToBase64String(new byte[524]);
        Assert.Equal(key + " rulidot\n", System.Text.Encoding.ASCII.GetString(
            AndroidSession.AdbPublicKey(key + " private-comment\n" + key + " another\n")));
        Assert.Throws<InvalidDataException>(() => AndroidSession.AdbPublicKey("invalid"));
        Assert.Throws<InvalidDataException>(() => AndroidSession.AdbPublicKey(key + "\n" + key));
        Assert.Equal(5555, AndroidSession.AdbPort(null));
        Assert.Equal(0, AndroidSession.AdbPort("0"));
        Assert.Equal(65535, AndroidSession.AdbPort("65535"));
        foreach (var invalid in new[] { "0.0.0.0:5555", "-1", "65536" })
            Assert.Throws<ArgumentException>(() => AndroidSession.AdbPort(invalid));
    }

    [Fact]
    public void WindowsUsesAngleWithSoftwareFallback()
    {
        Assert.Equal(new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software },
            Rulidroid.App.WindowsRenderingModes(null));
        Assert.Equal(Win32RenderingMode.AngleEgl, Assert.Single(Rulidroid.App.WindowsRenderingModes("angle")));
        Assert.Equal(Win32RenderingMode.AngleEgl, Assert.Single(Rulidroid.App.WindowsRenderingModes("bitmap")));
        Assert.Equal(Win32RenderingMode.Software, Assert.Single(Rulidroid.App.WindowsRenderingModes("software")));
        Assert.Throws<ArgumentException>(() => Rulidroid.App.WindowsRenderingModes("metal"));
    }

    private sealed class Surface(AndroidOverlay overlay) : Control
    {
        public override void Render(DrawingContext context)
        {
            var target = new Rect(Bounds.Size);
            context.FillRectangle(Brushes.Blue, target);
            overlay.Draw(context, target);
        }
    }

    [Fact]
    public Task BlendPremultipliedRowsAndClearOnFallback() => Desk.RunAsync(() =>
    {
        using var overlay = new AndroidOverlay();
        var surface = new Surface(overlay);
        var window = new Window { Width = 360, Height = 640, Content = surface };
        window.Show();
        try
        {
            var pixels = new byte[720 * 36 * 4];
            for (int i = 0; i < pixels.Length; i += 4) pixels[i] = pixels[i + 3] = 128;
            overlay.SetImage(pixels, 36);
            surface.InvalidateVisual();
            Desk.Pump();
            Assert.Equal(0xff80007fu, Desk.PixelAt(window, new PixelPoint(100, 5)));
            Assert.Equal(0xff0000ffu, Desk.PixelAt(window, new PixelPoint(100, 30)));
            overlay.SetImage([], 0);
            surface.InvalidateVisual();
            Desk.Pump();
            Assert.Equal(0xff0000ffu, Desk.PixelAt(window, new PixelPoint(100, 5)));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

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
        var landscape = new Size(640, 480);
        Assert.Equal(new PixelPoint(960, 268), AndroidWindow.MapPoint(new Point(480, 194), landscape, false, true));
        Assert.Null(AndroidWindow.MapPoint(new Point(480, 59), landscape, false, true));
        Assert.Equal(new PixelPoint(1279, 719), AndroidWindow.MapPoint(new Point(646, 470), landscape, true, true));
    }

    [Fact]
    public async Task AndroidReceivesMouseAndKeys()
    {
        var dir = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_LIVE_TEST");
        Assert.SkipUnless(!string.IsNullOrEmpty(dir), "Run src/Rulidroid/run.sh --live-test");
        bool persistent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DATA"));
        bool snapshot = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_SNAPSHOT") == "1";
        var first = await RunSession(dir, persistent, snapshot);
        if (persistent && (snapshot || Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COUNTER") == "1" ||
            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_TEST") == "1" ||
            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DROP_TEST") == "1"))
            await RunSession(dir, persistent, snapshot, first);
    }

    // Check PCM at the host sound card, independently of MediaPlayer's
    // completion callback. Leave the physical speakers silent during tests.
    private sealed class SpeakerProbe : ISoundSink
    {
        private int _period, _cycles;
        private bool _negative;
        public TaskCompletionSource Tone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
        {
            if (Tone.Task.IsCompleted || format != new SoundFormat(48000, 2, SoundSampleFormat.S16LE)) return 0;
            // Expect 96 frames per cycle of the APK's 500 Hz tone on both
            // channels. Ignore dither near zero and tolerate the attack/release.
            for (; pcm.Length >= 4; pcm = pcm[4..])
            {
                int left = BinaryPrimitives.ReadInt16LittleEndian(pcm);
                int right = BinaryPrimitives.ReadInt16LittleEndian(pcm[2..]);
                _period++;
                if (left < -16 && right < -16) _negative = true;
                if (!_negative || left <= 16 || right <= 16) continue;
                _negative = false;
                _cycles = _period is >= 94 and <= 98 ? _cycles + 1 : 0;
                _period = 0;
                if (_cycles >= 40) Tone.TrySetResult();
            }
            return 0;
        }
    }

    private static async Task<ConcurrentQueue<string>> RunSession(string dir, bool persistent, bool snapshot,
        ConcurrentQueue<string>? previous = null)
    {
        bool restoring = previous != null;
        bool resume = snapshot && restoring;
        var events = new ConcurrentQueue<string>();
        var boot = resume ? previous! : events;
        await Desk.RunAsync(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var clock = Stopwatch.StartNew();
            var target = AndroidTarget.Current;
            var speaker = new SpeakerProbe();
            var window = new AndroidWindow(speaker);
            Assert.StartsWith($"Rulidroid · {target.Name}", window.Title);
            window.Log += line =>
            {
                events.Enqueue(line);
                if (line == target.PolicyLoaded || line == target.ServicesReady ||
                    line is "Waiting for platform_compat" or
                    "Waiting for Android boot completion" or "Waiting for Android user 0 to unlock" or
                    "Android reported sys.boot_completed=1, user 0 unlocked" or "Waiting for Launcher3" or
                    "Installing Counter into user 0" or "Installing HTTPS into user 0" or "Rulidot display connected" ||
                    line.StartsWith("Android input ", StringComparison.Ordinal))
                    Console.WriteLine($"Live event at {clock.Elapsed.TotalSeconds:F3}s: {line}");
            };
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
            // Check glyphs separately from icons. Broken integer vertex
            // attributes can leave Skia's entire glyph atlas invisible.
            unsafe bool TextVisible(Point start, Point end, bool light)
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                using var locked = frame.Lock();
                Assert.True(start.X >= 0 && start.Y >= 0 && end.X <= locked.Size.Width && end.Y <= locked.Size.Height);
                int ink = 0;
                for (int y = (int)start.Y; y < end.Y; y++)
                {
                    var row = (uint*)((byte*)locked.Address + y * locked.RowBytes);
                    for (int x = (int)start.X; x < end.X; x++)
                        if (light ? (row[x] & 0xc0c0c0) == 0xc0c0c0 : (row[x] & 0x808080) == 0) ink++;
                }
                return ink >= 5;
            }
            // Sample inside the Gallery and Camera icons, clear of their masks.
            bool Launcher() => target.Api == "37"
                ? Blue(220, 848) && Blue(626, 1054)
                : Blue(196, 920) && Blue(624, 1140);
            async Task CheckCameraMask(int x, int y)
            {
                if (target.Api != "37") return;
                // During the workspace animation the blue tile can cross
                // both samples before the lens reaches its final position.
                var deadline = clock.Elapsed + TimeSpan.FromSeconds(3);
                while ((!Blue(x, y + 4) || !Blue(x - 12, y - 28) || Blue(x - 32, y - 30)) && clock.Elapsed < deadline)
                {
                    await Task.Delay(100, timeout.Token);
                    Desk.Pump();
                }
                // Check the blue fill and a corner inside the SDK's original square.
                Assert.True(Blue(x - 12, y - 28) && !Blue(x - 32, y - 30), "Expected a round Camera icon.");
            }
            // Light list, search field and the Network & internet icon.
            bool Settings() => (Pixel(36, 640) >> 16) > 225 && (Pixel(680, 850) >> 16) > 225 &&
                (target.Api == "37"
                    ? Pixel(502, 112) == 0xffffff && Pixel(74, 508) >> 16 < 205
                    : (Pixel(502, 342) >> 16) > 245 && (Pixel(64, 468) >> 16) < 165);
            PixelPoint? FindSettings()
            {
                // The keyboard shortcut can appear late, moving Settings to
                // the next row. Locate the white gear on its slate tile.
                static bool Slate(uint rgb) => rgb >> 16 is > 60 and < 90 &&
                    ((rgb >> 8) & 255) is > 78 and < 110 && (rgb & 255) is > 130 and < 165;
                if (target.Api == "37")
                {
                    // The newer drawer starts below the search bar.
                    foreach (var p in new[] { new PixelPoint(638, 416), new PixelPoint(80, 596) })
                        if (Slate(Pixel(p.X - 24, p.Y - 24)) && Slate(Pixel(p.X + 24, p.Y + 24)) &&
                            Pixel(p.X, p.Y) >> 16 > 220)
                            return p;
                    return null;
                }
                if ((Pixel(60, 992) >> 16) < 185) return null;
                foreach (var p in new[] { new PixelPoint(80, 560), new PixelPoint(638, 380) })
                    if (Slate(Pixel(p.X - 26, p.Y - 26)) && Slate(Pixel(p.X + 26, p.Y + 26)) &&
                        Pixel(p.X, p.Y) >> 16 > 220)
                        return p;
                return null;
            }
            void Click(int x, int y, MouseButton button = MouseButton.Left)
            {
                var p = At(x, y);
                window.MouseDown(p, button);
                window.MouseUp(p, button);
            }
            void Press(PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
            {
                window.KeyPressQwerty(key, mods);
                window.KeyReleaseQwerty(key, mods);
            }
            // Only the headless platform's in-memory clipboard is used here.
            async Task CheckSelection(string expected, PhysicalKey action, RawInputModifiers modifier)
            {
                Assert.NotNull(window.Clipboard);
                Press(PhysicalKey.A, modifier);
                Press(action, modifier);
                for (int i = 0; i < 50; i++)
                {
                    if (await window.Clipboard.TryGetTextAsync() == expected) return;
                    await Task.Delay(50, timeout.Token);
                }
                Assert.Fail($"Unexpected selection after {action}");
            }
            async Task SwipeUp()
            {
                window.MouseDown(At(360, 1080), MouseButton.Left);
                for (int i = 1; i <= 12; i++)
                {
                    await Task.Delay(40, timeout.Token);
                    window.MouseMove(At(360, 1080 - i * 70));
                }
                window.MouseUp(At(360, 240), MouseButton.Left);
            }
            async Task Drop(string path)
            {
                using var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                Assert.NotNull(file);
                using var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.CreateFile(file));
                foreach (var type in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
                    window.DragDrop(At(360, 640), type, transfer, DragDropEffects.Copy, RawInputModifiers.None);
                Desk.Pump();
            }
            async Task OpenDrawer(string name, Func<bool>? opened = null)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    int before = events.Count;
                    await SwipeUp();
                    // Launcher3 can already have closed the drawer by the time
                    // the touch release reaches the log. Check the settled UI.
                    await Task.Delay(1200, timeout.Token);
                    Desk.Pump();
                    if (attempt == 0 && Launcher())
                    {
                        Capture("workspace-returned");
                        continue;
                    }
                    await Wait(name, () => (opened?.Invoke() ?? FindSettings() != null) &&
                        events.Skip(before).Contains("Android input 1 360 240"), 120);
                    Assert.Contains("Android input 0 360 1080", events.Skip(before));
                    return;
                }
            }
            void Capture(string name)
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                if (resume) name = "resume-" + name;
                frame.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
                Console.WriteLine($"Live display {name} at {clock.Elapsed.TotalSeconds:F3}s, frame {window.Frames}");
            }
            async Task Wait(string name, Func<bool> condition, int seconds)
            {
                var end = clock.Elapsed + TimeSpan.FromSeconds(seconds);
                for (;;)
                {
                    if (window.Failure != null) throw window.Failure;
                    if (window.Frames > 0)
                    {
                        // Guest event logs and the Avalonia render tick can both
                        // arrive after the last frame of a static screen.
                        Desk.Pump();
                        if (condition()) { Capture(name); return; }
                    }
                    if (clock.Elapsed >= end) Assert.Fail($"Timeout waiting for {name}");
                    await Task.Delay(100, timeout.Token);
                }
            }
            try
            {
                const string defaultNetwork = "ConnectivityService default network=";
                bool layers = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_GPU") == "1";
                if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_TEST") == "1")
                {
                    await Wait("adb-ready", () => window.AdbEndpoint != null, 480);
                    var address = window.AdbEndpoint!;
                    Assert.StartsWith("127.0.0.1:", address);
                    var demo = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DEMO_DIR")!;
                    var apk = Path.Combine(demo, target.Bundle, "counter.apk");
                    var copy = Path.Combine(dir, "adb-roundtrip.apk");
                    const string remote = "/sdcard/rulidot-transfer.apk";
                    bool Number(uint button) => Pixel(170, 1030) == button && Pixel(30, 740) == 0x10202a;
                    Task<string> Device(params string[] args) => Adb(timeout.Token, ["-s", address, .. args]);
                    try
                    {
                        await Adb(timeout.Token, "connect", address);
                        Assert.Equal("device", await Device("get-state"));
                        Console.WriteLine($"ADB connected at {clock.Elapsed.TotalSeconds:F3}s");
                        Assert.Equal("2000", await Device("shell", "id", "-u"));
                        Assert.Equal(target.Api, await Device("shell", "getprop", "ro.build.version.sdk"));
                        Assert.Equal("1", await Device("shell", "getprop", "ro.adb.secure"));
                        if (target.Api == "37")
                        {
                            if (!restoring)
                            {
                                void Control(string name)
                                {
                                    var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
                                    Assert.True(button.IsEffectivelyEnabled);
                                    var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                                    window.MouseDown(center, MouseButton.Left);
                                    window.MouseUp(center, MouseButton.Left);
                                }

                                async Task<int> MediaVolume() => int.Parse(await Device("shell",
                                    "dumpsys audio | grep -A7 '^- STREAM_MUSIC:' | sed -n 's/.*streamVolume://p'"));
                                async Task CheckPower(string expected)
                                {
                                    // Android stops accepting input while it is still entering sleep.
                                    string state;
                                    var end = clock.Elapsed + TimeSpan.FromSeconds(10);
                                    do
                                    {
                                        state = await Device("shell", "dumpsys power | grep mWakefulness=");
                                        if (state.Contains("mWakefulness=" + expected)) return;
                                        await Task.Delay(150, timeout.Token);
                                    } while (clock.Elapsed < end);
                                    Assert.Fail($"Expected {expected}, got {state}");
                                }
                                int original = await MediaVolume();
                                Control("VolumeUp");
                                await Wait("volume-up", () => events.Any(s => s.StartsWith($"RULIDOT_VOLUME {original + 1} ")), 10);
                                Assert.Equal(original + 1, await MediaVolume());
                                Control("VolumeDown");
                                await Wait("volume-down", () => events.Any(s => s.StartsWith($"RULIDOT_VOLUME {original} ")), 10);
                                Assert.Equal(original, await MediaVolume());

                                Control("RotateLeft");
                                await Wait("landscape", () => window.ScreenImage.Landscape &&
                                    window.ScreenImage.Bounds.Size == new Size(640, 360), 20);
                                Assert.Equal("lock 1", await Device("shell", "wm", "user-rotation"));
                                Click(970, 360);
                                await Wait("landscape-touch", () => events.Contains("Android input 1 970 360"), 10);
                                Control("Power");
                                await Wait("sleep", () => events.Contains("RULIDOT_PANEL OFF"), 15);
                                await CheckPower("Asleep");
                                int wake = events.Count;
                                Control("Power");
                                await Wait("wake", () => events.Skip(wake).Contains("RULIDOT_PANEL ON"), 15);
                                await CheckPower("Awake");
                                Control("RotateRight");
                                await Wait("portrait", () => !window.ScreenImage.Landscape &&
                                    window.ScreenImage.Bounds.Size == new Size(360, 640), 20);
                                Assert.Equal("lock 0", await Device("shell", "wm", "user-rotation"));
                            }
                            await CheckAdbTunnels(Device, Path.Combine(demo, target.Bundle, "devnet.apk"), timeout.Token);
                        }
                        Assert.Equal("Service apexservice: found", await Device("shell", "service", "check", "apexservice"));
                        var systemServer = await Device("shell", "pidof", "system_server");
                        Assert.True(int.TryParse(systemServer, out var serverPid) && serverPid > 1);
                        Assert.Equal(systemServer, await Device("shell", "dumpsys", "--pid", "device_lock"));
                        var apex = await Device("shell", "cmd", "package", "list", "packages", "--apex-only", "-f");
                        Assert.Contains("/system/apex/com.android.devicelock.apex=com.android.devicelock", apex);
                        if (target.Api == "37")
                        {
                            Assert.Equal("true", await Device("shell", "getprop", "ro.dalvik.vm.enable_uffd_gc"));
                            Assert.Contains("/system/apex/com.android.art.apex=com.android.art", apex);
                            Assert.Contains("/system/apex/com.android.crashrecovery.apex=com.android.crashrecovery", apex);
                            Assert.Equal(systemServer, await Device("shell", "dumpsys", "--pid", "wifi"));
                            Assert.Equal("1", await Device("shell", "getprop", "sys.trace.traced_started"));
                            Assert.Contains("CGROUP_INET_INGRESS: 0", await Device("shell", "dumpsys", "connectivity"));
                            if (!restoring)
                            {
                                // A successful am start can still be followed by a crash in onResume.
                                const string enabled = "development_settings_enabled";
                                await Device("shell", "settings", "put", "global", enabled, "1");
                                var launch = await Device("shell", "am", "start", "-W", "-a",
                                    "android.settings.APPLICATION_DEVELOPMENT_SETTINGS");
                                Assert.Contains("Status: ok", launch);
                                var activities = await Device("shell", "dumpsys", "activity", "activities");
                                Assert.Contains(activities.Split('\n'), line => line.Contains("topResumedActivity=") &&
                                    line.Contains("com.android.settings/.Settings$DevelopmentSettingsActivity"));
                                // Tap the master switch on the SDK's 720x1280 display. This also
                                // exercises the reset controllers and Traceur's settings observer.
                                await Device("shell", "input", "tap", "630", "198");
                                await Task.Delay(1000, timeout.Token);
                                Assert.Equal("0", await Device("shell", "settings", "get", "global", enabled));
                                Assert.Equal(systemServer, await Device("shell", "pidof", "system_server"));
                                var crashes = await Device("logcat", "-b", "crash", "-d");
                                Assert.DoesNotContain("Process: com.android.settings,", crashes);
                                Assert.DoesNotContain("Process: com.android.traceur,", crashes);
                                await Device("shell", "input", "keyevent", "BACK");
                                await Device("shell", "settings", "delete", "global", enabled);
                            }
                        }
                        else
                        {
                            Assert.Contains("/system/apex/com.android.art.capex=com.android.art", apex);
                            Assert.Contains("/system/apex/com.android.vndk.current.apex=com.android.vndk.v34", apex);
                        }
                        Assert.DoesNotContain("com.android.devicelockcontroller", await Device("logcat", "-b", "crash", "-d"));
                        string marker = Guid.NewGuid().ToString("N");
                        await Device("shell", "log", "-t", "RulidotAdbTest", marker);
                        Assert.Contains(marker, await Device("logcat", "-d", "-s", "RulidotAdbTest"));
                        if (target.SoftwareCodecs)
                        {
                            Assert.Contains("/system/apex/com.android.media.swcodec.apex=com.android.media.swcodec", apex);
                            if (!restoring)
                                Assert.Contains("Success", await Device("install", "-r", Path.Combine(demo, target.Bundle, "media.apk")));
                            var result = await Device("shell", "am", "instrument", "-w", "org.rulidot.media/.MediaTest");
                            Assert.True(result.Contains("media=WAV G711 VP8 MediaPlayer") && result.Contains("INSTRUMENTATION_CODE: -1"), result);
                            if (target.AudioOutput)
                            {
                                await speaker.Tone.Task.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
                                Console.WriteLine("Host received the 500 Hz test tone in 48 kHz stereo");
                            }
                            Console.WriteLine($"Media verified WAV, MediaPlayer, G.711 and VP8 at {clock.Elapsed.TotalSeconds:F3}s");
                        }
                        if (target.EmulatedStorage)
                        {
                            Assert.Contains("emulated;0 mounted", await Device("shell", "sm", "list-volumes"));
                            if (!restoring)
                                Assert.Contains("Success", await Device("install", "-r", Path.Combine(demo, target.Bundle, "storage.apk")));
                            var result = await Device("shell", "am", "instrument", "-w", "-e", "mode",
                                restoring ? "read" : "write", "org.rulidot.storage/.StorageTest");
                            Assert.True(result.Contains("INSTRUMENTATION_CODE: -1"), result);
                            Assert.Equal("Rulidroid storage", await Device("shell", "cat", "/sdcard/Download/Rulidroid.txt"));
                        }
                        if (!restoring)
                        {
                            await Device("push", apk, remote);
                            Assert.Contains("Success", await Device("install", "-r", apk));
                        }
                        await Device("pull", remote, copy);
                        Assert.Equal(File.ReadAllBytes(apk), File.ReadAllBytes(copy));
                        Assert.StartsWith("package:", await Device("shell", "pm", "path", "org.rulidot.counter"));
                        if (!resume)
                            Assert.Contains("Status: ok", await Device("shell", "am", "start", "-W", "-n",
                                "org.rulidot.counter/.CounterActivity"));
                        if (!restoring)
                        {
                            await Wait("adb-installed", () => Number(0x7de8c3), 45);
                            await Device("shell", "input", "tap", "360", "1030");
                        }
                        await Wait("adb-increment", () => Number(0xffbc84), 45);
                    }
                    finally { await Adb(timeout.Token, "disconnect", address); }
                    return;
                }
                bool browser = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM") == "1";
                if (browser || Environment.GetEnvironmentVariable("RULIDOT_ANDROID_WEBVIEW") == "1")
                {
                    // Find the first blue link in Further Reading on the rendered
                    // page. Its vertical position depends on text wrapping.
                    unsafe int LinkY()
                    {
                        using var frame = window.CaptureRenderedFrame();
                        Assert.NotNull(frame);
                        using var locked = frame.Lock();
                        var start = At(80, 640);
                        var end = At(460, 1160);
                        Assert.True(start.X >= 0 && start.Y >= 0 && end.X <= locked.Size.Width &&
                            end.Y <= locked.Size.Height);
                        for (int y = (int)start.Y; y < end.Y; y++)
                        {
                            var row = (uint*)((byte*)locked.Address + y * locked.RowBytes);
                            int blue = 0;
                            for (int x = (int)start.X; x < end.X; x++)
                                if ((row[x] & 255) > 180 && (row[x] & 255) > ((row[x] >> 16) & 255) + 70)
                                    blue++;
                            if (blue > 12) return 640 + (y - (int)start.Y) * 2 + 6;
                        }
                        return -1;
                    }
                    // Web fonts can change the line breaks after the first paint.
                    int linkY = -1;
                    TimeSpan moved = default;
                    bool LinkSettled()
                    {
                        int y = LinkY();
                        if (y != linkY) { linkY = y; moved = clock.Elapsed; }
                        return y > 0 && (clock.Elapsed - moved).TotalMilliseconds >= (browser ? 1800 : 400);
                    }

                    if (browser)
                    {
                        // If Chromium offers notifications, decline only on the
                        // pinned dialog with a blue button and dimmed background.
                        bool NotificationPrompt() => Pixel(476, 956) == (target.Api == "37" ? 0x4e5e8b : 0x495d92) &&
                            Pixel(100, 950) >> 16 > 230 && Pixel(24, 860) >> 16 < 140;
                        // The IDN table on the linked page has light grey borders
                        // on both sides. After a swipe it spans the screen centre.
                        bool Table(int y) => Pixel(38, y) >> 16 is >= 215 and <= 235 &&
                            Pixel(682, y) >> 16 is >= 215 and <= 235 && Pixel(30, y) == 0xffffff;

                        // A fling can carry the bottom of the table close to
                        // the top of the screen when the page reaches the footer.
                        bool ScrolledTable() => Table(180) || Table(350) || Table(530);
                        bool ExampleDomains() => !ScrolledTable() && !Table(740) && !Table(1140) && LinkSettled();

                        await Wait("chromium-start", () =>
                        {
                            Assert.DoesNotContain(events, s => s.StartsWith("DEBUG ") && s.Contains(">>> org.chromium.chrome <<<"));
                            return !Launcher() && boot.Any(s => s.StartsWith("Chromium APK PID=")) &&
                                (NotificationPrompt() || LinkSettled());
                        }, resume ? 45 : 480);
                        if (NotificationPrompt()) Click(370, 958);
                        await Wait("chromium", LinkSettled, 35);
                        Assert.Contains(boot, s => s.Contains("ActivityTaskManager Displayed org.chromium.chrome/"));
                        Assert.Contains(boot, s => s.Contains("org.chromium.chrome:sandboxed_process") &&
                            (target.Api != "37" || s.Contains("NativeOnlySandboxedProcessService")));
                        if (target.Api == "37" && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_VIRGL") == "1")
                        {
                            var driver = Assert.Single(boot, s => s.StartsWith("Chromium graphics: "));
                            if (window.AdbEndpoint is { } endpoint)
                                await CheckChromiumGpu(endpoint, driver.StartsWith("Chromium graphics: VirGL"), timeout.Token);
                        }

                        Assert.True(events.Contains("Rulidot keyboard ime"), "Refresh the guest with build.sh --keyboard");
                        Assert.NotNull(window.Clipboard);
                        Press(PhysicalKey.L, RawInputModifiers.Meta);
                        await Wait("address", () => events.Contains("Android input KEY 40 4096") &&
                            Pixel(64, 600) >> 16 < 245, 15);
                        await Task.Delay(350, timeout.Token);
                        window.KeyTextInput("Rulidot 123: ");
                        var request = new TextInputMethodClientRequestedEventArgs
                        {
                            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent
                        };
                        window.ScreenImage.RaiseEvent(request);
                        Assert.NotNull(request.Client);
                        request.Client.SetPreeditText("にほんご", 4);
                        Press(PhysicalKey.Enter);
                        request.Client.SetPreeditText(null, 0);
                        window.KeyTextInput("日本語");
                        await CheckSelection("Rulidot 123: 日本語", PhysicalKey.C, RawInputModifiers.Meta);
                        Assert.DoesNotContain("Android input KEY 66", events);
                        await Task.Delay(250, timeout.Token);
                        Capture("keyboard");
                        foreach (char c in "Ab 12: ") window.KeyTextInput(c.ToString());
                        window.KeyTextInput("日本語12");
                        Press(PhysicalKey.Backspace);
                        Press(PhysicalKey.ArrowLeft);
                        window.KeyTextInput("!");
                        await CheckSelection("Ab 12: 日本語!1", PhysicalKey.X, RawInputModifiers.Meta);
                        Assert.DoesNotContain(events, s => s.Contains("日本語") || s.Contains("RULIDOT_SELECTION")
                            || s.Contains("TEXT "));
                        await window.Clipboard.SetTextAsync("https://www.iana.org/domains/reserved");
                        Press(PhysicalKey.V, RawInputModifiers.Meta);
                        await Task.Delay(500, timeout.Token);
                        Capture("pasted");
                        Press(PhysicalKey.Enter);
                        // The table border can appear before the text and links.
                        // A forced reload used to hide stale buffers on navigation.
                        // Require both round trips to paint without intervention.
                        await Wait("navigated", () => Table(1140) && !ScrolledTable() && LinkY() > 0, 35);
                        await Task.Delay(450, timeout.Token);
                        window.MouseWheel(At(350, 650), new Vector(0, -6));
                        await Wait("wheel", () => Table(740), 15);
                        Press(PhysicalKey.Escape);
                        linkY = -1;
                        await Wait("keyboard-back", () => events.Contains("Android input KEY 4") && ExampleDomains(), 35);

                        // Give the browser a distinct down and up timestamp.
                        var point = At(200, linkY + 2);
                        window.MouseDown(point, MouseButton.Left);
                        await Task.Delay(130, timeout.Token);
                        window.MouseUp(point, MouseButton.Left);
                        await Wait("chromium-linked", () => Table(1140) && !ScrolledTable() && LinkY() > 0, 35);
                        Assert.Contains($"Android input 1 200 {linkY + 2}", events);
                        await Task.Delay(400, timeout.Token);
                        await SwipeUp();
                        await Task.Delay(1000, timeout.Token);
                        await Wait("chromium-scroll", ScrolledTable, 15);
                        int beforeReturn = events.Count;
                        Click(360, 240, MouseButton.Right);
                        linkY = -1;
                        await Wait("chromium-back", () => events.Skip(beforeReturn).Contains("Android input KEY 4")
                            && ExampleDomains(), 35);
                        Assert.DoesNotContain(events, s => s.Contains("Failed to create android native fence sync object"));
                        if (layers) Assert.True(window.ScreenImage.UiFrames > 0, "Expected a separate browser UI.");
                        return;
                    }

                    const string home = "https://www.iana.org/help/example-domains";
                    const string reserved = "https://www.iana.org/domains/reserved";
                    bool ReadyPage(int from, string url, string title, bool back)
                    {
                        var failure = events.FirstOrDefault(s => s.StartsWith("RulidotWebView Failed "));
                        Assert.True(failure == null, failure);
                        var apk = boot.FirstOrDefault(s => s.StartsWith("WebView APK PID="));
                        if (apk == null) return false;
                        var identity = apk["WebView APK ".Length..apk.IndexOf(" parent=", StringComparison.Ordinal)];
                        return events.Skip(from).Contains($"RulidotWebView Ready {url} title={title} " +
                            $"back={(back ? "true" : "false")} {identity} accelerated=true");
                    }
                    if (!resume)
                        await Wait("webview-ready", () => ReadyPage(0, home, "Example Domains", false), 480);
                    await Wait("webview", LinkSettled, 45);
                    int beforeLink = events.Count;
                    Click(200, linkY);
                    await Wait("webview-linked", () => ReadyPage(beforeLink, reserved,
                        "IANA-managed Reserved Domains", true), 35);
                    Assert.Contains($"Android input 1 200 {linkY}", events);
                    await Task.Delay(400, timeout.Token);
                    await SwipeUp();
                    await Task.Delay(1000, timeout.Token);
                    await Wait("webview-scroll", () => events.Any(s =>
                        s.StartsWith($"RulidotWebView Scrolled {reserved} y=")), 15);
                    int beforeBack = events.Count;
                    Click(360, 240, MouseButton.Right);
                    await Wait("webview-back", () => ReadyPage(beforeBack, home, "Example Domains", false)
                        && LinkY() > 0, 35);
                    Assert.Contains("Android input KEY 4", events);
                    int beforeReload = events.Count;
                    Click(650, 80);
                    await Wait("webview-reload", () => ReadyPage(beforeReload, home, "Example Domains", false)
                        && LinkY() > 0, 35);
                    Assert.Contains("Android input 1 650 80", events);
                    Assert.Contains(boot, s => System.Text.RegularExpressions.Regex.IsMatch(s,
                        @"^Android NAT DNS=[1-9][0-9]* TCP=[1-9][0-9]*$"));
                    Assert.Contains(boot, s => s.Contains("Current WebView package (name, version): (com.android.webview,"));
                    Assert.Contains(boot, s => s.Contains("com.android.webview:sandboxed_process"));
                    return;
                }
                if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_HTTPS") == "1")
                {
                    // Require two successful downloads by the installed process,
                    // with a real pointer click on the rendered retry button.
                    bool Downloaded(int request)
                    {
                        var failure = events.FirstOrDefault(s => s.StartsWith("RulidotHttps Failed "));
                        Assert.True(failure == null, failure);
                        var apk = boot.FirstOrDefault(s => s.StartsWith("HTTPS APK PID="));
                        var service = boot.FirstOrDefault(s => s.StartsWith(defaultNetwork));
                        if (apk == null || service == null) return false;
                        var identity = apk["HTTPS APK ".Length..apk.IndexOf(" parent=", StringComparison.Ordinal)];
                        var network = service[defaultNetwork.Length..].Split(' ')[0];
                        var suffix = $" request={request} {identity}";
                        var state = events.FirstOrDefault(s => s.StartsWith("RulidotHttps ConnectivityManager ") &&
                            s.EndsWith(suffix));
                        if (state == null) return false;
                        Assert.Equal($"RulidotHttps ConnectivityManager active={network} connected=true " +
                            "transport=ETHERNET interface=eth0 internet=true validated=true callback=available" +
                            suffix, state);
                        return events.SkipWhile(s => s != state).Any(s =>
                            s.StartsWith("RulidotHttps OK HTTP 200 bytes=") && s.Contains(" cipher=TLS_") &&
                            s.Contains(" peer=") && s.EndsWith($" network={network}" + suffix)) &&
                            Pixel(180, 1150) == 0x7de8c3;
                    }
                    if (resume)
                    {
                        await Wait("https", () => Pixel(180, 1150) == 0x7de8c3, 45);
                        Click(360, 1150);
                        await Wait("https-again", () => Downloaded(3), 45);
                        Assert.Contains(events, s => System.Text.RegularExpressions.Regex.IsMatch(s,
                            @"^Android NAT DNS=[0-9]+ TCP=[1-9][0-9]*$"));
                        return;
                    }
                    await Wait("https", () => Downloaded(1), 480);
                    Click(360, 1150);
                    await Wait("https-again", () => Downloaded(2), 45);
                    Assert.Contains("Android input 0 360 1150", events);
                    Assert.Contains("Android input 1 360 1150", events);
                    Assert.Equal(2, events.Count(s => s.StartsWith("RulidotHttps ConnectivityManager ")));
                    Assert.Equal(2, events.Count(s => s.StartsWith("RulidotHttps OK HTTP 200 ")));
                    Assert.Contains(events, s => s.StartsWith("RulidotHttps DNS "));
                    Assert.Contains(events, s => System.Text.RegularExpressions.Regex.IsMatch(s,
                        @"^Android NAT DNS=[1-9][0-9]* TCP=[1-9][0-9]*$"));
                    return;
                }
                if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_GLES") == "1")
                {
                    // Sample the actual window before and after a touch, independently
                    // of the GL thread's own glReadPixels and renderer report.
                    bool Triangle(bool orange)
                    {
                        uint rgb = Pixel(360, 640);
                        uint red = rgb >> 16, blue = rgb & 255;
                        return Pixel(50, 250) >> 16 < 30 &&
                            (orange ? red > 160 && blue < 50 : blue > 160 && red < 50);
                    }
                    // Resume with the previous tap visible, then require a new draw in the same context.
                    await Wait("triangle", () => Triangle(resume) &&
                        boot.Any(s => s.StartsWith("Gles APK PID=")) &&
                        boot.Any(s => s.StartsWith("RulidroidGL draw+read ")), resume ? 45 : 480);
                    string renderer = Assert.Single(boot, s => s.StartsWith("RulidroidGL renderer "));
                    Assert.Contains(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_VIRGL") == "1"
                        ? "virgl" : "SwiftShader", renderer);
                    Click(360, 640);
                    await Wait("triangle-tap", () => Triangle(!resume), 30);
                    Assert.Contains("Android input 1 360 640", events);
                    return;
                }
                if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COUNTER") == "1")
                {
                    // Require both the app UID check in the guest and a
                    // change to the rendered button after an Avalonia click.
                    bool Ready() => Pixel(170, 1030) == 0x7de8c3 && Pixel(30, 740) == 0x10202a;
                    bool Incremented() => Pixel(170, 1030) == 0xffbc84 && Pixel(30, 740) == 0x10202a;
                    if (restoring)
                    {
                        // A second VM must display the saved value before any input.
                        await Wait("restored", () => Incremented() || Ready(), 480);
                        Assert.True(Incremented(), "Counter lost its saved value. Rebuild the APK with build.sh --counter.");
                        if (!snapshot)
                        {
                            Assert.Contains("Reusing Android settings for user 0", events);
                            Assert.Contains("Reusing Counter for user 0", events);
                        }
                    }
                    else
                    {
                        await Wait("counter", () => Ready() && events.Any(s => s.StartsWith("Counter APK PID=")), 480);
                        Click(360, 1030);
                        await Wait("increment", Incremented, 60);
                        Assert.Contains("Android input 0 360 1030", events);
                        Assert.Contains("Android input 1 360 1030", events);
                    }
                    Assert.Contains(boot, s => s.StartsWith("Counter APK PID="));
                    if (layers)
                    {
                        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()) &&
                            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CANVAS") == "1")
                            Assert.Contains("Android Canvas GPU coverage delivered", boot);
                        Assert.True(window.ScreenImage.LayerFrames > 0, "Expected a separate Counter surface.");
                        Assert.True(TextVisible(At(8, 4), At(62, 32), light: true), "The system clock was missing above Counter.");
                    }
                    if (persistent && !restoring) return;
                    var button = At(360, 1030);
                    window.MouseDown(button, MouseButton.Left);
                    await Wait("reset", Ready, 60);
                    window.MouseUp(button, MouseButton.Left);
                    await Task.Delay(500, timeout.Token);
                    Desk.Pump();
                    Assert.True(Ready());
                    return;
                }
                if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DROP_TEST") == "1")
                {
                    // Counter uses the SDK's default white Android glyph on a blue grid.
                    bool CounterIcon(int x, int y) => Pixel(x, y) >> 16 > 225 &&
                        Pixel(x, y - 20) >> 16 is > 50 and < 120 && (Pixel(x, y - 20) & 255) > 125;
                    bool updatedDrawer = target.Api == "37";
                    int iconX = updatedDrawer ? 638 : 80, iconY = updatedDrawer ? 236 : 380;
                    int shortcutY = updatedDrawer ? 688 : 744;
                    bool Shortcut() => Launcher() && CounterIcon(360, updatedDrawer ? shortcutY : 740);
                    await Wait(restoring ? "home-again" : "home", restoring ? Shortcut : Launcher, 480);
                    await CheckCameraMask(638, 1082);
                    Assert.DoesNotContain("Installing Counter into user 0", events);
                    Assert.DoesNotContain("Reusing Counter for user 0", events);
                    if (!restoring)
                    {
                        var demo = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DEMO_DIR")!;
                        await Drop(Path.Combine(demo, target.Bundle, "guest.sh"));
                        Assert.Equal("Drop one local .apk file at a time.", window.ApkNotice);
                        var bad = Path.Combine(dir, "invalid.apk");
                        await File.WriteAllTextAsync(bad, "Invalid APK", timeout.Token);
                        await Drop(bad);
                        await Wait("rejected", () => window.ApkNotice?.StartsWith("Install failed.") == true, 30);
                        Assert.Contains("valid APK", window.ApkNotice);
                        var apk = Path.Combine(dir, "テスト ' app.APK");
                        File.Copy(Path.Combine(demo, target.Bundle, "counter.apk"), apk);
                        await Drop(apk);
                        await Wait("dropped", () => window.ApkNotice?.StartsWith("Installing ") == false, 120);
                        Assert.StartsWith("Installed.", window.ApkNotice);
                        Assert.Contains("Dropped APK installed for user 0", events);
                        await Task.Delay(1000, timeout.Token);
                        await OpenDrawer("installed-drawer", () => Pixel(60, 992) >> 16 > 185 && CounterIcon(iconX, iconY));
                        // Long-press the new app and drag it onto the first workspace.
                        window.MouseDown(At(iconX, iconY), MouseButton.Left);
                        await Task.Delay(800, timeout.Token);
                        for (int i = 1; i <= 14; i++)
                        {
                            window.MouseMove(At(iconX + (360 - iconX) * i / 14, iconY + (shortcutY - iconY) * i / 14));
                            await Task.Delay(80, timeout.Token);
                        }
                        await Task.Delay(600, timeout.Token);
                        Desk.Pump();
                        Capture("drag");
                        window.MouseUp(At(360, shortcutY), MouseButton.Left);
                        await Wait("shortcut", Shortcut, 30);
                        // Allow Launcher3's asynchronous workspace update to reach disk.
                        await Task.Delay(1000, timeout.Token);
                    }
                    else
                    {
                        Assert.DoesNotContain("Dropped APK installed for user 0", events);
                        Click(360, shortcutY);
                        await Wait("launched", () => Pixel(170, 1030) == 0x7de8c3 && Pixel(30, 740) == 0x10202a &&
                            events.Any(s => s.StartsWith("ActivityTaskManager START u0 ") &&
                                s.Contains("android.intent.category.LAUNCHER") &&
                                s.Contains("cmp=org.rulidot.counter/.CounterActivity")), 60);
                        Click(360, 1030);
                        await Wait("increment", () => Pixel(170, 1030) == 0xffbc84, 30);
                    }
                    return;
                }
                if (resume)
                {
                    await Wait("settings", Settings, 45);
                    Press(PhysicalKey.Home);
                    await Wait("home", () => Launcher() && events.Contains("Android input KEY 3"), 30);
                    await CheckCameraMask(638, 1082);
                    return;
                }
                await Wait("home", Launcher, 480);
                await CheckCameraMask(638, 1082);
                Assert.Equal(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_NETWORK") == "1",
                    events.Any(s => s.StartsWith(defaultNetwork) && s.Contains("ETHERNET")));
                int galleryY = target.Api == "37" ? 878 : 945;
                Click(220, galleryY);
                await Wait("gallery", () => Blue(360, 552) && Pixel(60, 300) == 0, 75);
                Assert.Contains($"Android input 0 220 {galleryY}", events);
                Assert.Contains($"Android input 1 220 {galleryY}", events);
                int beforeHome = events.Count;
                Press(PhysicalKey.Home);
                await Wait("return", () => Launcher() && events.Skip(beforeHome).Any(s =>
                    s.Contains("ActivityTaskManager START") && s.Contains("android.intent.category.HOME") &&
                    s.Contains("com.android.launcher3")), 105);
                Assert.Contains("Android input KEY 3", events);
                Assert.DoesNotContain(events, s => s.Contains("Not going home"));
                Assert.Contains(events, s => s.Contains("ActivityTaskManager START") &&
                    s.Contains("com.android.gallery3d/.app.GalleryActivity") && s.Contains("result code=0"));
                // Allow the animation to finish accepting input after returning home.
                await Task.Delay(1500, timeout.Token);
                await OpenDrawer("drawer");
                // The Settings app used to terminate on the missing USB
                // service when launched after the user had unlocked.
                var settings = FindSettings();
                Assert.NotNull(settings);
                // The keyboard shortcut that moves Settings to row three
                // also moves Camera from the second to the third column.
                await CheckCameraMask(settings.Value.X == 80 ? 360 : 220, 236);
                int beforeSettings = events.Count;
                Click(settings.Value.X, settings.Value.Y);
                // A warm Settings launch can omit the Displayed timing log.
                // Require a successful launch from the drawer and actual UI.
                await Wait("settings", () => Settings() && events.Skip(beforeSettings).Any(s =>
                    s.Contains("ActivityTaskManager START u0") && s.Contains("android.intent.category.LAUNCHER") &&
                    s.Contains("cmp=com.android.settings/.Settings ") && s.Contains("result code=0")), 90);
                await Task.Delay(5000, timeout.Token);
                Desk.Pump();
                Assert.True(Settings());
                if (target.Api == "37")
                    Assert.True(TextVisible(At(112, 88), At(286, 124), light: false), "Settings search text was missing.");
                Assert.DoesNotContain(events, s => s.Contains("UsbManager.getPorts"));
                if (snapshot) return; // Resume inside Settings, away from the initial home screen.
                Click(360, 240, MouseButton.Right);
                await Wait("back", () => Launcher() || FindSettings() != null, 90);
                Assert.Contains("Android input KEY 4", events);
                // Exercise a native Android editor without requiring a browser
                // or network access. Preserve the older bundle's smoke test.
                if (events.Contains("Rulidot keyboard ime"))
                {
                    await Task.Delay(1000, timeout.Token);
                    Desk.Pump();
                    if (Launcher()) await OpenDrawer("search-drawer");
                    else Assert.NotNull(FindSettings());
                    Click(360, target.Api == "37" ? 144 : 104);
                    await Task.Delay(600, timeout.Token);
                    window.KeyTextInput("Rulidot 日本語");
                    await CheckSelection("Rulidot 日本語", PhysicalKey.C, RawInputModifiers.Control);
                    await Task.Delay(300, timeout.Token);
                    Capture("search-keyboard");
                }
            }
            catch
            {
                Capture("failure");
                throw;
            }
            finally
            {
                window.Close();
                await window.Completion.WaitAsync(TimeSpan.FromSeconds(snapshot ? 90 : 30));
                Desk.Pump();
                if (window.Failure != null) throw window.Failure;
                Assert.False(window.IsVisible);
                if (persistent && window.Frames > 0)
                {
                    Assert.Contains("Android user data synced", events);
                    if (snapshot) Assert.Contains(events, s => s.StartsWith("Android snapshot saved ("));
                }
            }
        });
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_VIRGL") == "1")
        {
            Assert.Contains(boot, s => s.StartsWith("GLES: ") && s.Contains("virgl"));
            Assert.Contains(boot, s => s.Contains("activeMode=") &&
                s.Contains($"resolution={AndroidSession.Width}x{AndroidSession.Height}, vsyncRate=60.00 Hz"));
            string stats = Assert.Single(events, s => s.StartsWith("Android VirGL: "));
            Assert.Contains("Errors = 0,", stats);
            Assert.DoesNotContain("Submits = 0,", stats);
        }
        Assert.DoesNotContain(events, s => s.StartsWith("PackageManager Failed to migrate "));
        Assert.DoesNotContain(events, s => s.Contains("Process: com.android.devicelockcontroller,"));
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_WEBVIEW_DIR") != null)
        {
            Assert.Contains("Mounted Chromium SystemWebView in guest tmpfs", boot);
            Assert.Contains(boot, s => s.Contains("Current WebView package (name, version): (com.android.webview, 162.0.8228.0)"));
        }
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM_DIR") != null &&
            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM") != "1")
        {
            Assert.Contains("Chromium installed for user 0", boot);
            Assert.DoesNotContain(boot, s => s.StartsWith("Chromium APK PID="));
        }
        Assert.Contains("DeviceLock service registered in system_server", boot);
        Assert.Contains(AndroidTarget.Current.Api == "37"
            ? "DeviceLockControllerApplication onCreate"
            : "DeviceLockControllerApplication Policies enforced", boot);
        if (resume)
        {
            Assert.Contains("Restoring Android snapshot", events);
            Assert.DoesNotContain("Waiting for Android boot completion", events);
            const string attach = "Attaching Android display to system_server PID=";
            Assert.Equal(boot.Single(s => s.StartsWith(attach)), events.Single(s => s.StartsWith(attach)));
        }
        return events;
    }

    private static async Task<string> Adb(CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("RULIDOT_ADB")!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var error = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
        var result = (await output).Trim();
        var diagnostic = await error;
        Assert.True(process.ExitCode == 0, $"adb {string.Join(' ', args)} failed: {result} {diagnostic}");
        return result;
    }
}
