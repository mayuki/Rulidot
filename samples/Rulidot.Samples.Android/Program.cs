using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Rulidot.Samples.Android;

internal sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
        if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("RULIDOT_ANDROID_RENDERER") is { Length: > 0 } mode)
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

    public override void Initialize()
    {
        Name = "Rulidot";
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
