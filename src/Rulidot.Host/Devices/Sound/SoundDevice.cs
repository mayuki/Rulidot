using System.Diagnostics;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>
/// The host's end of kwsnd, upstream's sound card driver (ALSA card 0 "kwsnd", <c>hw:0,0</c>, with OSS's
/// <c>/dev/dsp</c>; docs/sound.md; upstream js/core/sound.ts). The kernel plays and records by its own clock: an
/// hrtimer every 2 to 10 ms hands the frames due to <c>wasm_driver_sound_write</c> and asks for those due of
/// <c>wasm_driver_sound_read</c>, and reports each change of a stream (open, prepare, start, stop, close). Every import
/// is made on CPU 0's kernel thread (on the SMP kernel too: kwsnd defers what other CPUs do to CPU 0) and none blocks:
/// the PCM goes to <see cref="SoundOptions.Output"/> and comes from <see cref="SoundOptions.Input"/> as spans over the
/// guest's memory, and nothing they throw reaches the kernel.
/// </summary>
public sealed class SoundDevice
{
    private const int ENODEV = 19;
    // wasm_driver_sound_init's answer: the preferred rate, and this bit when the card has a capture substream
    internal const long InitCapture = 1L << 30;
    // The formats a prepare may name (kwsnd's are within these)
    private const int MinRate = 1000, MaxRate = 384_000;

    private readonly Func<LinearMemory> _memory;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _logged = [];

    // The streams' state: changed on the kernel's thread (under _gate, for readers on other threads); the kernel's
    // own reads (Write, Read) take the fields as they are, since only that thread changes them
    private SoundState _playback;
    private SoundState _capture;
    private SoundFormat? _playbackFormat;
    private SoundFormat? _captureFormat;
    private bool _captureRunning;
    // Whether each stream holds the timer's resolution (TimerResolution, Windows)
    private bool _playbackTimer, _captureTimer;

    // Counters (read under _gate by Statistics)
    private long _opens, _starts, _stops, _chunks, _frames;
    private long _captureOpens, _captureStarts, _captureStops, _captureFrames, _silentFrames;
    // MaxLag: when the stream started and the frames received since
    private long _startTimestamp, _received;
    private double _maxLagSeconds;

    internal SoundDevice(SoundOptions options, Func<LinearMemory> memory, Action<string> log)
    {
        Options = options;
        _memory = memory;
        _log = log;
    }

    /// <summary>What the machine was given.</summary>
    public SoundOptions Options { get; }

    /// <summary>The card has a capture substream (<see cref="SoundOptions.Input"/>).</summary>
    public bool HasCapture => Options.Input is not null;

    /// <summary>The kernel asked for the card (<c>wasm_driver_sound_init</c>); false for a kernel without kwsnd, or before it booted that far.</summary>
    public bool Probed { get; private set; }

    /// <summary>The playback stream.</summary>
    public SoundState Playback
    {
        get { lock (_gate) return _playback; }
    }

    /// <summary>The capture stream (<see cref="SoundState.Closed"/> without <see cref="HasCapture"/>).</summary>
    public SoundState Capture
    {
        get { lock (_gate) return _capture; }
    }

    /// <summary>The playback stream's counters.</summary>
    public SoundStatistics Statistics
    {
        get
        {
            lock (_gate) return new(_opens, _starts, _stops, _chunks, _frames, TimeSpan.FromSeconds(_maxLagSeconds));
        }
    }

    /// <summary>The capture stream's counters.</summary>
    public SoundCaptureStatistics CaptureStatistics
    {
        get
        {
            lock (_gate) return new(_captureOpens, _captureStarts, _captureStops, _captureFrames, _silentFrames);
        }
    }

    /// <summary>The rate the card's long name gives: the options', else the sink's.</summary>
    private int PreferredRate()
    {
        if (Options.PreferredRate > 0) return Options.PreferredRate;
        try
        {
            return Options.Output?.PreferredRate ?? 0;
        }
        catch (Exception ex)
        {
            LogOnce("rate", $"[sound] the sink's PreferredRate failed: {ex.Message}");
            return 0;
        }
    }

    // ---- The imports ----

    /// <summary>wasm_driver_sound_init(): the probe. The preferred rate, with <see cref="InitCapture"/> for a capture substream.</summary>
    internal long Init()
    {
        Probed = true;
        int rate = PreferredRate();
        return (rate is > 0 and < 1_000_000 ? (long)rate : 0L) | (HasCapture ? InitCapture : 0L);
    }

    /// <summary>wasm_driver_sound_event(event, rate, channels, format): the playback stream changed.</summary>
    internal void PlaybackEvent(int ev, int rate, int channels, int format)
    {
        if (Parse(ev, rate, channels, format) is { } parsed) ApplyPlayback(parsed.Change, parsed.Format, count: true);
    }

    /// <summary>wasm_driver_sound_capture_event(event, rate, channels, format): the capture stream changed.</summary>
    internal void CaptureEvent(int ev, int rate, int channels, int format)
    {
        if (Parse(ev, rate, channels, format) is { } parsed) ApplyCapture(parsed.Change, parsed.Format, count: true);
    }

    private void ApplyPlayback(SoundEvent change, SoundFormat? format, bool count)
    {
        SoundState state;
        lock (_gate)
        {
            state = _playback = Next(_playback, change, format);
            _playbackFormat = state.Format;
            HoldTimer(ref _playbackTimer, state.Running);
            if (change == SoundEvent.Start)
            {
                _startTimestamp = Stopwatch.GetTimestamp();
                _received = 0;
            }
            if (count)
            {
                switch (change)
                {
                    case SoundEvent.Open: _opens++; break;
                    case SoundEvent.Start: _starts++; break;
                    case SoundEvent.Stop: _stops++; break;
                }
            }
        }
        if (Options.Output is { } sink) Notify(sink.OnStateChanged, state, change, "the sink's OnStateChanged");
    }

    private void ApplyCapture(SoundEvent change, SoundFormat? format, bool count)
    {
        SoundState state;
        lock (_gate)
        {
            state = _capture = Next(_capture, change, format);
            _captureFormat = state.Format;
            _captureRunning = state.Running;
            HoldTimer(ref _captureTimer, state.Running);
            if (count)
            {
                switch (change)
                {
                    case SoundEvent.Open: _captureOpens++; break;
                    case SoundEvent.Start: _captureStarts++; break;
                    case SoundEvent.Stop: _captureStops++; break;
                }
            }
        }
        if (Options.Input is { } source) Notify(source.OnStateChanged, state, change, "the source's OnStateChanged");
    }

    /// <summary>
    /// wasm_driver_sound_write(buf, bytes): PCM the guest played. Returns the frames the sink says are still queued
    /// after it, or 0.
    /// </summary>
    internal long Write(long buffer, long bytes)
    {
        if (_playbackFormat is not { } f || bytes <= 0) return 0;
        long frames = Math.Min(bytes, int.MaxValue) / f.FrameBytes;
        if (frames == 0 || !TryGuest(buffer, frames * f.FrameBytes, out var memory)) return 0;
        lock (_gate)
        {
            if (_startTimestamp != 0)
            {
                double lag = Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds - (double)_received / f.Rate;
                if (lag > _maxLagSeconds) _maxLagSeconds = lag;
            }
            _received += frames;
            _chunks++;
            _frames += frames;
        }
        if (Options.Output is not { } sink) return 0;
        int queued;
        try
        {
            queued = sink.Write(memory.GetSpan((ulong)buffer, (int)(frames * f.FrameBytes)), f);
        }
        catch (Exception ex)
        {
            LogOnce("write", $"[sound] the sink's Write failed: {ex.Message}");
            return 0;
        }
        return Math.Max(0, queued);
    }

    /// <summary>
    /// wasm_driver_sound_read(buf, bytes): recording for the guest. Returns the bytes of the whole frames the source
    /// wrote; the kernel fills the rest with silence.
    /// </summary>
    internal long Read(long buffer, long bytes)
    {
        if (_captureFormat is not { } f || !_captureRunning || bytes <= 0) return 0;
        long frames = Math.Min(bytes, int.MaxValue) / f.FrameBytes;
        if (frames == 0 || !TryGuest(buffer, frames * f.FrameBytes, out var memory)) return 0;
        int got = 0;
        if (Options.Input is { } source)
        {
            try
            {
                got = Math.Clamp(source.Read(memory.GetSpan((ulong)buffer, (int)(frames * f.FrameBytes)), f), 0, (int)frames);
            }
            catch (Exception ex)
            {
                LogOnce("read", $"[sound] the source's Read failed: {ex.Message}");
                got = 0;
            }
        }
        lock (_gate)
        {
            _captureFrames += frames;
            _silentFrames += frames - got;
        }
        return (long)got * f.FrameBytes;
    }

    /// <summary>The kernel has ended: the streams hold the timer's resolution no longer (the sink and source are the application's to dispose).</summary>
    internal void Close()
    {
        lock (_gate)
        {
            HoldTimer(ref _playbackTimer, false);
            HoldTimer(ref _captureTimer, false);
        }
    }

    private static void HoldTimer(ref bool holds, bool running)
    {
        if (running == holds) return;
        holds = running;
        if (running) TimerResolution.Acquire();
        else TimerResolution.Release();
    }

    // ---- Snapshots ----

    /// <summary>The playback stream for a snapshot.</summary>
    internal SoundSnapshot SaveState()
    {
        lock (_gate) return new SoundSnapshot(Probed, _playback);
    }

    /// <summary>The capture stream for a snapshot, or null without a capture substream.</summary>
    internal SoundSnapshot? SaveCaptureState()
    {
        if (!HasCapture) return null;
        lock (_gate) return new SoundSnapshot(Probed, _capture);
    }

    /// <summary>
    /// Takes the streams of a snapshot before the restored kernel runs: the state, and the sink and source are told it
    /// as though the program had just opened, prepared and started the stream, so that they get ready for it.
    /// </summary>
    internal void RestoreState(SoundSnapshot? playback, SoundSnapshot? capture)
    {
        Probed = playback?.Probed == true || capture?.Probed == true;
        if (playback is { State: var p })
        {
            foreach (var (state, change) in Replay(p)) ApplyPlayback(change, state.Format, count: false);
        }
        if (capture is { State: var c } && HasCapture)
        {
            foreach (var (state, change) in Replay(c)) ApplyCapture(change, state.Format, count: false);
        }
    }

    /// <summary>The events that lead from a closed stream to <paramref name="saved"/> (upstream's replay()).</summary>
    private static IEnumerable<(SoundState State, SoundEvent Change)> Replay(SoundState saved)
    {
        if (!saved.Open) yield break;
        yield return (new SoundState(true, false, null), SoundEvent.Open);
        if (saved.Format is not { } f) yield break;
        yield return (new SoundState(true, false, f), SoundEvent.Prepare);
        if (saved.Running) yield return (new SoundState(true, true, f), SoundEvent.Start);
    }

    // ---- Helpers ----

    /// <summary>
    /// An event as the kernel gives it: 0 close, 1 open, 2 prepare (with the format), 3 start, 4 stop (rate 1: the end
    /// of a drain). Null for an unknown event or a format this host does not take (logged once).
    /// </summary>
    private (SoundEvent Change, SoundFormat? Format)? Parse(int ev, int rate, int channels, int format)
    {
        switch (ev)
        {
            case 0: return (SoundEvent.Close, null);
            case 1: return (SoundEvent.Open, null);
            case 2:
                if (format is not ((int)SoundSampleFormat.U8 or (int)SoundSampleFormat.S16LE) || channels is < 1 or > 2 || rate is < MinRate or > MaxRate)
                {
                    LogOnce("format", $"[sound] unexpected format: rate {rate}, {channels} channels, format {format}");
                    return null;
                }
                return (SoundEvent.Prepare, new SoundFormat(rate, channels, (SoundSampleFormat)format));
            case 3: return (SoundEvent.Start, null);
            case 4: return (rate == 1 ? SoundEvent.Drain : SoundEvent.Stop, null);
            default: return null;
        }
    }

    /// <summary>The state after a change: open and close clear the format, prepare sets it, start runs the stream and anything else stops it.</summary>
    private static SoundState Next(SoundState current, SoundEvent change, SoundFormat? format) => new(
        Open: change != SoundEvent.Close,
        Running: change == SoundEvent.Start,
        Format: change switch
        {
            SoundEvent.Prepare => format,
            SoundEvent.Open or SoundEvent.Close => null,
            _ => current.Format,
        });

    private void Notify(Action<SoundState, SoundEvent> handler, SoundState state, SoundEvent change, string what)
    {
        try
        {
            handler(state, change);
        }
        catch (Exception ex)
        {
            LogOnce(what, $"[sound] {what} failed: {ex.Message}");
        }
    }

    /// <summary>Whether [buffer, buffer + length) is in the guest's memory.</summary>
    private bool TryGuest(long buffer, long length, out LinearMemory memory)
    {
        memory = _memory();
        return buffer >= 0 && (ulong)buffer + (ulong)length <= memory.Size;
    }

    /// <summary>Logs a failure once per kind: the imports are called hundreds of times a second.</summary>
    private void LogOnce(string kind, string message)
    {
        lock (_logged)
        {
            if (!_logged.Add(kind)) return;
        }
        _log(message);
    }
}
