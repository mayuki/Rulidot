using Rulidot.Devices;

namespace Rulidot.Audio.Processing;

/// <summary>
/// The device's side of playback, called on the device's thread for every period it wants filled
/// (<see cref="Render"/>): it reads the queue's records in order, converts the guest's PCM to floats in the device's
/// channels, and resamples it to the device's rate with the ratio <see cref="DriftController"/> keeps the queue's fill
/// at its target by. A stream starts once the target is queued (or its end is), so one late tick of the guest is not
/// a crackle; running dry is an underrun, after which it primes again.
/// </summary>
internal sealed class OutputPump
{
    private enum Mode { Idle, Priming, Playing, Draining }

    // The most guest frames converted at once
    private const int ChunkFrames = 1024;

    private readonly PlaybackQueue _queue;
    private readonly int _deviceRate, _deviceChannels;
    private readonly double _targetSeconds;
    private readonly DriftController _drift;
    private SoundFormat? _format;
    private Resampler? _resampler;
    private double _nominalStep;
    private Mode _mode;
    private int _pcmRemaining; // bytes of the current PCM record not read yet
    private int _dropsSeen, _drainsSeen;
    private readonly byte[] _bytes = new byte[ChunkFrames * 4];
    private readonly float[] _decoded = new float[ChunkFrames * 2];
    private float[] _mapped;

    // Published for the producer's thread and the statistics
    private long _underruns, _cut;
    private double _buffered;
    private double _adjust;

    /// <summary>
    /// A pump for a ring that is empty and that its producer does not write yet (the device is being opened): the
    /// drops and drains it counts so far are none of this pump's.
    /// </summary>
    public OutputPump(PlaybackQueue queue, int deviceRate, int deviceChannels, TimeSpan target)
    {
        _queue = queue;
        _deviceRate = deviceRate;
        _deviceChannels = deviceChannels;
        _targetSeconds = target.TotalSeconds;
        _drift = new DriftController(Math.Max(1, target.TotalSeconds * deviceRate));
        _mapped = new float[ChunkFrames * deviceChannels];
        _dropsSeen = queue.Drops;
        _drainsSeen = queue.Drains;
    }

    /// <summary>
    /// Where the device opens in the middle of a stream (its format's record went by before): the stream's format,
    /// and whether it runs (then what comes is primed and played). Before the device's thread starts.
    /// </summary>
    public void Begin(SoundFormat? format, bool running)
    {
        if (format is not { } f) return;
        if (f != _format) SetFormat(f);
        if (running) _mode = Mode.Priming;
    }

    private void SetFormat(SoundFormat f)
    {
        _format = f;
        _nominalStep = (double)f.Rate / _deviceRate;
        _resampler = new Resampler(_deviceChannels, _nominalStep);
    }

    /// <summary>A gain applied to everything played (0 to 1).</summary>
    public float Volume { get; set; } = 1;

    public long Underruns => Interlocked.Read(ref _underruns);

    /// <summary>Guest frames skipped to bring a queue far above its target back to it (the device stalled, or took a large block).</summary>
    public long Cut => Interlocked.Read(ref _cut);

    /// <summary>Guest frames the resampler holds (for the queue's report to the guest).</summary>
    public double Buffered => Volatile.Read(ref _buffered);

    /// <summary>The current correction of the ratio (relative).</summary>
    public double Adjust => Volatile.Read(ref _adjust);

    /// <summary>Fills <paramref name="output"/> (interleaved frames of the device's channels).</summary>
    public void Render(Span<float> output)
    {
        int frames = output.Length / _deviceChannels;
        int done = 0;
        if (_queue.TakeClear())
        {
            _queue.Clear();
            _pcmRemaining = 0;
            Stop();
        }
        SkipDropped();
        while (done < frames)
        {
            switch (_mode)
            {
                case Mode.Idle:
                    // Changes of the stream until PCM comes, or nothing does
                    if (!NextRecord(out bool pcm)) goto Silence;
                    if (pcm) _mode = Mode.Priming; // (PCM without a start: as after one)
                    continue;
                case Mode.Priming:
                    if (_resampler is null)
                    {
                        // (PCM of no known format is not played: Feed skips it)
                        if (!Feed()) _mode = Mode.Idle;
                        continue;
                    }
                    // Until the target is queued, or the stream's end is (a drain the producer wrote, not met yet)
                    if (QueuedFrames() < _targetSeconds * _format!.Value.Rate && _drainsSeen >= _queue.Drains) goto Silence;
                    _mode = Mode.Playing;
                    continue;
                default: // Playing, Draining
                    done += _resampler!.Pull(output[(done * _deviceChannels)..(frames * _deviceChannels)]);
                    if (done == frames) continue;
                    if (_mode == Mode.Draining)
                    {
                        _mode = Mode.Idle;
                        continue;
                    }
                    if (Feed()) continue;
                    // No PCM next: the stream's end or another change, or an underrun
                    if (NextRecord(out _)) continue;
                    Interlocked.Increment(ref _underruns);
                    _mode = Mode.Priming;
                    goto Silence;
            }
        }
        goto Done;
    Silence:
        output[(done * _deviceChannels)..(frames * _deviceChannels)].Clear();
    Done:
        float volume = Volume;
        if (volume != 1) foreach (ref float v in output) v *= volume;
        if (_resampler is not null && _mode == Mode.Playing)
        {
            CutBack();
            double adjust = _drift.Update(QueuedFrames() * _deviceRate / _format!.Value.Rate);
            _resampler.Step = _nominalStep * (1 + adjust);
            Volatile.Write(ref _adjust, adjust);
        }
        Volatile.Write(ref _buffered, _resampler?.Buffered ?? 0);
    }

    /// <summary>
    /// Skips the oldest PCM of a queue that holds four times its target and at least 100 ms more (a device that stalled
    /// or took a large block at once: the drift control's few hundredths of a percent would take minutes to bring it
    /// back), down to the target, so that the delay stays bounded. Stops at a change of the stream.
    /// </summary>
    private void CutBack()
    {
        var f = _format!.Value;
        double target = _targetSeconds * f.Rate;
        double excess = QueuedFrames() - target;
        if (QueuedFrames() < Math.Max(4 * target, target + 0.1 * f.Rate)) return;
        long skipped = 0;
        while (excess >= 1)
        {
            if (_pcmRemaining == 0)
            {
                if (!_queue.Ring.TryPeekType(out var type) || type != RecordType.Pcm) break;
                _queue.TryReadHeader(out _, out _pcmRemaining);
            }
            int bytes = (int)Math.Min(_pcmRemaining, (long)excess * f.FrameBytes);
            bytes -= bytes % f.FrameBytes;
            if (bytes == 0) break;
            _queue.SkipPcm(bytes);
            _pcmRemaining -= bytes;
            excess -= bytes / f.FrameBytes;
            skipped += bytes / f.FrameBytes;
        }
        if (skipped == 0) return;
        Interlocked.Add(ref _cut, skipped);
        _drift.Restart();
    }

    /// <summary>Guest frames queued: in the ring and in the resampler.</summary>
    private double QueuedFrames() => (double)_queue.PcmBytes / _format!.Value.FrameBytes + _resampler!.Buffered;

    /// <summary>Converts the next chunk of the current PCM record into the resampler; false if there is no PCM next.</summary>
    private bool Feed()
    {
        if (_pcmRemaining == 0)
        {
            if (!_queue.Ring.TryPeekType(out var type) || type != RecordType.Pcm) return false;
            _queue.TryReadHeader(out _, out _pcmRemaining);
            if (_format is null)
            {
                // (PCM of no known format: not to be played)
                _queue.SkipPcm(_pcmRemaining);
                _pcmRemaining = 0;
                return true;
            }
        }
        var f = _format!.Value;
        int frames = Math.Min(ChunkFrames, _pcmRemaining / f.FrameBytes);
        if (frames == 0)
        {
            _queue.SkipPcm(_pcmRemaining);
            _pcmRemaining = 0;
            return true;
        }
        int bytes = frames * f.FrameBytes;
        _queue.ReadPcm(_bytes.AsSpan(0, bytes));
        _pcmRemaining -= bytes;
        if (_pcmRemaining < f.FrameBytes && _pcmRemaining > 0)
        {
            _queue.SkipPcm(_pcmRemaining);
            _pcmRemaining = 0;
        }
        int samples = Pcm.ToFloat(_bytes.AsSpan(0, bytes), f.Sample, _decoded);
        MapChannels(_decoded.AsSpan(0, samples), f.Channels, _mapped.AsSpan(0, frames * _deviceChannels), _deviceChannels);
        _resampler!.Push(_mapped.AsSpan(0, frames * _deviceChannels));
        return true;
    }

    /// <summary>
    /// Takes the next record if it is not PCM (a change of the stream), or tells that PCM is next. False if the ring has
    /// nothing.
    /// </summary>
    private bool NextRecord(out bool pcm)
    {
        pcm = false;
        if (_pcmRemaining > 0)
        {
            pcm = true;
            return true;
        }
        if (!_queue.Ring.TryPeekType(out var type)) return false;
        if (type == RecordType.Pcm)
        {
            pcm = true;
            return true;
        }
        _queue.TryReadHeader(out _, out int length);
        switch (type)
        {
            case RecordType.Format:
                var f = _queue.ReadFormat();
                if (f != _format) SetFormat(f);
                break;
            case RecordType.Start:
                if (_mode is Mode.Idle or Mode.Draining && _resampler is not null)
                {
                    if (_mode == Mode.Idle) _resampler.Reset();
                    _drift.Restart();
                    _mode = Mode.Priming;
                }
                break;
            case RecordType.Drain:
                _drainsSeen++;
                if (_resampler is not null && _mode is Mode.Playing or Mode.Priming)
                {
                    // (the last frames come out of the filter after half its length of silence)
                    _resampler.PushSilence(Resampler.Taps);
                    _mode = Mode.Draining;
                }
                break;
            case RecordType.Drop:
                _dropsSeen++;
                Stop();
                break;
            default:
                _queue.Ring.Skip(length);
                break;
        }
        return true;
    }

    /// <summary>Skips the records written before a drop the producer asked for, up to the drop's record.</summary>
    private void SkipDropped()
    {
        while (_dropsSeen < _queue.Drops)
        {
            if (_pcmRemaining > 0)
            {
                _pcmRemaining -= _queue.SkipPcm(_pcmRemaining);
                if (_pcmRemaining > 0) return;
            }
            if (!_queue.Ring.TryPeekType(out var type)) return; // (the drop's record is not there yet)
            if (type == RecordType.Pcm)
            {
                _queue.TryReadHeader(out _, out _pcmRemaining);
                continue;
            }
            // (a format still applies after the drop; starts and drains before it are void)
            if (type is RecordType.Format or RecordType.Drop) NextRecord(out _);
            else
            {
                _queue.TryReadHeader(out var t, out int length);
                if (t == RecordType.Drain) _drainsSeen++;
                _queue.Ring.Skip(length);
            }
        }
    }

    /// <summary>Back to silence: what the resampler held is gone.</summary>
    private void Stop()
    {
        _mode = Mode.Idle;
        _resampler?.Reset();
        _drift.Restart();
    }

    /// <summary>The guest's channels (1 or 2) to the device's: mono to the first two, stereo to the front pair, anything to mono by the mean.</summary>
    internal static void MapChannels(ReadOnlySpan<float> input, int inChannels, Span<float> output, int outChannels)
    {
        int frames = input.Length / inChannels;
        if (inChannels == outChannels)
        {
            input[..(frames * inChannels)].CopyTo(output);
            return;
        }
        output[..(frames * outChannels)].Clear();
        for (int i = 0; i < frames; i++)
        {
            if (outChannels == 1)
            {
                float sum = 0;
                for (int c = 0; c < inChannels; c++) sum += input[i * inChannels + c];
                output[i] = sum / inChannels;
            }
            else
            {
                output[i * outChannels] = input[i * inChannels];
                output[i * outChannels + 1] = input[i * inChannels + Math.Min(1, inChannels - 1)];
            }
        }
    }
}
