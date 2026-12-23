using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Rulidot.Devices;

namespace Rulidroid;

internal sealed class AndroidWindow : Window
{
    private static readonly IBrush Chrome = Brush.Parse("#161c26");
    private static readonly IBrush Accent = Brush.Parse("#72e2be");
    private readonly TextBlock _status = new()
    {
        Text = "Starting Linux", FontSize = 16, TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
    };
    private readonly TextBlock _label = new() { Foreground = Accent, Text = "Starting", FontSize = 11 };
    private readonly StackPanel _controls = new()
    {
        Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, IsEnabled = false
    };
    private readonly Border _screenOff = new() { Background = Brushes.Black, IsVisible = false };
    private readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _hasPanel;
    private readonly Border _loading;
    private readonly ProgressBar _progress = new()
    {
        IsIndeterminate = true, Foreground = Accent, Height = 3, MaxWidth = 180
    };
    private readonly Grid _navigation = new() { ColumnDefinitions = new("*,*,*"), IsEnabled = false };
    private readonly AndroidSession _session;
    private readonly AndroidKeyboard _keyboard;
    private readonly CancellationTokenSource _stop = new();
    private IPointer? _pointer;
    private PixelPoint _last;
    private long _lastMove;
    private bool _closing;
    private bool _installing;
    private readonly DispatcherTimer _dismiss = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly TextBlock _apkMessage = new()
    {
        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 4,
        FontSize = 14, FontWeight = FontWeight.Medium
    };
    private readonly Border _apkNotice = new()
    {
        IsHitTestVisible = false, IsVisible = false, VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(10), Padding = new Thickness(14, 10), Background = Chrome, CornerRadius = new(8)
    };
    internal string? ApkNotice => _apkNotice.IsVisible ? _apkMessage.Text : null;

    internal AndroidScreen ScreenImage { get; } = new() { Focusable = true };
    internal int Frames { get; private set; }
    internal string? AdbEndpoint => _session.AdbEndpoint;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal Exception? Failure { get; private set; }
    internal event Action<string>? Log;

    public AndroidWindow(ISoundSink? output = null)
    {
        _session = new AndroidSession(output);
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime &&
            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_BENCHMARK") == "1" &&
            Environment.GetEnvironmentVariable("RULIDOT_ANDROID_COUNTER") == "1")
            ScreenImage.Benchmark = new();
        var target = AndroidTarget.Current;
        Title = $"{App.ProductName} · {target.Name}";
        if (_session.DeviceName != null) Title += $" · {_session.DeviceName}";
        if (_session.SnapshotEnabled) Title += " · Snapshot";
        else if (_session.Persistent) Title += " · Persistent";
        Width = 360;
        Height = 736;
        MinWidth = 290;
        MinHeight = 400;
        Background = Chrome;
        var grid = new Grid { RowDefinitions = new("44,*,52") };
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(12, 0, 6, 0) };
        header.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = target.Name, FontSize = 13, FontWeight = FontWeight.SemiBold }, _label }
        });
        Grid.SetColumn(_controls, 1);
        header.Children.Add(_controls);
        AddControl("Power", "Sleep / wake", Key.F4, "POWER", "M12 2 V11 M7 5 A9 9 0 1 0 17 5");
        Divider();
        const string speaker = "M3 9 H7 L12 5 V19 L7 15 H3 Z M16 12 H22";
        AddControl("VolumeDown", "Volume down", Key.F7, "VOLUME DOWN", speaker);
        AddControl("VolumeUp", "Volume up", Key.F8, "VOLUME UP", speaker + " M19 9 V15");
        Divider();
        AddControl("RotateLeft", "Rotate left", Key.F5, "ROTATE LEFT",
            "M3 3 V8 H8 M3 8 A10 10 0 0 1 21 12 M5 14 L11 8 19 16 13 22 Z");
        AddControl("RotateRight", "Rotate right", Key.F6, "ROTATE RIGHT",
            "M21 3 V8 H16 M21 8 A10 10 0 0 0 3 12 M19 14 L13 8 5 16 11 22 Z");
        grid.Children.Add(header);

        var panel = new Grid { Background = Brushes.Black };
        Grid.SetRow(panel, 1);
        grid.Children.Add(panel);
        RenderOptions.SetBitmapInterpolationMode(ScreenImage, BitmapInterpolationMode.MediumQuality);
        panel.Children.Add(ScreenImage);
        var preview = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Bottom, Background = Chrome, Foreground = Accent,
            Padding = new Thickness(12, 6), FontSize = 16, TextWrapping = TextWrapping.Wrap,
            IsHitTestVisible = false, IsVisible = false
        };
        panel.Children.Add(preview);
        _keyboard = new AndroidKeyboard(this, _session, preview);
        InputMethod.SetIsInputMethodEnabled(ScreenImage, true);
        ScreenImage.TextInputMethodClientRequested += (_, e) => e.Client = _keyboard;
        ScreenImage.LostFocus += (_, _) => _keyboard.Cancel();
        ScreenImage.TextInput += (_, e) =>
        {
            if (e.Handled || !_navigation.IsEnabled || !_session.HasText || string.IsNullOrEmpty(e.Text)) return;
            if (e.Text.Length == 1 && char.IsControl(e.Text[0])) return;
            _keyboard.Commit(e.Text);
            e.Handled = true;
        };
        _session.Selection += value => Dispatcher.UIThread.Post(() => _keyboard.ReceiveSelection(value));
        ScreenImage.PointerWheelChanged += (_, e) =>
        {
            if (!_navigation.IsEnabled || !_session.HasText || _pointer != null ||
                PointerPosition(e, false) is not { } p) return;
            _session.Send(FormattableString.Invariant($"WHEEL {p.X} {p.Y} {e.Delta.X} {e.Delta.Y}"));
            e.Handled = true;
        };
        _loading = new Border
        {
            Background = Brush.Parse("#0c1119"), Padding = new Thickness(25),
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center, Spacing = 18,
                Children = { _status, _progress }
            }
        };
        panel.Children.Add(_loading);
        panel.Children.Add(_screenOff);
        _volumeTimer.Tick += (_, _) => ShowStatus();
        _session.ScreenPower += awake => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            _hasPanel = true;
            _controls.IsEnabled = Frames > 0 || !awake;
            _navigation.IsEnabled = Frames > 0 && awake;
            _screenOff.IsVisible = !awake;
            if (!awake) CancelGesture();
            ShowStatus();
        });
        _session.Volume += (level, max) => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            _label.Text = $"Volume {level}/{max}";
            _volumeTimer.Stop();
            _volumeTimer.Start();
        });
        _session.PanelError += action => Dispatcher.UIThread.Post(() =>
        {
            if (!_closing) Notice($"Android could not apply {action.ToLowerInvariant()}.", error: true, dismiss: true);
        });
        _apkNotice.Child = _apkMessage;
        panel.Children.Add(_apkNotice);
        _dismiss.Tick += (_, _) => HideNotice();
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragEnterHandler(this, DragApk);
        DragDrop.AddDragOverHandler(this, DragApk);
        DragDrop.AddDragLeaveHandler(this, (_, _) => { if (!_installing) HideNotice(); });
        DragDrop.AddDropHandler(this, DropApk);

        Grid.SetRow(_navigation, 2);
        grid.Children.Add(_navigation);
        AddButton(0, "Back", "Escape", 4, "M16 2 L3 10 16 18 Z M14 5.6 L14 14.4 6.8 10 Z");
        AddButton(1, "Home", "Home", 3, "M10 1 A9 9 0 1 1 9.99 1 M10 3 A7 7 0 1 0 10.01 3");
        AddButton(2, "Recents", "F3", 187, "M2 2 H18 V18 H2 Z M4 4 V16 H16 V4 Z");
        Content = grid;
        ScreenImage.PointerPressed += Press;
        ScreenImage.PointerMoved += Move;
        ScreenImage.PointerReleased += Release;
        ScreenImage.PointerCaptureLost += (_, e) =>
        {
            if (_pointer != e.Pointer) return;
            _pointer = null;
            Touch(3, _last);
        };
        _session.Log += line =>
        {
            Log?.Invoke(line);
            string? text = line switch
            {
                "Restoring Android snapshot" => "Resuming Android",
                _ when line == target.PolicyLoaded => "Preparing Android",
                _ when line == target.ServicesReady => "Starting Android services",
                "Waiting for platform_compat" => "Starting the system server",
                "Waiting for Android boot completion" => "Starting system apps",
                "Waiting for Android user 0 to unlock" => "Unlocking user 0",
                "Waiting for Launcher3" => "Opening the home screen",
                "Installing Keyboard into user 0" => "Setting up keyboard input",
                "Installing HTTPS into user 0" => "Installing HTTPS demo",
                "Installing Chromium into user 0" => "Installing Chromium",
                "Installing WebView into user 0" => "Installing WebView demo",
                "Installing Counter into user 0" => "Installing Counter",
                "Rulidot display connected" => "Waiting for the first frame",
                _ => null
            };
            if (text != null) Dispatcher.UIThread.Post(() => { if (Frames == 0 && Failure == null) _status.Text = text; });
        };
        Opened += (_, _) => Completion = StartAsync();
        Closing += async (_, e) =>
        {
            if (Completion.IsCompleted) return;
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            _controls.IsEnabled = false;
            _volumeTimer.Stop();
            _navigation.IsEnabled = false;
            if (_session.SnapshotEnabled && Frames > 0) _label.Text = "Saving snapshot";
            else if (_session.Persistent) _label.Text = "Saving";
            _stop.Cancel();
            await Completion;
            if (Failure == null) Close();
        };
        Closed += (_, _) =>
        {
            _dismiss.Stop();
            _volumeTimer.Stop();
            ScreenImage.Dispose();
            _stop.Dispose();
        };
    }

    private void ShowStatus()
    {
        _volumeTimer.Stop();
        _label.Text = _screenOff.IsVisible ? "Screen off" : Frames == 0 ? "Starting" :
            _session.HostLoopback != null ? "IPv4 · Host" : _session.NetworkEnabled ? "IPv4" : "Offline";
    }

    private void Divider() => _controls.Children.Add(new Border
    {
        Width = 1, Height = 18, Margin = new Thickness(3, 0), Background = Brush.Parse("#394250")
    });

    private readonly Dictionary<Key, string> _shortcuts = [];

    private void AddControl(string name, string label, Key key, string command, string path)
    {
        var button = new Button
        {
            Name = name, Width = 36, Height = 36, Padding = new Thickness(0), CornerRadius = new(6),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false,
            Content = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(path), Stroke = command == "POWER" ? Accent : Brushes.White,
                StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                RenderTransform = new ScaleTransform(0.84, 0.84), Width = 24, Height = 24
            }
        };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, $"{label} ({key})");
        button.Click += (_, _) => ControlDevice(command);
        _shortcuts.Add(key, command);
        _controls.Children.Add(button);
    }

    private void ControlDevice(string command)
    {
        if (command == "POWER" || command.StartsWith("ROTATE", StringComparison.Ordinal)) CancelGesture();
        _session.Send(command);
    }

    private void CancelGesture()
    {
        if (_pointer is not { } pointer) return;
        _pointer = null;
        Touch(3, _last);
        pointer.Capture(null);
    }

    private void HideNotice()
    {
        _dismiss.Stop();
        _apkNotice.IsVisible = false;
    }

    private void Notice(string text, bool error = false, bool dismiss = false)
    {
        _dismiss.Stop();
        _apkMessage.Text = text;
        _apkMessage.Foreground = error ? Brushes.LightSalmon : Accent;
        _apkNotice.IsVisible = true;
        if (dismiss) _dismiss.Start();
    }

    private string? DroppedPath(DragEventArgs e)
    {
        e.Handled = true;
        bool copy = e.DragEffects.HasFlag(DragDropEffects.Copy);
        e.DragEffects = DragDropEffects.None;
        if (_closing || Failure != null || _installing) return null;
        if (Frames == 0)
        {
            Notice("Wait for Android to finish starting.", dismiss: true);
            return null;
        }
        if (!copy || e.DataTransfer.TryGetFiles() is not [IStorageFile file] ||
            file.TryGetLocalPath() is not { } path || !path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            Notice("Drop one local .apk file at a time.", error: true, dismiss: true);
            return null;
        }
        e.DragEffects = DragDropEffects.Copy;
        return path;
    }

    private void DragApk(object? sender, DragEventArgs e)
    {
        if (DroppedPath(e) != null)
            Notice(_session.Persistent ? "Drop to install APK" : "Drop to install APK for this session only");
    }

    private async void DropApk(object? sender, DragEventArgs e)
    {
        if (DroppedPath(e) is not { } path) return;
        _installing = true;
        Notice($"Installing {Path.GetFileName(path)}…");
        try
        {
            await _session.InstallApkAsync(path);
            if (!_closing)
                Notice(_session.Persistent ? "Installed. Swipe up on Home to see apps."
                    : "Installed for this session only. Swipe up on Home to see apps.", dismiss: true);
        }
        catch (Exception ex)
        {
            if (!_closing) Notice($"Install failed. {ex.Message}", error: true, dismiss: true);
        }
        finally { _installing = false; }
    }

    private void AddButton(int column, string label, string shortcut, int code, string icon)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new PathIcon { Data = Geometry.Parse(icon), Width = 15, Height = 15 },
                    new TextBlock { Text = label, FontSize = 13 }
                }
            }
        };
        ToolTip.SetTip(button, $"{label} ({shortcut})");
        button.Click += (_, _) => _session.Send($"KEY {code}");
        Grid.SetColumn(button, column);
        _navigation.Children.Add(button);
    }

    private async Task StartAsync()
    {
        try
        {
            using var activity = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                ? MacBenchmarkActivity.Begin(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_BENCHMARK")) : null;
            await Task.Run(() => _session.RunAsync(PresentAsync, _stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Failure = ex;
            Console.Error.WriteLine(ex);
            if (ScreenImage.Benchmark != null && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(1);
                return;
            }
            _status.Text = ex is OperationCanceledException ? "Android startup timed out" : ex.Message;
            _progress.IsVisible = false;
            _loading.IsVisible = true;
            _navigation.IsEnabled = false;
            _controls.IsEnabled = false;
            _volumeTimer.Stop();
            _screenOff.IsVisible = false;
            _label.Text = "Stopped";
        }
    }

    private async void RunBenchmark()
    {
        try { await ScreenImage.Benchmark!.RunAsync(_session, _stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(1);
            return;
        }
        Close();
    }

    private async Task PresentAsync(AndroidFrame frame) =>
        await Dispatcher.UIThread.InvokeAsync(() => Present(frame));

    private void Present(AndroidFrame frame)
    {
        if (_closing) return;
        if (frame.Landscape != ScreenImage.Landscape)
        {
            CancelGesture();
            if (WindowState == WindowState.Normal)
            {
                // Header and navigation keep their height in either orientation.
                var width = ClientSize.Width;
                Width = Math.Max(MinWidth, ClientSize.Height - 96);
                Height = Math.Max(MinHeight, width + 96);
            }
        }
        ScreenImage.Present(frame);
        if (Frames++ == 0)
        {
            _loading.IsVisible = false;
            _navigation.IsEnabled = !_screenOff.IsVisible;
            _controls.IsEnabled = _hasPanel;
            ShowStatus();
            if (_session.HostLoopback is { } alias)
            {
                ToolTip.SetTip(_label, alias);
            }
            if (AdbEndpoint != null) Title += $" · ADB {AdbEndpoint}";
            ScreenImage.Focus();
            if (ScreenImage.Benchmark != null) RunBenchmark();
        }
    }

    private PixelPoint? PointerPosition(PointerEventArgs e, bool captured) =>
        MapPoint(e.GetPosition(ScreenImage), ScreenImage.Bounds.Size, captured, ScreenImage.Landscape);

    // The guest mirror and injected events both use Android's logical coordinates.
    internal static PixelPoint? MapPoint(Point point, Size size, bool captured, bool landscape = false)
    {
        int width = landscape ? AndroidSession.Height : AndroidSession.Width;
        int height = landscape ? AndroidSession.Width : AndroidSession.Height;
        double scale = Math.Min(size.Width / width, size.Height / height);
        if (scale <= 0) return null;
        double x = (point.X - size.Width / 2) / scale + width / 2;
        double y = (point.Y - size.Height / 2) / scale + height / 2;
        if (!captured && (x < 0 || y < 0 || x >= width || y >= height)) return null;
        return new PixelPoint((int)Math.Clamp(x, 0, width - 1), (int)Math.Clamp(y, 0, height - 1));
    }

    private void Touch(int action, PixelPoint point)
    {
        _last = point;
        _session.Send($"{action} {point.X} {point.Y}");
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null || !_navigation.IsEnabled ||
            PointerPosition(e, false) is not { } p) return;
        if (!_installing) HideNotice();
        if (e.GetCurrentPoint(ScreenImage).Properties.IsRightButtonPressed)
        {
            _session.Send("KEY 4");
            return;
        }
        if (!e.GetCurrentPoint(ScreenImage).Properties.IsLeftButtonPressed) return;
        ScreenImage.Focus();
        _pointer = e.Pointer;
        e.Pointer.Capture(ScreenImage);
        Touch(0, p);
        e.Handled = true;
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer || Environment.TickCount64 - _lastMove < 16) return;
        if (PointerPosition(e, true) is not { } p || p == _last) return;
        _lastMove = Environment.TickCount64;
        Touch(2, p);
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        _pointer = null;
        var end = PointerPosition(e, true) ?? _last;
        if (end != _last) Touch(2, end);
        Touch(1, end);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (_controls.IsEnabled && e.KeyModifiers == KeyModifiers.None && _shortcuts.TryGetValue(e.Key, out var command))
        {
            ControlDevice(command);
            e.Handled = true;
        }
        else if (ScreenImage.IsFocused && (_navigation.IsEnabled || (_screenOff.IsVisible && e.Key == Key.F2)))
            e.Handled = _keyboard.KeyDown(e.Key, e.KeyModifiers);
    }
}
