using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Media;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Desktop.Avalonia;

/// <summary>What shows a surface tree: a toplevel's window or a popup.</summary>
internal interface ISurfaceHost
{
    /// <summary>The view of the tree.</summary>
    SurfaceView View { get; }

    /// <summary>The panel the view is in, which the host's child popups join.</summary>
    Panel Root { get; }

    WlSurface RootSurface { get; }

    /// <summary>The scale the tree is shown at (its monitor's).</summary>
    double Scale { get; }

    string Title { get; }

    /// <summary>The app unmapped or destroyed its toplevel or popup: the host goes.</summary>
    void CloseByApp();
}

/// <summary>
/// An app's popup (a menu, a tooltip): an Avalonia popup, a window of its own that is never activated (the keyboard
/// stays with the toplevel's window, which passes it on to the popup holding the grab), placed relative to its
/// parent's view, where the popup's configure says.
/// </summary>
internal sealed class PopupSurface : ISurfaceHost
{
    private readonly CompositorHost _host;
    private readonly XdgPopup _popup;
    private readonly Popup _control;
    private bool _closingByApp;
    private bool _closed;

    public PopupSurface(CompositorHost host, XdgPopup popup, ISurfaceHost parent)
    {
        _host = host;
        _popup = popup;
        ParentHost = parent;
        popup.Tag = this;
        View = new SurfaceView(host.Compositor) { Cursor = host.Cursor };
        Root = new Panel { Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)) };
        Root.Children.Add(View);
        _control = new Popup
        {
            Child = Root,
            PlacementTarget = parent.View,
            // The configure's position is the popup's top-left corner relative to the parent's window geometry, which
            // is the parent's view: anchored at the view's corner, offset by it, with no constraints of Avalonia's
            // (the compositor's positioner has applied the app's)
            Placement = PlacementMode.AnchorAndGravity,
            PlacementRect = new Rect(0, 0, 1, 1),
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight,
            PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.None,
            IsLightDismissEnabled = false,
            TakesFocusFromNativeControl = false,
            WindowManagerAddShadowHint = false,
            ShouldUseOverlayLayer = false,
        };
        _control.Closed += (_, _) => OnClosed();
        Render();
        Place();
        popup.Updated += OnUpdated;
        popup.Moved += OnMoved;
        parent.Root.Children.Add(_control);
    }

    public XdgPopup Popup => _popup;
    public ISurfaceHost ParentHost { get; }
    public SurfaceView View { get; }
    public Panel Root { get; }
    public WlSurface RootSurface => _popup.Surface;
    public double Scale => ParentHost.Scale;
    public string Title => "popup";
    public bool IsOpen => _control.IsOpen;

    /// <summary>The window that shows the popup, once it is open (for the control pipe's screenshots).</summary>
    public TopLevel? Window => TopLevel.GetTopLevel(Root);

    /// <summary>The popup closed: it shows nothing more and hears nothing more from the app.</summary>
    public event Action<PopupSurface>? Closed;

    /// <summary>Shows the popup where its configure says.</summary>
    public void Open() => _control.IsOpen = true;

    private void OnUpdated(XdgPopup _)
    {
        if (_closed) return;
        Render();
        Place();
    }

    private void OnMoved(XdgPopup _) => Place();

    private void Render()
    {
        if (_closed || _popup.Surface.IsDestroyed) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        View.Update(_popup.Surface, _popup.XdgSurface.WindowGeometry);
        _host.CountRender(System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }

    /// <summary>Puts the popup where its configure says, relative to the parent's window geometry.</summary>
    public void Place()
    {
        if (_closed || _popup.IsDestroyed) return;
        var g = _popup.Geometry;
        _control.HorizontalOffset = g.X;
        _control.VerticalOffset = g.Y;
    }

    /// <summary>The app unmapped or destroyed the popup.</summary>
    public void CloseByApp()
    {
        _closingByApp = true;
        if (_popup.Tag == this) _popup.Tag = null;
        _control.IsOpen = false;
        OnClosed();
    }

    private void OnClosed()
    {
        if (_closed) return;
        _closed = true;
        _popup.Updated -= OnUpdated;
        _popup.Moved -= OnMoved;
        if (_popup.Tag == this) _popup.Tag = null;
        View.Clear();
        ParentHost.Root.Children.Remove(_control);
        // Closed by Avalonia (its parent went away): the app is told its popup is gone
        if (!_closingByApp && !_popup.IsDestroyed) _popup.Dismiss();
        Closed?.Invoke(this);
    }
}
