using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Rulidot;
using Rulidot.Audio;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidroid;

/// <summary>One guest. Networking and persistent storage are opt-in.</summary>
internal sealed class AndroidSession(ISoundSink? soundSink = null)
{
    public const int Width = 720, Height = 1280;
    private readonly bool _virgl = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_VIRGL") == "1";
    private readonly bool _layers = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_GPU") == "1";
    private int FrameBytes => _layers ? AndroidFrame.LayerBytes : AndroidFrame.Bytes;
    internal string? AdbEndpoint { get; private set; }
    private readonly Channel<string> _commands = Channel.CreateBounded<string>(128);
    private readonly Channel<(string Path, TaskCompletionSource Done)> _installs =
        Channel.CreateBounded<(string, TaskCompletionSource)>(1);

    public bool NetworkEnabled { get; } = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_NETWORK") == "1";
    private readonly NetStackOptions _network = NetworkOptions(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_HOST_LOOPBACK"));
    public string? HostLoopback => NetworkEnabled && _network.HostLoopback
        ? $"10.0.2.2 → 127.0.0.1 (TCP/UDP, {(_network.HostLoopbackPorts == null ? "all ports" : string.Join(", ", _network.HostLoopbackPorts))})"
        : null;
    private readonly string? _data = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DATA");
    public string? DeviceName { get; } = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DEVICE");
    private readonly int _memoryMiB = int.Parse(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_MEMORY_MIB") ??
        "3072", CultureInfo.InvariantCulture);
    public bool Persistent => !string.IsNullOrEmpty(_data);
    public bool SnapshotEnabled { get; } = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_SNAPSHOT") == "1";
    public event Action<string>? Log;
    public event Action<string>? Selection;
    public event Action<bool>? ScreenPower;
    public event Action<int, int>? Volume;
    public event Action<string>? PanelError;
    public bool HasText { get; private set; }
    public bool HasKeyboard { get; private set; }

    // A full queue must never silently drop a touch release. Cancel a wedged
    // session instead of letting a backlog of clicks play against a later UI.
    public void Send(string command)
    {
        if (!_commands.Writer.TryWrite(command))
            _commands.Writer.TryComplete(new IOException("Android input queue stalled"));
    }

    public Task InstallApkAsync(string path)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_installs.Writer.TryWrite((path, done)))
            done.SetException(new IOException("Android is unavailable or busy."));
        return done.Task;
    }

    // A separate guest process keeps display credits and touch input moving
    // during installs. Only the APK bytes and length cross into the guest.
    private async Task InstallLoopAsync(LinuxMachine machine, CancellationToken stop)
    {
        await foreach (var (path, done) in _installs.Reader.ReadAllAsync())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await InstallAsync(machine, path, timeout.Token);
                Report("Dropped APK installed for user 0");
                done.SetResult();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { done.SetCanceled(stop); }
            catch (OperationCanceledException) { done.SetException(new TimeoutException("APK installation timed out.")); }
            catch (Exception ex) { done.SetException(ex); }
        }
    }

    private static async Task InstallAsync(LinuxMachine machine, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var apk = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (apk.Length == 0) throw new InvalidDataException("The APK is empty.");
        await using var installer = await machine.SpawnAsync("/system/bin/cmd",
            ["package", "install", "-r", "--user", "0", "-S", apk.Length.ToString(CultureInfo.InvariantCulture)],
            new GuestProcessOptions { WorkingDirectory = "/" }, token);
        using var output = new StreamReader(installer.StandardOutput);
        using var errors = new StreamReader(installer.StandardError);
        var stdout = output.ReadToEndAsync(token);
        var stderr = errors.ReadToEndAsync(token);
        await using (installer.StandardInput)
            await apk.CopyToAsync(installer.StandardInput, token);
        var status = await installer.Exited.WaitAsync(token);
        var result = (await stdout).Trim();
        var error = (await stderr).Trim();
        if (status.ExitCode == 0 && result == "Success") return;
        var detail = string.IsNullOrEmpty(result) ? error : result;
        Console.Error.WriteLine($"Android installer exited with status {status.ShellExitCode}: {detail}");
        // PackageManager diagnostics can include a long staging path or Java stack.
        // Keep the full diagnostic in the console and show a short reason on screen.
        if (detail.StartsWith("Failure [", StringComparison.Ordinal))
        {
            var code = detail[9..].Split([':', ']'], 2)[0];
            detail = code switch
            {
                "INSTALL_FAILED_INVALID_APK" or "INSTALL_PARSE_FAILED_NOT_APK" => "This file is not a valid APK.",
                "INSTALL_FAILED_NO_MATCHING_ABIS" => "This APK does not support ARM64.",
                "INSTALL_FAILED_UPDATE_INCOMPATIBLE" => "The installed app has a different signature.",
                "INSTALL_FAILED_VERSION_DOWNGRADE" => "A newer version is already installed.",
                "INSTALL_FAILED_INSUFFICIENT_STORAGE" => "Android is out of storage.",
                "INSTALL_FAILED_MISSING_SPLIT" => "This app requires additional APKs.",
                _ => code
            };
        }
        throw new IOException(detail.Length == 0 ? $"Android installer exited with status {status.ShellExitCode}." : detail);
    }

    private static string DirectoryFrom(string key) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : throw new InvalidOperationException($"Missing {key}. Start with the Rulidroid launcher.");

    private void Report(string line)
    {
        if (line == "Property denied: uid=0 ctl.interface_start") return;
        Console.WriteLine(line);
        Log?.Invoke(line);
    }

    private string SnapshotPath => _data + ".snap";

    // Authorize one standard SDK public key. Never forward the comment,
    // other authorized keys, a private key, or a host directory.
    internal static byte[] AdbPublicKey(string text)
    {
        var key = text.Trim().Split([' ', '\t'], 2)[0];
        Span<byte> decoded = stackalloc byte[524];
        if (key.Length != 700 || !Convert.TryFromBase64String(key, decoded, out int length) ||
            length != decoded.Length || Convert.ToBase64String(decoded) != key)
            throw new InvalidDataException("Expected an Android SDK adbkey.pub file.");
        return Encoding.ASCII.GetBytes(key + " rulidot\n");
    }

    internal static NetStackOptions NetworkOptions(string? loopback)
    {
        if (loopback == null) return new();
        if (loopback == "*") return new() { HostLoopback = true };
        var ports = new SortedSet<int>();
        foreach (string text in loopback.Split(','))
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                throw new ArgumentException("Use --host-loopback or --host-loopback=PORT,... with ports from 1 to 65535.");
            ports.Add(port);
        }
        return new() { HostLoopback = true, HostLoopbackPorts = ports };
    }

    internal static int AdbPort(string? value) => string.IsNullOrEmpty(value) ? 5555 :
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 0 and <= 65535
            ? port : throw new ArgumentException("RULIDOT_ANDROID_ADB_PORT must be between 0 and 65535.");

    public async Task RunAsync(Func<AndroidFrame, Task> present, CancellationToken stop)
    {
        AndroidTarget.Current.CheckApi(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_API"));
        if (_virgl && (!AndroidTarget.Current.VirtioGpu || _layers))
            throw new InvalidOperationException("--virgl requires Android 17 without --gpu or --gpu-canvas.");
        // Fail before opening a disk or reading a potentially large snapshot.
        if (_virgl) VirglSetup.Check(Report);
        if (SnapshotEnabled && !Persistent) throw new InvalidOperationException("Snapshots require a user data disk.");
        using var dataLock = Persistent ? AndroidDevices.LockDisk(_data!) : null;
        if (DeviceName != null)
        {
            // Setup can take minutes. Recheck the profile under the disk
            // lock before touching a potentially deleted or replaced VM.
            var store = AndroidDevices.Current();
            if (_data != store.Disk(DeviceName) ||
                !Guid.TryParse(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DEVICE_REVISION"), out var revision))
                throw new IOException("Invalid virtual device configuration.");
            store.CheckRevision(DeviceName, revision);
            Report($"Android device: {DeviceName} ({_memoryMiB} MiB)");
        }
        if (Persistent) Report($"Android user data: {_data}");
        bool restore = SnapshotEnabled && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COLD_BOOT") != "1" && File.Exists(SnapshotPath);
        try
        {
            await RunGuestAsync(restore, present, stop);
        }
        catch (Exception ex) when (restore && ex is not OperationCanceledException && File.Exists(SnapshotPath))
        {
            throw new IOException($"Cannot resume Android. {ex.Message} Use --cold-boot to restart with the saved data.", ex);
        }
    }

    private VirtioGpuOptions? GuestGpu()
    {
        if (!AndroidTarget.Current.VirtioGpu) return null;
        // Minigbm needs DRM buffers even with software rendering.
        if (!_virgl) return new VirtioGpuOptions { Virgl = VirglMode.Off };

        // Ranchu discovers display 0 from the connector's EDID. Match the
        // mirror dimensions and the SDK placeholder's physical density.
        return new VirtioGpuOptions
        {
            Width = AndroidSession.Width,
            Height = AndroidSession.Height,
            Dpi = 320,
            Virgl = VirglMode.Required,
            VirglSnapshots = SnapshotEnabled
        };
    }

    private async Task RunGuestAsync(bool restore, Func<AndroidFrame, Task> present, CancellationToken stop)
    {
        var sdk = DirectoryFrom("RULIDOT_ANDROID_IMAGE_DIR");
        var vendor = DirectoryFrom("RULIDOT_ANDROID_WAYDROID_DIR");
        var demo = DirectoryFrom("RULIDOT_ANDROID_DEMO_DIR");
        var mounts = new List<HostMount> { new(demo, "/demo", true), new(vendor, "/vendor-sdk", true) };
        // Keep the shared cache and staging files outside the VM. Only the
        // selected, verified APK directories are needed on boot and restore.
        var provider = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_WEBVIEW_DIR");
        var browser = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM_DIR");
        if (provider != null) mounts.Add(new(provider, "/webview-sdk", true));
        if (browser != null) mounts.Add(new(browser, "/chromium-sdk", true));
        var keyPath = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_KEY");
        var adbKey = string.IsNullOrEmpty(keyPath) ? null : AdbPublicKey(await File.ReadAllTextAsync(keyPath, stop));
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        session.CancelAfter(TimeSpan.FromMinutes(8));
        var token = session.Token;
        bool canvas = _layers && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CANVAS") == "1";
        using var rasterizer = canvas ? CanvasRasterizer.Create() : null;
        if (canvas && rasterizer == null) Report("Android Canvas GPU unavailable, using guest rendering");
        KernelSnapshot? saved = null;
        if (restore)
        {
            Report("Restoring Android snapshot");
            saved = await KernelSnapshot.LoadAsync(SnapshotPath, token);
            if (saved.Memory.Size != (long)_memoryMiB << 20)
                throw new IOException("Use the same memory size as the saved session.");
            if ((saved.Devices.Network != null) != NetworkEnabled)
                throw new IOException("Use the same network mode as the saved session.");
            if (saved.Devices.Shm?.Exports is not [var display, ..] exports || display.Size != (ulong)FrameBytes)
                throw new IOException("Use the same --gpu setting as the saved session.");
            // The last export advertises the raster protocol before Zygote
            // starts. A running Zygote cannot change adapters on resume.
            bool hasCanvas = exports[^1].Size == (ulong)CanvasRasterizer.Version.Length;
            if (hasCanvas != (rasterizer != null))
                throw new IOException("Use the same --gpu-canvas setting and GPU backend as the saved session.");
            if (exports.Count - (hasCanvas ? 1 : 0) != (adbKey == null ? 1 : 2) ||
                (adbKey != null && exports[1].Size != (ulong)adbKey.Length))
                throw new IOException("Use the same --adb setting as the saved session.");
        }
        // Reread the host policy on every launch, including snapshot restores.
        using var network = NetworkEnabled ? new NetStack(_network with { Log = Report }) : null;
        if (HostLoopback is { } alias) Report($"Android host loopback: {alias}");
        // A snapshot must see the same devices, even when the host is muted
        // or an older checkpoint predates the Android playback adapter.
        bool playback = saved == null ? AndroidTarget.Current.AudioOutput : saved.Devices.Sound != null;
        await using var speakers = playback && soundSink == null
            ? HostAudio.OpenOutput(new HostAudioOptions { Log = Report, Trace = Report }) : null;
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = _memoryMiB,
            Gpu = GuestGpu(),
            // The shipped Binder kernel's kauditd cannot park. Only the
            // opt-in snapshot guest boots without the kernel audit thread.
            CommandLine = "console=hvc0 rdinit=/init kw.root=base" + (SnapshotEnabled ? " audit=0" : ""),
            DistroImage = Path.Combine(sdk, "system.img"),
            DataDiskPath = Persistent ? _data : null,
            // vold sets project IDs on Android/data directories. tmpfs lacks that ioctl.
            InMemoryDataDisk = !Persistent && AndroidTarget.Current.EmulatedStorage,
            Restore = saved,
            RestoreMounts = saved == null ? [] : mounts,
            EnableShm = true,
            Sound = playback ? new SoundOptions { Output = soundSink ?? speakers } : null,
            Network = network,
            Log = Report
        });
        if (_virgl && machine.Gpu?.Is3D != true)
            throw new InvalidOperationException("VirGL is unavailable. Check the host renderer log.");
        // Reserve the host port before consuming a saved session. The
        // guest daemon starts only once Android has finished booting.
        using var adb = adbKey == null ? null :
            machine.ForwardVsock(AdbPort(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_PORT")), 5555);
        await machine.StartAsync(token);
        // Both resume and an explicit cold boot can advance the disk generation.
        // Consume the old checkpoint only after validation. Mapped pages keep
        // their open file handle until the running VM releases them.
        if (Persistent && File.Exists(SnapshotPath))
        {
            File.Delete(SnapshotPath);
            if (!restore) Report("Discarded Android snapshot for cold boot");
        }
        Report($"Guest CPU: {machine.GuestCodeRunner}");
        if (saved == null)
        {
            foreach (var mount in mounts)
                await machine.MountAsync(mount.HostDirectory, mount.GuestPath, mount.ReadOnly, token);
        }
        // Pin private guest files. No host directory is writable, and
        // the Android SDK disk is read-only.
        var shm = machine.Shm ?? throw new InvalidOperationException("Missing kwshm device");
        var frame = saved == null ? await shm.CreateAsync("android.rgba", FrameBytes, cancellationToken: token)
            : shm.Find(saved.Devices.Shm!.Exports[0].Id) ?? throw new IOException("Missing restored Android framebuffer.");
        if (adbKey != null)
        {
            var keys = saved == null ? await shm.CreateAsync("android.adb", adbKey.Length, cancellationToken: token)
                : shm.Find(saved.Devices.Shm!.Exports[1].Id) ?? throw new IOException("Missing restored ADB public key file.");
            keys.Write(0, adbKey);
        }
        if (rasterizer != null && saved == null)
        {
            var protocol = await shm.CreateAsync("android.canvas", CanvasRasterizer.Version.Length, cancellationToken: token);
            protocol.Write(0, CanvasRasterizer.Version);
        }
        List<string> args = [AndroidTarget.Current.GuestScript(SnapshotEnabled), saved == null ? "--live" : "--resume"];
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COUNTER") == "1") args.Add("--counter");
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_GLES") == "1") args.Add("--gles");
        if (NetworkEnabled && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM") == "1")
            args.Add("--chromium");
        else if (NetworkEnabled && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_WEBVIEW") == "1")
            args.Add("--webview");
        else if (NetworkEnabled)
            args.Add(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_HTTPS") == "1" ? "--https" : "--network");
        if (provider != null) args.Add("--with-webview");
        if (browser != null) args.Add("--with-chromium");
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_TIMING") == "stock") args.Add("--stock-timing");
        if (_virgl) args.Add("--virgl");
        if (_layers) args.Add("--gpu");
        if (Persistent) args.Add("--persist");
        await using var process = await machine.SpawnAsync("sh", args, cancellationToken: token);
        var rendering = rasterizer?.ServeAsync(machine.Vsock!, Report, token) ?? Task.CompletedTask;
        bool connected = false, reportedLayers = false;

        async Task ReadAsync(Stream pipe, bool display)
        {
            bool firstFrame = true;
            bool mounted = false;
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (line == "Android user data mounted") mounted = true;
                if (display && adb != null && line == "Android ADB ready")
                {
                    AdbEndpoint = adb.LocalEndPoint.ToString();
                    Report($"Android ADB: adb connect {AdbEndpoint}");
                }
                const string selection = "RULIDOT_SELECTION ";
                if (line.StartsWith(selection, StringComparison.Ordinal))
                {
                    if (display) Selection?.Invoke(line[selection.Length..]);
                    continue; // Clipboard replies must never enter the event log.
                }
                if (display && line is "Rulidot keyboard keys" or "Rulidot keyboard ime")
                {
                    HasText = true;
                    HasKeyboard = line == "Rulidot keyboard ime";
                }
                if (display && line is "RULIDOT_PANEL ON" or "RULIDOT_PANEL OFF")
                {
                    bool awake = line == "RULIDOT_PANEL ON";
                    ScreenPower?.Invoke(awake);
                    if (!awake && firstFrame) Send("KEY 224");
                }
                if (display && line.StartsWith("RULIDOT_VOLUME ", StringComparison.Ordinal) &&
                    line.Split(' ') is [_, var level, var maximum] &&
                    int.TryParse(level, out int value) && int.TryParse(maximum, out int max) && value >= 0 && value <= max)
                    Volume?.Invoke(value, max);
                if (display && line.StartsWith("RULIDOT_PANEL_ERROR ", StringComparison.Ordinal))
                    PanelError?.Invoke(line.Split(' ')[1]);
                if (display && line.StartsWith("RULIDOT_FRAME", StringComparison.Ordinal))
                {
                    var (slot, ui, rows, landscape) = AndroidFrame.Parse(line, _layers);
                    var incoming = new AndroidFrame(frame, slot, ui, rows, landscape);
                    if (incoming.Layered && !reportedLayers)
                    {
                        Report("Android layer composition active");
                        reportedLayers = true;
                    }
                    if (firstFrame)
                    {
                        if (adb != null && AdbEndpoint == null)
                            throw new IOException("Android ADB did not start. Check the guest bundle and public key.");
                        if (Persistent && !mounted)
                            throw new IOException("Android user data was not mounted. Check the guest bundle.");
                        session.CancelAfter(Timeout.InfiniteTimeSpan);
                        connected = true;
                        firstFrame = false;
                    }
                    // Do not return the buffer until the UI has copied it.
                    await present(incoming);
                    Send("NEXT");
                }
                else
                {
                    Report(line);
                    if (network != null && (line.StartsWith("RulidotHttps ", StringComparison.Ordinal) ||
                        line.StartsWith("RulidotWebView ", StringComparison.Ordinal)))
                    {
                        var stats = network.Statistics;
                        Report($"Android NAT DNS={stats.DnsQueries} TCP={stats.TcpOpened}");
                    }
                    if (line.StartsWith("AndroidRuntime *** FATAL EXCEPTION IN SYSTEM PROCESS:", StringComparison.Ordinal))
                        throw new IOException("Android system_server stopped. See the guest log for details.");
                }
            }
        }

        async Task WriteAsync()
        {
            await foreach (string command in _commands.Reader.ReadAllAsync(token))
                await process.StandardInput.WriteAsync(Encoding.ASCII.GetBytes(command + "\n"), token);
        }

        var output = ReadAsync(process.StandardOutput, true);
        var errors = ReadAsync(process.StandardError, false);
        var input = WriteAsync();
        var installs = InstallLoopAsync(machine, token);
        try
        {
            var done = await Task.WhenAny(output, errors, input, process.Exited);
            await done;
            if (done == process.Exited)
                throw new IOException($"Android exited with status {(await process.Exited).ShellExitCode}");
            throw new IOException("Android display disconnected");
        }
        finally
        {
            if (_virgl) Report($"Android VirGL: {machine.Gpu!.Statistics}");
            adb?.Dispose();
            session.Cancel();
            _commands.Writer.TryComplete();
            _installs.Writer.TryComplete();
            bool suspend = false;
            try
            {
                try { await Task.WhenAll(output, errors, input, installs, rendering); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                suspend = SnapshotEnabled && connected && stop.IsCancellationRequested;
                if (suspend)
                {
                    Report("Detaching Android display");
                    await process.StandardInput.DisposeAsync();
                    var status = await process.Exited.WaitAsync(TimeSpan.FromSeconds(8));
                    if (status.ExitCode != 0)
                        throw new IOException($"Cannot suspend Android. Display exited with status {status.ShellExitCode}.");
                }
            }
            finally
            {
                if (Persistent) await SyncDataAsync(machine);
            }
            if (suspend) await SaveSnapshotAsync(machine.SnapshotAsync);
        }
    }

    internal async Task SaveSnapshotAsync(Func<SnapshotOptions, CancellationToken, Task<KernelSnapshot>> save)
    {
        Report("Saving Android snapshot");
        var clock = Stopwatch.StartNew();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    // Commit while all tasks are parked. No subsequent guest
                    // write can invalidate the disk generation in the snapshot.
                    var snapshot = await save(new SnapshotOptions
                    {
                        Commit = (state, ct) => state.SaveAsync(SnapshotPath, ct)
                    }, limit.Token);
                    if (_virgl && snapshot.Devices.Gpu is { } gpu)
                        Report($"Android VirGL recording: {gpu.State.Length / 1024} KiB");
                    Report($"Android snapshot saved ({snapshot.Memory.StoredBytes / 1048576} MiB, " +
                        $"{snapshot.Tasks} tasks, {clock.Elapsed.TotalSeconds:F2} s)");
                    return;
                }
                catch (VirglRecordingException ex)
                {
                    // SyncDataAsync has succeeded. A missing GPU recording cannot
                    // be repaired by parking the same guest again.
                    Report($"Android snapshot skipped ({ex.Message}). User data synced. Next launch will cold boot.");
                    return;
                }
                catch (SnapshotException ex) when (attempt < 3 && ex is not SnapshotCommitException)
                {
                    // A recently closed vsock or disk can still be busy.
                    Report($"Retrying Android snapshot. {ex.Message}");
                    await Task.Delay(250, limit.Token);
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException("Timed out saving the Android snapshot.", ex);
        }
    }

    private async Task SyncDataAsync(LinuxMachine machine)
    {
        // Window cancellation stops the display pipes. Flush through
        // a separate guest connection before stopping the kernel.
        using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var result = await machine.ExecuteAsync("/bin/busybox", ["sync"], cancellationToken: flush.Token);
            if (result.ExitCode != 0) throw new IOException($"Android sync failed: {result.StandardError}");
            Report("Android user data synced");
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException("Timed out syncing Android user data.", ex);
        }
    }
}
