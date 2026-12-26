// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;

namespace Rulidot.Kernel.Modules.Fb;

/// <summary>
/// The driver's words in Linux memory (struct rf_state of rulidot_fb.c), which a snapshot keeps
/// and a restored driver reads again. Linux serializes changes with the framebuffer's lock.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FbState
{
    /// <summary>The address of the buffer, or zero while no file is open.</summary>
    public ulong Pixels;
    /// <summary>The buffer's allocation in bytes, a whole number of pages.</summary>
    public ulong Size;
    public uint Width, Height;
    /// <summary>The picture on the host in millimetres, or zero when the host does not know.</summary>
    public uint MmWidth, MmHeight;
    /// <summary>Open files.</summary>
    public uint Users;
    /// <summary>Not zero while one of the open files is a program's.</summary>
    public uint Claimed;
    /// <summary>The largest block of contiguous pages Linux gives out.</summary>
    public uint MaxBytes;
    public uint PageShift;
}

/// <summary>struct fb_bitfield of linux/fb.h.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FbBitfield(uint offset, uint length)
{
    public uint Offset = offset, Length = length, MsbRight;
}

/// <summary>struct fb_var_screeninfo of linux/fb.h: 160 bytes of the user ABI.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FbVar
{
    public uint Xres, Yres, XresVirtual, YresVirtual, Xoffset, Yoffset;
    public uint BitsPerPixel, Grayscale;
    public FbBitfield Red, Green, Blue, Transp;
    public uint Nonstd, Activate;
    /// <summary>The picture's size in millimetres, from which programs derive a DPI.</summary>
    public uint Height, Width;
    public uint AccelFlags;
    public uint Pixclock, LeftMargin, RightMargin, UpperMargin, LowerMargin, HsyncLen, VsyncLen;
    public uint Sync, Vmode, Rotate, Colorspace;
    private fixed uint _reserved[4];
}
