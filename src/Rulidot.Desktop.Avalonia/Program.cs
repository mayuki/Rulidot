using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Rulidot.Desktop.Avalonia;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
        => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}

/// <summary>The application: Fluent's dark theme, and the launcher as the main window.</summary>
internal sealed class App : Application
{
    public override void Initialize()
    {
        Name = "Rulidot Desktop";
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(desktop.Args ?? []);
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                window.Append($"[host] unhandled: {e.Exception}");
                e.Handled = true;
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
