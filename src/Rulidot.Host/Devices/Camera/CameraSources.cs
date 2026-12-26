namespace Rulidot.Devices;

/// <summary>Sources for the guest's camera that need no camera of the host.</summary>
public static class CameraSources
{
    /// <summary>
    /// Eight color bars (white, yellow, cyan, green, magenta, red, blue, black) with a marker in the bottom
    /// eighth that moves four pixels to the right with every frame, in any raw format and size.
    /// </summary>
    public static ICameraSource TestPattern() => new TestPatternSource();

    private sealed class TestPatternSource : ICameraSource
    {
        // BT.601 limited range, 100% bars
        private static ReadOnlySpan<byte> Luma => [235, 210, 170, 145, 106, 81, 41, 16];
        private static ReadOnlySpan<byte> Cb => [128, 16, 166, 54, 202, 90, 240, 128];
        private static ReadOnlySpan<byte> Cr => [128, 146, 16, 34, 222, 240, 110, 128];
        private const int MarkerWidth = 16, MarkerStep = 4;

        private long _frame;

        public void OnStream(CameraFormat? format) => _frame = 0;

        public bool ReadFrame(Span<byte> destination, CameraFormat format)
        {
            int width = format.Width, height = format.Height;
            if (format.IsCompressed || destination.Length < format.FrameBytes) return false;
            int marker = (int)(_frame++ * MarkerStep % width), markerTop = height - height / 8;
            // One row of each kind, in 4:2:2, then copied to where the format has it
            Span<byte> row = stackalloc byte[width * 2], marked = stackalloc byte[width * 2];
            for (int x = 0; x < width; x += 2)
            {
                int bar = x * 8 / width;
                (row[2 * x], row[2 * x + 1], row[2 * x + 2], row[2 * x + 3]) = (Luma[bar], Cb[bar], Luma[bar], Cr[bar]);
            }
            row.CopyTo(marked);
            for (int i = 0; i < MarkerWidth; i += 2)
            {
                int x = (marker + i) % width & ~1;
                byte luma = marked[2 * x] < 128 ? (byte)235 : (byte)16;
                (marked[2 * x], marked[2 * x + 1], marked[2 * x + 2], marked[2 * x + 3]) = (luma, 128, luma, 128);
            }
            if (format.PixelFormat is CameraPixelFormat.Yuyv)
            {
                for (int y = 0; y < height; y++) (y < markerTop ? row : marked).CopyTo(destination[(y * width * 2)..]);
                return true;
            }
            var chroma = destination[(width * height)..];
            bool planar = format.PixelFormat is CameraPixelFormat.Yuv420;
            for (int y = 0; y < height; y++)
            {
                var source = y < markerTop ? row : marked;
                var luma = destination.Slice(y * width, width);
                for (int x = 0; x < width; x++) luma[x] = source[2 * x];
                if ((y & 1) != 0) continue;
                for (int x = 0; x < width / 2; x++)
                {
                    byte cb = source[4 * x + 1], cr = source[4 * x + 3];
                    if (planar)
                    {
                        chroma[y / 2 * (width / 2) + x] = cb;
                        chroma[width * height / 4 + y / 2 * (width / 2) + x] = cr;
                    }
                    else
                    {
                        chroma[y / 2 * width + 2 * x] = cb;
                        chroma[y / 2 * width + 2 * x + 1] = cr;
                    }
                }
            }
            return true;
        }
    }
}
