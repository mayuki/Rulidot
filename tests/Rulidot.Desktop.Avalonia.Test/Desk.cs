using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Rulidot.Wayland.Link;
using Rulidot.Wayland.Test;

namespace Rulidot.Desktop.Avalonia.Test;

/// <summary>
/// The desktop of a test, on the headless platform's UI thread: a host with the frame clock's window, and a relay that
/// plays one app (connection 1) with the usual globals bound.
/// </summary>
internal sealed class Desk
{
    public const uint Conn = 1;
    public const uint Registry = 2, WlCompositorId = 3, Shm = 4, WmBase = 5, Seat = 6, DecorationManager = 7;
    public const uint WlPointer = 40, WlKeyboard = 41;

    private static readonly HeadlessUnitTestSession s_session = HeadlessUnitTestSession.StartNew(typeof(TestApp));
    public static Task RunAsync(Func<Task> test) => s_session.Dispatch(async () =>
    {
        await test();
        return true;
    }, TestContext.Current.CancellationToken);

    private uint _nextObject = 1000;
    private uint _nextHandle = 1;

    private Desk()
    {
        Clock = new Window { Width = 200, Height = 100, Title = "clock" };
        Clock.Show();
        Host = new CompositorHost(Dispatcher.UIThread, Clock, keymapLayout: "us");
        Host.Log += Log.Add;
        Relay = new FakeRelay(Buffers, compositor: Host.Compositor);
        Relay.Open(Conn);
        Relay.Request(Conn, Relay.Begin(1, 1).UInt(Registry));
        var globals = Relay.Globals(Conn, Registry);
        Bind(globals, "wl_compositor", 6, WlCompositorId);
        Bind(globals, "wl_shm", 1, Shm);
        Bind(globals, "xdg_wm_base", 6, WmBase);
        Bind(globals, "wl_seat", 9, Seat);
        Bind(globals, "zxdg_decoration_manager_v1", 1, DecorationManager);
        Pump();
    }

    public Window Clock { get; }
    public CompositorHost Host { get; }
    public FakeRelay Relay { get; }
    public ArrayBufferSource Buffers { get; } = new();
    public List<string> Log { get; } = [];

    /// <summary>Runs a test on the UI thread of a desktop of its own.</summary>
    public static Task Run(Action<Desk> test) => s_session.Dispatch(() =>
    {
        var desk = new Desk();
        try
        {
            test(desk);
        }
        finally
        {
            desk.Host.CloseAll();
            desk.Clock.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }, TestContext.Current.CancellationToken);

    private void Bind(Dictionary<string, (uint Name, uint Version)> globals, string iface, uint version, uint id)
        => Relay.Request(Conn, Relay.Begin(Registry, 0).UInt(globals[iface].Name).String(iface).UInt(version).UInt(id));

    /// <summary>Runs what the UI thread has posted, renders <paramref name="frames"/> frames and runs what they posted.</summary>
    public static void Pump(int frames = 1)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(frames);
        Dispatcher.UIThread.RunJobs();
    }

    // ---- The app ----

    /// <summary>
    /// A toplevel (surface <paramref name="id"/>, xdg_surface id + 1, xdg_toplevel id + 2) up to its first configure,
    /// acked; with a decoration object (id + 3) that asks for the host's frame when <paramref name="serverSide"/>.
    /// </summary>
    public void CreateToplevel(uint id, string title = "test", bool serverSide = false)
    {
        Relay.Request(Conn, Relay.Begin(WlCompositorId, 0).UInt(id)); // create_surface
        Relay.Request(Conn, Relay.Begin(WmBase, 2).UInt(id + 1).UInt(id)); // get_xdg_surface
        Relay.Request(Conn, Relay.Begin(id + 1, 1).UInt(id + 2)); // get_toplevel
        Relay.Request(Conn, Relay.Begin(id + 2, 2).String(title)); // set_title
        if (serverSide)
        {
            Relay.Request(Conn, Relay.Begin(DecorationManager, 1).UInt(id + 3).UInt(id + 2)); // get_toplevel_decoration
            Relay.Request(Conn, Relay.Begin(id + 3, 1).UInt(2)); // set_mode(server_side)
        }
        Relay.Request(Conn, Relay.Begin(id, 6)); // commit
        AckConfigure(id + 1);
    }

    /// <summary>Acks the last configure of an xdg_surface.</summary>
    public void AckConfigure(uint xdgSurface)
    {
        uint serial = Relay.To(Conn, xdgSurface, 0).Last().Args.ReadUInt();
        Relay.Request(Conn, Relay.Begin(xdgSurface, 4).UInt(serial));
    }

    /// <summary>A toplevel shown in its window: created, configured and drawn at width × height in one color.</summary>
    public ToplevelWindow MapToplevel(uint id, int width, int height, uint argb, string title = "test", bool serverSide = false)
    {
        CreateToplevel(id, title, serverSide);
        Draw(id, width, height, argb);
        Pump();
        return Assert.Single(Host.Toplevels, w => w.Toplevel.Id == id + 2);
    }

    /// <summary>Attaches a new buffer of width × height ARGB8888 in one color to a surface and commits it.</summary>
    public uint Draw(uint surface, int width, int height, uint argb)
    {
        uint handle = _nextHandle++;
        var memory = new byte[width * height * 4];
        MemoryMarshal.Cast<byte, uint>(memory.AsSpan()).Fill(argb);
        Buffers.Memory[handle] = memory;
        Relay.HandleOpen(Conn, handle, 1, ArrayBufferSource.Bytes(handle, (ulong)memory.Length));
        uint pool = _nextObject++, buffer = _nextObject++;
        Relay.FdRequest(Conn, FdKind.ShmPool, Relay.Begin(Shm, 0).UInt(pool).Int(memory.Length)); // create_pool
        Relay.Request(Conn, Relay.Begin(pool, 0).UInt(buffer).Int(0).Int(width).Int(height).Int(width * 4).UInt(0)); // create_buffer
        Relay.Request(Conn, Relay.Begin(surface, 1).UInt(buffer).Int(0).Int(0)); // attach
        Relay.Request(Conn, Relay.Begin(surface, 9).Int(0).Int(0).Int(width).Int(height)); // damage_buffer
        Relay.Request(Conn, Relay.Begin(surface, 6)); // commit
        return Relay.CommitPixels(Conn, surface, handle, width, height);
    }

    /// <summary>
    /// A popup (surface <paramref name="id"/>, xdg_surface id + 1, xdg_popup id + 2, positioner id + 3) of
    /// width × height whose top-left corner is at (x, y) of its parent's window geometry, configured and drawn; a
    /// menu that grabs the input when <paramref name="grabSerial"/> names the click that opened it.
    /// </summary>
    public void MapPopup(uint id, uint parentXdgSurface, int x, int y, int width, int height, uint argb, uint? grabSerial = null)
    {
        uint positioner = id + 3;
        Relay.Request(Conn, Relay.Begin(WmBase, 1).UInt(positioner)); // create_positioner
        Relay.Request(Conn, Relay.Begin(positioner, 1).Int(width).Int(height)); // set_size
        Relay.Request(Conn, Relay.Begin(positioner, 2).Int(x).Int(y).Int(1).Int(1)); // set_anchor_rect
        Relay.Request(Conn, Relay.Begin(positioner, 3).UInt(5)); // set_anchor(top_left)
        Relay.Request(Conn, Relay.Begin(positioner, 4).UInt(8)); // set_gravity(bottom_right)
        Relay.Request(Conn, Relay.Begin(WlCompositorId, 0).UInt(id)); // create_surface
        Relay.Request(Conn, Relay.Begin(WmBase, 2).UInt(id + 1).UInt(id)); // get_xdg_surface
        Relay.Request(Conn, Relay.Begin(id + 1, 2).UInt(id + 2).UInt(parentXdgSurface).UInt(positioner)); // get_popup
        if (grabSerial is { } serial) Relay.Request(Conn, Relay.Begin(id + 2, 1).UInt(Seat).UInt(serial)); // grab
        Relay.Request(Conn, Relay.Begin(id, 6)); // commit
        AckConfigure(id + 1);
        Draw(id, width, height, argb);
        Pump();
    }

    // ---- What the host shows ----

    /// <summary>The pixel at a point of a top level's last frame rendered (BGRA as a little-endian uint: ARGB).</summary>
    public static unsafe uint PixelAt(TopLevel topLevel, PixelPoint at)
    {
        using var frame = topLevel.CaptureRenderedFrame();
        Assert.NotNull(frame);
        using var locked = frame.Lock();
        Assert.InRange(at.X, 0, locked.Size.Width - 1);
        Assert.InRange(at.Y, 0, locked.Size.Height - 1);
        return *(uint*)((byte*)locked.Address + (long)at.Y * locked.RowBytes + at.X * 4);
    }
}
