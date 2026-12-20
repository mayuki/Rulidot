using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Rulidroid;

internal sealed class App : Application
{
    internal const string ProductName = "Rulidroid";

    [STAThread]
    public static int Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
        var mode = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_RENDERER");
        if (OperatingSystem.IsWindows())
            builder.With(new Win32PlatformOptions { RenderingMode = WindowsRenderingModes(mode) });
        else if (OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(mode))
            builder.With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = mode switch
                {
                    "metal" or "bitmap" => [AvaloniaNativeRenderingMode.Metal],
                    "software" => [AvaloniaNativeRenderingMode.Software],
                    _ => throw new ArgumentException("RULIDOT_ANDROID_RENDERER must be metal, bitmap or software")
                }
            });
        return builder.StartWithClassicDesktopLifetime(args);
    }

    // Both paths use the same RGBA planes and Skia draw order. Allow a
    // forced backend for comparisons, otherwise retain software fallback.
    internal static Win32RenderingMode[] WindowsRenderingModes(string? mode) => mode switch
    {
        null or "" => [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
        "angle" => [Win32RenderingMode.AngleEgl],
        "software" => [Win32RenderingMode.Software],
        _ => throw new ArgumentException("RULIDOT_ANDROID_RENDERER must be angle or software")
    };

    public override void Initialize()
    {
        Name = ProductName;
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new AndroidWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
