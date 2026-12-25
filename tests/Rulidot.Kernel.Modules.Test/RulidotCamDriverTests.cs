using System.Runtime.InteropServices;
using System.Text;
using Rulidot.Kernel.Modules.Cam;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotCamDriverTests
{
    private const uint Yuv420 = 0x32315559, Nv12 = 0x3231564e, Yuyv = 0x56595559, H264 = 0x34363248;
    private const int Bitrate = 0, Gop = 1, KeyFrame = 2;

    // Simulated kernel memory and Linux objects. Every CPU's driver shares them, as the driver's
    // record is Linux's. Only the primary has a host binding.
    private sealed class Camera : IDisposable
    {
        public const long State = 64, Identity = 512, Scratch = 1024, Ids = 2048;
        private const int Slot = 0x40000;
        public readonly byte[] Memory = GC.AllocateArray<byte>(4 * Slot, pinned: true);
        public readonly LinkedList<long> Queue = new();
        public readonly List<(long Buffer, int Bytes, long Timestamp, int Sequence, int Flags)> Done = [];
        public readonly List<string> Calls = [];
        public readonly List<(int Fourcc, int Width, int Height, int Numerator, int Denominator, int Bitrate, int Gop)> Streams = [];
        public readonly Queue<(byte[] Data, bool Key, int AgeMicroseconds)> Chunks = new();
        public readonly List<(int Bitrate, int Gop, int Request)> ChunkRequests = [];
        public readonly int[] Controls = new int[2];
        public int HostBits, SetupError, ControlsError, PublishError, Active = -1;
        public bool NoMemory, NoFrame;
        public long Clock = 1_000_000_000, Timer;
        public byte Fill = 0x55;

        public Span<byte> Bytes(long address, int length) => Memory.AsSpan((int)address, length);
        public Span<uint> Words(long address, int count) => MemoryMarshal.Cast<byte, uint>(Bytes(address, count * 4));
        public string Text(long address) => Encoding.UTF8.GetString(Memory.AsSpan((int)address, Memory.AsSpan((int)address).IndexOf((byte)0)));
        public static long Data(long buffer) => buffer * Slot;
        public static long Id(long buffer) => Ids + buffer * 16;

        public unsafe RulidotCamDriver Bind(bool primary = true)
        {
            var driver = CamProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["allocate"] = new Func<long>(() => NoMemory ? 0 : Identity),
                ["setup"] = new Func<int, int>(minimum =>
                {
                    Calls.Add($"setup {minimum}");
                    return SetupError;
                }),
                // Linux applies the defaults through the driver's Control, as v4l2_ctrl_handler_setup does.
                ["controls"] = new Func<int, int, int, int, int, int>((minimum, maximum, bitrate, gopMaximum, gop) =>
                {
                    Calls.Add($"controls {minimum} {maximum} {bitrate} {gopMaximum} {gop}");
                    if (ControlsError != 0) return ControlsError;
                    Assert.Equal(0, driver.Control(State, Bitrate, Controls[Bitrate] = bitrate));
                    Assert.Equal(0, driver.Control(State, Gop, Controls[Gop] = gop));
                    return 0;
                }),
                ["publish"] = new Func<int>(() => PublishError),
                ["release"] = new Action<int>(stages => Calls.Add($"release {stages}")),
                // v4l2_ctrl_s_ctrl reaches the driver only when the value changes.
                ["set_control"] = new Action<int, int>((index, value) =>
                {
                    if (Controls[index] == value) return;
                    Controls[index] = value;
                    Assert.Equal(0, driver.Control(State, index, value));
                }),
                ["activate"] = new Action<int>(active => Active = active),
                ["timer_start"] = new Action<long>(ns => Timer = ns),
                ["timer_cancel"] = new Action(() => Timer = 0),
                ["now"] = new Func<long>(() => Clock),
                ["take"] = new Func<long>(() =>
                {
                    if (Queue.First is not { } node) return 0;
                    Queue.RemoveFirst();
                    return node.Value;
                }),
                ["requeue"] = new Action<long>(buffer => Queue.AddFirst(buffer)),
                ["data"] = new Func<long, long>(Data),
                ["id"] = new Func<long, long>(Id),
                ["done"] = new Action<long, int, long, int, int>((buffer, bytes, timestamp, sequence, flags) =>
                    Done.Add((buffer, bytes, timestamp, sequence, flags))),
            };
            Delegate Resolve(string name) => exports[name[(CamProvider.ImportModule.Length + 1)..]];
            CamProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Host);
            fixed (byte* memory = Memory) driver.Attach((nint)memory, (ulong)Memory.Length);
            return driver;
        }

        public Delegate Host(string name) => name switch
        {
            "Init" => new Func<int>(() => HostBits),
            "Stream" => new Action<int, int, int, int, int, int, int>((fourcc, width, height, numerator, denominator, bitrate, gop) =>
                Streams.Add((fourcc, width, height, numerator, denominator, bitrate, gop))),
            "Frame" => new Func<Span<byte>, Span<byte>, int>((pixels, id) =>
            {
                Assert.Equal(16, id.Length);
                Assert.False(id.ContainsAnyExcept((byte)0));
                if (NoFrame) return 0;
                pixels.Fill(Fill);
                id.Fill(0xa5);
                return pixels.Length;
            }),
            "Chunk" => new Func<Span<byte>, Span<int>, int>((buffer, chunk) =>
            {
                ChunkRequests.Add((chunk[2], chunk[3], chunk[4]));
                if (!Chunks.TryDequeue(out var next)) return 0;
                if (next.Data.Length <= buffer.Length) next.Data.CopyTo(buffer);
                (chunk[0], chunk[1]) = (next.Key ? 1 : 0, next.AgeMicroseconds);
                return next.Data.Length;
            }),
            _ => throw new MissingMethodException(name),
        };

        public RulidotCamDriver Start(int hostBits = 0)
        {
            HostBits = hostBits;
            var driver = Bind();
            Assert.Equal(0, driver.Init(State, 256));
            return driver;
        }

        // The format as VIDIOC_G_FMT reads it: width, height, fourcc, field, bytesperline, sizeimage, ...
        public uint[] Format(RulidotCamDriver driver)
        {
            driver.GetFormat(State, Scratch);
            return Words(Scratch, 12).ToArray();
        }

        public int Set(RulidotCamDriver driver, uint fourcc, uint width, uint height, bool busy = false)
        {
            Bytes(Scratch, 48).Fill(0xff);
            var pix = Words(Scratch, 12);
            (pix[0], pix[1], pix[2]) = (width, height, fourcc);
            return driver.SetFormat(State, Scratch, busy ? 1 : 0);
        }

        public int Rate(RulidotCamDriver driver, uint numerator, uint denominator, bool streaming = false)
        {
            var parm = Words(Scratch, 10);
            parm.Clear();
            (parm[2], parm[3]) = (numerator, denominator);
            int error = driver.Parm(State, Scratch, 1, streaming ? 1 : 0);
            return error != 0 ? error : (int)parm[3];
        }

        public void Dispose() { }
    }

    [Fact]
    public void WithoutACameraInitNeedsNoLinuxCalls()
    {
        using var camera = new Camera { HostBits = -19 };
        var driver = CamProvider.Open();
        driver.BindHostServices(camera.Host);
        Assert.Equal(-19, driver.Init(Camera.State, 256));
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Init(Camera.State, 256));
    }

    [Theory]
    [InlineData(0, -16, 0, 0, "setup 2,release 0")]
    [InlineData(1, 0, -12, 0, "setup 2,controls 50000 20000000 1000000 1000 30,release 1")]
    [InlineData(1, 0, 0, -5, "setup 2,controls 50000 20000000 1000000 1000 30,release 3")]
    [InlineData(0, 0, 0, -5, "setup 2,release 1")]
    [InlineData(0, 0, 0, 0, "setup 2")]
    [InlineData(1, 0, 0, 0, "setup 2,controls 50000 20000000 1000000 1000 30")]
    public void InitUnwindsOnlyTheStagesThatCompleted(int host, int setup, int controls, int publish, string calls)
    {
        using var camera = new Camera { HostBits = host, SetupError = setup, ControlsError = controls, PublishError = publish };
        int expected = setup != 0 ? setup : controls != 0 ? controls : publish;
        Assert.Equal(expected, camera.Bind().Init(Camera.State, 256));
        Assert.Equal(calls, string.Join(',', camera.Calls));
    }

    [Fact]
    public void InitNeedsMemoryForTheDeviceAndRoomForItsRecord()
    {
        using var camera = new Camera { NoMemory = true };
        Assert.Equal(-12, camera.Bind().Init(Camera.State, 256));
        camera.NoMemory = false;
        Assert.Equal(-22, camera.Bind().Init(Camera.State, 16));
        Assert.Empty(camera.Calls);
    }

    [Theory]
    [InlineData(0, "YUV420, NV12, YUYV up to 1280x720 at 30 fps")]
    [InlineData(1, "YUV420, NV12, YUYV and H.264 (the host's encoder) up to 1280x720 at 30 fps")]
    public void InitNamesTheDeviceAndStartsAt640x480(int host, string about)
    {
        using var camera = new Camera();
        var driver = camera.Start(host);
        Assert.Equal("rulidot-cam", camera.Text(Camera.Identity));
        Assert.Equal("Rulidot host camera", camera.Text(Camera.Identity + 16));
        Assert.Equal("platform:rulidot-cam", camera.Text(Camera.Identity + 48));
        Assert.Equal("rulidot-cam", camera.Text(Camera.Identity + 80));
        Assert.Equal(about, camera.Text(Camera.Identity + 112));
        // sRGB primaries and transfer, BT.601 limited range, progressive.
        Assert.Equal([640u, 480, Yuv420, 1, 640, 460800, 8, 0, 0, 1, 2, 2], camera.Format(driver));
        Assert.Equal(30, camera.Rate(driver, 0, 0));
        // The controls follow the format: about 0.1 bit a pixel and a key frame a second.
        int[] controls = host == 0 ? [0, 0] : [921_600, 30];
        Assert.Equal(controls, camera.Controls);
        Assert.Equal(host == 0 ? -1 : 0, camera.Active);
    }

    [Theory]
    [InlineData(0, Yuyv, 640u, 480u, Yuyv, 640u, 480u, 1280u, 614400u)]
    [InlineData(0, Nv12, 1280u, 720u, Nv12, 1280u, 720u, 1280u, 1382400u)]
    [InlineData(0, 0x47504a4du, 100u, 100u, Yuv420, 320u, 240u, 320u, 115200u)] // MJPG is not offered
    [InlineData(0, H264, 640u, 480u, Yuv420, 640u, 480u, 640u, 460800u)]        // nor H.264 without an encoder
    [InlineData(1, H264, 640u, 480u, H264, 640u, 480u, 0u, 460800u)]
    [InlineData(0, Yuyv, 480u, 360u, Yuyv, 640u, 480u, 1280u, 614400u)]         // a tie goes to the larger size
    [InlineData(0, Yuyv, 0xffffffffu, 0xffffffffu, Yuyv, 320u, 240u, 640u, 153600u)]
    [InlineData(0, Yuyv, 4096u, 2160u, Yuyv, 1280u, 720u, 2560u, 1843200u)]
    public void FormatsSnapToWhatTheCameraOffers(int host, uint fourcc, uint width, uint height,
        uint gotFourcc, uint gotWidth, uint gotHeight, uint bytesPerLine, uint sizeImage)
    {
        using var camera = new Camera();
        var driver = camera.Start(host);
        var pix = camera.Words(Camera.Scratch, 12);
        pix.Fill(0xffffffff);
        (pix[0], pix[1], pix[2]) = (width, height, fourcc);
        Assert.Equal(0, driver.TryFormat(Camera.State, Camera.Scratch));
        uint[] expected = [gotWidth, gotHeight, gotFourcc, 1, bytesPerLine, sizeImage, 8, 0, 0, 1, 2, 2];
        Assert.Equal(expected, pix.ToArray());
        Assert.Equal(640u, camera.Format(driver)[0]); // TRY changes nothing
        Assert.Equal(0, camera.Set(driver, fourcc, width, height));
        Assert.Equal(expected, camera.Format(driver));
    }

    [Fact]
    public void ABusyQueueKeepsItsFormatButStillLearnsWhatItWouldGet()
    {
        using var camera = new Camera();
        var driver = camera.Start();
        Assert.Equal(-16, camera.Set(driver, Yuyv, 1280, 720, busy: true));
        Assert.Equal([1280u, 720, Yuyv], camera.Words(Camera.Scratch, 3).ToArray());
        Assert.Equal([640u, 480, Yuv420], camera.Format(driver)[..3]);
    }

    [Theory]
    [InlineData(0, new[] { Yuv420, Nv12, Yuyv })]
    [InlineData(1, new[] { Yuv420, Nv12, Yuyv, H264 })]
    public void EnumerationListsFormatsSizesAndIntervals(int host, uint[] formats)
    {
        using var camera = new Camera();
        var driver = camera.Start(host);
        var found = new List<uint>();
        for (int i = 0; driver.EnumFormat(Camera.State, i, Camera.Scratch) == 0; i++) found.Add(camera.Words(Camera.Scratch, 1)[0]);
        Assert.Equal(formats, found);
        Assert.Equal(-22, driver.EnumFormat(Camera.State, -1, Camera.Scratch));

        var sizes = new List<(uint, uint)>();
        for (int i = 0; driver.FrameSize(Camera.State, (int)Nv12, i, Camera.Scratch) == 0; i++)
            sizes.Add((camera.Words(Camera.Scratch, 2)[0], camera.Words(Camera.Scratch, 2)[1]));
        Assert.Equal([(320u, 240u), (640u, 480u), (1280u, 720u)], sizes);
        Assert.Equal(host == 0 ? -22 : 0, driver.FrameSize(Camera.State, (int)H264, 0, Camera.Scratch));
        Assert.Equal(-22, driver.FrameSize(Camera.State, (int)Nv12, -1, Camera.Scratch));

        var rates = new List<uint>();
        for (int i = 0; driver.FrameInterval(Camera.State, (int)Yuyv, 1280, 720, i, Camera.Scratch) == 0; i++)
        {
            Assert.Equal(1u, camera.Words(Camera.Scratch, 2)[0]);
            rates.Add(camera.Words(Camera.Scratch, 2)[1]);
        }
        Assert.Equal([30u, 25, 20, 15, 10, 5], rates);
        Assert.Equal(-22, driver.FrameInterval(Camera.State, (int)Yuyv, 1280, 480, 0, Camera.Scratch));
        Assert.Equal(-22, driver.FrameInterval(Camera.State, (int)Yuyv, 800, 600, 0, Camera.Scratch));
        Assert.Equal(-22, driver.FrameInterval(Camera.State, 0, 640, 480, 0, Camera.Scratch));
    }

    [Theory]
    [InlineData(1u, 30u, 30)]
    [InlineData(1u, 24u, 25)]
    [InlineData(1001u, 30000u, 30)]
    [InlineData(2u, 25u, 15)]  // 12.5 is as far from 15 as from 10: the faster wins
    [InlineData(1u, 1u, 5)]
    [InlineData(1u, 0xffffffffu, 30)]
    [InlineData(0xffffffffu, 1u, 5)]
    [InlineData(0u, 30u, 30)]
    [InlineData(1u, 0u, 30)]
    public void TheFrameRateIsTheNearestOffered(uint numerator, uint denominator, int rate)
    {
        using var camera = new Camera();
        var driver = camera.Start();
        Assert.Equal(rate, camera.Rate(driver, numerator, denominator));
        // capability V4L2_CAP_TIMEPERFRAME, 1/rate, two read buffers. The other fields stay.
        Assert.Equal([0x1000u, 0, 1, (uint)rate, 0, 2, 0, 0, 0, 0], camera.Words(Camera.Scratch, 10).ToArray());
        camera.Words(Camera.Scratch, 10).Fill(7);
        Assert.Equal(0, driver.Parm(Camera.State, Camera.Scratch, 0, 0));
        Assert.Equal([0x1000u, 7, 1, (uint)rate, 7, 2, 7, 7, 7, 7], camera.Words(Camera.Scratch, 10).ToArray());
        // A running stream keeps its rate.
        Assert.Equal(rate, camera.Rate(driver, numerator, denominator, streaming: true));
        Assert.Equal(-16, camera.Rate(driver, 1, rate == 20 ? 10u : 20u, streaming: true));
        Assert.Equal(rate, camera.Rate(driver, numerator, denominator));
    }

    [Fact]
    public void TheQueueTakesUpTo32BuffersOfAFrameEach()
    {
        using var camera = new Camera();
        var driver = camera.Start();
        ref uint count = ref camera.Words(Camera.Scratch, 1)[0];
        count = 4;
        Assert.Equal(460800, driver.Buffers(Camera.State, 0, Camera.Scratch, 0, 0));
        Assert.Equal(4u, count);
        count = 40;
        Assert.Equal(460800, driver.Buffers(Camera.State, 30, Camera.Scratch, 0, 0));
        Assert.Equal(2u, count);
        Assert.Equal(-105, driver.Buffers(Camera.State, 32, Camera.Scratch, 0, 0));
        // CREATE_BUFS brings its own size, which must hold a frame.
        Assert.Equal(-22, driver.Buffers(Camera.State, 0, Camera.Scratch, 1, 460799));
        Assert.True(driver.Buffers(Camera.State, 0, Camera.Scratch, 1, 500000) >= 0);
        Assert.Equal(-22, driver.Prepare(Camera.State, 460799));
        Assert.Equal(460800, driver.Prepare(Camera.State, 1 << 20));
        Assert.Equal(460800, driver.Prepare(Camera.State, 1L << 33));
    }

    [Theory]
    [InlineData(Yuv420, 115200, 16, 128)]
    [InlineData(Nv12, 115200, 16, 128)]
    [InlineData(Yuyv, 153600, 16, 128)]
    public void ARawStreamDeliversAFrameATickAndBlackOnesWithoutAPicture(uint fourcc, int size, int y, int c)
    {
        var (luma, chroma) = ((byte)y, (byte)c);
        using var camera = new Camera();
        var driver = camera.Start();
        Assert.Equal(0, camera.Set(driver, fourcc, 320, 240));
        Assert.Equal(25, camera.Rate(driver, 1, 25));
        Assert.Equal(0, driver.Tick(Camera.State)); // not streaming
        Assert.Empty(camera.Streams);

        driver.Stream(Camera.State, 1);
        Assert.Equal([((int)fourcc, 320, 240, 1, 25, 0, 0)], camera.Streams);
        Assert.Equal(40_000_000, camera.Timer);

        // No buffer queued: the frame is dropped and its number is not used again.
        Assert.Equal(40_000_000, driver.Tick(Camera.State));
        Assert.Empty(camera.Done);

        camera.Queue.AddLast(1);
        camera.Queue.AddLast(2);
        camera.Clock = 5_000_000_123;
        Assert.Equal(40_000_000, driver.Tick(Camera.State));
        Assert.Equal([(1L, size, 5_000_000_123L, 1, 0)], camera.Done);
        Assert.False(camera.Bytes(Camera.Data(1), size).ContainsAnyExcept((byte)0x55));
        Assert.False(camera.Bytes(Camera.Id(1), 16).ContainsAnyExcept((byte)0xa5));
        Assert.Equal(0, camera.Memory[Camera.Data(1) + size]);

        // The host has no picture: a black frame, without an id.
        camera.NoFrame = true;
        camera.Bytes(Camera.Id(2), 16).Fill(0xff);
        Assert.Equal(40_000_000, driver.Tick(Camera.State));
        Assert.Equal((2L, size, 5_000_000_123L, 2, 0), camera.Done[1]);
        var black = camera.Bytes(Camera.Data(2), size);
        if (fourcc == Yuyv)
        {
            for (int i = 0; i < size; i += 2) Assert.Equal((luma, chroma), (black[i], black[i + 1]));
        }
        else
        {
            Assert.False(black[..(320 * 240)].ContainsAnyExcept(luma));
            Assert.False(black[(320 * 240)..].ContainsAnyExcept(chroma));
        }
        Assert.False(camera.Bytes(Camera.Id(2), 16).ContainsAnyExcept((byte)0));
        Assert.Equal(0, camera.Memory[Camera.Data(2) + size]);

        driver.Stream(Camera.State, 0);
        Assert.Equal(0, camera.Timer);
        Assert.Equal((0, 0, 0, 0, 0, 0, 0), camera.Streams[^1]);
        Assert.Equal(0, driver.Tick(Camera.State));
        // The next stream counts from zero again.
        driver.Stream(Camera.State, 1);
        camera.Queue.AddLast(3);
        driver.Tick(Camera.State);
        Assert.Equal(0, camera.Done[^1].Sequence);
    }

    [Fact]
    public void ACompressedStreamDeliversEachChunkOnceInOrderAndNothingElse()
    {
        using var camera = new Camera();
        var driver = camera.Start(hostBits: 1);
        Assert.Equal(0, camera.Set(driver, H264, 320, 240));
        Assert.Equal(1, camera.Active);
        Assert.Equal([230_400, 30], camera.Controls);
        driver.Stream(Camera.State, 1);
        Assert.Equal([((int)H264, 320, 240, 1, 30, 230_400, 30)], camera.Streams);
        // Four ticks a frame interval.
        Assert.Equal(8_333_333, camera.Timer);

        // No buffer queued: the host is not asked, so no chunk is lost.
        camera.Chunks.Enqueue(([1, 2, 3], true, 2_000));
        Assert.Equal(8_333_333, driver.Tick(Camera.State));
        Assert.Empty(camera.ChunkRequests);
        Assert.Single(camera.Chunks);

        camera.Queue.AddLast(1);
        camera.Queue.AddLast(2);
        camera.Queue.AddLast(3);
        camera.Chunks.Enqueue(([4, 5], false, 0));
        camera.Bytes(Camera.Id(1), 16).Fill(0xff);
        camera.Clock = 1_000_000_000;
        driver.Tick(Camera.State);
        // A key frame captured 2 ms ago, then a P-frame whose time may not go back.
        Assert.Equal([(1L, 3, 998_000_000L, 0, 0x8), (2L, 2, 1_000_000_000L, 1, 0x10)], camera.Done);
        Assert.True(camera.Bytes(Camera.Data(1), 3).SequenceEqual<byte>([1, 2, 3]));
        Assert.False(camera.Bytes(Camera.Id(1), 16).ContainsAnyExcept((byte)0));
        // The third buffer waits at the head of the queue for a chunk.
        Assert.Equal([3L], camera.Queue);
        Assert.Equal([(230_400, 30, 0), (230_400, 30, 0), (230_400, 30, 0)], camera.ChunkRequests);

        // A chunk that claims to be older than the last one, or than ten seconds, still moves time forward.
        camera.Queue.AddLast(1);
        camera.Chunks.Enqueue(([6], false, 5_000));
        camera.Chunks.Enqueue(([7], false, int.MaxValue));
        driver.Tick(Camera.State);
        Assert.Equal((3L, 1, 1_000_001_000L, 2, 0x10), camera.Done[2]);
        Assert.Equal((1L, 1, 1_000_002_000L, 3, 0x10), camera.Done[3]);

        // A chunk larger than the buffer never reaches the guest. The buffer stays queued.
        camera.Queue.AddLast(2);
        camera.Chunks.Enqueue((new byte[115_201], true, 0));
        driver.Tick(Camera.State);
        Assert.Equal(4, camera.Done.Count);
        Assert.Equal([2L], camera.Queue);
    }

    [Fact]
    public void ATickTakesAtMostEightChunks()
    {
        using var camera = new Camera();
        var driver = camera.Start(hostBits: 1);
        Assert.Equal(0, camera.Set(driver, H264, 320, 240));
        Assert.Equal(5, camera.Rate(driver, 1, 5));
        driver.Stream(Camera.State, 1);
        Assert.Equal(50_000_000, camera.Timer);
        Assert.Equal(30, camera.Rate(driver, 1, 30));
        driver.Stream(Camera.State, 0);
        driver.Stream(Camera.State, 1);
        for (int i = 0; i < 12; i++)
        {
            camera.Queue.AddLast(1 + i % 3);
            camera.Chunks.Enqueue(([(byte)i], i == 0, 0));
        }
        driver.Tick(Camera.State);
        Assert.Equal(8, camera.Done.Count);
        Assert.Equal(Enumerable.Range(0, 8), camera.Done.Select(d => d.Sequence));
        Assert.True(camera.Done.Zip(camera.Done.Skip(1)).All(pair => pair.First.Timestamp < pair.Second.Timestamp));
        driver.Tick(Camera.State);
        Assert.Equal(12, camera.Done.Count);
    }

    [Fact]
    public void ControlsFollowTheFormatUntilAProgramSetsThem()
    {
        using var camera = new Camera();
        var driver = camera.Start(hostBits: 1);
        Assert.Equal(0, camera.Set(driver, H264, 1280, 720));
        Assert.Equal([2_764_800, 30], camera.Controls);
        Assert.Equal(15, camera.Rate(driver, 1, 15));
        Assert.Equal([1_382_400, 15], camera.Controls);
        // A program's VIDIOC_S_CTRL: Linux stores the value and tells the driver.
        Assert.Equal(0, driver.Control(Camera.State, Gop, camera.Controls[Gop] = 60));
        Assert.Equal(0, camera.Set(driver, H264, 320, 240));
        Assert.Equal([115_200, 60], camera.Controls);
        Assert.Equal(0, driver.Control(Camera.State, Bitrate, camera.Controls[Bitrate] = 500_000));
        Assert.Equal(0, camera.Set(driver, H264, 1280, 720));
        Assert.Equal([500_000, 60], camera.Controls);
        Assert.Equal(-22, driver.Control(Camera.State, 3, 0));
        // A raw stream has no use for them.
        Assert.Equal(0, camera.Set(driver, Yuyv, 320, 240));
        Assert.Equal(0, camera.Active);

        driver.Stream(Camera.State, 1);
        Assert.Equal(((int)Yuyv, 320, 240, 1, 15, 500_000, 60), camera.Streams[^1]);
        driver.Stream(Camera.State, 0);
        Assert.Equal(0, camera.Set(driver, H264, 320, 240));
        driver.Stream(Camera.State, 1);
        // A key frame is asked for once, with the controls as they are at that tick.
        Assert.Equal(0, driver.Control(Camera.State, KeyFrame, 0));
        Assert.Equal(0, driver.Control(Camera.State, Bitrate, 750_000));
        camera.Queue.AddLast(1);
        driver.Tick(Camera.State);
        driver.Tick(Camera.State);
        Assert.Equal([(750_000, 60, 1), (750_000, 60, 0)], camera.ChunkRequests);
        // A request from before the stream does not survive its start.
        driver.Stream(Camera.State, 0);
        Assert.Equal(0, driver.Control(Camera.State, KeyFrame, 0));
        driver.Stream(Camera.State, 1);
        driver.Tick(Camera.State);
        Assert.Equal((750_000, 60, 0), camera.ChunkRequests[^1]);
    }

    [Fact]
    public void TheBitrateStaysWithinItsControlsRange()
    {
        using var camera = new Camera();
        var driver = camera.Start(hostBits: 1);
        Assert.Equal(5, camera.Rate(driver, 1, 5));
        Assert.Equal(0, camera.Set(driver, H264, 320, 240));
        Assert.Equal([50_000, 5], camera.Controls); // 38,400 bits a second is below the minimum
    }

    [Fact]
    public void AnotherCpuNegotiatesAndARestoredHostLearnsOfTheRunningStream()
    {
        using var camera = new Camera();
        var primary = camera.Start();
        var secondary = camera.Bind(primary: false);
        // Any CPU answers the ioctls from the record in Linux memory.
        Assert.Equal(0, camera.Set(secondary, Nv12, 320, 240));
        Assert.Equal(10, camera.Rate(secondary, 1, 10));
        Assert.Equal([320u, 240, Nv12], camera.Format(primary)[..3]);
        Assert.Throws<InvalidOperationException>(() => secondary.Stream(Camera.State, 1));
        primary.Stream(Camera.State, 1);
        camera.Queue.AddLast(1);
        primary.Tick(Camera.State);
        Assert.Single(camera.Streams);

        // A snapshot keeps the record and the timer. The restored kernel gets fresh drivers and a
        // host that has not seen the start.
        primary.Close();
        var restored = camera.Bind();
        camera.Queue.AddLast(2);
        Assert.Equal(100_000_000, restored.Tick(Camera.State));
        Assert.Equal([((int)Nv12, 320, 240, 1, 10, 0, 0), ((int)Nv12, 320, 240, 1, 10, 0, 0)], camera.Streams);
        Assert.Equal((2L, 115200, camera.Clock, 1, 0), camera.Done[^1]);
        restored.Tick(Camera.State);
        Assert.Equal(2, camera.Streams.Count);
        restored.Stream(Camera.State, 0);
        Assert.Equal(3, camera.Streams.Count);
    }

    [Fact]
    public void TheFrameIoctlDescribesARawBufferAndRefusesACompressedOne()
    {
        using var camera = new Camera();
        var driver = camera.Start(hostBits: 1);
        Assert.Equal(0, camera.Set(driver, Yuyv, 640, 480));
        const long frame = Camera.Scratch + 256;
        camera.Bytes(frame, 64).Fill(0xff);
        for (int i = 0; i < 16; i++) camera.Memory[Camera.Id(3) + i] = (byte)(i + 1);
        Assert.Equal(0, driver.Frame(Camera.State, frame, 3, 1, 0, 42, 614400, Camera.Id(3)));
        // fd, index, flags, sequence, format, width, height, bytesperline, bytesused, reserved
        Assert.Equal([0xffffffffu, 3, 1, 42, Yuyv, 640, 480, 1280, 614400, 0, 0, 0], camera.Words(frame, 12).ToArray());
        Assert.Equal(Enumerable.Range(1, 16).Select(i => (byte)i), camera.Bytes(frame + 48, 16).ToArray());
        Assert.Equal(0, driver.Frame(Camera.State, frame, 0, 0, 1, 0, 0, Camera.Id(3)));
        Assert.Equal(2u, camera.Words(frame, 3)[2]);
        Assert.Equal(0, driver.Frame(Camera.State, frame, 0, 1, 1, 0, 0, Camera.Id(3)));
        Assert.Equal(3u, camera.Words(frame, 3)[2]);

        Assert.Equal(0, camera.Set(driver, H264, 640, 480));
        camera.Bytes(frame, 64).Fill(0xff);
        Assert.Equal(-2, driver.Frame(Camera.State, frame, 3, 1, 0, 42, 100, Camera.Id(3)));
        Assert.False(camera.Bytes(frame, 64).ContainsAnyExcept((byte)0xff));
    }

    [Fact]
    public void EveryAddressIsCheckedAgainstTheFullMemory64Range()
    {
        using var camera = new Camera();
        var driver = camera.Start();
        long end = camera.Memory.Length;
        Assert.Throws<InvalidOperationException>(() => driver.GetFormat((1L << 32) + Camera.State, Camera.Scratch));
        Assert.Throws<InvalidOperationException>(() => driver.GetFormat(0, Camera.Scratch));
        Assert.Throws<InvalidOperationException>(() => driver.GetFormat(Camera.State, end - 47));
        Assert.Throws<InvalidOperationException>(() => driver.TryFormat(Camera.State, -8));
        Assert.Throws<InvalidOperationException>(() => driver.EnumFormat(Camera.State, 0, end - 3));
        Assert.Throws<InvalidOperationException>(() => driver.FrameSize(Camera.State, (int)Yuyv, 0, end - 7));
        Assert.Throws<InvalidOperationException>(() => driver.Parm(Camera.State, end - 23, 0, 0));
        Assert.Throws<InvalidOperationException>(() => driver.Frame(Camera.State, end - 63, 0, 0, 0, 0, 0, Camera.Ids));
        driver.GetFormat(Camera.State, end - 48);
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.GetFormat(Camera.State, Camera.Scratch));
    }
}
