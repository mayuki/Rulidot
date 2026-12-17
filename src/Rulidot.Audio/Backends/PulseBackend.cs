using System.Runtime.InteropServices;

namespace Rulidot.Audio.Backends;

/// <summary>
/// PulseAudio's simple API (<c>libpulse-simple.so.0</c>), which PipeWire's Pulse server answers too: a stream of
/// float32 stereo frames at 48 kHz that the server converts to its device's, written and read by blocking calls on
/// the stream's thread, which so runs at the device's pace.
/// </summary>
internal sealed unsafe class PulseBackend : IAudioBackend
{
    private const int SampleFloat32LE = 5, StreamPlayback = 1, StreamRecord = 2;
    private const int Rate = 48000, Channels = 2;

    private readonly delegate* unmanaged<byte*, byte*, int, byte*, byte*, SampleSpec*, void*, BufferAttr*, int*, nint> _new;
    private readonly delegate* unmanaged<nint, void*, nuint, int*, int> _write;
    private readonly delegate* unmanaged<nint, void*, nuint, int*, int> _read;
    private readonly delegate* unmanaged<nint, int*, ulong> _latency;
    private readonly delegate* unmanaged<nint, void> _free;
    private readonly delegate* unmanaged<int, byte*> _strerror;

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttr
    {
        public uint MaxLength, TLength, PreBuf, MinReq, FragSize;
    }

    private PulseBackend(nint simple, nint pulse)
    {
        _new = (delegate* unmanaged<byte*, byte*, int, byte*, byte*, SampleSpec*, void*, BufferAttr*, int*, nint>)NativeLibrary.GetExport(simple, "pa_simple_new");
        _write = (delegate* unmanaged<nint, void*, nuint, int*, int>)NativeLibrary.GetExport(simple, "pa_simple_write");
        _read = (delegate* unmanaged<nint, void*, nuint, int*, int>)NativeLibrary.GetExport(simple, "pa_simple_read");
        _latency = (delegate* unmanaged<nint, int*, ulong>)NativeLibrary.GetExport(simple, "pa_simple_get_latency");
        _free = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(simple, "pa_simple_free");
        _strerror = (delegate* unmanaged<int, byte*>)NativeLibrary.GetExport(pulse, "pa_strerror");
    }

    /// <summary>The backend, or null where the libraries are not there.</summary>
    public static PulseBackend? TryCreate()
    {
        if (!NativeLibrary.TryLoad("libpulse-simple.so.0", out nint simple) || !NativeLibrary.TryLoad("libpulse.so.0", out nint pulse)) return null;
        try
        {
            return new PulseBackend(simple, pulse);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    public string Name => "pulse";

    public int PreferredRate => Rate;

    public IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError) => Open(StreamPlayback, period, onError);

    public IAudioStream OpenInput(TimeSpan period, Action<Exception> onError) => Open(StreamRecord, period, onError);

    private PulseStream Open(int direction, TimeSpan period, Action<Exception> onError)
    {
        int frames = Math.Max(64, (int)(period.TotalSeconds * Rate));
        uint periodBytes = (uint)(frames * Channels * sizeof(float));
        var spec = new SampleSpec { Format = SampleFloat32LE, Rate = Rate, Channels = Channels };
        // (playback: the server keeps two periods queued and asks for one at a time; recording: it hands over a period at a time)
        var attr = new BufferAttr
        {
            MaxLength = uint.MaxValue,
            TLength = direction == StreamPlayback ? 2 * periodBytes : uint.MaxValue,
            PreBuf = uint.MaxValue,
            MinReq = direction == StreamPlayback ? periodBytes : uint.MaxValue,
            FragSize = direction == StreamRecord ? periodBytes : uint.MaxValue,
        };
        int error = 0;
        nint s;
        fixed (byte* name = "Rulidot\0"u8, stream = (direction == StreamPlayback ? "the guest's playback\0"u8 : "the guest's recording\0"u8))
        {
            s = _new(null, name, direction, null, stream, &spec, null, &attr, &error);
        }
        if (s == 0) throw new AudioException($"pa_simple_new: {Error(error)}");
        return new PulseStream(this, s, direction, frames, onError);
    }

    private string Error(int error) => Marshal.PtrToStringUTF8((nint)_strerror(error)) ?? $"error {error}";

    private sealed class PulseStream(PulseBackend pulse, nint s, int direction, int frames, Action<Exception> onError)
        : ThreadedAudioStream(direction == StreamPlayback ? "rulidot-pulse-output" : "rulidot-pulse-input", onError)
    {
        private readonly float[] _buffer = new float[frames * Channels];
        private nint _s = s;

        public override AudioDeviceFormat Format => new(Rate, Channels);

        public override TimeSpan Latency
        {
            get
            {
                // (what the server reports once it runs, else the queue it was asked for)
                int error = 0;
                ulong usec = _s != 0 ? pulse._latency(_s, &error) : ulong.MaxValue;
                return usec is > 0 and < 10_000_000 ? TimeSpan.FromMicroseconds(usec) : TimeSpan.FromSeconds(2.0 * frames / Rate);
            }
        }

        protected override void RunPeriod(Delegate handler)
        {
            int error = 0;
            fixed (float* p = _buffer)
            {
                if (direction == StreamPlayback)
                {
                    ((RenderHandler)handler)(_buffer);
                    if (pulse._write(_s, p, (nuint)(_buffer.Length * sizeof(float)), &error) < 0) throw new AudioException($"pa_simple_write: {pulse.Error(error)}");
                }
                else
                {
                    if (pulse._read(_s, p, (nuint)(_buffer.Length * sizeof(float)), &error) < 0) throw new AudioException($"pa_simple_read: {pulse.Error(error)}");
                    ((CaptureHandler)handler)(_buffer);
                }
            }
        }

        protected override void Close()
        {
            if (_s != 0) pulse._free(_s);
            _s = 0;
        }
    }
}
