using Avalonia;
using Avalonia.Headless;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Rulidot.Desktop.Avalonia.Test;

/// <summary>The application of the tests: the app's theme, on Avalonia's headless platform with Skia drawing.</summary>
public sealed class TestApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            // Real drawing (the frames can be read back), popups as windows of their own as on the desktop
            UseHeadlessDrawing = false,
            OverlayPopups = false,
            FrameBufferFormat = PixelFormat.Bgra8888,
        });
}
