using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Rulidot.Audio.Backends;

/// <summary>
/// WASAPI in shared mode on the default console endpoints (Windows): an event-driven stream in the engine's mix
/// format (float32, the engine's rate and channels), so that nothing converts but this side's converter
/// (docs/sound.md, A resampler of our own). A mix format that is not float32 is asked for as float32 with the
/// engine's conversion (<c>AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM</c>). The stream's thread is registered with MMCSS as
/// "Pro Audio".
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WasapiBackend : IAudioBackend
{
    private const int ERender = 0, ECapture = 1, EConsole = 0;
    private const int ClsctxAll = 0x17;
    private const int SharedMode = 0;
    private const uint StreamFlagsEventCallback = 0x00040000, StreamFlagsAutoConvertPcm = 0x80000000, StreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint BufferFlagsSilent = 0x2;
    private const int CoinitMultithreaded = 0;
    private const ushort WaveFormatIeeeFloat = 3, WaveFormatTagExtensible = 0xFFFE;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly StrategyBasedComWrappers s_wrappers = new();

    private readonly Task<int> _mixRate;

    public WasapiBackend()
    {
        // (the default endpoint's rate, found off the kernel's thread, which asks for it at boot)
        _mixRate = Task.Run(() =>
        {
            try
            {
                using var com = ComScope.Enter();
                var client = Activate(ERender);
                try
                {
                    Check(client.GetMixFormat(out nint mix), "IAudioClient.GetMixFormat");
                    int rate = ((WaveFormatEx*)mix)->SamplesPerSec;
                    Marshal.FreeCoTaskMem(mix);
                    return rate;
                }
                finally
                {
                    Release(client);
                }
            }
            catch (Exception)
            {
                return 48000;
            }
        });
    }

    public string Name => "wasapi";

    public int PreferredRate => _mixRate.IsCompletedSuccessfully ? _mixRate.Result : 48000;

    public IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError) => Open(ERender, onError);

    public IAudioStream OpenInput(TimeSpan period, Action<Exception> onError) => Open(ECapture, onError);

    private static WasapiStream Open(int flow, Action<Exception> onError)
    {
        using var com = ComScope.Enter();
        var client = Activate(flow);
        nint mix = 0, own = 0;
        try
        {
            Check(client.GetMixFormat(out mix), "IAudioClient.GetMixFormat");
            var m = (WaveFormatEx*)mix;
            int rate = m->SamplesPerSec, channels = m->Channels;
            uint flags = StreamFlagsEventCallback;
            nint format = mix;
            if (!IsFloat32(m))
            {
                own = Marshal.AllocCoTaskMem(sizeof(WaveFormatExtensible));
                *(WaveFormatExtensible*)own = WaveFormatExtensible.Float(rate, channels, m->FormatTag == WaveFormatTagExtensible ? ((WaveFormatExtensible*)mix)->ChannelMask : 0);
                format = own;
                flags |= StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality;
            }
            // (event-driven shared mode: the engine chooses the buffer, both durations 0)
            Check(client.Initialize(SharedMode, flags, 0, 0, format, 0), "IAudioClient.Initialize");
            Check(client.GetBufferSize(out uint bufferFrames), "IAudioClient.GetBufferSize");
            client.GetStreamLatency(out long latency100ns);
            nint ev = CreateEventW(0, 0, 0, 0);
            if (ev == 0) throw new AudioException($"CreateEvent: {Marshal.GetLastPInvokeError()}");
            Check(client.SetEventHandle(ev), "IAudioClient.SetEventHandle");
            Guid service = flow == ERender ? IidAudioRenderClient : IidAudioCaptureClient;
            Check(client.GetService(in service, out nint serviceObject), "IAudioClient.GetService");
            object serviceWrapper = s_wrappers.GetOrCreateObjectForComInstance(serviceObject, CreateObjectFlags.None);
            Marshal.Release(serviceObject);
            var stream = new WasapiStream(client, serviceWrapper, ev, flow, rate, channels, bufferFrames,
                TimeSpan.FromTicks(latency100ns) + TimeSpan.FromSeconds((double)bufferFrames / rate), onError);
            client = null!; // (the stream owns it)
            return stream;
        }
        finally
        {
            if (mix != 0) Marshal.FreeCoTaskMem(mix);
            if (own != 0) Marshal.FreeCoTaskMem(own);
            if (client is not null) Release(client);
        }
    }

    private static bool IsFloat32(WaveFormatEx* f)
        => f->BitsPerSample == 32 && (f->FormatTag == WaveFormatIeeeFloat || f->FormatTag == WaveFormatTagExtensible && ((WaveFormatExtensible*)f)->SubFormat == SubtypeIeeeFloat);

    /// <summary>The default console endpoint of a direction, activated as an audio client.</summary>
    private static IAudioClient Activate(int flow)
    {
        Guid clsid = ClsidMMDeviceEnumerator, iid = IidMMDeviceEnumerator;
        Check(CoCreateInstance(in clsid, 0, ClsctxAll, in iid, out nint enumeratorPtr), "CoCreateInstance(MMDeviceEnumerator)");
        var enumerator = (IMMDeviceEnumerator)s_wrappers.GetOrCreateObjectForComInstance(enumeratorPtr, CreateObjectFlags.None);
        Marshal.Release(enumeratorPtr);
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(flow, EConsole, out var device);
            if (hr < 0) throw new AudioException(flow == ERender ? $"no output device (0x{hr:X8})" : $"no input device (0x{hr:X8})");
            Guid audioClient = IidAudioClient;
            hr = device.Activate(in audioClient, ClsctxAll, 0, out nint clientPtr);
            Release(device);
            if (hr == unchecked((int)0x80070005))
                throw new AudioException("access denied: the user's privacy settings deny this app the " + (flow == ERender ? "speakers" : "microphone"));
            Check(hr, "IMMDevice.Activate");
            var client = (IAudioClient)s_wrappers.GetOrCreateObjectForComInstance(clientPtr, CreateObjectFlags.None);
            Marshal.Release(clientPtr);
            return client;
        }
        finally
        {
            Release(enumerator);
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new AudioException($"{what}: 0x{hr:X8}", Marshal.GetExceptionForHR(hr));
    }

    private static void Release(object o)
    {
        if (o is ComObject com) com.FinalRelease();
    }

    private sealed class WasapiStream(IAudioClient client, object service, nint ev, int flow, int rate, int channels, uint bufferFrames,
        TimeSpan latency, Action<Exception> onError) : ThreadedAudioStream(flow == ERender ? "rulidot-wasapi-output" : "rulidot-wasapi-input", onError)
    {
        private readonly IAudioRenderClient? _render = service as IAudioRenderClient;
        private readonly IAudioCaptureClient? _capture = service as IAudioCaptureClient;
        private ComScope? _com;
        private nint _mmcss;
        private bool _started;

        public override AudioDeviceFormat Format => new(rate, channels);
        public override TimeSpan Latency => latency;

        protected override void OnThreadStart()
        {
            _com = ComScope.Enter();
            uint task = 0;
            fixed (char* name = "Pro Audio") _mmcss = AvSetMmThreadCharacteristicsW(name, &task);
            if (_render is not null)
            {
                // (silence in the whole buffer first, so that the engine has something when it starts)
                Check(_render.GetBuffer(bufferFrames, out nint data), "IAudioRenderClient.GetBuffer");
                new Span<float>((void*)data, (int)bufferFrames * channels).Clear();
                Check(_render.ReleaseBuffer(bufferFrames, 0), "IAudioRenderClient.ReleaseBuffer");
            }
            Check(client.Start(), "IAudioClient.Start");
            _started = true;
        }

        protected override void RunPeriod(Delegate handler)
        {
            if (WaitForSingleObject(ev, 200) != 0) return; // (a timeout: look whether to stop)
            if (_render is not null)
            {
                Check(client.GetCurrentPadding(out uint padding), "IAudioClient.GetCurrentPadding");
                uint frames = bufferFrames - padding;
                if (frames == 0) return;
                Check(_render.GetBuffer(frames, out nint data), "IAudioRenderClient.GetBuffer");
                ((RenderHandler)handler)(new Span<float>((void*)data, (int)frames * channels));
                Check(_render.ReleaseBuffer(frames, 0), "IAudioRenderClient.ReleaseBuffer");
                return;
            }
            while (true)
            {
                Check(_capture!.GetNextPacketSize(out uint packet), "IAudioCaptureClient.GetNextPacketSize");
                if (packet == 0) return;
                Check(_capture.GetBuffer(out nint data, out uint frames, out uint flags, out _, out _), "IAudioCaptureClient.GetBuffer");
                var span = new Span<float>((void*)data, (int)frames * channels);
                if ((flags & BufferFlagsSilent) != 0) span.Clear();
                ((CaptureHandler)handler)(span);
                Check(_capture.ReleaseBuffer(frames), "IAudioCaptureClient.ReleaseBuffer");
            }
        }

        protected override void OnThreadEnd()
        {
            if (_started) client.Stop();
            if (_mmcss != 0) AvRevertMmThreadCharacteristics(_mmcss);
            _com?.Dispose();
        }

        protected override void Interrupt() => SetEvent(ev);

        protected override void Close()
        {
            if (_render is not null) Release(_render);
            if (_capture is not null) Release(_capture);
            Release(client);
            CloseHandle(ev);
        }
    }

    /// <summary>COM for the multithreaded apartment on this thread, while it is held.</summary>
    private sealed class ComScope : IDisposable
    {
        private readonly bool _initialized;

        private ComScope(bool initialized) => _initialized = initialized;

        public static ComScope Enter() => new(CoInitializeEx(0, CoinitMultithreaded) >= 0);

        public void Dispose()
        {
            if (_initialized) CoUninitialize();
        }
    }

    // ---- Interop ----

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;

        public static WaveFormatExtensible Float(int rate, int channels, uint mask) => new()
        {
            Format = new WaveFormatEx
            {
                FormatTag = WaveFormatTagExtensible,
                Channels = (ushort)channels,
                SamplesPerSec = rate,
                AvgBytesPerSec = rate * channels * 4,
                BlockAlign = (ushort)(channels * 4),
                BitsPerSample = 32,
                Size = 22,
            },
            ValidBitsPerSample = 32,
            ChannelMask = mask != 0 ? mask : channels == 1 ? 0x4u : 0x3u,
            SubFormat = SubtypeIeeeFloat,
        };
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, int coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, int clsContext, in Guid iid, out nint instance);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateEventW(nint attributes, int manualReset, int initialState, nint name);

    [LibraryImport("kernel32.dll")]
    private static partial int SetEvent(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("avrt.dll")]
    private static partial nint AvSetMmThreadCharacteristicsW(char* task, uint* taskIndex);

    [LibraryImport("avrt.dll")]
    private static partial int AvRevertMmThreadCharacteristics(nint handle);
}

[GeneratedComInterface]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal partial interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out nint devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
}

[GeneratedComInterface]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal partial interface IMMDevice
{
    [PreserveSig] int Activate(in Guid iid, int clsContext, nint activationParams, out nint instance);
}

[GeneratedComInterface]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
internal partial interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, nint format, nint sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, nint format, out nint closest);
    [PreserveSig] int GetMixFormat(out nint format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(nint handle);
    [PreserveSig] int GetService(in Guid iid, out nint service);
}

[GeneratedComInterface]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
internal partial interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out nint data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[GeneratedComInterface]
[Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
internal partial interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
