using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Rulidroid;

internal sealed class AndroidSetupWindow : Window
{
    private static readonly IBrush Mint = Brush.Parse("#72e2be");
    private static readonly IBrush Muted = Brush.Parse("#a6b4c6");
    private static readonly IBrush Surface = Brush.Parse("#19222f");
    private static readonly IBrush Divider = Brush.Parse("#2a3646");
    private readonly TextBlock _heading = Label("", 26, FontWeight.SemiBold);
    private readonly TextBlock _summary = Label("", 14, color: Muted);
    private readonly StackPanel _files = new();
    private readonly StackPanel _options = new() { IsVisible = false };
    private readonly CheckBox _provider = new();
    private readonly CheckBox _browser = new();
    private readonly TextBlock _webSource = Label("", 13, color: Muted);
    private readonly CheckBox _virgl = new() { Name = "VirGL", IsVisible = false };
    private readonly Dictionary<AndroidImageSource, TextBlock> _states = [];
    private readonly CheckBox _agree = new() { Content = "I accept the Android SDK License Agreement." };
    private readonly HyperlinkButton _terms = new() { Content = "Read terms ↗", Foreground = Mint, Padding = new(4, 6) };
    private readonly Grid _license = new() { ColumnDefinitions = new("*,Auto"), IsVisible = false };
    private readonly TextBlock _status = Label("", 13);
    private readonly TextBlock _percent = Label("", 13, FontWeight.SemiBold, Mint);
    private readonly ProgressBar _bar = new() { Height = 5, Foreground = Mint, Background = Divider };
    private readonly StackPanel _progress = new() { Spacing = 10, IsVisible = false };
    private readonly SelectableTextBlock _error = new()
    {
        Foreground = Brush.Parse("#ffb6ab"), TextWrapping = TextWrapping.Wrap, IsVisible = false
    };
    private readonly Button _primary = new()
    {
        Background = Mint, Foreground = Brush.Parse("#0b2922"), FontWeight = FontWeight.SemiBold,
        Padding = new(18, 10), CornerRadius = new(7), IsVisible = false
    };
    private readonly Button _cancel = new() { Content = "Cancel", IsCancel = true, Padding = new(18, 10), CornerRadius = new(7) };
    private readonly Func<CancellationToken, Task<AndroidSetupPlan>> _resolve;
    private readonly Action _launch;
    private readonly bool _accepted;
    private readonly HttpClient _http;
    private CancellationTokenSource? _active;
    private AndroidSetupPlan? _plan;
    private WebComponents? _selection;

    internal Task Operation { get; private set; } = Task.CompletedTask;

    public AndroidSetupWindow(Func<CancellationToken, Task<AndroidSetupPlan>> resolve, Action launch,
        bool accepted, AndroidSetupPlan? plan = null, Exception? error = null, HttpClient? http = null)
    {
        _resolve = resolve;
        _launch = launch;
        _accepted = accepted;
        _http = http ?? AndroidImageCache.CreateClient();
        Title = $"{App.ProductName} · Setup";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 564;
        MinWidth = 496;
        MinHeight = 270;
        MaxHeight = 744;
        SizeToContent = SizeToContent.Height;
        Background = Brush.Parse("#0f151e");
        Foreground = Brush.Parse("#f3f7fb");
        Content = Layout();

        _provider.IsCheckedChanged += (_, _) => SelectWeb(_provider.IsChecked == true
            ? WebComponents.WebView : WebComponents.None);
        _browser.IsCheckedChanged += (_, _) => SelectWeb(_browser.IsChecked == true
            ? WebComponents.Chromium : WebComponents.WebView);
        _virgl.IsCheckedChanged += (_, _) => { if (_plan != null) UpdateSelection(_plan); };
        _agree.IsCheckedChanged += (_, _) => _primary.IsEnabled = _agree.IsChecked == true;
        _primary.Click += (_, _) =>
        {
            if (_active == null && (!_license.IsVisible || _agree.IsChecked == true))
                Operation = RunAsync(_plan);
        };
        _cancel.Click += (_, _) => Close();
        Closing += (_, e) =>
        {
            if (_active == null) return;
            // Await stream disposal and removal of partial files before leaving Avalonia.
            e.Cancel = true;
            _cancel.IsEnabled = false;
            _status.Text = "Cancelling…";
            _active.Cancel();
        };
        Closed += (_, _) => _http.Dispose();

        if (error != null) ShowError(error);
        else if (plan == null || !ShowPlan(plan))
            Opened += (_, _) => Operation = RunAsync(plan);
    }

    private Control Layout()
    {
        var target = AndroidTarget.Current;
        var logo = new Border
        {
            Width = 32, Height = 32, Background = Brush.Parse("#183932"), CornerRadius = new(9),
            Child = new PathIcon
            {
                Width = 14, Height = 21, Foreground = Mint,
                Data = StreamGeometry.Parse("M3 0 H13 Q16 0 16 3 V21 Q16 24 13 24 H3 Q0 24 0 21 V3 Q0 0 3 0 Z " +
                    "M3 2 Q2 2 2 3 V21 Q2 22 3 22 H13 Q14 22 14 21 V3 Q14 2 13 2 Z M5 18 H11 V20 H5 Z")
            }
        };
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Children = { logo, Label(App.ProductName, 16, FontWeight.SemiBold) }
        };
        var header = Pair(brand, Label($"API {target.Api}   ·   ARM64", 12, FontWeight.Medium, Muted));
        _provider.Content = Option("System WebView", "Use Chromium to display web content in Android apps.");
        _browser.Content = Option("Chromium browser", "Add to the app drawer. Use --network for internet access.");
        _options.Children.Add(_provider);
        _options.Children.Add(_browser);
        _options.Children.Add(_webSource);
        _options.Spacing = 14;
        Grid.SetColumn(_terms, 1);
        _license.Children.Add(_agree);
        _license.Children.Add(_terms);
        _progress.Children.Add(Pair(_status, _percent));
        _progress.Children.Add(_bar);
        var contents = new StackPanel
        {
            Margin = new(30, 26, 30, 0), Spacing = 20,
            Children =
            {
                header, new StackPanel { Spacing = 7, Children = { _heading, _summary } },
                _files, _options, _virgl, _license, _progress, _error
            }
        };
        var actions = new StackPanel
        {
            Margin = new(30, 22, 30, 26), Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Spacing = 12, Children = { _cancel, _primary }
        };
        Grid.SetRow(actions, 1);
        return new Grid { RowDefinitions = new("*,Auto"), Children = { new ScrollViewer { Content = contents }, actions } };
    }

    private static StackPanel Option(string title, string detail) => new()
    {
        Spacing = 3, Margin = new(4, 0, 0, 0),
        Children = { Label(title, 15, FontWeight.SemiBold), Label(detail, 13, color: Muted) }
    };

    private static TextBlock Label(string text, int size, FontWeight weight = FontWeight.Normal, IBrush? color = null) =>
        new()
        {
            Text = text, FontSize = size, FontWeight = weight, Foreground = color ?? Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        };

    private static Grid Pair(Control left, Control right)
    {
        Grid.SetColumn(right, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), Children = { left, right } };
    }

    private static string SizeOf(long bytes) => $"{bytes / 1048576.0:F1} MiB";

    private void ListFiles(AndroidImage[] images)
    {
        _files.IsVisible = images.Length != 0;
        _files.Children.Clear();
        _states.Clear();
        foreach (var image in images)
        {
            var source = image.Source;
            var (title, origin) = source.Name switch
            {
                "system.img" => ("System image", "Google · Android SDK"),
                "vendor.img" => ("Vendor image", "Waydroid · SourceForge"),
                "SystemWebView.apk" => ("System WebView", "Chromium project"),
                "ChromePublic.apk" => ("Chromium browser", "Chromium project"),
                _ => (source.Name, source.Url.Host)
            };
            bool shared = _states.Keys.Any(s => s.ArchiveHash == source.ArchiveHash);
            var state = Label(shared ? "Included" : image.LocalZip == null ? SizeOf(source.ArchiveSize) : "Local ZIP",
                13, FontWeight.Medium);
            _states.Add(source, state);
            var description = new StackPanel
            {
                Spacing = 3, Children =
                {
                    Label(title, 15, FontWeight.SemiBold),
                    Label(image.LocalZip != null ? source.ArchiveName : origin, 13, color: Muted)
                }
            };
            double top = image == images[0] ? 10 : 0, bottom = image == images[^1] ? 10 : 0;
            var row = new Border
            {
                Background = Surface, Padding = new(18, 13), BorderBrush = Divider,
                CornerRadius = new(top, top, bottom, bottom),
                BorderThickness = new(1, image == images[0] ? 1 : 0, 1, 1),
                Child = Pair(description, state)
            };
            ToolTip.SetTip(row, image.LocalZip ?? source.Url.AbsoluteUri);
            _files.Children.Add(row);
        }
    }

    // Return true when the window must wait for a user decision.
    private bool ShowPlan(AndroidSetupPlan plan)
    {
        if (_selection is { } previous && plan.Choose != null) plan = plan.Choose(previous);
        var downloads = AndroidImageCache.Downloads(plan.Pending);
        var terms = AndroidImageCache.SdkTerms(downloads);
        if (plan.Choose == null && plan.Virgl is not { Installed: false } &&
            (downloads.Length == 0 || (terms != null && _accepted))) return false;

        _heading.Text = $"Set up {AndroidTarget.Current.Name}";
        _options.IsVisible = plan.Choose != null;
        _plan = null;
        _virgl.IsVisible = plan.Virgl != null;
        if (plan.Virgl is { } gpu)
        {
            bool optional = plan.ConfigureWithVirgl != null;
            _virgl.IsEnabled = optional;
            if (!optional) _virgl.IsChecked = true;
            _virgl.Content = Option(optional ? "Use VirGL for this launch" : "VirGL graphics",
                gpu.Description);
            ToolTip.SetTip(_virgl, gpu.Library ?? gpu.Script);
        }
        ListFiles(plan.Choose == null ? plan.Pending : plan.Choose(WebComponents.None).Pending);
        UpdateSelection(plan);
        _progress.IsVisible = false;
        _agree.IsChecked = false;
        _license.IsVisible = terms != null && !_accepted;
        if (terms != null) _terms.NavigateUri = new Uri(terms);
        _primary.IsEnabled = !_license.IsVisible;
        _primary.IsVisible = true;
        return true;
    }

    private void SelectWeb(WebComponents selection)
    {
        if (_plan?.Choose != null) UpdateSelection(_plan.Choose(selection));
    }

    private void UpdateSelection(AndroidSetupPlan plan)
    {
        // Setting the dependent checkbox must not trigger a second selection.
        _plan = null;
        if (plan.Choose != null)
        {
            _selection = plan.Selection;
            var web = plan.Pending.Except(plan.Choose(WebComponents.None).Pending).FirstOrDefault();
            _webSource.Text = plan.Selection == WebComponents.None ? "Android will use the original SDK WebView." :
                web == null ? "Chromium project · Verified locally" :
                web.LocalZip != null ? "Chromium project · Local ZIP" :
                $"Chromium project · {SizeOf(web.Source.ArchiveSize)} shared download";
            ToolTip.SetTip(_webSource, web?.LocalZip ?? web?.Source.Url.AbsoluteUri);
        }
        _provider.IsChecked = plan.Selection != WebComponents.None;
        _browser.IsChecked = plan.Selection == WebComponents.Chromium;
        _plan = plan;
        var downloads = AndroidImageCache.Downloads(plan.Pending);
        // Only one temporary archive is present at a time.
        long space = plan.Pending.Sum(image => image.Source.Size) +
            downloads.Select(source => source.ArchiveSize).DefaultIfEmpty().Max();
        bool install = _virgl.IsChecked == true && plan.Virgl is { Installed: false };
        _summary.Text = downloads.Length == 0 ? (install ? "Android images are ready." : "No download needed.") :
            $"Download {SizeOf(downloads.Sum(source => source.ArchiveSize))} once.";
        if (space > 0) _summary.Text += $" Allow {Math.Ceiling(space / 1073741824.0)} GiB of free space for setup.";
        _primary.Content = install ? "Set up VirGL and start" : downloads.Length == 0 ? "Start Android" : "Download and start";
    }

    private async Task RunAsync(AndroidSetupPlan? approved)
    {
        using var stop = new CancellationTokenSource();
        _active = stop;
        _primary.IsVisible = _options.IsVisible = _virgl.IsVisible = _license.IsVisible = _error.IsVisible = false;
        _heading.Text = $"Preparing {AndroidTarget.Current.Name}";
        _summary.Text = "Android will start automatically after SHA-256 verification.";
        _status.Text = "Checking local files…";
        _percent.Text = "";
        _progress.IsVisible = _bar.IsIndeterminate = true;
        try
        {
            if (approved == null)
            {
                // Retry from disk. The user may have supplied a local ZIP or fixed an override.
                approved = await Task.Run(() => _resolve(stop.Token), stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                if (ShowPlan(approved)) return;
            }
            ListFiles(approved.Pending);
            var cache = new AndroidImageCache(_http, Console.WriteLine, update =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (_active == stop && !stop.IsCancellationRequested) Report(update);
                }));
            await Task.Run(() => cache.InstallAsync(approved.Pending, stop.Token), stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            bool useVirgl = approved.Virgl != null && _virgl.IsChecked == true;
            if (useVirgl && approved.Virgl is { Installed: false } gpu)
            {
                _status.Text = gpu.Build ? "Building virglrenderer…" : "Downloading virglrenderer…";
                _summary.Text = gpu.Description;
                _bar.IsIndeterminate = true;
                _percent.Text = "";
                await Task.Run(() => gpu.InstallAsync(stop.Token), stop.Token);
            }
            await Task.Run(useVirgl ? approved.ConfigureWithVirgl ?? approved.Configure : approved.Configure, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            _launch();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowError(ex);
            return;
        }
        finally
        {
            _active = null;
        }
        Close();
    }

    private void Report(ImageProgress update)
    {
        var state = _states[update.Source];
        state.Foreground = Mint;
        state.Text = update.Step == ImageStep.Ready ? "Verified" : update.Step.ToString();
        var file = update.Step is ImageStep.Downloading or ImageStep.Verifying
            ? update.Source.ArchiveName : update.Source.Name;
        _status.Text = $"{state.Text} · {file}";
        _bar.IsIndeterminate = update.Total == 0;
        _percent.Text = "";
        if (update.Total == 0) return;
        _bar.Value = 100.0 * update.Bytes / update.Total;
        _percent.Text = $"{SizeOf(update.Bytes)} / {SizeOf(update.Total)}    {_bar.Value:F0}%";
    }

    private void ShowError(Exception error)
    {
        Console.Error.WriteLine($"Rulidroid: {error.Message}");
        _plan = null;
        _files.IsVisible = false;
        _heading.Text = "Setup interrupted";
        _summary.Text = "Fix the problem and try again. Verified images will be reused.";
        _progress.IsVisible = false;
        _error.Text = error is OperationCanceledException ? "The download or cache operation timed out." : error.Message;
        _error.IsVisible = true;
        _cancel.IsEnabled = true;
        _primary.Content = "Try again";
        _primary.IsEnabled = _primary.IsVisible = true;
    }
}
