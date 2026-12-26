namespace Rulidot.Devices;

/// <summary>The sample formats of the guest's sound card (rulidot-snd offers these two; the values are SNDRV_PCM_FORMAT_*'s).</summary>
public enum SoundSampleFormat
{
    /// <summary>Unsigned 8-bit, silence at 128 (SNDRV_PCM_FORMAT_U8).</summary>
    U8 = 1,
    /// <summary>Signed 16-bit little-endian (SNDRV_PCM_FORMAT_S16_LE).</summary>
    S16LE = 2,
}

/// <summary>An interleaved PCM format: frames of <see cref="Channels"/> samples (left, right) at <see cref="Rate"/> a second.</summary>
public readonly record struct SoundFormat(int Rate, int Channels, SoundSampleFormat Sample)
{
    /// <summary>The bytes of one sample.</summary>
    public int BytesPerSample => Sample is SoundSampleFormat.U8 ? 1 : 2;

    /// <summary>The bytes of one frame (<see cref="Channels"/> samples).</summary>
    public int FrameBytes => Channels * BytesPerSample;

    public override string ToString() => $"{Rate} Hz, {Channels} ch, {(Sample is SoundSampleFormat.U8 ? "U8" : "S16_LE")}";
}

/// <summary>A change of a stream of the guest's sound card, as the kernel reports it.</summary>
public enum SoundEvent
{
    /// <summary>A program opened the stream.</summary>
    Open,
    /// <summary>The program set the format (<see cref="SoundState.Format"/>).</summary>
    Prepare,
    /// <summary>The stream runs: playback is coming, or recording is asked for.</summary>
    Start,
    /// <summary>The stream stopped without draining: <c>snd_pcm_drop</c>, an underrun or overrun, a close while running.</summary>
    Stop,
    /// <summary>The stream stopped after playing out what it had (<c>snd_pcm_drain</c>).</summary>
    Drain,
    /// <summary>The program closed the stream.</summary>
    Close,
}

/// <summary>What a guest program is doing with a stream of the sound card.</summary>
/// <param name="Open">A program has the stream open.</param>
/// <param name="Running">The stream runs (between <see cref="SoundEvent.Start"/> and the stop).</param>
/// <param name="Format">The format, once the program prepared the stream; null before.</param>
public readonly record struct SoundState(bool Open, bool Running, SoundFormat? Format)
{
    /// <summary>A stream nobody has open.</summary>
    public static SoundState Closed => default;
}

/// <summary>
/// Where the guest's playback goes. Called on the kernel's thread (CPU 0), every 2 to 10 ms while a stream runs,
/// with the guest stopped until the call returns: copy what is needed, enqueue, return. Do not block, wait for a
/// device, open one or write a file here; do that on a thread of the sink's own.
/// </summary>
public interface ISoundSink
{
    /// <summary>The rate the host prefers (its device's), shown in the sound card's long name; 0 for none.</summary>
    int PreferredRate => 0;

    /// <summary>The playback stream changed.</summary>
    void OnStateChanged(SoundState state, SoundEvent change) { }

    /// <summary>
    /// PCM the guest played, whole frames of <paramref name="format"/> in order, over the guest's memory: valid during
    /// the call only. Returns the frames (at the stream's rate) still queued for output after it, which the guest's
    /// programs see as part of their delay (<c>snd_pcm_delay</c>), or 0 if unknown.
    /// </summary>
    int Write(ReadOnlySpan<byte> pcm, SoundFormat format);
}

/// <summary>
/// Where the guest's recording comes from. Called on the kernel's thread (CPU 0), every 2 to 10 ms while a capture
/// stream runs: copy what is there and return; never wait for more.
/// </summary>
public interface ISoundSource
{
    /// <summary>The capture stream changed.</summary>
    void OnStateChanged(SoundState state, SoundEvent change) { }

    /// <summary>
    /// Writes up to <c>pcm.Length / format.FrameBytes</c> whole frames of <paramref name="format"/> into
    /// <paramref name="pcm"/> (the guest's memory, valid during the call only) and returns how many. The guest gets
    /// silence for the rest, and the stream goes on.
    /// </summary>
    int Read(Span<byte> pcm, SoundFormat format);
}

/// <summary>The guest's sound card (rulidot-snd: ALSA card 0, <c>hw:0,0</c>, and OSS <c>/dev/dsp</c>; docs/sound.md).</summary>
public sealed record SoundOptions
{
    /// <summary>Where playback goes (<see cref="SoundSinks"/>, or the host's speakers from Rulidot.Audio); null drops it, the card still being there.</summary>
    public ISoundSink? Output { get; init; }

    /// <summary>Where recording comes from (<see cref="SoundSources"/>, or the host's microphone from Rulidot.Audio); null: the card has no capture substream.</summary>
    public ISoundSource? Input { get; init; }

    /// <summary>The rate in the card's long name ("Rulidot host audio, N Hz preferred"); 0 takes <see cref="Output"/>'s. Programs choose any rate from 8,000 to 48,000 Hz.</summary>
    public int PreferredRate { get; init; }
}

/// <summary>The playback stream's counters (<see cref="SoundDevice.Statistics"/>).</summary>
/// <param name="Opens">Opens of the stream.</param>
/// <param name="Starts">Starts, including restarts after an underrun.</param>
/// <param name="Stops">Stops that were not the end of a drain: underruns, drops, closes while running.</param>
/// <param name="Chunks">Calls that handed PCM over.</param>
/// <param name="Frames">Frames handed over.</param>
/// <param name="MaxLag">
/// The longest a player that started with a stream's first frames would have waited for more: the largest shortfall
/// of the frames received against the frames due by the host's clock since the stream started. A sink needs at least
/// this much queued to play without gaps.
/// </param>
public sealed record SoundStatistics(long Opens, long Starts, long Stops, long Chunks, long Frames, TimeSpan MaxLag);

/// <summary>The capture stream's counters (<see cref="SoundDevice.CaptureStatistics"/>).</summary>
/// <param name="Opens">Opens of the stream.</param>
/// <param name="Starts">Starts.</param>
/// <param name="Stops">Stops that were not the end of a drain: overruns, drops, closes while running.</param>
/// <param name="Frames">Frames the guest got.</param>
/// <param name="SilentFrames">Of those, frames of silence because the source had nothing.</param>
public sealed record SoundCaptureStatistics(long Opens, long Starts, long Stops, long Frames, long SilentFrames);
