using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>The host's end of the rulidot-cam driver, called as the driver calls its services (docs/kernel-modules.md).</summary>
public sealed class CameraDeviceTests
{
    private const int Yuv420 = 0x32315559, Yuyv = 0x56595559, H264 = 0x34363248;
    private readonly List<string> _log = [];

    private CameraDevice Create(ICameraSource? source) => new(source, _log.Add);

    /// <summary>A source that keeps the streams it is told of and fills each frame with its number.</summary>
    private class CountingSource : ICameraSource
    {
        public List<CameraFormat?> Streams { get; } = [];
        public int Frames { get; private set; }
        public bool HasFrame { get; set; } = true;

        public void OnStream(CameraFormat? format) => Streams.Add(format);

        public bool ReadFrame(Span<byte> destination, CameraFormat format)
        {
            if (!HasFrame) return false;
            destination.Fill((byte)++Frames);
            return true;
        }
    }

    /// <summary>An encoder with a queue of chunks, which keeps what it was asked with.</summary>
    private sealed class QueueEncoder : CountingSource, ICameraEncoder
    {
        public Queue<(byte[] Data, bool Key, TimeSpan Age)> Chunks { get; } = new();
        public List<(CameraFormat Format, bool Key)> Asked { get; } = [];

        public int ReadChunk(Span<byte> destination, CameraFormat format, bool keyFrameRequested, out CameraChunk chunk)
        {
            Asked.Add((format, keyFrameRequested));
            chunk = default;
            if (!Chunks.TryDequeue(out var next)) return 0;
            // (a chunk larger than the buffer is reported as it is: the device must not deliver it)
            next.Data.AsSpan(0, Math.Min(next.Data.Length, destination.Length)).CopyTo(destination);
            chunk = new CameraChunk(next.Key, next.Age);
            return next.Data.Length;
        }
    }

    private sealed class ThrowingSource : ICameraEncoder
    {
        public void OnStream(CameraFormat? format) => throw new InvalidOperationException("stream");
        public bool ReadFrame(Span<byte> destination, CameraFormat format) => throw new InvalidOperationException("frame");
        public int ReadChunk(Span<byte> destination, CameraFormat format, bool keyFrameRequested, out CameraChunk chunk)
            => throw new InvalidOperationException("chunk");
    }

    [Fact]
    public void InitSaysWhetherThereIsACameraAndWhatItEncodes()
    {
        Assert.Equal(-19, Create(null).Init());
        Assert.Equal(0, Create(new CountingSource()).Init());
        var encoder = Create(new QueueEncoder());
        Assert.Equal(1, encoder.Init());
        Assert.True(encoder.OffersH264);
        Assert.False(Create(CameraSources.TestPattern()).OffersH264);
    }

    [Fact]
    public void ASnapshotKeepsWhatTheKernelWasOfferedAndNeedsACameraThatGivesIt()
    {
        Assert.Null(Create(null).SaveState());
        var raw = Create(new CountingSource());
        var encoder = Create(new QueueEncoder());
        raw.Init();
        encoder.Init();
        Assert.Equal(new CameraSnapshot(false), raw.SaveState());
        Assert.Equal(new CameraSnapshot(true), encoder.SaveState());

        // Through the snapshot's header
        using var buffer = new MemoryStream();
        using (var json = new System.Text.Json.Utf8JsonWriter(buffer)) new DeviceSnapshots { Camera = encoder.SaveState() }.Write(json);
        using var document = System.Text.Json.JsonDocument.Parse(buffer.ToArray());
        var read = DeviceSnapshots.Read(document.RootElement);
        Assert.Equal(new CameraSnapshot(true), read.Camera);

        Assert.Null(read.Mismatch(false, false, default, false, false, false, false, false, framebuffer: false, camera: true, cameraEncodes: true));
        Assert.Contains("has a camera device", read.Mismatch(false, false, default, false));
        Assert.Contains("does not encode", read.Mismatch(false, false, default, false, false, false, false, false, framebuffer: false, camera: true));
        var without = new DeviceSnapshots();
        Assert.Null(without.Mismatch(false, false, default, false));
        Assert.Contains("no camera device", without.Mismatch(false, false, default, false, false, false, false, false, framebuffer: false, camera: true));
        // A kernel that was not offered H.264 runs on with a source that encodes, and still does not offer it
        Assert.Null(new DeviceSnapshots { Camera = raw.SaveState() }.Mismatch(false, false, default, false, false, false, false, false, framebuffer: false, camera: true, cameraEncodes: true));
        var restored = Create(new QueueEncoder());
        restored.RestoreState(raw.SaveState());
        Assert.False(restored.OffersH264);
        Assert.Equal(new CameraSnapshot(false), restored.SaveState());
        restored.RestoreState(encoder.SaveState());
        Assert.True(restored.OffersH264);
    }

    [Fact]
    public void TheServicesAreRegisteredForTheFirstCpuOnly()
    {
        var services = new KernelHostServices();
        Create(new CountingSource()).RegisterServices(services);
        foreach (string name in new[] { "Init", "Stream", "Frame", "Chunk" })
            Assert.NotNull(services.For("rulidot_cam", 0)!(name));
        Assert.Null(services.For("rulidot_cam", 1));
        Assert.Throws<MissingMethodException>(() => services.For("rulidot_cam", 0)!("Other"));
    }

    [Fact]
    public void AStreamIsToldToTheSourceWithItsFormat()
    {
        var source = new CountingSource();
        var camera = Create(source);
        Assert.Null(camera.Format);

        // (a kernel with the codec controls tells them with every stream: they are not a raw format's)
        camera.Stream(Yuyv, 1280, 720, 1, 25, 1_000_000, 30);
        var format = new CameraFormat(CameraPixelFormat.Yuyv, 1280, 720, 25);
        Assert.Equal(format, camera.Format);
        Assert.Equal(1280 * 720 * 2, format.FrameBytes);
        Assert.False(format.IsCompressed);

        camera.Stream(0, 0, 0, 0, 0, 0, 0);
        Assert.Null(camera.Format);
        Assert.Equal([format, null], source.Streams);
        Assert.Equal(new CameraStatistics(1, 1, 0, 0, 0), camera.Statistics);
    }

    [Fact]
    public void AStopWithoutAStartIsNotToldToTheSource()
    {
        var source = new CountingSource();
        var camera = Create(source);
        camera.Stream(0, 0, 0, 0, 0, 0, 0);
        Assert.Empty(source.Streams);
        Assert.Equal(default, camera.Statistics);
    }

    [Fact]
    public void ARunningStreamStopsAtTheSourceWhenTheKernelExits()
    {
        var source = new CountingSource();
        var camera = Create(source);
        camera.Stream(Yuv420, 320, 240, 1, 30, 0, 0);
        camera.Close();
        camera.Close();
        Assert.Equal([new CameraFormat(CameraPixelFormat.Yuv420, 320, 240, 30), null], source.Streams);
        Assert.Equal(1, camera.Statistics.Stops);
    }

    [Fact]
    public void AFrameIsTheSourcesOrNoneForABlackOne()
    {
        var source = new CountingSource();
        var camera = Create(source);
        byte[] pixels = new byte[320 * 240 * 3 / 2], id = new byte[16];

        // No stream: nothing is asked of the source
        Assert.Equal(0, camera.Frame(pixels, id));
        Assert.Equal(0, source.Frames);

        camera.Stream(Yuv420, 320, 240, 1, 30, 0, 0);
        Assert.Equal(pixels.Length, camera.Frame(pixels, id));
        Assert.All(pixels, b => Assert.Equal(1, b));
        Assert.All(id, b => Assert.Equal(0, b));

        source.HasFrame = false;
        Assert.Equal(0, camera.Frame(pixels, id));
        // A buffer of another size than the format's frame is not the source's to fill
        source.HasFrame = true;
        Assert.Equal(0, camera.Frame(pixels.AsSpan(1), id));
        Assert.Equal(1, source.Frames);
        Assert.Equal(new CameraStatistics(1, 0, 1, 3, 0), camera.Statistics);
    }

    [Fact]
    public void ChunksCarryTheirKindAndAgeAndTheGuestsControls()
    {
        var encoder = new QueueEncoder();
        var camera = Create(encoder);
        byte[] buffer = new byte[4096];
        int[] record = [0, 0, 2_000_000, 60, 0];

        // No compressed stream: no chunk, and the encoder is not asked
        camera.Stream(Yuv420, 640, 480, 1, 30, 0, 0);
        Assert.Equal(0, camera.Chunk(buffer, record));
        Assert.Empty(encoder.Asked);

        camera.Stream(H264, 640, 480, 1, 30, 1_000_000, 30);
        Assert.True(camera.Format!.Value.IsCompressed);
        Assert.Equal(0, camera.Chunk(buffer, record));

        encoder.Chunks.Enqueue(([1, 2, 3], true, TimeSpan.FromMilliseconds(12)));
        encoder.Chunks.Enqueue(([4, 5], false, TimeSpan.FromHours(1)));
        Assert.Equal(3, camera.Chunk(buffer, record));
        Assert.Equal([1, 2, 3], buffer[..3]);
        Assert.Equal((1, 12_000), (record[0], record[1]));

        record[4] = 1;
        Assert.Equal(2, camera.Chunk(buffer, record));
        Assert.Equal((0, int.MaxValue), (record[0], record[1]));

        // The controls of the record are the format's from then on
        var format = new CameraFormat(CameraPixelFormat.H264, 640, 480, 30) { BitRate = 2_000_000, KeyFrameInterval = 60 };
        Assert.Equal(format, camera.Format);
        Assert.Equal([(format, false), (format, false), (format, true)], encoder.Asked);
        Assert.Equal(2, camera.Statistics.Chunks);
    }

    [Fact]
    public void AChunkLargerThanTheBufferIsNotDelivered()
    {
        var encoder = new QueueEncoder();
        var camera = Create(encoder);
        camera.Stream(H264, 320, 240, 1, 30, 1_000_000, 30);
        encoder.Chunks.Enqueue((new byte[100], true, TimeSpan.Zero));
        int[] record = [7, 7, 1_000_000, 30, 0];
        Assert.Equal(0, camera.Chunk(new byte[64], record));
        Assert.Equal((7, 7), (record[0], record[1]));
        Assert.Equal(0, camera.Statistics.Chunks);
    }

    [Fact]
    public void WhatASourceThrowsStaysOnTheHostAndIsLoggedOnce()
    {
        var camera = Create(new ThrowingSource());
        byte[] pixels = new byte[320 * 240 * 2];
        for (int i = 0; i < 2; i++)
        {
            camera.Stream(Yuyv, 320, 240, 1, 30, 0, 0);
            Assert.Equal(0, camera.Frame(pixels, new byte[16]));
            camera.Stream(H264, 320, 240, 1, 30, 1_000_000, 30);
            Assert.Equal(0, camera.Chunk(pixels, new int[5]));
        }
        camera.Close();
        Assert.Equal(3, _log.Count);
        Assert.Contains(_log, l => l.Contains("OnStream failed: stream"));
        Assert.Contains(_log, l => l.Contains("ReadFrame failed: frame"));
        Assert.Contains(_log, l => l.Contains("ReadChunk failed: chunk"));
    }

    [Theory]
    [InlineData(CameraPixelFormat.Yuv420)]
    [InlineData(CameraPixelFormat.Nv12)]
    [InlineData(CameraPixelFormat.Yuyv)]
    public void TheTestPatternIsEightBarsWithAMarkerThatMoves(CameraPixelFormat pixelFormat)
    {
        var source = CameraSources.TestPattern();
        var format = new CameraFormat(pixelFormat, 320, 240, 30);
        byte[] first = new byte[format.FrameBytes], second = new byte[format.FrameBytes];
        source.OnStream(format);
        Assert.True(source.ReadFrame(first, format));
        Assert.True(source.ReadFrame(second, format));

        // The luma of the first row: white to black in eight steps of 40 pixels
        byte[] bars = [235, 210, 170, 145, 106, 81, 41, 16];
        int step = pixelFormat is CameraPixelFormat.Yuyv ? 2 : 1;
        for (int x = 0; x < 320; x++) Assert.Equal(bars[x / 40], first[x * step]);
        // Chroma of the first bar (white) and of the last but one (blue)
        var (cb, cr) = pixelFormat switch
        {
            CameraPixelFormat.Yuyv => (first[6 * 40 * 2 + 1], first[6 * 40 * 2 + 3]),
            CameraPixelFormat.Nv12 => (first[320 * 240 + 6 * 40], first[320 * 240 + 6 * 40 + 1]),
            _ => (first[320 * 240 + 6 * 20], first[320 * 240 + 320 * 240 / 4 + 6 * 20]),
        };
        Assert.Equal((240, 110), (cb, cr));

        // The rows above the marker are the same in every frame, and the marker's are not
        int rows = 210 * 320 * step;
        Assert.Equal(first[..rows], second[..rows]);
        Assert.NotEqual(first[..(320 * 240 * step)], second[..(320 * 240 * step)]);

        // A stream starts the marker over
        source.OnStream(format);
        Assert.True(source.ReadFrame(second, format));
        Assert.Equal(first, second);
        Assert.False(source.ReadFrame(new byte[16], format));
        Assert.False(source.ReadFrame(first, format with { PixelFormat = CameraPixelFormat.H264 }));
    }
}
