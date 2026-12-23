using System.Globalization;
using Rulidot.Devices;

namespace Rulidroid;

// One credit covers all planes. Offsets are derived on the host from
// bounded slot indices, never from guest pointers or arbitrary lengths.
internal readonly record struct AndroidFrame(ShmExport Storage, int Slot, bool HasUi, int OverlayRows, bool Landscape)
{
    internal const int Bytes = AndroidSession.Width * AndroidSession.Height * 4;
    internal const int Slots = 4;
    internal const int LayerBytes = (2 * Slots + 1) * Bytes + Slots * 16;
    internal bool Layered => Slot >= 0;

    internal static (int Slot, bool HasUi, int Rows, bool Landscape) Parse(string line, bool layers)
    {
        if (line == "RULIDOT_FRAME") return (-1, false, 0, false);
        if (line == "RULIDOT_FRAME L") return (-1, false, 0, true);
        if (layers && line.Length <= 22 && line.Split(' ') is ["RULIDOT_FRAME", var slot, var planes, var height] &&
            planes is "1" or "2" &&
            slot.Length == 1 && (uint)(slot[0] - '0') < Slots &&
            int.TryParse(height, NumberStyles.None, CultureInfo.InvariantCulture, out int rows) &&
            (uint)rows <= AndroidSession.Height)
            return (slot[0] - '0', planes == "2", rows, false);
        throw new IOException("Invalid Android display planes.");
    }

    internal ulong UiOffset => (ulong)((Slot + 1 + Slots) * Bytes);
    public void Read(ulong offset, Span<byte> pixels) => Storage.Read((ulong)((Slot + 1) * Bytes) + offset, pixels);
}
