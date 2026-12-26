using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rulidot.Kernel.Modules.Sound;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotSoundDriverTests
{
    private const int Close = 0, Open = 1, Prepare = 2, Start = 3, Stop = 4;
    private const long Millisecond = 1_000_000;

    // A stream as rulidot_snd.c lays it out, with its ring, in a simulated kernel memory. The
    // CPUs' drivers share it. Only the primary has a host binding.
    private sealed class Card
    {
        public const long Stream = 64, Area = 4096;
        // The offsets of struct state. Linux sets the fields before Flags.
        private const int Rate = 8, Buffer = 12, Period = 16, Frame = 20, Capture = 24, Flags = 28,
            Base = 32, Played = 40, Tick = 48, Burst = 56, Position = 60;

        public readonly byte[] Memory = GC.AllocateArray<byte>(8192, pinned: true);
        public readonly List<string> Linux = [];
        public readonly List<(int Capture, int Event, int Rate, int Channels, int Format)> Events = [];
        public readonly List<byte[]> Written = [];
        public readonly List<int> Asked = [];
        public long Probe = 48000;
        public int CardError, PcmError, RegisterError, LimitError, Queued = 7, Captured = int.MaxValue;
        public bool Armed;
        public Action? OnElapsed;

        public RulidotSoundDriver Bind(bool primary = true, bool host = true)
        {
            var driver = SoundProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["card"] = new Func<int, int>(rate => Call($"card {rate}", CardError)),
                ["pcm"] = new Func<int, int>(capture => Call($"pcm {capture}", PcmError)),
                ["register_card"] = new Func<int>(() => Call("register", RegisterError)),
                ["free_card"] = new Action(() => Linux.Add("free")),
                ["limit"] = new Func<long, int, int, int>((_, period, buffer) => Call($"limit {period} {buffer}", LimitError)),
                ["arm"] = new Action<long>(_ => { Armed = true; Linux.Add("arm"); }),
                ["disarm"] = new Action<long>(_ => { Armed = false; Linux.Add("disarm"); }),
                ["armed"] = new Func<long, int>(_ => Armed ? 1 : 0),
                ["defer"] = new Action<long>(_ => Linux.Add("defer")),
                ["elapsed"] = new Action<long>(_ => { Linux.Add("elapsed"); OnElapsed?.Invoke(); }),
                ["delay"] = new Action<long, int>((_, frames) => Linux.Add($"delay {frames}")),
                ["silence"] = new Action<long, int, int>((_, position, frames) => Linux.Add($"silence {position} {frames}")),
            };
            Delegate Resolve(string name) => exports[name[(SoundProvider.ImportModule.Length + 1)..]];
            SoundProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary && host) driver.BindHostServices(Host);
            driver.Attach(Marshal.UnsafeAddrOfPinnedArrayElement(Memory, 0), (ulong)Memory.Length);
            return driver;
        }

        private int Call(string name, int error)
        {
            Linux.Add(name);
            return error;
        }

        private Delegate Host(string name) => name switch
        {
            "Init" => new Func<long>(() => Probe),
            "Event" => new Action<int, int, int, int, int>((capture, ev, rate, channels, format) => Events.Add((capture, ev, rate, channels, format))),
            "Write" => new Func<ReadOnlySpan<byte>, int>(pcm =>
            {
                Written.Add(pcm.ToArray());
                return Queued;
            }),
            "Read" => new Func<Span<byte>, int>(pcm =>
            {
                Asked.Add(pcm.Length);
                int given = Math.Min(Captured, pcm.Length);
                pcm[..Math.Max(given, 0)].Fill(0x55);
                return Captured == int.MaxValue ? pcm.Length : Captured;
            }),
            _ => throw new MissingMethodException(name),
        };

        // What rulidot_snd.c does at open and before the driver's Prepare.
        public void Set(uint rate, uint buffer, uint period, uint frame, bool capture = false)
        {
            var s = Memory.AsSpan((int)Stream, 64);
            BinaryPrimitives.WriteInt64LittleEndian(s, Area);
            BinaryPrimitives.WriteUInt32LittleEndian(s[Rate..], rate);
            BinaryPrimitives.WriteUInt32LittleEndian(s[Buffer..], buffer);
            BinaryPrimitives.WriteUInt32LittleEndian(s[Period..], period);
            BinaryPrimitives.WriteUInt32LittleEndian(s[Frame..], frame);
            BinaryPrimitives.WriteUInt32LittleEndian(s[Capture..], capture ? 1u : 0);
            for (int i = 0; i < 4096; i++) Memory[Area + i] = (byte)i;
        }

        private Span<byte> State => Memory.AsSpan((int)Stream, 64);
        public uint StreamFlags => BinaryPrimitives.ReadUInt32LittleEndian(State[Flags..]);
        public long StreamBase => BinaryPrimitives.ReadInt64LittleEndian(State[Base..]);
        public ulong StreamPlayed
        {
            get => BinaryPrimitives.ReadUInt64LittleEndian(State[Played..]);
            set => BinaryPrimitives.WriteUInt64LittleEndian(State[Played..], value);
        }
        public ulong StreamTick => BinaryPrimitives.ReadUInt64LittleEndian(State[Tick..]);
        public uint StreamBurst => BinaryPrimitives.ReadUInt32LittleEndian(State[Burst..]);
        public uint StreamPosition => BinaryPrimitives.ReadUInt32LittleEndian(State[Position..]);
    }

    // 8 kHz mono U8 with a ring of 800 frames in periods of 80: a tick of 10 ms is one period.
    private static (Card Card, RulidotSoundDriver Driver) Playing(long pointer = 0, bool capture = false)
    {
        var card = new Card();
        var driver = card.Bind();
        card.Set(8000, 800, 80, 1, capture);
        driver.Prepare(Card.Stream, 1, 1);
        driver.Start(Card.Stream, 0, 0, pointer);
        card.Linux.Clear();
        card.Events.Clear();
        return (card, driver);
    }

    [Theory]
    [InlineData(48000L, 0, 0, 0, "card 48000,pcm 0,register", 0)]
    [InlineData((1L << 30) | 44100, 0, 0, 0, "card 44100,pcm 1,register", 0)]
    [InlineData(0L, 0, 0, 0, "card 0,pcm 0,register", 0)]
    [InlineData(48000L, -12, 0, 0, "card 48000", -12)]
    [InlineData(48000L, 0, -12, 0, "card 48000,pcm 0,free", -12)]
    [InlineData(48000L, 0, 0, -16, "card 48000,pcm 0,register,free", -16)]
    [InlineData(-19L, 0, 0, 0, "", -19)]
    [InlineData(-5L, 0, 0, 0, "", -19)]
    public void InitMakesTheCardTheHostAnswersAndUnwindsOnlyWhatItMade(long probe, int cardError, int pcmError, int registerError, string calls, int result)
    {
        var card = new Card { Probe = probe, CardError = cardError, PcmError = pcmError, RegisterError = registerError };
        Assert.Equal(result, card.Bind().Init());
        Assert.Equal(calls, string.Join(',', card.Linux));
    }

    [Fact]
    public void AMachineWithoutASoundCardNeedsNoLinuxCallsAndRestoreUsesFreshBindings()
    {
        var card = new Card();
        var driver = card.Bind(host: false);
        Assert.Equal(-19, driver.Init());
        Assert.Empty(card.Linux);

        // The stream's state is Linux's, so a fresh driver goes on with a stream that runs.
        var (running, first) = Playing();
        first.Close();
        Assert.Throws<InvalidOperationException>(() => first.Tick(Card.Stream, 10 * Millisecond, 0, 800, 0));
        var restored = running.Bind();
        Assert.Equal(1, restored.Tick(Card.Stream, 10 * Millisecond, 0, 800, 0));
        Assert.Equal(80, Assert.Single(running.Written).Length);
    }

    [Fact]
    public void OpenLimitsThePeriodAndBufferTimesBeforeTheHostHearsOfTheStream()
    {
        var card = new Card();
        var driver = card.Bind();
        card.Set(0, 0, 0, 0, capture: true);
        Assert.Equal(0, driver.Open(Card.Stream));
        Assert.Equal(["limit 2000 10000"], card.Linux);
        Assert.Equal([(1, Open, 0, 0, 0)], card.Events);

        card.LimitError = -22;
        Assert.Equal(-22, driver.Open(Card.Stream));
        Assert.Single(card.Events);
    }

    [Theory]
    [InlineData(48000u, 4800u, 480u, 10_000_000ul, 1440u)]  // a period of 10 ms: three ticks' worth
    [InlineData(48000u, 4800u, 2400u, 10_000_000ul, 1440u)] // 50 ms: the longest tick
    [InlineData(48000u, 4800u, 48u, 2_000_000ul, 720u)]     // 1 ms: the shortest tick, and 15 ms' worth
    [InlineData(48000u, 4800u, 240u, 5_000_000ul, 720u)]    // 5 ms: three ticks are the 15 ms
    [InlineData(8000u, 100u, 50u, 6_250_000ul, 99u)]        // never a whole buffer
    public void PrepareMakesTheTickOfThePeriodAndBoundsALateTicksBurst(uint rate, uint buffer, uint period, ulong tick, uint burst)
    {
        var card = new Card();
        var driver = card.Bind();
        card.Set(rate, buffer, period, 4);
        driver.Prepare(Card.Stream, 2, 2);
        Assert.Equal(tick, card.StreamTick);
        Assert.Equal(burst, card.StreamBurst);
        Assert.Equal([(0, Prepare, (int)rate, 2, 2)], card.Events);
        Assert.Empty(card.Linux);
    }

    [Fact]
    public void ATickHandsOverTheFramesThatTheTimeIsWorthAndReportsEachPeriod()
    {
        var (card, driver) = Playing();
        Assert.Equal(1, driver.Tick(Card.Stream, 5 * Millisecond, 0, 800, 0));
        Assert.Equal(40u, card.StreamPosition);
        Assert.Equal(["delay 7"], card.Linux); // half a period: nothing to report
        Assert.Equal(1, driver.Tick(Card.Stream, 5 * Millisecond, 0, 800, 0));
        Assert.Equal(["delay 7"], card.Linux); // no time, no frames
        Assert.Equal(1, driver.Tick(Card.Stream, 10 * Millisecond, 0, 800, 0));
        Assert.Equal(80u, card.StreamPosition);
        Assert.Equal(["delay 7", "delay 7", "elapsed"], card.Linux);
        Assert.Equal(2, card.Written.Count);
        Assert.Equal([.. Enumerable.Range(0, 80).Select(i => (byte)i)], card.Written.SelectMany(b => b));
        Assert.Empty(card.Events);
    }

    [Fact]
    public void TheRingWrapsInTwoRunsAndTheLastAnswerIsTheDelay()
    {
        var (card, driver) = Playing(pointer: 800 * 5 + 760);
        Assert.Equal(760u, card.StreamPosition);
        card.Set(8000, 800, 80, 2); // stereo U8: the ring's bytes are twice its frames
        Assert.Equal(1, driver.Tick(Card.Stream, 10 * Millisecond, 800 * 5 + 760, 800, 0));
        Assert.Equal(40u, card.StreamPosition);
        Assert.Equal([80, 80], card.Written.Select(b => b.Length));
        Assert.Equal(unchecked((byte)(760 * 2)), card.Written[0][0]);
        Assert.Equal(0, card.Written[1][0]);
        Assert.Equal(["delay 7", "elapsed"], card.Linux);
    }

    [Theory]
    [InlineData(0, 30L, 30, true)]   // the program queued 30 frames: the rest is stale, and an underrun
    [InlineData(0, 0L, 0, true)]
    [InlineData(0, -5L, 0, true)]
    [InlineData(1, 30L, 60, true)]   // silence filling: Linux has filled what follows
    [InlineData(0, 60L, 60, true)]   // the pointer reaches the program's: the end of a drain
    [InlineData(0, 61L, 60, false)]
    public void FramesPastTheProgramsPointerAreNotSentAndLinuxSeesThePointerReachIt(int fill, long available, int sent, bool reported)
    {
        var (card, driver) = Playing();
        Assert.Equal(1, driver.Tick(Card.Stream, 7_500_000, 0, available, fill));
        Assert.Equal(sent, card.Written.Sum(b => b.Length));
        Assert.Equal(60u, card.StreamPosition); // the pointer moves by the time all the same
        Assert.Equal(reported, card.Linux.Contains("elapsed"));
    }

    [Fact]
    public void TheProgramsFramesAreCountedFromThisPositionNotFromLinuxsOlderPointer()
    {
        var (card, driver) = Playing();
        driver.Tick(Card.Stream, 5 * Millisecond, 0, 800, 0); // 40 frames, unreported
        card.Written.Clear();
        // Linux's pointer is still 0 and has 60 frames after it: 20 are left after this position
        Assert.Equal(1, driver.Tick(Card.Stream, 9 * Millisecond, 0, 60, 0));
        Assert.Equal(20, Assert.Single(card.Written).Length);
        Assert.Equal(72u, card.StreamPosition);
        Assert.Contains("elapsed", card.Linux);
    }

    [Fact]
    public void ALateTickHandsOverItsBurstAndSkipsTheRestOfTheMissedTime()
    {
        var (card, driver) = Playing();
        Assert.Equal(240u, card.StreamBurst); // three ticks of 10 ms
        Assert.Equal(1, driver.Tick(Card.Stream, 1000 * Millisecond, 0, 800, 0));
        Assert.Equal(240, card.Written.Sum(b => b.Length));
        Assert.Equal(240ul, card.StreamPlayed);
        Assert.Equal(970 * Millisecond, card.StreamBase);
        // The next tick is worth its own time again
        card.Written.Clear();
        Assert.Equal(1, driver.Tick(Card.Stream, 1010 * Millisecond, 240, 800, 0));
        Assert.Equal(80, card.Written.Sum(b => b.Length));
    }

    [Fact]
    public void AStreamThatPlaysForWeeksKeepsItsCount()
    {
        var (card, driver) = Playing();
        const long day = 86_400_000L * Millisecond;
        card.StreamPlayed = 8000ul * 86_400 * 30 - 80; // at 48 kHz a product of the time and the rate, as kwsnd made it, wraps after 106 hours
        Assert.Equal(1, driver.Tick(Card.Stream, 30 * day, 0, 800, 0));
        Assert.Equal(80, card.Written.Sum(b => b.Length));
        Assert.Equal(8000ul * 86_400 * 30, card.StreamPlayed);
        // And a late tick's new base is exact there too
        Assert.Equal(1, driver.Tick(Card.Stream, 30 * day + 1000 * Millisecond, 80, 800, 0));
        Assert.Equal(970 * Millisecond, card.StreamBase);
    }

    [Theory]
    [InlineData(int.MaxValue, "")]             // the host had it all
    [InlineData(100, "silence 50 30")]         // 50 of 80 frames
    [InlineData(101, "silence 50 30")]         // and a byte of a frame, which is not one
    [InlineData(0, "silence 0 80")]
    [InlineData(-1, "silence 0 80")]
    [InlineData(1000, "")]                     // no more than was asked for
    public void ACaptureAsksTheHostAndFillsWhatItLacksWithSilence(int captured, string silence)
    {
        var (card, driver) = Playing(capture: true);
        card.Set(8000, 800, 80, 2, capture: true);
        card.Captured = captured;
        Assert.Equal(1, driver.Tick(Card.Stream, 10 * Millisecond, 0, 0, 0));
        Assert.Equal([160], card.Asked);
        Assert.Equal(silence == "" ? ["elapsed"] : [silence, "elapsed"], card.Linux);
        Assert.Equal(80u, card.StreamPosition);
        Assert.Empty(card.Written);
    }

    [Fact]
    public void ACaptureAcrossTheRingsEndAsksTwiceAndSilencesEachRun()
    {
        var (card, driver) = Playing(pointer: 780, capture: true);
        card.Captured = 5;
        Assert.Equal(1, driver.Tick(Card.Stream, 10 * Millisecond, 780, 0, 0));
        Assert.Equal([20, 60], card.Asked);
        Assert.Equal(["silence 785 15", "silence 5 55", "elapsed"], card.Linux);
        Assert.Equal(60u, card.StreamPosition);
    }

    [Fact]
    public void AnotherCpuLeavesItsEventsForCpu0WhichTellsTheHostInOrder()
    {
        var card = new Card();
        var primary = card.Bind();
        var secondary = card.Bind(primary: false);
        card.Set(8000, 800, 80, 1);
        primary.Prepare(Card.Stream, 1, 1);

        secondary.Start(Card.Stream, 1, 0, 0);
        Assert.Equal(["defer"], card.Linux);
        Assert.Single(card.Events); // the prepare alone
        primary.Kick(Card.Stream);
        Assert.Equal(["defer", "arm"], card.Linux);
        Assert.Equal((0, Start, 0, 0, 0), card.Events[^1]);
        primary.Kick(Card.Stream); // nothing left, and the timer runs
        Assert.Equal(["defer", "arm"], card.Linux);
        Assert.Equal(2, card.Events.Count);

        // A stop on another CPU reaches the host before the next thing CPU 0 says, here a tick
        secondary.Stop(Card.Stream, 1, 1);
        Assert.Equal(["defer", "arm", "disarm", "defer"], card.Linux);
        Assert.Equal(2, card.Events.Count);
        Assert.Equal(0, primary.Tick(Card.Stream, 10 * Millisecond, 0, 800, 0));
        Assert.Equal((0, Stop, 1, 0, 0), card.Events[^1]);
        Assert.Empty(card.Written);
        Assert.Equal(0u, card.StreamFlags);

        // A start and a stop that CPU 0 has not seen yet go before the prepare, and before the close
        secondary.Start(Card.Stream, 1, 0, 0);
        secondary.Stop(Card.Stream, 1, 0);
        primary.Prepare(Card.Stream, 1, 1);
        Assert.Equal([Start, Stop, Prepare], card.Events[^3..].Select(e => e.Event));
        Assert.Equal(0, card.Events[^2].Rate); // not drained
        secondary.Start(Card.Stream, 1, 0, 0);
        primary.Release(Card.Stream);
        Assert.Equal([Start, Close], card.Events[^2..].Select(e => e.Event));
    }

    [Fact]
    public void OnCpu0AStartArmsTheTimerAndAStopTellsWhetherTheStreamDrained()
    {
        var card = new Card();
        var driver = card.Bind();
        card.Set(8000, 800, 80, 1);
        driver.Prepare(Card.Stream, 1, 1);
        driver.Start(Card.Stream, 0, 123, 85);
        Assert.Equal(123, card.StreamBase);
        Assert.Equal(85u, card.StreamPosition);
        driver.Stop(Card.Stream, 0, 0);
        driver.Start(Card.Stream, 0, 456, 800 + 5);
        Assert.Equal(5u, card.StreamPosition);
        driver.Stop(Card.Stream, 0, 1);
        Assert.Equal(["arm", "disarm", "arm", "disarm"], card.Linux);
        Assert.Equal([(0, Prepare, 8000, 1, 1), (0, Start, 0, 0, 0), (0, Stop, 0, 0, 0), (0, Start, 0, 0, 0), (0, Stop, 1, 0, 0)], card.Events);
    }

    [Fact]
    public void AReportThatStopsTheStreamEndsTheTimerFromItsOwnTick()
    {
        var (card, driver) = Playing();
        // Linux stops a stream that drained or ran dry from within the report
        card.OnElapsed = () => driver.Stop(Card.Stream, 0, 1);
        Assert.Equal(0, driver.Tick(Card.Stream, 10 * Millisecond, 0, 80, 0));
        Assert.Equal(80, Assert.Single(card.Written).Length);
        Assert.Equal(["delay 7", "elapsed", "disarm"], card.Linux);
        Assert.Equal([(0, Stop, 1, 0, 0)], card.Events);
        Assert.Equal(0, driver.Tick(Card.Stream, 20 * Millisecond, 80, 0, 0));
        Assert.Single(card.Written);
    }

    [Fact]
    public void AStreamOutsideKernelMemoryIsRefused()
    {
        var (card, driver) = Playing();
        Assert.Throws<InvalidOperationException>(() => driver.Tick(card.Memory.Length - 63, 0, 0, 0, 0));
        Assert.Throws<InvalidOperationException>(() => driver.Start((1L << 32) + Card.Stream, 0, 0, 0));
        Assert.Throws<InvalidOperationException>(() => driver.Kick(0));
        // And a ring that ends outside it: 800 frames of 8 bytes from 4096 on, where 512 fit
        card.Set(8000, 800, 80, 8);
        Assert.Equal(1, driver.Tick(Card.Stream, 10 * Millisecond, 0, 800, 0));
        driver.Start(Card.Stream, 0, 0, 500);
        Assert.Throws<InvalidOperationException>(() => driver.Tick(Card.Stream, 10 * Millisecond, 500, 800, 0));
    }
}
