using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Rulidot.Wayland;
using Rulidot.Wayland.Link;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// Runs the compositor on the UI thread: feeds it the link's messages, ticks its frame clock with Avalonia's
/// rendering, and gives each mapped toplevel a window and each mapped popup a popup over its parent.
/// </summary>
internal sealed class CompositorHost
{
    private readonly Dispatcher _dispatcher;
    private readonly TopLevel _clock;
    private readonly ConcurrentQueue<(StreamLinkTransport Link, byte[] Message, long Posted)> _incoming = new();
    private readonly List<ToplevelWindow> _toplevels = [];
    private readonly List<PopupSurface> _popups = [];
    private readonly Action<TimeSpan> _onFrame;
    private StreamLinkTransport? _link;
    private int _drainScheduled;
    private bool _ticking;
    private long _queueTicks, _queueMaxTicks, _renders, _renderTicks, _renderMaxTicks;

    /// <param name="dispatcher">The UI thread's dispatcher.</param>
    /// <param name="clock">A window whose rendering ticks the frame clock (Avalonia renders every window on one clock).</param>
    /// <param name="keymapLayout">The keyboard layout apps get ("us" or "jp"), null for the host's.</param>
    public CompositorHost(Dispatcher dispatcher, TopLevel clock, string? keymapLayout = null)
    {
        _dispatcher = dispatcher;
        _clock = clock;
        _onFrame = OnFrame;
        var primary = clock.Screens?.Primary;
        double scale = primary?.Scaling ?? 1.0;
        Compositor = new WaylandCompositor
        {
            Logger = msg => Log?.Invoke($"[wayland] {msg}"),
            KeymapLayout = keymapLayout ?? KeyCodes.CurrentLayout(),
            // The primary monitor's scale. Apps that only know integer scales (GTK 3) take wl_output's, rounded up:
            // they draw at 2 for 150% and the windows scale that down, which is sharper than drawing at 1 and scaling up
            DefaultScale = scale,
            Output = OutputOf(primary),
        };
        Compositor.ToplevelCreated += OnToplevelCreated;
        Compositor.PopupCreated += OnPopupCreated;
        Compositor.CursorChanged += OnCursorChanged;
        Compositor.ClientConnected += c => Log?.Invoke($"[wayland] app connected ({c})");
        Compositor.ClientDisconnected += c => Log?.Invoke($"[wayland] app disconnected ({c})");
        Cursor = CursorFactory.Create(Compositor.Cursor);
        if (clock.Screens is { } screens)
            screens.Changed += (_, _) => Compositor.Output = OutputOf(screens.Primary);
    }

    /// <summary>wl_output: the primary monitor, in device pixels.</summary>
    private static OutputInfo OutputOf(Screen? screen)
    {
        if (screen is null) return new OutputInfo { Width = 1920, Height = 1080, Scale = 1, Name = "HOST-1", Description = "Host desktop" };
        // Screen bounds are in device pixels, except on macOS, where they are in points
        double pixels = OperatingSystem.IsMacOS() ? screen.Scaling : 1.0;
        return new OutputInfo
        {
            Width = (int)Math.Round(screen.Bounds.Width * pixels),
            Height = (int)Math.Round(screen.Bounds.Height * pixels),
            Scale = Math.Max(1, (int)Math.Ceiling(screen.Scaling - 0.01)),
            Name = "HOST-1",
            Description = OperatingSystem.IsWindows() ? "Windows desktop" : OperatingSystem.IsMacOS() ? "macOS desktop" : "Host desktop",
        };
    }

    public WaylandCompositor Compositor { get; }

    /// <summary>The pointer's image as the compositor last said (the apps' cursor over their surfaces).</summary>
    public Cursor Cursor { get; private set; }

    /// <summary>Log lines (on the UI thread).</summary>
    public event Action<string>? Log;

    /// <summary>The number of windows shown changed.</summary>
    public event Action? WindowsChanged;

    public int WindowCount => _toplevels.Count;

    /// <summary>The toplevel windows, in the order they were shown.</summary>
    public IReadOnlyList<ToplevelWindow> Toplevels => _toplevels;

    /// <summary>The open popups, in the order they were shown.</summary>
    public IReadOnlyList<PopupSurface> Popups => _popups;

    /// <summary>A window showed its surfaces again (the pixels written to its bitmaps), in so many Stopwatch ticks.</summary>
    public void CountRender(long ticks)
    {
        _renders++;
        _renderTicks += ticks;
        if (ticks > _renderMaxTicks) _renderMaxTicks = ticks;
    }

    /// <summary>
    /// The counters of the compositor and of this host as name=value pairs, for scripts that compare two readings:
    /// the times are sums in milliseconds since the start (t is the reading's own time), the two maxima are since the
    /// reading before.
    /// </summary>
    public string Counters()
    {
        var c = Compositor.Counters;
        static double Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
        string line = FormattableString.Invariant($"t={Ms(Stopwatch.GetTimestamp()):F1} messages={c.Messages} messageMs={c.MessageMilliseconds:F1} queueMs={Ms(_queueTicks):F1} queueMaxMs={Ms(_queueMaxTicks):F1}")
            + FormattableString.Invariant($" commits={c.Commits} copiedBytes={c.BytesCopied} copyMs={c.CopyMilliseconds:F1} renders={_renders} renderMs={Ms(_renderTicks):F1} renderMaxMs={Ms(_renderMaxTicks):F1}")
            + FormattableString.Invariant($" ticks={c.Ticks} frameCallbacks={c.FrameCallbacks} frameWaitMs={c.FrameWaitMilliseconds:F1}");
        _queueMaxTicks = _renderMaxTicks = 0;
        return line;
    }

    // ---- The link (called on any thread) ----

    /// <summary>A relay connected: serves it until it goes away.</summary>
    public async Task ServeAsync(StreamLinkTransport link, IBufferSource buffers, IGpuSource? gpu, CancellationToken cancellationToken)
    {
        await _dispatcher.InvokeAsync(() =>
        {
            _link = link;
            Compositor.AttachLink(link, buffers, gpu);
        });
        try
        {
            await link.RunAsync(message => Post(link, message), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _dispatcher.Post(() => Log?.Invoke($"[wayland] link failed: {ex.Message}"));
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                Drain();
                if (_link == link)
                {
                    _link = null;
                    Compositor.DetachLink();
                }
            });
            await link.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Post(StreamLinkTransport link, byte[] message)
    {
        _incoming.Enqueue((link, message, Stopwatch.GetTimestamp()));
        if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            _dispatcher.Post(Drain, DispatcherPriority.Input);
    }

    /// <summary>Handles the messages that arrived, for a frame's worth of time at most.</summary>
    private void Drain()
    {
        Volatile.Write(ref _drainScheduled, 0);
        var sw = Stopwatch.StartNew();
        while (_incoming.TryDequeue(out var item))
        {
            long waited = Stopwatch.GetTimestamp() - item.Posted;
            _queueTicks += waited;
            if (waited > _queueMaxTicks) _queueMaxTicks = waited;
            if (item.Link == _link) Compositor.HandleMessage(item.Message);
            if (sw.ElapsedMilliseconds > 12 && !_incoming.IsEmpty)
            {
                if (Interlocked.Exchange(ref _drainScheduled, 1) == 0) _dispatcher.Post(Drain, DispatcherPriority.Input);
                break;
            }
        }
        EnsureTicking();
    }

    // ---- The frame clock ----

    /// <summary>Ticks the frame clock with the next frames rendered, while a surface waits for one.</summary>
    public void EnsureTicking()
    {
        if (_ticking || !Compositor.NeedsTick) return;
        _ticking = true;
        _clock.RequestAnimationFrame(_onFrame);
    }

    private void OnFrame(TimeSpan time)
    {
        Compositor.Tick();
        if (Compositor.NeedsTick) _clock.RequestAnimationFrame(_onFrame);
        else _ticking = false;
    }

    // ---- Windows and popups ----

    private void OnToplevelCreated(XdgToplevel toplevel)
    {
        toplevel.Mapped += t =>
        {
            var window = new ToplevelWindow(this, t);
            _toplevels.Add(window);
            window.Closed += (_, _) =>
            {
                _toplevels.Remove(window);
                WindowsChanged?.Invoke();
            };
            window.ShowWindow();
            WindowsChanged?.Invoke();
            Log?.Invoke($"[wayland] window: {t.Title} ({t.AppId}){(t.ClientSideDecoration ? ", app-drawn frame" : "")}");
        };
        toplevel.Unmapped += t =>
        {
            if (t.Tag is ToplevelWindow w) w.CloseByApp();
        };
        toplevel.Destroyed += t =>
        {
            if (t.Tag is ToplevelWindow w) w.CloseByApp();
        };
    }

    private void OnPopupCreated(XdgPopup popup)
    {
        popup.Mapped += p =>
        {
            ISurfaceHost? parent = p.Parent.Toplevel?.Tag as ToplevelWindow ?? (ISurfaceHost?)(p.Parent.Popup?.Tag as PopupSurface);
            if (parent is null || parent is ToplevelWindow { IsClosed: true } or ToplevelWindow { IsVisible: false })
            {
                Log?.Invoke("[wayland] a popup without a parent window: dismissed");
                p.Dismiss();
                return;
            }
            Compositor.SetScale(p.Surface, parent.Scale);
            var surface = new PopupSurface(this, p, parent);
            _popups.Add(surface);
            surface.Closed += s => _popups.Remove(s);
            surface.Open();
        };
        popup.Unmapped += p =>
        {
            if (p.Tag is PopupSurface s) s.CloseByApp();
        };
        popup.Destroyed += p =>
        {
            if (p.Tag is PopupSurface s) s.CloseByApp();
        };
    }

    private void OnCursorChanged(CursorImage image)
    {
        var old = Cursor;
        Cursor = CursorFactory.Create(image);
        foreach (var w in _toplevels) w.View.Cursor = Cursor;
        foreach (var p in _popups) p.View.Cursor = Cursor;
        // An image's cursor of its own goes once no view shows it
        if (old != Cursor && !CursorFactory.IsShared(old)) old.Dispose();
    }

    /// <summary>The popups over a window, theirs included.</summary>
    public IEnumerable<PopupSurface> PopupsOf(ISurfaceHost parent)
    {
        foreach (var p in _popups)
        {
            for (ISurfaceHost? s = p.ParentHost; s is not null; s = (s as PopupSurface)?.ParentHost)
            {
                if (s == parent)
                {
                    yield return p;
                    break;
                }
            }
        }
    }

    /// <summary>The window moved or its geometry changed: its popups follow.</summary>
    public void RepositionPopupsOf(ISurfaceHost parent)
    {
        foreach (var p in PopupsOf(parent).ToArray())
        {
            p.Place();
            p.Popup.Reposition();
        }
    }

    /// <summary>Closes every window (the guest went away).</summary>
    public void CloseAll()
    {
        foreach (var p in _popups.ToArray()) p.CloseByApp();
        foreach (var w in _toplevels.ToArray()) w.CloseByApp();
    }
}
