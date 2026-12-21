using System.Collections.Concurrent;
using System.Diagnostics;
using Rulidot.Audio.Backends;
using Rulidot.Devices;

namespace Rulidot.Audio.Test;

/// <summary>The sink and the source of the host's devices, on a backend whose device the test drives.</summary>
public class HostAudioTests
{
    private sealed class FakeStream(bool output, Action<Exception> onError, TimeSpan startTime, bool failStart) : IAudioStream
    {
        public bool Output => output;
        public Delegate? Handler { get; private set; }
        public bool Disposed { get; private set; }
        public AudioDeviceFormat Format => new(48000, 2);
        public TimeSpan Latency => TimeSpan.FromMilliseconds(10);

        public void Start(Delegate handler)
        {
            if (failStart) throw new AudioException("device missing at start");
            // (a device that takes its time to start: the handler is the thread's once Start returns)
            if (startTime > TimeSpan.Zero) Thread.Sleep(startTime);
            Handler = handler;
        }

        public void Dispose() => Disposed = true;
        public void Fail(Exception ex) => onError(ex);

        /// <summary>The device asks for a period.</summary>
        public float[] Render(int frames = 480)
        {
            var period = new float[frames * 2];
            ((RenderHandler)Handler!)(period);
            return period;
        }

        /// <summary>The device hands over a period.</summary>
        public void Capture(float[] period) => ((CaptureHandler)Handler!)(period);
    }

    private sealed class FakeBackend : IAudioBackend
    {
        public ConcurrentQueue<FakeStream> Opened { get; } = new();
        public volatile bool FailOpen;
        public volatile bool FailStart;
        public TimeSpan StartTime { get; init; }
        public string Name => "fake";
        public int PreferredRate => 44100;

        public IAudioStream OpenOutput(TimeSpan period, Action<Exception> onError) => Open(true, onError);
        public IAudioStream OpenInput(TimeSpan period, Action<Exception> onError) => Open(false, onError);

        private FakeStream Open(bool output, Action<Exception> onError)
        {
            if (FailOpen) throw new AudioException("no device");
            var stream = new FakeStream(output, onError, StartTime, FailStart);
            Opened.Enqueue(stream);
            return stream;
        }
    }

    private static void Eventually(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"never: {what}");
            Thread.Sleep(5);
        }
    }

    private static readonly SoundFormat S16Stereo = new(48000, 2, SoundSampleFormat.S16LE);

    private static byte[] Tone(int frames)
    {
        var floats = new float[frames * 2];
        for (int i = 0; i < frames; i++) floats[2 * i] = floats[2 * i + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / 48000));
        var bytes = new byte[frames * 4];
        Pcm.FromFloat(floats, SoundSampleFormat.S16LE, bytes);
        return bytes;
    }

    private static double Energy(float[] s) => s.Sum(v => (double)v * v);

    [Fact]
    public void TheDeviceOpensWithTheGuestsStreamAndClosesWhenIdle()
    {
        var backend = new FakeBackend();
        var log = new ConcurrentQueue<string>();
        using var output = new HostAudioOutput(backend, new HostAudioOptions { Log = log.Enqueue, Trace = log.Enqueue }) { IdleClose = TimeSpan.FromMilliseconds(200) };
        ISoundSink sink = output;
        Assert.Equal(44100, sink.PreferredRate);
        Assert.Empty(backend.Opened);

        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Eventually(() => output.Statistics.DeviceOpen, "the device opened");
        var device = Assert.Single(backend.Opened);
        sink.OnStateChanged(new SoundState(true, false, S16Stereo), SoundEvent.Prepare);
        sink.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        int queued = sink.Write(Tone(4800), S16Stereo); // 100 ms
        // (what is queued after the chunk: the chunk itself, and the device's 10 ms)
        Assert.InRange(queued, 4800 + 480, 4800 + 480 + 20);
        Assert.True(Energy(device.Render()) > 1);
        Assert.Equal(48000, output.Statistics.DeviceRate);

        sink.OnStateChanged(new SoundState(true, false, S16Stereo), SoundEvent.Drain);
        sink.OnStateChanged(SoundState.Closed, SoundEvent.Close);
        Eventually(() => device.Disposed, "the device closed after the idle time");
        Assert.False(output.Statistics.DeviceOpen);
        Assert.Contains(log, l => l.Contains("output 48000 Hz, 2 ch"));

        // The next open opens it again, and the stream's format comes with its start
        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Eventually(() => backend.Opened.Count == 2 && output.Statistics.DeviceOpen, "the device opened again");
    }

    [Fact]
    public void AnOpenWithinTheIdleTimeKeepsTheDevice()
    {
        var backend = new FakeBackend();
        using var output = new HostAudioOutput(backend, new HostAudioOptions()) { IdleClose = TimeSpan.FromMilliseconds(300) };
        ISoundSink sink = output;
        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Eventually(() => output.Statistics.DeviceOpen, "the device opened");
        sink.OnStateChanged(SoundState.Closed, SoundEvent.Close);
        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Thread.Sleep(600);
        var device = Assert.Single(backend.Opened);
        Assert.False(device.Disposed);
    }

    [Fact]
    public void WithoutADeviceTheGuestsSoundIsDroppedAndCounted()
    {
        var backend = new FakeBackend { FailOpen = true };
        var log = new ConcurrentQueue<string>();
        using var output = new HostAudioOutput(backend, new HostAudioOptions { Log = log.Enqueue });
        ISoundSink sink = output;
        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Eventually(() => !log.IsEmpty, "the failure logged");
        sink.OnStateChanged(new SoundState(true, false, S16Stereo), SoundEvent.Prepare);
        sink.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        Eventually(() => sink.Write(Tone(480), S16Stereo) == 0 && output.Statistics.DroppedFrames > 0, "dropped");
        Assert.Single(log, l => l.Contains("cannot be opened"));

        // A device that works again is used at the next start
        backend.FailOpen = false;
        sink.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        Eventually(() => output.Statistics.DeviceOpen, "the device opened");
        var device = Assert.Single(backend.Opened);
        sink.Write(Tone(4800), S16Stereo);
        Assert.True(Energy(device.Render()) > 1);
    }

    [Fact]
    public void ARejectedOutputIsClosedAndTheNextStartOpensANewDevice()
    {
        var backend = new FakeBackend { FailStart = true };
        using var output = new HostAudioOutput(backend, new HostAudioOptions());
        output.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        Eventually(() => backend.Opened.TryPeek(out var failed) && failed.Disposed, "failed stream closed");
        Assert.False(output.Statistics.DeviceOpen);
        Assert.Equal(1, output.Statistics.DeviceErrors);
        backend.FailStart = false;
        output.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        Eventually(() => output.Statistics.DeviceOpen, "new output opened");
        Assert.Equal(2, backend.Opened.Count);
    }

    [Fact]
    public void ADeviceThatFailsIsOpenedAgainWhileTheGuestPlays()
    {
        var backend = new FakeBackend();
        var log = new ConcurrentQueue<string>();
        using var output = new HostAudioOutput(backend, new HostAudioOptions { Log = log.Enqueue }) { Retry = TimeSpan.FromMilliseconds(50) };
        ISoundSink sink = output;
        sink.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        sink.OnStateChanged(new SoundState(true, false, S16Stereo), SoundEvent.Prepare);
        sink.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        Eventually(() => output.Statistics.DeviceOpen, "the device opened");
        backend.Opened.TryPeek(out var first);
        first!.Fail(new AudioException("unplugged"));
        Eventually(() => backend.Opened.Count == 2 && output.Statistics.DeviceOpen, "a new device");
        Assert.True(first.Disposed);
        Assert.Equal(1, output.Statistics.DeviceErrors);
        Assert.Contains(log, l => l.Contains("unplugged"));
        // The new device knows the stream that runs, though its format's record went by before it
        var second = backend.Opened.Last();
        sink.Write(Tone(4800), S16Stereo);
        Assert.True(Energy(second.Render()) > 1);
    }

    [Fact]
    public void ADeviceIsOpenInTheStatisticsOnceItHasStarted()
    {
        // (a device whose start takes a while: the statistics have it closed until then, so a device they have open
        // has its handler, and its rate)
        var backend = new FakeBackend { StartTime = TimeSpan.FromMilliseconds(100) };
        using var output = new HostAudioOutput(backend, new HostAudioOptions());
        ISoundSink sink = output;
        sink.OnStateChanged(new SoundState(true, false, S16Stereo), SoundEvent.Prepare);
        sink.OnStateChanged(new SoundState(true, true, S16Stereo), SoundEvent.Start);
        Eventually(() => output.Statistics.DeviceOpen, "the speaker opened");
        var speaker = Assert.Single(backend.Opened);
        Assert.NotNull(speaker.Handler);
        Assert.Equal(48000, output.Statistics.DeviceRate);

        using var input = new HostAudioInput(backend, new HostAudioOptions());
        ISoundSource source = input;
        var guest = new SoundFormat(16000, 1, SoundSampleFormat.S16LE);
        source.OnStateChanged(new SoundState(true, false, guest), SoundEvent.Prepare);
        source.OnStateChanged(new SoundState(true, true, guest), SoundEvent.Start);
        Eventually(() => input.Statistics.DeviceOpen, "the microphone opened");
        var microphone = backend.Opened.Last();
        Assert.False(microphone.Output);
        Assert.NotNull(microphone.Handler);
        Assert.Equal(48000, input.Statistics.DeviceRate);
    }

    [Fact]
    public void TheMicrophoneIsOpenOnlyWhileTheGuestRecords()
    {
        var backend = new FakeBackend();
        using var input = new HostAudioInput(backend, new HostAudioOptions());
        ISoundSource source = input;
        var guest = new SoundFormat(16000, 1, SoundSampleFormat.S16LE);
        source.OnStateChanged(new SoundState(true, false, null), SoundEvent.Open);
        source.OnStateChanged(new SoundState(true, false, guest), SoundEvent.Prepare);
        Thread.Sleep(100);
        Assert.Empty(backend.Opened);

        source.OnStateChanged(new SoundState(true, true, guest), SoundEvent.Start);
        Eventually(() => backend.Opened.TryPeek(out var s) && s.Handler is not null, "the microphone opened");
        var device = backend.Opened.Single();
        Assert.False(device.Output);
        var pcm = new byte[160 * 2];
        Assert.Equal(0, source.Read(pcm, guest)); // nothing captured yet
        var period = new float[480 * 2];
        Array.Fill(period, 0.25f);
        for (int i = 0; i < 8; i++) device.Capture(period);
        Assert.Equal(160, source.Read(pcm, guest));
        Assert.InRange(BitConverter.ToInt16(pcm, 300), 8000, 8400);
        Assert.Equal(0, source.Read(pcm, guest with { Rate = 8000 })); // (not the stream's format)

        source.OnStateChanged(new SoundState(true, false, guest), SoundEvent.Stop);
        Eventually(() => device.Disposed, "the microphone closed");
        Assert.Equal(0, source.Read(pcm, guest));
    }
}
