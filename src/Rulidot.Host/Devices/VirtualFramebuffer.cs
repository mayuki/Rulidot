// Based on unkernel's host display in js/core/display.ts (MIT, Copyright (C) 2026 Pooya Parsa).
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>The display a machine offers as the guest's <c>/dev/fb0</c>.</summary>
public sealed record FramebufferOptions
{
    /// <summary>
    /// The width in pixels a guest program gets when it first opens the device. Zero, the default, with a zero
    /// <see cref="Height"/> gives 640x480. The guest's driver fits the size to its limits: 64 to 4096 pixels per side
    /// and one 4 MiB buffer, so a size of more than 1,048,576 pixels is divided by the smallest integer that fits.
    /// </summary>
    public int Width { get; init; }
    /// <summary>The height in pixels, as <see cref="Width"/>.</summary>
    public int Height { get; init; }
    /// <summary>
    /// Pixels per inch of that size on the host's screen. With it the guest learns the physical size of its picture
    /// (the millimetres of <c>fb_var_screeninfo</c>, from which programs derive a DPI). Zero, the default: unknown.
    /// </summary>
    public double Dpi { get; init; }
}

/// <summary>The layout of the guest's pixels while a program has the framebuffer open.</summary>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Stride">Bytes per row.</param>
/// <param name="Format">A DRM fourcc. The guest's driver uses <see cref="VirtualFramebuffer.Xrgb8888"/> only.</param>
public readonly record struct FramebufferMode(int Width, int Height, int Stride, uint Format);

/// <summary>
/// The host's end of the guest's framebuffer (<c>/dev/fb0</c>, the rulidot-fb driver). The pixels exist only while a
/// guest program has the device open: the first open takes the size wanted then, and the last close frees them.
/// The guest draws without a flush or a vertical sync, so a copy taken while it draws can be torn. Members are
/// thread safe.
/// </summary>
public sealed class VirtualFramebuffer
{
    /// <summary>DRM_FORMAT_XRGB8888 (the fourcc XR24): 32-bit pixels, little-endian B, G, R, X.</summary>
    public const uint Xrgb8888 = 0x34325258;

    private const int ENODEV = 19;
    private const string Module = "rulidot_fb";

    private readonly Func<LinearMemory> _memory;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private (int Width, int Height, double Dpi) _wanted;
    // The size last offered to the guest, for the physical size of the mode it chose. A restored kernel was offered
    // its size by another host, and this one's own wish stands in for it
    private (int Width, int Height, double Dpi)? _offered;
    private ulong _address;
    private FramebufferMode? _mode;
    private bool _closed;
    private long _attaches, _detaches;

    internal VirtualFramebuffer(FramebufferOptions options, Func<LinearMemory> memory, Action<string> log)
    {
        _wanted = Checked(options.Width, options.Height, options.Dpi);
        _memory = memory;
        _log = log;
    }

    private static (int, int, double) Checked(int width, int height, double dpi)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (!(dpi >= 0) || double.IsInfinity(dpi)) throw new ArgumentOutOfRangeException(nameof(dpi));
        if ((width == 0) != (height == 0)) throw new ArgumentException("Give both a width and a height, or neither for 640x480");
        return (Math.Min(width, ushort.MaxValue), Math.Min(height, ushort.MaxValue), dpi);
    }

    /// <summary>The services of the guest's driver, which Linux calls on CPU 0.</summary>
    internal static void RegisterServices(KernelHostServices services, VirtualFramebuffer? framebuffer) =>
        services.Register(Module, cpu: 0, name => name switch
        {
            nameof(Init) => new Func<int>(() => framebuffer is null ? -ENODEV : framebuffer.Init()),
            nameof(Mode) => new Func<int>(() => framebuffer?.WantedMode() ?? 0),
            nameof(Attach) => new Func<long, int, int, int, int, int>((pixels, width, height, stride, format) =>
                framebuffer?.Attach(pixels, width, height, stride, format) ?? 0),
            _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
        });

    /// <summary>The mode while a guest program has the framebuffer open, else null.</summary>
    public FramebufferMode? Mode
    {
        get { lock (_lock) return _mode; }
    }

    /// <summary>
    /// A guest program opened the framebuffer or changed its size (the mode), or the last one closed it (null).
    /// Raised on a thread of the kernel, which waits for the handler: return quickly and do not call the machine.
    /// </summary>
    public event Action<FramebufferMode?>? ModeChanged;

    /// <summary>How often the guest's driver has given the host pixels, and taken them away.</summary>
    public (long Attaches, long Detaches) Statistics => (Interlocked.Read(ref _attaches), Interlocked.Read(ref _detaches));

    /// <summary>
    /// The size wanted from now on, as <see cref="FramebufferOptions"/>. A program that has the device open keeps its
    /// mode, so scale its picture. The next first open takes this size.
    /// </summary>
    public void SetSize(int width, int height, double dpi = 0)
    {
        var wanted = Checked(width, height, dpi);
        lock (_lock) _wanted = wanted;
    }

    /// <summary>
    /// Copies the current picture as it is in the guest: <see cref="FramebufferMode.Height"/> rows of
    /// <see cref="FramebufferMode.Stride"/> bytes. False while no program has the framebuffer open, or when the
    /// destination is shorter than that.
    /// </summary>
    public bool TryCopyPixels(Span<byte> destination, out FramebufferMode mode)
    {
        lock (_lock)
        {
            if (_mode is not { } current || destination.Length < current.Stride * current.Height)
            {
                mode = _mode ?? default;
                return false;
            }
            mode = current;
            _memory().GetSpan(_address, current.Stride * current.Height).CopyTo(destination);
            return true;
        }
    }

    /// <summary>
    /// Copies the current picture as RGBA with an alpha of 255, four bytes per pixel in rows of the mode's width
    /// without padding. False while no program has the framebuffer open, or when the destination is shorter.
    /// </summary>
    public bool TryCopyRgba(Span<byte> destination, out FramebufferMode mode)
    {
        lock (_lock)
        {
            if (_mode is not { } current || destination.Length < current.Width * current.Height * 4)
            {
                mode = _mode ?? default;
                return false;
            }
            mode = current;
            var pixels = _memory().GetSpan(_address, current.Stride * current.Height);
            var rgba = MemoryMarshal.Cast<byte, uint>(destination[..(current.Width * current.Height * 4)]);
            for (int y = 0; y < current.Height; y++)
            {
                var source = MemoryMarshal.Cast<byte, uint>(pixels.Slice(y * current.Stride, current.Width * 4));
                var row = rgba.Slice(y * current.Width, current.Width);
                for (int x = 0; x < source.Length; x++)
                {
                    // Little-endian XRGB8888 reads as 0xXXRRGGBB. RGBA bytes are 0xAABBGGRR.
                    uint p = BitConverter.IsLittleEndian ? source[x] : BinaryPrimitives.ReverseEndianness(source[x]);
                    uint value = 0xff000000 | ((p & 0xff) << 16) | (p & 0xff00) | ((p >> 16) & 0xff);
                    row[x] = BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
                }
            }
            return true;
        }
    }

    private int Init() => 0;

    // The size wanted at the first open, as width << 16 | height. Zero leaves the choice to the driver.
    private int WantedMode()
    {
        lock (_lock)
        {
            _offered = _wanted;
            return (_wanted.Width << 16) | _wanted.Height;
        }
    }

    // The driver's pixels are at an address now, or gone (zero). The answer is the picture's physical size in
    // millimetres as width << 16 | height, or zero for unknown.
    private int Attach(long pixels, int width, int height, int stride, int format)
    {
        FramebufferMode? mode = null;
        int physical = 0;
        lock (_lock)
        {
            if (_closed) return 0;
            ulong address = (ulong)pixels;
            if (address != 0)
            {
                var memory = _memory();
                if ((uint)format != Xrgb8888 || width <= 0 || height <= 0 || stride < (long)width * 4 || address % 4 != 0
                    || (long)stride * height > int.MaxValue || address > memory.Size || memory.Size - address < (ulong)((long)stride * height))
                {
                    _log($"[host] framebuffer: unusable pixels at 0x{address:x}: {width}x{height}, stride {stride}, format 0x{format:x8}");
                    address = 0;
                }
                else mode = new FramebufferMode(width, height, stride, (uint)format);
            }
            _address = address;
            _mode = mode;
            if (mode is { } shown)
            {
                Interlocked.Increment(ref _attaches);
                physical = Physical(shown);
            }
            else Interlocked.Increment(ref _detaches);
        }
        try
        {
            ModeChanged?.Invoke(mode);
        }
        catch (Exception e)
        {
            _log($"[host] framebuffer: a ModeChanged handler failed: {e.Message}");
        }
        return physical;
    }

    // The size in millimetres at which the host shows a mode: fitted into the offered area with its aspect kept.
    private int Physical(FramebufferMode mode)
    {
        var (width, height, dpi) = _offered ?? _wanted;
        if (!(dpi > 0)) return 0;
        if (width == 0) (width, height) = (640, 480);
        double scale = Math.Min((double)width / mode.Width, (double)height / mode.Height);
        int Millimetres(int pixels) => (int)Math.Clamp(Math.Round(pixels * scale * 25.4 / dpi, MidpointRounding.AwayFromZero), 1, ushort.MaxValue);
        return (Millimetres(mode.Width) << 16) | Millimetres(mode.Height);
    }

    /// <summary>The kernel exited: its memory is read no more.</summary>
    internal void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _address = 0;
            _mode = null;
        }
    }
}
