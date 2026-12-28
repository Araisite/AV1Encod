using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using AV1Encod.Services;

namespace AV1Encod;

public partial class SettingsWindow : Window
{
    public sealed record ToolRow(string Name, bool Found, string Detail)
    {
        public string Symbol => Found ? "✔" : "✖";
        public IBrush Brush => Found ? Palette.Green : Palette.Red;
    }

    readonly MainWindow _main = null!;
    readonly MainController _c = null!;
    readonly AppSettings _settings = null!;
    ReleaseInfo? _release;
    bool _ready;

    public SettingsWindow() => InitializeComponent(); // concepteur visuel

    public SettingsWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        _c = main.Controller;
        _settings = _c.Settings;
        var settings = _settings;
        var knownRelease = _c.AvailableUpdate;
        VersionText.Text = T("Version {0}", Updater.CurrentVersion) + "   ·   macOS";
        CopyrightText.Text = (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "© Araisite") + "   ·   " + T("GNU GPL v3 license");
        LanguageBox.ItemsSource = Loc.Languages;
        LanguageBox.SelectedItem = Loc.Languages.FirstOrDefault(x => x.Code == Loc.Current);
        AutoCheckChk.IsChecked = settings.CheckUpdatesAtStartup == true;
        MovieTemplateBox.Text = settings.MovieTemplate;
        SeriesTemplateBox.Text = settings.SeriesTemplate;
        AnimeTemplateBox.Text = settings.AnimeTemplate;
        OnlineChk.IsChecked = settings.OnlineLookup;
        TokensList.ItemsSource = OutputNaming.Tokens.Select(t => new TokenRow(t.Token, t.Help)).ToList();
        (settings.NamingMode == "template" ? TemplateModeRb : ShortModeRb).IsChecked = true;
        TemplatePanel.IsEnabled = settings.NamingMode == "template";
        DiscordChk.IsChecked = settings.NotifyDiscord;
        EmailChk.IsChecked = settings.NotifyEmail;
        WebhookBox.Text = settings.DiscordWebhook;
        ApiKeyBox.Text = settings.Smtp2GoApiKey;
        EmailFromBox.Text = settings.EmailFrom;
        EmailToBox.Text = settings.EmailTo;
        UpdateNotifyPanels();
        RefreshTools();
        if (knownRelease is not null) ShowRelease(knownRelease);
        _ready = true;
        UpdateNamingPreview();
    }

    public sealed record TokenRow(string Token, string Help);

    // ------------------------------------------------------------------ langue

    /// <summary>Les textes sont traduits à la création des fenêtres : la nouvelle langue s'applique au redémarrage.</summary>
    async void Language_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || LanguageBox.SelectedItem is not Loc.Language lang) return;
        _settings.Language = lang.Code;
        _settings.Save();
        if (lang.Code == Loc.Current) return;
        if (await Dialog.ShowAsync(this, T("Restart AV1 Encod now to switch the language?"), Title,
                AskButtons.YesNo, AskIcon.Question) == Answer.Yes)
        {
            Close();
            _main.Restart();
        }
    }

    // ------------------------------------------------------------------ nommage

    TextBox? _lastTemplateBox;

    void NamingMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_ready || sender is RadioButton { IsChecked: not true }) return;
        _settings.NamingMode = TemplateModeRb.IsChecked == true ? "template" : "short";
        TemplatePanel.IsEnabled = _settings.NamingMode == "template";
        SaveNaming();
    }

    void Template_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _settings.MovieTemplate = MovieTemplateBox.Text ?? "";
        _settings.SeriesTemplate = SeriesTemplateBox.Text ?? "";
        _settings.AnimeTemplate = AnimeTemplateBox.Text ?? "";
        SaveNaming();
    }

    void Online_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.OnlineLookup = OnlineChk.IsChecked == true;
        _settings.Save();
    }

    void SaveNaming()
    {
        _settings.Save();
        _c.OnNamingChanged();
        UpdateNamingPreview();
    }

    void Template_GotFocus(object? sender, Avalonia.Input.GotFocusEventArgs e) => _lastTemplateBox = sender as TextBox;

    void InsertToken_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string token }) return;
        var box = _lastTemplateBox ?? MovieTemplateBox;
        var text = box.Text ?? "";
        var pos = Math.Clamp(box.CaretIndex, 0, text.Length);
        box.Text = text.Insert(pos, token);
        box.CaretIndex = pos + token.Length;
        box.Focus();
    }

    void ResetTemplates_Click(object? sender, RoutedEventArgs e)
    {
        MovieTemplateBox.Text = OutputNaming.DefaultMovieTemplate;
        SeriesTemplateBox.Text = OutputNaming.DefaultSeriesTemplate;
        AnimeTemplateBox.Text = OutputNaming.DefaultAnimeTemplate;
    }

    /// <summary>Aperçu sur un fichier analysé de la file (sinon sur un exemple fictif).</summary>
    void UpdateNamingPreview()
    {
        if (_c.CurrentEncoder is not { } enc) { MoviePreview.Text = SeriesPreview.Text = AnimePreview.Text = ""; return; }
        MoviePreview.Text = Preview(MovieTemplateBox.Text ?? "", NamingKind.Movie, enc);
        SeriesPreview.Text = Preview(SeriesTemplateBox.Text ?? "", NamingKind.Series, enc);
        AnimePreview.Text = Preview(AnimeTemplateBox.Text ?? "", NamingKind.Anime, enc);
    }

    string Preview(string template, NamingKind kind, EncoderInfo enc)
    {
        var sample = _c.NamingSample(kind);
        var ctx = sample is not null ? _c.NamingContextFor(sample) : OutputNaming.Sample(enc, kind);
        var name = OutputNaming.Render(template, ctx, out var unknown);
        var text = "→ " + (string.IsNullOrWhiteSpace(name) ? T("(empty: the short name will be used)") : name + ".mkv");
        if (sample is null) text += "   " + T("(example)");
        if (unknown.Count > 0) text += "\n⚠ " + T("Unknown token(s) ignored: {0}", string.Join(", ", unknown.Distinct()));
        return text;
    }

    void RefreshTools()
    {
        var rows = _c.ToolStatus().Select(t => new ToolRow(t.Name, t.Path is not null, t.Path is null ? T("not found") : t.Detail)).ToList();
        ToolsList.ItemsSource = rows;
        var missing = rows.Count(r => !r.Found);
        InstallBtn.IsEnabled = missing > 0;
        InstallBtn.Content = missing > 0 ? T("Install missing tools") : T("All tools are installed");
    }

    // ------------------------------------------------------------------ mises à jour

    async void Check_Click(object? sender, RoutedEventArgs e)
    {
        CheckBtn.IsEnabled = false;
        UpdateStatus.Text = T("Checking for updates…");
        try
        {
            var r = await Updater.GetLatestAsync();
            if (r is null) { UpdateStatus.Text = T("No version published yet."); return; }
            ShowRelease(r);
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = T("Cannot check for updates (internet connection?): {0}", ex.Message);
        }
        finally { CheckBtn.IsEnabled = true; }
    }

    void ShowRelease(ReleaseInfo r)
    {
        _release = r;
        var newer = Updater.IsNewer(r);
        UpdateStatus.Text = newer
            ? T("New version available: {0} (you have {1}).", r.Version, Updater.CurrentVersion)
            : T("You have the latest version ({0}).", Updater.CurrentVersion);
        UpdateBtn.IsVisible = newer;
        UpdateBtn.Content = r.Download is not null ? T("Update and restart") : T("Open the download page");
        NotesText.Text = string.IsNullOrWhiteSpace(r.Notes) ? r.Name : r.Notes.Trim();
        NotesBox.IsVisible = newer;
    }

    async void Update_Click(object? sender, RoutedEventArgs e)
    {
        if (_release is null) return;
        if (_release.Download is null) { MainWindow.OpenReleasePage(_release); return; }
        UpdateBtn.IsEnabled = CheckBtn.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        UpdateStatus.Text = T("Downloading version {0}…", _release.Version);
        try
        {
            await _main.ApplyUpdateAsync(_release, new Progress<double>(p => UpdateProgress.Value = p));
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = T("The update failed: {0}", ex.Message);
            UpdateProgress.IsVisible = false;
            UpdateBtn.IsEnabled = CheckBtn.IsEnabled = true;
        }
    }

    void AutoCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.CheckUpdatesAtStartup = AutoCheckChk.IsChecked == true;
        _settings.Save();
    }

    // ------------------------------------------------------------------ notifications

    void Notify_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        UpdateNotifyPanels();
        _settings.NotifyDiscord = DiscordChk.IsChecked == true;
        _settings.NotifyEmail = EmailChk.IsChecked == true;
        _settings.Save();
    }

    void Secret_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        UpdateNotifyPanels();
        // Avalonia signale aussi, après coup, le remplissage initial des champs : on n'enregistre que les vraies saisies
        string webhook = (WebhookBox.Text ?? "").Trim(), apiKey = (ApiKeyBox.Text ?? "").Trim();
        if (webhook == _settings.DiscordWebhook && apiKey == _settings.Smtp2GoApiKey) return;
        _settings.DiscordWebhook = webhook;
        _settings.Smtp2GoApiKey = apiKey;
        _settings.Save();
    }

    void Email_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _settings.EmailFrom = (EmailFromBox.Text ?? "").Trim();
        _settings.EmailTo = (EmailToBox.Text ?? "").Trim();
        _settings.Save();
    }

    void UpdateNotifyPanels()
    {
        DiscordPanel.IsEnabled = DiscordChk.IsChecked == true;
        EmailPanel.IsEnabled = EmailChk.IsChecked == true;
        var bad = EncodeNotifier.CheckWebhook(WebhookBox.Text ?? "");
        WebhookHint.Text = bad is null ? T("In Discord: channel settings → Integrations → Webhooks → New webhook → Copy webhook URL.") : "⚠ " + bad;
        if (bad is null) WebhookHint.ClearValue(TextBlock.ForegroundProperty); // couleur du style « muted »
        else WebhookHint.Foreground = Palette.Orange;
    }

    async void TestNotify_Click(object? sender, RoutedEventArgs e)
    {
        if (!EncodeNotifier.AnyEnabled(_settings))
        {
            NotifyStatus.Text = T("Enable Discord and / or SMTP2GO and fill in their fields first.");
            return;
        }
        TestNotifyBtn.IsEnabled = false;
        NotifyStatus.Text = T("Sending…");
        try
        {
            var errors = await EncodeNotifier.SendAsync(_settings, EncodeNotifier.Test());
            var sent = new List<string>();
            if (EncodeNotifier.DiscordEnabled(_settings) && !errors.Any(x => x.StartsWith("Discord"))) sent.Add("Discord");
            if (EncodeNotifier.EmailEnabled(_settings) && !errors.Any(x => x.StartsWith("SMTP2GO"))) sent.Add("SMTP2GO");
            var lines = new List<string>();
            if (sent.Count > 0) lines.Add("✔ " + T("Test sent: {0}", string.Join(", ", sent)));
            lines.AddRange(errors.Select(x => "✖ " + x));
            NotifyStatus.Text = string.Join("\n", lines);
        }
        finally { TestNotifyBtn.IsEnabled = true; }
    }

    // ------------------------------------------------------------------ outils

    async void Install_Click(object? sender, RoutedEventArgs e)
    {
        if (ToolInstaller.FindPackageManager() is null)
        {
            InstallStatus.IsVisible = true;
            InstallStatus.Text = T("Homebrew was not found on this Mac.") + " " +
                                 string.Join("   ·   ", ToolInstaller.Missing().Select(p => $"{p.Label} : {p.ManualUrl}"));
            Shell.OpenUrl("https://brew.sh");
            return;
        }
        InstallBtn.IsEnabled = false;
        InstallStatus.IsVisible = true;
        var ok = await _c.InstallMissingToolsAsync(s => InstallStatus.Text = s);
        InstallStatus.Text = ok ? T("Tools installed.") : InstallStatus.Text;
        RefreshTools();
    }

    void OpenLogs_Click(object? sender, RoutedEventArgs e) => Shell.OpenFolder(AppSettings.LogDir);
    void OpenSettingsDir_Click(object? sender, RoutedEventArgs e) => Shell.OpenFolder(AppSettings.AppDir);

    void OpenRepo_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl);
    void OpenReleases_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.ReleasesUrl);
    void OpenIssues_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl + "/issues");
    void OpenLicense_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl + "/blob/main/LICENSE");
    void OpenPrivacy_Click(object? sender, RoutedEventArgs e) =>
        Shell.OpenUrl(Loc.Current == "fr" ? Updater.RepoUrl + "/blob/main/README.fr.md#confidentialité" : Updater.RepoUrl + "#privacy");
    void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
