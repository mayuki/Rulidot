using System.Text;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Rulidot.Desktop.Avalonia;

/// <summary>The launcher: boots the guest, runs commands (Wayland apps among them) and shows the log.</summary>
internal sealed class MainWindow : Window
{
    private const int MaxLogLines = 20_000;

    private readonly CompositorHost _host;
    private readonly GuestSession _session;
    private readonly ListBox _log;
    private readonly AvaloniaList<string> _lines = [];
    private readonly TextBlock _status;
    private readonly ComboBox _command;
    private readonly CheckBox _asRoot;
    private readonly Button _run;
    private readonly List<string> _pending = [];
    private readonly DispatcherTimer _logTimer;
    private readonly List<(string Command, bool Root)> _startup = [];
    private readonly StreamWriter? _logFile;
    private readonly CancellationTokenSource _closing = new();
    private readonly SessionOptions _options;
    private string _state = "starting";
    private bool _shuttingDown;
    private bool _control;
    private bool _verbose;
    private string? _keymap;

    /// <summary>Commands worth trying, the installs first.</summary>
    private static readonly string[] Examples =
    [
        "foot",
        "gtk4-demo",
        "gtk3-demo",
        "weston-simple-shm",
        "weston-terminal",
        "apt-get update && apt-get install -y foot",
        "apt-get install -y gtk-4-examples gtk-3-examples weston",
    ];

    public MainWindow(string[] args)
    {
        Title = "Rulidot Desktop";
        Width = 900;
        Height = 600;
        _options = ParseOptions(args);

        _host = new CompositorHost(Dispatcher.UIThread, this, _keymap);
        _host.Compositor.Verbose = _verbose;
        _host.Log += Append;
        _host.WindowsChanged += UpdateStatus;
        _session = new GuestSession(_host);
        _session.Log += Append;
        _session.Exited += why => Dispatcher.UIThread.Post(() =>
        {
            Append($"[host] the guest exited: {why}");
            SetStatus("stopped");
            _host.CloseAll();
        });

        var mono = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, monospace");
        _status = new TextBlock { Margin = new Thickness(8, 6), Foreground = Brushes.Silver };
        _log = new ListBox
        {
            ItemsSource = _lines,
            FontFamily = mono,
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)),
            SelectionMode = SelectionMode.Multiple,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_log, global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        // Lines as close together as a terminal's
        _log.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.PaddingProperty, new Thickness(8, 0)),
                new Setter(ListBoxItem.MinHeightProperty, 0.0),
            },
        });
        var copy = new MenuItem { Header = "Copy" };
        copy.Click += async (_, _) => await CopyAsync(_log.SelectedItems?.Cast<string>() ?? []);
        var copyAll = new MenuItem { Header = "Copy all" };
        copyAll.Click += async (_, _) => await CopyAsync(_lines);
        _log.ContextMenu = new ContextMenu { Items = { copy, copyAll } };
        _log.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.C && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            {
                e.Handled = true;
                await CopyAsync(_log.SelectedItems?.Cast<string>() ?? []);
            }
        };

        _command = new ComboBox
        {
            IsEditable = true,
            ItemsSource = Examples,
            Text = "foot",
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 300,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _command.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                RunCommand();
            }
        };
        _asRoot = new CheckBox { Content = "root", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _run = new Button { Content = "Run", Padding = new Thickness(16, 4), IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        _run.Click += (_, _) => RunCommand();

        var bar = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(_run, Dock.Right);
        DockPanel.SetDock(_asRoot, Dock.Right);
        bar.Children.Add(_run);
        bar.Children.Add(_asRoot);
        bar.Children.Add(_command);

        var root = new DockPanel();
        DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(bar);
        root.Children.Add(_log);
        Content = root;
        UpdateStatus();

        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => FlushLog());
        _logTimer.Start();
        // The log also goes to a file next to the data disk (desktop.log), for when something goes wrong
        try
        {
            string logPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_options.DataDisk))!, "desktop.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            _logFile = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
            _logFile.WriteLine($"Rulidot Desktop {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (_control) new ControlPipe(Dispatcher.UIThread, _host, RunAsync, ExecAsync, MachineCounters, () => _session.SoundStatus()).Start(_closing.Token);
        Opened += async (_, _) => await StartAsync(_options);
    }

    /// <summary>
    /// --distro NAME, --mem MIB, --cpus N, --data FILE, --no-precompile, --no-gl (GL apps render in software),
    /// --no-sound (no sound card; by default the guest plays on the host's default output), --sound-in (the card records
    /// from the host's default input, opened only while the guest records), --cpu-engine interpreter|il|jit
    /// (how the kernel's CPU engine runs guest code, as the CLI's option), --hypervisor off|auto|required and
    /// --hypervisor-mode latency|efficiency (whether that code runs in a virtual machine of the host's hypervisor, and
    /// how, as the CLI's options), --tz NAME|none (the time zone of the commands run in the guest: by default the
    /// host's, none for the guest's own), --keymap us|jp (the keyboard layout apps get: by default the host's); --run CMD
    /// and --run-root CMD run commands once the guest is up (in order, each after the last one ended; a Wayland app's
    /// command ends when the app does, so put it last).
    /// </summary>
    private SessionOptions ParseOptions(string[] args)
    {
        var o = new SessionOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--distro" when i + 1 < args.Length: o = o with { Distro = args[++i] }; break;
                case "--mount-ro" when i + 2 < args.Length:
                    o = o with { ReadOnlyMounts = [.. o.ReadOnlyMounts, (args[++i], args[++i])] };
                    break;
                case "--mem" when i + 1 < args.Length && int.TryParse(args[i + 1], out int mem): o = o with { MemoryMiB = mem }; i++; break;
                case "--cpus" when i + 1 < args.Length && int.TryParse(args[i + 1], out int cpus): o = o with { Cpus = Math.Clamp(cpus, 1, Rulidot.Host.KernelHost.MaxCpus) }; i++; break;
                case "--data" when i + 1 < args.Length: o = o with { DataDisk = args[++i] }; break;
                case "--no-precompile": o = o with { Precompile = false }; break;
                case "--cpu-engine" when i + 1 < args.Length && Enum.TryParse(args[i + 1], ignoreCase: true, out Rulidot.Host.GuestCpuEngine engine) && engine != Rulidot.Host.GuestCpuEngine.Default:
                    o = o with { CpuEngine = engine }; i++; break;
                case "--hypervisor" when i + 1 < args.Length && Enum.TryParse(args[i + 1], ignoreCase: true, out Rulidot.Host.GuestCpuHypervisor hypervisor) && hypervisor != Rulidot.Host.GuestCpuHypervisor.Default:
                    o = o with { Hypervisor = hypervisor }; i++; break;
                case "--hypervisor-mode" when i + 1 < args.Length && Enum.TryParse(args[i + 1], ignoreCase: true, out Rulidot.Host.GuestCpuHypervisorMode mode) && mode != Rulidot.Host.GuestCpuHypervisorMode.Default:
                    o = o with { HypervisorMode = mode }; i++; break;
                case "--no-gl": o = o with { Gl = false }; break;
                case "--no-sound": o = o with { Sound = false }; break;
                case "--sound-in": o = o with { SoundIn = true }; break;
                case "--tz" when i + 1 < args.Length:
                {
                    string zone = args[++i];
                    o = o with { TimeZone = zone is "none" or "" ? null : zone };
                    break;
                }
                case "--keymap" when i + 1 < args.Length && args[i + 1] is "us" or "jp": _keymap = args[++i]; break;
                case "--run" when i + 1 < args.Length: _startup.Add((args[++i], false)); break;
                case "--run-root" when i + 1 < args.Length: _startup.Add((args[++i], true)); break;
                case "--verbose": _verbose = true; break;
                case "--control": _control = true; break;
            }
        }
        return o;
    }

    private async Task StartAsync(SessionOptions options)
    {
        SetStatus("booting");
        try
        {
            await Task.Run(() => _session.StartAsync(options));
            _run.IsEnabled = true;
            SetStatus("running");
            Append("[host] ready: run a Wayland app below (install it first: apt-get, as root)");
            if (_startup.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    foreach (var (command, root) in _startup) await RunAsync(command, root);
                });
            }
        }
        catch (Exception ex)
        {
            Append($"[host] boot failed: {ex}");
            SetStatus("boot failed");
        }
    }

    private void RunCommand()
    {
        string command = (_command.Text ?? "").Trim();
        if (command.Length == 0 || _session.Machine is null) return;
        bool root = _asRoot.IsChecked == true || command.StartsWith("apt", StringComparison.Ordinal);
        _ = Task.Run(() => RunAsync(command, root));
    }

    private async Task RunAsync(string command, bool root)
    {
        Append($"$ {command}{(root ? "   (as root)" : "")}");
        try
        {
            bool install = command.StartsWith("apt", StringComparison.Ordinal);
            int code = await _session.RunAsync(command, line => Append($"  {line}"), wayland: !install, user: root ? "root" : null);
            Append($"[exit {code}] {command}");
        }
        catch (Exception ex)
        {
            Append($"[host] {command}: {ex.Message}");
        }
    }

    /// <summary>Runs a command in the guest (no Wayland session) and returns its output and exit code, for the control pipe.</summary>
    private async Task<string> ExecAsync(string command)
    {
        if (_session.Machine is null) return "the guest is not running";
        var output = new StringBuilder();
        try
        {
            int code = await _session.RunAsync(command, line =>
            {
                lock (output) output.Append(line).Append('\n');
            }, wayland: false);
            return $"{output}[exit {code}]";
        }
        catch (Exception ex)
        {
            return $"{output}[failed: {ex.Message}]";
        }
    }

    /// <summary>The machine's counters as name=value pairs, for the control pipe.</summary>
    private string MachineCounters()
    {
        if (_session.Machine is not { } machine) return "";
        var s = machine.Statistics;
        string line = FormattableString.Invariant($"cpus={machine.Cpus} taskSwitches={s.TaskSwitches} idles={s.Idles}");
        // (the kernel's CPU engine's)
        if (machine.GuestCpuCounters is { } c)
            line += FormattableString.Invariant($" cpuNative={c["instructionsInBlocks"]} cpuInterpreted={c["instructionsInterpreted"]} cpuBlocks={c["blocks"]} cpuTranslateMs={c["translateMilliseconds"]} cpuExits={c["exits"]} cpuTlbFills={c["tlbFills"]} cpuSwitches={c["addressSpaceChanges"]}");
        if (machine.Gpu is not { } gpu) return line;
        var g = gpu.Statistics;
        return line + FormattableString.Invariant($" gpuCommands={g.Commands} gpuErrors={g.Errors} gpuSubmits={g.Submits} gpuSubmitBytes={g.SubmitBytes} gpuFences={g.Fences} gpuReadbacks={g.Readbacks}");
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_shuttingDown) return;
        _shuttingDown = true;
        e.Cancel = true;
        _ = ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        _closing.Cancel();
        SetStatus("shutting down");
        _host.CloseAll();
        try
        {
            await _session.DisposeAsync();
        }
        catch (Exception ex)
        {
            Append($"[host] shutting down: {ex.Message}");
        }
        FlushLog();
        _logFile?.Dispose();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
        else Close();
    }

    private async Task CopyAsync(IEnumerable<string> lines)
    {
        string text = string.Join(Environment.NewLine, lines);
        if (text.Length > 0 && Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    private void SetStatus(string state)
    {
        _state = state;
        UpdateStatus();
    }

    private void UpdateStatus()
        => _status.Text = $"guest: {_state}    windows: {_host.WindowCount}    {(_host.Compositor.IsLinked ? "relay connected" : "relay not connected")}";

    /// <summary>Appends a log line (from any thread): the log shows it within a tenth of a second.</summary>
    public void Append(string line)
    {
        lock (_pending)
        {
            _pending.Add(line);
            try { _logFile?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}"); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }

    private void FlushLog()
    {
        string[] lines;
        lock (_pending)
        {
            if (_pending.Count == 0)
            {
                UpdateStatus();
                return;
            }
            lines = [.. _pending.SelectMany(l => l.Split('\n'))];
            _pending.Clear();
        }
        // Following the end, unless the user scrolled up
        bool atEnd = _log.Scroll is not { } scroll || scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 2;
        _lines.AddRange(lines);
        if (_lines.Count > MaxLogLines) _lines.RemoveRange(0, _lines.Count - MaxLogLines / 2);
        if (atEnd && _lines.Count > 0) _log.ScrollIntoView(_lines.Count - 1);
        UpdateStatus();
    }
}
