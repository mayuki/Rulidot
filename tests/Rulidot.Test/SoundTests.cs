using System.Collections.Concurrent;
using System.Diagnostics;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>The guest's sound card (rulidot-snd, docs/sound.md) with the real kernel: the base shell's OSS /dev/dsp.</summary>
public class SoundTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A sink that keeps what the guest plays, when it came, and the stream's changes.</summary>
    private sealed class RecordingSink : ISoundSink
    {
        private readonly Lock _gate = new();
        private readonly List<byte> _pcm = [];
        public ConcurrentQueue<(SoundState State, SoundEvent Change)> Changes { get; } = new();
        public long FirstTimestamp { get; private set; }
        public long LastTimestamp { get; private set; }
        public SoundFormat? Format { get; private set; }

        public byte[] Pcm
        {
            get { lock (_gate) return [.. _pcm]; }
        }

        public void OnStateChanged(SoundState state, SoundEvent change) => Changes.Enqueue((state, change));

        public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
        {
            lock (_gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (FirstTimestamp == 0) FirstTimestamp = now;
                LastTimestamp = now;
                Format = format;
                _pcm.AddRange(pcm);
            }
            return 0;
        }
    }

    // 8,000 bytes of a known pattern: a second of OSS's default format (8 kHz, unsigned 8-bit, mono)
    private const string MakePattern = "yes 0123456789abcdef | head -c 8000 > /tmp/pattern";
    private static readonly byte[] Pattern = [.. Enumerable.Repeat("0123456789abcdef\n"u8.ToArray(), 500).SelectMany(b => b).Take(8000)];

    private static async Task<(LinuxMachine Machine, RecordingSink Sink)> BootAsync(int cpus = 1, ISoundSource? input = null)
    {
        var sink = new RecordingSink();
        var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Sound = new SoundOptions { Output = sink, Input = input, PreferredRate = 48000 } });
        await machine.StartAsync(Token);
        return (machine, sink);
    }

    [Fact]
    public async Task TheCardIsThereWithTheRateTheHostPrefers()
    {
        var (machine, _) = await BootAsync();
        await using var _m = machine;
        // (the kernel has no /proc/asound: the card's names are in sysfs and its log)
        var r = await machine.ExecuteAsync("sh", ["-c", "cat /sys/class/sound/card0/id; dmesg | grep rulidot-snd; ls /dev/snd /dev/dsp"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        Assert.StartsWith("rulidot\n", r.StandardOutput);
        Assert.True(r.StandardOutput.Contains("rulidot-snd: Rulidot host audio, 48000 Hz preferred"), r.StandardOutput);
        Assert.Contains("pcmC0D0p", r.StandardOutput);
        Assert.DoesNotContain("pcmC0D0c", r.StandardOutput); // no capture without an Input
        Assert.True(machine.Sound!.Probed);
    }

    [Fact]
    public async Task AMachineWithoutSoundHasNoCard()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(Token);
        var r = await machine.ExecuteAsync("sh", ["-c", "ls /sys/class/sound /dev/snd 2>&1; dmesg | grep rulidot-snd"], cancellationToken: Token);
        Assert.DoesNotContain("card0", r.StandardOutput);
        Assert.DoesNotContain("pcmC0D0p", r.StandardOutput);
        Assert.Contains("rulidot-snd: no host audio", r.StandardOutput);
        Assert.Null(machine.Sound);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WhatTheGuestPlaysReachesTheSinkByteForByteInRealTime(int cpus)
    {
        var (machine, sink) = await BootAsync(cpus);
        await using var _m = machine;
        var r = await machine.ExecuteAsync("sh", ["-c", $"{MakePattern} && cat /tmp/pattern > /dev/dsp"], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(1) }, Token);
        Assert.True(r.ExitCode == 0, r.StandardError);

        Assert.Equal(new SoundFormat(8000, 1, SoundSampleFormat.U8), sink.Format);
        byte[] played = sink.Pcm;
        Assert.True(played.Length >= Pattern.Length, $"{played.Length} bytes played");
        Assert.Equal(Pattern, played[..Pattern.Length]);
        // (OSS pads the last period with silence when it drains)
        Assert.All(played[Pattern.Length..], b => Assert.Equal(128, b));
        // A second of sound took the kernel's clock a second to hand over: the first chunk came at its start
        double seconds = Stopwatch.GetElapsedTime(sink.FirstTimestamp, sink.LastTimestamp).TotalSeconds;
        Assert.InRange(seconds, 0.8, 10);

        var changes = sink.Changes.Select(c => c.Change).ToArray();
        Assert.Equal(SoundEvent.Open, changes[0]);
        Assert.Contains(SoundEvent.Prepare, changes);
        Assert.Contains(SoundEvent.Start, changes);
        Assert.Contains(SoundEvent.Drain, changes);
        Assert.Equal(SoundEvent.Close, changes[^1]);
        Assert.Equal(SoundState.Closed, machine.Sound!.Playback);
        var stats = machine.Sound.Statistics;
        Assert.True(stats.Frames >= 8000 && stats.Opens >= 1 && stats.Starts >= 1, stats.ToString());
    }

    [Fact]
    public async Task TheGuestRecordsTheSource()
    {
        var (machine, _) = await BootAsync(input: SoundSources.Tone(1000, 0.5));
        await using var _m = machine;
        // A tenth of a second at OSS's 8 kHz, unsigned 8-bit, mono: a 1 kHz tone has 8 samples a period
        var r = await machine.ExecuteAsync("sh", ["-c", "ls /dev/snd; dd if=/dev/dsp bs=800 count=1 2>/dev/null | od -An -tu1 -v | tr -s ' ' '\\n' | grep -v '^$' | sort -n | uniq | wc -l"],
            new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(1) }, Token);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.Contains("pcmC0D0c", r.StandardOutput);
        int distinct = int.Parse(r.StandardOutput.Trim().Split('\n')[^1]);
        Assert.True(distinct >= 4, $"{distinct} distinct sample values: silence, not a tone");
        var stats = machine.Sound!.CaptureStatistics;
        Assert.True(stats.Frames >= 800 && stats.Starts >= 1, stats.ToString());
    }

    [Fact]
    public async Task ASnapshotTakenWhilePlayingGoesOnInTheRestoredMachine()
    {
        KernelSnapshot snapshot;
        var (machine, sink) = await BootAsync();
        await using (machine)
        {
            await BootedMachine.WaitForShellAsync(machine);
            // Ten seconds of sound, played by the console's shell (programs run through vsock do not survive a restore)
            machine.SendConsoleInput("yes 0123456789abcdef | head -c 80000 > /tmp/long; cat /tmp/long > /dev/dsp &\r");
            var deadline = Stopwatch.StartNew();
            while (sink.Pcm.Length < 4000 && deadline.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50, Token);
            Assert.True(machine.Sound!.Playback.Running, "the stream runs");
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }
        Assert.NotNull(snapshot.Devices.Sound);
        Assert.True(snapshot.Devices.Sound.State.Running);

        var again = new RecordingSink();
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, Sound = new SoundOptions { Output = again } });
        await restored.StartAsync(Token);
        Assert.Equal([SoundEvent.Open, SoundEvent.Prepare, SoundEvent.Start], again.Changes.Take(3).Select(c => c.Change));
        var waited = Stopwatch.StartNew();
        while (again.Pcm.Length < 8000 && waited.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50, Token);
        Assert.True(again.Pcm.Length >= 8000, $"{again.Pcm.Length} bytes after the restore");
        Assert.Equal(new SoundFormat(8000, 1, SoundSampleFormat.U8), again.Format);

        // A machine without the card cannot resume it
        await using var without = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot });
        var e = await Assert.ThrowsAsync<SnapshotException>(() => without.StartAsync(Token));
        Assert.Contains("sound", e.Message);
    }
}
