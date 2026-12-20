using System.Text;
using System.Threading.Channels;
using Rulidot.Devices;
using Rulidot.Networking;

namespace Rulidot.Samples.Android;

/// <summary>One disposable guest. Networking is opt-in. Only control messages cross the command pipes.</summary>
internal sealed class AndroidSession
{
    public const int Width = 720, Height = 1280;
    private readonly Channel<string> _commands = Channel.CreateBounded<string>(128);

    public bool NetworkEnabled { get; } = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_NETWORK") == "1";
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

    public async Task RunAsync(Func<ShmExport, Task> present, CancellationToken stop)
    {
        var sdk = DirectoryFrom("RULIDOT_ANDROID_IMAGE_DIR");
        var vendor = DirectoryFrom("RULIDOT_ANDROID_WAYDROID_DIR");
        var demo = DirectoryFrom("RULIDOT_ANDROID_DEMO_DIR");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        session.CancelAfter(TimeSpan.FromMinutes(8));
        var token = session.Token;
        using var network = NetworkEnabled ? new NetStack(new NetStackOptions { Log = Report }) : null;
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = 3072,
            CommandLine = "console=hvc0 rdinit=/init kw.root=base",
            DistroImage = Path.Combine(sdk, "system.img"),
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
        await using var process = await machine.SpawnAsync("sh", args, cancellationToken: token);

        async Task ReadAsync(Stream pipe, bool display)
        {
            bool firstFrame = true;
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(token) is { } line)
            {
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
            try { await Task.WhenAll(output, errors, input); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
