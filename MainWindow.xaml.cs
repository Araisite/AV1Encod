using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Threading;
using AV1Encod.Services;
using Microsoft.Win32;

namespace AV1Encod;

public partial class MainWindow : Window
{
    const string AppTitle = "AV1 Encod";
    static readonly Regex ProgressRe = new(
        @"Encoding: task (\d+) of (\d+), ([\d.]+) %(?: \(([\d.]+) fps, avg ([\d.]+) fps, ETA (\d+)h(\d+)m(\d+)s\))?", RegexOptions.Compiled);

    readonly AppSettings _settings = AppSettings.Load();
    readonly ObservableCollection<QueueItem> _queue = [];
    readonly ObservableCollection<ReportItem> _noReport = [];
    readonly string[] _initialPaths;

    HandBrakeInfo? _hb;
    string? _ffprobe, _ffmpeg;
    string _idleStatus = T("Ready.");

    /// <summary>Dernière sélection de pistes faite à la main : reprise par les fichiers ajoutés ensuite.</summary>
    List<TrackPick>? _audioTemplate, _subTemplate;
    /// <summary>
    /// Réglages donnés aux fichiers ajoutés ensuite : les derniers choisis (et ceux affichés quand rien n'est sélectionné).
    /// Chaque fichier de la file a ensuite les siens (<see cref="QueueItem.Settings"/>).
    /// </summary>
    EncodeSettings _defaults;

    bool _ready, _busy, _encoding, _settingDst, _stopAfterCurrent;
    /// <summary>true pendant que la section Encodage affiche les réglages d'un fichier : ses changements ne sont pas des modifications.</summary>
    bool _loading;
    int _encoderChangeSeq, _panelSeq;
    CancellationTokenSource? _cts;

    // Encodage en cours
    readonly ConcurrentQueue<string> _outQ = new(), _errQ = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Stopwatch _itemWatch = new(), _batchWatch = new();
    StreamWriter? _log;
    string? _lastLogPath;
    QueueItem? _current;
    double _lastAverageFps;
    int _currentIndex, _currentTotal;
    /// <summary>Notifications envoyées l'une après l'autre, dans l'ordre des fichiers.</summary>
    Task _notifyTail = Task.CompletedTask;

    public MainWindow(string[] initialPaths)
    {
        InitializeComponent();
        _initialPaths = initialPaths;
        QueueList.ItemsSource = _queue;
        ReportList.ItemsSource = _noReport;
        _timer.Tick += (_, _) => PumpEncoderOutput();

        var work = SystemParameters.WorkArea;
        Height = Math.Min(Height, work.Height);
        Width = Math.Min(Width, work.Width);

        _defaults = new EncodeSettings
        {
            Encoder = _settings.Encoder, Preset = _settings.Preset, Quality = _settings.Quality,
            CropMode = Math.Clamp(_settings.CropMode, 0, 2), MaxHeight = _settings.MaxHeight is 1080 or 720 ? _settings.MaxHeight : 0,
            AllAudio = _settings.AllAudio, AllSubs = _settings.AllSubs, KeepDefaultSub = _settings.KeepDefaultSub,
            Chapters = _settings.Chapters, ExtraArgs = _settings.ExtraArgs,
        };
        DeepChk.IsChecked = _settings.DeepCheck;
        LowPrioChk.IsChecked = _settings.LowPriority;
        OverwriteChk.IsChecked = _settings.Overwrite;
        EstimateChk.IsChecked = _settings.EstimateGain;
        MinGainBox.Text = _settings.MinGainPercent.ToString(Fmt.Inv);
        MinGainBox.IsEnabled = _settings.EstimateGain;
        _ready = true;
        UpdateQueueHeader();
        _ = ShowPanelAsync();
    }

    // ====================================================================== démarrage

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Updater.CleanupPreviousVersion();
        // juste après une mise à jour, l'ancien processus peut encore tenir l'ancien exe : on réessaie un peu plus tard
        _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ => Updater.CleanupPreviousVersion());
        await InitializeToolsAsync();
        if (ToolInstaller.Missing().Count > 0) await OfferToolInstallAsync();
        if (_settings.CheckUpdatesAtStartup is null)
        {
            _settings.CheckUpdatesAtStartup = MessageBox.Show(this,
                T("Should AV1 Encod check for a new version at every startup?\n\nIt simply queries the project’s releases page on GitHub; no personal data is sent. You can change this at any time in ⚙ Settings → Updates."),
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            _settings.Save();
        }
        if (_settings.CheckUpdatesAtStartup == true) _ = CheckForUpdateAsync();
        if (_initialPaths.Length > 0) await AddPathsAsync(_initialPaths);
    }

    async Task InitializeToolsAsync()
    {
        SetBusy(true);
        SetStatus(T("Looking for HandBrakeCLI, ffprobe and ffmpeg…"));
        var (hb, probe, mpeg) = await Task.Run(() =>
            (ToolLocator.Find("HandBrakeCLI"), ToolLocator.Find("ffprobe"), ToolLocator.Find("ffmpeg")));
        _ffprobe = probe;
        _ffmpeg = mpeg;
        if (hb is null)
        {
            _hb = null;
            SetBusy(false);
            ToolsText.Text = T("HandBrakeCLI not found   ·   ⚙ Settings to install it");
            SetIdle(T("HandBrakeCLI not found: install it from ⚙ Settings → External tools."));
            return;
        }

        SetStatus(T("Detecting the encoders available on this PC…"));
        try { _hb = await HandBrake.DetectAsync(hb); }
        catch (Exception ex)
        {
            SetBusy(false);
            SetIdle(T("Cannot query HandBrakeCLI: {0}", ex.Message));
            return;
        }

        var hw = _hb.Encoders.Where(x => x.IsHardware).Select(x => x.Impl).Distinct().ToList();
        var gpus = await Task.Run(Native.GpuNames);
        var tools = new List<string> { $"HandBrake {_hb.Version}", _ffprobe is null ? "ffprobe ✖" : "ffprobe ✔", _ffmpeg is null ? "ffmpeg ✖" : "ffmpeg ✔" };
        if (gpus.Count > 0) tools.Add(T("GPU: {0}", string.Join(", ", gpus)));
        ToolsText.Text = string.Join("   ·   ", tools);

        // réglages mémorisés ou des fichiers déjà en file : encodeur absent de ce PC, preset inconnu… → valeurs par défaut
        _loading = true;
        EncoderBox.ItemsSource = _hb.Encoders;
        _loading = false;
        _defaults = await NormalizeAsync(_defaults);
        foreach (var q in _queue.ToList()) q.Settings = await NormalizeAsync(q.Settings);
        SetBusy(false);
        AssignDestinations();
        await ShowPanelAsync();

        var summary = T("{0} encoders detected", _hb.Encoders.Count);
        summary += hw.Count > 0 ? T(", including hardware: {0}", string.Join(", ", hw)) : " " + T("(no usable hardware encoder)");
        if (_ffprobe is null) summary += "   ·   ⚠ " + T("ffprobe not found: install FFmpeg from ⚙ Settings");
        SetIdle(summary + ".");
    }

    // ====================================================================== outils externes

    /// <summary>Premier lancement (ou outil supprimé) : propose l'installation automatique.</summary>
    async Task OfferToolInstallAsync()
    {
        var missing = ToolInstaller.Missing();
        var list = string.Join("\n", missing.Select(p => "•  " + p.Label));
        if (ToolInstaller.FindWinget() is null)
        {
            MessageBox.Show(this, T("Some required tools are missing:\n\n{0}\n\nwinget is not available on this PC: install them manually (links in ⚙ Settings → External tools), then restart AV1 Encod.", list),
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this, T("Welcome! AV1 Encod needs these free tools:\n\n{0}\n\nInstall them automatically now? (winget, no administrator rights, 1 to 3 minutes)", list),
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            SetIdle(T("Missing tools: install them from ⚙ Settings → External tools."));
            return;
        }
        await InstallMissingToolsAsync(SetStatus);
    }

    /// <summary>Installe les paquets manquants avec winget, puis relance la détection.</summary>
    internal async Task<bool> InstallMissingToolsAsync(Action<string> report)
    {
        if (_busy) { report(T("Please wait: an analysis or an encode is in progress.")); return false; }
        var missing = ToolInstaller.Missing();
        if (missing.Count == 0) return true;
        SetBusy(true);
        Progress.IsIndeterminate = true;
        var ok = true;
        try
        {
            foreach (var p in missing)
            {
                report(T("Installing {0}…", p.Label));
                var label = p.Label;
                try
                {
                    var done = await ToolInstaller.InstallAsync(p, line =>
                    {
                        // winget affiche des barres de progression : on ne garde que les lignes lisibles
                        var l = line.Trim();
                        if (l.Length > 3 && l.Any(char.IsLetter))
                            Dispatcher.InvokeAsync(() => report(label + T(": ") + l));
                    }, CancellationToken.None);
                    if (!done) { ok = false; report(label + T(": ") + T("installation failed — try manually: {0}", p.ManualUrl)); }
                }
                catch (Exception ex)
                {
                    ok = false;
                    report(label + T(": ") + ex.Message);
                }
            }
        }
        finally
        {
            Progress.IsIndeterminate = false;
            SetBusy(false);
        }
        await InitializeToolsAsync();
        if (ok) report(T("Tools installed, everything is ready."));
        return ok;
    }

    internal IReadOnlyList<(string Name, string? Path, string Detail)> ToolStatus() =>
    [
        ("HandBrakeCLI", _hb?.Path, _hb is null ? "" : $"version {_hb.Version}   ·   {ShortPath(_hb.Path)}"),
        ("ffprobe", _ffprobe, ShortPath(_ffprobe)),
        ("ffmpeg", _ffmpeg, ShortPath(_ffmpeg)),
    ];

    /// <summary>« C:\Users\x\AppData\Local\… » → « %LOCALAPPDATA%\… » (plus lisible).</summary>
    static string ShortPath(string? path)
    {
        if (path is null) return "";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return path.StartsWith(local, StringComparison.OrdinalIgnoreCase) ? "%LOCALAPPDATA%" + path[local.Length..] : path;
    }

    // ====================================================================== mises à jour

    ReleaseInfo? _availableUpdate;

    async Task CheckForUpdateAsync()
    {
        try
        {
            var r = await Updater.GetLatestAsync();
            if (r is null || !Updater.IsNewer(r)) return;
            _availableUpdate = r;
            BannerText.Text = T("A new version of AV1 Encod is available: {0}  (you have {1}).", r.Version, Updater.CurrentVersion);
            BannerUpdateBtn.IsEnabled = r.Download is not null;
            UpdateBanner.Visibility = Visibility.Visible;
        }
        catch { } // pas de réseau : on réessaiera au prochain lancement
    }

    /// <summary>
    /// Télécharge la nouvelle version, puis ferme l'application : l'exe autonome relance la nouvelle version tout seul,
    /// l'installateur MSI la lance à la fin (case « Lancer AV1 Encod »).
    /// </summary>
    internal async Task ApplyUpdateAsync(ReleaseInfo r, IProgress<double> progress)
    {
        if (_busy) throw new InvalidOperationException(T("an analysis or an encode is in progress, try again when it is finished."));
        SaveSettings();
        await Updater.DownloadAndInstallAsync(r, progress);
        Application.Current.Shutdown();
    }

    /// <summary>Relance l'application (changement de langue) ; reporté au prochain démarrage pendant une analyse ou un encodage.</summary>
    internal void Restart()
    {
        if (_busy)
        {
            MessageBox.Show(this, T("The new language will be used at the next start (an analysis or an encode is in progress)."), AppTitle);
            return;
        }
        SaveSettings();
        if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose();
        Application.Current.Shutdown();
    }

    async void BannerUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not { } r) return;
        BannerUpdateBtn.IsEnabled = false;
        try
        {
            await ApplyUpdateAsync(r, new Progress<double>(p => BannerText.Text = T("Downloading version {0}…", r.Version) + $" {p:P0}"));
        }
        catch (Exception ex)
        {
            BannerText.Text = T("The update failed: {0}", ex.Message);
            BannerUpdateBtn.IsEnabled = true;
        }
    }

    void BannerNotes_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(_availableUpdate?.PageUrl ?? Updater.ReleasesUrl);
    void BannerLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    void History_Click(object sender, RoutedEventArgs e) => new HistoryWindow { Owner = this }.ShowDialog();

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        new SettingsWindow(this, _settings, _availableUpdate) { Owner = this }.ShowDialog();
    }
    // ====================================================================== encodeur

    /// <summary>Encodeur détecté sur ce PC portant ce nom, sinon null.</summary>
    EncoderInfo? FindEncoder(string name) => _hb?.Encoders.FirstOrDefault(x => x.Name == name);

    EncoderInfo? DefaultEncoder => FindEncoder("svt_av1_10bit") ?? _hb?.Encoders.FirstOrDefault();

    /// <summary>Encodeur des réglages ; sans HandBrake, ses caractéristiques déduites du nom (pour le nommage).</summary>
    EncoderInfo EncoderFor(EncodeSettings s) => FindEncoder(s.Encoder) ?? EncoderInfo.FromName(s.Encoder);

    async Task<string[]> PresetsAsync(EncoderInfo enc)
    {
        if (_hb is null) return [];
        try { return await HandBrake.GetPresetsAsync(_hb.Path, enc.Name); }
        catch { return []; }
    }

    static string? PreferredPreset(EncoderInfo enc, string[] presets) =>
        presets.Length == 0 ? null : enc.PreferredPresets.FirstOrDefault(presets.Contains) ?? presets[presets.Length / 2];

    /// <summary>Encodeur présent sur ce PC, preset connu, qualité dans les bornes (sinon les valeurs par défaut de l'encodeur).</summary>
    async Task<EncodeSettings> NormalizeAsync(EncodeSettings s)
    {
        if (_hb is null || (FindEncoder(s.Encoder) ?? DefaultEncoder) is not { } enc) return s;
        var presets = await PresetsAsync(enc);
        var same = enc.Name == s.Encoder;
        return s with
        {
            Encoder = enc.Name,
            Preset = same && s.Preset is not null && presets.Contains(s.Preset) ? s.Preset : PreferredPreset(enc, presets),
            Quality = same ? Math.Clamp(s.Quality, 0, enc.MaxQuality) : enc.DefaultQuality,
        };
    }

    // ====================================================================== section Encodage (réglages par fichier)

    /// <summary>Réglages affichés : ceux du fichier sélectionné, sinon ceux des prochains fichiers ajoutés.</summary>
    EncodeSettings PanelSettings => Selected?.Settings ?? _defaults;

    /// <summary>Affiche les réglages du fichier sélectionné (ou ceux par défaut) dans la section Encodage.</summary>
    async Task ShowPanelAsync()
    {
        if (!_ready) return;
        var seq = ++_panelSeq;
        var s = PanelSettings;
        UpdateParamsScope();
        _loading = true;
        try
        {
            CropBox.SelectedIndex = s.CropMode;
            ResolutionBox.SelectedIndex = s.MaxHeight switch { 1080 => 1, 720 => 2, _ => 0 };
            ChaptersChk.IsChecked = s.Chapters;
            if (ExtraBox.Text != s.ExtraArgs) ExtraBox.Text = s.ExtraArgs;
            if (FindEncoder(s.Encoder) is { } enc)
            {
                EncoderBox.SelectedItem = enc;
                var presets = await PresetsAsync(enc); // déjà en cache sauf la 1re fois
                if (seq != _panelSeq) return;          // un autre fichier a été sélectionné entre-temps
                if (!ReferenceEquals(PresetBox.ItemsSource, presets)) PresetBox.ItemsSource = presets;
                PresetBox.SelectedItem = s.Preset;
                PresetBox.IsEnabled = presets.Length > 0;
                QSlider.Maximum = enc.MaxQuality;
                QSlider.Value = Math.Clamp(s.Quality, 0, enc.MaxQuality);
                QLabel.Text = T("{0} (0–{1}) — lower = better quality", enc.QualityName, enc.MaxQuality);
                EncInfo.Text = EncoderDescription(enc, presets);
            }
        }
        finally
        {
            if (seq == _panelSeq) _loading = false;
        }
        UpdatePreview();
        UpdateTracksSummary();
    }

    static string EncoderDescription(EncoderInfo enc, string[] presets)
    {
        var info = $"{enc.Impl}";
        info += "   ·   " + (presets.Length > 0 ? T("presets {0} → {1} (from fastest to slowest / most efficient)", presets[0], presets[^1]) : T("no preset"));
        var hdr = enc.KeepsDynamicHdr switch
        {
            true => T("HDR10, HDR10+ and Dolby Vision kept"),
            null => T("HDR10 kept, Dolby Vision / HDR10+ not guaranteed"),
            _ when enc.IsMain && enc.Bits >= 10 => T("HDR10 kept, Dolby Vision / HDR10+ lost"),
            _ => enc.IsMain ? T("8-bit: HDR lost") : "",
        };
        return hdr.Length > 0 ? info + "   ·   " + hdr : info;
    }

    /// <summary>À qui s'appliquent les réglages affichés : fichier sélectionné, plusieurs fichiers, ou prochains ajouts.</summary>
    void UpdateParamsScope()
    {
        var n = QueueList.SelectedItems.Count;
        ParamsScopeRun.Text = "   ·   " + (n == 0 ? T("settings for the next files added") : n == 1 ? T("selected file only") : T("the {0} selected files", n));
        ApplyQueueBtn.IsEnabled = _queue.Count > (n == 0 ? 0 : 1);
    }

    /// <summary>
    /// Un réglage a été changé dans la section Encodage : il s'applique aux fichiers sélectionnés (seulement ce réglage,
    /// les autres réglages de chacun ne bougent pas) et aux prochains fichiers ajoutés.
    /// </summary>
    void Edit(Func<EncodeSettings, EncodeSettings> change, bool renames = false)
    {
        if (!_ready || _loading) return;
        _defaults = change(_defaults);
        foreach (var q in QueueList.SelectedItems.Cast<QueueItem>().ToList()) q.Settings = change(q.Settings);
        if (renames) AssignDestinations(); // encodeur, résolution, pistes : présents dans le nom au format Radarr
        UpdatePreview();
    }

    async void EncoderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading || EncoderBox.SelectedItem is not EncoderInfo enc || _hb is null) return;
        var seq = ++_encoderChangeSeq;
        var panel = _panelSeq;

        SetStatus(T("Reading the presets of {0}…", enc.Name));
        var presets = await PresetsAsync(enc);
        SetStatus(_idleStatus);
        if (seq != _encoderChangeSeq || panel != _panelSeq) return; // autre encodeur ou autre fichier choisi entre-temps

        var preset = PreferredPreset(enc, presets);
        Edit(s => s with { Encoder = enc.Name, Preset = preset, Quality = enc.DefaultQuality }, renames: true);
        await ShowPanelAsync();
    }

    void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PresetBox.SelectedItem is string p) Edit(s => s with { Preset = p });
    }

    void QSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var q = (int)QSlider.Value;
        Edit(s => s with { Quality = q });
    }

    void Crop_Changed(object sender, SelectionChangedEventArgs e)
    {
        var c = Math.Max(0, CropBox.SelectedIndex);
        Edit(s => s with { CropMode = c });
    }

    /// <summary>0 = résolution de la source ; 1080 ou 720 = réduction des vidéos plus grandes.</summary>
    int PanelMaxHeight => ResolutionBox.SelectedIndex switch { 1 => 1080, 2 => 720, _ => 0 };

    void Resolution_Changed(object sender, SelectionChangedEventArgs e)
    {
        var h = PanelMaxHeight;
        Edit(s => s with { MaxHeight = h }, renames: true); // « WEBDL-2160p » devient « WEBDL-1080p » dans les noms au format Radarr
    }

    void Chapters_Changed(object sender, RoutedEventArgs e)
    {
        var on = ChaptersChk.IsChecked == true;
        Edit(s => s with { Chapters = on });
    }

    void Extra_Changed(object sender, TextChangedEventArgs e)
    {
        var x = ExtraBox.Text;
        Edit(s => s with { ExtraArgs = x });
    }

    /// <summary>Copie les réglages vidéo affichés sur toute la file (les pistes restent choisies fichier par fichier).</summary>
    void ApplyToQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var model = PanelSettings;
        var targets = _queue.Where(q => q.Status != QueueStatus.Done).ToList();
        foreach (var q in targets) q.Settings = q.Settings.WithVideoOf(model);
        _defaults = _defaults.WithVideoOf(model);
        AssignDestinations();
        UpdatePreview();
        SetIdle(T("Encoding settings applied to {0} file(s)", targets.Count) + ".");
    }

    // ====================================================================== file d'attente

    QueueItem? Selected => QueueList.SelectedItem as QueueItem;

    async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (_busy) return;
        var list = paths.ToList();
        SetStatus(T("Looking for videos…"));
        var scan = await Task.Run(() => QueueScanner.Expand(list, History.SuccessfulOutputs()));
        var existing = new HashSet<string>(_queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);
        var added = scan.Files.Where(f => !existing.Contains(f)).Select(f => new QueueItem(f) { Settings = _defaults }).ToList();
        foreach (var a in added) _queue.Add(a);
        try
        {
            var first = list.FirstOrDefault();
            if (first is not null) _settings.SrcDir = Directory.Exists(first) ? Path.GetDirectoryName(first.TrimEnd('\\')) ?? first : Path.GetDirectoryName(first) ?? _settings.SrcDir;
        }
        catch { }
        AssignDestinations();
        UpdateQueueHeader();

        var msg = added.Count == 0 ? T("No new video found") : T("{0} file(s) added", added.Count);
        var already = scan.Files.Count - added.Count;
        if (already > 0) msg += ", " + T("{0} already in the queue", already);
        if (scan.SkippedSamples > 0) msg += ", " + T("{0} sample(s) skipped", scan.SkippedSamples);
        if (scan.SkippedOutputs > 0) msg += ", " + T("{0} already encoded file(s) skipped", scan.SkippedOutputs);
        if (added.Count == 0) { SetIdle(msg + "."); return; }

        QueueList.SelectedItem = added[0];
        QueueList.ScrollIntoView(added[0]);
        await AnalyzeItemsAsync(added, msg);
    }

    /// <summary>
    /// Destination par défaut, à côté de la source : nom court (« Titre.Année.AV1 ») ou format Radarr / Sonarr
    /// (⚙ Paramètres). Si deux fichiers de la file tombent sur le même nom, le suivant est numéroté « (2) ».
    /// </summary>
    void AssignDestinations()
    {
        if (!_ready || _hb is null) return;
        var autos = _queue.Where(q => q.DestAuto && q.Status is not (QueueStatus.Encoding or QueueStatus.Done)).ToList();
        foreach (var a in autos) a.DestPath = DestinationFor(a, a.Source);

        foreach (var g in _queue.GroupBy(q => q.DestPath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var n = 1;
            foreach (var c in g.Where(autos.Contains).Skip(g.Any(q => !autos.Contains(q)) ? 0 : 1))
                c.DestPath = Path.Combine(Path.GetDirectoryName(c.DestPath)!, $"{Path.GetFileNameWithoutExtension(c.DestPath)} ({++n}).mkv");
        }

        if (Selected is { DestAuto: true } s) ShowDestination(s);
    }

    string DestinationFor(QueueItem q, SourceInfo? info)
    {
        var enc = EncoderFor(q.Settings);
        var dir = Path.GetDirectoryName(q.SourcePath) ?? "";
        var baseName = Path.GetFileNameWithoutExtension(q.SourcePath);
        var name = _settings.NamingMode == "template"
            ? OutputNaming.FromTemplates(_settings.MovieTemplate, _settings.SeriesTemplate, _settings.AnimeTemplate, NamingFor(q, info))
            : OutputNaming.ShortName(baseName, enc.Tag);
        if (string.IsNullOrWhiteSpace(name)) name = OutputNaming.ShortName(baseName, enc.Tag);
        var p = Path.Combine(dir, name + ".mkv");
        return string.Equals(p, q.SourcePath, StringComparison.OrdinalIgnoreCase) ? Path.Combine(dir, name + ".reencode.mkv") : p;
    }

    NamingContext NamingFor(QueueItem q, SourceInfo? info) => new()
    {
        SourcePath = q.SourcePath, Source = info, Encoder = EncoderFor(q.Settings), AllAudio = q.Settings.AllAudio, AllSubs = q.Settings.AllSubs,
        Online = q.Online, MaxHeight = q.Settings.MaxHeight,
    };

    /// <summary>
    /// Recherche TVmaze facultative (⚙ Paramètres → Nommage) pour les épisodes : titre de l'épisode, année de la série,
    /// numéro absolu. Ne bloque jamais l'analyse : sans réseau, le nom est construit sans ces infos.
    /// </summary>
    async Task LookupOnlineAsync(QueueItem item, Action<string> status, CancellationToken ct)
    {
        if (!_settings.OnlineLookup || _settings.NamingMode != "template" || item.Online is not null) return;
        var rel = ReleaseName.Parse(Path.GetFileNameWithoutExtension(item.SourcePath), Path.GetFileName(Path.GetDirectoryName(item.SourcePath)));
        if (!rel.IsEpisode) return;
        status(T("looking up “{0}” on TVmaze…", rel.Title));
        try { item.Online = await TvMaze.FindAsync(rel.Title, rel.Year, ct, preferAnime: rel.AnimeStyle); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
    }

    // ---- utilisé par ⚙ Paramètres → Nommage

    internal EncoderInfo? CurrentEncoder => _hb is null ? null : EncoderFor(PanelSettings);

    /// <summary>Fichier analysé de la file servant d'exemple pour l'aperçu (film, série ou anime).</summary>
    internal QueueItem? NamingSample(NamingKind kind) =>
        new[] { Selected }.Concat(_queue).FirstOrDefault(q => q?.Source is not null && OutputNaming.KindOf(NamingFor(q, q.Source)) == kind);

    internal NamingContext NamingContextFor(QueueItem q) => NamingFor(q, q.Source);

    internal void OnNamingChanged()
    {
        AssignDestinations();
        UpdatePreview();
    }

    void ShowDestination(QueueItem? item)
    {
        _settingDst = true;
        DstBox.Text = item?.DestPath ?? "";
        _settingDst = false;
    }

    void UpdateQueueHeader()
    {
        QueueEmptyHint.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_queue.Count == 0) QueueCountRun.Text = "";
        else
        {
            var dur = _queue.Sum(q => q.Source?.Duration ?? 0);
            QueueCountRun.Text = "   ·   " + T("{0} file(s)", _queue.Count) + $"   ·   {Fmt.Size(_queue.Sum(q => q.Size))}" + (dur > 0 ? $"   ·   {Fmt.Dur(dur)}" : "");
        }
        var todo = _queue.Count(q => q.Status is not (QueueStatus.Done or QueueStatus.Skipped or QueueStatus.Error));
        EncodeBtn.Content = todo > 1 ? T("▶  Encode the queue ({0})", todo) : T("▶  Start encoding");
        if (_ready) UpdateParamsScope();
    }

    void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var it = Selected;
        ReportList.ItemsSource = it?.Report ?? _noReport;
        ReportTab.Header = "  " + (it is null ? T("Report") : T("Report: {0}", it.FileName)) + "  ";
        ShowDestination(it);
        ReportScroll.ScrollToTop();
        _ = ShowPanelAsync(); // réglages de ce fichier (met aussi à jour la commande et les pistes)
    }

    void QueueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // double-clic sur une ligne (pas sur l'en-tête / la barre de défilement) → choix des pistes
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(QueueList, d) is ListViewItem)
            ChooseTracks_Click(sender, e);
    }

    void QueueList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !_busy) Remove_Click(sender, e);
    }

    async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = T("Add videos"),
            Multiselect = true,
            Filter = T("Videos") + "|" + string.Join(';', QueueScanner.VideoExtensions.Select(x => "*" + x)) + "|" + T("All files") + "|*.*",
        };
        if (Directory.Exists(_settings.SrcDir)) dlg.InitialDirectory = _settings.SrcDir;
        if (dlg.ShowDialog(this) == true) await AddPathsAsync(dlg.FileNames);
    }

    async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = T("Series folder (subfolders included) — several folders allowed"),
            Multiselect = true,
        };
        if (Directory.Exists(_settings.SrcDir)) dlg.InitialDirectory = _settings.SrcDir;
        if (dlg.ShowDialog(this) == true) await AddPathsAsync(dlg.FolderNames);
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        foreach (var it in QueueList.SelectedItems.Cast<QueueItem>().ToList()) _queue.Remove(it);
        AssignDestinations();
        UpdateQueueHeader();
        UpdatePreview();
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _queue.Clear();
        UpdateQueueHeader();
        UpdatePreview();
        SetIdle(T("Queue cleared."));
    }

    // ====================================================================== commande

    EncodeOptions BuildOptions(QueueItem item)
    {
        var src = item.Source;
        var s = item.Settings;
        var keptSubs = src?.SubtitleTracks.Where(t => s.AllSubs || t.Selected).ToList() ?? [];
        return new EncodeOptions
        {
            Source = item.SourcePath,
            Destination = item.DestPath,
            Encoder = FindEncoder(s.Encoder),
            Preset = s.Preset,
            Quality = s.Quality,
            CropMode = s.CropMode,
            AllAudio = s.AllAudio,
            AllSubs = s.AllSubs,
            KeepDefaultSub = s.KeepDefaultSub,
            Chapters = s.Chapters,
            ExtraArgs = s.ExtraArgs,
            MaxHeight = s.MaxHeight,
            DropDolbyVision = src is { HasDolbyVision: true, KeepableDolbyVision: false },
            AudioTracks = src?.AudioTracks.Where(t => t.Selected).Select(t => t.Index).ToList(),
            SubtitleTracks = src?.SubtitleTracks.Where(t => t.Selected).Select(t => t.Index).ToList(),
            DefaultSubIndex = TrackSelection.DefaultSubPosition(keptSubs),
        };
    }

    void UpdatePreview()
    {
        if (!_ready) return;
        CmdBox.Text = Selected is { } it ? "HandBrakeCLI " + EncodeOptions.Display(BuildOptions(it).BuildArgs())
                    : _queue.Count == 0 ? T("(add a movie or a series folder)") : T("(select a file in the queue)");
    }

    void Estimate_Changed(object sender, RoutedEventArgs e) => MinGainBox.IsEnabled = EstimateChk.IsChecked == true;

    int MinGainPercent => int.TryParse(MinGainBox.Text.Trim().TrimEnd('%'), System.Globalization.NumberStyles.Integer, Fmt.Inv, out var v) ? Math.Clamp(v, 0, 95) : 15;

    void DstBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _settingDst || Selected is not { } it) return;
        var t = DstBox.Text.Trim().Trim('"');
        if (t.Length == 0)
        {
            // champ vidé : on revient au nom automatique
            it.DestAuto = true;
            AssignDestinations();
        }
        else
        {
            it.DestAuto = false;
            it.DestPath = t;
        }
        UpdatePreview();
    }

    // ====================================================================== état de l'interface

    void SetBusy(bool busy, bool cancellable = false)
    {
        _busy = busy;
        QueueToolbar.IsEnabled = !busy;
        DestRow.IsEnabled = !busy;
        ParamsCard.IsEnabled = !busy;
        AnalyzeBtn.IsEnabled = !busy;
        EncodeBtn.IsEnabled = !busy && _hb is not null;
        CancelBtn.IsEnabled = busy && cancellable;
        Cursor = busy && !cancellable ? Cursors.AppStarting : null;
        UpdateTracksSummary();
    }

    void SetStatus(string text) => StatusText.Text = text;

    void SetIdle(string text)
    {
        _idleStatus = text;
        SetStatus(text);
    }

    // ====================================================================== analyse

    AnalysisRequest BuildRequest(QueueItem item) => new()
    {
        SourcePath = item.SourcePath,
        DestPath = item.DestPath,
        Encoder = FindEncoder(item.Settings.Encoder),
        HandBrake = _hb,
        FfprobePath = _ffprobe,
        FfmpegPath = _ffmpeg,
        AllAudio = item.Settings.AllAudio,
        AllSubs = item.Settings.AllSubs,
        KeepDefaultSub = item.Settings.KeepDefaultSub,
        Chapters = item.Settings.Chapters,
        DeepCheck = DeepChk.IsChecked == true,
        Overwrite = OverwriteChk.IsChecked == true,
        MaxHeight = item.Settings.MaxHeight,
        SelectTracks = (audio, subs) => SelectTracksFor(item, audio, subs),
        // le nom au format Radarr dépend de l'analyse (langues, HDR…) : on le recalcule avant de vérifier la destination
        ResolveDestination = info =>
        {
            if (item.DestAuto) item.DestPath = DestinationFor(item, info);
            return item.DestPath;
        },
    };

    /// <summary>
    /// Sélection appliquée aux pistes d'un fichier qu'on (ré)analyse : celle déjà faite sur ce fichier,
    /// sinon la dernière faite à la main (épisode précédent), sinon le défaut de l'analyse.
    /// </summary>
    void SelectTracksFor(QueueItem item, IReadOnlyList<TrackInfo> audio, IReadOnlyList<TrackInfo> subs)
    {
        var prevAudio = item.Source is { } s ? TrackSelection.Capture(s.AudioTracks) : _audioTemplate;
        var prevSubs = item.Source is { } s2 ? TrackSelection.Capture(s2.SubtitleTracks) : _subTemplate;
        if (prevAudio is not null) TrackSelection.Apply(audio, prevAudio);
        if (prevSubs is not null) TrackSelection.Apply(subs, prevSubs);
    }

    /// <returns>false si l'analyse a été annulée</returns>
    async Task<bool> AnalyzeItemsAsync(IList<QueueItem> items, string? prefix = null)
    {
        if (items.Count == 0) return true;
        if (_busy) return false;
        _cts = new CancellationTokenSource();
        SetBusy(true, cancellable: true);
        Progress.Value = 0;
        QueueItem? cur = null;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                cur = items[i];
                cur.SetStatus(QueueStatus.Analyzing, T("Analyzing…"));
                cur.Report.Clear();
                cur.Progress = 0;
                cur.Result = "";
                var rep = new Reporter(cur.Report);
                var label = items.Count > 1 ? T("Analysis {0}/{1}", i + 1, items.Count) + $" · {cur.FileName}" : T("Analysis") + $" · {cur.FileName}";
                SetStatus(label);

                AnalysisResult res;
                try
                {
                    await LookupOnlineAsync(cur, s => SetStatus($"{label} — {s}"), _cts.Token);
                    res = await SourceAnalyzer.AnalyzeAsync(BuildRequest(cur), rep, s => SetStatus($"{label} — {s}"), _cts.Token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    rep.Error(T("Error during the analysis: {0}", ex.Message));
                    res = new AnalysisResult(rep.Errors, rep.Warnings, null, false);
                }
                cur.Source = res.Source;
                ApplyAnalysis(cur, res, rep);
                Progress.Value = 100.0 * (i + 1) / items.Count;
                if (cur == Selected) { UpdatePreview(); UpdateTracksSummary(); }
            }
            cur = null;
            AssignDestinations(); // gère les noms identiques entre fichiers analysés
            SetIdle((prefix is null ? "" : prefix + "   ·   ") + T("Analysis: {0}", Describe(items)));
            return true;
        }
        catch (OperationCanceledException)
        {
            if (cur is not null)
            {
                cur.SetStatus(QueueStatus.Pending, T("Analysis cancelled"));
                cur.Report.Add(new ReportItem(Level.Warn, T("Analysis cancelled")));
            }
            SetIdle(T("Analysis cancelled."));
            return false;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
            Progress.Value = 0;
            UpdateQueueHeader();
            UpdatePreview();
        }
    }

    static void ApplyAnalysis(QueueItem item, AnalysisResult res, Reporter rep)
    {
        rep.Head(T("Result"));
        if (res.Errors > 0)
        {
            rep.Error(T("{0} error(s), {1} warning(s): file skipped when encoding", res.Errors, res.Warnings));
            item.SetStatus(QueueStatus.Error, "✖ " + T("{0} error(s)", res.Errors));
        }
        else if (res.DestinationExists)
        {
            rep.Info(T("Already encoded: file skipped"));
            item.SetStatus(QueueStatus.Skipped, T("Already encoded"));
        }
        else if (res.Warnings > 0)
        {
            rep.Warn(T("{0} warning(s): encoding possible after confirmation", res.Warnings));
            item.SetStatus(QueueStatus.Warning, "⚠ " + T("{0} warning(s)", res.Warnings));
        }
        else
        {
            rep.Ok(T("All good, ready to encode"));
            item.SetStatus(QueueStatus.Ready, "✔ " + T("Ready"));
        }
    }

    static string Describe(IEnumerable<QueueItem> items)
    {
        var l = items.ToList();
        int Count(QueueStatus s) => l.Count(q => q.Status == s);
        int ready = Count(QueueStatus.Ready), warned = Count(QueueStatus.Warning), errors = Count(QueueStatus.Error), skipped = Count(QueueStatus.Skipped);
        var parts = new List<string>();
        if (ready > 0) parts.Add(T("{0} ready", ready));
        if (warned > 0) parts.Add(T("{0} with warning(s)", warned));
        if (errors > 0) parts.Add(T("{0} with errors", errors));
        if (skipped > 0) parts.Add(T("{0} already encoded", skipped));
        return parts.Count > 0 ? string.Join(", ", parts) + "." : T("nothing to report.");
    }

    // ====================================================================== encodage

    async Task StartQueueAsync()
    {
        if (_busy || _hb is null) return;
        var todo = _queue.Where(q => q.Status != QueueStatus.Done).ToList();
        if (todo.Count == 0)
        {
            MessageBox.Show(this, _queue.Count == 0 ? T("First add a movie, some files or a series folder.") : T("All the files in the queue are already encoded."),
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Analyse fraîche avec les réglages actuels (la vérification approfondie est mémorisée)
        if (!await AnalyzeItemsAsync(todo)) return;
        var run = todo.Where(q => q.IsRunnable).ToList();
        int errors = todo.Count(q => q.Status == QueueStatus.Error), skipped = todo.Count(q => q.Status == QueueStatus.Skipped);
        int warned = run.Count(q => q.Status == QueueStatus.Warning);
        if (run.Count == 0)
        {
            MessageBox.Show(this, T("Nothing to encode: {0} file(s) with errors, {1} already encoded.\nSee the report of each file.", errors, skipped),
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (run.Count > 1 || warned > 0 || errors > 0 || skipped > 0)
        {
            var sb = new StringBuilder(T("{0} file(s) to encode ({1}, {2} of video).", run.Count, Fmt.Size(run.Sum(q => q.Size)), Fmt.Dur(run.Sum(q => q.Source?.Duration ?? 0))) + "\n");
            if (warned > 0) sb.Append("\n⚠  " + T("{0} with warning(s): see their report", warned));
            if (errors > 0) sb.Append("\n✖  " + T("{0} with errors: skipped", errors));
            if (skipped > 0) sb.Append("\n•  " + T("{0} already encoded: skipped", skipped));
            foreach (var g in run.GroupBy(q => Path.GetPathRoot(q.DestPath) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                var free = Native.FreeSpace(Path.GetDirectoryName(g.First().DestPath) ?? g.Key);
                var need = g.Sum(q => q.Size) * 0.5;
                if (free >= 0 && free < need) sb.Append("\n⚠  " + T("Maybe not enough space on {0}: {1} free for ~{2} estimated", g.Key, Fmt.Size(free), Fmt.Size(need)));
            }
            sb.Append("\n\n" + T("Start encoding?"));
            if (MessageBox.Show(this, sb.ToString(), AppTitle, MessageBoxButton.YesNo, warned > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        SaveSettings();
        _cts = new CancellationTokenSource();
        _stopAfterCurrent = false;
        _encoding = true;
        SetBusy(true, cancellable: true);
        LogBox.Clear();
        Progress.Value = 0;
        Native.KeepAwake();
        _batchWatch.Restart();
        int done = 0, failed = 0, noGain = 0;
        long saved = 0;
        var cancelled = false;
        try
        {
            for (var i = 0; i < run.Count && !_stopAfterCurrent; i++)
            {
                var item = run[i];
                _current = item;
                _currentIndex = i;
                _currentTotal = run.Count;
                QueueList.SelectedItem = item;
                QueueList.ScrollIntoView(item);
                if (EstimateChk.IsChecked == true && !await PassesEstimateAsync(item, interactive: run.Count == 1, _cts.Token))
                {
                    if (_cts.IsCancellationRequested) { cancelled = true; break; }
                    noGain++;
                    continue;
                }
                var outcome = await EncodeItemAsync(item, _cts.Token);
                if (outcome == QueueStatus.Done)
                {
                    done++;
                    try { saved += item.Size - new FileInfo(item.DestPath).Length; } catch { }
                }
                else if (outcome == QueueStatus.Failed) failed++;
                else { cancelled = true; break; }
            }
        }
        finally
        {
            _timer.Stop();
            Native.AllowSleep();
            _batchWatch.Stop();
            _current = null;
            _cts.Dispose();
            _cts = null;
            _encoding = false;
            Title = AppTitle;
            SetBusy(false);
            UpdateQueueHeader();
        }

        var remaining = run.Count(q => q.IsRunnable || q.Status == QueueStatus.Cancelled);
        var elapsed = Fmt.Dur(_batchWatch.Elapsed.TotalSeconds);
        var msg = (cancelled ? T("Encoding cancelled after {0}", elapsed) : T("Finished in {0}", elapsed)) + T(": ") + T("{0} encoded", done);
        if (failed > 0) msg += ", " + T("{0} failed", failed);
        if (noGain > 0) msg += ", " + T("{0} skipped for lack of gain", noGain);
        if (remaining > 0) msg += ", " + T("{0} not processed", remaining);
        if (saved > 0) msg += "   ·   " + T("{0} saved", Fmt.Size(saved));
        SetIdle(msg + ".");
        Progress.Value = cancelled ? 0 : 100;
        Taskbar.ProgressState = failed > 0 ? TaskbarItemProgressState.Error : TaskbarItemProgressState.None;
        if (!cancelled) (failed > 0 ? System.Media.SystemSounds.Hand : System.Media.SystemSounds.Asterisk).Play();
    }

    /// <summary>
    /// Encode 3 extraits avec les réglages choisis pour prédire la taille finale. Si le gain prévu est sous le seuil,
    /// le fichier est ignoré (file d'attente) ou la question est posée (fichier seul).
    /// </summary>
    /// <returns>true pour encoder, false pour ignorer (ou annulation)</returns>
    async Task<bool> PassesEstimateAsync(QueueItem item, bool interactive, CancellationToken ct)
    {
        if (_hb is null || _ffprobe is null || item.Source is not { } src) return true;
        var opts = BuildOptions(item);
        item.SetStatus(QueueStatus.Encoding, T("Estimating…"));
        Taskbar.ProgressState = TaskbarItemProgressState.Indeterminate;
        GainEstimate? est;
        try
        {
            est = await GainEstimator.EstimateAsync(_hb.Path, _ffprobe, opts, src, s => SetStatus($"{ItemPrefix()}{s}"), ct);
        }
        catch (OperationCanceledException)
        {
            item.SetStatus(QueueStatus.Cancelled, T("Cancelled"));
            return false;
        }
        catch
        {
            est = null;
        }

        var rep = new Reporter(item.Report);
        rep.Head(T("Estimate before encoding"));
        if (est is null)
        {
            rep.Info(T("Estimate not possible (file too short or unreadable samples): encoding started without an estimate"));
            return true;
        }
        var min = MinGainPercent / 100.0;
        var text = T("Estimated size: {0} instead of {1} ({2:+0%;-0%})", Fmt.Size(est.PredictedSize), Fmt.Size(src.Size), -est.Gain) + "   ·   " +
                   T("video ×{0:N2} on {1} samples, in {2}", est.VideoRatio, est.Samples, Fmt.Dur(est.Elapsed.TotalSeconds));
        item.Result = $"≈ {-est.Gain:+0%;-0%}";
        if (est.Gain >= min)
        {
            rep.Ok(text);
            return true;
        }

        var advice = OutputNaming.OutputSize(src.Width, src.Height, 1080).Height < src.Height && item.Settings.MaxHeight == 0
            ? T("try “Resolution: 1080p max” (ideal for old movies in “fake 4K”) or a higher CRF value")
            : T("try a higher CRF value, or keep the source");
        rep.Warn(text + " — " + T("gain below the {0} % minimum", MinGainPercent));
        if (interactive)
        {
            var answer = MessageBox.Show(this,
                item.FileName + "\n\n" +
                T("Estimated size: {0} for a {1} source ({2:+0%;-0%}).\nThat is less than the {3} % minimum gain: the source is probably already highly compressed, or noisy.\n\nTip: {4}.\n\nEncode anyway?",
                  Fmt.Size(est.PredictedSize), Fmt.Size(src.Size), -est.Gain, MinGainPercent, advice),
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes) { rep.Info(T("Encoding started anyway, at your request")); return true; }
        }
        rep.Info(T("File skipped — {0}", advice));
        item.SetStatus(QueueStatus.Skipped, T("Skipped: gain ≈ {0:P0}", est.Gain));
        History.Append(new HistoryEntry
        {
            Date = DateTime.Now, Result = "skipped", SourcePath = item.SourcePath, OutputPath = item.DestPath, Encoder = opts.Encoder?.Name ?? "",
            Preset = opts.Preset ?? "", Quality = opts.Quality, SourceSize = src.Size, OutputSize = est.PredictedSize, Duration = src.Duration,
            EncodeSeconds = est.Elapsed.TotalSeconds, SourceSummary = src.Summary,
        });
        return false;
    }

    /// <returns>Done, Failed ou Cancelled</returns>
    async Task<QueueStatus> EncodeItemAsync(QueueItem item, CancellationToken ct)
    {
        var src = item.Source!;
        var opts = BuildOptions(item);
        var enc = opts.Encoder ?? EncoderFor(item.Settings);
        var dst = Path.GetFullPath(opts.Destination);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

        var tenBit = enc.Bits >= 10;
        var expect = new EncodeExpectation
        {
            Source = src, Destination = dst, Encoder = enc,
            Audio = opts.AllAudio ? src.AudioCount : opts.AudioTracks?.Count ?? Math.Min(1, src.AudioCount),
            Subtitles = opts.AllSubs ? src.SupportedSubtitleCount : src.SubtitleTracks.Count(t => t.Selected && t.Supported),
            Chapters = opts.Chapters ? src.ChapterCount : 0,
            Hdr = src.IsHdr && tenBit, DolbyVision = src.KeepableDolbyVision && tenBit, Hdr10Plus = src.HasHdr10Plus && tenBit,
        };

        var args = opts.BuildArgs();
        Directory.CreateDirectory(AppSettings.LogDir);
        var safeName = Regex.Replace(Path.GetFileNameWithoutExtension(dst), @"[^\w.\-]", "_");
        if (safeName.Length > 80) safeName = safeName[..80];
        item.LogPath = _lastLogPath = Path.Combine(AppSettings.LogDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeName}.log");
        _log = new StreamWriter(item.LogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        var cmdLine = $"\"{_hb!.Path}\" {EncodeOptions.Display(args)}";
        _log.WriteLine($"# {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _log.WriteLine($"# {cmdLine}");
        if (LogBox.Text.Length > 0) LogBox.AppendText(Environment.NewLine);
        LogBox.AppendText($"===== [{_currentIndex + 1}/{_currentTotal}] {item.FileName} ====={Environment.NewLine}{cmdLine}{Environment.NewLine}{Environment.NewLine}");

        _outQ.Clear();
        _errQ.Clear();
        item.SetStatus(QueueStatus.Encoding, T("Starting…"));
        _lastAverageFps = 0;
        item.Progress = 0;
        SetStatus(ItemPrefix() + T("starting HandBrake (scanning the source)…"));
        if (_currentIndex == 0) Taskbar.ProgressState = TaskbarItemProgressState.Indeterminate;
        _itemWatch.Restart();
        _timer.Start();

        int exitCode;
        try
        {
            exitCode = await ProcessRunner.RunStreamingAsync(_hb.Path, args, _outQ.Enqueue, _errQ.Enqueue, LowPrioChk.IsChecked == true, ct);
        }
        catch (Exception ex)
        {
            exitCode = -1;
            _errQ.Enqueue(T("Cannot start HandBrakeCLI: {0}", ex.Message));
        }
        finally
        {
            _timer.Stop();
            PumpEncoderOutput();
            _itemWatch.Stop();
            _log?.Dispose();
            _log = null;
        }

        var elapsed = Fmt.Dur(_itemWatch.Elapsed.TotalSeconds);
        var entry = new HistoryEntry
        {
            Date = DateTime.Now, SourcePath = item.SourcePath, OutputPath = dst, Encoder = enc.Name, Preset = opts.Preset ?? "",
            Quality = opts.Quality, SourceSize = item.Size, Duration = src.Duration, EncodeSeconds = _itemWatch.Elapsed.TotalSeconds,
            // HandBrake n'annonce sa vitesse moyenne qu'après quelques secondes : sinon images ÷ temps
            AverageFps = _lastAverageFps > 0 ? _lastAverageFps
                       : _itemWatch.Elapsed.TotalSeconds > 0 ? src.Duration * src.Fps / _itemWatch.Elapsed.TotalSeconds : 0,
            SourceSummary = src.Summary, AudioTracks = expect.Audio, SubtitleTracks = expect.Subtitles,
            LogPath = item.LogPath,
        };

        if (ct.IsCancellationRequested)
        {
            item.SetStatus(QueueStatus.Cancelled, T("Cancelled"));
            item.Progress = 0;
            entry.Result = "cancelled";
            History.Append(entry);
            if (File.Exists(dst) &&
                MessageBox.Show(this, T("Encoding cancelled.\n\nDelete the partial file?\n{0}\n\n(if kept, it will be considered “already encoded”)", dst),
                    AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                try { File.Delete(dst); } catch { }
            }
            return QueueStatus.Cancelled;
        }

        var rep = new Reporter(item.Report);
        if (exitCode != 0)
        {
            rep.Head(T("Encoding"));
            rep.Error(T("HandBrake failed (code {0}) after {1} — see the “HandBrake log” tab", exitCode, elapsed));
            // un fichier partiel serait pris pour « déjà encodé » au prochain passage
            try { if (File.Exists(dst)) { File.Delete(dst); rep.Info(T("Partial file deleted")); } } catch { }
            item.SetStatus(QueueStatus.Failed, "✖ " + T("Failed (code {0})", exitCode));
            item.Progress = 0;
            entry.Result = "failed";
            History.Append(entry);
            OnItemFinished(item, entry, rep);
            return QueueStatus.Failed;
        }

        item.Progress = 100;
        item.SetStatus(QueueStatus.Encoding, T("Checking…"));
        SetStatus(ItemPrefix() + T("checking the encoded file…"));
        entry.OutputHdr = await OutputVerifier.VerifyAsync(expect, _ffprobe, item.LogPath, rep);
        try
        {
            entry.OutputSize = new FileInfo(dst).Length;
            item.Result = $"{entry.OutputSize / (double)item.Size - 1:+0%;-0%} · {Fmt.Size(entry.OutputSize)}";
        }
        catch { }
        entry.Warnings = rep.Warnings;

        if (rep.Errors > 0)
        {
            rep.Warn(T("The output file seems incorrect: delete it or check “Overwrite” to redo it"));
            item.SetStatus(QueueStatus.Failed, "⚠ " + T("Suspicious output"));
            entry.Result = "suspect";
            History.Append(entry);
            OnItemFinished(item, entry, rep);
            return QueueStatus.Failed;
        }
        item.SetStatus(QueueStatus.Done, "✔ " + (rep.Warnings > 0 ? T("Done") + $" (⚠ {rep.Warnings})" : T("Done in {0}", elapsed)));
        entry.Result = rep.Warnings > 0 ? "warning" : "ok";
        History.Append(entry);
        OnItemFinished(item, entry, rep);
        return QueueStatus.Done;
    }

    // ====================================================================== notifications

    /// <summary>
    /// Fichier terminé (réussi ou non) : notification envoyée en arrière-plan, sans jamais bloquer ni faire échouer
    /// l'encodage ; les envois se suivent dans l'ordre. Un échec est signalé dans le rapport du fichier.
    /// </summary>
    void OnItemFinished(QueueItem item, HistoryEntry entry, Reporter rep)
    {
        if (!EncodeNotifier.AnyEnabled(_settings)) return;
        var n = EncodeNotifier.FileFinished(entry, item.Settings.Summary);
        var previous = _notifyTail;
        _notifyTail = SendAfterAsync();

        async Task SendAfterAsync()
        {
            await previous;
            var errors = await EncodeNotifier.SendAsync(_settings, n);
            foreach (var err in errors) rep.Warn(T("Notification not sent — {0}", err));
        }
    }
    string ItemPrefix() =>
        (_currentTotal > 1 ? T("File {0}/{1}", _currentIndex + 1, _currentTotal) + " · " : "") + (_stopAfterCurrent ? T("(stopping after this file)") + " · " : "");

    /// <summary>Vide les files de sortie de HandBrake : progression → barres, le reste → journal.</summary>
    void PumpEncoderOutput()
    {
        string? last = null;
        var sb = new StringBuilder();
        while (_outQ.TryDequeue(out var line))
        {
            if (line.TrimStart().StartsWith("Encoding: task")) last = line;
            else if (line.Contains("Muxing"))
            {
                SetStatus(ItemPrefix() + T("finalizing the file (muxing)…"));
                _current?.SetStatus(QueueStatus.Encoding, T("Finalizing…"));
            }
            else if (line.Trim().Length > 0) { sb.AppendLine(line); _log?.WriteLine(line); }
        }
        while (_errQ.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            _log?.WriteLine(line);
        }
        if (sb.Length > 0)
        {
            LogBox.AppendText(sb.ToString());
            LogBox.ScrollToEnd();
        }
        if (last is null || _current is null || ProgressRe.Match(last) is not { Success: true } m) return;

        var pct = Math.Clamp(double.Parse(m.Groups[3].Value, Fmt.Inv), 0, 100);
        var overall = (_currentIndex + pct / 100) / Math.Max(1, _currentTotal);
        _current.Progress = pct;
        _current.SetStatus(QueueStatus.Encoding, T("Encoding {0:N0} %", pct));
        Progress.Value = overall * 100;
        Taskbar.ProgressState = TaskbarItemProgressState.Normal;
        Taskbar.ProgressValue = overall;

        var text = $"{ItemPrefix()}{pct:N1} %";
        if (int.Parse(m.Groups[2].Value) > 1) text += " " + T("(pass {0}/{1})", m.Groups[1].Value, m.Groups[2].Value);
        if (m.Groups[5].Success) _lastAverageFps = double.Parse(m.Groups[5].Value, Fmt.Inv);
        if (m.Groups[4].Success)
            text += "   ·   " + T("{0} fps (avg {1})", m.Groups[4].Value, m.Groups[5].Value) + "   ·   " +
                    T("{0} left", $"{m.Groups[6].Value}h{m.Groups[7].Value}m{m.Groups[8].Value}s");
        text += "   ·   " + T("{0} elapsed", Fmt.Dur(_itemWatch.Elapsed.TotalSeconds));
        if (_currentTotal > 1) text += "   ·   " + T("queue: {0:P0}", overall);
        SetStatus(text);
        Title = _currentTotal > 1 ? $"[{_currentIndex + 1}/{_currentTotal}] {pct:N0} % — {AppTitle}" : $"{pct:N0} % — {AppTitle}";
    }

    // ====================================================================== pistes

    /// <summary>Fichier dont on montre / choisit les pistes : la sélection, sinon le 1er fichier analysé.</summary>
    QueueItem? TracksItem => Selected?.Source is not null ? Selected : _queue.FirstOrDefault(q => q.Source is not null);

    /// <summary>Résumé des pistes gardées, dans la section Encodage.</summary>
    void UpdateTracksSummary()
    {
        if (!_ready) return;
        var item = TracksItem;
        var src = item?.Source;
        var s = item?.Settings ?? _defaults;
        AudioSummaryRun.Text = Summarize(src?.AudioTracks, s.AllAudio, true);
        SubsSummaryRun.Text = Summarize(src?.SubtitleTracks, s.AllSubs, false);
        ChooseTracksBtn.IsEnabled = !_busy && src is not null;
    }

    static string Summarize(IReadOnlyList<TrackInfo>? tracks, bool all, bool audio)
    {
        if (tracks is null) return all ? T("all tracks") : audio ? T("1st track") : T("none kept");
        if (tracks.Count == 0) return T("no tracks");
        if (all) return T("all ({0})", tracks.Count) + "   " + Langs(tracks);
        var kept = tracks.Where(t => t.Selected).ToList();
        if (kept.Count == 0) return audio ? T("none — no sound!") : T("none kept");
        return T("{0} out of {1}", kept.Count, tracks.Count) + "   " + Langs(kept);
    }

    static string Langs(IReadOnlyCollection<TrackInfo> tracks)
    {
        var s = string.Join(" · ", tracks.GroupBy(t => Lang.Badge(t.Language)).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key));
        var forced = tracks.Count(t => t.IsForced);
        return forced > 0 ? s + "  " + T("(including {0} forced)", forced) : s;
    }

    void ChooseTracks_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (TracksItem is not { Source: { } src } item)
        {
            SetIdle(T("First add a file: its tracks are read during the analysis."));
            return;
        }
        var others = TrackTargets(item).ToList();
        // épisodes d'une même série : même organisation des pistes, on propose d'office de reporter le choix ;
        // films différents : chacun garde ses pistes, sauf si l'utilisateur coche la case
        var series = SeriesKey(item);
        var sameSeries = series is not null && others.All(q => SeriesKey(q) == series);
        var cur = item.Settings;
        var dlg = new TrackPickerWindow(item, cur.AllAudio, cur.AllSubs, cur.KeepDefaultSub, others.Count, sameSeries) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        EncodeSettings Picked(EncodeSettings s) => s with { AllAudio = dlg.AllAudio, AllSubs = dlg.AllSubs, KeepDefaultSub = dlg.KeepDefaultSub };
        item.Settings = Picked(item.Settings);
        // modèle repris par les fichiers ajoutés ensuite (épisodes suivants)
        _defaults = Picked(_defaults);
        _audioTemplate = TrackSelection.Capture(src.AudioTracks);
        _subTemplate = TrackSelection.Capture(src.SubtitleTracks);

        var msg = T("Tracks updated for {0}", item.FileName);
        if (dlg.ApplyToAll)
        {
            foreach (var q in others) q.Settings = Picked(q.Settings);
            var (applied, byPosition) = ApplyTracksToQueue(item);
            msg = T("Tracks applied to {0} file(s)", applied + 1) +
                  (byPosition > 0 ? " — " + T("{0} by position (tracks differ from the model: check them)", byPosition) : "");
        }
        SetIdle(msg + ".");
        AssignDestinations(); // les langues gardées font partie du nom au format Radarr
        UpdatePreview();
        UpdateTracksSummary();
        SaveSettings();
    }

    /// <summary>Autres fichiers analysés de la file sur lesquels on peut reporter un choix de pistes.</summary>
    IEnumerable<QueueItem> TrackTargets(QueueItem model) =>
        _queue.Where(q => q != model && q.Source is not null && q.Status is not (QueueStatus.Done or QueueStatus.Encoding));

    /// <summary>Titre de la série pour un épisode, null pour un film.</summary>
    static string? SeriesKey(QueueItem q)
    {
        var rel = ReleaseName.Parse(Path.GetFileNameWithoutExtension(q.SourcePath), Path.GetFileName(Path.GetDirectoryName(q.SourcePath)));
        return rel.IsEpisode ? rel.Title.ToLowerInvariant() : null;
    }

    /// <summary>Reporte la sélection de <paramref name="model"/> sur les autres fichiers de la file.</summary>
    (int Applied, int ByPosition) ApplyTracksToQueue(QueueItem model)
    {
        var audio = TrackSelection.Capture(model.Source!.AudioTracks);
        var subs = TrackSelection.Capture(model.Source.SubtitleTracks);
        int applied = 0, byPosition = 0;
        foreach (var q in TrackTargets(model))
        {
            var okA = TrackSelection.Apply(q.Source!.AudioTracks, audio);
            var okS = TrackSelection.Apply(q.Source.SubtitleTracks, subs);
            applied++;
            if ((!okA && q.Source.AudioTracks.Count > 0) || (!okS && q.Source.SubtitleTracks.Count > 0)) byPosition++;
        }
        return (applied, byPosition);
    }

    // ====================================================================== boutons

    async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        var items = _queue.Where(q => q.Status is not (QueueStatus.Done or QueueStatus.Encoding)).ToList();
        if (items.Count == 0) { SetIdle(_queue.Count == 0 ? T("First add a movie or a series folder.") : T("Nothing to analyze.")); return; }
        await AnalyzeItemsAsync(items);
    }

    async void Encode_Click(object sender, RoutedEventArgs e) => await StartQueueAsync();

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is null) return;
        if (_encoding)
        {
            var remaining = _currentTotal - _currentIndex - 1;
            if (remaining > 0 && !_stopAfterCurrent)
            {
                var r = MessageBox.Show(this,
                    T("Stop encoding?\n\nYes: stop now (the current file is interrupted)\nNo: finish the current file, then stop ({0} remaining file(s) not encoded)\nCancel: continue", remaining),
                    AppTitle, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.No) { _stopAfterCurrent = true; SetStatus(ItemPrefix() + T("encoding will stop after this file.")); }
                if (r != MessageBoxResult.Yes) return;
            }
            else if (MessageBox.Show(this, T("Stop the current encode?"), AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }
        _cts?.Cancel();
    }

    void BrowseDst_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } it) return;
        var dlg = new SaveFileDialog
        {
            Title = T("Destination file"),
            Filter = "Matroska (*.mkv)|*.mkv",
            DefaultExt = "mkv",
            OverwritePrompt = false,
        };
        try
        {
            var d = Path.GetDirectoryName(it.DestPath);
            if (Directory.Exists(d)) dlg.InitialDirectory = d;
            dlg.FileName = Path.GetFileName(it.DestPath);
        }
        catch { }
        if (dlg.ShowDialog(this) == true) DstBox.Text = dlg.FileName;
    }

    void CopyCmd_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(CmdBox.Text);
        SetStatus(T("Command copied to the clipboard."));
    }

    void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } it) return;
        Clipboard.SetText((it.FileName + Environment.NewLine + string.Join(Environment.NewLine, it.Report.Select(r => r.ToString()))).Trim());
        SetStatus(T("Report copied to the clipboard."));
    }

    void OpenOut_Click(object sender, RoutedEventArgs e)
    {
        var dst = Selected?.DestPath ?? _queue.FirstOrDefault()?.DestPath;
        if (!string.IsNullOrEmpty(dst) && !Shell.Reveal(dst))
            MessageBox.Show(this, T("The output folder does not exist yet."), AppTitle);
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var log = Selected?.LogPath ?? _lastLogPath;
        if (AppSettings.IsLogFile(log)) Shell.OpenLog(log!);
        else Shell.OpenFolder(AppSettings.LogDir);
    }

    // ====================================================================== glisser-déposer

    void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !_busy ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_busy || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        await AddPathsAsync(paths);
    }

    // ====================================================================== fermeture

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_encoding)
        {
            if (MessageBox.Show(this, T("An encode is in progress. Stop it and quit?"), AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            Native.AllowSleep();
        }
        _cts?.Cancel(); // tue HandBrake / ffmpeg en cours
        SaveSettings();
    }

    void SaveSettings()
    {
        // réglages des prochains fichiers ajoutés (les derniers choisis)
        var d = _defaults;
        _settings.Encoder = d.Encoder;
        if (d.Preset is not null) _settings.Preset = d.Preset;
        _settings.Quality = d.Quality;
        _settings.CropMode = d.CropMode;
        _settings.AllAudio = d.AllAudio;
        _settings.AllSubs = d.AllSubs;
        _settings.KeepDefaultSub = d.KeepDefaultSub;
        _settings.Chapters = d.Chapters;
        _settings.MaxHeight = d.MaxHeight;
        _settings.ExtraArgs = d.ExtraArgs;
        // options communes à la file
        _settings.DeepCheck = DeepChk.IsChecked == true;
        _settings.LowPriority = LowPrioChk.IsChecked == true;
        _settings.Overwrite = OverwriteChk.IsChecked == true;
        _settings.EstimateGain = EstimateChk.IsChecked == true;
        _settings.MinGainPercent = MinGainPercent;
        _settings.Save();
    }
}
