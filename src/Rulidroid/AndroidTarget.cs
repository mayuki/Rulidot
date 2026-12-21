namespace Rulidroid;

// Each host embeds the same target metadata as its staged guest.
// Never construct a guest command from a CLI path.
internal sealed record AndroidTarget(string Api, string Release, bool VirtioGpu = false,
    bool EmulatedStorage = false, bool SoftwareCodecs = false, bool AudioOutput = false)
{
    public static AndroidTarget Current { get; } = Load();

    public string Bundle => $"api{Api}";
    public string Name => $"Android {Release}";
    public string PolicyLoaded => $"{Name} SELinux policy loaded (permissive)";
    public string ServicesReady => $"{Name} (API {Api}) servicemanager ready";
    public string GuestScript(bool snapshot) => $"/demo/{Bundle}/{(snapshot ? "live" : "guest")}.sh";

    public void CheckApi(string? api)
    {
        if (!string.IsNullOrEmpty(api) && api != Api)
            throw new InvalidOperationException($"The host targets API {Api}, but the launcher requested API {api}. Rebuild the Android host.");
    }

    private static AndroidTarget Load()
    {
        using var stream = typeof(AndroidTarget).Assembly.GetManifestResourceStream("target.properties")!;
        using var reader = new StreamReader(stream);
        var values = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        return new(values["android_api"], values["android_release"],
            values.GetValueOrDefault("android_virtio_gpu") == "1",
            values.GetValueOrDefault("android_emulated_storage") == "1",
            values.GetValueOrDefault("android_software_codecs") == "1",
            values.GetValueOrDefault("android_audio_output") == "1");
    }
}
