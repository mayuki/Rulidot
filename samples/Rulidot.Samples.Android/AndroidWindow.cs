using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Rulidot.Devices;

namespace Rulidot.Samples.Android;

internal sealed class AndroidWindow : Window
{
    private static readonly IBrush Chrome = Brush.Parse("#161c26");
    private static readonly IBrush Accent = Brush.Parse("#72e2be");
    private readonly TextBlock _status = new()
    {
        Text = "Starting Linux", FontSize = 16, TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
    };
    private readonly TextBlock _label = new() { Foreground = Accent, Text = "Starting", FontSize = 13 };
    private readonly Border _loading;
    private readonly Grid _navigation = new() { ColumnDefinitions = new("*,*,*"), IsEnabled = false };
    private readonly AndroidSession _session = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly WriteableBitmap _bitmap = new(new PixelSize(AndroidSession.Width, AndroidSession.Height),
        new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
    private IPointer? _pointer;
    private PixelPoint _last;
    private long _lastMove;
    private bool _closing;

    internal Image ScreenImage { get; } = new() { Stretch = Stretch.Uniform, Focusable = true };
    internal int Frames { get; private set; }
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal Exception? Failure { get; private set; }
    internal event Action<string>? Log;

    public AndroidWindow()
    {
        Title = "Android 14 · Rulidot";
        Width = 360;
        Height = 736;
        MinWidth = 290;
        MinHeight = 400;
        Background = Chrome;
        var grid = new Grid { RowDefinitions = new("44,*,52") };
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(16, 0) };
        header.Children.Add(new TextBlock
        {
            Text = "Android 14", FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center
        });
        _label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_label, 1);
        header.Children.Add(_label);
        grid.Children.Add(header);

        var panel = new Grid { Background = Brushes.Black };
        Grid.SetRow(panel, 1);
        grid.Children.Add(panel);
        RenderOptions.SetBitmapInterpolationMode(ScreenImage, BitmapInterpolationMode.MediumQuality);
        panel.Children.Add(ScreenImage);
        _loading = new Border
        {
            Background = Brush.Parse("#0c1119"), Padding = new Thickness(25),
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center, Spacing = 18,
                Children =
                {
                    _status,
                    new ProgressBar { IsIndeterminate = true, Foreground = Accent, Height = 3, MaxWidth = 180 }
                }
            }
        };
        panel.Children.Add(_loading);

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
                "Android 14 SELinux policy loaded (permissive)" => "Preparing Android",
                "Android 14 (API 34) servicemanager ready" => "Starting Android services",
                "Waiting for platform_compat" => "Starting the system server",
                "Waiting for Android boot completion" => "Starting system apps",
                "Waiting for Android user 0 to unlock" => "Unlocking user 0",
                "Waiting for Launcher3" => "Opening the home screen",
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
            _stop.Cancel();
            await Completion;
            Close();
        };
        Closed += (_, _) =>
        {
            _bitmap.Dispose();
            _stop.Dispose();
        };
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
            await Task.Run(() => _session.RunAsync(PresentAsync, _stop.Token));
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            Failure = ex;
            Console.Error.WriteLine(ex);
            _status.Text = ex is OperationCanceledException ? "Android startup timed out" : ex.Message;
            _loading.Child = _status.Parent == null ? _status : new TextBlock
            {
                Text = _status.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
            };
            _loading.IsVisible = true;
            _navigation.IsEnabled = false;
            _label.Text = "Stopped";
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task PresentAsync(ShmExport frame) =>
        await Dispatcher.UIThread.InvokeAsync(() => Present(frame));

    private unsafe void Present(ShmExport frame)
    {
        if (_closing) return;
        using (var pixels = _bitmap.Lock())
        {
            const int row = AndroidSession.Width * 4;
            if (pixels.RowBytes != row) throw new InvalidOperationException("Unexpected display stride");
            frame.Read(0, new Span<byte>((void*)pixels.Address, row * AndroidSession.Height));
        }
        if (Frames++ == 0)
        {
            ScreenImage.Source = _bitmap;
            _loading.IsVisible = false;
            _navigation.IsEnabled = true;
            _label.Text = "Offline";
            ScreenImage.Focus();
        }
        ScreenImage.InvalidateVisual();
    }

    // The Android display is fixed in portrait. Keep the aspect ratio on
    // resize, ignore clicks in the bars and clamp an already captured drag.
    internal static PixelPoint? MapPoint(Point point, Size size, bool captured)
    {
        double scale = Math.Min(size.Width / AndroidSession.Width, size.Height / AndroidSession.Height);
        if (scale <= 0) return null;
        double x = (point.X - size.Width / 2) / scale + AndroidSession.Width / 2;
        double y = (point.Y - size.Height / 2) / scale + AndroidSession.Height / 2;
        if (!captured && (x < 0 || y < 0 || x >= AndroidSession.Width || y >= AndroidSession.Height)) return null;
        return new PixelPoint((int)Math.Clamp(x, 0, AndroidSession.Width - 1), (int)Math.Clamp(y, 0, AndroidSession.Height - 1));
    }

    private void Touch(int action, PixelPoint point)
    {
        _last = point;
        _session.Send($"{action} {point.X} {point.Y}");
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null || !_navigation.IsEnabled) return;
        if (e.GetCurrentPoint(ScreenImage).Properties.IsRightButtonPressed)
        {
            _session.Send("KEY 4");
            return;
        }
        if (!e.GetCurrentPoint(ScreenImage).Properties.IsLeftButtonPressed ||
            MapPoint(e.GetPosition(ScreenImage), ScreenImage.Bounds.Size, false) is not { } p) return;
        ScreenImage.Focus();
        _pointer = e.Pointer;
        e.Pointer.Capture(ScreenImage);
        Touch(0, p);
        e.Handled = true;
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer || Environment.TickCount64 - _lastMove < 16) return;
        if (MapPoint(e.GetPosition(ScreenImage), ScreenImage.Bounds.Size, true) is not { } p || p == _last) return;
        _lastMove = Environment.TickCount64;
        Touch(2, p);
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        _pointer = null;
        Touch(1, MapPoint(e.GetPosition(ScreenImage), ScreenImage.Bounds.Size, true) ?? _last);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !_navigation.IsEnabled || e.KeyModifiers != KeyModifiers.None) return;
        int code = e.Key switch
        {
            Key.Escape => 4, Key.Home => 3, Key.F3 => 187,
            Key.Up => 19, Key.Down => 20, Key.Left => 21, Key.Right => 22,
            Key.Enter => 66, Key.Back => 67, Key.Space => 62, Key.Tab => 61,
            >= Key.A and <= Key.Z => 29 + (e.Key - Key.A),
            >= Key.D0 and <= Key.D9 => 7 + (e.Key - Key.D0),
            _ => 0
        };
        if (code == 0) return;
        _session.Send($"KEY {code}");
        e.Handled = true;
    }
}
