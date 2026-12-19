using Rulidot.Audio.Processing;
using Rulidot.Devices;

namespace Rulidot.Audio.Test;

/// <summary>The converter between the guest and the device, without a device: the ring, the resampler, the drift control and the pumps.</summary>
public class ProcessingTests
{
    [Fact]
    public void TheRingKeepsOrderAcrossItsEndAndRefusesWhatDoesNotFit()
    {
        var ring = new ByteRing(16);
        Assert.True(ring.TryWrite([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]));
        var buf = new byte[8];
        Assert.Equal(8, ring.Read(buf));
        Assert.True(ring.TryWrite([11, 12, 13, 14, 15, 16, 17, 18], [19, 20, 21, 22, 23, 24])); // across the end
        Assert.False(ring.TryWrite([0])); // 16 used
        var all = new byte[16];
        Assert.Equal(16, ring.Read(all));
        Assert.Equal(Enumerable.Range(9, 16).Select(i => (byte)i), all);
        Assert.Equal(0, ring.Used);
    }

    [Fact]
    public async Task TheRingCarriesAStreamBetweenTwoThreads()
    {
        var ring = new ByteRing(1 << 10);
        const int total = 1 << 22;
        var producer = Task.Run(() =>
        {
            var chunk = new byte[37];
            for (int sent = 0; sent < total;)
            {
                int n = Math.Min(chunk.Length, total - sent);
                for (int i = 0; i < n; i++) chunk[i] = (byte)(sent + i);
                if (ring.TryWrite(chunk.AsSpan(0, n))) sent += n;
                else Thread.SpinWait(10);
            }
        }, TestContext.Current.CancellationToken);
        var buf = new byte[53];
        int received = 0;
        while (received < total)
        {
            int n = ring.Read(buf);
            for (int i = 0; i < n; i++) Assert.Equal((byte)(received + i), buf[i]);
            received += n;
            if (n == 0) Thread.SpinWait(10);
        }
        await producer;
    }

    /// <summary>A sine resampled from 44.1 kHz to 48 kHz is the same sine at the output's times, within −60 dB.</summary>
    [Theory]
    [InlineData(44100, 48000, 1000)]
    [InlineData(48000, 44100, 5000)]
    [InlineData(8000, 48000, 440)]
    [InlineData(48000, 48000, 10000)]
    public void TheResamplerKeepsASine(int inRate, int outRate, double hertz)
    {
        double step = (double)inRate / outRate;
        var resampler = new Resampler(1, step);
        var input = new float[inRate]; // a second
        for (int i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(2 * Math.PI * hertz * i / inRate) * 0.5f;
        var output = new float[outRate * 2];
        int made = 0;
        // (in pieces, as a stream comes)
        for (int at = 0; at < input.Length; at += 441)
        {
            resampler.Push(input.AsSpan(at, Math.Min(441, input.Length - at)));
            made += resampler.Pull(output.AsSpan(made));
        }
        // (all of it but the filter's half length, which waits for what would follow)
        Assert.InRange(made, outRate - (int)Math.Ceiling(Resampler.Taps / 2.0 * outRate / inRate) - 2, outRate);
        double signal = 0, error = 0;
        // (past the filter's lead of zeros at the start)
        for (int n = 64; n < made - 64; n++)
        {
            double expected = Math.Sin(2 * Math.PI * hertz * n * step / inRate) * 0.5;
            signal += expected * expected;
            error += (output[n] - expected) * (output[n] - expected);
        }
        double db = 10 * Math.Log10(error / signal);
        Assert.True(db < -60, $"{db:F1} dB");
    }

    [Fact]
    public void ChangingTheStepIsSeamless()
    {
        var resampler = new Resampler(2, 1);
        var input = new float[2 * 48000];
        for (int i = 0; i < 48000; i++) input[2 * i] = input[2 * i + 1] = (float)Math.Sin(2 * Math.PI * 200 * i / 48000);
        var output = new float[2 * 60000];
        int made = 0;
        for (int at = 0; at < 48000; at += 480)
        {
            resampler.Step = at / 480 % 2 == 0 ? 1.002 : 0.998;
            resampler.Push(input.AsSpan(2 * at, 2 * 480));
            made += resampler.Pull(output.AsSpan(2 * made));
        }
        // A 200 Hz sine moves at most 2π·200/48000 of its amplitude a frame; no jump where the step changed
        double most = 0;
        for (int n = 64; n < made - 1; n++) most = Math.Max(most, Math.Abs(output[2 * (n + 1)] - output[2 * n]));
        Assert.True(most < 2 * Math.PI * 200 / 48000 * 1.1, $"{most}");
        Assert.Equal(output[2 * 1000], output[2 * 1000 + 1]);
    }

    private static readonly SoundFormat S16Stereo = new(48000, 2, SoundSampleFormat.S16LE);

    private static byte[] Sine(SoundFormat f, int frames, double hertz, double amplitude = 0.5, int start = 0)
    {
        var floats = new float[frames * f.Channels];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < f.Channels; c++) floats[i * f.Channels + c] = (float)(amplitude * Math.Sin(2 * Math.PI * hertz * (start + i) / f.Rate));
        var bytes = new byte[frames * f.FrameBytes];
        Pcm.FromFloat(floats, f.Sample, bytes);
        return bytes;
    }

    private static double Energy(ReadOnlySpan<float> s)
    {
        double e = 0;
        foreach (float v in s) e += v * v;
        return e;
    }

    [Fact]
    public void AStreamStartsOnceTheTargetIsQueuedAndAShortOneAtItsDrain()
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(40));
        var period = new float[480 * 2];

        queue.WriteFormat(S16Stereo);
        queue.WriteStart();
        queue.WritePcm(Sine(S16Stereo, 960, 1000)); // 20 ms: less than the target
        pump.Render(period);
        Assert.Equal(0, Energy(period));
        queue.WritePcm(Sine(S16Stereo, 1440, 1000, start: 960)); // 50 ms in all
        pump.Render(period);
        Assert.True(Energy(period) > 1);

        // A sound shorter than the target plays when its drain comes
        var q2 = new PlaybackQueue();
        var p2 = new OutputPump(q2, 48000, 2, TimeSpan.FromMilliseconds(40));
        q2.WriteFormat(S16Stereo);
        q2.WriteStart();
        q2.WritePcm(Sine(S16Stereo, 480, 1000));
        p2.Render(period);
        Assert.Equal(0, Energy(period));
        q2.WriteDrain();
        double total = 0;
        for (int i = 0; i < 4; i++)
        {
            p2.Render(period);
            total += Energy(period);
        }
        // (480 frames of a sine of amplitude 0.5 on two channels: 480 × 2 × 0.125)
        Assert.InRange(total, 120 * 0.95, 120 * 1.05);
        Assert.Equal(0, p2.Underruns);
    }

    [Fact]
    public void ADropSilencesAtOnceWhatWasQueued()
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(10));
        var period = new float[480 * 2];
        queue.WriteFormat(S16Stereo);
        queue.WriteStart();
        queue.WritePcm(Sine(S16Stereo, 48000, 1000)); // a second
        pump.Render(period);
        Assert.True(Energy(period) > 1);
        queue.WriteDrop();
        pump.Render(period);
        Assert.Equal(0, Energy(period));
        Assert.Equal(0, queue.Ring.Used);

        // The next stream plays
        queue.WriteStart();
        queue.WritePcm(Sine(S16Stereo, 4800, 1000));
        pump.Render(period);
        pump.Render(period);
        Assert.True(Energy(period) > 1);
    }

    [Fact]
    public void MonoEightBitPlaysOnBothChannelsAtTheVolume()
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(10)) { Volume = 0.5f };
        var mono = new SoundFormat(8000, 1, SoundSampleFormat.U8);
        queue.WriteFormat(mono);
        queue.WriteStart();
        queue.WritePcm(Enumerable.Repeat((byte)192, 800).ToArray()); // a tenth of a second at +0.5
        var period = new float[480 * 2];
        pump.Render(period);
        pump.Render(period);
        for (int i = 0; i < 480; i++)
        {
            Assert.Equal(period[2 * i], period[2 * i + 1]);
            Assert.InRange(period[2 * i], 0.24f, 0.26f);
        }
    }

    [Fact]
    public void AnUnderrunPrimesAgain()
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(10));
        var period = new float[480 * 2];
        queue.WriteFormat(S16Stereo);
        queue.WriteStart();
        queue.WritePcm(Sine(S16Stereo, 720, 1000));
        pump.Render(period);
        pump.Render(period); // runs dry halfway
        Assert.Equal(1, pump.Underruns);
        queue.WritePcm(Sine(S16Stereo, 240, 1000));
        pump.Render(period);
        Assert.Equal(0, Energy(period)); // (priming: less than the target)
    }

    /// <summary>
    /// The guest's clock and the device's differ by 150 ppm either way: the drift control holds the queue at its target
    /// for ten simulated minutes, without an underrun, and its correction settles at the difference.
    /// </summary>
    [Theory]
    [InlineData(150)]
    [InlineData(-150)]
    public void TheDriftControlHoldsTheQueueBetweenTwoClocks(double ppm)
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(40));
        var period = new float[480 * 2];
        double guestRate = 48000 * (1 + ppm * 1e-6);
        double sent = 0;
        int sentFrames = 0;
        queue.WriteFormat(S16Stereo);
        queue.WriteStart();
        var chunk = Sine(S16Stereo, 4800, 1000);
        double lowest = double.MaxValue, highest = 0;
        // The kernel hands over every 5 ms by its clock; the device takes 10 ms by its own
        for (int tick = 0; tick < 2 * 60 * 10 * 100; tick++)
        {
            sent += guestRate * 0.005;
            int due = (int)sent - sentFrames;
            queue.WritePcm(chunk.AsSpan(0, due * S16Stereo.FrameBytes));
            sentFrames += due;
            if (tick % 2 == 1)
            {
                pump.Render(period);
                if (tick > 2 * 60 * 100)
                {
                    double queued = (double)queue.Ring.Used / S16Stereo.FrameBytes + pump.Buffered;
                    lowest = Math.Min(lowest, queued);
                    highest = Math.Max(highest, queued);
                }
            }
        }
        Assert.Equal(0, pump.Underruns);
        Assert.InRange(pump.Adjust * 1e6, ppm - 60, ppm + 60);
        // (around 40 ms: 1,920 frames, give or take a period and a tick)
        Assert.True(lowest > 900 && highest < 3000, $"{lowest:F0}..{highest:F0} frames");
    }

    /// <summary>
    /// A device that takes nothing for a second (it stalled, or took a large block at its start) leaves a second
    /// queued: that is cut back to the target at once, rather than played a second late for minutes.
    /// </summary>
    [Fact]
    public void AQueueFarAboveItsTargetIsCutBack()
    {
        var queue = new PlaybackQueue();
        var pump = new OutputPump(queue, 48000, 2, TimeSpan.FromMilliseconds(40));
        var period = new float[480 * 2];
        queue.WriteFormat(S16Stereo);
        queue.WriteStart();
        var chunk = Sine(S16Stereo, 480, 1000);
        for (int i = 0; i < 100; i++) queue.WritePcm(chunk); // a second, the device away
        pump.Render(period);
        double queued = (double)queue.Ring.Used / S16Stereo.FrameBytes + pump.Buffered;
        Assert.InRange(queued, 1920 - 480, 1920 + 480);
        Assert.InRange(pump.Cut, 40000, 48000);
        for (int i = 0; i < 300; i++)
        {
            queue.WritePcm(chunk);
            pump.Render(period);
        }
        Assert.InRange(Math.Abs(pump.Adjust * 1e6), 0, 300);
        Assert.Equal(0, pump.Underruns);
    }

    [Fact]
    public void RecordingIsResampledToTheGuestsFormatAndPaced()
    {
        var ring = new ByteRing(1 << 16);
        var guest = new SoundFormat(16000, 1, SoundSampleFormat.S16LE);
        var pump = new InputPump(ring, guest, 48000, 2, TimeSpan.FromMilliseconds(50));
        var reader = new CaptureReader(ring, guest, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200));
        var period = new float[480 * 2];
        for (int i = 0; i < 480; i++) period[2 * i] = period[2 * i + 1] = 0.25f;
        var pcm = new byte[160 * 2]; // 10 ms of the guest's
        Assert.Equal(0, reader.Read(pcm)); // nothing yet
        for (int i = 0; i < 6; i++) pump.Capture(period);
        Assert.Equal(160, reader.Read(pcm));
        short v = BitConverter.ToInt16(pcm, 300);
        Assert.InRange(v, 8000, 8400); // 0.25 of full scale

        // A guest that stalled skips what is past the most kept
        for (int i = 0; i < 40; i++) pump.Capture(period);
        reader.Read(pcm);
        Assert.True(reader.Skipped > 0);
    }
}
