using System.IO.Pipes;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// A named pipe (<c>rulidot-desktop</c>, with <c>--control</c>: <c>\\.\pipe\rulidot-desktop</c> on Windows, the Unix
/// socket <c>CoreFxPipe_rulidot-desktop</c> in the temporary directory elsewhere: <c>/tmp</c> on Linux, <c>$TMPDIR</c> on
/// macOS) for driving the desktop from scripts: one command per connection, answered with lines.
/// <list type="bullet">
/// <item><c>run CMD</c>, <c>run-root CMD</c>: runs a command in the guest (returns at once).</item>
/// <item><c>windows</c>: the windows shown, their titles, sizes, states and layouts.</item>
/// <item><c>screenshot DIR</c>: saves what each window shows as PNG files.</item>
/// <item><c>exec CMD</c>: runs a command in the guest and answers with its output, once it ended.</item>
/// <item><c>stats</c>: the compositor's counters.</item>
/// <item><c>counters</c>: the compositor's, the host's and the machine's counters as name=value pairs, to compare two readings.</item>
/// <item><c>type TEXT</c>, <c>key [ctrl+|shift+|alt+]NAME</c>: keys to the active app window, as its keyboard handling gives them.</item>
/// <item><c>click [popup|@N] X Y [right|move]</c>: a click or a move in a window, through its pointer handling.</item>
/// <item><c>wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]</c>: wheel turns over a point of a window, COUNT of them INTERVAL ms apart.</item>
/// </list>
/// </summary>
internal sealed class ControlPipe(Dispatcher dispatcher, CompositorHost host, Func<string, bool, Task> run, Func<string, Task<string>> exec, Func<string> machineCounters, Func<string>? sound = null)
{
    public const string Name = "rulidot-desktop";

    public void Start(CancellationToken cancellationToken) => _ = Task.Run(() => LoopAsync(cancellationToken), cancellationToken);

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) continue;
                string reply = await HandleAsync(line.Trim()).ConfigureAwait(false);
                await writer.WriteAsync(reply.EndsWith('\n') ? reply : reply + "\n").ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
            }
        }
    }

    private async Task<string> HandleAsync(string line)
    {
        int space = line.IndexOf(' ');
        string verb = space < 0 ? line : line[..space];
        string arg = space < 0 ? "" : line[(space + 1)..];
        switch (verb)
        {
            case "run":
            case "run-root":
                _ = Task.Run(() => run(arg, verb == "run-root"));
                return "ok";
            case "windows":
                return await dispatcher.InvokeAsync(Windows);
            case "screenshot":
                return await dispatcher.InvokeAsync(() => Screenshot(arg));
            case "exec":
                return await exec(arg).ConfigureAwait(false);
            case "stats":
                return await dispatcher.InvokeAsync(() => host.Compositor.Statistics);
            case "counters":
                return await dispatcher.InvokeAsync(() => $"{host.Counters()} {machineCounters()}");
            case "sound":
                return sound?.Invoke() ?? "no sound card";
            case "wheel":
                return await WheelAsync(arg).ConfigureAwait(false);
            case "type":
                return await WithActiveWindowAsync(w => TypeText(w, arg)).ConfigureAwait(false);
            case "key":
                return await WithActiveWindowAsync(w => PressKey(w, arg)).ConfigureAwait(false);
            case "click":
                return await dispatcher.InvokeAsync(() => Click(arg));
            default:
                return $"unknown command: {verb}";
        }
    }

    private string Windows()
    {
        var sb = new StringBuilder();
        foreach (var w in host.Toplevels)
        {
            sb.AppendLine($"toplevel \"{w.Title}\" {w.ClientSize.Width:F0}x{w.ClientSize.Height:F0} at {w.Position.X},{w.Position.Y} state={w.WindowState}"
                + $" active={w.IsActive} scale={w.RenderScaling} decorations={w.WindowDecorations}");
            sb.AppendLine($"  {w.View.Describe()}");
        }
        foreach (var p in host.Popups)
        {
            var g = p.Popup.Geometry;
            sb.AppendLine($"popup at {g.X},{g.Y} of \"{p.ParentHost.Title}\" open={p.IsOpen} scale={p.Scale}");
            sb.AppendLine($"  {p.View.Describe()}");
        }
        return sb.Length == 0 ? "no windows" : sb.ToString();
    }

    // ---- Input, through the windows' own handling ----

    private const string Unshifted = "1234567890-=qwertyuiop[]asdfghjkl;'`\\zxcvbnm,./";
    private const string Shifted = "!@#$%^&*()_+QWERTYUIOP{}ASDFGHJKL:\"~|ZXCVBNM<>?";
    // The evdev codes of those characters' keys on a US keyboard
    private static readonly byte[] Codes =
    [
        2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27,
        30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 43,
        44, 45, 46, 47, 48, 49, 50, 51, 52, 53,
    ];
    private const uint KeyLeftShift = 42;

    /// <summary>The window input goes to: the active toplevel window, else the newest one.</summary>
    private ToplevelWindow? Target()
    {
        ToplevelWindow? last = null;
        foreach (var w in host.Toplevels)
        {
            if (w.IsActive) return w;
            last = w;
        }
        return last;
    }

    /// <summary>
    /// Activates the window keys go to and, once it is active (X11 and macOS say so later, when the window manager
    /// has given it the focus, and only then has the app the keyboard focus), runs <paramref name="action"/> with it
    /// on the UI thread. A window that does not get active in a second gets the keys all the same.
    /// </summary>
    private async Task<string> WithActiveWindowAsync(Func<ToplevelWindow, string> action)
    {
        var w = await dispatcher.InvokeAsync(() =>
        {
            var target = Target();
            target?.Activate();
            return target;
        });
        if (w is null) return "no window";
        for (int i = 0; i < 50 && !await dispatcher.InvokeAsync(() => w.IsActive || w.IsClosed); i++)
            await Task.Delay(20).ConfigureAwait(false);
        return await dispatcher.InvokeAsync(() => w.IsClosed ? "no window" : action(w));
    }

    private static string TypeText(ToplevelWindow w, string text)
    {
        foreach (char c in text)
        {
            uint code;
            int at;
            bool shift = false;
            if (c == ' ') code = 57;
            else if (c == '\n') code = 28;
            else if ((at = Unshifted.IndexOf(c)) >= 0) code = Codes[at];
            else if ((at = Shifted.IndexOf(c)) >= 0) (code, shift) = (Codes[at], true);
            else continue;
            if (shift) w.InjectKey(KeyLeftShift, true);
            w.InjectKey(code, true);
            w.InjectKey(code, false);
            if (shift) w.InjectKey(KeyLeftShift, false);
        }
        return $"typed {text.Length} characters into \"{w.Title}\"";
    }

    private static string PressKey(ToplevelWindow w, string name)
    {
        // ctrl+X style chords: modifiers then the key
        var parts = name.Split('+');
        var mods = new List<uint>();
        foreach (var m in parts[..^1])
            mods.Add(m.ToLowerInvariant() switch { "ctrl" => 29u, "shift" => 42u, "alt" => 56u, "super" or "meta" => 125u, _ => 0u });
        string key = parts[^1];
        uint code = key.ToLowerInvariant() switch
        {
            "return" or "enter" => 28,
            "escape" or "esc" => 1,
            "tab" => 15,
            "backspace" => 14,
            "space" => 57,
            "delete" => 111,
            "home" => 102,
            "end" => 107,
            "up" => 103,
            "down" => 108,
            "left" => 105,
            "right" => 106,
            "f10" => 68,
            _ when key.Length == 1 && Unshifted.IndexOf(char.ToLowerInvariant(key[0])) is >= 0 and var i => Codes[i],
            _ => 0,
        };
        if (code == 0 || mods.Contains(0)) return $"unknown key {name}";
        foreach (var m in mods) w.InjectKey(m, true);
        w.InjectKey(code, true);
        w.InjectKey(code, false);
        foreach (var m in Enumerable.Reverse(mods)) w.InjectKey(m, false);
        return $"pressed {name} in \"{w.Title}\"";
    }

    /// <summary>
    /// click [popup|@N] X Y [right|move]: a click (or just a move) at (X, Y) of a window's content in logical pixels,
    /// through the window's pointer handling: the active toplevel window's, the newest popup's, or the Nth toplevel
    /// window's (from 0, in the order <c>windows</c> lists them).
    /// </summary>
    private string Click(string arg)
    {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        ISurfaceHost? w;
        if (parts.Count > 0 && parts[0] == "popup")
        {
            w = host.Popups.LastOrDefault();
            parts.RemoveAt(0);
        }
        else if (parts.Count > 0 && parts[0].StartsWith('@') && int.TryParse(parts[0][1..], out int index))
        {
            w = host.Toplevels.ElementAtOrDefault(index);
            parts.RemoveAt(0);
        }
        else w = Target();
        if (parts.Count < 2 || !double.TryParse(parts[0], out double x) || !double.TryParse(parts[1], out double y)) return "click [popup|@N] X Y [right|move]";
        string mode = parts.Count > 2 ? parts[2] : "left";
        if (w is null) return "no window";
        w.View.InjectPointer(new Point(x, y), mode switch { "right" => SurfaceView.BtnRight, "move" => 0u, _ => SurfaceView.BtnLeft });
        return $"{mode} at {x},{y} in \"{w.Title}\"";
    }

    /// <summary>
    /// wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]: COUNT wheel turns (default 1) of VALUE120 120ths of a detent
    /// (positive: down) over (X, Y) of a window's content, INTERVAL ms apart (default 16), as a hand turns a wheel.
    /// Answers when the last one was sent.
    /// </summary>
    private async Task<string> WheelAsync(string arg)
    {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        int index = -1;
        if (parts.Count > 0 && parts[0].StartsWith('@') && int.TryParse(parts[0][1..], out index)) parts.RemoveAt(0);
        if (parts.Count < 3 || !double.TryParse(parts[0], out double x) || !double.TryParse(parts[1], out double y) || !int.TryParse(parts[2], out int value))
            return "wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]";
        int count = parts.Count > 3 && int.TryParse(parts[3], out int c) ? Math.Clamp(c, 1, 10_000) : 1;
        int interval = parts.Count > 4 && int.TryParse(parts[4], out int ms) ? Math.Clamp(ms, 1, 10_000) : 16;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int sent = 0;
        for (int i = 0; i < count; i++)
        {
            // Paced by the clock, not by how long the window takes to handle a turn
            int wait = (int)(i * (long)interval - sw.ElapsedMilliseconds);
            if (wait > 0) await Task.Delay(wait).ConfigureAwait(false);
            bool ok = await dispatcher.InvokeAsync(() =>
            {
                ToplevelWindow? w = index >= 0 ? host.Toplevels.ElementAtOrDefault(index) : Target();
                if (w is null) return false;
                w.View.InjectWheel(new Point(x, y), value);
                return true;
            });
            if (!ok) return sent == 0 ? "no window" : $"{sent} wheel turns, then the window went away";
            sent++;
        }
        return $"{sent} wheel turns of {value} at {x},{y} in {sw.ElapsedMilliseconds} ms";
    }

    /// <summary>Saves what each window shows (the launcher, the apps' windows, their open popups) as PNG files.</summary>
    private string Screenshot(string dir)
    {
        if (dir.Length == 0) return "screenshot DIR";
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        int n = 0;
        var shots = new List<(TopLevel Window, string Kind, string Title)>();
        if (global::Avalonia.Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: { } main })
            shots.Add((main, "main", main.Title ?? ""));
        foreach (var w in host.Toplevels) shots.Add((w, "toplevel", w.Title ?? ""));
        foreach (var p in host.Popups)
            if (p.Window is { } popupWindow) shots.Add((popupWindow, "popup", "popup"));
        foreach (var (window, kind, title) in shots)
        {
            var size = window.ClientSize;
            if (size.Width < 1 || size.Height < 1) continue;
            double scale = window.RenderScaling;
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale)),
                new Vector(96 * scale, 96 * scale));
            bitmap.Render(window);
            string path = Path.Combine(dir, $"{n++:D2}-{kind}.png");
            bitmap.Save(path, new PngBitmapEncoderOptions());
            sb.AppendLine($"{path} \"{title}\" {bitmap.PixelSize.Width}x{bitmap.PixelSize.Height}");
        }
        return sb.ToString();
    }
}
