using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AV1Encod;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    MainWindow? Main => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            // fichiers passés en ligne de commande : ajoutés à la file au démarrage
            desktop.MainWindow = new MainWindow(desktop.Args ?? []);
        }

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            if (Main is { } w) _ = Dialog.ShowAsync(w, T("Unexpected error:") + "\n\n" + e.Exception, "AV1 Encod", AskButtons.Ok, AskIcon.Error);
        };

        // vidéos ou dossiers déposés sur l'icône du Dock, ou « Ouvrir avec » dans le Finder
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is not FileActivatedEventArgs f) return;
                var paths = f.Files.Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths.Length > 0) Main?.OpenPaths(paths);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    void About_Click(object? sender, EventArgs e) => Main?.ShowSettings();
    void Settings_Click(object? sender, EventArgs e) => Main?.ShowSettings();
    void History_Click(object? sender, EventArgs e) => Main?.ShowHistory();
}
