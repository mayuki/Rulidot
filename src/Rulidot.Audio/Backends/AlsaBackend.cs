using System.Runtime.InteropServices;

namespace Rulidot.Audio.Backends;

/// <summary>
/// ALSA's <c>default</c> device (<c>libasound.so.2</c>), for Linux hosts without a Pulse server: float32 stereo frames
/// at 48 kHz, which alsa-lib's plug layer converts to the device's (<c>snd_pcm_set_params</c> with resampling allowed),
/// written and read by blocking calls on the stream's thread, which so runs at the device's pace.
/// </summary>
internal sealed unsafe class AlsaBackend : IAudioBackend
{
    private const int StreamPlayback = 0, StreamCapture = 1;
    private const int FormatFloatLE = 14, AccessRwInterleaved = 3;
    private const int Rate = 48000, Channels = 2;

    private readonly delegate* unmanaged<nint*, byte*, int, int, int> _open;
    private readonly delegate* unmanaged<nint, int, int, uint, uint, int, uint, int> _setParams;
    private readonly delegate* unmanaged<nint, void*, nuint, nint> _writei;
    private readonly delegate* unmanaged<nint, void*, nuint, nint> _readi;
    private readonly delegate* unmanaged<nint, int, int, int> _recover;
    private readonly delegate* unmanaged<nint, int> _close;
    private readonly delegate* unmanaged<int, byte*> _strerror;

    private AlsaBackend(nint lib)
    {
        _open = (delegate* unmanaged<nint*, byte*, int, int, int>)NativeLibrary.GetExport(lib, "snd_pcm_open");
        _setParams = (delegate* unmanaged<nint, int, int, uint, uint, int, uint, int>)NativeLibrary.GetExport(lib, "snd_pcm_set_params");
        _writei = (delegate* unmanaged<nint, void*, nuint, nint>)NativeLibrary.GetExport(lib, "snd_pcm_writei");
        _readi = (delegate* unmanaged<nint, void*, nuint, nint>)NativeLibrary.GetExport(lib, "snd_pcm_readi");
        _recover = (delegate* unmanaged<nint, int, int, int>)NativeLibrary.GetExport(lib, "snd_pcm_recover");
        _close = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(lib, "snd_pcm_close");
        _strerror = (delegate* unmanaged<int, byte*>)NativeLibrary.GetExport(lib, "snd_strerror");
    }

    /// <summary>The backend, or null where the library is not there.</summary>
    public static AlsaBackend? TryCreate()
    {
        if (!NativeLibrary.TryLoad("libasound.so.2", out nint lib)) return null;
        try
        {
            return new AlsaBackend(lib);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    public string Name => "alsa";

    public int PreferredRate => Rate;

    public IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError) => Open(StreamPlayback, period, onError);

    public IAudioStream OpenInput(TimeSpan period, Action<Exception> onError) => Open(StreamCapture, period, onError);

    private AlsaStream Open(int direction, TimeSpan period, Action<Exception> onError)
    {
        nint pcm;
        int r;
        fixed (byte* name = "default\0"u8) r = _open(&pcm, name, direction, 0);
        if (r < 0) throw new AudioException($"snd_pcm_open(default): {Error(r)}");
        // (two periods of buffer: what the device holds after what it was given)
        uint latencyUs = (uint)(2 * period.TotalMicroseconds);
        r = _setParams(pcm, FormatFloatLE, AccessRwInterleaved, Channels, Rate, 1, latencyUs);
        if (r < 0)
        {
            _close(pcm);
            throw new AudioException($"snd_pcm_set_params: {Error(r)}");
        }
        return new AlsaStream(this, pcm, direction, Math.Max(64, (int)(period.TotalSeconds * Rate)), TimeSpan.FromMicroseconds(latencyUs), onError);
    }

    private string Error(int error) => Marshal.PtrToStringUTF8((nint)_strerror(error)) ?? $"error {error}";

    private sealed class AlsaStream(AlsaBackend alsa, nint pcm, int direction, int frames, TimeSpan latency, Action<Exception> onError)
        : ThreadedAudioStream(direction == StreamPlayback ? "rulidot-alsa-output" : "rulidot-alsa-input", onError)
    {
        private readonly float[] _buffer = new float[frames * Channels];
        private nint _pcm = pcm;

        public override AudioDeviceFormat Format => new(Rate, Channels);
        public override TimeSpan Latency => latency;

        protected override void RunPeriod(Delegate handler)
        {
            if (direction == StreamPlayback) ((RenderHandler)handler)(_buffer);
            int done = 0;
            fixed (float* p = _buffer)
            {
                while (done < frames && !Stopping)
                {
                    nint n = direction == StreamPlayback
                        ? alsa._writei(_pcm, p + done * Channels, (nuint)(frames - done))
                        : alsa._readi(_pcm, p + done * Channels, (nuint)(frames - done));
                    if (n < 0)
                    {
                        // An underrun or overrun (-EPIPE), a suspend (-ESTRPIPE): recover and go on
                        int r = alsa._recover(_pcm, (int)n, 1);
                        if (r < 0) throw new AudioException($"{(direction == StreamPlayback ? "snd_pcm_writei" : "snd_pcm_readi")}: {alsa.Error(r)}");
                        continue;
                    }
                    done += (int)n;
                }
            }
            if (direction == StreamCapture && done == frames) ((CaptureHandler)handler)(_buffer);
        }

        protected override void Close()
        {
            if (_pcm != 0) alsa._close(_pcm);
            _pcm = 0;
        }
    }
}
