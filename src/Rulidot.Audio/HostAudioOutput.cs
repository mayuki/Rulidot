using Rulidot.Audio.Backends;
using Rulidot.Audio.Processing;
using Rulidot.Devices;

namespace Rulidot.Audio;

/// <summary>
/// The host's default output device as the guest's sound card's sink (<see cref="SoundOptions.Output"/>;
/// docs/sound.md, Playback). The kernel's thread only queues: the guest's PCM and the changes of its stream go into a
/// lock-free ring in order. The device is opened on a thread of the sink's own when a guest program opens the card,
/// and closed some seconds after the last close; the device's thread converts the queue to the device's format and
/// rate, with the ratio corrected for the drift between the guest's clock and the device's. The ring is written only
/// while a device runs: what the guest plays while the device opens (milliseconds, the first time and after an idle
/// close) and without a device (none, or one that failed) is dropped and counted, and the device is tried again at
/// the next open.
/// </summary>
public sealed class HostAudioOutput : ISoundSink, IAsyncDisposable, IDisposable
{
    private const int Closed = 0, Opening = 1, Running = 2, Failed = 3;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(10);

    private readonly IAudioBackend _backend;
    private readonly HostAudioOptions _options;
    private readonly Action<string> _log, _trace;
    private readonly PlaybackQueue _queue = new();
    private readonly ControlThread _control;
    private int _state; // Closed, Opening, Running, Failed
    private long _dropped, _deviceErrors;
    private float _volume = 1;
    private bool _failLogged;

    // The kernel's thread's: the stream as the guest has it
    private SoundFormat? _format;
    private volatile bool _guestOpen;
    private volatile StreamInfo? _info; // its format and whether it runs, for a device opened in the middle of it

    // The control thread's
    private IAudioStream? _stream;
    private OutputPump? _pump;
    private long _closeTicket; // the guest's last close, for the idle close
    private volatile DeviceInfo? _device;

    private sealed record StreamInfo(SoundFormat Format, bool Running);
    private sealed record DeviceInfo(AudioDeviceFormat Format, TimeSpan Latency);

    internal HostAudioOutput(IAudioBackend backend, HostAudioOptions options)
    {
        _backend = backend;
        _options = options;
        _log = options.Log ?? (_ => { });
        _trace = options.Trace ?? (_ => { });
        _control = new ControlThread("rulidot-audio-output", _log);
    }

    /// <summary>How long the device stays open after the guest's last close (a program that opens the card for every sound reopens nothing).</summary>
    internal TimeSpan IdleClose { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long after a device failed it is tried again, while the guest has the card open.</summary>
    internal TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The device's rate, which the guest's card names as the one the host prefers.</summary>
    public int PreferredRate => _backend.PreferredRate;

    /// <summary>A gain for everything played, from 0 to 1 (the guest's card has no volume control of its own).</summary>
    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set
        {
            Volatile.Write(ref _volume, Math.Clamp(value, 0f, 1f));
            if (Volatile.Read(ref _pump) is { } pump) pump.Volume = Volume;
        }
    }

    /// <summary>The device and what happened on the way to it.</summary>
    public HostAudioStatistics Statistics
    {
        get
        {
            var device = _device;
            var pump = Volatile.Read(ref _pump);
            return new HostAudioStatistics(_backend.Name, device is not null, device?.Format.Rate ?? 0, device?.Format.Channels ?? 0,
                device?.Latency ?? TimeSpan.Zero, pump?.Underruns ?? 0, Interlocked.Read(ref _dropped) + (pump?.Cut ?? 0), (pump?.Adjust ?? 0) * 1e6,
                Interlocked.Read(ref _deviceErrors));
        }
    }

    // ---- ISoundSink: the kernel's thread ----

    public void OnStateChanged(SoundState state, SoundEvent change)
    {
        // (the stream as it is now, for a device that opens later; then the change, for a device that runs)
        _format = change == SoundEvent.Close ? null : state.Format ?? _format;
        _info = _format is { } current ? new StreamInfo(current, state.Running) : null;
        bool running = Volatile.Read(ref _state) == Running;
        switch (change)
        {
            case SoundEvent.Open:
                _guestOpen = true;
                EnsureDevice();
                break;
            case SoundEvent.Prepare:
                if (running && state.Format is { } f) _queue.WriteFormat(f);
                EnsureDevice();
                break;
            case SoundEvent.Start:
                if (running)
                {
                    // (the format again: a ring emptied since has it)
                    if (_format is { } format) _queue.WriteFormat(format);
                    _queue.WriteStart();
                }
                EnsureDevice();
                break;
            case SoundEvent.Drain:
                if (running) _queue.WriteDrain();
                break;
            case SoundEvent.Stop:
                if (running) _queue.WriteDrop();
                break;
            case SoundEvent.Close:
                if (running) _queue.WriteDrop();
                _guestOpen = false;
                long ticket = Interlocked.Increment(ref _closeTicket);
                _control.PostAfter(IdleClose, () => CloseIfIdle(ticket));
                break;
        }
    }

    public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
    {
        int frames = pcm.Length / format.FrameBytes;
        if (Volatile.Read(ref _state) != Running || !_queue.WritePcm(pcm))
        {
            Interlocked.Add(ref _dropped, frames);
            return 0;
        }
        // What is queued after this chunk, as the guest's delay: the ring, the resampler and the device
        double queued = (double)_queue.PcmBytes / format.FrameBytes + (Volatile.Read(ref _pump)?.Buffered ?? 0);
        if (_device is { } device) queued += device.Latency.TotalSeconds * format.Rate;
        return (int)Math.Min(int.MaxValue, queued);
    }

    /// <summary>Has the device opened, unless it is open or opening (the kernel's thread: only a post).</summary>
    private void EnsureDevice()
    {
        if (Interlocked.CompareExchange(ref _state, Opening, Closed) == Closed
            || Interlocked.CompareExchange(ref _state, Opening, Failed) == Failed)
        {
            _control.Post(Open);
        }
        Interlocked.Increment(ref _closeTicket); // (no idle close while the guest uses the card)
    }

    // ---- The control thread's ----

    private void Open()
    {
        if (_stream is not null)
        {
            Volatile.Write(ref _state, Running);
            return;
        }
        IAudioStream stream;
        try
        {
            stream = _backend.OpenOutput(Period, OnDeviceError);
        }
        catch (Exception ex)
        {
            // (tried again at the guest's next open, prepare or start: logged once until it works)
            Fail(_failLogged ? null : $"[audio] {_backend.Name}: the output device cannot be opened, the guest's sound is dropped: {ex.Message}");
            _failLogged = true;
            return;
        }
        var format = stream.Format;
        // The ring is empty and nothing writes it (the state is Opening) when the pump takes it; the kernel's thread
        // writes from Running on, and the pump begins with the stream as it is after that, so that a change in
        // between is in the ring or in the stream's state, or both (which does no harm)
        _queue.Clear();
        _queue.TakeClear();
        var pump = new OutputPump(_queue, format.Rate, format.Channels, _options.TargetLatency) { Volume = Volume };
        Volatile.Write(ref _state, Running);
        var info = _info;
        pump.Begin(info?.Format, info?.Running == true);
        _stream = stream;
        Volatile.Write(ref _pump, pump);
        try
        {
            stream.Start(new RenderHandler(pump.Render));
        }
        catch (Exception ex)
        {
            // AudioQueue may accept a device UID but reject it at start.
            // A failed stream must not be reused on the guest's next open.
            Interlocked.Increment(ref _deviceErrors);
            Fail(_failLogged ? null : $"[audio] {_backend.Name}: the output device cannot start: {ex.Message}");
            _failLogged = true;
            CloseDevice();
            return;
        }
        _failLogged = false;
        // (the statistics have the device as open from here: once its thread has the handler, not from Running on)
        _device = new DeviceInfo(format, stream.Latency);
        _trace($"[audio] {_backend.Name}: output {format.Rate} Hz, {format.Channels} ch, {stream.Latency.TotalMilliseconds:F0} ms");
    }

    private void OnDeviceError(Exception ex)
    {
        Interlocked.Increment(ref _deviceErrors);
        _control.Post(() =>
        {
            Fail($"[audio] {_backend.Name}: the output device failed: {ex.Message}");
            CloseDevice();
            if (_guestOpen) _control.PostAfter(Retry, () =>
            {
                if (_guestOpen && Interlocked.CompareExchange(ref _state, Opening, Failed) == Failed) Open();
            });
        });
    }

    private void Fail(string? message)
    {
        Volatile.Write(ref _state, Failed);
        if (message is not null) _log(message);
    }

    private void CloseIfIdle(long ticket)
    {
        if (_guestOpen || Interlocked.Read(ref _closeTicket) != ticket) return;
        Volatile.Write(ref _state, Closed);
        CloseDevice();
    }

    private void CloseDevice()
    {
        var stream = _stream;
        _stream = null;
        Volatile.Write(ref _pump, null);
        _device = null;
        stream?.Dispose();
    }

    /// <summary>Closes the device.</summary>
    public void Dispose()
    {
        _control.Post(() =>
        {
            Volatile.Write(ref _state, Closed);
            CloseDevice();
        });
        _control.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A host audio device's state and counters (<see cref="HostAudioOutput.Statistics"/>, <see cref="HostAudioInput.Statistics"/>).</summary>
/// <param name="Backend">The host's audio system: "wasapi", "audioqueue", "pulse" or "alsa".</param>
/// <param name="DeviceOpen">The device is open now.</param>
/// <param name="DeviceRate">The device's rate (0 while it is not open).</param>
/// <param name="DeviceChannels">The device's channels.</param>
/// <param name="DeviceLatency">What the device holds beyond what this side holds.</param>
/// <param name="Underruns">Times the guest's sound ran out while it played (output), or the guest asked for more than there was (input).</param>
/// <param name="DroppedFrames">Guest frames dropped: no device, or no room.</param>
/// <param name="DriftPpm">The current correction of the ratio, in parts per million (the clocks' difference, once it settled).</param>
/// <param name="DeviceErrors">Times the device failed while open.</param>
public sealed record HostAudioStatistics(string Backend, bool DeviceOpen, int DeviceRate, int DeviceChannels, TimeSpan DeviceLatency,
    long Underruns, long DroppedFrames, double DriftPpm, long DeviceErrors);
