// SPDX-License-Identifier: GPL-2.0-only
// Based on unkernel sound/drivers/kwsnd.c, Copyright (C) 2026 Pooya Parsa.
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_snd=Rulidot.Kernel.Modules.Sound.SoundProvider")]

namespace Rulidot.Kernel.Modules.Sound;

public static class SoundProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_snd";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotSoundDriver Open() => new();

    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new LinuxExports(ImportModule, null, check));
}

/// <summary>
/// The guest's sound card: one PCM for playback and, when the host has a source, capture. A timer
/// paces each stream by the kernel's monotonic clock. Each tick hands the host the frames that the
/// elapsed time is worth, or asks it for them. Linux keeps every stream's state across snapshots,
/// and every CPU gets fresh bindings on restore, which resumes without running Init.
/// </summary>
public sealed class RulidotSoundDriver
{
    private const int Enodev = 19;
    private const ulong Second = 1_000_000_000;
    // A tick is the period's time within these limits. No buffer is shorter than BufferMinimum,
    // and a late tick hands over three ticks' worth, or BurstMinimum's when that is more.
    private const ulong TickMinimum = 2_000_000, TickMaximum = 10_000_000, BufferMinimum = 10_000_000, BurstMinimum = 15_000_000;
    // In the host's answer to Init, beside its preferred rate: it has a capture source.
    private const long HostCapture = 1L << 30;
    private const int EventClose = 0, EventOpen = 1, EventPrepare = 2, EventStart = 3, EventStop = 4;
    // StartLeft and StopLeft: an event that a trigger on another CPU left for CPU 0.
    private const uint Running = 1, StartLeft = 2, StopLeft = 4, StopDrained = 8;

    // The start of Linux's stream. Linux sets the fields before Flags, at open and before Prepare.
    [StructLayout(LayoutKind.Sequential)]
    private struct StreamState
    {
        public long Area;       // The ring's address
        public uint Rate, Buffer, Period, Frame; // Hz, frames, frames, bytes
        public uint Capture;
        public uint Flags;
        public long Base;       // When frame 0 was due
        public ulong Played;    // Frames handed over since then
        public ulong Tick;      // Nanoseconds
        public uint Burst;      // The most frames one tick hands over
        public uint Position;   // The hardware pointer in the ring
    }

    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private Linux? _linux;
    private SoundHostServices? _host;
    private Linux Api => _linux ??= new Linux(new LinuxExports(SoundProvider.ImportModule, _exports!, null));
    private SoundHostServices Host => _host ?? throw new InvalidOperationException("Sound services require a live CPU 0 binding");

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<int>(Init),
        [nameof(Open)] = new Func<long, int>(Open),
        [nameof(Prepare)] = new Action<long, int, int>(Prepare),
        [nameof(Release)] = new Action<long>(Release),
        [nameof(Start)] = new Action<long, int, long, long>(Start),
        [nameof(Stop)] = new Action<long, int, int>(Stop),
        [nameof(Kick)] = new Action<long>(Kick),
        [nameof(Tick)] = new Func<long, long, long, long, int, int>(Tick),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new SoundHostServices(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe Span<byte> Buffer(long address, int length)
    {
        if (_memory == 0 || address <= 0 || length < 0 || (ulong)address > _size || _size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Sound buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    private unsafe ref StreamState StreamAt(long address) =>
        ref MemoryMarshal.AsRef<StreamState>(Buffer(address, sizeof(StreamState)));

    // A machine without a sound card registers no services, and the guest then has no card.
    public int Init()
    {
        if (_host is not { } host) return -Enodev;
        long answer = host.Init();
        if (answer < 0) return -Enodev;
        var api = Api;
        int error = api.Card((int)Math.Min(answer & ~HostCapture, int.MaxValue));
        if (error != 0) return error;
        bool registered = false;
        try
        {
            error = api.Pcm((answer & HostCapture) != 0 ? 1 : 0);
            if (error != 0) return error;
            error = api.RegisterCard();
            registered = error == 0;
            return error;
        }
        finally
        {
            if (!registered) api.FreeCard();
        }
    }

    // Open, Prepare and Release run on CPU 0, the last two under the stream's lock.
    public int Open(long stream)
    {
        int error = Api.Limit(stream, (int)(TickMinimum / 1000), (int)(BufferMinimum / 1000));
        if (error != 0) return error;
        Host.Event((int)StreamAt(stream).Capture, EventOpen, 0, 0, 0);
        return 0;
    }

    public void Prepare(long stream, int channels, int format)
    {
        ref StreamState s = ref StreamAt(stream);
        Flush(ref s);
        if (s.Rate == 0) return;
        s.Tick = Math.Clamp(s.Period * Second / s.Rate, TickMinimum, TickMaximum);
        // The pointer never moves by a whole buffer, which Linux could not tell from no move.
        s.Burst = (uint)Math.Min(s.Buffer == 0 ? 0 : s.Buffer - 1, Math.Max(3 * s.Tick, BurstMinimum) * s.Rate / Second);
        Host.Event((int)s.Capture, EventPrepare, (int)s.Rate, channels, format);
    }

    public void Release(long stream)
    {
        ref StreamState s = ref StreamAt(stream);
        Flush(ref s);
        Host.Event((int)s.Capture, EventClose, 0, 0, 0);
    }

    // Start and Stop run under the stream's lock in atomic context on any CPU. Only CPU 0 can
    // tell the host, so another CPU leaves the event in the stream for Kick. A stream starts
    // at most once and stops at most once between two prepares.
    public void Start(long stream, int cpu, long now, long pointer)
    {
        ref StreamState s = ref StreamAt(stream);
        s.Base = now;
        s.Played = 0;
        s.Position = s.Buffer == 0 ? 0 : (uint)((ulong)pointer % s.Buffer);
        s.Flags |= Running;
        if (cpu != 0)
        {
            s.Flags |= StartLeft;
            Api.Defer(stream);
            return;
        }
        Flush(ref s);
        Api.Arm(stream);
        Host.Event((int)s.Capture, EventStart, 0, 0, 0);
    }

    public void Stop(long stream, int cpu, int drained)
    {
        ref StreamState s = ref StreamAt(stream);
        s.Flags &= ~Running;
        Api.Disarm(stream);
        if (cpu != 0)
        {
            s.Flags = s.Flags & ~StopDrained | StopLeft | (drained != 0 ? StopDrained : 0);
            Api.Defer(stream);
            return;
        }
        Flush(ref s);
        Host.Event((int)s.Capture, EventStop, drained != 0 ? 1 : 0, 0, 0);
    }

    // The work item that another CPU's Start or Stop queued on CPU 0.
    public void Kick(long stream)
    {
        ref StreamState s = ref StreamAt(stream);
        Flush(ref s);
        var api = Api;
        if ((s.Flags & Running) != 0 && api.Armed(stream) == 0) api.Arm(stream);
    }

    // Everything that tells the host of a stream first tells it what is left, in order.
    private void Flush(ref StreamState s)
    {
        if ((s.Flags & (StartLeft | StopLeft)) == 0) return;
        uint flags = s.Flags;
        s.Flags &= ~(StartLeft | StopLeft | StopDrained);
        var host = Host;
        if ((flags & StartLeft) != 0) host.Event((int)s.Capture, EventStart, 0, 0, 0);
        if ((flags & StopLeft) != 0) host.Event((int)s.Capture, EventStop, (flags & StopDrained) != 0 ? 1 : 0, 0, 0);
    }

    /// <summary>
    /// The timer on CPU 0, under the stream's lock. <paramref name="pointer"/> is Linux's hardware
    /// pointer and <paramref name="available"/> the frames a playing program has queued after it.
    /// Returns whether the stream still runs.
    /// </summary>
    public int Tick(long stream, long now, long pointer, long available, int fill)
    {
        ref StreamState s = ref StreamAt(stream);
        Flush(ref s); // A start reaches the host before its frames.
        if ((s.Flags & Running) == 0 || s.Rate == 0 || s.Period == 0 || s.Buffer == 0 || s.Frame == 0) return 0;
        ulong due = now > s.Base ? Frames((ulong)(now - s.Base), s.Rate) : 0;
        ulong want = due > s.Played ? due - s.Played : 0;
        if (want > s.Burst)
        {
            // Late by more than the burst. Skip the missed time instead of catching up,
            // so that the frames the host has queued play on at their pace.
            want = s.Burst;
            s.Base = now - (long)Nanoseconds(s.Played + want, s.Rate);
        }
        if (want == 0) return 1;
        uint position = s.Position, count = (uint)want;
        // A buffer is a whole number of periods, so a period ends where one ends in the ring.
        bool report = position / s.Period != (position + count) / s.Period;
        if (s.Capture != 0) Pull(stream, ref s, position, count);
        else
        {
            // Linux's pointer is where this one was at the last report or call of the program.
            // The frames the program has queued begin that far before this position.
            uint ahead = (position + s.Buffer - (uint)((ulong)pointer % s.Buffer)) % s.Buffer;
            long queued = available - ahead;
            // Without silence filling, the frames past the program's pointer are stale.
            Push(stream, ref s, position, fill != 0 ? count : (uint)Math.Clamp(queued, 0, count));
            // The pointer reached the program's: the end of a drain or an underrun. Linux must see
            // it now, before a write in progress moves past frames that were never sent.
            report |= count >= queued;
        }
        s.Played += count;
        s.Position = (position + count) % s.Buffer;
        // Linux takes each report for a period, and it may stop the stream (Stop, from here).
        if (report) Api.Elapsed(stream);
        return (s.Flags & Running) != 0 ? 1 : 0;
    }

    // The host copies the frames out during the call. What it still has queued is the stream's delay.
    private void Push(long stream, ref StreamState s, uint position, uint frames)
    {
        var host = Host;
        int queued = -1;
        while (frames != 0)
        {
            uint run = Math.Min(frames, s.Buffer - position);
            queued = host.Write(Buffer(s.Area + (long)position * s.Frame, checked((int)(run * s.Frame))));
            frames -= run;
            position = 0;
        }
        if (queued >= 0) Api.Delay(stream, queued);
    }

    // A capture never waits for the host. What the host does not have is silence.
    private void Pull(long stream, ref StreamState s, uint position, uint frames)
    {
        var host = Host;
        while (frames != 0)
        {
            uint run = Math.Min(frames, s.Buffer - position);
            int bytes = checked((int)(run * s.Frame));
            uint filled = (uint)Math.Clamp(host.Read(Buffer(s.Area + (long)position * s.Frame, bytes)), 0, bytes) / s.Frame;
            if (filled < run) Api.Silence(stream, (int)(position + filled), (int)(run - filled));
            frames -= run;
            position = 0;
        }
    }

    // Whole seconds apart from the rest: a stream that plays for days overflows neither.
    private static ulong Frames(ulong nanoseconds, uint rate) =>
        nanoseconds / Second * rate + nanoseconds % Second * rate / Second;

    private static ulong Nanoseconds(ulong frames, uint rate) =>
        frames / rate * Second + frames % rate * Second / rate;
}
