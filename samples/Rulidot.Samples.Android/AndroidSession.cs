using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Rulidot.Devices;
using Rulidot.Networking;

namespace Rulidot.Samples.Android;

/// <summary>One guest. Networking and persistent storage are opt-in.</summary>
internal sealed class AndroidSession
{
    public const int Width = 720, Height = 1280;
    private readonly Channel<string> _commands = Channel.CreateBounded<string>(128);
    private readonly Channel<(string Path, TaskCompletionSource Done)> _installs =
        Channel.CreateBounded<(string, TaskCompletionSource)>(1);

    public bool NetworkEnabled { get; } = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_NETWORK") == "1";
    private readonly string? _data = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_DATA");
    public bool Persistent => !string.IsNullOrEmpty(_data);
    public event Action<string>? Log;
    public event Action<string>? Selection;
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
            : throw new InvalidOperationException($"Missing {key}. Start with run.sh --api34 --live.");

    private void Report(string line)
    {
        if (line == "Property denied: uid=0 ctl.interface_start") return;
        Console.WriteLine(line);
        Log?.Invoke(line);
    }

    private FileStream LockData()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_data!))!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            // Hold the lock across image creation, guest sync and disk disposal.
            return new FileStream(_data + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new IOException($"Cannot lock Android user data. Is another VM using {_data}?", e);
        }
    }

    public async Task RunAsync(Func<ShmExport, Task> present, CancellationToken stop)
    {
        var sdk = DirectoryFrom("RULIDOT_ANDROID_IMAGE_DIR");
        var vendor = DirectoryFrom("RULIDOT_ANDROID_WAYDROID_DIR");
        var demo = DirectoryFrom("RULIDOT_ANDROID_DEMO_DIR");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        session.CancelAfter(TimeSpan.FromMinutes(8));
        var token = session.Token;
        using var dataLock = Persistent ? LockData() : null;
        if (Persistent) Report($"Android user data: {_data}");
        using var network = NetworkEnabled ? new NetStack(new NetStackOptions { Log = Report }) : null;
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = 3072,
            CommandLine = "console=hvc0 rdinit=/init kw.root=base",
            DistroImage = Path.Combine(sdk, "system.img"),
            DataDiskPath = Persistent ? _data : null,
            EnableShm = true,
            Network = network,
            Log = Report
        });
        await machine.StartAsync(token);
        Report($"Guest CPU: {machine.GuestCodeRunner}");
        await machine.MountAsync(demo, "/demo", readOnly: true, cancellationToken: token);
        await machine.MountAsync(vendor, "/vendor-sdk", readOnly: true, cancellationToken: token);
        // Pin one private file for the lifetime of the machine. No host
        // directory is writable, and the Android SDK disk is read-only.
        var shm = machine.Shm ?? throw new InvalidOperationException("Missing kwshm device");
        var frame = await shm.CreateAsync("android.rgba", Width * Height * 4, cancellationToken: token);
        List<string> args = ["/demo/api34/guest.sh", "--live"];
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COUNTER") == "1") args.Add("--counter");
        if (NetworkEnabled && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_CHROMIUM") == "1")
            args.Add("--chromium");
        else if (NetworkEnabled && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_WEBVIEW") == "1")
            args.Add("--webview");
        else if (NetworkEnabled)
            args.Add(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_HTTPS") == "1" ? "--https" : "--network");
        if (Environment.GetEnvironmentVariable("RULIDOT_ANDROID_TIMING") == "stock") args.Add("--stock-timing");
        if (Persistent) args.Add("--persist");
        await using var process = await machine.SpawnAsync("sh", args, cancellationToken: token);

        async Task ReadAsync(Stream pipe, bool display)
        {
            bool firstFrame = true;
            bool mounted = false;
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (line == "Android user data mounted") mounted = true;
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
                if (display && line == "RULIDOT_FRAME")
                {
                    if (firstFrame)
                    {
                        if (Persistent && !mounted)
                            throw new IOException("Android user data was not mounted. Run build.sh --scripts.");
                        session.CancelAfter(Timeout.InfiniteTimeSpan);
                        firstFrame = false;
                    }
                    // Do not return the buffer until the UI has copied it.
                    await present(frame);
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
            session.Cancel();
            _commands.Writer.TryComplete();
            _installs.Writer.TryComplete();
            try { await Task.WhenAll(output, errors, input, installs); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (Persistent) await SyncDataAsync(machine);
            }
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
