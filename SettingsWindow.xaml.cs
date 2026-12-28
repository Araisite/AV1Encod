using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AV1Encod.Services;

namespace AV1Encod;

public partial class SettingsWindow : Window
{
    public sealed record ToolRow(string Name, bool Found, string Detail)
    {
        public string Symbol => Found ? "✔" : "✖";
        public Brush Brush => Found ? Palette.Green : Palette.Red;
    }

    readonly MainWindow _main;
    readonly AppSettings _settings;
    ReleaseInfo? _release;
    bool _ready;

    public SettingsWindow(MainWindow main, AppSettings settings, ReleaseInfo? knownRelease)
    {
        InitializeComponent();
        _main = main;
        _settings = settings;
        VersionText.Text = T("Version {0}", Updater.CurrentVersion);
        CopyrightText.Text = (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "© Araisite") + "   ·   " + T("GNU GPL v3 license");
        var signer = Environment.ProcessPath is { } exe ? Authenticode.TrustedSigner(exe) : null;
        SignatureText.Text = signer is null ? T("Unsigned executable")
            : T("Signed by {0}", Regex.Match(signer, "CN=([^,]+)") is { Success: true } m ? m.Groups[1].Value.Trim('"') : signer);
        if (Updater.InstalledByMsi) SignatureText.Text += "   ·   " + T("installed (MSI)");
        LanguageBox.ItemsSource = Loc.Languages;
        LanguageBox.SelectedValue = Loc.Current;
        AutoCheckChk.IsChecked = settings.CheckUpdatesAtStartup == true;
        MovieTemplateBox.Text = settings.MovieTemplate;
        SeriesTemplateBox.Text = settings.SeriesTemplate;
        AnimeTemplateBox.Text = settings.AnimeTemplate;
        OnlineChk.IsChecked = settings.OnlineLookup;
        TokensList.ItemsSource = OutputNaming.Tokens.Select(t => new { t.Token, t.Help }).ToList();
        (settings.NamingMode == "template" ? TemplateModeRb : ShortModeRb).IsChecked = true;
        TemplatePanel.IsEnabled = settings.NamingMode == "template";
        DiscordChk.IsChecked = settings.NotifyDiscord;
        EmailChk.IsChecked = settings.NotifyEmail;
        WebhookBox.Password = settings.DiscordWebhook;
        ApiKeyBox.Password = settings.Smtp2GoApiKey;
        EmailFromBox.Text = settings.EmailFrom;
        EmailToBox.Text = settings.EmailTo;
        UpdateNotifyPanels();
        RefreshTools();
        if (knownRelease is not null) ShowRelease(knownRelease);
        _ready = true;
        UpdateNamingPreview();
    }

    // ------------------------------------------------------------------ langue

    /// <summary>Les textes sont traduits à la création des fenêtres : la nouvelle langue s'applique au redémarrage.</summary>
    void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || LanguageBox.SelectedValue is not string code) return;
        _settings.Language = code;
        _settings.Save();
        if (code == Loc.Current) return;
        if (MessageBox.Show(this, T("Restart AV1 Encod now to switch the language?"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            _main.Restart();
    }

    // ------------------------------------------------------------------ nommage

    TextBox? _lastTemplateBox;

    void NamingMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.NamingMode = TemplateModeRb.IsChecked == true ? "template" : "short";
        TemplatePanel.IsEnabled = _settings.NamingMode == "template";
        SaveNaming();
    }

    void Template_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _settings.MovieTemplate = MovieTemplateBox.Text;
        _settings.SeriesTemplate = SeriesTemplateBox.Text;
        _settings.AnimeTemplate = AnimeTemplateBox.Text;
        SaveNaming();
    }

    void Online_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.OnlineLookup = OnlineChk.IsChecked == true;
        _settings.Save();
    }

    void SaveNaming()
    {
        _settings.Save();
        _main.OnNamingChanged();
        UpdateNamingPreview();
    }

    void Template_GotFocus(object sender, RoutedEventArgs e) => _lastTemplateBox = sender as TextBox;

    void InsertToken_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string token }) return;
        var box = _lastTemplateBox ?? MovieTemplateBox;
        var pos = box.CaretIndex;
        box.Text = box.Text.Insert(pos, token);
        box.CaretIndex = pos + token.Length;
        box.Focus();
    }

    void ResetTemplates_Click(object sender, RoutedEventArgs e)
    {
        MovieTemplateBox.Text = OutputNaming.DefaultMovieTemplate;
        SeriesTemplateBox.Text = OutputNaming.DefaultSeriesTemplate;
        AnimeTemplateBox.Text = OutputNaming.DefaultAnimeTemplate;
    }

    /// <summary>Aperçu sur un fichier analysé de la file (sinon sur un exemple fictif).</summary>
    void UpdateNamingPreview()
    {
        if (_main.CurrentEncoder is not { } enc) { MoviePreview.Text = SeriesPreview.Text = AnimePreview.Text = ""; return; }
        MoviePreview.Text = Preview(MovieTemplateBox.Text, NamingKind.Movie, enc);
        SeriesPreview.Text = Preview(SeriesTemplateBox.Text, NamingKind.Series, enc);
        AnimePreview.Text = Preview(AnimeTemplateBox.Text, NamingKind.Anime, enc);
    }

    string Preview(string template, NamingKind kind, EncoderInfo enc)
    {
        var sample = _main.NamingSample(kind);
        var ctx = sample is not null ? _main.NamingContextFor(sample) : OutputNaming.Sample(enc, kind);
        var name = OutputNaming.Render(template, ctx, out var unknown);
        var text = "→ " + (string.IsNullOrWhiteSpace(name) ? T("(empty: the short name will be used)") : name + ".mkv");
        if (sample is null) text += "   " + T("(example)");
        if (unknown.Count > 0) text += "\n⚠ " + T("Unknown token(s) ignored: {0}", string.Join(", ", unknown.Distinct()));
        return text;
    }

    void RefreshTools()
    {
        var rows = _main.ToolStatus().Select(t => new ToolRow(t.Name, t.Path is not null, t.Path is null ? T("not found") : t.Detail)).ToList();
        ToolsList.ItemsSource = rows;
        var missing = rows.Count(r => !r.Found);
        InstallBtn.IsEnabled = missing > 0;
        InstallBtn.Content = missing > 0 ? T("Install missing tools") : T("All tools are installed");
    }

    // ------------------------------------------------------------------ mises à jour

    async void Check_Click(object sender, RoutedEventArgs e)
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
        UpdateBtn.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        UpdateBtn.IsEnabled = r.Download is not null;
        NotesText.Text = string.IsNullOrWhiteSpace(r.Notes) ? r.Name : r.Notes.Trim();
        NotesBox.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_release is null) return;
        UpdateBtn.IsEnabled = CheckBtn.IsEnabled = false;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateStatus.Text = T("Downloading version {0}…", _release.Version);
        try
        {
            await _main.ApplyUpdateAsync(_release, new Progress<double>(p => UpdateProgress.Value = p));
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = T("The update failed: {0}", ex.Message);
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateBtn.IsEnabled = CheckBtn.IsEnabled = true;
        }
    }

    void AutoCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.CheckUpdatesAtStartup = AutoCheckChk.IsChecked == true;
        _settings.Save();
    }

    // ------------------------------------------------------------------ notifications

    void Notify_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNotifyPanels();
        if (!_ready) return;
        _settings.NotifyDiscord = DiscordChk.IsChecked == true;
        _settings.NotifyEmail = EmailChk.IsChecked == true;
        _settings.Save();
    }

    void Secret_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNotifyPanels();
        if (!_ready) return;
        _settings.DiscordWebhook = WebhookBox.Password.Trim();
        _settings.Smtp2GoApiKey = ApiKeyBox.Password.Trim();
        _settings.Save();
    }

    void Email_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _settings.EmailFrom = EmailFromBox.Text.Trim();
        _settings.EmailTo = EmailToBox.Text.Trim();
        _settings.Save();
    }

    void UpdateNotifyPanels()
    {
        if (DiscordPanel is null || EmailPanel is null) return; // pendant InitializeComponent
        DiscordPanel.IsEnabled = DiscordChk.IsChecked == true;
        EmailPanel.IsEnabled = EmailChk.IsChecked == true;
        var bad = EncodeNotifier.CheckWebhook(WebhookBox.Password);
        WebhookHint.Text = bad is null ? T("In Discord: channel settings → Integrations → Webhooks → New webhook → Copy webhook URL.") : "⚠ " + bad;
        WebhookHint.Foreground = bad is null ? (Brush)FindResource("MutedBrush") : Palette.Orange;
    }

    async void TestNotify_Click(object sender, RoutedEventArgs e)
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

    async void Install_Click(object sender, RoutedEventArgs e)
    {
        InstallBtn.IsEnabled = false;
        InstallStatus.Visibility = Visibility.Visible;
        var ok = await _main.InstallMissingToolsAsync(s => InstallStatus.Text = s);
        InstallStatus.Text = ok ? T("Tools installed.") : InstallStatus.Text;
        RefreshTools();
    }

    void OpenLogs_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(AppSettings.LogDir);
    void OpenSettingsDir_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(AppSettings.AppDir);

    void OpenRepo_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl);
    void OpenReleases_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.ReleasesUrl);
    void OpenIssues_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl + "/issues");
    void OpenLicense_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(Updater.RepoUrl + "/blob/main/LICENSE");
    void OpenPrivacy_Click(object sender, RoutedEventArgs e) =>
        Shell.OpenUrl(Loc.Current == "fr" ? Updater.RepoUrl + "/blob/main/README.fr.md#confidentialité" : Updater.RepoUrl + "#privacy");
    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
