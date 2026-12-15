using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using static Rulidot.Desktop.Avalonia.Test.Desk;

namespace Rulidot.Desktop.Avalonia.Test;

public class WindowTests
{
    private const uint Blue = 0xFF2050C0, Green = 0xFF30A040, Red = 0xFFC03030;

    [Fact]
    public Task AMappedToplevelGetsAWindowOfItsSizeWithItsPixels() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 320, 200, Blue, title: "hello");

        Assert.True(window.IsVisible);
        Assert.Equal("hello", window.Title);
        Assert.Equal(new Size(320, 200), window.ClientSize);
        Assert.Equal(1, window.View.LayerCount);
        Assert.Equal(Blue, PixelAt(window, new PixelPoint(5, 5)));
        Assert.Equal(Blue, PixelAt(window, new PixelPoint(319, 199)));
        Assert.Contains(desk.Log, l => l.Contains("window: hello"));
    });

    [Fact]
    public Task TheWindowFollowsTheAppsSizeAndPixels() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 320, 200, Blue);

        desk.Draw(10, 400, 260, Green);
        Pump();

        Assert.Equal(new Size(400, 260), window.ClientSize);
        Assert.Equal(Green, PixelAt(window, new PixelPoint(399, 259)));
    });

    [Fact]
    public Task AppsThatDrawTheirOwnFrameGetAnUndecoratedWindow() => Run(desk =>
    {
        var csd = desk.MapToplevel(10, 100, 80, Blue);
        var ssd = desk.MapToplevel(20, 100, 80, Green, serverSide: true);

        Assert.Equal(WindowDecorations.None, csd.WindowDecorations);
        Assert.Equal(WindowDecorations.Full, ssd.WindowDecorations);
    });

    [Fact]
    public Task TheCloseButtonAsksTheAppAndTheWindowGoesWhenTheAppDestroysTheToplevel() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 100, 80, Blue);

        window.Close();
        Pump();

        Assert.True(window.IsVisible);
        desk.Relay.Single(Conn, 12, 1); // xdg_toplevel.close
        desk.Relay.Request(Conn, desk.Relay.Begin(12, 0)); // xdg_toplevel.destroy
        Pump();
        Assert.True(window.IsClosed);
        Assert.Empty(desk.Host.Toplevels);
    });

    [Fact]
    public Task UnmappingClosesTheWindow() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 100, 80, Blue);

        desk.Relay.Request(Conn, desk.Relay.Begin(10, 1).UInt(0).Int(0).Int(0)); // attach(null)
        desk.Relay.Request(Conn, desk.Relay.Begin(10, 6)); // commit
        Pump();

        Assert.True(window.IsClosed);
        Assert.Equal(0, desk.Host.WindowCount);
    });

    [Fact]
    public Task TheAppGoingAwayClosesItsWindows() => Run(desk =>
    {
        var first = desk.MapToplevel(10, 100, 80, Blue);
        var second = desk.MapToplevel(20, 100, 80, Green);

        desk.Relay.CloseConn(Conn);
        Pump();

        Assert.True(first.IsClosed);
        Assert.True(second.IsClosed);
        Assert.Empty(desk.Host.Toplevels);
    });

    [Fact]
    public Task KeysGoToTheActiveWindowsApp() => Run(desk =>
    {
        desk.Relay.Request(Conn, desk.Relay.Begin(Seat, 1).UInt(WlKeyboard)); // get_keyboard
        var window = desk.MapToplevel(10, 100, 80, Blue);
        window.Activate();
        Pump();

        var enter = desk.Relay.To(Conn, WlKeyboard, 1).Last().Args; // enter
        enter.ReadUInt();
        Assert.Equal(10u, enter.ReadObject());

        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None); // not the window's focus navigation
        Pump();

        var keys = desk.Relay.To(Conn, WlKeyboard, 3).Select(e =>
        {
            var a = e.Args;
            a.ReadUInt();
            a.ReadUInt();
            return (Key: a.ReadUInt(), State: a.ReadUInt());
        }).ToList();
        Assert.Equal([(30u, 1u), (30u, 0u), (15u, 1u)], keys);
    });

    [Fact]
    public Task PointerInputGoesToTheSurfaceUnderIt() => Run(desk =>
    {
        desk.Relay.Request(Conn, desk.Relay.Begin(Seat, 0).UInt(WlPointer)); // get_pointer
        var window = desk.MapToplevel(10, 200, 100, Blue);

        window.MouseMove(new Point(30, 40));
        window.MouseDown(new Point(30, 40), MouseButton.Left);
        window.MouseUp(new Point(31, 40), MouseButton.Left);
        window.MouseDown(new Point(31, 40), MouseButton.Right);
        window.MouseUp(new Point(31, 40), MouseButton.Right);
        window.MouseWheel(new Point(31, 40), new Vector(0, -1));
        Pump();

        var enter = desk.Relay.Single(Conn, WlPointer, 0).Args;
        enter.ReadUInt();
        Assert.Equal(10u, enter.ReadObject());
        Assert.Equal(30.0, enter.ReadFixed());
        Assert.Equal(40.0, enter.ReadFixed());
        var buttons = desk.Relay.To(Conn, WlPointer, 3).Select(e =>
        {
            var a = e.Args;
            a.ReadUInt();
            a.ReadUInt();
            return (Button: a.ReadUInt(), State: a.ReadUInt());
        }).ToList();
        Assert.Equal([(0x110u, 1u), (0x110u, 0u), (0x111u, 1u), (0x111u, 0u)], buttons);
        var wheel = desk.Relay.Single(Conn, WlPointer, 9).Args; // axis_value120
        Assert.Equal(0u, wheel.ReadUInt()); // vertical
        Assert.Equal(120, wheel.ReadInt()); // one detent down
    });

    [Fact]
    public Task TheUsersSizeIsConfiguredAndTheWindowKeepsIt() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 320, 200, Blue, serverSide: true);
        int before = desk.Relay.To(Conn, 12, 0).Count();

        // The window manager's resize, as the platform reports it (its interface is Avalonia's own)
        var impl = window.PlatformImpl!;
        impl.GetType().GetMethod("Resize", [typeof(Size), typeof(WindowResizeReason)])!.Invoke(impl, [new Size(500, 300), WindowResizeReason.User]);
        Pump();

        var configure = desk.Relay.To(Conn, 12, 0).Skip(before).Last().Args;
        Assert.Equal(500, configure.ReadInt());
        Assert.Equal(300, configure.ReadInt());

        // The app draws at its old size before it gets to the configure: the window stays
        desk.Draw(10, 320, 200, Green);
        Pump();
        Assert.Equal(new Size(500, 300), window.ClientSize);
    });

    [Fact]
    public Task MaximizingIsConfiguredWithTheState() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 320, 200, Blue, serverSide: true);
        int before = desk.Relay.To(Conn, 12, 0).Count();

        desk.Relay.Request(Conn, desk.Relay.Begin(12, 9)); // set_maximized
        Pump();

        Assert.Equal(WindowState.Maximized, window.WindowState);
        var configure = desk.Relay.To(Conn, 12, 0).Skip(before).Last().Args;
        configure.ReadInt();
        configure.ReadInt();
        var states = configure.ReadArray().ToArray();
        Assert.Contains(1u /* maximized */, Enumerable.Range(0, states.Length / 4).Select(i => BitConverter.ToUInt32(states, i * 4)));
    });

    [Fact]
    public Task AWindowAtTwiceTheScaleGetsBuffersAtItsPixels() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 100, 80, Blue);

        window.SetRenderScaling(2);
        Pump();

        var scale = desk.Relay.To(Conn, 10, 2).Last().Args; // wl_surface.preferred_buffer_scale
        Assert.Equal(2, scale.ReadInt());
        // The app draws at twice the size and says so: the window keeps its size, a pixel a pixel
        desk.Relay.Request(Conn, desk.Relay.Begin(10, 8).Int(2)); // set_buffer_scale
        desk.Draw(10, 200, 160, Green);
        Pump();
        Assert.Equal(new Size(100, 80), window.ClientSize);
        Assert.Equal(Green, PixelAt(window, new PixelPoint(0, 0)));
        Assert.Equal(Green, PixelAt(window, new PixelPoint(199, 159)));
    });

    [Fact]
    public Task FrameCallbacksFireWithTheHostsFrames() => Run(desk =>
    {
        desk.MapToplevel(10, 100, 80, Blue);
        desk.Relay.Request(Conn, desk.Relay.Begin(10, 3).UInt(50)); // frame
        desk.Relay.Request(Conn, desk.Relay.Begin(10, 6)); // commit
        desk.Host.EnsureTicking();
        Assert.Empty(desk.Relay.To(Conn, 50, 0));

        Pump(2);

        desk.Relay.Single(Conn, 50, 0); // wl_callback.done
        Assert.False(desk.Host.Compositor.NeedsTick);
    });

    [Fact]
    public Task APopupOpensAtItsPlaceOverItsParentAndGoesWithIt() => Run(desk =>
    {
        var window = desk.MapToplevel(10, 320, 200, Blue);

        desk.MapPopup(30, 11, 40, 50, 100, 60, Red);

        var popup = Assert.Single(desk.Host.Popups);
        Assert.True(popup.IsOpen);
        Assert.Same(window, popup.ParentHost);
        var root = Assert.IsAssignableFrom<TopLevel>(popup.Window);
        Assert.Equal(new Size(100, 60), root.ClientSize);
        var at = root.PointToScreen(new Point(0, 0)) - window.View.PointToScreen(new Point(0, 0));
        Assert.Equal(new PixelPoint(40, 50), at);
        Assert.Equal(Red, PixelAt(root, new PixelPoint(50, 30)));

        desk.Relay.Request(Conn, desk.Relay.Begin(32, 0)); // xdg_popup.destroy
        Pump();

        Assert.False(popup.IsOpen);
        Assert.Empty(desk.Host.Popups);
    });

    [Fact]
    public Task APopupIsDismissedWhenItsWindowIsNoLongerActive() => Run(desk =>
    {
        desk.Relay.Request(Conn, desk.Relay.Begin(Seat, 0).UInt(WlPointer)); // get_pointer
        var window = desk.MapToplevel(10, 320, 200, Blue);
        window.Activate();
        Pump();
        // A menu, opened by a click
        window.MouseDown(new Point(40, 50), MouseButton.Right);
        Pump();
        var press = desk.Relay.To(Conn, WlPointer, 3).Last().Args;
        desk.MapPopup(30, 11, 40, 50, 100, 60, Red, grabSerial: press.ReadUInt());
        window.MouseUp(new Point(40, 50), MouseButton.Right);
        Pump();
        Assert.Single(desk.Host.Popups);

        // Another window got activated: the platform tells this one (the headless platform does not by itself)
        var impl = window.PlatformImpl!;
        ((Action)impl.GetType().GetProperty("Deactivated")!.GetValue(impl)!)();
        Pump();

        desk.Relay.Single(Conn, 32, 1); // xdg_popup.popup_done
        // The app answers by destroying it
        desk.Relay.Request(Conn, desk.Relay.Begin(32, 0));
        Pump();
        Assert.Empty(desk.Host.Popups);
    });
}
