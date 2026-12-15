using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Desktop.Avalonia;

/// <summary>Turns the compositor's pointer images into Avalonia cursors.</summary>
internal static class CursorFactory
{
    private static readonly Dictionary<StandardCursorType, Cursor> s_standard = [];

    /// <summary>
    /// The cursor of an image: a shared standard cursor for a shape (or hidden), else a cursor of its own that the
    /// caller disposes once no window shows it (<see cref="IsShared"/>).
    /// </summary>
    public static Cursor Create(CursorImage image)
    {
        if (image.Hidden) return Standard(StandardCursorType.None);
        if (image.Pixels is null) return Standard(FromShape(image.Shape));
        try
        {
            return FromPixels(image);
        }
        catch (Exception)
        {
            return Standard(StandardCursorType.Arrow);
        }
    }

    /// <summary>Whether a cursor is one of the shared standard ones (never disposed).</summary>
    public static bool IsShared(Cursor cursor) => s_standard.ContainsValue(cursor);

    public static Cursor Standard(StandardCursorType type)
    {
        if (!s_standard.TryGetValue(type, out var cursor)) s_standard[type] = cursor = new Cursor(type);
        return cursor;
    }

    private static StandardCursorType FromShape(uint shape) => shape switch
    {
        CursorShapes.ContextMenu or CursorShapes.Default => StandardCursorType.Arrow,
        CursorShapes.Help => StandardCursorType.Help,
        CursorShapes.Pointer => StandardCursorType.Hand,
        CursorShapes.Progress => StandardCursorType.AppStarting,
        CursorShapes.Wait => StandardCursorType.Wait,
        CursorShapes.Cell or CursorShapes.Crosshair => StandardCursorType.Cross,
        CursorShapes.Text or CursorShapes.VerticalText => StandardCursorType.Ibeam,
        CursorShapes.Alias => StandardCursorType.DragLink,
        CursorShapes.Copy => StandardCursorType.DragCopy,
        CursorShapes.Move or CursorShapes.AllScroll or CursorShapes.AllResize => StandardCursorType.SizeAll,
        CursorShapes.NoDrop or CursorShapes.NotAllowed => StandardCursorType.No,
        CursorShapes.Grab or CursorShapes.Grabbing => StandardCursorType.Hand,
        CursorShapes.EResize => StandardCursorType.RightSide,
        CursorShapes.WResize => StandardCursorType.LeftSide,
        CursorShapes.NResize => StandardCursorType.TopSide,
        CursorShapes.SResize => StandardCursorType.BottomSide,
        CursorShapes.NeResize => StandardCursorType.TopRightCorner,
        CursorShapes.NwResize => StandardCursorType.TopLeftCorner,
        CursorShapes.SeResize => StandardCursorType.BottomRightCorner,
        CursorShapes.SwResize => StandardCursorType.BottomLeftCorner,
        CursorShapes.EwResize or CursorShapes.ColResize => StandardCursorType.SizeWestEast,
        CursorShapes.NsResize or CursorShapes.RowResize => StandardCursorType.SizeNorthSouth,
        // No diagonal double arrows of their own: the corners' are those
        CursorShapes.NeswResize => StandardCursorType.TopRightCorner,
        CursorShapes.NwseResize => StandardCursorType.TopLeftCorner,
        _ => StandardCursorType.Arrow,
    };

    /// <summary>A cursor from the image's premultiplied BGRA pixels (Avalonia's Bgra8888, premultiplied).</summary>
    private static unsafe Cursor FromPixels(CursorImage image)
    {
        fixed (byte* pixels = image.Pixels)
        {
            using var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (nint)pixels,
                new PixelSize(image.Width, image.Height), new Vector(96, 96), image.Width * 4);
            return new Cursor(bitmap, new PixelPoint(image.HotspotX, image.HotspotY));
        }
    }
}
