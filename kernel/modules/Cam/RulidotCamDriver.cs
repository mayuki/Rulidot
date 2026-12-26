// SPDX-License-Identifier: GPL-2.0-only
// V4L2 capture driver based on unkernel drivers/media/platform/kwcam.c, Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_cam=Rulidot.Kernel.Modules.Cam.CamProvider")]

namespace Rulidot.Kernel.Modules.Cam;

public static class CamProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_cam";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotCamDriver Open() => new();

    // The linker checks the same delegate signatures the driver uses at runtime.
    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's camera, a V4L2 capture device. Linux keeps the device, its buffers, the timer and
/// the driver's record, so a restored driver runs without Init. Only CPU 0 has the host's camera.
/// It starts and stops the stream and fills the frames. Any CPU negotiates formats.
/// </summary>
public sealed class RulidotCamDriver
{
    private const int ENOENT = 2, ENOMEM = 12, EBUSY = 16, ENODEV = 19, EINVAL = 22, ENOBUFS = 105;

    // V4L2 UAPI values. rulidot_cam.c checks them against the kernel's headers at build time.
    internal const uint Yuv420 = 0x32315559, Nv12 = 0x3231564e, Yuyv = 0x56595559, H264 = 0x34363248;
    private const uint FieldNone = 1, ColorspaceSrgb = 8, YcbcrEnc601 = 1, QuantizationLimited = 2, XferFuncSrgb = 2;
    private const uint CapTimePerFrame = 0x1000;
    private const int BufferKeyFrame = 0x8, BufferPFrame = 0x10;

    // The host's answer to Init has a bit per compressed format it encodes.
    internal const uint HostH264 = 1;
    // Chunk record: flags and age out, bitrate, GOP size and request in.
    private const int ChunkFlags = 0, ChunkAge = 1, ChunkBitrate = 2, ChunkGop = 3, ChunkRequest = 4, ChunkWords = 8;
    private const int ChunkKey = 1, RequestKey = 1;

    // A compressed stream ticks four times a frame interval and takes up to eight chunks a tick.
    private const ulong ChunkTicks = 4, ChunkTickMinNs = 4_000_000;
    private const int ChunksPerTick = 8;
    private const uint AgeMaxUs = 10_000_000;

    // As uvcvideo. GStreamer's v4l2src into a VA encoder holds 17 or more buffers.
    private const int MaxBuffers = 32, MinBuffers = 2;
    private const int ControlBitrate = 0, ControlGop = 1, ControlKeyFrame = 2;
    private const int BitrateMin = 50_000, BitrateMax = 20_000_000, BitrateDefault = 1_000_000, GopMax = 1000, GopDefault = 30;
    private const int StageSetup = 1, StageControls = 2;
    private const int IdSize = 16;

    // In VIDIOC_ENUM_FMT order. The first is the default and replaces an unknown format.
    private static ReadOnlySpan<uint> Formats => [Yuv420, Nv12, Yuyv, H264];
    private static ReadOnlySpan<uint> Widths => [320, 640, 1280];
    private static ReadOnlySpan<uint> Heights => [240, 480, 720];
    private static ReadOnlySpan<uint> Rates => [30, 25, 20, 15, 10, 5];

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private CamHost? _host;
    // Whether this host binding knows of the running stream. A restored host does not.
    private bool _told;
    private Linux Api => _linux ??= new Linux(new LinuxExports(CamProvider.ImportModule, _exports!, null));
    private CamHost Host => _host ?? throw new InvalidOperationException("Camera services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<long, int, int>(Init),
        [nameof(EnumFormat)] = new Func<long, int, long, int>(EnumFormat),
        [nameof(TryFormat)] = new Func<long, long, int>(TryFormat),
        [nameof(SetFormat)] = new Func<long, long, int, int>(SetFormat),
        [nameof(GetFormat)] = new Action<long, long>(GetFormat),
        [nameof(FrameSize)] = new Func<long, int, int, long, int>(FrameSize),
        [nameof(FrameInterval)] = new Func<long, int, int, int, int, long, int>(FrameInterval),
        [nameof(Parm)] = new Func<long, long, int, int, int>(Parm),
        [nameof(Buffers)] = new Func<long, int, long, int, int, int>(Buffers),
        [nameof(Prepare)] = new Func<long, long, int>(Prepare),
        [nameof(Stream)] = new Action<long, int>(Stream),
        [nameof(Tick)] = new Func<long, long>(Tick),
        [nameof(Control)] = new Func<long, int, int, int>(Control),
        [nameof(Frame)] = new Func<long, long, int, int, int, int, int, long, int>(Frame),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => (_host, _told) = (new CamHost(resolve), false);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        _told = false;
        Attach(0, 0);
    }

    private unsafe Span<byte> Buffer(long address, int length)
    {
        if (_memory == 0 || address <= 0 || length < 0 || (ulong)address > _size || _size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Camera buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    private ref T At<T>(long address) where T : unmanaged =>
        ref MemoryMarshal.AsRef<T>(Buffer(address, Unsafe.SizeOf<T>()));

    private static bool Compressed(uint fourcc) => fourcc == H264;
    private static bool Offers(uint host, uint fourcc) => Formats.Contains(fourcc) && (!Compressed(fourcc) || (host & HostH264) != 0);
    private static uint BytesPerLine(uint fourcc, uint width) => Compressed(fourcc) ? 0 : fourcc == Yuyv ? width * 2 : width;

    // A compressed buffer holds at most what the frame is as NV12. A larger chunk never reaches the guest.
    private static uint SizeImage(uint fourcc, uint width, uint height) =>
        fourcc == Yuyv ? width * height * 2 : width * height * 3 / 2;

    private static int SizeImage(in CamState s) => (int)SizeImage(s.PixelFormat, s.Width, s.Height);

    // What webcams report (uvcvideo): sRGB primaries and transfer, BT.601 limited range.
    private static void Fill(ref PixFormat p, uint fourcc, uint width, uint height) => p = new PixFormat
    {
        Width = width,
        Height = height,
        PixelFormat = fourcc,
        Field = FieldNone,
        BytesPerLine = BytesPerLine(fourcc, width),
        SizeImage = SizeImage(fourcc, width, height),
        Colorspace = ColorspaceSrgb,
        YcbcrEnc = YcbcrEnc601,
        Quantization = QuantizationLimited,
        XferFunc = XferFuncSrgb,
    };

    // v4l2_find_nearest_size(): the smallest sum of differences, a later size winning a tie.
    private static int NearestSize(uint width, uint height)
    {
        uint best = uint.MaxValue;
        int index = 0;
        for (int i = 0; i < Widths.Length; i++)
        {
            uint error = unchecked(Distance(Widths[i], width) + Distance(Heights[i], height));
            if (error > best) continue;
            (best, index) = (error, i);
            if (error == 0) break;
        }
        return index;

        static uint Distance(uint a, uint b)
        {
            int d = unchecked((int)(a - b));
            return unchecked((uint)(d < 0 ? -d : d));
        }
    }

    private static void Negotiate(uint host, ref PixFormat p)
    {
        uint fourcc = Offers(host, p.PixelFormat) ? p.PixelFormat : Formats[0];
        int size = NearestSize(p.Width, p.Height);
        Fill(ref p, fourcc, Widths[size], Heights[size]);
    }

    public int Init(long state, int size)
    {
        int offered = Host.Init();
        if (offered < 0) return -ENODEV;
        if (size < Unsafe.SizeOf<CamState>()) return -EINVAL;
        ref CamState s = ref At<CamState>(state);
        s = new CamState { Host = (uint)offered & HostH264, PixelFormat = Formats[0], Width = 640, Height = 480, Fps = Rates[0] };
        bool h264 = (s.Host & HostH264) != 0;
        var api = Api;
        long identity = api.Allocate();
        if (identity == 0) return -ENOMEM;
        int stage = 0;
        bool published = false;
        try
        {
            // Sizes of struct rc_identity: the driver and platform device, card, bus, node name, log line.
            Write(Buffer(identity, 16), "rulidot-cam");
            Write(Buffer(identity + 16, 32), "Rulidot host camera");
            Write(Buffer(identity + 48, 32), "platform:rulidot-cam");
            Write(Buffer(identity + 80, 32), "rulidot-cam");
            Write(Buffer(identity + 112, 96), $"YUV420, NV12, YUYV{(h264 ? " and H.264 (the host's encoder)" : "")} up to 1280x720 at 30 fps");
            int error = api.Setup(MinBuffers);
            if (error != 0) return error;
            stage |= StageSetup;
            if (h264)
            {
                // Linux applies the defaults through Control before a program can set them.
                s.Internal = 1;
                error = api.Controls(BitrateMin, BitrateMax, BitrateDefault, GopMax, GopDefault);
                s.Internal = 0;
                if (error != 0) return error;
                stage |= StageControls;
                FollowFormat(ref s, api);
            }
            error = api.Publish();
            published = error == 0;
            return error;
        }
        finally
        {
            if (!published) api.Release(stage);
        }

        static void Write(Span<byte> field, string value) => field[Encoding.UTF8.GetBytes(value, field[..^1])] = 0;
    }

    public int EnumFormat(long state, int index, long fourcc)
    {
        uint host = At<CamState>(state).Host;
        foreach (uint format in Formats)
        {
            if (!Offers(host, format) || index-- != 0) continue;
            At<uint>(fourcc) = format;
            return 0;
        }
        return -EINVAL;
    }

    public int TryFormat(long state, long pix)
    {
        Negotiate(At<CamState>(state).Host, ref At<PixFormat>(pix));
        return 0;
    }

    public int SetFormat(long state, long pix, int busy)
    {
        ref CamState s = ref At<CamState>(state);
        ref PixFormat p = ref At<PixFormat>(pix);
        Negotiate(s.Host, ref p);
        if (busy != 0) return -EBUSY;
        (s.PixelFormat, s.Width, s.Height) = (p.PixelFormat, p.Width, p.Height);
        FollowFormat(ref s, Api);
        return 0;
    }

    public void GetFormat(long state, long pix)
    {
        ref CamState s = ref At<CamState>(state);
        Fill(ref At<PixFormat>(pix), s.PixelFormat, s.Width, s.Height);
    }

    public int FrameSize(long state, int fourcc, int index, long size)
    {
        if (!Offers(At<CamState>(state).Host, (uint)fourcc) || (uint)index >= (uint)Widths.Length) return -EINVAL;
        var discrete = MemoryMarshal.Cast<byte, uint>(Buffer(size, 8));
        (discrete[0], discrete[1]) = (Widths[index], Heights[index]);
        return 0;
    }

    public int FrameInterval(long state, int fourcc, int width, int height, int index, long interval)
    {
        if (!Offers(At<CamState>(state).Host, (uint)fourcc) || (uint)index >= (uint)Rates.Length) return -EINVAL;
        int size = Widths.IndexOf((uint)width);
        if (size < 0 || Heights[size] != (uint)height) return -EINVAL;
        var discrete = MemoryMarshal.Cast<byte, uint>(Buffer(interval, 8));
        (discrete[0], discrete[1]) = (1, Rates[index]);
        return 0;
    }

    public int Parm(long state, long parm, int set, int streaming)
    {
        ref CamState s = ref At<CamState>(state);
        ref CaptureParm p = ref At<CaptureParm>(parm);
        if (set != 0)
        {
            // The offered rate nearest to the request, in thousandths of a frame. 0/0 asks for the fastest.
            uint best = Rates[0];
            if (p.Numerator != 0 && p.Denominator != 0)
            {
                long want = (long)((ulong)p.Denominator * 1000 / p.Numerator);
                foreach (uint rate in Rates[1..])
                    if (Math.Abs(rate * 1000L - want) < Math.Abs(best * 1000L - want)) best = rate;
            }
            if (streaming != 0 && best != s.Fps) return -EBUSY;
            s.Fps = best;
            FollowFormat(ref s, Api);
        }
        (p.Capability, p.Numerator, p.Denominator, p.ReadBuffers) = (CapTimePerFrame, 1, s.Fps, MinBuffers);
        return 0;
    }

    // Until a program sets them, the bitrate is about 0.1 bit a pixel and a key frame comes every second.
    private static void FollowFormat(ref CamState s, Linux api)
    {
        if ((s.Host & HostH264) == 0) return;
        ulong bitrate = (ulong)s.Width * s.Height * s.Fps / 10;
        s.Internal = 1;
        if ((s.Manual & (1u << ControlBitrate)) == 0) api.SetControl(ControlBitrate, (int)Math.Clamp(bitrate, BitrateMin, BitrateMax));
        if ((s.Manual & (1u << ControlGop)) == 0) api.SetControl(ControlGop, (int)s.Fps);
        s.Internal = 0;
        api.Activate(Compressed(s.PixelFormat) ? 1 : 0);
    }

    public int Control(long state, int index, int value)
    {
        ref CamState s = ref At<CamState>(state);
        switch (index)
        {
            case ControlBitrate:
                s.Bitrate = (uint)value;
                break;
            case ControlGop:
                s.Gop = (uint)value;
                break;
            case ControlKeyFrame:
                Volatile.Write(ref s.WantKey, 1);
                return 0;
            default:
                return -EINVAL;
        }
        if (s.Internal == 0) s.Manual |= 1u << index;
        return 0;
    }

    // vb2 queue_setup: REQBUFS takes the frame's size, CREATE_BUFS brings its own.
    public int Buffers(long state, int have, long count, int planes, int size)
    {
        if (have >= MaxBuffers) return -ENOBUFS;
        ref uint buffers = ref At<uint>(count);
        buffers = Math.Min(buffers, (uint)(MaxBuffers - have));
        int image = SizeImage(At<CamState>(state));
        return planes != 0 && (uint)size < (uint)image ? -EINVAL : image;
    }

    public int Prepare(long state, long size)
    {
        int image = SizeImage(At<CamState>(state));
        return (ulong)size < (ulong)image ? -EINVAL : image;
    }

    // STREAMON and STREAMOFF, on CPU 0. The timer has stopped when a stop returns.
    public void Stream(long state, int on)
    {
        ref CamState s = ref At<CamState>(state);
        var api = Api;
        var host = Host;
        if (on != 0)
        {
            ulong interval = 1_000_000_000UL / s.Fps;
            s.Sequence = 0;
            s.TickNs = interval;
            if (Compressed(s.PixelFormat))
            {
                s.TickNs = Math.Max(interval / ChunkTicks, ChunkTickMinNs);
                s.LastTimestamp = 0;
                Volatile.Write(ref s.WantKey, 0);
            }
            s.Streaming = 1;
            Tell(s, host);
            api.TimerStart((long)s.TickNs);
        }
        else
        {
            s.Streaming = 0;
            api.TimerCancel();
            host.Stream(0, 0, 0, 0, 0, 0, 0);
            _told = false;
        }
    }

    private void Tell(in CamState s, CamHost host)
    {
        host.Stream((int)s.PixelFormat, (int)s.Width, (int)s.Height, 1, (int)s.Fps, (int)s.Bitrate, (int)s.Gop);
        _told = true;
    }

    /// <summary>The timer on CPU 0. Returns the nanoseconds to the next tick, or zero to stop.</summary>
    public long Tick(long state)
    {
        ref CamState s = ref At<CamState>(state);
        if (s.Streaming == 0) return 0;
        var api = Api;
        var host = Host;
        // A restored kernel keeps streaming. Its new host has not seen the start.
        if (!_told) Tell(s, host);
        if (Compressed(s.PixelFormat))
        {
            Chunks(ref s, api, host);
            return (long)s.TickNs;
        }
        // A tick without a queued buffer drops its frame. The sequence number still counts it.
        uint sequence = s.Sequence++;
        long buffer = api.Take();
        if (buffer == 0)
        {
            s.Dropped++;
            return (long)s.TickNs;
        }
        int size = SizeImage(s);
        var pixels = Buffer(api.Data(buffer), size);
        var id = Buffer(api.Id(buffer), IdSize);
        id.Clear();
        if (host.Frame(pixels, id) != size)
        {
            Black(s, pixels);
            id.Clear();
            s.Black++;
        }
        s.Frames++;
        api.Done(buffer, size, api.Now(), (int)sequence, 0);
        return (long)s.TickNs;
    }

    // Y 16, Cb and Cr 128.
    private static void Black(in CamState s, Span<byte> pixels)
    {
        int luma = (int)(s.Width * s.Height);
        if (s.PixelFormat == Yuyv)
        {
            MemoryMarshal.Cast<byte, uint>(pixels).Fill(BitConverter.IsLittleEndian ? 0x80108010 : 0x10801080);
            return;
        }
        pixels[..luma].Fill(16);
        pixels[luma..].Fill(128);
    }

    // The host's next chunks go into the oldest queued buffers, in order and each once. A buffer
    // the host has nothing for stays queued. Nothing is duplicated or filled in.
    private void Chunks(ref CamState s, Linux api, CamHost host)
    {
        int size = SizeImage(s);
        Span<int> chunk = stackalloc int[ChunkWords];
        for (int n = 0; n < ChunksPerTick; n++)
        {
            long buffer = api.Take();
            if (buffer == 0) return;
            chunk.Clear();
            chunk[ChunkBitrate] = (int)s.Bitrate;
            chunk[ChunkGop] = (int)s.Gop;
            chunk[ChunkRequest] = Interlocked.Exchange(ref s.WantKey, 0) != 0 ? RequestKey : 0;
            Buffer(api.Id(buffer), IdSize).Clear(); // A compressed stream has no frame ids.
            int got = host.Chunk(Buffer(api.Data(buffer), size), chunk);
            if (got <= 0 || got > size)
            {
                api.Requeue(buffer);
                return;
            }
            // The capture time, at most ten seconds back and always increasing.
            ulong now = (ulong)api.Now();
            ulong age = Math.Min((uint)chunk[ChunkAge], AgeMaxUs) * 1000UL;
            ulong timestamp = now > age ? now - age : 0;
            if (timestamp <= s.LastTimestamp) timestamp = s.LastTimestamp + 1000;
            s.LastTimestamp = timestamp;
            s.Frames++;
            api.Done(buffer, got, (long)timestamp, (int)s.Sequence++, (chunk[ChunkFlags] & ChunkKey) != 0 ? BufferKeyFrame : BufferPFrame);
        }
    }

    // KWCAM_IOC_FRAME: Linux found the buffer of a dma-buf. A compressed buffer holds no frame the host keeps.
    public unsafe int Frame(long state, long frame, int index, int dequeued, int writable, int sequence, int bytes, long id)
    {
        ref CamState s = ref At<CamState>(state);
        if (Compressed(s.PixelFormat)) return -ENOENT;
        var source = Buffer(id, IdSize);
        ref FrameInfo info = ref At<FrameInfo>(frame);
        info = new FrameInfo
        {
            Fd = -1,
            Index = (uint)index,
            Flags = (dequeued != 0 ? FrameInfo.Dequeued : 0) | (writable != 0 ? FrameInfo.Writable : 0),
            Sequence = (uint)sequence,
            PixelFormat = s.PixelFormat,
            Width = s.Width,
            Height = s.Height,
            BytesPerLine = BytesPerLine(s.PixelFormat, s.Width),
            BytesUsed = (uint)bytes,
        };
        fixed (byte* destination = info.Id) source.CopyTo(new Span<byte>(destination, IdSize));
        return 0;
    }
}
