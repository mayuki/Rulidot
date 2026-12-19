using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Rulidot.Samples.Android;

internal sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args) => AppBuilder.Configure<App>()
        .UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);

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
