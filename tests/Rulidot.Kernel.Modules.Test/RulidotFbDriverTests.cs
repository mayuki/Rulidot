using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rulidot.Kernel.Modules.Fb;

namespace Rulidot.Kernel.Modules.Test;

public sealed unsafe class RulidotFbDriverTests : IDisposable
{
    // Addresses in a small simulated kernel memory. The state and the mode follow the layouts
    // of struct rf_state in rulidot_fb.c and struct fb_var_screeninfo in linux/fb.h.
    private const long State = 64, Var = 256, Request = 512;
    private const int MemorySize = 1024;
    private const int Xrgb8888 = 0x34325258;
    private const uint MaxBytes = 4 << 20;

    private readonly byte* _memory = (byte*)NativeMemory.AllocZeroed(MemorySize);
    private readonly List<string> _calls = [];
    private readonly Queue<long> _allocations = new();
    private long _nextAllocation = 0x100000;
    private int _createError, _registerError, _mapped, _remapError, _locks;
    private int _hostInit, _hostMode, _hostPhysical;

    public RulidotFbDriverTests()
    {
        // Linux fills in its limits before the driver sees the state.
        U32(State + 40) = MaxBytes;
        U32(State + 44) = 12;
    }

    public void Dispose() => NativeMemory.Free(_memory);

    private ref uint U32(long address) => ref *(uint*)(_memory + address);
    private ref ulong U64(long address) => ref *(ulong*)(_memory + address);
    private ulong Pixels => U64(State);
    private ulong Allocation => U64(State + 8);
    private (uint, uint) Mode => (U32(State + 16), U32(State + 20));
    private (uint, uint) Millimetres => (U32(State + 24), U32(State + 28));
    private uint Users => U32(State + 32);
    private uint Claimed => U32(State + 36);

    private RulidotFbDriver Bind(bool primary = true)
    {
        var exports = new Dictionary<string, Delegate>
        {
            ["create"] = new Func<int>(() => { _calls.Add("create"); return _createError; }),
            ["register_device"] = new Func<int>(() => { _calls.Add("register"); return _registerError; }),
            ["destroy"] = new Action(() => _calls.Add("destroy")),
            ["var"] = new Func<long>(() => Var),
            ["alloc"] = new Func<long, long>(size =>
            {
                long address = _allocations.TryDequeue(out long next) ? next : _nextAllocation += 0x1000000;
                _calls.Add($"alloc {size} {(address == 0 ? "failed" : "ok")}");
                return address;
            }),
            ["free"] = new Action<long, long>((address, size) => _calls.Add($"free 0x{address:x} {size}")),
            ["install"] = new Action<long, int, int>((address, length, line) => _calls.Add($"install 0x{address:x} {length} {line}")),
            ["lock_mm"] = new Action<int>(locked => _locks += locked != 0 ? 1 : -1),
            ["mapped"] = new Func<int>(() => { Assert.Equal(1, _locks); return _mapped; }),
            ["remap"] = new Func<long, long, long, long, int>((vma, address, offset, size) =>
            {
                _calls.Add($"remap {vma} 0x{address:x} {offset} {size}");
                return _remapError;
            }),
            ["shrunk"] = new Action<int, int, int, int>((w, h, nw, nh) => _calls.Add($"shrunk {w}x{h} {nw}x{nh}")),
        };
        Delegate Resolve(string name) => exports[name[(FbProvider.ImportModule.Length + 1)..]];
        // The linker checks the kernel's exports against these same delegate types.
        FbProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
        var driver = FbProvider.Open();
        driver.Attach((nint)_memory, MemorySize);
        driver.BindExports(Resolve);
        if (primary) driver.BindHostServices(Host);
        return driver;
    }

    private Delegate Host(string name) => name switch
    {
        "Init" => new Func<int>(() => _hostInit),
        "Mode" => new Func<int>(() => { _calls.Add("mode"); return _hostMode; }),
        "Attach" => new Func<long, int, int, int, int, int>((pixels, width, height, stride, format) =>
        {
            _calls.Add(pixels == 0 ? $"detach {width} {height} {stride} {format}" : $"attach 0x{pixels:x} {width}x{height} {stride} {format:x}");
            return pixels == 0 ? 0x7fff7fff : _hostPhysical;
        }),
        _ => throw new MissingMethodException(name),
    };

    private string Calls()
    {
        string calls = string.Join("; ", _calls);
        _calls.Clear();
        Assert.Equal(0, _locks);
        return calls;
    }

    private void Ask(uint width, uint height, uint bitsPerPixel = 32)
    {
        new Span<byte>(_memory + Request, 160).Fill(0xa5);
        U32(Request) = width;
        U32(Request + 4) = height;
        U32(Request + 24) = bitsPerPixel;
    }

    [Fact]
    public void AMachineWithoutADisplayRegistersNothing()
    {
        _hostInit = -19;
        Assert.Equal(-19, Bind().Init(State));
        // A CPU the host offers nothing, or a host without the service
        Assert.Equal(-19, Bind(primary: false).Init(State));
        Assert.Equal("", Calls());
        Assert.Equal((0u, 0u), Mode);
    }

    [Theory]
    [InlineData(-12, 0, "create")]
    [InlineData(0, -16, "create; install 0x0 1228800 2560; register; destroy")]
    [InlineData(0, 0, "create; install 0x0 1228800 2560; register")]
    public void InitRegistersTheDefaultModeWithoutMemoryAndUnwindsOnFailure(int create, int register, string calls)
    {
        (_createError, _registerError) = (create, register);
        Assert.Equal(create != 0 ? create : register, Bind().Init(State));
        Assert.Equal(calls, Calls());
        if (create != 0) return;
        Assert.Equal((640u, 480u), Mode);
        Assert.Equal(0ul, Pixels);
        // xres, yres, their virtual sizes and no offset
        Assert.Equal([640u, 480u, 640u, 480u, 0u, 0u], new ReadOnlySpan<uint>(_memory + Var, 6).ToArray());
        // 32 bits per pixel, colour, then red, green, blue and no alpha as offset, length, msb_right
        Assert.Equal([32u, 0u, 16u, 8u, 0u, 8u, 8u, 0u, 0u, 8u, 0u, 0u, 0u, 0u], new ReadOnlySpan<uint>(_memory + Var + 24, 14).ToArray());
        // nonstd, activate, an unknown height and width in millimetres
        Assert.Equal([0u, 0u, uint.MaxValue, uint.MaxValue], new ReadOnlySpan<uint>(_memory + Var + 80, 4).ToArray());
        // pixclock, the four margins and both sync lengths
        Assert.Equal([39721u, 40u, 24u, 32u, 11u, 96u, 2u], new ReadOnlySpan<uint>(_memory + Var + 100, 7).ToArray());
        Assert.Equal(0u, U32(Var + 132));
    }

    [Fact]
    public void TheFirstOpenTakesTheHostsSizeAndTheLastReleaseFreesThePixels()
    {
        var driver = Bind();
        Assert.Equal(0, driver.Init(State));
        Calls();
        _hostMode = (800 << 16) | 600;
        _hostPhysical = (211 << 16) | 158;
        Assert.Equal(0, driver.Open(State, 1));
        // 1,920,000 bytes of pixels in whole 4 KiB pages
        Assert.Equal($"mode; alloc 1921024 ok; install 0x1100000 1920000 3200; attach 0x1100000 800x600 3200 {Xrgb8888:x}", Calls());
        Assert.Equal((0x1100000ul, 1921024ul), (Pixels, Allocation));
        Assert.Equal((800u, 600u), Mode);
        Assert.Equal((211u, 158u), Millimetres);
        Assert.Equal((1u, 1u), (Users, Claimed));
        Assert.Equal((158u, 211u), (U32(Var + 88), U32(Var + 92)));

        // One program at a time. The kernel itself may open the device beside it.
        Assert.Equal(-16, driver.Open(State, 1));
        Assert.Equal(0, driver.Open(State, 0));
        Assert.Equal((2u, 1u), (Users, Claimed));
        Assert.Equal("", Calls());

        Assert.Equal(0, driver.Release(State, 1));
        Assert.Equal((1u, 0u), (Users, Claimed));
        Assert.Equal(0, driver.Open(State, 1));
        Assert.Equal(0, driver.Release(State, 0));
        Assert.Equal("", Calls());

        // The host lets go of the pixels before Linux frees them. The mode stays, without a physical size.
        Assert.Equal(0, driver.Release(State, 1));
        Assert.Equal("install 0x0 1920000 3200; detach 0 0 0 0; free 0x1100000 1921024", Calls());
        Assert.Equal((0ul, 0ul), (Pixels, Allocation));
        Assert.Equal((800u, 600u), Mode);
        Assert.Equal((0u, 0u), Millimetres);
        Assert.Equal((0u, 0u), (Users, Claimed));
        Assert.Equal((uint.MaxValue, uint.MaxValue), (U32(Var + 88), U32(Var + 92)));
        Assert.Equal(0, driver.Release(State, 1));
        Assert.Equal("", Calls());
    }

    [Theory]
    [InlineData(0, 0, 640u, 480u)]
    [InlineData(1024, 768, 1024u, 768u)]
    [InlineData(1024, 1024, 1024u, 1024u)]
    [InlineData(1920, 1080, 960u, 540u)] // more than 4 MiB of pixels: halved on both sides
    [InlineData(3840, 2160, 1280u, 720u)] // and a third
    [InlineData(4096, 4096, 1024u, 1024u)]
    [InlineData(65535, 65535, 1024u, 1024u)]
    [InlineData(1, 1, 64u, 64u)]
    [InlineData(65535, 1, 4096u, 64u)]
    [InlineData(2000, 300, 2000u, 300u)]
    public void ASizeIsFittedToTheSidesAndToOneAllocation(int wantedWidth, int wantedHeight, uint width, uint height)
    {
        var driver = Bind();
        _hostMode = (wantedWidth << 16) | wantedHeight;
        Assert.Equal(0, driver.Open(State, 1));
        Assert.Equal((width, height), Mode);
        Assert.True((ulong)width * height * 4 <= Allocation && Allocation <= MaxBytes);
        Assert.Equal(0ul, Allocation % 4096);
    }

    [Fact]
    public void WithoutContiguousMemoryTheSizeIsHalvedDownToTheSmallest()
    {
        var driver = Bind();
        _hostMode = (1000 << 16) | 100;
        foreach (long failed in new long[] { 0, 0 }) _allocations.Enqueue(failed);
        Assert.Equal(0, driver.Open(State, 1));
        Assert.Equal((250u, 64u), Mode);
        Assert.StartsWith("mode; alloc 401408 failed; shrunk 1000x100 500x64; alloc 131072 failed; shrunk 500x64 250x64; alloc 65536 ok; install", Calls());
        Assert.Equal(0, driver.Release(State, 1));
        Calls();

        for (int i = 0; i < 8; i++) _allocations.Enqueue(0);
        Assert.Equal(-12, driver.Open(State, 1));
        Assert.EndsWith("shrunk 125x64 64x64; alloc 16384 failed", Calls());
        Assert.Equal((0u, 0u), (Users, Claimed));
        Assert.Equal(0ul, Pixels);
        Assert.Equal(3, _allocations.Count);
    }

    [Fact]
    public void AnotherSizeNeedsTheOnlyOpenFileAndNoMapping()
    {
        var driver = Bind();
        var secondary = Bind(primary: false);
        Assert.Equal(0, driver.Init(State));
        Assert.Equal(0, driver.Open(State, 1));
        Calls();

        // Any CPU checks a request. The depth becomes 32 bits and the size is fitted.
        Ask(1920, 1080, bitsPerPixel: 16);
        Assert.Equal(0, secondary.CheckVar(State, Request));
        Assert.Equal([960u, 540u, 960u, 540u, 0u, 0u, 32u, 0u, 16u, 8u, 0u], new ReadOnlySpan<uint>(_memory + Request, 11).ToArray());
        // A field the driver leaves to the program keeps its value.
        Assert.Equal(0xa5a5a5a5, U32(Request + 136));
        Assert.Equal((uint.MaxValue, uint.MaxValue), (U32(Request + 88), U32(Request + 92)));

        _mapped = 1;
        Assert.Equal(-16, secondary.CheckVar(State, Request));
        Ask(640, 480);
        Assert.Equal(0, secondary.CheckVar(State, Request)); // the current mode is no change
        _mapped = 0;
        Ask(800, 600);
        Assert.Equal(0, driver.Open(State, 0));
        Assert.Equal(-16, driver.CheckVar(State, Request));
        Assert.Equal(0, driver.Release(State, 0));
        Assert.Equal(0, driver.CheckVar(State, Request));
        Assert.Equal("", Calls());

        // Linux copies the accepted request into the device's mode before SetPar.
        new ReadOnlySpan<byte>(_memory + Request, 160).CopyTo(new Span<byte>(_memory + Var, 160));
        _mapped = 1; // an mmap won the race for the lock
        Assert.Equal(-16, driver.SetPar(State));
        _mapped = 0;
        _allocations.Enqueue(0);
        Assert.Equal(-12, driver.SetPar(State));
        Assert.Equal("alloc 1921024 failed", Calls());
        Assert.Equal((640u, 480u), Mode);
        Assert.Equal(0x1100000ul, Pixels);

        _hostPhysical = (200 << 16) | 150;
        Assert.Equal(0, driver.SetPar(State));
        Assert.Equal($"alloc 1921024 ok; install 0x2100000 1920000 3200; attach 0x2100000 800x600 3200 {Xrgb8888:x}; free 0x1100000 1228800", Calls());
        Assert.Equal((800u, 600u), Mode);
        Assert.Equal((150u, 200u), (U32(Var + 88), U32(Var + 92)));
        Assert.Equal(0, driver.SetPar(State)); // nothing to change
        Assert.Equal("", Calls());

        // Only a size CheckVar would have accepted is set.
        (U32(Var), U32(Var + 4)) = (5000, 5000);
        Assert.Equal(-22, driver.SetPar(State));
        Assert.Equal("", Calls());
    }

    [Fact]
    public void MmapStaysInsideTheAllocation()
    {
        var driver = Bind();
        var secondary = Bind(primary: false);
        Assert.Equal(-19, secondary.Mmap(State, 77, 0, 4096));
        _hostMode = (100 << 16) | 100; // 40,000 bytes of pixels in 10 pages
        Assert.Equal(0, driver.Open(State, 1));
        Calls();
        Assert.Equal(0, secondary.Mmap(State, 77, 0, 40960));
        Assert.Equal(0, secondary.Mmap(State, 78, 9, 4096));
        Assert.Equal("remap 77 0x1100000 0 40960; remap 78 0x1100000 9 4096", Calls());
        Assert.Equal(-22, secondary.Mmap(State, 77, 0, 40961));
        Assert.Equal(-22, secondary.Mmap(State, 77, 9, 8192));
        Assert.Equal(-22, secondary.Mmap(State, 77, 10, 4096));
        Assert.Equal(-22, secondary.Mmap(State, 77, -1, 4096));
        Assert.Equal(-22, secondary.Mmap(State, 77, 1L << 52, 4096));
        Assert.Equal(-22, secondary.Mmap(State, 77, 0, -4096));
        _remapError = -11;
        Assert.Equal(-11, secondary.Mmap(State, 77, 0, 4096));
    }

    [Fact]
    public void ARestoredDriverTellsTheNewHostWhereThePixelsAre()
    {
        var driver = Bind();
        Assert.Equal(0, driver.Init(State));
        _hostMode = (320 << 16) | 240;
        _hostPhysical = (85 << 16) | 64;
        Assert.Equal(0, driver.Open(State, 1));
        driver.Close();
        Calls();

        // The state is in Linux memory. A fresh driver and another host continue with it.
        _hostPhysical = (170 << 16) | 128;
        var restored = Bind();
        restored.Restored(State);
        Assert.Equal($"attach 0x1100000 320x240 1280 {Xrgb8888:x}", Calls());
        Assert.Equal((170u, 128u), Millimetres);
        Assert.Equal((128u, 170u), (U32(Var + 88), U32(Var + 92)));
        Assert.Equal(-16, restored.Open(State, 1));
        Assert.Equal(0, restored.Release(State, 1));
        Assert.Equal("install 0x0 307200 1280; detach 0 0 0 0; free 0x1100000 307200", Calls());

        // A closed device has nothing to tell, and a host without a display is left alone.
        restored.Restored(State);
        Bind(primary: false).Restored(State);
        Assert.Equal("", Calls());
    }

    [Fact]
    public void ACpuWithoutTheHostCannotOpenTheDevice()
    {
        var secondary = Bind(primary: false);
        Assert.Equal(-19, secondary.Open(State, 1));
        Assert.Equal((0u, 0u), (Users, Claimed));
        (U32(Var), U32(Var + 4)) = (800, 600);
        Assert.Equal(-19, secondary.SetPar(State));
        Assert.Equal("", Calls());
    }

    [Fact]
    public void AddressesOutsideTheKernelsMemoryAreErrors()
    {
        var driver = Bind();
        foreach (long address in new long[] { 0, -8, MemorySize - 47, MemorySize, 1L << 32, long.MaxValue })
        {
            Assert.Equal(-5, driver.Init(address));
            Assert.Equal(-5, driver.Open(address, 1));
            Assert.Equal(-5, driver.Release(address, 1));
            Assert.Equal(-5, driver.SetPar(address));
            Assert.Equal(-5, driver.Mmap(address, 1, 0, 4096));
            driver.Restored(address);
        }
        Assert.Equal(-5, driver.CheckVar(State, MemorySize - 159));
        Assert.Equal(0, driver.CheckVar(State, MemorySize - 160));
        driver.Close();
        Assert.Equal(-5, driver.CheckVar(State, Request));
        Assert.Equal("", Calls());
    }

    [Fact]
    public void WrongHostSignatureFailsWhenBinding()
    {
        var driver = FbProvider.Open();
        var error = Assert.Throws<InvalidOperationException>(() =>
            driver.BindHostServices(name => name == "Attach" ? new Func<long, int>(_ => 0) : Host(name)));
        Assert.Contains("rulidot_fb.Attach", error.Message);
    }
}
