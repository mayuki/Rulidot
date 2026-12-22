using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rulidroid;

// A device owns its writable state. System images, downloaded components
// and the host's ADB key are shared and never copied into a profile.
internal sealed record AndroidDevice(string Name)
{
    // Limit profiles to the tested Android 17 range. The APEX service
    // failed at 2 GiB and Launcher3 did not become ready at 8 GiB.
    public const int MinMemoryMiB = 3072, MaxMemoryMiB = 4096;
    public static string MemoryRange => $"{MinMemoryMiB}–{MaxMemoryMiB} MiB";
    public Guid Revision { get; init; }
    public int MemoryMiB { get; init; } = MinMemoryMiB;
    public string? Renderer { get; init; }
    public bool Snapshot { get; init; }
    public bool Network { get; init; }
    public string? HostLoopback { get; init; }
    public int? AdbPort { get; init; }

    public AndroidDevice Validate()
    {
        AndroidDevices.Key(Name);
        if (MemoryMiB is < MinMemoryMiB or > MaxMemoryMiB)
            throw new ArgumentException($"Memory must be {MemoryRange}.");
        if (Renderer is not (null or "--gpu" or "--gpu-canvas" or "--virgl"))
            throw new ArgumentException("Unknown graphics mode.");
        if (AdbPort is < 0 or > 65535) throw new ArgumentException("ADB port must be 0–65535.");
        if (!Network && HostLoopback != null) throw new ArgumentException("Host access requires networking.");
        AndroidSession.NetworkOptions(HostLoopback);
        return this;
    }

    public AndroidDevice WithOptions(IEnumerable<string> options)
    {
        var device = this;
        foreach (string option in options)
        {
            device = option switch
            {
                "--persist" => device with { Snapshot = false },
                "--snapshot" => device with { Snapshot = true },
                "--gpu" or "--gpu-canvas" or "--virgl" => device with { Renderer = option },
                "--software" => device with { Renderer = null },
                "--offline" or "--network" => device with { Network = option == "--network", HostLoopback = null },
                "--host-loopback" => device with { Network = true, HostLoopback = "*" },
                "--adb" => device with { AdbPort = 0 },
                "--no-adb" => device with { AdbPort = null },
                _ when option.StartsWith("--host-loopback=", StringComparison.Ordinal) =>
                    device with { Network = true, HostLoopback = option["--host-loopback=".Length..] },
                _ when option.StartsWith("--adb-port=", StringComparison.Ordinal) =>
                    device with { AdbPort = Number(option) },
                _ when option.StartsWith("--memory=", StringComparison.Ordinal) =>
                    device with { MemoryMiB = Number(option) },
                _ => throw new ArgumentException($"Unknown device setting '{option}'. See --help.")
            };
        }
        return device.Validate();

        static int Number(string option) =>
            int.TryParse(option.AsSpan(option.IndexOf('=') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                ? n : throw new ArgumentException($"Expected a number in '{option}'.");
    }

    public override string ToString()
    {
        string net = !Network ? "offline" : HostLoopback == null ? "network" : $"host={HostLoopback}";
        string adb = AdbPort switch { null => "ADB off", 0 => "ADB auto", _ => $"ADB {AdbPort}" };
        return $"{MemoryMiB} MiB · {Renderer?[2..] ?? "software"} · {net} · {adb} · {(Snapshot ? "snapshot" : "persistent")}";
    }
}

internal sealed record DeviceEntry(AndroidDevice Profile, string State, long SnapshotBytes)
{
    public string Status => SnapshotBytes < 1048576 ? State : $"{State}   ·   {SnapshotBytes >> 20} MiB saved";
}

internal sealed class AndroidDevices(string output)
{
    private readonly string _directory = Path.Combine(output, "devices");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static AndroidDevices Current() => new(AndroidAssets.OutputAt(AndroidAssets.Checkout()));

    // A common key across case-sensitive and case-insensitive hosts. The
    // prefix keeps names such as CON and COM1 usable on Windows.
    internal static string Key(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48 || !char.IsLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("Use 1–48 letters, digits, '-' or '_', starting with a letter or digit.");
        return "device-" + name.Normalize().ToLowerInvariant();
    }

    public string Disk(string name) => Path.Combine(_directory, Key(name) + ".img");
    private string ProfilePath(string name) => Path.ChangeExtension(Disk(name), ".json");

    // Use one stable lock for the VM lifetime and management operations.
    // Leave the tiny lock file in place even after deleting a device so
    // another process cannot race a new inode against an existing lock.
    internal static FileStream LockDisk(string disk)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(disk))!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { return new FileStream(disk + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new IOException($"Cannot lock {disk}. Close the running device first.", e); }
    }

    public AndroidDevice Load(string name)
    {
        var path = ProfilePath(name);
        if (!File.Exists(path)) throw new IOException($"No device named '{name}'. Use device list or device create {name}.");
        foreach (var file in DataFiles(Disk(name)).Append(path))
            if (new FileInfo(file).LinkTarget != null || Directory.Exists(file))
                throw new IOException($"Expected a regular device file at '{file}'.");
        try
        {
            var profile = JsonSerializer.Deserialize<AndroidDevice>(File.ReadAllText(path), Json);
            if (profile == null || profile.Revision == Guid.Empty || Key(profile.Name) != Key(name))
                throw new IOException($"Invalid device profile '{path}'.");
            return profile.Validate();
        }
        catch (JsonException e) { throw new IOException($"Invalid device profile '{path}': {e.Message}", e); }
    }

    public IEnumerable<DeviceEntry> List(Action<string> warning)
    {
        if (!Directory.Exists(_directory)) yield break;
        foreach (var file in Directory.GetFiles(_directory, "device-*.json").Order(StringComparer.Ordinal))
        {
            AndroidDevice device;
            try { device = Load(Path.GetFileNameWithoutExtension(file)["device-".Length..].Normalize()); }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                warning(ex.Message);
                continue;
            }
            string disk = Disk(device.Name);
            string state;
            long bytes = 0;
            try
            {
                using var held = LockDisk(disk);
                if (File.Exists(disk + ".snap")) bytes = new FileInfo(disk + ".snap").Length;
                state = bytes > 0 ? "Suspended" : File.Exists(disk) ? "Stopped" : "New";
            }
            catch (IOException) { state = "In use"; }
            yield return new(device, state, bytes);
        }
    }

    public void CheckRevision(string name, Guid revision)
    {
        if (Load(name).Revision != revision)
            throw new IOException($"Device '{name}' has changed. Refresh the device list and try again.");
    }

    public AndroidDevice Save(AndroidDevice device)
    {
        device.Validate();
        string path = ProfilePath(device.Name), disk = Disk(device.Name);
        using var held = LockDisk(disk);
        if (device.Revision == Guid.Empty)
        {
            if (DataFiles(disk).Append(path).Any(file =>
                    File.Exists(file) || Directory.Exists(file) || new FileInfo(file).LinkTarget != null))
                throw new IOException($"Device or data for '{device.Name}' already exists.");
        }
        else CheckRevision(device.Name, device.Revision);
        return WriteProfile(device);
    }

    private AndroidDevice WriteProfile(AndroidDevice device)
    {
        string path = ProfilePath(device.Name);
        var saved = device with { Revision = Guid.NewGuid() };
        string temp = path + "." + saved.Revision.ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(saved, Json));
            File.Move(temp, path, overwrite: device.Revision != Guid.Empty);
        }
        finally { File.Delete(temp); }
        return saved;
    }

    private static string[] DataFiles(string disk) => [disk + ".snap", disk + ".kwsnap", disk];

    public void Reset(AndroidDevice device, bool delete)
    {
        string disk = Disk(device.Name);
        using var held = LockDisk(disk);
        CheckRevision(device.Name, device.Revision);
        foreach (string file in DataFiles(disk)) File.Delete(file);
        if (delete) File.Delete(ProfilePath(device.Name));
        else WriteProfile(device); // Invalidate editors and launches that still refer to the previous disk.
    }

    public void Execute(string[] args, TextWriter output)
    {
        switch (args)
        {
            case ["list"]:
                var entries = List(output.WriteLine).ToArray();
                if (entries.Length == 0) output.WriteLine("No named devices. Use device create NAME or --devices.");
                foreach (var entry in entries)
                    output.WriteLine($"{entry.Profile.Name}   {entry.Status}   {entry.Profile}");
                break;
            case ["show", var name]:
                output.WriteLine(JsonSerializer.Serialize(Load(name), Json));
                output.WriteLine($"Data disk: {Disk(name)}");
                break;
            case ["create" or "edit", var name, .. var options]:
                var saved = Save((args[0] == "create" ? new AndroidDevice(name) : Load(name)).WithOptions(options));
                output.WriteLine($"{saved.Name}   {saved}");
                break;
            case ["copy", var source, var destination]:
                Save(Load(source) with { Name = destination, Revision = Guid.Empty });
                output.WriteLine($"Copied settings to {destination} with fresh user data.");
                break;
            case ["reset" or "delete", var name, "--yes"]:
                Reset(Load(name), delete: args[0] == "delete");
                output.WriteLine(args[0] == "delete" ? $"Deleted {name}." : $"Reset user data for {name}.");
                break;
            case ["reset" or "delete", var name]:
                throw new ArgumentException($"This erases apps, data and snapshots for '{name}'. Append --yes to confirm.");
            default: throw new ArgumentException("Invalid device command. See --help.");
        }
    }
}
