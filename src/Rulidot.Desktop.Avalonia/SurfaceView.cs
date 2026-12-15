using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering;
using Rulidot.Wayland;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// Shows a surface and its sub-surfaces (a toplevel's or a popup's tree) and turns the pointer over them into Wayland
/// input. Each surface's pixels are a bitmap drawn in z-order; units are the surfaces' logical pixels, which are
/// Avalonia's device-independent pixels (so a window at 150 % shows a scale-2 buffer, or a fractional one, at its
/// monitor's pixels). The view's top-left corner is the window geometry's origin.
/// </summary>
internal sealed class SurfaceView : Control, ICustomHitTest
{
    // evdev buttons, in the order of the mask bits
    public const uint BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112, BtnSide = 0x113, BtnExtra = 0x114;
    private static readonly uint[] s_buttons = [BtnLeft, BtnRight, BtnMiddle, BtnSide, BtnExtra];

    private sealed class Layer
    {
        public WriteableBitmap? Bitmap;
        public SurfaceContent? Content;
        public int Version = -1;
        public bool Opaque;
        public Rect Source, Destination;
    }

    private readonly WaylandCompositor _compositor;
    private readonly Dictionary<WlSurface, Layer> _layers = [];
    // The layers as drawn, bottom first
    private readonly List<Layer> _drawn = [];
    private readonly List<WlSurface> _seen = [];
    private WlSurface? _root;
    // The buttons down (bit i: s_buttons[i]) and the surface they hold the pointer for (the implicit grab)
    private int _buttons;
    private WlSurface? _grab;

    public SurfaceView(WaylandCompositor compositor)
    {
        _compositor = compositor;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        ClipToBounds = true;
        // The keyboard focus of the window (its keys go to the compositor): no input method, no tab navigation
        Focusable = true;
        InputMethod.SetIsInputMethodEnabled(this, false);
        KeyboardNavigation.SetIsTabStop(this, false);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    /// <summary>The surface at the top of the tree shown, once <see cref="Update"/> named one.</summary>
    public WlSurface? RootSurface => _root;

    /// <summary>The window geometry: the part of the root surface's coordinates the view shows.</summary>
    public RectI Geometry { get; private set; }

    /// <summary>The last press of a button over the view: what a move or resize the app asks for starts from.</summary>
    public PointerPressedEventArgs? LastPress { get; private set; }

    /// <summary>Whether a button is down over the view (the pointer is held for a surface of the app).</summary>
    public bool IsGrabbing => _buttons != 0;

    /// <summary>The number of layers (surfaces with pixels) shown.</summary>
    public int LayerCount => _drawn.Count;

    /// <summary>
    /// Shows the tree of <paramref name="root"/> as it is now, with <paramref name="geometry"/> of the root's
    /// coordinates (its window geometry) as the view.
    /// </summary>
    public void Update(WlSurface root, RectI geometry)
    {
        _root = root;
        Geometry = geometry;
        Width = Math.Max(1, geometry.Width);
        Height = Math.Max(1, geometry.Height);
        _seen.Clear();
        _drawn.Clear();
        if (!root.IsDestroyed) AddTree(root, -geometry.X, -geometry.Y);
        // Surfaces that left the tree
        if (_layers.Count != _seen.Count)
        {
            foreach (var s in _layers.Keys.Except(_seen).ToArray())
            {
                _layers[s].Bitmap?.Dispose();
                _layers.Remove(s);
            }
        }
        InvalidateVisual();
    }

    /// <summary>Lets go of every layer and its bitmap.</summary>
    public void Clear()
    {
        foreach (var layer in _layers.Values) layer.Bitmap?.Dispose();
        _layers.Clear();
        _drawn.Clear();
        _seen.Clear();
        _grab = null;
        _buttons = 0;
        LastPress = null;
        InvalidateVisual();
    }

    private void AddTree(WlSurface surface, int x, int y)
    {
        foreach (var child in surface.Stack)
        {
            if (child is null) AddSurface(surface, x, y);
            else if (child.Surface.HasCommitted) AddTree(child.Surface, x + child.X, y + child.Y);
        }
    }

    private void AddSurface(WlSurface surface, int x, int y)
    {
        if (!surface.HasContent || surface.Width <= 0 || surface.Height <= 0) return;
        _seen.Add(surface);
        if (!_layers.TryGetValue(surface, out var layer)) _layers[surface] = layer = new Layer();
        UpdatePixels(layer, surface.Content!);
        var bitmap = layer.Bitmap!;
        // wp_viewport's source: a part of the buffer (surface coordinates before scaling)
        layer.Source = surface.ViewportSource is { } src
            ? new Rect(src.X * surface.BufferScale, src.Y * surface.BufferScale, src.W * surface.BufferScale, src.H * surface.BufferScale)
                .Intersect(new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height))
            : new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        layer.Destination = new Rect(x, y, surface.Width, surface.Height);
        _drawn.Add(layer);
    }

    private static unsafe void UpdatePixels(Layer layer, SurfaceContent content)
    {
        bool fresh = layer.Bitmap is null || layer.Content != content || layer.Bitmap.PixelSize.Width != content.Width
            || layer.Bitmap.PixelSize.Height != content.Height || layer.Opaque != content.Opaque;
        if (!fresh && layer.Version == content.Version) return;
        var damage = content.TakeDamage();
        var whole = new RectI(0, 0, content.Width, content.Height);
        if (fresh)
        {
            // A bitmap drawn before keeps its pixels for as long as a frame being rendered needs them
            layer.Bitmap?.Dispose();
            layer.Bitmap = new WriteableBitmap(new PixelSize(content.Width, content.Height), new Vector(96, 96), PixelFormat.Bgra8888,
                content.Opaque ? AlphaFormat.Opaque : AlphaFormat.Premul);
            layer.Content = content;
            layer.Opaque = content.Opaque;
            damage = whole;
        }
        damage = damage.Intersect(whole);
        if (!damage.IsEmpty)
        {
            // The damage rectangle of the content's pixels, to the same place in the bitmap
            using var target = layer.Bitmap!.Lock();
            byte* pixels = (byte*)target.Address;
            int rowBytes = target.RowBytes, length = damage.Width * 4;
            for (int y = damage.Y; y < damage.Bottom; y++)
            {
                var row = new Span<byte>(pixels + (long)y * rowBytes + damage.X * 4, length);
                content.Pixels.AsSpan(y * content.Stride + damage.X * 4, length).CopyTo(row);
                // XRGB: the fourth byte is undefined, and an opaque bitmap's must be 0xFF
                if (content.Opaque) SetOpaque(MemoryMarshal.Cast<byte, uint>(row));
            }
        }
        layer.Version = content.Version;
    }

    private static void SetOpaque(Span<uint> pixels)
    {
        int i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated)
        {
            var alpha = new System.Numerics.Vector<uint>(0xFF000000);
            var vectors = MemoryMarshal.Cast<uint, System.Numerics.Vector<uint>>(pixels);
            for (int v = 0; v < vectors.Length; v++) vectors[v] |= alpha;
            i = vectors.Length * System.Numerics.Vector<uint>.Count;
        }
        for (; i < pixels.Length; i++) pixels[i] |= 0xFF000000;
    }

    public override void Render(DrawingContext context)
    {
        // Each layer on whole device pixels: a buffer at the window's scale then maps one to one
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        double Snap(double v) => Math.Round(v * scale) / scale;
        foreach (var layer in _drawn)
        {
            if (layer.Bitmap is not { } bitmap || layer.Source.Width <= 0 || layer.Source.Height <= 0) continue;
            var d = layer.Destination;
            double left = Snap(d.X), top = Snap(d.Y);
            context.DrawImage(bitmap, layer.Source, new Rect(left, top, Snap(d.Right) - left, Snap(d.Bottom) - top));
        }
    }

    /// <summary>The whole view takes the pointer, also where no surface is (the app's window geometry is its window).</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    /// <summary>The layout of the view, for the control pipe.</summary>
    public string Describe()
        => $"view {Bounds.Width:F1}x{Bounds.Height:F1} layers={_drawn.Count} geometry={Geometry}"
            + (_root is { } r ? $" surface {r.Width}x{r.Height} content={r.HasContent}" : " no surface");

    // ---- Pointer ----

    /// <summary>The surface under a point of the view (window geometry coordinates), and the point local to it.</summary>
    private (WlSurface Surface, double X, double Y)? Pick(Point p)
    {
        if (_root is not { IsDestroyed: false } root) return null;
        double x = p.X + Geometry.X, y = p.Y + Geometry.Y;
        if (_grab is { IsDestroyed: false } grab)
        {
            var (ox, oy) = Origin(grab);
            return (grab, x - ox, y - oy);
        }
        return _compositor.HitTest(root, x, y);
    }

    /// <summary>Where a surface of the tree is, in the root's coordinates.</summary>
    private static (int X, int Y) Origin(WlSurface surface)
    {
        int x = 0, y = 0;
        for (var s = surface; s.Role is WlSubsurface { Parent: { } p } sub; s = p)
        {
            x += sub.X;
            y += sub.Y;
        }
        return (x, y);
    }

    private void Motion(Point p)
    {
        if (Pick(p) is { } hit) _compositor.PointerMotion(hit.Surface, hit.X, hit.Y);
        else if (_buttons == 0) _compositor.PointerMotion(null, 0, 0);
    }

    private static int Mask(PointerPointProperties p)
        => (p.IsLeftButtonPressed ? 1 : 0) | (p.IsRightButtonPressed ? 2 : 0) | (p.IsMiddleButtonPressed ? 4 : 0)
            | (p.IsXButton1Pressed ? 8 : 0) | (p.IsXButton2Pressed ? 16 : 0);

    /// <summary>
    /// The buttons down changed to <paramref name="mask"/> at a point of the view: a press or release for each.
    /// (Avalonia reports a second button going down or up while another is down as a move, so every pointer event
    /// is compared with the buttons known.)
    /// </summary>
    private void Buttons(int mask, Point p)
    {
        for (int i = 0; i < s_buttons.Length; i++)
        {
            int bit = 1 << i;
            bool down = (mask & bit) != 0;
            if (down == ((_buttons & bit) != 0)) continue;
            if (down)
            {
                if (_buttons == 0)
                {
                    // The implicit grab: the surface pressed gets the pointer until every button is up
                    _grab = _compositor.PointerFocus is { } f && f.Root == _root ? f : null;
                }
                _buttons |= bit;
                _compositor.PointerButton(s_buttons[i], true);
            }
            else
            {
                _buttons &= ~bit;
                _compositor.PointerButton(s_buttons[i], false);
                if (_buttons == 0)
                {
                    _grab = null;
                    Motion(p);
                }
            }
        }
    }

    private void OnPointer(PointerEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        Motion(point.Position);
        int mask = Mask(point.Properties);
        if (mask != _buttons) Buttons(mask, point.Position);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        LastPress = e;
        OnPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        OnPointer(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        OnPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_buttons == 0 && _compositor.PointerFocus is { } focus && focus.Root == _root) _compositor.PointerMotion(null, 0, 0);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_buttons == 0) return;
        _buttons = 0;
        _grab = null;
        _compositor.ResetPointerButtons();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        Motion(e.GetPosition(this));
        // Avalonia: notches, positive up and left; Wayland: 120ths of a notch, positive down and right
        if (e.Delta.Y != 0) _compositor.PointerAxis(0, (int)Math.Round(-e.Delta.Y * 120));
        if (e.Delta.X != 0) _compositor.PointerAxis(1, (int)Math.Round(-e.Delta.X * 120));
        e.Handled = true;
    }

    /// <summary>
    /// The window starts a move or resize of its own (the system's loop, or its frame's): the buttons are not the
    /// app's any more.
    /// </summary>
    public void EndPointerGrab()
    {
        for (int i = 0; i < s_buttons.Length; i++)
            if ((_buttons & (1 << i)) != 0) _compositor.PointerButton(s_buttons[i], false);
        _buttons = 0;
        _grab = null;
        _compositor.ResetPointerButtons();
    }

    // ---- Input from the control pipe ----

    /// <summary>Pointer input at a point of the view (window geometry coordinates), as the pointer handlers give it.</summary>
    public void InjectPointer(Point p, uint button)
    {
        Motion(p);
        int bit = Array.IndexOf(s_buttons, button);
        if (bit < 0) return;
        Buttons(_buttons | (1 << bit), p);
        Buttons(_buttons & ~(1 << bit), p);
    }

    /// <summary>A wheel turn at a point of the view: 120 per detent, positive down, as <see cref="WaylandCompositor.PointerAxis"/> takes it.</summary>
    public void InjectWheel(Point p, int value120)
    {
        Motion(p);
        _compositor.PointerAxis(0, value120);
    }
}
