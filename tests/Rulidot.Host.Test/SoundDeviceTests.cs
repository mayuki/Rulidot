using System.Buffers.Binary;
using System.Text.Json;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The host's end of kwsnd, called as the kernel calls its imports (docs/sound.md, The imports).</summary>
public sealed class SoundDeviceTests : IDisposable
{
    // The kernel's event numbers and formats
    private const int Close = 0, Open = 1, Prepare = 2, Start = 3, Stop = 4;
    private const int U8 = 1, S16 = 2;
    private const ulong Buffer = 0x1000;

    private readonly LinearMemory _memory = LinearMemory.TryAllocateGuarded(4) ?? LinearMemory.Allocate(4);
    private readonly List<string> _log = [];

    public void Dispose() => _memory.Dispose();

    private SoundDevice Create(ISoundSink? output = null, ISoundSource? input = null, int preferredRate = 0)
        => new(new SoundOptions { Output = output, Input = input, PreferredRate = preferredRate }, () => _memory, _log.Add);

    /// <summary>A sink that keeps what it is given and answers a fixed queue.</summary>
    private sealed class RecordingSink(int queued = 0, int preferredRate = 0) : ISoundSink
    {
        public List<(SoundState State, SoundEvent Change)> Changes { get; } = [];
        public List<(byte[] Pcm, SoundFormat Format)> Chunks { get; } = [];
        public int PreferredRate => preferredRate;
        public void OnStateChanged(SoundState state, SoundEvent change) => Changes.Add((state, change));
        public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
        {
            Chunks.Add((pcm.ToArray(), format));
            return queued;
        }
    }

    private sealed class ThrowingSink : ISoundSink
    {
        public void OnStateChanged(SoundState state, SoundEvent change) => throw new InvalidOperationException("state");
        public int Write(ReadOnlySpan<byte> pcm, SoundFormat format) => throw new InvalidOperationException("write");
    }

    /// <summary>A source that gives a fixed number of frames of 0x55 each time.</summary>
    private sealed class FixedSource(int frames) : ISoundSource
    {
        public List<SoundEvent> Changes { get; } = [];
        public void OnStateChanged(SoundState state, SoundEvent change) => Changes.Add(change);
        public int Read(Span<byte> pcm, SoundFormat format)
        {
            int n = Math.Min(frames, pcm.Length / format.FrameBytes);
            pcm[..(n * format.FrameBytes)].Fill(0x55);
            return n;
        }
    }

    [Fact]
    public void TheProbeAnswersThePreferredRateAndWhetherThereIsCapture()
    {
        var device = Create();
        Assert.False(device.Probed);
        Assert.Equal(0, device.Init());
        Assert.True(device.Probed);

        Assert.Equal(48000, Create(new RecordingSink(preferredRate: 48000)).Init());
        Assert.Equal(44100, Create(new RecordingSink(preferredRate: 48000), preferredRate: 44100).Init());
        Assert.Equal(SoundDevice.InitCapture | 48000, Create(new RecordingSink(preferredRate: 48000), SoundSources.Silence).Init());
        Assert.Equal(0, Create(new RecordingSink(preferredRate: 2_000_000)).Init());
    }

    [Fact]
    public void EventsMakeTheStateAndReachTheSinkInOrder()
    {
        var sink = new RecordingSink();
        var device = Create(sink);
        device.PlaybackEvent(Open, 0, 0, 0);
        Assert.Equal(new SoundState(true, false, null), device.Playback);
        device.PlaybackEvent(Prepare, 48000, 2, S16);
        var format = new SoundFormat(48000, 2, SoundSampleFormat.S16LE);
        Assert.Equal(new SoundState(true, false, format), device.Playback);
        device.PlaybackEvent(Start, 0, 0, 0);
        Assert.Equal(new SoundState(true, true, format), device.Playback);
        device.PlaybackEvent(Stop, 0, 0, 0); // an underrun
        device.PlaybackEvent(Start, 0, 0, 0);
        device.PlaybackEvent(Stop, 1, 0, 0); // the end of a drain
        Assert.Equal(new SoundState(true, false, format), device.Playback);
        device.PlaybackEvent(Close, 0, 0, 0);
        Assert.Equal(SoundState.Closed, device.Playback);

        Assert.Equal([SoundEvent.Open, SoundEvent.Prepare, SoundEvent.Start, SoundEvent.Stop, SoundEvent.Start, SoundEvent.Drain, SoundEvent.Close],
            sink.Changes.Select(c => c.Change));
        var stats = device.Statistics;
        Assert.Equal((1L, 2L, 1L), (stats.Opens, stats.Starts, stats.Stops));
    }

    [Fact]
    public void AFormatThisHostDoesNotTakeAndUnknownEventsAreIgnored()
    {
        var sink = new RecordingSink();
        var device = Create(sink);
        device.PlaybackEvent(Open, 0, 0, 0);
        device.PlaybackEvent(Prepare, 48000, 2, 3);   // not U8 or S16_LE
        device.PlaybackEvent(Prepare, 48000, 6, S16); // six channels
        device.PlaybackEvent(Prepare, 0, 2, S16);     // no rate
        device.PlaybackEvent(9, 0, 0, 0);
        Assert.Equal(new SoundState(true, false, null), device.Playback);
        Assert.Single(sink.Changes);
        Assert.Single(_log, l => l.Contains("unexpected format"));
    }

    [Fact]
    public void WriteHandsWholeFramesOfGuestMemoryToTheSink()
    {
        var sink = new RecordingSink(queued: 123);
        var device = Create(sink);
        _memory.Write(Buffer, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
        Assert.Equal(0, device.Write((long)Buffer, 9)); // not prepared yet
        device.PlaybackEvent(Open, 0, 0, 0);
        device.PlaybackEvent(Prepare, 8000, 2, S16);
        device.PlaybackEvent(Start, 0, 0, 0);

        Assert.Equal(123, device.Write((long)Buffer, 9)); // two frames of four bytes, and one byte left over
        var (pcm, format) = Assert.Single(sink.Chunks);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], pcm);
        Assert.Equal(new SoundFormat(8000, 2, SoundSampleFormat.S16LE), format);
        Assert.Equal(0, device.Write((long)Buffer, 3)); // less than a frame
        Assert.Equal((1L, 2L), (device.Statistics.Chunks, device.Statistics.Frames));
    }

    [Fact]
    public void WriteOutsideTheGuestsMemoryReachesNoSink()
    {
        var sink = new RecordingSink(queued: 5);
        var device = Create(sink);
        device.PlaybackEvent(Open, 0, 0, 0);
        device.PlaybackEvent(Prepare, 8000, 1, U8);
        Assert.Equal(0, device.Write((long)_memory.Size - 2, 4));
        Assert.Equal(0, device.Write(-1, 4));
        Assert.Equal(0, device.Write((long)Buffer, long.MaxValue));
        Assert.Equal(5, device.Write((long)_memory.Size - 4, 4)); // up to the last byte
        Assert.Single(sink.Chunks);
    }

    [Fact]
    public void ASinkThatThrowsIsLoggedOnceAndTheKernelGoesOn()
    {
        var device = Create(new ThrowingSink());
        device.PlaybackEvent(Open, 0, 0, 0);
        device.PlaybackEvent(Prepare, 8000, 1, U8);
        Assert.Equal(0, device.Write((long)Buffer, 100));
        Assert.Equal(0, device.Write((long)Buffer, 100));
        Assert.Single(_log, l => l.Contains("Write failed"));
        Assert.Single(_log, l => l.Contains("OnStateChanged failed"));
        Assert.Equal(200, device.Statistics.Frames);

        // A negative queue is none
        var negative = Create(new RecordingSink(queued: -7));
        negative.PlaybackEvent(Open, 0, 0, 0);
        negative.PlaybackEvent(Prepare, 8000, 1, U8);
        Assert.Equal(0, negative.Write((long)Buffer, 10));
    }

    [Fact]
    public void ReadGivesWhatTheSourceHasAndCountsTheSilence()
    {
        var source = new FixedSource(frames: 3);
        var device = Create(SoundSinks.Null, source);
        device.CaptureEvent(Open, 0, 0, 0);
        device.CaptureEvent(Prepare, 16000, 2, S16);
        Assert.Equal(0, device.Read((long)Buffer, 40)); // not running
        device.CaptureEvent(Start, 0, 0, 0);
        Assert.Equal(new SoundState(true, true, new SoundFormat(16000, 2, SoundSampleFormat.S16LE)), device.Capture);

        _memory.GetSpan(Buffer, 40).Clear();
        Assert.Equal(12, device.Read((long)Buffer, 40)); // 3 of 10 frames
        Assert.All(_memory.GetSpan(Buffer, 12).ToArray(), b => Assert.Equal(0x55, b));
        Assert.All(_memory.GetSpan(Buffer + 12, 28).ToArray(), b => Assert.Equal(0, b));
        Assert.Equal((10L, 7L), (device.CaptureStatistics.Frames, device.CaptureStatistics.SilentFrames));

        device.CaptureEvent(Stop, 0, 0, 0);
        Assert.Equal(0, device.Read((long)Buffer, 40));
        Assert.Equal([SoundEvent.Open, SoundEvent.Prepare, SoundEvent.Start, SoundEvent.Stop], source.Changes);
        // (playback is another stream)
        Assert.Equal(SoundState.Closed, device.Playback);
    }

    [Fact]
    public void ASnapshotKeepsTheStreamsAndARestoreReplaysThemToTheNewSink()
    {
        var device = Create(SoundSinks.Null, SoundSources.Silence);
        device.Init();
        device.PlaybackEvent(Open, 0, 0, 0);
        device.PlaybackEvent(Prepare, 44100, 2, S16);
        device.PlaybackEvent(Start, 0, 0, 0);
        device.CaptureEvent(Open, 0, 0, 0);

        var saved = new DeviceSnapshots { Sound = device.SaveState(), SoundIn = device.SaveCaptureState() };
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream)) saved.Write(json);
        var text = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"sound\":{\"state\":{\"open\":true,\"playing\":true,\"format\":{\"rate\":44100,\"channels\":2,\"format\":2,\"frameBytes\":4}}}", text);
        var read = DeviceSnapshots.Read(JsonDocument.Parse(stream.ToArray()).RootElement);
        Assert.Equal(saved.Sound, read.Sound);
        Assert.Equal(saved.SoundIn, read.SoundIn);
        Assert.Null(read.Mismatch(false, false, default, false, sound: true, soundIn: true));
        Assert.Contains("has a sound device", read.Mismatch(false, false, default, false));
        Assert.Contains("has a sound capture device", read.Mismatch(false, false, default, false, sound: true));

        var sink = new RecordingSink();
        var source = new FixedSource(0);
        var restored = Create(sink, source);
        restored.RestoreState(read.Sound, read.SoundIn);
        Assert.True(restored.Probed);
        Assert.Equal([SoundEvent.Open, SoundEvent.Prepare, SoundEvent.Start], sink.Changes.Select(c => c.Change));
        Assert.Equal(new SoundState(true, true, new SoundFormat(44100, 2, SoundSampleFormat.S16LE)), restored.Playback);
        Assert.Equal([SoundEvent.Open], source.Changes);
        Assert.Equal(0, restored.Statistics.Opens); // a replay is no new open
    }

    [Fact]
    public void ACardTheKernelHadNotProbedIsNullInTheSnapshot()
    {
        var device = Create(SoundSinks.Null);
        var saved = new DeviceSnapshots { Sound = device.SaveState(), SoundIn = device.SaveCaptureState() };
        Assert.Null(saved.SoundIn);
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream)) saved.Write(json);
        Assert.Equal("{\"sound\":null}", System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        var read = DeviceSnapshots.Read(JsonDocument.Parse(stream.ToArray()).RootElement);
        Assert.Equal(new SoundSnapshot(false, SoundState.Closed), read.Sound);
    }

    [Fact]
    public void PcmConvertsBetweenFormatsAndWavFiles()
    {
        var mono = new SoundFormat(8000, 1, SoundSampleFormat.U8);
        var stereo = new SoundFormat(16000, 2, SoundSampleFormat.S16LE);
        byte[] u8 = [128, 255, 0, 128];
        var converted = Pcm.Convert(u8, mono, stereo);
        Assert.Equal(8 * stereo.FrameBytes, converted.Length);
        // Every frame has the same sample on both channels; the second input sample is at the third output frame
        for (int i = 0; i < 8; i++)
            Assert.Equal(BinaryPrimitives.ReadInt16LittleEndian(converted.AsSpan(4 * i)), BinaryPrimitives.ReadInt16LittleEndian(converted.AsSpan(4 * i + 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(converted));
        Assert.Equal(32512, BinaryPrimitives.ReadInt16LittleEndian(converted.AsSpan(8)));

        var file = Pcm.WavHeader(stereo, converted.Length).Concat(converted).ToArray();
        var (format, data) = Pcm.ReadWav(file);
        Assert.Equal(stereo, format);
        Assert.Equal(converted, data);
        Assert.Throws<InvalidDataException>(() => Pcm.ReadWav([.. "RIFX"u8, 0, 0, 0, 0, .. "WAVE"u8]));
    }

    [Fact]
    public void TheWavSinkWritesTheFirstStreamsFormatAndConvertsTheRest()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-sound-{Guid.NewGuid():N}.wav");
        try
        {
            var first = new SoundFormat(8000, 1, SoundSampleFormat.U8);
            using (var sink = SoundSinks.Wav(path))
            {
                sink.Write([128, 129, 130, 131], first);
                sink.OnStateChanged(new SoundState(true, false, first), SoundEvent.Drain);
                // A second stream at twice the rate in stereo 16-bit: four frames become two of the first's
                sink.Write(new byte[16], new SoundFormat(16000, 2, SoundSampleFormat.S16LE));
            }
            var (format, data) = Pcm.ReadWav(File.ReadAllBytes(path));
            Assert.Equal(first, format);
            Assert.Equal([128, 129, 130, 131, 128, 128], data);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheToneIsOnEveryChannelAndTheSamplesEndOnce()
    {
        var tone = SoundSources.Tone(1000, 0.5);
        var stereo = new SoundFormat(48000, 2, SoundSampleFormat.S16LE);
        var pcm = new byte[48 * stereo.FrameBytes]; // a millisecond: one period
        Assert.Equal(48, tone.Read(pcm, stereo));
        short peak = 0;
        for (int i = 0; i < 48; i++)
        {
            short left = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * i)), right = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * i + 2));
            Assert.Equal(left, right);
            peak = Math.Max(peak, Math.Abs(left));
        }
        Assert.InRange(peak, 16000, 16384);

        int ends = 0;
        var samples = SoundSources.FromSamples(new float[] { 0.5f, 0.5f, 0.5f, 0.5f }, 8000, () => ends++);
        var mono = new SoundFormat(16000, 1, SoundSampleFormat.U8);
        var out1 = new byte[6];
        Assert.Equal(6, samples.Read(out1, mono)); // 4 samples at 8 kHz are 8 at 16 kHz
        Assert.All(out1, b => Assert.Equal(192, b));
        Assert.Equal(2, samples.Read(new byte[6], mono));
        Assert.Equal(1, ends);
        Assert.Equal(0, samples.Read(new byte[6], mono));
        Assert.Equal(1, ends);
    }
}
