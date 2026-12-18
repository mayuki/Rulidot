using Rulidot.Devices;

namespace Rulidot.Audio.Processing;

/// <summary>
/// The device's side of recording, called on the device's thread with every period it captured
/// (<see cref="Capture"/>): the device's channels to the guest's, resampled to the guest's rate with the ratio that
/// keeps the ring's fill at its target (the guest reads by its clock, the device writes by its own), converted to the
/// guest's format and written to the ring that the kernel's thread reads (<see cref="CaptureReader"/>).
/// </summary>
internal sealed class InputPump
{
    private readonly ByteRing _ring;
    private readonly SoundFormat _guest;
    private readonly int _deviceChannels;
    private readonly double _nominalStep;
    private readonly Resampler _resampler;
    private readonly DriftController _drift;
    private float[] _mapped = new float[4096];
    private float[] _resampled = new float[4096];
    private byte[] _bytes = new byte[8192];
    private long _dropped;

    public InputPump(ByteRing ring, SoundFormat guest, int deviceRate, int deviceChannels, TimeSpan target)
    {
        _ring = ring;
        _guest = guest;
        _deviceChannels = deviceChannels;
        _nominalStep = (double)deviceRate / guest.Rate;
        _resampler = new Resampler(guest.Channels, _nominalStep);
        _drift = new DriftController(Math.Max(1, target.TotalSeconds * guest.Rate));
    }

    /// <summary>Guest frames that did not fit the ring (the guest did not read them).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public double Adjust => _drift.Adjust;

    public void Capture(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / _deviceChannels;
        if (frames == 0) return;
        if (_mapped.Length < frames * _guest.Channels) _mapped = new float[frames * _guest.Channels * 2];
        OutputPump.MapChannels(interleaved[..(frames * _deviceChannels)], _deviceChannels, _mapped.AsSpan(0, frames * _guest.Channels), _guest.Channels);
        _resampler.Push(_mapped.AsSpan(0, frames * _guest.Channels));

        double adjust = _drift.Update((double)_ring.Used / _guest.FrameBytes);
        _resampler.Step = _nominalStep * (1 + adjust);

        int outFrames = _resampler.Available + 1;
        if (_resampled.Length < outFrames * _guest.Channels) _resampled = new float[outFrames * _guest.Channels * 2];
        int made = _resampler.Pull(_resampled.AsSpan(0, outFrames * _guest.Channels));
        int bytes = made * _guest.FrameBytes;
        if (_bytes.Length < bytes) _bytes = new byte[bytes * 2];
        Pcm.FromFloat(_resampled.AsSpan(0, made * _guest.Channels), _guest.Sample, _bytes);
        if (!_ring.TryWrite(_bytes.AsSpan(0, bytes))) Interlocked.Add(ref _dropped, made);
    }
}

/// <summary>
/// The kernel's side of recording: whole frames out of the ring the device's thread fills, paced as upstream's capture
/// (sound-in-ring.ts): nothing until the ring holds the target, the oldest skipped past the most it may hold (a guest
/// that stalled does not hear the past), and priming again when it runs dry.
/// </summary>
internal sealed class CaptureReader(ByteRing ring, SoundFormat format, TimeSpan target, TimeSpan most)
{
    private readonly int _target = Math.Max(1, (int)(target.TotalSeconds * format.Rate));
    private readonly int _most = Math.Max(2, (int)(most.TotalSeconds * format.Rate));
    private bool _primed;

    public SoundFormat Format => format;
    public long Underruns { get; private set; }
    public long Skipped { get; private set; }

    /// <summary>Copies up to <c>pcm.Length / FrameBytes</c> frames; returns how many.</summary>
    public int Read(Span<byte> pcm)
    {
        int fb = format.FrameBytes;
        int available = ring.Used / fb;
        if (available > _most)
        {
            int skip = available - _target;
            ring.Skip(skip * fb);
            Skipped += skip;
            available = _target;
        }
        if (!_primed)
        {
            if (available < _target) return 0;
            _primed = true;
        }
        int want = pcm.Length / fb;
        int take = Math.Min(available, want);
        if (take < want)
        {
            _primed = false;
            Underruns++;
        }
        return ring.Read(pcm[..(take * fb)]) / fb;
    }
}
