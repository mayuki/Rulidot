namespace Rulidot.Devices;

/// <summary>The formats of the guest's camera. The values are V4L2's fourcc codes.</summary>
public enum CameraPixelFormat : uint
{
    /// <summary>Planar 4:2:0 (I420): the Y plane, then Cb and Cr planes of half the width and height.</summary>
    Yuv420 = 0x32315559,
    /// <summary>The Y plane, then one plane of interleaved Cb and Cr at half the height.</summary>
    Nv12 = 0x3231564e,
    /// <summary>Packed 4:2:2: Y0, Cb, Y1, Cr for every two pixels.</summary>
    Yuyv = 0x56595559,
    /// <summary>An H.264 Annex B stream. The guest is offered it only by an <see cref="ICameraEncoder"/>.</summary>
    H264 = 0x34363248,
}

/// <summary>
/// The stream a guest program asked for: one of 320x240, 640x480 and 1280x720 at 30, 25, 20, 15, 10 or 5 frames
/// a second. Raw frames are BT.601 limited range (Y 16 to 235, Cb and Cr 16 to 240) without padding between rows.
/// </summary>
public readonly record struct CameraFormat(CameraPixelFormat PixelFormat, int Width, int Height, int FramesPerSecond)
{
    /// <summary>The source encodes the stream and the guest copies it.</summary>
    public bool IsCompressed => PixelFormat is CameraPixelFormat.H264;

    /// <summary>The bytes of one raw frame. For a compressed stream, the guest's buffer size and so the largest chunk.</summary>
    public int FrameBytes => PixelFormat is CameraPixelFormat.Yuyv ? Width * Height * 2 : Width * Height * 3 / 2;

    /// <summary>Compressed only: the bits a second the guest's bitrate control asks for.</summary>
    public int BitRate { get; init; }

    /// <summary>Compressed only: the frames from one key frame to the next, as the guest's GOP size control says.</summary>
    public int KeyFrameInterval { get; init; }

    public override string ToString() => $"{PixelFormat} {Width}x{Height} at {FramesPerSecond} fps";
}

/// <summary>
/// Where the frames of the guest's camera come from (<c>/dev/video0</c>). Both methods are called on the kernel's
/// thread (CPU 0) with the guest stopped until they return. Do not block, open a device or wait for a frame there.
/// Capture on a thread of the source's own and hand over the latest frame.
/// </summary>
public interface ICameraSource
{
    /// <summary>
    /// A guest program started streaming with <paramref name="format"/>, or stopped (null). A source that holds
    /// a device opens it at the first and lets it go at the second. Nothing is called before the first start.
    /// </summary>
    void OnStream(CameraFormat? format) { }

    /// <summary>
    /// Write the current frame, <see cref="CameraFormat.FrameBytes"/> bytes in the stream's format and size, over
    /// the guest's buffer, which is valid during the call only. Called once per frame interval. Return false when
    /// there is no frame yet, and the guest gets a black one, so its programs never wait for the host.
    /// </summary>
    bool ReadFrame(Span<byte> destination, CameraFormat format);
}

/// <summary>
/// A camera source that also encodes H.264, as a UVC camera with its own encoder does. The guest is then offered
/// <see cref="CameraPixelFormat.H264"/> beside the raw formats and copies the stream.
/// </summary>
public interface ICameraEncoder : ICameraSource
{
    /// <summary>
    /// Write the next chunk of the stream over the guest's buffer and return its size, or 0 when none waits. The
    /// guest gets the chunks in order, each once, and nothing in place of a missing one. A chunk is one Annex B
    /// access unit without B-frames. The first one, and the next after <paramref name="keyFrameRequested"/>, is a
    /// key frame with its SPS and PPS. A chunk larger than <paramref name="destination"/> cannot be delivered:
    /// drop it and those after it up to the next key frame. <paramref name="format"/> carries the current values
    /// of the guest's controls. Called four times a frame interval, up to eight times in a row while chunks wait.
    /// </summary>
    int ReadChunk(Span<byte> destination, CameraFormat format, bool keyFrameRequested, out CameraChunk chunk);
}

/// <summary>What an <see cref="ICameraEncoder"/> says of a chunk.</summary>
/// <param name="KeyFrame">The chunk is a key frame (IDR, with SPS and PPS).</param>
/// <param name="Age">How long ago its frame was captured. The guest's timestamp goes back by it, up to 10 s.</param>
public readonly record struct CameraChunk(bool KeyFrame, TimeSpan Age);

/// <summary>What the camera did so far.</summary>
/// <param name="Starts">Streams started.</param>
/// <param name="Stops">Streams stopped.</param>
/// <param name="Frames">Raw frames the source gave.</param>
/// <param name="BlackFrames">Frames the guest got black because the source had none.</param>
/// <param name="Chunks">Chunks of compressed streams the source gave.</param>
public readonly record struct CameraStatistics(long Starts, long Stops, long Frames, long BlackFrames, long Chunks);
