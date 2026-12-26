// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;

namespace Rulidot.Kernel.Modules.Cam;

/// <summary>
/// The driver's record. Linux reserves it and keeps it through a snapshot, every CPU's driver
/// works on the same one, and rulidot_cam.c never reads it. Zero is the state before Init.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CamState
{
    public uint Host;                   // the compressed formats the host encodes
    public uint PixelFormat, Width, Height, Fps;
    public uint Streaming, Sequence;
    public uint Bitrate, Gop;           // the controls' values
    public uint Manual;                 // controls a program has set, which no longer follow the format
    public uint Internal;               // the driver itself is setting a control
    public uint WantKey;                // a key frame was asked for, until a tick tells the host
    public ulong TickNs, LastTimestamp;
    public ulong Frames, Black, Dropped;
}

/// <summary>struct v4l2_pix_format.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PixFormat
{
    public uint Width, Height, PixelFormat, Field, BytesPerLine, SizeImage, Colorspace, Priv, Flags, YcbcrEnc, Quantization, XferFunc;
}

/// <summary>The fields of struct v4l2_captureparm before its reserved words.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CaptureParm
{
    public uint Capability, CaptureMode, Numerator, Denominator, ExtendedMode, ReadBuffers;
}

/// <summary>struct kwcam_frame of uapi/linux/kwcam.h, the answer to KWCAM_IOC_FRAME.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FrameInfo
{
    public const uint Dequeued = 1, Writable = 2;
    public int Fd;
    public uint Index, Flags, Sequence, PixelFormat, Width, Height, BytesPerLine, BytesUsed;
    public fixed uint Reserved[3];
    public fixed byte Id[16];
}
