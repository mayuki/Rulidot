# Sound: the guest's sound card on the host's speakers and microphone

This document is the design for sound in Rulidot: a guest program that plays through ALSA or OSS is heard on the
host's speakers, and one that records hears the host's microphone. Milestones 1 to 4 are built (see
[Milestones](#milestones) for what ran where); the guest's side (milestone 5) and what is left open are in
[TODO](#todo).

## In short

- **The kernel's sound card is a C# driver.** rulidot-snd is ALSA card 0 (`rulidot`, "Rulidot audio") with one PCM,
  `hw:0,0`, for playback and optionally capture, and OSS's `/dev/dsp` on top of it.
  [RulidotSoundDriver](../kernel/modules/Sound/RulidotSoundDriver.cs) is linked into the kernel like the input,
  Ethernet, vsock and virtio drivers ([kernel-modules.md](kernel-modules.md#use-sound)) and calls its host through four
  typed services. It replaces upstream's kwsnd, whose five imports (`wasm_driver_sound_*`) the first milestones
  answered without a kernel change; the card's limits, its pacing and its events are kwsnd's.
- **The kernel's end is small and never blocks.** `SoundDevice` (`Rulidot.Host`) answers the driver on CPU 0's
  thread: it reports the stream's state changes, hands the PCM the guest played to an `ISoundSink` straight out of
  guest memory, and fills what the guest records from an `ISoundSource`. The application chooses the sink and the
  source (`LinuxMachineOptions.Sound`); without them the machine has no sound card, as today.
- **The host's audio is a project of its own, on the operating system's APIs.** `Rulidot.Audio` plays and records
  through WASAPI on Windows, Core Audio (AudioQueue) on macOS and PulseAudio or ALSA on Linux, by P/Invoke and
  source-generated COM, with no native library to ship and nothing that Native AOT refuses. Between the guest and
  the device sits a managed converter: the guest's format to the device's, and a resampler whose ratio follows the
  fill of the buffer, because the guest plays by the host's monotonic clock and the device by its own crystal.
- **Where it shows.** The CLI gets `--sound`, `--sound-wav FILE`, `--sound-in` and `--sound-in-wav FILE` (upstream's
  names); the desktop apps play by default and record only when asked; the library gets `SoundOptions`, the sinks
  and sources above and `LinuxMachine.Sound` for the state and counters. Snapshots keep the streams' state, as
  upstream's do.
- **What the card does not give** (unsigned 8-bit and signed 16-bit only, one or two channels, 8–48 kHz, one stream at a
  time, no mixer controls) is for the guest's user space to work around (dmix, a sound server) or for a later
  virtio-snd device (a kernel change), which would reuse `Rulidot.Audio` unchanged. See [Later](#later-virtio-snd).

## What the kernel has: rulidot-snd

The driver has two parts. [rulidot_snd.c](../kernel/patches/0019-kernel-managed-snd.patch) owns the Linux objects:
the card, its PCM, and each open stream with its timer, its work item and 64 bytes of state.
[RulidotSoundDriver](../kernel/modules/Sound/RulidotSoundDriver.cs) decides the rest in C#: whether there is a card,
each stream's pacing, what the host is told and in which order. It keeps all of a stream's state in those 64 bytes
of Linux's memory, so a snapshot holds it and a restored machine's fresh driver goes on with a stream that runs.
Both are based on upstream's `sound/drivers/kwsnd.c` by Pooya Parsa, and what follows is as it was there unless it
says otherwise.

### The card

| | |
|---|---|
| ALSA card | 0, id `rulidot`, driver `rulidot-snd`, short name "Rulidot audio", long name "Rulidot host audio, N Hz preferred" (or without the rate) |
| PCM | `hw:0,0`: `/dev/snd/pcmC0D0p` for playback; `/dev/snd/pcmC0D0c` when the host offers capture |
| OSS | `/dev/dsp`, `/dev/audio` (`CONFIG_SND_PCM_OSS`); 8 kHz unsigned 8-bit mono by OSS's defaults |
| Formats | `U8`, `S16_LE`; 1 or 2 channels, interleaved |
| Rates | continuous from 8,000 to 48,000 Hz (no resampling is needed in the guest for any common rate) |
| Access | `MMAP`, `MMAP_VALID`, `INTERLEAVED`, `BLOCK_TRANSFER`; no `PAUSE`, no `RESUME` |
| Buffer | at most 64 KiB (341 ms at 48 kHz stereo 16-bit) and at least 10 ms; periods of 64 B–32 KiB and at least 2 ms, 2–1,024 of them, a whole number |
| Controls | none: no mixer element, no volume |
| Nodes | the base initramfs's mdev rule makes `/dev/dsp*`, `/dev/audio*`, `/dev/mixer*` and `/dev/snd/*` mode 660, group `audio` |

### How it plays

rulidot-snd is a timer-driven card, like ALSA's dummy driver: there is no device that consumes the buffer, so the
driver decides by the kernel's clock how much has been played. At `prepare` it computes a tick, the period's duration clamped
to 2–10 ms, and a cap of `min(buffer − 1, rate × max(3 ticks, 15 ms))` frames. At `start` it notes the time
(`ktime_get`) and starts an hrtimer. At each tick:

1. The frames due are `rate × (now − start) / 1e9`; those not handed over yet are pending.
2. If more than the cap are pending (the tick came late), the start is moved forward so that only the cap is: the
   stream falls behind real time by the excess rather than catching up in one burst.
3. Playback: the pending frames are handed to the host from the DMA buffer, one call of `Write` per contiguous
   run (two where the buffer wraps). The host's answer is the frames it still has queued, which programs
   see as part of their delay (`snd_pcm_delay`, the A/V sync of players).
4. Capture: the pending frames are asked of the host with `Read`; what it does not give is
   silence (`snd_pcm_format_set_silence`), and the stream goes on.
5. The hardware pointer advances (`snd_pcm_period_elapsed` where a period is complete) and the timer is forwarded.

So the guest's stream runs by the guest's monotonic clock, which is the host's (`Stopwatch`, see
[architecture.md](architecture.md), WASI), and nothing the host answers slows it down or speeds it up. That is
the one fact the host's design turns on ([Clocks, latency and drift](#clocks-latency-and-drift)).

The frames due are counted in whole seconds and the rest apart. kwsnd multiplied the time since the start by the
rate, which wraps after 106 hours of one stream at 48 kHz.

### The host services

The driver finds these under `rulidot_snd` on CPU 0 ([direct host services](kernel-modules.md#direct-host-services)).
A machine without `Sound` registers none. The driver then says that there is no card, without a call into Linux.

| Service | Type | Meaning |
|---|---|---|
| `Init` | `Func<long>` | The probe, at boot. Negative: no card. Otherwise the host's preferred rate (0 if none; shown in the long name only) OR'd with `1 << 30` when the card has a capture substream |
| `Event` | `Action<int, int, int, int, int>` (capture, event, rate, channels, format) | A stream changed, the capture stream with `capture` 1: 0 close, 1 open, 2 prepare (with the format: rate, channels, 1 = `U8` / 2 = `S16_LE`), 3 start, 4 stop (`rate` 1: the stop that ends a drain; otherwise an underrun, a drop or a close while running) |
| `Write` | `Func<ReadOnlySpan<byte>, int>` | PCM played, a run of the stream's ring in the prepared format. Returns the frames still queued on the host after it |
| `Read` | `Func<Span<byte>, int>` | A run of the ring to fill with recorded PCM. Returns the bytes written, whole frames |

The spans are over the kernel's memory and valid during the call only. The driver makes them after checking the
ring's address and length against that memory.

On the SMP kernel every call is made on CPU 0, where alone the services are bound. Linux runs the driver's `Open`,
`Prepare` and `Release` there through `kw_host_call` (a work item on CPU 0 while the caller sleeps). `Start` or
`Stop` on another CPU, in atomic context, leaves its event in the stream's state and queues a work item on CPU 0
(`Kick`), which tells the host and arms the timer there. Whatever tells the host of a stream first tells what was
left, so the host sees the events in order. The timer is pinned (`HRTIMER_MODE_REL_PINNED`), so the ticks, and with
them the reads and writes, are CPU 0's. `SecondaryCpu` needs nothing new.

## Goals and non-goals

1. A guest program that plays through ALSA (`hw:0,0`, `default`, `plughw`) or OSS (`/dev/dsp`) is heard on the host's
   default output device, in order and without gaps while the guest keeps up, with its delay reported to it.
2. A guest program that records hears the host's default input device, only while it records.
3. Library users choose where the sound goes and comes from: the host's devices, a file, their own code.
4. No kernel change for the first milestones; a machine without `Sound` is exactly as today.
5. All three hosts (Windows, Linux, macOS), x64 and arm64; Native AOT and trimming (the CLI has an AOT build).
6. Snapshots of a machine with a sound card, at least as upstream has them.
7. Later: several guest programs at once, surround, float formats.

Not goals: sound in containers (`rulic`), hardware MIDI, Bluetooth audio, mixer controls that change the host's
volume, echo cancellation.

## Options

| | Kernel change | Formats, streams | Clock master | Host work | Status |
|---|---|---|---|---|---|
| **A timer-driven card (kwsnd, now rulidot-snd)** | **none at first; the C# driver since** | **`U8`/`S16_LE`, ≤ 2 ch, ≤ 48 kHz; one stream** | **the guest's (the host's monotonic clock)** | **4 host services, drift control** | **chosen first** |
| virtio-snd on rulidot-virtio | `CONFIG_SND_VIRTIO=y` and a rebuild | anything the spec has; several streams, jacks, channel maps | the host's device (buffers return as they are played) | an `IVirtioDevice` (control, event, tx, rx queues) | [later](#later-virtio-snd) |
| OSS `/dev/dsp` as a managed device (rlcdev) | none | what the C# side implements | the host's | `read`/`write`/`ioctl` of OSS in C# | no: no `mmap`, no ALSA |
| A PulseAudio server on the host (as WSLg) | none | Pulse's; mixing and per-stream volume on the host | the host's | the Pulse native protocol in C#, over vsock or the NAT | no for now: large, and only Pulse clients |
| A sound server in the guest, its output sent out | none | its own | the guest's | as rulidot-snd | a guest-side option on top of rulidot-snd, not instead |

kwsnd came first because it was there: the driver, its OSS layer and the contract were upstream's, and the host's
side is a few hundred lines. The driver is Rulidot's own since, with the same card. Its limits are real but
secondary for the first uses (a terminal program that beeps, a player, a browser in the desktop app). What the host
builds for it, the audio of the host's operating system with its conversion and drift control, is not the
driver's: a virtio-snd device would sit on the same `ISoundSink` and `ISoundSource` and the same `Rulidot.Audio`.

## Architecture

```text
guest program        aplay, speaker-test, mpv, Chromium (ALSA); cat > /dev/dsp (OSS)
                                   │ ALSA PCM (mmap or read/write)
guest kernel   rulidot-snd (C#, in the kernel's assembly): card 0, hw:0,0, hrtimer every 2–10 ms (CPU 0)
                 Event(capture, event, rate, channels, format)          Write(span) / Read(span)
═══════════════════════════════════════════════════════════════════════════════════════ kernel ⇅ host
Rulidot.Host   SoundDevice: the host services, state, counters; never blocks, never throws into the kernel
                 │ OnStateChanged, Write(span over guest memory)     OnStateChanged, Read(span over guest memory)
                 ▼                                                    ▲
               ISoundSink (new)                                     ISoundSource (new)
                 ├─ null, WAV file, callback (Rulidot.Host)           ├─ silence, tone, WAV file (Rulidot.Host)
                 └─ HostAudioOutput (Rulidot.Audio)                   └─ HostAudioInput (Rulidot.Audio)
                      ring (SPSC) → convert → resample (drift) ─▶ device thread: WASAPI / AudioQueue / Pulse / ALSA
```

## The kernel's end: SoundDevice

`SoundDevice` is a device of `KernelHost` like `NetDevice` and `VsockDevice`: made in the constructor from
`KernelOptions.Sound` (null: none) and registered with the machine's `KernelHostServices` for `rulidot_snd` on
CPU 0. When the kernel starts, and again on a restore, the driver's `BindHostServices` resolves the four delegates
and checks their types once. No call looks up a name afterwards.

```csharp
private Delegate Resolve(string name) => name switch
{
    nameof(Init) => new Func<long>(Init),
    nameof(Event) => new Action<int, int, int, int, int>(Event),
    nameof(Write) => new Func<ReadOnlySpan<byte>, int>(Write),
    nameof(Read) => new Func<Span<byte>, int>(Read),
    _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
};
```

- **Init** answers `PreferredRate` (the option's, or the sink's; kept below 1,000,000) OR'd with `1 << 30` when
  there is an `Input`. It notes that the kernel asked (`Probed`: false on a kernel without the driver, so an
  application can say so). Without options there is no `SoundDevice` and nothing to ask.
- **Events** are parsed as upstream does: an unknown event is ignored; a `prepare` whose format is not `U8` or
  `S16_LE`, whose channels are not 1 or 2 or whose rate is 0 is logged once and ignored; a `stop` with `rate` 1 is a
  drain. The state (`Open`, `Running`, `Format`) is derived from the event alone (open and close clear the format,
  prepare sets it), counted (`Opens`, `Starts`, `Stops`), and given to the sink or the source.
- **Write** takes whole frames of the prepared format (`pcm.Length / FrameBytes`) and gives the sink the driver's
  `ReadOnlySpan<byte>` over guest memory: no copy here, the sink copies what it keeps. Without a format, with nothing to write or without a sink it returns 0. It counts
  chunks and frames, and `MaxLag`: the largest shortfall of frames received against frames due by the host's clock
  since the start, which is how much a sink must hold to play without gaps (upstream's `maxLagMs`). The sink's
  answer is clamped to `0..int.MaxValue`.
- **Read** answers 0 unless the capture stream runs with a format; it gives the source a `Span<byte>` over guest
  memory of the whole frames asked for and returns the bytes of the frames the source wrote; the kernel fills the
  rest with silence. It counts frames and silent frames.
- **Nothing reaches the kernel as an exception.** A sink or source that throws is logged (once per kind of failure,
  not per tick) and treated as having taken or given nothing: an exception out of a host service would unwind
  through the kernel and end the machine.

The rules for sinks and sources follow from where they are called, and are those of the other devices' calls:
on the kernel's CPU 0 thread, every 2 to 10 ms while a stream runs, with the guest stopped until they return. So a
sink or source copies, enqueues and returns; it does not wait for a device, open one, write a file or take a lock
that another thread holds for long. Opening and closing the host's device in `OnStateChanged` is therefore deferred
to a thread of the sink's own. (The WAV sink writes on a background writer for the same reason.)

## Host audio: Rulidot.Audio

A new project and package, MIT, referenced by `Rulidot.Cli`, `Rulidot.Desktop.Windows` and
`Rulidot.Desktop.Avalonia`, and by applications that want the host's devices. `Rulidot.Host` does not reference it:
the containers' engine, the Aspire and Testcontainers integrations and every application that does not want sound
take no audio code, and a library user can bring a sink of their own.

### The operating system's APIs, not a native library

| Host | Output | Input | Binding |
|---|---|---|---|
| Windows | WASAPI shared mode, event-driven (`IAudioClient`, `IAudioRenderClient`) on the default render endpoint | WASAPI shared capture (`IAudioCaptureClient`) | `[GeneratedComInterface]` (source-generated `ComWrappers`, AOT-safe) and `LibraryImport` of `ole32` |
| macOS | AudioQueue output (`AudioQueueNewOutput`, its own thread) | AudioQueue input | `LibraryImport` of `AudioToolbox.framework`, callbacks as `delegate* unmanaged` |
| Linux | PulseAudio's simple API (`libpulse-simple.so.0`: PipeWire's Pulse server answers it too), else ALSA's `default` (`libasound.so.2`) | the same | `LibraryImport`, loaded with `NativeLibrary.TryLoad`: missing libraries mean no host audio, not a failure |

These are part of each system (or of every Linux desktop), so nothing is downloaded or shipped, unlike
virglrenderer. Cross-platform native libraries (PortAudio, miniaudio, SDL, OpenAL Soft) would each be a native
binary per runtime identifier to build or fetch, which this project avoids; managed wrappers (NAudio) cover one
system. Each backend is a few hundred lines, behind one internal interface:

```csharp
internal interface IAudioEndpoint : IDisposable
{
    AudioDeviceFormat Format { get; }      // the device's rate and channels; samples are float32
    TimeSpan Latency { get; }              // what the device holds after what it was given
    // The backend's thread calls Render for every period it needs filled (output) or Capture with every
    // period it got (input), at the device's pace.
}
```

Every backend opens a float32 stream that does not change with the guest's streams: WASAPI in the engine's mix
format (`GetMixFormat`, usually 48 kHz), the others at 48 kHz stereo, which AudioQueue, the Pulse server or
alsa-lib's `plug` converts to the device's own once and for all. The guest's format and the drift are the
converter's below, the same on every system ([why](#a-resampler-of-our-own)). A device that goes away (`AUDCLNT_E_DEVICE_INVALIDATED`, a
change of the default endpoint through `IMMNotificationClient`) is reopened on the new default; the guest notices
nothing but a gap.

### A resampler of our own

Decided: `Rulidot.Audio` converts and resamples itself, on every system and in both directions, rather than leaving
it to the operating system. The drift has to be corrected whichever is chosen, and the systems cannot all do it:

| | Converts the format | Adjusts the rate while playing |
|---|---|---|
| WASAPI, output | yes (`AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM`, `SRC_DEFAULT_QUALITY`) | yes, in shared mode (`AUDCLNT_STREAMFLAGS_RATEADJUST`, `IAudioClockAdjustment::SetSampleRate`, which must not be called from the real-time thread) |
| WASAPI, input | yes | **no**: `RATEADJUST` is for rendering endpoints only (`GetService` fails with `AUDCLNT_E_WRONG_ENDPOINT_TYPE`) |
| AudioQueue | yes | yes, by its playback rate (`kAudioQueueParam_PlayRate` with the varispeed time-pitch algorithm) |
| PulseAudio | yes | only in the asynchronous API (`PA_STREAM_VARIABLE_RATE`, `pa_stream_update_sample_rate`), not the simple one |
| ALSA | through its `plug` layer | **no** |

So a managed resampler with a variable ratio is needed anyway (recording on Windows, ALSA), and once it is there,
using it everywhere gives:

- **one behaviour**: the same drift control, priming and underrun handling on four backends, instead of four
  mechanisms of which two are missing;
- **a device that stays open across streams**: a guest that plays a 44.1 kHz file after a 48 kHz one changes only
  the converter's ratio, while WASAPI's own conversion is fixed when the stream is initialized, and
  `IAudioClient::Initialize` can be called once per client: a new stream format would mean a new client;
- **tests without hardware**: the converter and the controller run against a simulated device clock in CI
  ([Testing](#testing)), where the systems' converters can only be checked by hand.

What it costs: a polyphase filter and a PI controller, a few hundred lines, and some 3 million multiply-adds a
second for a stereo stream. Where guest and device have the same rate (48 kHz, the common case) the ratio stays
within ±0.2 % of 1. The systems' converters are mature and would be less code; if one ever sounds or costs better,
a backend can use it behind `IAudioEndpoint` (WASAPI's conversion and rate adjustment for output, say) without a
change to anything above it.

### Playback: ring, conversion, drift

`HostAudioOutput : ISoundSink, IAsyncDisposable`:

- **Write** (kernel thread) copies the guest's bytes into a single-producer, single-consumer ring (`Volatile` head
  and tail; 256 KiB, more than a second of the largest format) and returns what is queued: the PCM in the ring
  (counted exactly, without the records' headers) and in the resampler, plus the device's latency, in the stream's
  frames. What does not fit is dropped and counted.
- **OnStateChanged** (kernel thread) writes the change into the same ring as a record, in order with the PCM
  (`PlaybackQueue`: the format, a start, a drain, a drop), and has the sink's control thread open the device at the
  guest's `open` (so that `start` finds it warm). The device's thread primes at a start, plays the ring out at a
  drain, and at a drop (`snd_pcm_drop`, an underrun, a close while running) skips everything before it at once: the
  producer counts a drop before it writes its record, and the consumer, seeing the count ahead, skips up to the
  record. The device is closed some seconds after the last `close` (programs that open the card for every sound
  effect do not reopen the host's device each time). The ring is written only while a device runs: the control
  thread opens the device, empties the ring, then lets the kernel's thread write and gives the new pump the stream
  as it is then, so a pump never meets records of the time before it. What the guest plays while the device opens
  (milliseconds, the first time and after an idle close) is dropped, and counted.
- **Render** (the device's thread) takes frames from the ring, converts them to float (`U8`: `(x − 128) / 128`;
  `S16_LE`: `x / 32768`), maps the channels (mono to both, stereo to mono by the mean, stereo to more channels by
  the front pair) and resamples to the device's rate with a polyphase windowed-sinc filter (32 taps; 44.1 → 48 kHz
  without the audible loss of linear interpolation), whose ratio is
  `guestRate / deviceRate × (1 + adjust)`.
- **Drift.** `adjust` keeps the ring's fill at its target (`TargetLatency`, 40 ms by default) by a PI controller on
  the smoothed fill, limited to ±0.2 %, a pitch change of 3.5 cents that nobody hears and ten times the largest
  drift between two crystals. Without it a stream of a guest whose clock is 50 ppm faster than the device's would
  gain 180 ms an hour and finally drop; with it the fill stays put.
- **Prime and underrun.** At `start`, and after an underrun, the output is silence until the ring holds the target
  (or the stream's drain is in it: a sound shorter than the target), so that one late tick does not become a crackle
  of tiny gaps. An empty ring while running is an underrun: counted, and primed again.
- **Cut back.** A queue four times its target and 100 ms more (a device that took nothing for a while, or a large
  block at once, as a Pulse null sink does at its start) is cut back to the target by skipping its oldest PCM,
  counted with the dropped frames: the drift control's 0.2 % would take minutes to shed a second. Its integral takes
  only errors near the target, so that such a transient is not taken for a difference of the clocks.

### Recording

`HostAudioInput : ISoundSource, IAsyncDisposable` is the reverse: the device's thread converts each captured period
to the guest's format and rate (the same resampler, its ratio steered by the fill of this ring) and writes it into a
ring; `Read` on the kernel thread copies whole frames out of it. As upstream's capture pacer, it starts giving
frames once the target is there (`TargetLatency`, 40 ms by default) and drops the oldest past 200 ms, so a guest that stalled does not hear the past. The
microphone is opened at the capture stream's `start` and closed at its `stop` or `close`: the operating system's
recording indicator is on exactly while a guest program records.

### Native AOT and trimming

Everything is `LibraryImport`, `GeneratedComInterface` and function pointers (`delegate* unmanaged` with
`[UnmanagedCallersOnly]` for AudioQueue's callbacks); no `ComImport`, no runtime-generated marshalling, no
reflection. The audio threads are threads of their own, at `ThreadPriority.Highest`, on Windows registered with
MMCSS (`AvSetMmThreadCharacteristicsW(L"Pro Audio")`).

## Clocks, latency and drift

| Stage | Duration |
|---|---|
| A tick of rulidot-snd (the period, clamped) | 2–10 ms |
| The host's ring, kept at the target | 40 ms (`TargetLatency`) |
| The device's own buffer (WASAPI's shared period, AudioQueue's buffers, Pulse's target length) | 10–20 ms |
| Together | about 55–70 ms, reported to the guest as delay |

**The guest's ticks must come on time.** A tick that comes more than the cap late (15 ms for periods up to 5 ms)
makes the guest's stream slip; the guest then plays slower than real time and the host's ring runs dry. On Linux and
macOS the kernel's idle wait (`KernelHost.Idle`: an `AutoResetEvent` on the UP kernel, a futex or the waiters' table
on the SMP kernel) wakes within tens of microseconds. On Windows it has the system's timer resolution, typically
15.6 ms, so a tick of 2–5 ms arrives up to 15.6 ms late. While a stream runs (from `start` to `stop`) the host on
Windows therefore asks for 1 ms (`timeBeginPeriod(1)`, `timeEndPeriod(1)` at the end). Since Windows 10 version
2004 that affects only this process; Windows 11 stops guaranteeing it to a window-owning process that is occluded,
minimized or otherwise invisible or inaudible to the user, and a process that plays is audible. Making the idle wait itself a high-resolution waitable timer
(`CreateWaitableTimerExW` with `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`, Windows 10 1803 and later) would help the
guest's other timers too and is worth measuring separately; it is not needed for sound.

**A guest that is busy** delivers its ticks when its CPU returns to the kernel: an emulated CPU running a codec
leaves the kernel at the end of each slice of guest code, and the ticks come late by up to that. `MaxLag` and the
underrun count say how often; the target latency is an option for hosts that need more.

**The guest's delay is honest**: `Write` returns what is queued after the guest's frames, ring and device included,
so a player that keeps video in step with `snd_pcm_delay` (mpv, Chromium) stays in step.

## Public API

In `Rulidot.Devices` (assembly `Rulidot.Host`), beside `VirtioGpuOptions`:

```csharp
namespace Rulidot.Devices;

/// <summary>The sample formats rulidot-snd offers (SNDRV_PCM_FORMAT_*).</summary>
public enum SoundSampleFormat { U8 = 1, S16LE = 2 }

/// <summary>An interleaved PCM format.</summary>
public readonly record struct SoundFormat(int Rate, int Channels, SoundSampleFormat Sample)
{
    public int FrameBytes => Channels * (Sample is SoundSampleFormat.U8 ? 1 : 2);
}

public enum SoundEvent { Open, Prepare, Start, Stop, Drain, Close }

/// <summary>What a guest program is doing with a stream of the card.</summary>
public readonly record struct SoundState(bool Open, bool Running, SoundFormat? Format);

/// <summary>Where the guest's playback goes. Called on the kernel's thread: copy, enqueue, return.</summary>
public interface ISoundSink
{
    /// <summary>The rate the host prefers (its device's), shown in the card's long name; 0 for none.</summary>
    int PreferredRate => 0;
    void OnStateChanged(SoundState state, SoundEvent change) { }
    /// <summary>PCM the guest played, whole frames of <paramref name="format"/>, valid during the call only.
    /// Returns the frames still queued for output after it (the guest's delay), or 0.</summary>
    int Write(ReadOnlySpan<byte> pcm, SoundFormat format);
}

/// <summary>Where the guest's recording comes from. Called on the kernel's thread: copy and return.</summary>
public interface ISoundSource
{
    void OnStateChanged(SoundState state, SoundEvent change) { }
    /// <summary>Writes up to <c>pcm.Length / format.FrameBytes</c> frames; returns how many. The rest is silence.</summary>
    int Read(Span<byte> pcm, SoundFormat format);
}

public sealed record SoundOptions
{
    /// <summary>Where playback goes; null drops it (the card is still there).</summary>
    public ISoundSink? Output { get; init; }
    /// <summary>Where recording comes from; null: the card has no capture substream.</summary>
    public ISoundSource? Input { get; init; }
    /// <summary>The rate in the card's long name; 0 takes the sink's.</summary>
    public int PreferredRate { get; init; }
}
```

With the helpers `SoundSinks.Null`, `SoundSinks.Wav(path)` (`WavSoundSink`: the first stream's format, later ones
converted, the header written at every stop and at disposal) and `SoundSinks.Create(write, onStateChanged)`;
`SoundSources.Silence`, `SoundSources.Tone(hertz, amplitude)` and `SoundSources.Wav(path)` (8- or 16-bit PCM,
mixed to the stream's channels and resampled to its rate, once from the first recording on, then silence).
`KernelOptions.Sound` and `LinuxMachineOptions.Sound` take the options (null, the default: no card);
`LinuxMachine.Sound` is the `SoundDevice`: `Probed`, `HasCapture`, `Playback` and `Capture` (`SoundState`),
`Statistics` and `CaptureStatistics`. (No event of its own: an application that wants the changes has its sink or
source tell it.) `SoundSinks.Create` takes a `Func<ReadOnlySpan<byte>, SoundFormat, int>` (a span as a type argument,
which .NET 9's `allows ref struct` permits), and `MonoSoundSource` is the base of a source of mono floats.

In `Rulidot.Audio`:

```csharp
namespace Rulidot.Audio;

public static class HostAudio
{
    /// <summary>The backend this process would use ("wasapi", "audioqueue", "pulse", "alsa"), or null.</summary>
    public static string? Backend { get; }
    /// <summary>The default output device as a sink, or null where the host has no audio (logged).</summary>
    public static HostAudioOutput? OpenOutput(HostAudioOptions? options = null);
    /// <summary>The default input device as a source, or null. Nothing is recorded until a guest stream starts.</summary>
    public static HostAudioInput? OpenInput(HostAudioOptions? options = null);
}

public sealed record HostAudioOptions
{
    public TimeSpan TargetLatency { get; init; } = TimeSpan.FromMilliseconds(40);
    /// <summary>What failed: a device that cannot be opened, or one that went away.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>The devices opened, with their formats.</summary>
    public Action<string>? Trace { get; init; }
}
```

`HostAudioOutput` and `HostAudioInput` have `Statistics` (underruns, frames dropped, the current drift adjustment,
the device's format and latency) and a `Volume` (0–1, applied in the converter, for an application's own mute
button: the guest has no mixer control).

What a program does with it:

```csharp
using Rulidot;
using Rulidot.Audio;
using Rulidot.Devices;
using Rulidot.Networking;

using var network = new NetStack(new NetStackOptions());
await using var speakers = HostAudio.OpenOutput();   // null where the host has no audio: the guest's sound is then dropped
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = await DistroImages.FetchAsync("debian"),
    Network = network,
    Sound = new SoundOptions { Output = speakers },  // no Input: no capture, no microphone
});
await machine.StartAsync();
await machine.ExecuteAsync("sh", ["-c", "apt-get install -y alsa-utils && speaker-test -c 2 -t sine -l 1"]);
```

And a sink of one's own, a level meter that keeps nothing (read from the UI thread while the kernel's thread writes):

```csharp
using System.Runtime.InteropServices;
using Rulidot.Devices;

sealed class PeakMeter : ISoundSink
{
    private readonly Lock _gate = new();
    public float Peak { get { lock (_gate) return field; } private set { lock (_gate) field = value; } }

    public int Write(ReadOnlySpan<byte> pcm, SoundFormat format)
    {
        float peak = 0;
        if (format.Sample is SoundSampleFormat.S16LE)
            foreach (short s in MemoryMarshal.Cast<byte, short>(pcm)) peak = MathF.Max(peak, MathF.Abs(s / 32768f));
        else
            foreach (byte b in pcm) peak = MathF.Max(peak, MathF.Abs((b - 128) / 128f));
        Peak = peak;
        return 0;
    }
}
```

## CLI and desktop apps

`rulidot` takes upstream's names, with the host's devices as the default where upstream's CLI has none. Decided:
`--sound` alone plays on the host's speakers, which is what a user of Rulidot means by it; upstream's meaning, a
card whose output is dropped, is `--sound=null`.

| Option | |
|---|---|
| `--sound[=host\|null]` | A sound card whose playback goes to the host's default output (`host`, the default) or is dropped (`null`, upstream's `--sound`) |
| `--sound-wav FILE` | A sound card whose playback is written to `FILE` as a WAV |
| `--sound-in[=host\|tone]` | Capture on the card from the host's default input (`host`) or a 440 Hz tone (`tone`, upstream's `--sound-in`); implies `--sound` |
| `--sound-in-wav FILE` | Capture that plays `FILE` to the guest once, then silence; implies `--sound` |

`-v` prints the card's state changes and, at exit, the counters (opens, starts, stops that were not drains, frames,
the largest lag, underruns), as upstream's CLI does.

The desktop apps (`Rulidot.Desktop.Windows`, `Rulidot.Desktop.Avalonia`) give the guest a card with the host's
output by default (decided; `--no-sound` for none), since a desktop's apps are expected to be heard, and capture
only with `--sound-in`, since a microphone open without the user asking is not acceptable. Their `--control` pipe
gets `sound`, which prints the card's state and counters for scripted checks.

[Rulidroid](../src/Rulidroid/api37/README.md#speaker-output) connects the Android 17 speaker mix to kwsnd.
It provides playback only. Set `RULIDOT_AUDIO=none` to keep the guest card silent.
On macOS, `RULIDOT_AUDIO_OUTPUT_UID` selects a Core Audio device for this process's output queues.
With no override, AudioQueue follows the system default.

## Guest user space

- **The base shell** (BusyBox) has OSS: `cat sound.raw > /dev/dsp` plays 8 kHz unsigned 8-bit mono, `dd if=/dev/dsp
  bs=8000 count=1` records a second. That is what the integration tests use.
- **Alpine and Debian** need `alsa-utils` (`aplay`, `arecord`, `speaker-test`) and their players' ALSA plugins.
  alsa-lib's `default` for a card it has no configuration file of (`pcm/default.conf`; rulidot-snd has none) falls back
  to `plug:hw:0`, which converts any format to the card's: everything plays, one program at a time (to be confirmed
  on both images).
- **Who may open the card.** The base initramfs's mdev rule gives `/dev/snd/*` to group `audio`; whether the distro
  images do the same, and whether their user (uid 1000) is in `audio`, is to be checked. The desktop app's session
  script is where to fix it if not (`chgrp audio`, `usermod -aG audio`).
- **Several programs at once** need mixing in the guest: an `/etc/asound.conf` with `dmix` (and `dsnoop` for
  recording) over `hw:0,0`, plus `softvol` for a "Master" control that ALSA mixers and some programs expect. The
  desktop app writes one at its first start (milestone 5). A sound server in the guest (PipeWire with its Pulse
  server, or PulseAudio) does the same and more, and is what Firefox needs as distributions build it (through
  Pulse); it costs
  emulated CPU for its mixing and resampling, which is why it is the user's choice rather than the default.
  Chromium plays through ALSA when there is no Pulse server.

## Snapshots

A machine with a sound card can be in a snapshot, as upstream's can: `DeviceSnapshots` gets `Sound` and `SoundIn`,
each the stream's state (open, running, format; null inside where the kernel had not probed), in upstream's JSON
shape (`"sound": {"state": {...}}`, `"soundIn"`). The kernel's side of the stream (its timer, its start time) is in
the memory, and the restored monotonic clock goes on from the snapshot's, so the guest's stream continues. On restore
the host replays the state to the new sink and source (open, then prepare with the format, then start), which opens
the host's device as if the program had just started; what was queued on the host at the snapshot is lost, a gap
of at most the target latency. A restore needs the card configured as it was (with capture or without), as for the
other devices; the sinks and sources may be others.

## Containers

None: a container's machine gets no card, and `rulic run --device /dev/snd` is not a goal. The containers' template
snapshots are of machines without one, and a restore keeps it so.

## Robustness, privacy and security

- **The guest is untrusted.** The driver checks a stream's state and every run of its ring against the kernel's
  memory before it makes a span; lengths are taken in whole frames; an unknown event or format is ignored, not
  trusted. A sink sees one or two channels of `U8` or `S16_LE` at 1 to 384 kHz (the driver's are 8 to 48), because
  `SoundDevice` refuses others.
- **The host's microphone** is never opened without `Input` (CLI `--sound-in`), and opened only while a guest stream
  records. On Windows the user's privacy settings can deny desktop apps the microphone; capture then fails to open
  and the guest records silence (logged once). On macOS the process needs the microphone permission: an app bundle
  needs `NSMicrophoneUsageDescription`, a command-line program asks through its terminal.
- **A host without audio** (a server, a container, a CI machine) gets `null` from `HostAudio.OpenOutput`, and a card
  whose sound is dropped; nothing fails.
- **A slow or throwing sink** cannot stall or end the guest: the call copies and returns, exceptions are caught.

## Performance

At 48 kHz stereo 16-bit the guest hands over 192 KB a second in 100–500 calls, each a copy of 0.4–2 KB: nothing
measurable beside the guest's own work. What does cost is the timer: a stream with 2 ms periods wakes CPU 0 500
times a second, idle or not, as the same program would on hardware with a timer-driven card. The converter's
resampler is some 3 million multiply-adds a second for a stereo stream. The guest's own decoding (MP3, Opus, AAC)
runs on the emulated CPU and is the real cost of playing media; it is measured in milestone 2 with `mpv` and with
Chromium playing a video, for how much of a CPU each takes and whether `MaxLag` stays below the target.

## Testing

- **Unit tests** of the driver (`tests/Rulidot.Kernel.Modules.Test/RulidotSoundDriverTests.cs`) against simulated
  Linux bindings and host services, with the stream's state and ring in a byte array: the card made or not and what
  a failed step frees, the tick and the burst of each period, the frames a tick is worth, the ring's wrap, frames
  past the program's pointer, a late tick, a stream that runs for weeks, capture with silence for what the host
  lacks, the events of another CPU told in order on CPU 0, a stop from within the tick's own report, and state or
  rings outside the kernel's memory.
- **Unit tests** of the host's end (`tests/Rulidot.Host.Test/SoundDeviceTests.cs`), calling the services as the
  driver does: the registration for CPU 0 and the delegates' types, `Init`'s answers (no options, a preferred rate,
  capture), event parsing (unknown events, bad formats, drain), `Write` of partial frames and without a format, a
  throwing sink, the statistics and `MaxLag`; `Read` with and without a running capture, partial answers from the
  source. The WAV sink and source (headers, conversion), the tone.
- **Unit tests** of `Rulidot.Audio` (`tests/Rulidot.Audio.Test`) against a simulated device whose clock is a
  parameter, without any audio hardware: the ring under concurrent use, the conversions, the resampler (sines from
  8, 44.1 and 48 kHz to 48 and 44.1 kHz, the error below −60 dB; a ratio changed every period without a jump), the
  drift control holding the queue for ten simulated minutes with the device 150 ppm faster and slower, without an
  underrun and the correction within 60 ppm of the difference, prime, drain, drop and underrun, the cut back, and
  the sink and the source against a backend the test drives (the device opened at the guest's open and closed when
  idle, one that cannot be opened, one that fails and is opened again, the microphone open only while recording).
- **Integration tests** (`tests/Rulidot.Test/SoundTests.cs`), the base shell with a recording sink: a known pattern
  through `/dev/dsp` arrives byte for byte, with open, prepare (8,000 Hz, 1 channel, `U8`), start, drain and close,
  and takes its real time (a second of sound in 0.9–1.5 s); a tone recorded with `dd if=/dev/dsp` is not silence;
  the same on two CPUs; a machine without `Sound` has no card (no `/sys/class/sound/card0`, no
  `/dev/snd/pcmC0D0p`; the kernel has no `/proc/asound`) and its log says `rulidot-snd: no host audio`; the card's long
  name has the preferred rate; a snapshot taken while playing and restored replays open, prepare and start to the
  new sink and goes on, and a machine without the card cannot resume it.
- **Through a real audio system** (Linux, Ubuntu 24.04 in the container that runs the tests, PulseAudio 16.1 with a
  null sink, the guest's base shell on the real kernel; not a test of the repository, since it needs the server):
  - *Playback, Pulse.* Twenty seconds of a 440 Hz sine that the guest made with awk and played through `/dev/dsp`
    (8 kHz `U8` mono), recorded from the sink's monitor with `parec`: 19.39 s of sound without a gap or a click
    (the largest step between samples within the 8-bit quantisation of the sine), 99.9 % of the power at 440 Hz;
    the kernel handed it over in 2,050 chunks with at most 12.4 ms of lag, no underrun; the queue held its target
    and the correction settled at −400 ppm, this null sink's clock against the host's monotonic one. The null sink
    took nothing for 0.63 s at its start, which the cut back took off the queue (5,029 frames).
  - *Playback, ALSA* (alsa-lib's `pulse` plugin as `default`): five seconds the same, 5.01 s of sound without a gap,
    the tone 100 % of the power, nothing dropped.
  - *Recording, Pulse.* A 1 kHz sine played into the null sink at 10 ms latency while the guest recorded two
    seconds with `dd if=/dev/dsp` from the sink's monitor (Pulse's default source): 404 of 16,402 frames silent (the
    priming and the device's first period), the level as played (an RMS of 0.342 for 0.345), 99.6 % of the power at 1 kHz, the
    correction at 0 ppm. (With the tone at Pulse's default latency of two seconds the monitor delivered in bursts
    and the guest recorded two thirds silence: a source that bursty is the test's, not a microphone's.)
  - *The CLI*: `--sound-wav` (a WAV of the guest's bytes), `--sound -v` through Pulse, `--sound-in=tone`; and the
    same through the CLI published as Native AOT (`-p:RulidotAot=true`, `Rulidot.Audio` linked in): three seconds
    of the sine through Pulse without a gap, and the tone recorded.
- **On real devices**: the guest's sound played on Windows (WASAPI) and on macOS (AudioQueue).
- **By hand, still to do** ([TODO](#todo)): recording on Windows and macOS; the default device changed and a device
  plugged in or out while playing; Debian with
  `alsa-utils` (`speaker-test -c 2 -t sine`, `aplay`, `arecord`), `mpv` playing a file, Chromium in the desktop app
  playing a video with its picture and sound in step; a device unplugged while playing; an hour of playback with
  the drift correction and underruns logged; the guest's CPU time for decoding media.

## Milestones

1. **The card.** `SoundDevice`, the options and `LinuxMachine.Sound`, the sinks and sources of `Rulidot.Host`, the
   CLI's `--sound=null`, `--sound-wav`, `--sound-in=tone` and `--sound-in-wav`, snapshots, the unit and integration
   tests. *Built and tested.*
2. **Windows output.** `Rulidot.Audio` with the ring, the converter, the resampler and the drift control, and WASAPI
   output; `--sound` in the CLI and the WPF desktop app; the timer resolution while a stream runs (in `SoundDevice`,
   so that every sink has it). *Built; played on Windows. Not checked yet: the timer's effect on short periods, the
   default device changed, a device plugged in or out.*
3. **Linux and macOS output.** Pulse (simple API), ALSA, AudioQueue; the Avalonia desktop app. *Built; Pulse and
   ALSA ran through a Pulse server (above), AudioQueue played on macOS.*
4. **Recording.** WASAPI, AudioQueue, Pulse and ALSA capture; `--sound-in`. *Built; Pulse recording ran (above),
   WASAPI's and AudioQueue's not yet.*
5. **The guest's side.** Permissions in the distro images, an `asound.conf` with `dmix`, `dsnoop` and `softvol` that
   the desktop app installs, notes for PipeWire in [desktop.md](desktop.md). *Not built.*
6. **Later, if wanted.** virtio-snd ([below](#later-virtio-snd)), or a Pulse server on the host.

## Later: virtio-snd

What rulidot-snd does not have, a virtio sound device can, with Linux's own driver (`sound/virtio`, `CONFIG_SND_VIRTIO`):
streams in any format of the specification (`S24`, `S32`, `FLOAT`, ...), rates up to 384 kHz, more than two
channels with channel maps, several PCM streams (programs play at once without dmix), jacks. It is a device of ID 25
with four queues (control, event, tx, rx): the driver sends each period's buffer on tx, and the device gives it back
when it has been played, with its latency in bytes. So the host's device is the clock: the guest's position follows
what the host really played, there is no drift to correct and the kernel's timers do not matter.

It needs a kernel patch in the manner of `0008` (`CONFIG_SND_VIRTIO=y` in `kw_defconfig`, the kernel rebuilt and its
assemblies saved again) and an `IVirtioDevice` on `VirtioHost` (the control requests, the stream state machine, the
tx buffers returned from the device's thread through the transport's kept answers and IRQ 10), and a decision
whether rulidot-snd stays (two cards, `hw:0` and `hw:1`) or the host stops offering it. `ISoundSink`, `ISoundSource` and
`Rulidot.Audio` serve it as they are, except that the sink then gives back buffers rather than reporting a queue.

## Decisions

- `--sound` alone plays on the host's speakers; `--sound=null` is upstream's card whose output is dropped
  ([CLI and desktop apps](#cli-and-desktop-apps)).
- The desktop apps play by default (`--no-sound` for none) and record only with `--sound-in`.
- The resampler is `Rulidot.Audio`'s own, on every system and in both directions
  ([A resampler of our own](#a-resampler-of-our-own)).

## TODO

What is open, to be done or decided (the open questions of the design among them):

- **WASAPI on Windows** (playback ran): a device plugged in or out and the default device changed while playing (the
  device is reopened after an error; a change of the default endpoint without an error, `IMMNotificationClient`, is
  not followed yet); recording, and the microphone denied by the privacy settings; arm64; whether a guest's 2 to 5 ms
  periods keep their time with `timeBeginPeriod(1)` (`MaxLag`, underruns).
- **AudioQueue on macOS** (playback ran): a device plugged in or out and the default device changed while playing;
  recording, and the microphone permission of a command-line program and of the Avalonia app's bundle
  (`NSMicrophoneUsageDescription`).
- **The guest's side** (milestone 5): which group `/dev/snd/*` has in the distro images and whether their user is in
  it; an `asound.conf` with `dmix`, `dsnoop` and `softvol` that the desktop app installs; whether alsa-lib's
  `default` is `plug:hw:0` on both images; notes for PipeWire and PulseAudio in the guest.
- **Media in the guest**: `mpv` and Chromium playing a video, their picture and sound in step, and the guest's CPU
  time for decoding (Performance).
- **An hour of playback** on real devices, with the drift correction and the underruns logged.
- **The first milliseconds of a stream** while the device opens are dropped (the ring is written only while a device
  runs): measure how much that is on each system, and keep the PCM meanwhile if it is audible.
- **Decide**: whether the timer's resolution on Windows should come from a high-resolution waitable timer in the
  kernel's idle wait (`CreateWaitableTimerExW` with `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`), for all of the guest's
  timers.
- **Decide**: whether a Pulse server on the host (as WSLg's) is worth its size, against a sound server in the guest
  on top of rulidot-snd or virtio-snd; and whether virtio-snd ([Later](#later-virtio-snd)) is wanted.
