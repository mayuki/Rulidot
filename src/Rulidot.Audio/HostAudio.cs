using System.Runtime.InteropServices;
using Rulidot.Audio.Backends;

namespace Rulidot.Audio;

/// <summary>
/// The host's speakers and microphone for the guest's sound card (docs/sound.md): <see cref="OpenOutput"/> for
/// <see cref="Devices.SoundOptions.Output"/>, <see cref="OpenInput"/> for <see cref="Devices.SoundOptions.Input"/>.
/// The host's audio system is WASAPI on Windows, AudioQueue on macOS, and on Linux PulseAudio (which PipeWire's Pulse
/// server answers too) or else ALSA; <c>RULIDOT_AUDIO</c> names one (<c>wasapi</c>, <c>audioqueue</c>, <c>pulse</c>,
/// <c>alsa</c>) or <c>none</c>. On macOS, <c>RULIDOT_AUDIO_OUTPUT_UID</c> can select a specific Core Audio output.
/// </summary>
public static class HostAudio
{
    private static readonly Lazy<IAudioBackend?> s_backend = new(() => CreateBackend(Environment.GetEnvironmentVariable("RULIDOT_AUDIO")));

    /// <summary>The audio system this process uses ("wasapi", "audioqueue", "pulse", "alsa"), or null where it has none.</summary>
    public static string? Backend => s_backend.Value?.Name;

    /// <summary>
    /// The default output device as a sink, or null where the host has no audio system (the guest's sound is then to be
    /// dropped, <see cref="Devices.SoundSinks.Null"/>). Nothing is opened until a guest program opens the card; a device
    /// that cannot be opened then is logged, and the guest's sound dropped until it can.
    /// </summary>
    public static HostAudioOutput? OpenOutput(HostAudioOptions? options = null)
        => s_backend.Value is { } backend ? new HostAudioOutput(backend, options ?? new HostAudioOptions()) : null;

    /// <summary>
    /// The default input device as a source, or null where the host has no audio system. Nothing is recorded until a
    /// guest program starts recording, and the device is closed when it stops.
    /// </summary>
    public static HostAudioInput? OpenInput(HostAudioOptions? options = null)
        => s_backend.Value is { } backend ? new HostAudioInput(backend, options ?? new HostAudioOptions()) : null;

    internal static IAudioBackend? CreateBackend(string? name)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "none": return null;
            case "wasapi": return OperatingSystem.IsWindows() ? new WasapiBackend() : null;
            case "audioqueue": return OperatingSystem.IsMacOS() ? new AudioQueueBackend() : null;
            case "pulse": return PulseBackend.TryCreate();
            case "alsa": return AlsaBackend.TryCreate();
        }
        if (OperatingSystem.IsWindows()) return new WasapiBackend();
        if (OperatingSystem.IsMacOS()) return new AudioQueueBackend();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD()) return (IAudioBackend?)PulseBackend.TryCreate() ?? AlsaBackend.TryCreate();
        return null;
    }
}

/// <summary>How <see cref="HostAudio"/>'s devices are used.</summary>
public sealed record HostAudioOptions
{
    /// <summary>
    /// What is kept queued between the guest and the device (and what the drift control holds the queue at): enough
    /// for the guest's late ticks, little enough for a short delay. 40 ms by default.
    /// </summary>
    public TimeSpan TargetLatency { get; init; } = TimeSpan.FromMilliseconds(40);

    /// <summary>What failed: a device that cannot be opened, or one that went away.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>The devices opened, with their formats.</summary>
    public Action<string>? Trace { get; init; }
}
