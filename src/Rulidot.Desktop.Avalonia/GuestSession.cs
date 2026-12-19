using System.IO;
using System.Text;
using Rulidot.Audio;
using Rulidot.Devices;
using Rulidot.Networking;
using Rulidot.Wayland.Link;

namespace Rulidot.Desktop.Avalonia;

/// <summary>What the desktop boots.</summary>
internal sealed record SessionOptions
{
    public string Distro { get; init; } = "debian";
    public IReadOnlyList<(string Directory, string GuestPath)> ReadOnlyMounts { get; init; } = [];
    public int MemoryMiB { get; init; } = 2048;
    /// <summary>
    /// The persistent data disk (installed packages survive restarts); created when missing. By default in the user's
    /// application data (<see cref="DefaultDataDirectory"/>): on Windows the same disk as the WPF app's, which one app
    /// at a time can use.
    /// </summary>
    public string DataDisk { get; init; } = Path.Combine(DefaultDataDirectory, "debian-data.img");
    public bool Precompile { get; init; } = true;
    /// <summary>
    /// The guest's CPUs (<see cref="LinuxMachineOptions.Cpus"/>): more than one run the SMP kernel, and apps that
    /// compute at the same time do so on as many of the host's processors.
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>How the kernel's CPU engine runs the guest's code (<see cref="LinuxMachineOptions.CpuEngine"/>): by default the best this process can have.</summary>
    public Rulidot.Host.GuestCpuEngine CpuEngine { get; init; }
    /// <summary>Whether the kernel's CPU runs the guest's code in a virtual machine of the host's hypervisor (<see cref="LinuxMachineOptions.Hypervisor"/>).</summary>
    public Rulidot.Host.GuestCpuHypervisor Hypervisor { get; init; }
    /// <summary>With a hypervisor: latency or efficiency (<see cref="LinuxMachineOptions.HypervisorMode"/>).</summary>
    public Rulidot.Host.GuestCpuHypervisorMode HypervisorMode { get; init; }
    /// <summary>
    /// GL apps render on this machine's GPU: the guest gets a virtio-gpu card with 3D, when the native renderer is
    /// there (virglrenderer; without it, or without this, there is no card and GL apps render in software).
    /// </summary>
    public bool Gl { get; init; } = true;
    /// <summary>The guest's sound card plays on the host's default output (docs/sound.md); off with --no-sound.</summary>
    public bool Sound { get; init; } = true;
    /// <summary>The card records from the host's default input, opened only while a guest program records (--sound-in).</summary>
    public bool SoundIn { get; init; }
    /// <summary>
    /// The time zone of the commands the desktop runs in the guest (<see cref="GuestSession.RunAsync"/>): an IANA name
    /// such as Asia/Tokyo, given to them as TZ, so that their local time is the host's. By default the host's
    /// (<see cref="HostTimeZone"/>); null leaves them the guest's own (UTC in the distro images).
    /// </summary>
    public string? TimeZone { get; init; } = HostTimeZone();

    /// <summary>
    /// Where the desktop keeps its data disk and log: Rulidot/desktop in the local application data, that is
    /// %LOCALAPPDATA% on Windows, $XDG_DATA_HOME or ~/.local/share on Linux, ~/Library/Application Support on macOS.
    /// </summary>
    public static string DefaultDataDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Rulidot", "desktop");

    /// <summary>The host's time zone as an IANA name, or null when the host's zone has none.</summary>
    public static string? HostTimeZone()
    {
        var local = TimeZoneInfo.Local;
        if (local.HasIanaId) return local.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out string? iana) ? iana : null;
    }
}

/// <summary>
/// The guest: a Linux machine booted with kwshm and <c>kw.wayland=1</c>, so its relay (wlandr) serves Wayland apps
/// and dials the host's compositor on vsock port 1023 when the first app connects. Where the guest has a virtio-gpu
/// render node, the relay names GL apps' buffers by GPU resource, which the compositor reads from the card's renderer.
/// </summary>
internal sealed class GuestSession(CompositorHost host) : IAsyncDisposable
{
    /// <summary>The vsock port the guest's relay dials (wland's convention).</summary>
    public const uint WaylandPort = 1023;

    private readonly CancellationTokenSource _cts = new();
    private LinuxMachine? _machine;
    private NetStack? _network;
    private HostAudioOutput? _speakers;
    private HostAudioInput? _microphone;
    private VsockListener? _listener;
    // SessionOptions.TimeZone, for the commands RunAsync runs
    private string? _timeZone;

    /// <summary>Log lines (on any thread).</summary>
    public event Action<string>? Log;

    /// <summary>The kernel exited.</summary>
    public event Action<string>? Exited;

    public LinuxMachine? Machine => _machine;

    public async Task StartAsync(SessionOptions options, CancellationToken cancellationToken = default)
    {
        Log?.Invoke($"[host] fetching the {options.Distro} image");
        // Progress comes with every chunk read: a line each time the percentage moves
        string? lastProgress = null;
        string distro = await DistroImages.FetchAsync(options.Distro, new DistroFetchOptions
        {
            Progress = p =>
            {
                string line = $"[host] {p.Stage} {p.Name}{(p.Total is { } t && t > 0 ? $" {p.Loaded * 100 / t}%" : "")}";
                if (Interlocked.Exchange(ref lastProgress, line) != line) Log?.Invoke(line);
            },
        }, cancellationToken).ConfigureAwait(false);

        string dataDisk = Path.GetFullPath(options.DataDisk);
        Directory.CreateDirectory(Path.GetDirectoryName(dataDisk)!);
        _network = new NetStack(new NetStackOptions { HostLoopback = true });
        var console = new ConsoleLines(line => Log?.Invoke($"[console] {line}"));
        var audio = new HostAudioOptions { Log = msg => Log?.Invoke(msg), Trace = msg => Log?.Invoke(msg) };
        if (options.Sound) _speakers = HostAudio.OpenOutput(audio);
        if (options.SoundIn) _microphone = HostAudio.OpenInput(audio);
        Log?.Invoke(!options.Sound && !options.SoundIn ? "[host] no sound card"
            : HostAudio.Backend is { } backend ? $"[host] sound on {backend}{(options.SoundIn ? ", with the microphone" : "")}"
            : "[host] this host has no audio system: the guest's sound is dropped");
        _machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = options.MemoryMiB,
            Cpus = options.Cpus,
            CpuEngine = options.CpuEngine,
            Hypervisor = options.Hypervisor,
            HypervisorMode = options.HypervisorMode,
            DistroImage = distro,
            DataDiskPath = dataDisk,
            ExtraCommandLine = "kw.wayland=1",
            EnableShm = true,
            // 3D or no card at all: a card without it would only be a display nothing shows
            Gpu = options.Gl ? new VirtioGpuOptions { Virgl = VirglMode.Required } : null,
            Precompile = options.Precompile,
            PrecompilerOptions = new KernelPrecompilerOptions
            {
                Progress = p =>
                {
                    string line = $"[host] precompile: {p.Stage}";
                    if (Interlocked.Exchange(ref lastProgress, line) != line) Log?.Invoke(line);
                },
            },
            Network = _network,
            Sound = options.Sound || options.SoundIn
                ? new SoundOptions { Output = (ISoundSink?)_speakers ?? SoundSinks.Null, Input = options.SoundIn ? (ISoundSource?)_microphone ?? SoundSources.Silence : null }
                : null,
            ConsoleSize = (120, 40),
            ConsoleOutput = data => console.Write(data),
            ConsoleCaptureLimit = 0,
            Log = msg => Log?.Invoke(msg.StartsWith('[') ? msg : $"[host] {msg}"),
        });
        _ = _machine.Completion.ContinueWith(t =>
        {
            string why = t.IsCompletedSuccessfully ? t.Result.ToString() : t.Exception?.GetBaseException().Message ?? "?";
            Exited?.Invoke(why);
        }, TaskScheduler.Default);

        // A kernel file without an SMP kernel has one CPU whatever was asked for
        Log?.Invoke($"[host] booting ({options.MemoryMiB} MiB, {_machine.Cpus} CPU{(_machine.Cpus == 1 ? "" : "s")}, data disk {dataDisk})");
        await _machine.StartAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (directory, guestPath) in options.ReadOnlyMounts)
            await _machine.MountAsync(directory, guestPath, readOnly: true, cancellationToken).ConfigureAwait(false);
        Log?.Invoke($"[host] {_machine.Banner}");
        // What runs the guest's code: the kernel's CPU engine and its instruction set
        Log?.Invoke($"[host] guest code: {_machine.GuestCodeRunner}");
        _timeZone = options.TimeZone;
        Log?.Invoke(_timeZone is { } tz ? $"[host] commands run in the time zone {tz} (TZ)" : "[host] commands run in the guest's own time zone");

        var shm = _machine.Shm ?? throw new InvalidOperationException("the kernel has no kwshm device");
        var buffers = new KwshmBufferSource(shm);
        var gpu = _machine.Gpu is { Is3D: true } card ? new VirtioGpuSource(card) : null;
        Log?.Invoke(gpu is null ? "[host] GL apps render in software" : $"[host] GL apps render on {_machine.Gpu!.Renderer}");
        _listener = _machine.Vsock!.Listen(WaylandPort, connection =>
        {
            Log?.Invoke("[host] the Wayland relay connected");
            var link = new StreamLinkTransport(connection.AsStream());
            _ = host.ServeAsync(link, buffers, gpu, _cts.Token).ContinueWith(_ => Log?.Invoke("[host] the Wayland relay disconnected"), TaskScheduler.Default);
        });
    }

    /// <summary>The sound card's state and counters, and the host devices' (the control pipe's <c>sound</c>).</summary>
    public string SoundStatus()
    {
        if (_machine?.Sound is not { } card) return "no sound card";
        var sb = new StringBuilder();
        sb.AppendLine($"playback {card.Playback} {card.Statistics}");
        if (card.HasCapture) sb.AppendLine($"capture {card.Capture} {card.CaptureStatistics}");
        if (_speakers is not null) sb.AppendLine($"output {_speakers.Statistics}");
        if (_microphone is not null) sb.AppendLine($"input {_microphone.Statistics}");
        return sb.ToString();
    }

    /// <summary>
    /// Runs a shell command in the guest with the Wayland session's environment (wland sets XDG_RUNTIME_DIR,
    /// WAYLAND_DISPLAY and the toolkit hints) and the session's time zone (TZ, <see cref="SessionOptions.TimeZone"/>),
    /// its output going to <paramref name="output"/> line by line.
    /// </summary>
    public async Task<int> RunAsync(string command, Action<string> output, bool wayland = true, string? user = null, CancellationToken cancellationToken = default)
    {
        var machine = _machine ?? throw new InvalidOperationException("the guest is not running");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        string[] args = wayland ? ["wland", "sh", "-lc", command] : ["sh", "-lc", command];
        var processOptions = new GuestProcessOptions
        {
            User = user,
            Environment = _timeZone is { } tz ? new Dictionary<string, string> { ["TZ"] = tz } : null,
        };
        await using var process = await machine.SpawnAsync(args[0], args[1..], processOptions, linked.Token).ConfigureAwait(false);
        await process.StandardInput.DisposeAsync().ConfigureAwait(false);
        var stdout = PumpAsync(process.StandardOutput, output, linked.Token);
        var stderr = PumpAsync(process.StandardError, output, linked.Token);
        var status = await process.Exited.WaitAsync(linked.Token).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        return status.ShellExitCode;
    }

    private static async Task PumpAsync(Stream stream, Action<string> output, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line) output(line);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        // What the engine did, for the log (the CLI's -v says the same at its end)
        if (_machine?.GuestCpuReport is { } cpu)
            foreach (string line in cpu) Log?.Invoke(line);
        if (_machine is not null) await _machine.DisposeAsync().ConfigureAwait(false);
        _network?.Dispose();
        if (_speakers is not null) await _speakers.DisposeAsync().ConfigureAwait(false);
        if (_microphone is not null) await _microphone.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    /// <summary>Splits console output into lines (escape sequences dropped).</summary>
    private sealed class ConsoleLines(Action<string> onLine)
    {
        private readonly StringBuilder _line = new();
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly object _gate = new();

        public void Write(ReadOnlySpan<byte> data)
        {
            Span<char> chars = data.Length <= 2048 ? stackalloc char[data.Length + 4] : new char[data.Length + 4];
            lock (_gate)
            {
                int n = _decoder.GetChars(data, chars, flush: false);
                bool escape = false;
                foreach (char c in chars[..n])
                {
                    if (escape)
                    {
                        if (char.IsAsciiLetter(c)) escape = false;
                        continue;
                    }
                    switch (c)
                    {
                        case '\x1b': escape = true; break;
                        case '\n':
                            onLine(_line.ToString());
                            _line.Clear();
                            break;
                        case '\r': break;
                        default:
                            if (c >= ' ' || c == '\t') _line.Append(c);
                            break;
                    }
                }
            }
        }
    }
}
