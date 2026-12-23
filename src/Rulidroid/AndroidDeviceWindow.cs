using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Rulidroid;

// Keep the manager separate from each desktop. A guest owns process-wide
// environment settings and the host renderer can only run one VM per process.
internal sealed class AndroidDeviceWindow : Window
{
    private static readonly IBrush Ink = Brush.Parse("#0f151e"), Panel = Brush.Parse("#17212e"),
        Mint = Brush.Parse("#67e5bf"), Muted = Brush.Parse("#a1b2c8"), Red = Brush.Parse("#ffaaa4");
    private static readonly string[] Graphics = ["Software", "GPU composition", "GPU canvas", "VirGL"];
    private static readonly string?[] Modes = [null, "--gpu", "--gpu-canvas", "--virgl"];
    private readonly AndroidDevices _devices;
    private readonly Action<string, bool> _launch;
    private readonly StackPanel _list = Column(6);
    private readonly StackPanel _page = Column(16);
    private readonly TextBlock _message = Text("", 13, Red);
    private readonly ScrollViewer _content = new();
    private DeviceEntry[] _entries = [];
    private string? _selected;
    private bool _editing;
    private VirglSetup? _renderer;

    public AndroidDeviceWindow(AndroidDevices devices, Action<string, bool> launch)
    {
        _devices = devices;
        _launch = launch;
        Title = $"{App.ProductName} · Virtual devices";
        Width = 812;
        Height = 580;
        MinWidth = 735;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ink;
        var brand = Row(12, new Border
        {
            Width = 35, Height = 35, Background = Brush.Parse("#163932"), CornerRadius = new(9),
            Child = new PathIcon
            {
                Foreground = Mint, Width = 14, Height = 23,
                Data = StreamGeometry.Parse("M3 0 H13 Q16 0 16 3 V21 Q16 24 13 24 H3 Q0 24 0 21 V3 Q0 0 3 0 Z " +
                                            "M3 2 Q2 2 2 3 V21 Q2 22 3 22 H13 Q14 22 14 21 V3 Q14 2 13 2 Z M5 18 H11 V20 H5 Z")
            }
        }, Column(2, Text("Virtual devices", 20, bold: true),
            Text($"{App.ProductName}   /   {AndroidTarget.Current.Name}   ·   ARM64", 12, Muted)));
        var header = Pair(brand, Button("+  New device", () => Edit(new(""), false), primary: true));
        header.Margin = new Thickness(24, 20);
        var side = new Grid { RowDefinitions = new("Auto,*"), Margin = new Thickness(16) };
        side.Children.Add(Pair(Text("Devices", 14, Muted, true), Button("Refresh", () => Refresh())));
        var scroll = new ScrollViewer { Content = _list, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(scroll, 1);
        side.Children.Add(scroll);
        _content.Content = _page;
        _content.Padding = new Thickness(26, 24);
        Grid.SetColumn(_content, 1);
        var main = new Grid
        {
            ColumnDefinitions = new("256,*"),
            Children = { new Border { Background = Panel, Child = side }, _content }
        };
        Grid.SetRow(main, 1);
        Grid.SetRow(_message, 2);
        _message.Margin = new Thickness(24, 8);
        _message.IsVisible = false;
        Content = new Grid { RowDefinitions = new("Auto,*,Auto"), Children = { header, main, _message } };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { if (!_editing && !_message.IsVisible) Refresh(onlyChanges: true); };
        Opened += (_, _) => { Refresh(); timer.Start(); };
        Closed += (_, _) => timer.Stop();
    }

    internal static void Launch(string name, bool cold)
    {
        var exe = Environment.ProcessPath ?? throw new IOException("Cannot find the Rulidroid executable.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AndroidAssets.Checkout() };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(App).Assembly.Location);
        start.ArgumentList.Add("--device");
        start.ArgumentList.Add(name);
        if (cold) start.ArgumentList.Add("--cold-boot");
        using var child = Process.Start(start) ?? throw new IOException("Could not start the device.");
    }

    private static StackPanel Column(double gap, params Control[] controls)
    {
        var panel = new StackPanel { Spacing = gap };
        panel.Children.AddRange(controls);
        return panel;
    }

    private static StackPanel Row(double gap, params Control[] controls)
    {
        var panel = Column(gap, controls);
        panel.Orientation = Orientation.Horizontal;
        return panel;
    }

    private static Grid Pair(Control left, Control right, string columns = "*,Auto")
    {
        Grid.SetColumn(right, 1);
        return new Grid { ColumnDefinitions = new(columns), ColumnSpacing = 12, Children = { left, right } };
    }

    private static TextBlock Text(string text, int size = 14, IBrush? color = null, bool bold = false) => new()
    {
        Text = text, Foreground = color ?? Brushes.White, FontSize = size,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal
    };

    private void Error(string message)
    {
        _message.Text = message;
        _message.IsVisible = true;
    }

    private Button Button(object label, Action click, bool primary = false, bool danger = false)
    {
        var button = new Button
        {
            Content = label, Padding = new Thickness(13, 8), CornerRadius = new(6),
            Foreground = primary ? Ink : danger ? Red : Brushes.White,
            FontWeight = primary ? FontWeight.SemiBold : FontWeight.Normal
        };
        if (primary) button.Background = Mint;
        button.Click += (_, _) =>
        {
            _message.IsVisible = false;
            try { click(); }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception) { Error(ex.Message); }
        };
        return button;
    }

    private void Refresh(string? select = null, bool onlyChanges = false)
    {
        DeviceEntry[] entries;
        try { entries = _devices.List(Error).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error(ex.Message); return; }
        var renderer = entries.Any(e => e.Profile.Renderer == "--virgl") ? VirglSetup.Discover(AndroidAssets.Checkout()) : null;
        if (onlyChanges && _entries.SequenceEqual(entries) && renderer == _renderer) return;
        _renderer = renderer;
        _editing = false;
        _entries = entries;
        var active = entries.FirstOrDefault(e => e.Profile.Name == (select ?? _selected)) ?? entries.FirstOrDefault();
        _selected = active?.Profile.Name;
        _list.Children.Clear();
        foreach (var entry in entries)
        {
            var name = entry.Profile.Name;
            var row = Button(Column(5, Text(name, 15, bold: true),
                Text($"{entry.State}   ·   {entry.Profile.MemoryMiB} MiB", 12, entry.State == "In use" ? Mint : Muted)),
                () => Refresh(name));
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            row.Background = active == entry ? Brush.Parse("#23423f") : Brushes.Transparent;
            row.Padding = new Thickness(12);
            _list.Children.Add(row);
        }
        _page.Children.Clear();
        _content.ScrollToHome();
        if (active == null)
        {
            _list.Children.Add(Text("No saved devices", 13, Muted));
            Edit(new(""), false);
            return;
        }
        var p = active.Profile;
        bool busy = active.State == "In use";
        _page.Children.Add(Pair(Text(p.Name, 23, bold: true), Text(active.Status, 13, Mint)));
        static Grid Detail(string title, string value) => Pair(Text(title, 13, Muted), Text(value), "126,*");
        var net = !p.Network ? "Offline" : p.HostLoopback == null ? "IPv4" :
            "IPv4 · Host " + (p.HostLoopback == "*" ? "all ports" : p.HostLoopback);
        var adb = p.AdbPort switch { null => "Disabled", 0 => "Automatic port", _ => $"127.0.0.1:{p.AdbPort}" };
        _page.Children.Add(new Border
        {
            Background = Panel, CornerRadius = new(10), Padding = new Thickness(18),
            Child = Column(13, Detail("Display", $"{AndroidSession.Width} × {AndroidSession.Height}   ·   240 dpi"),
                Detail("Memory", $"{p.MemoryMiB} MiB"),
                Detail("Graphics", Graphics[Array.IndexOf(Modes, p.Renderer)]), Detail("Network", net),
                Detail("ADB", adb), Detail("On close", p.Snapshot ? "Save snapshot" : "Keep user data"))
        });
        var actions = Row(8);
        bool supported = p.Renderer != "--virgl" || renderer != null;
        if (p.Renderer == "--virgl") _page.Children.Add(Text(VirglStatus(renderer), 13, supported ? Muted : Red));
        if (!busy)
        {
            bool resume = p.Snapshot && active.SnapshotBytes > 0;
            void Start(bool cold)
            {
                _devices.CheckRevision(p.Name, p.Revision);
                _launch(p.Name, cold);
                Refresh();
            }
            if (supported) actions.Children.Add(Button(resume ? "Resume" : "Start", () => Start(false), primary: true));
            if (supported && resume) actions.Children.Add(Button("Cold boot", () => Confirm(p, "Cold boot",
                "Restart Android with the saved apps and data. This discards the suspended session.",
                () => Start(true))));
            actions.Children.Add(Button("Edit", () => Edit(p, false)));
        }
        actions.Children.Add(Button("Copy settings", () => Edit(p with { Name = "", Revision = Guid.Empty }, true)));
        _page.Children.Add(actions);
        if (busy) _page.Children.Add(Text("Close the running device to edit it or erase its data.", 13, Muted));
        else
        {
            if (!p.Snapshot && active.SnapshotBytes > 0)
                _page.Children.Add(Text("Starting will discard the suspended session and keep your apps and data.", 13, Red));
            _page.Children.Add(Row(8, Button("Reset data", () => Erase(p, false), danger: true),
                Button("Delete device", () => Erase(p, true), danger: true)));
        }
    }

    private static string VirglStatus(VirglSetup? renderer) => renderer switch
    {
        null => VirglSetup.Unsupported,
        { Installed: true } gpu => gpu.Description,
        var gpu => $"VirGL setup will open on start. {gpu.Description}"
    };

    private void Erase(AndroidDevice p, bool delete) =>
        Confirm(p, delete ? "Delete device" : "Reset data",
            "All installed apps, user data and saved memory will be permanently erased. " +
            (delete ? "The profile will also be removed." : "Your profile settings will be kept."),
            () => { _devices.Reset(p, delete); Refresh(); });

    private void Confirm(AndroidDevice p, string action, string description, Action confirm)
    {
        _editing = true;
        _page.Children.Clear();
        _content.ScrollToHome();
        _page.Children.Add(Column(16, Text($"{action} · {p.Name}", 22, bold: true), Text(description),
            Row(8, Button("Cancel", () => Refresh()), Button(action, confirm, danger: true))));
    }

    private void Edit(AndroidDevice p, bool copy)
    {
        _editing = true;
        _page.Children.Clear();
        _content.ScrollToHome();
        bool create = p.Revision == Guid.Empty;
        var name = new TextBox { Text = p.Name, MaxLength = 48, PlaceholderText = "e.g. staging", Name = "DeviceName" };
        var memory = new TextBox { Text = p.MemoryMiB.ToString(), Name = "MemoryMiB" };
        var graphics = new ComboBox { ItemsSource = Graphics, SelectedIndex = Array.IndexOf(Modes, p.Renderer), HorizontalAlignment = HorizontalAlignment.Stretch };
        var graphicsHint = Text("", 13, Muted);
        void UpdateGraphics()
        {
            graphicsHint.IsVisible = graphics.SelectedItem is "VirGL";
            if (graphicsHint.IsVisible) graphicsHint.Text = VirglStatus(VirglSetup.Discover(AndroidAssets.Checkout()));
        }
        graphics.SelectionChanged += (_, _) => UpdateGraphics();
        UpdateGraphics();
        var network = new ComboBox
        {
            ItemsSource = new[] { "Offline", "IPv4", "IPv4 + host ports" }, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = !p.Network ? 0 : p.HostLoopback == null ? 1 : 2
        };
        var ports = new TextBox { Text = p.HostLoopback, PlaceholderText = "8080,5173", Name = "HostPorts" };
        var adb = new CheckBox { Content = "Enable ADB", IsChecked = p.AdbPort != null };
        var port = new TextBox { Text = (p.AdbPort ?? 0).ToString(), Name = "AdbPort" };
        var snapshot = new CheckBox { Content = "Save a snapshot on close", IsChecked = p.Snapshot };
        static Control Field(string label, Control control) => Column(5, Text(label, 13, Muted), control);
        var host = Field("Host ports (* for all)", ports);
        var bridge = Field("ADB port (0 for automatic)", port);
        void Update() { host.IsVisible = network.SelectedIndex == 2; bridge.IsVisible = adb.IsChecked == true; }
        network.SelectionChanged += (_, _) => Update();
        adb.IsCheckedChanged += (_, _) => Update();
        Update();
        void Save()
        {
            if (!int.TryParse(memory.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int mib))
                throw new ArgumentException("Enter the memory size in MiB.");
            int? adbPort = null;
            if (bridge.IsVisible)
            {
                if (!ushort.TryParse(port.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    throw new ArgumentException("Enter an ADB port from 0 to 65535.");
                adbPort = number;
            }
            var profile = p with
            {
                Name = name.Text?.Trim() ?? "", MemoryMiB = mib, Renderer = Modes[graphics.SelectedIndex],
                Network = network.SelectedIndex != 0, HostLoopback = host.IsVisible ? ports.Text?.Trim() ?? "" : null,
                AdbPort = adbPort,
                Snapshot = snapshot.IsChecked == true
            };
            Refresh(_devices.Save(profile).Name);
        }
        _page.Children.Add(Text(create ? copy ? "Copy settings" : "New device" : $"Edit {p.Name}", 23, bold: true));
        if (create) _page.Children.Add(Field("Device name", name));
        _page.Children.Add(Pair(Field($"Memory ({AndroidDevice.MemoryRange})", memory), Field("Graphics", graphics), "*,*"));
        _page.Children.Add(graphicsHint);
        _page.Children.Add(Pair(Field("Network", network), host, "*,*"));
        _page.Children.Add(Pair(adb, bridge, "*,*"));
        _page.Children.Add(Column(2, snapshot, Text(create ? "Each device starts with a fresh user disk." :
            "User data is kept. After changing settings you may need a cold boot.", 13, Muted)));
        var actions = Row(8, Button(create ? "Create device" : "Save changes", Save, primary: true));
        if (_entries.Length != 0) actions.Children.Add(Button("Cancel", () => Refresh()));
        _page.Children.Add(actions);
    }
}
