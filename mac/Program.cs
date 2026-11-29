using Avalonia;

namespace AV1Encod;

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // langue de l'interface, avant toute fenêtre (les textes sont traduits à leur création)
        Loc.Init(AppSettings.Load().Language);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // utilisé aussi par le concepteur visuel d'Avalonia
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = true })
            .LogToTrace();
}
