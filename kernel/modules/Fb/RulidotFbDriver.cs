// SPDX-License-Identifier: GPL-2.0-only
// Framebuffer driver based on unkernel drivers/video/fbdev/kwfb.c, Copyright (C) 2026 Pooya Parsa <pooya@pi0.io>.
[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_fb=Rulidot.Kernel.Modules.Fb.FbProvider")]

namespace Rulidot.Kernel.Modules.Fb;

public static class FbProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_fb";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotFbDriver Open() => new();

    // The linker checks the same delegate signatures the driver uses at runtime.
    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// /dev/fb0: 32 bpp XRGB8888 pixels in one contiguous buffer that the host reads in place.
/// The buffer exists only while the device is open. The first open asks the host for a size,
/// and one program has the display at a time. One driver instance per kernel CPU. The state
/// lives in Linux memory, so a restored driver continues without Init.
/// </summary>
/// <remarks>
/// Linux calls Open, Release and SetPar on CPU 0, where the host answers. CheckVar and Mmap
/// run on the caller's CPU and need only Linux.
/// </remarks>
public sealed class RulidotFbDriver
{
    private const int Eio = 5, Enomem = 12, Ebusy = 16, Enodev = 19, Einval = 22;
    internal const uint DefaultWidth = 640, DefaultHeight = 480, MinSide = 64, MaxSide = 4096;
    /// <summary>DRM_FORMAT_XRGB8888, the fourcc XR24: little-endian B, G, R, X.</summary>
    internal const int Xrgb8888 = 0x34325258;

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private FbHost? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(FbProvider.ImportModule, _exports!, null));

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<long, int>(Init),
        [nameof(Open)] = new Func<long, int, int>(Open),
        [nameof(Release)] = new Func<long, int, int>(Release),
        [nameof(CheckVar)] = new Func<long, long, int>(CheckVar),
        [nameof(SetPar)] = new Func<long, int>(SetPar),
        [nameof(Mmap)] = new Func<long, long, long, long, int>(Mmap),
        [nameof(Restored)] = new Action<long>(Restored),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new FbHost(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe ref T At<T>(long address) where T : unmanaged
    {
        if (_memory == 0 || address <= 0 || (ulong)address > _size || _size - (ulong)address < (uint)sizeof(T))
            throw new InvalidOperationException("Framebuffer state outside kernel memory");
        return ref *(T*)((byte*)_memory + address);
    }

    /// <summary>Register the device when the machine has a display. Otherwise Linux gets -ENODEV and no device.</summary>
    public int Init(long state)
    {
        if (_host is not { } host || host.Init() < 0) return -Enodev;
        bool created = false, registered = false;
        try
        {
            ref FbState s = ref At<FbState>(state);
            var api = Api;
            int error = api.Create();
            if (error != 0) return error;
            created = true;
            // Until the first open the device has the default mode and no memory.
            (s.Width, s.Height) = (DefaultWidth, DefaultHeight);
            api.Install(0, (int)(DefaultWidth * DefaultHeight * 4), (int)(DefaultWidth * 4));
            ref FbVar var = ref At<FbVar>(api.Var());
            SetVar(ref var, in s, DefaultWidth, DefaultHeight);
            var.Activate = 0; // FB_ACTIVATE_NOW
            error = api.Register();
            registered = error == 0;
            return error;
        }
        catch (Exception)
        {
            return -Eio; // No managed exception may unwind through Linux.
        }
        finally
        {
            if (created && !registered) Api.Destroy();
        }
    }

    /// <summary>
    /// The first open allocates the pixels at the size the host wants. A second program gets
    /// -EBUSY while another has the device open, so two never draw over each other. The claim
    /// belongs to the open file and lasts through fork and mappings until its release.
    /// </summary>
    public int Open(long state, int user)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            if (user != 0 && s.Claimed != 0) return -Ebusy;
            if (s.Users == 0)
            {
                if (_host is not { } host) return -Enodev;
                var api = Api;
                uint wanted = (uint)host.Mode();
                var (width, height) = wanted != 0
                    ? Fit(wanted >> 16, wanted & 0xffff, s.MaxBytes)
                    : Fit(DefaultWidth, DefaultHeight, s.MaxBytes);
                long pixels;
                ulong size;
                // Without enough contiguous memory, halve the size until the pages are there.
                while ((pixels = Allocate(api, in s, width, height, out size)) == 0)
                {
                    if (width <= MinSide && height <= MinSide) return -Enomem;
                    uint w = Math.Max(width / 2, MinSide), h = Math.Max(height / 2, MinSide);
                    api.Shrunk((int)width, (int)height, (int)w, (int)h);
                    (width, height) = (w, h);
                }
                Install(api, host, ref s, pixels, size, width, height);
            }
            s.Users++;
            if (user != 0) s.Claimed = 1;
            return 0;
        }
        catch (Exception)
        {
            return -Eio;
        }
    }

    /// <summary>The last release tells the host that the pixels are gone, then frees them.</summary>
    public int Release(long state, int user)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            if (user != 0) s.Claimed = 0;
            if (s.Users == 0 || --s.Users != 0) return 0;
            if (_host is { } host) Install(Api, host, ref s, 0, 0, s.Width, s.Height);
            return 0;
        }
        catch (Exception)
        {
            return -Eio;
        }
    }

    /// <summary>
    /// FBIOPUT_VSCREENINFO: adjust the request to a mode that can be set. Another size needs a
    /// new buffer, which only the single open file may ask for, while nothing is mapped and no
    /// read or write of the pixels is under way.
    /// </summary>
    public int CheckVar(long state, long var)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            ref FbVar v = ref At<FbVar>(var);
            var (width, height) = Fit(v.Xres, v.Yres, s.MaxBytes);
            if (width != s.Width || height != s.Height)
            {
                // An mmap that has begun holds the lock and has counted itself after it.
                var api = Api;
                api.LockMm(1);
                int busy = api.Busy();
                api.LockMm(0);
                if (s.Users > 1 || busy != 0) return -Ebusy;
            }
            SetVar(ref v, in s, width, height);
            return 0;
        }
        catch (Exception)
        {
            return -Eio;
        }
    }

    /// <summary>
    /// Switch to the mode CheckVar accepted. Linux maps under the mapping lock alone, and a
    /// read or write counts itself under it and copies under no lock at all. So the check, the
    /// allocation and the switch hold that lock: a racing mmap, read or write either counted
    /// itself first, and the old pixels stay, or uses the new buffer.
    /// </summary>
    public int SetPar(long state)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            var api = Api;
            ref FbVar v = ref At<FbVar>(api.Var());
            uint width = v.Xres, height = v.Yres;
            if (width == s.Width && height == s.Height) return 0;
            if (Fit(width, height, s.MaxBytes) != (width, height)) return -Einval;
            if (_host is not { } host) return -Enodev;
            api.LockMm(1);
            try
            {
                if (api.Busy() != 0) return -Ebusy;
                long pixels = Allocate(api, in s, width, height, out ulong size);
                if (pixels == 0) return -Enomem;
                Install(api, host, ref s, pixels, size, width, height);
                return 0;
            }
            finally
            {
                api.LockMm(0);
            }
        }
        catch (Exception)
        {
            return -Eio;
        }
    }

    /// <summary>Map part of the buffer into a program. Linux counts the mapping until it is gone.</summary>
    public int Mmap(long state, long vma, long pageOffset, long size)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            if (s.Pixels == 0) return -Enodev;
            int shift = (int)s.PageShift;
            if ((ulong)pageOffset >= s.Size >> shift || (ulong)size > s.Size - ((ulong)pageOffset << shift)) return -Einval;
            return Api.Remap(vma, (long)s.Pixels, pageOffset, size);
        }
        catch (Exception)
        {
            return -Eio;
        }
    }

    /// <summary>A snapshot resumed in another host, which is told where the pixels of an open device are.</summary>
    public void Restored(long state)
    {
        try
        {
            ref FbState s = ref At<FbState>(state);
            if (s.Pixels == 0 || _host is not { } host) return;
            Tell(host, ref s);
            SetVar(ref At<FbVar>(Api.Var()), in s, s.Width, s.Height);
        }
        catch (Exception)
        {
            // The device stays as the snapshot had it.
        }
    }

    /// <summary>
    /// Clamp each side to 64..4096 pixels. A size with more pixels than one allocation holds is
    /// divided by the smallest integer that makes it fit, so the host can scale it back sharply.
    /// </summary>
    internal static (uint Width, uint Height) Fit(uint width, uint height, uint maxBytes)
    {
        width = Math.Clamp(width, MinSide, MaxSide);
        height = Math.Clamp(height, MinSide, MaxSide);
        uint divisor = 1;
        while ((ulong)(width / divisor) * (height / divisor) * 4 > maxBytes) divisor++;
        return (Math.Max(width / divisor, MinSide), Math.Max(height / divisor, MinSide));
    }

    private static long Allocate(Linux api, in FbState s, uint width, uint height, out ulong size)
    {
        ulong page = 1UL << (int)s.PageShift;
        size = ((ulong)width * height * 4 + page - 1) & ~(page - 1);
        return api.Alloc((long)size);
    }

    // Switch to a zeroed buffer, or to none, and free the previous one once the host has let go of it.
    private void Install(Linux api, FbHost host, ref FbState s, long pixels, ulong size, uint width, uint height)
    {
        long old = (long)s.Pixels;
        ulong oldSize = s.Size;
        (s.Pixels, s.Size, s.Width, s.Height) = ((ulong)pixels, size, width, height);
        api.Install(pixels, (int)(width * height * 4), (int)(width * 4));
        Tell(host, ref s);
        SetVar(ref At<FbVar>(api.Var()), in s, width, height);
        if (old != 0) api.Free(old, (long)oldSize);
    }

    private static void Tell(FbHost host, ref FbState s)
    {
        uint mm = 0;
        if (s.Pixels != 0) mm = (uint)host.Attach((long)s.Pixels, (int)s.Width, (int)s.Height, (int)(s.Width * 4), Xrgb8888);
        else host.Attach(0, 0, 0, 0, 0);
        (s.MmWidth, s.MmHeight) = (mm >> 16, mm & 0xffff);
    }

    private static void SetVar(ref FbVar v, in FbState s, uint width, uint height)
    {
        v.Xres = v.XresVirtual = width;
        v.Yres = v.YresVirtual = height;
        v.Xoffset = v.Yoffset = 0;
        v.BitsPerPixel = 32;
        v.Grayscale = 0;
        v.Red = new(16, 8);
        v.Green = new(8, 8);
        v.Blue = new(0, 8);
        v.Transp = default;
        v.Nonstd = 0;
        // The physical size is known only for the mode the host shows.
        bool shown = width == s.Width && height == s.Height && s.MmWidth != 0 && s.MmHeight != 0;
        v.Width = shown ? s.MmWidth : uint.MaxValue;
        v.Height = shown ? s.MmHeight : uint.MaxValue;
        v.Vmode = 0; // FB_VMODE_NONINTERLACED
        // Nominal timings for programs that compute a refresh rate from them.
        v.Pixclock = 39721;
        v.LeftMargin = 40;
        v.RightMargin = 24;
        v.UpperMargin = 32;
        v.LowerMargin = 11;
        v.HsyncLen = 96;
        v.VsyncLen = 2;
    }
}
