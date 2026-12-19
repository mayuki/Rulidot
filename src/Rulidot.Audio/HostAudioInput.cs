using Rulidot.Audio.Backends;
using Rulidot.Audio.Processing;
using Rulidot.Devices;

namespace Rulidot.Audio;

/// <summary>
/// The host's default input device as the guest's sound card's source (<see cref="SoundOptions.Input"/>;
/// docs/sound.md, Recording). The microphone is opened, on a thread of the source's own, when a guest program starts
/// recording and closed when it stops: the system's recording indicator is on exactly while the guest records. The
/// device's thread converts what it captures to the guest's format and rate into a ring, with the ratio corrected for
/// the drift between the clocks, and the kernel's thread reads it as upstream's capture does: from the target on
/// (<see cref="HostAudioOptions.TargetLatency"/>), the oldest skipped past 200 ms. Until the device gives anything,
/// and without one, the guest records silence.
/// </summary>
public sealed class HostAudioInput : ISoundSource, IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Most = TimeSpan.FromMilliseconds(200);

    private readonly IAudioBackend _backend;
    private readonly HostAudioOptions _options;
    private readonly Action<string> _log, _trace;
    private readonly ControlThread _control;
    private SoundFormat? _format;              // the kernel's thread's
    private volatile CaptureReader? _reader;   // the running stream's, read on the kernel's thread
    private long _generation;                   // of the running stream: a device opened for an older one is not used
    private long _underruns, _deviceErrors;

    // The control thread's
    private IAudioStream? _stream;
    private InputPump? _pump;
    private volatile DeviceInfo? _device;
    private bool _failLogged;

    private sealed record DeviceInfo(AudioDeviceFormat Format, TimeSpan Latency);

    internal HostAudioInput(IAudioBackend backend, HostAudioOptions options)
    {
        _backend = backend;
        _options = options;
        _log = options.Log ?? (_ => { });
        _trace = options.Trace ?? (_ => { });
        _control = new ControlThread("rulidot-audio-input", _log);
    }

    /// <summary>The device and what happened on the way from it.</summary>
    public HostAudioStatistics Statistics
    {
        get
        {
            var device = _device;
            var pump = Volatile.Read(ref _pump);
            long underruns = Interlocked.Read(ref _underruns) + (_reader?.Underruns ?? 0);
            return new HostAudioStatistics(_backend.Name, device is not null, device?.Format.Rate ?? 0, device?.Format.Channels ?? 0, device?.Latency ?? TimeSpan.Zero, underruns,
                pump?.Dropped ?? 0, (pump?.Adjust ?? 0) * 1e6, Interlocked.Read(ref _deviceErrors));
        }
    }

    // ---- ISoundSource: the kernel's thread ----

    public void OnStateChanged(SoundState state, SoundEvent change)
    {
        if (state.Format is { } f) _format = f;
        if (change == SoundEvent.Start && _format is { } format)
        {
            // A ring for this stream, which the device's thread fills from when it opens
            var ring = new ByteRing(1 << 17);
            var reader = new CaptureReader(ring, format, _options.TargetLatency, Most);
            long generation = Interlocked.Increment(ref _generation);
            _reader = reader;
            _control.Post(() => Open(generation, ring, format));
        }
        else if (change is SoundEvent.Stop or SoundEvent.Drain or SoundEvent.Close)
        {
            if (_reader is { } old) Interlocked.Add(ref _underruns, old.Underruns);
            _reader = null;
            long generation = Interlocked.Increment(ref _generation);
            _control.Post(() => Close(generation));
        }
        if (change == SoundEvent.Close) _format = null;
    }

    public int Read(Span<byte> pcm, SoundFormat format)
        => _reader is { } reader && reader.Format == format ? reader.Read(pcm) : 0;

    // ---- The control thread's ----

    private void Open(long generation, ByteRing ring, SoundFormat format)
    {
        if (Interlocked.Read(ref _generation) != generation) return; // (stopped again meanwhile)
        CloseDevice();
        IAudioStream stream;
        try
        {
            stream = _backend.OpenInput(Period, OnDeviceError);
        }
        catch (Exception ex)
        {
            if (!_failLogged) _log($"[audio] {_backend.Name}: the input device cannot be opened, the guest records silence: {ex.Message}");
            _failLogged = true;
            return;
        }
        _failLogged = false;
        var device = stream.Format;
        var pump = new InputPump(ring, format, device.Rate, device.Channels, _options.TargetLatency);
        _stream = stream;
        Volatile.Write(ref _pump, pump);
        stream.Start(new CaptureHandler(pump.Capture));
        // (the statistics have the device as open from here: once its thread has the handler)
        _device = new DeviceInfo(device, stream.Latency);
        _trace($"[audio] {_backend.Name}: input {device.Rate} Hz, {device.Channels} ch, for the guest's {format}");
    }

    private void Close(long generation)
    {
        if (Interlocked.Read(ref _generation) != generation) return; // (started again meanwhile: Open closes the old device)
        CloseDevice();
    }

    private void OnDeviceError(Exception ex)
    {
        Interlocked.Increment(ref _deviceErrors);
        _control.Post(() =>
        {
            _log($"[audio] {_backend.Name}: the input device failed, the guest records silence: {ex.Message}");
            CloseDevice();
        });
    }

    private void CloseDevice()
    {
        var stream = _stream;
        _stream = null;
        _device = null;
        stream?.Dispose();
    }

    /// <summary>Closes the device.</summary>
    public void Dispose()
    {
        _reader = null;
        _control.Post(CloseDevice);
        _control.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
