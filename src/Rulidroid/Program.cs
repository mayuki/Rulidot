using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Rulidroid;

internal sealed class App(Func<Action, Window>? setup) : Application
{
    internal const string ProductName = "Rulidroid";

    [STAThread]
    public static int Main(string[] args)
    {
        Func<Action, Window>? setupWindow = null;
        // API 34 remains a developer-only host configured by the legacy launcher.
        if (AndroidTarget.Current.Api == "37")
        {
            if (args is ["--help"] or ["-h"])
            {
                Console.WriteLine(AndroidLauncher.Usage);
                return 0;
            }
            AndroidLauncher? launcher = null;
            try
            {
                if (args is ["device", .. var command])
                {
                    AndroidDevices.Current().Execute(command, Console.Out);
                    return 0;
                }
                if (args is ["--devices"])
                {
                    var devices = AndroidDevices.Current();
                    setupWindow = _ => new AndroidDeviceWindow(devices, AndroidDeviceWindow.Launch);
                }
                else
                {
                    launcher = AndroidLauncher.Parse(args);
                    if (!launcher.Desktop) return launcher.RunCommand();

                    // Check once before starting the UI. A ready checkout opens directly into Android.
                    var plan = launcher.PlanAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (plan.Pending.Length == 0 && plan.Choose == null) plan.Configure();
                    else setupWindow = launch => new AndroidSetupWindow(launcher.PlanAsync, launch, launcher.AcceptSdkLicense, plan);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidDataException)
            {
                if (launcher?.Desktop != true)
                {
                    Console.Error.WriteLine($"Rulidroid: {ex.Message}");
                    return 1;
                }
                setupWindow = launch => new AndroidSetupWindow(launcher.PlanAsync, launch, launcher.AcceptSdkLicense, error: ex);
            }
        }
        var builder = AppBuilder.Configure(() => new App(setupWindow)).UsePlatformDetect().WithInterFont();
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
        {
            desktop.MainWindow = setup?.Invoke(() =>
            {
                // Keep a window open throughout the transition on all desktop platforms.
                desktop.MainWindow = new AndroidWindow();
                desktop.MainWindow.Show();
            }) ?? new AndroidWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
