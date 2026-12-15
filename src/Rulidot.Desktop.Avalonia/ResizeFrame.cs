using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Rendering;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// The resize borders of a window whose app draws its own frame (client-side decorations): a band just inside the
/// window's edges that takes the pointer (the rest of the window is the app's) and resizes the window when dragged.
/// On X11 the window manager does the resizing (_NET_WM_MOVERESIZE); on Windows, which only resizes windows with a
/// system frame, and on macOS, which has no way to start a resize, the frame moves and sizes the window itself.
/// </summary>
internal sealed class ResizeFrame : Control, ICustomHitTest
{
    /// <summary>The width of the band, in logical pixels.</summary>
    public const double Thickness = 5;

    // The corners take a larger part of each edge
    private const double Corner = 16;

    private readonly Window _window;
    private Drag? _drag;

    private sealed record Drag(WindowEdge Edge, IPointer Pointer, PixelPoint Start, PixelPoint Position, Size Size);

    public ResizeFrame(Window window)
    {
        _window = window;
        Focusable = false;
    }

    /// <summary>Whether the window can be resized from its edges now (not maximized, not fullscreen).</summary>
    public Func<bool> CanResize { get; set; } = () => true;

    /// <summary>The window starts being resized from an edge (before any of it happens).</summary>
    public event Action? ResizeStarting;

    /// <summary>A resize the frame did itself ended.</summary>
    public event Action? ResizeEnded;

    /// <summary>Whether the frame resizes the window itself (else the window manager's loop does).</summary>
    public static bool ResizesItself => !OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD();

    public bool IsResizing => _drag is not null;

    public bool HitTest(Point point) => CanResize() && EdgeAt(point) is not null;

    private WindowEdge? EdgeAt(Point p)
    {
        var size = Bounds.Size;
        if (p.X < 0 || p.Y < 0 || p.X >= size.Width || p.Y >= size.Height) return null;
        bool left = p.X < Thickness, right = p.X >= size.Width - Thickness, top = p.Y < Thickness, bottom = p.Y >= size.Height - Thickness;
        if (!left && !right && !top && !bottom) return null;
        // Near a corner, the edge band counts as the corner
        bool nearLeft = p.X < Corner, nearRight = p.X >= size.Width - Corner, nearTop = p.Y < Corner, nearBottom = p.Y >= size.Height - Corner;
        if ((top || left) && nearTop && nearLeft) return WindowEdge.NorthWest;
        if ((top || right) && nearTop && nearRight) return WindowEdge.NorthEast;
        if ((bottom || left) && nearBottom && nearLeft) return WindowEdge.SouthWest;
        if ((bottom || right) && nearBottom && nearRight) return WindowEdge.SouthEast;
        if (top) return WindowEdge.North;
        if (bottom) return WindowEdge.South;
        return left ? WindowEdge.West : WindowEdge.East;
    }

    private static StandardCursorType CursorOf(WindowEdge edge) => edge switch
    {
        WindowEdge.North => StandardCursorType.TopSide,
        WindowEdge.South => StandardCursorType.BottomSide,
        WindowEdge.West => StandardCursorType.LeftSide,
        WindowEdge.East => StandardCursorType.RightSide,
        WindowEdge.NorthWest => StandardCursorType.TopLeftCorner,
        WindowEdge.NorthEast => StandardCursorType.TopRightCorner,
        WindowEdge.SouthWest => StandardCursorType.BottomLeftCorner,
        _ => StandardCursorType.BottomRightCorner,
    };

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is { } drag)
        {
            if (e.Pointer == drag.Pointer) Follow(drag, e);
            e.Handled = true;
            return;
        }
        if (EdgeAt(e.GetPosition(this)) is { } edge) Cursor = CursorFactory.Standard(CursorOf(edge));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || EdgeAt(e.GetPosition(this)) is not { } edge || !CanResize()) return;
        e.Handled = true;
        Start(edge, e);
    }

    /// <summary>Starts resizing the window from an edge, as a press of the pointer (on the frame or on the app) began.</summary>
    public void Start(WindowEdge edge, PointerPressedEventArgs press)
    {
        ResizeStarting?.Invoke();
        if (!ResizesItself)
        {
            _window.BeginResizeDrag(edge, press);
            return;
        }
        _drag = new Drag(edge, press.Pointer, ScreenPoint(press), _window.Position, _window.ClientSize);
        press.Pointer.Capture(this);
    }

    private PixelPoint ScreenPoint(PointerEventArgs e) => this.PointToScreen(e.GetPosition(this));

    /// <summary>Sizes and moves the window as the pointer moved since the press, within its minimum and maximum sizes.</summary>
    private void Follow(Drag drag, PointerEventArgs e)
    {
        var now = ScreenPoint(e);
        // Screen units per logical pixel: device pixels on Windows, points on macOS
        double units = _window.DesktopScaling;
        double dx = (now.X - drag.Start.X) / units, dy = (now.Y - drag.Start.Y) / units;
        double width = drag.Size.Width, height = drag.Size.Height;
        bool west = drag.Edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest;
        bool east = drag.Edge is WindowEdge.East or WindowEdge.NorthEast or WindowEdge.SouthEast;
        bool north = drag.Edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast;
        bool south = drag.Edge is WindowEdge.South or WindowEdge.SouthWest or WindowEdge.SouthEast;
        if (east) width += dx;
        if (west) width -= dx;
        if (south) height += dy;
        if (north) height -= dy;
        width = Math.Round(Math.Clamp(width, Math.Max(1, _window.MinWidth), Math.Max(Math.Max(1, _window.MinWidth), _window.MaxWidth)));
        height = Math.Round(Math.Clamp(height, Math.Max(1, _window.MinHeight), Math.Max(Math.Max(1, _window.MinHeight), _window.MaxHeight)));
        // The opposite edge stays where it was
        int x = drag.Position.X, y = drag.Position.Y;
        if (west) x += (int)Math.Round((drag.Size.Width - width) * units);
        if (north) y += (int)Math.Round((drag.Size.Height - height) * units);
        var position = new PixelPoint(x, y);
        if (position != _window.Position) _window.Position = position;
        _window.Width = width;
        _window.Height = height;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is null) return;
        e.Handled = true;
        End();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        End();
    }

    private void End()
    {
        if (_drag is not { } drag) return;
        _drag = null;
        if (drag.Pointer.Captured == this) drag.Pointer.Capture(null);
        ResizeEnded?.Invoke();
    }
}
