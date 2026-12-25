// Based on unkernel's kwcam host implementation in js/core/camera.ts (MIT, Copyright 2026 Pooya Parsa).
using Rulidot.Host;

namespace Rulidot.Devices;

/// <summary>
/// The host's end of the guest's camera: the services of the rulidot-cam driver (kernel/modules/Cam), which run on
/// CPU 0's kernel thread. The driver's timer asks for a frame per interval of the stream. Nothing a source throws
/// reaches the kernel. A machine without a source still answers a restored kernel that has the device: no frames.
/// </summary>
public sealed class CameraDevice
{
    private const string Module = "rulidot_cam";
    private const int ENODEV = 19;
    // Init's answer: a bit for each compressed format the source encodes
    private const int InitH264 = 1;
    // The chunk record of the driver: flags and age (microseconds) out, the controls and requests in
    private const int ChunkFlags = 0, ChunkAge = 1, ChunkBitRate = 2, ChunkKeyInterval = 3, ChunkRequest = 4;
    private const int ChunkKey = 1, RequestKey = 1;

    private readonly ICameraSource? _source;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _logged = [];
    // The running stream: changed on the kernel's thread (under _gate, for readers on other threads)
    private CameraFormat? _format;
    private long _starts, _stops, _frames, _blackFrames, _chunks;
    // The kernel's device has H.264: what Init answered when it booted, kept through snapshots
    private volatile bool _h264;

    internal CameraDevice(ICameraSource? source, Action<string> log)
    {
        _source = source;
        _log = log;
    }

    internal void RegisterServices(KernelHostServices services) => services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<int>(Init),
        nameof(Stream) => new Action<int, int, int, int, int, int, int>(Stream),
        nameof(Frame) => new Func<Span<byte>, Span<byte>, int>(Frame),
        nameof(Chunk) => new Func<Span<byte>, Span<int>, int>(Chunk),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    /// <summary>The stream a guest program runs, or null when none does.</summary>
    public CameraFormat? Format
    {
        get { lock (_gate) return _format; }
    }

    /// <summary>
    /// The guest is offered H.264 beside the raw formats: the source was an <see cref="ICameraEncoder"/> when the
    /// kernel booted and found the camera.
    /// </summary>
    public bool OffersH264 => _h264;

    /// <summary>The device for a snapshot, or null without a source: the kernel has no camera then.</summary>
    internal CameraSnapshot? SaveState() => _source is null ? null : new CameraSnapshot(_h264);

    /// <summary>
    /// Continue a restored kernel's device. A stream that ran when the snapshot was taken is not here: the driver
    /// tells of it with the first frame it asks for.
    /// </summary>
    internal void RestoreState(CameraSnapshot? snapshot) => _h264 = snapshot is { H264: true };

    /// <summary>What the camera did so far.</summary>
    public CameraStatistics Statistics
    {
        get { lock (_gate) return new CameraStatistics(_starts, _stops, _frames, _blackFrames, _chunks); }
    }

    private void LogOnce(string what, Exception e)
    {
        lock (_gate)
        {
            if (!_logged.Add(what)) return;
        }
        _log($"[host] camera: {what} failed: {e.Message}");
    }

    private void Notify(CameraFormat? format)
    {
        try
        {
            _source?.OnStream(format);
        }
        catch (Exception e)
        {
            LogOnce(nameof(ICameraSource.OnStream), e);
        }
    }

    /// <summary>The kernel exited: a stream still running stops at the source.</summary>
    internal void Close()
    {
        lock (_gate)
        {
            if (_format is null) return;
            _format = null;
            _stops++;
        }
        Notify(null);
    }

    internal int Init()
    {
        if (_source is null) return -ENODEV;
        _h264 = _source is ICameraEncoder;
        return _h264 ? InitH264 : 0;
    }

    // STREAMON with the negotiated format and a frame every numerator/denominator seconds, or (format 0) the stop
    internal void Stream(int fourcc, int width, int height, int numerator, int denominator, int bitRate, int keyInterval)
    {
        // (the controls are a compressed stream's: a raw one's format is the same whatever they are)
        bool compressed = (CameraPixelFormat)(uint)fourcc is CameraPixelFormat.H264;
        CameraFormat? format = fourcc == 0 || numerator <= 0 ? null
            : new CameraFormat((CameraPixelFormat)(uint)fourcc, width, height, denominator / numerator)
            {
                BitRate = compressed ? bitRate : 0,
                KeyFrameInterval = compressed ? keyInterval : 0,
            };
        lock (_gate)
        {
            // (a stop without a start: a restored kernel's, whose stream this host never saw)
            if (format is null && _format is null) return;
            _format = format;
            if (format is null) _stops++;
            else _starts++;
        }
        Notify(format);
    }

    // The current frame into the guest's buffer, with the id the host keeps it under (none here): the buffer's
    // length, or 0 without a frame, and the driver then makes it a black one
    internal int Frame(Span<byte> pixels, Span<byte> id)
    {
        bool read = false;
        if (_format is { IsCompressed: false } format && _source is { } source && pixels.Length == format.FrameBytes)
        {
            try
            {
                read = source.ReadFrame(pixels, format);
            }
            catch (Exception e)
            {
                LogOnce(nameof(ICameraSource.ReadFrame), e);
            }
        }
        lock (_gate)
        {
            if (read) _frames++;
            else _blackFrames++;
        }
        return read ? pixels.Length : 0;
    }

    // The next chunk of a compressed stream: its size, or 0 for none yet. A request counts even then
    internal int Chunk(Span<byte> buffer, Span<int> chunk)
    {
        if (_format is not { IsCompressed: true } format || _source is not ICameraEncoder encoder) return 0;
        if (format.BitRate != chunk[ChunkBitRate] || format.KeyFrameInterval != chunk[ChunkKeyInterval])
        {
            format = format with { BitRate = chunk[ChunkBitRate], KeyFrameInterval = chunk[ChunkKeyInterval] };
            lock (_gate) _format = format;
        }
        int size;
        CameraChunk made;
        try
        {
            size = encoder.ReadChunk(buffer, format, (chunk[ChunkRequest] & RequestKey) != 0, out made);
        }
        catch (Exception e)
        {
            LogOnce(nameof(ICameraEncoder.ReadChunk), e);
            return 0;
        }
        if (size <= 0 || size > buffer.Length) return 0;
        chunk[ChunkFlags] = made.KeyFrame ? ChunkKey : 0;
        chunk[ChunkAge] = (int)Math.Clamp(made.Age.TotalMicroseconds, 0, int.MaxValue);
        lock (_gate) _chunks++;
        return size;
    }
}
