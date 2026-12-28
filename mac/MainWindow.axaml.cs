using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AV1Encod.Services;

namespace AV1Encod;

/// <summary>
/// Fenêtre principale de la version macOS. Le déroulé (file, analyse, encodage…) est dans Core/MainController.cs,
/// commun avec Windows : cette classe affiche l'état et transmet les actions.
/// </summary>
public partial class MainWindow : Window, IMainView
{
    const string AppTitle = MainController.AppTitle;
    /// <summary>Taille maximale du journal affiché (le fichier .log, lui, est complet).</summary>
    const int MaxLogChars = 400_000;

    readonly MainController _c;
    readonly System.Collections.ObjectModel.ObservableCollection<ReportItem> _noReport = [];
    readonly List<string> _pendingPaths = [];
    readonly StringBuilder _logText = new();
    bool _ready, _started, _settingDst, _closeConfirmed, _dialogOpen;
    /// <summary>true pendant que la section Encodage affiche les réglages d'un fichier : ses changements ne sont pas des modifications.</summary>
    bool _loading;
    int _encoderChangeSeq, _panelSeq;

    public MainWindow() : this([]) { }

    public MainWindow(string[] initialPaths)
    {
        InitializeComponent();
        _c = new MainController(this, AppSettings.Load());
        _pendingPaths.AddRange(initialPaths);
        QueueList.ItemsSource = _c.Queue;
        ReportList.ItemsSource = _noReport;

        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);
        Opened += Window_Opened;
        Closing += Window_Closing;
        RootGrid.LayoutUpdated += (_, _) => FitContent();

        var s = _c.Settings;
        DeepChk.IsChecked = s.DeepCheck;
        LowPrioChk.IsChecked = s.LowPriority;
        OverwriteChk.IsChecked = s.Overwrite;
        EstimateChk.IsChecked = s.EstimateGain;
        MinGainBox.Text = s.MinGainPercent.ToString(Fmt.Inv);
        MinGainBox.IsEnabled = s.EstimateGain;
        _ready = true;
        UpdateQueueHeader();
        _ = ShowPanelAsync();
    }

    internal MainController Controller => _c;

    // ====================================================================== IMainView : options communes à la file, sélection

    public bool DeepCheck => DeepChk.IsChecked == true;
    public bool LowPriority => LowPrioChk.IsChecked == true;
    public bool Overwrite => OverwriteChk.IsChecked == true;
    public bool EstimateGain => EstimateChk.IsChecked == true;
    public int MinGainPercent =>
        int.TryParse((MinGainBox.Text ?? "").Trim().TrimEnd('%'), System.Globalization.NumberStyles.Integer, Fmt.Inv, out var v) ? Math.Clamp(v, 0, 95) : 15;

    public QueueItem? Selected => QueueList.SelectedItem as QueueItem;
    public IReadOnlyList<QueueItem> SelectedItems => QueueList.SelectedItems.Cast<QueueItem>().ToList();

    public void Select(QueueItem item)
    {
        QueueList.SelectedItem = item;
        QueueList.ScrollIntoView(item, null);
    }

    // ====================================================================== IMainView : affichage

    public void ShowDestination(QueueItem? item)
    {
        _settingDst = true;
        DstBox.Text = item?.DestPath ?? "";
        _settingDst = false;
    }

    public void SetStatus(string text) => StatusText.Text = text;

    public void UpdateBusyState()
    {
        var busy = _c.Busy;
        QueueToolbar.IsEnabled = !busy;
        DestRow.IsEnabled = !busy;
        ParamsCard.IsEnabled = !busy;
        AnalyzeBtn.IsEnabled = !busy;
        EncodeBtn.IsEnabled = !busy && _c.HandBrakeCli is not null;
        CancelBtn.IsEnabled = _c.Cancellable;
        Cursor = busy && !_c.Cancellable ? new Cursor(StandardCursorType.AppStarting) : Cursor.Default;
        UpdateTracksSummary();
    }

    public void SetProgress(double percent) => Progress.Value = percent;
    public void SetProgressIndeterminate(bool on) => Progress.IsIndeterminate = on;
    public void SetTaskbar(TaskbarProgress state, double value = 0) { } // le titre de la fenêtre montre déjà le pourcentage
    public void SetTitle(string title) => Title = title;

    public void UpdateQueueHeader()
    {
        QueueEmptyHint.IsVisible = _c.Queue.Count == 0;
        QueueCountText.Text = _c.QueueSummary();
        EncodeBtn.Content = _c.EncodeButtonLabel();
        UpdateParamsScope();
    }

    public void UpdatePreview()
    {
        if (_ready) CmdBox.Text = _c.CommandPreview();
    }

    public void UpdateTracksSummary()
    {
        if (!_ready) return;
        var (audio, subs) = _c.TracksSummary();
        AudioSummaryText.Text = audio;
        SubsSummaryText.Text = subs;
        ChooseTracksBtn.IsEnabled = !_c.Busy && _c.TracksItem is not null;
    }

    public void ClearLog()
    {
        _logText.Clear();
        LogBox.Text = "";
    }

    /// <summary>Ajoute au journal affiché, en ne gardant que la fin s'il devient très long.</summary>
    public void AppendLog(string text)
    {
        _logText.Append(text);
        if (_logText.Length > MaxLogChars) _logText.Remove(0, _logText.Length - MaxLogChars * 3 / 4);
        LogBox.Text = _logText.ToString();
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    public Task<Answer> AskAsync(string text, AskButtons buttons = AskButtons.Ok, AskIcon icon = AskIcon.None) =>
        Dialog.ShowAsync(this, text, AppTitle, buttons, icon);

    public void PlayFinishedSound(bool failed) => Sounds.Play(failed ? "Basso" : "Glass");

    // ====================================================================== démarrage

    async void Window_Opened(object? sender, EventArgs e)
    {
        FitToScreen();
        Updater.CleanupPreviousVersion();
        await ReloadToolsAsync();
        await _c.OfferToolInstallAsync();
        if (_c.Settings.CheckUpdatesAtStartup is null)
        {
            _c.Settings.CheckUpdatesAtStartup = await AskAsync(
                T("Should AV1 Encod check for a new version at every startup?\n\nIt simply queries the project’s releases page on GitHub; no personal data is sent. You can change this at any time in ⚙ Settings → Updates."),
                AskButtons.YesNo, AskIcon.Question) == Answer.Yes;
            _c.Settings.Save();
        }
        if (_c.Settings.CheckUpdatesAtStartup == true) _ = CheckForUpdateAsync();
        _started = true;
        await AddPendingPathsAsync();
    }

    /// <summary>Hauteur minimale du rapport / journal en bas de la fenêtre.</summary>
    const double MinReportHeight = 180;

    /// <summary>
    /// Le contenu est dans un ScrollViewer : sa hauteur est celle de la fenêtre (le rapport prend la place restante),
    /// sauf si la fenêtre est trop petite pour les cartes + un rapport minimal, auquel cas la page défile.
    /// </summary>
    void FitContent()
    {
        var viewport = RootScroll.Bounds.Height;
        if (viewport <= 0) return;
        var needed = RootGrid.Margin.Top + RootGrid.Margin.Bottom + MinReportHeight
                     + RootGrid.Children.Where(c => Grid.GetRow(c) < 5).Sum(c => c.DesiredSize.Height);
        var height = Math.Max(viewport, needed) - RootGrid.Margin.Top - RootGrid.Margin.Bottom;
        if (double.IsNaN(RootGrid.Height) || Math.Abs(RootGrid.Height - height) > 0.5) RootGrid.Height = height;
    }

    /// <summary>La fenêtre (1180 × 960) ne doit pas dépasser l'écran d'un MacBook.</summary>
    void FitToScreen()
    {
        try
        {
            if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return;
            var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
            if (Height > area.Height - 20) Height = Math.Max(MinHeight, area.Height - 20);
            if (Width > area.Width - 20) Width = Math.Max(MinWidth, area.Width - 20);
            Position = new PixelPoint(
                screen.WorkingArea.X + (int)((area.Width - Width) / 2 * screen.Scaling),
                screen.WorkingArea.Y + (int)Math.Max(0, (area.Height - Height) / 2 * screen.Scaling));
        }
        catch { }
    }

    /// <summary>
    /// Fichiers déposés sur l'icône du Dock ou ouverts depuis le Finder (« Ouvrir avec ») : mis de côté pendant le
    /// démarrage ou une analyse / un encodage, ajoutés dès que possible.
    /// </summary>
    internal async void OpenPaths(string[] paths)
    {
        Activate();
        _pendingPaths.AddRange(paths);
        await AddPendingPathsAsync();
    }

    async Task AddPendingPathsAsync()
    {
        if (!_started || _c.Busy || _pendingPaths.Count == 0) return;
        var paths = _pendingPaths.ToArray();
        _pendingPaths.Clear();
        await _c.AddPathsAsync(paths);
        await AddPendingPathsAsync(); // déposés pendant l'analyse
    }

    public async Task ReloadToolsAsync()
    {
        var r = await _c.DetectToolsAsync();
        if (r.ToolsLine is not null) ToolsText.Text = r.ToolsLine;
        if (_c.HandBrakeCli is { } hb)
        {
            _loading = true;
            EncoderBox.ItemsSource = hb.Encoders;
            _loading = false;
            await ShowPanelAsync();
        }
        UpdateBusyState();
        // version Intel sur un Mac Apple Silicon : Rosetta disparaîtra des futures versions de macOS
        _c.SetIdle(Updater.RunningUnderRosetta
            ? r.Summary + "   ·   ⚠ " + T("Intel version running on Apple Silicon: install the Apple Silicon version (AV1Encod-mac-arm64.dmg).")
            : r.Summary);
    }

    // ====================================================================== mises à jour

    async Task CheckForUpdateAsync()
    {
        if (await _c.CheckForUpdateAsync() is not { } r) return;
        BannerText.Text = T("A new version of AV1 Encod is available: {0}  (you have {1}).", r.Version, Updater.CurrentVersion);
        BannerUpdateBtn.Content = r.Download is not null ? T("Update") : T("Download");
        UpdateBanner.IsVisible = true;
    }

    /// <summary>
    /// Mise à jour : l'image disque de la version est téléchargée, vérifiée, et l'appli remplacée puis relancée.
    /// Sinon (pas d'image pour ce Mac, dossier protégé…) : page de téléchargement.
    /// </summary>
    internal async Task ApplyUpdateAsync(ReleaseInfo r, IProgress<double> progress)
    {
        if (r.Download is null)
        {
            OpenReleasePage(r);
            return;
        }
        await _c.ApplyUpdateAsync(r, progress);
        _closeConfirmed = true;
        Close();
    }

    internal static void OpenReleasePage(ReleaseInfo? r) => Shell.OpenUrl(r?.PageUrl ?? Updater.ReleasesUrl);

    async void BannerUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_c.AvailableUpdate is not { } r) return;
        BannerUpdateBtn.IsEnabled = false;
        try
        {
            await ApplyUpdateAsync(r, new Progress<double>(p => BannerText.Text = T("Downloading version {0}…", r.Version) + $" {p:P0}"));
        }
        catch (Exception ex)
        {
            BannerText.Text = T("The update failed: {0}", ex.Message);
        }
        finally { BannerUpdateBtn.IsEnabled = true; }
    }

    void BannerLater_Click(object? sender, RoutedEventArgs e) => UpdateBanner.IsVisible = false;

    /// <summary>Relance l'application (changement de langue) ; reporté au prochain démarrage pendant une analyse ou un encodage.</summary>
    internal async void Restart()
    {
        if (_c.Busy)
        {
            await AskAsync(T("The new language will be used at the next start (an analysis or an encode is in progress)."));
            return;
        }
        _c.SaveSettings();
        try
        {
            // dans un paquet .app : « open -n » relance l'appli comme le Finder (Dock, menus) ; sinon l'exécutable
            var exe = Environment.ProcessPath;
            var i = exe?.IndexOf(".app/Contents/MacOS/", StringComparison.Ordinal) ?? -1;
            ProcessStartInfo? psi = null;
            if (i > 0)
            {
                psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(exe![..(i + 4)]);
            }
            else if (exe is not null) psi = new ProcessStartInfo(exe);
            if (psi is not null) Process.Start(psi)?.Dispose();
        }
        catch { }
        _closeConfirmed = true;
        Close();
    }

    void History_Click(object? sender, RoutedEventArgs e) => ShowHistory();
    void Settings_Click(object? sender, RoutedEventArgs e) => ShowSettings();

    internal async void ShowHistory()
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try { await new HistoryWindow().ShowDialog(this); }
        finally { _dialogOpen = false; }
    }

    internal async void ShowSettings()
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try { await new SettingsWindow(this).ShowDialog(this); }
        finally { _dialogOpen = false; }
    }

    // ====================================================================== section Encodage (réglages par fichier)

    /// <summary>Affiche les réglages du fichier sélectionné (ou ceux des prochains ajouts) dans la section Encodage.</summary>
    async Task ShowPanelAsync()
    {
        if (!_ready) return;
        var seq = ++_panelSeq;
        var s = _c.PanelSettings;
        UpdateParamsScope();
        _loading = true;
        try
        {
            CropBox.SelectedIndex = s.CropMode;
            ResolutionBox.SelectedIndex = s.MaxHeight switch { 1080 => 1, 720 => 2, _ => 0 };
            ChaptersChk.IsChecked = s.Chapters;
            if (ExtraBox.Text != s.ExtraArgs) ExtraBox.Text = s.ExtraArgs;
            if (_c.FindEncoder(s.Encoder) is { } enc)
            {
                EncoderBox.SelectedItem = enc;
                var presets = await _c.PresetsAsync(enc); // déjà en cache sauf la 1re fois
                if (seq != _panelSeq) return;             // un autre fichier a été sélectionné entre-temps
                if (!ReferenceEquals(PresetBox.ItemsSource, presets)) PresetBox.ItemsSource = presets;
                PresetBox.SelectedItem = s.Preset;
                PresetBox.IsEnabled = presets.Length > 0;
                QSlider.Maximum = enc.MaxQuality;
                QSlider.Value = Math.Clamp(s.Quality, 0, enc.MaxQuality);
                QLabel.Text = MainController.QualityLabel(enc);
                EncInfo.Text = MainController.EncoderDescription(enc, presets);
            }
        }
        finally
        {
            if (seq == _panelSeq) _loading = false;
        }
        UpdatePreview();
        UpdateTracksSummary();
    }

    /// <summary>À qui s'appliquent les réglages affichés : fichier sélectionné, plusieurs fichiers, ou prochains ajouts.</summary>
    void UpdateParamsScope()
    {
        if (!_ready) return;
        ParamsScopeText.Text = _c.ParamsScope();
        ApplyQueueBtn.IsEnabled = _c.CanApplyToQueue;
    }

    void Edit(Func<EncodeSettings, EncodeSettings> change, bool renames = false)
    {
        if (_ready && !_loading) _c.Edit(change, renames);
    }

    async void EncoderBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading || EncoderBox.SelectedItem is not EncoderInfo enc || _c.HandBrakeCli is null) return;
        var seq = ++_encoderChangeSeq;
        var panel = _panelSeq;

        SetStatus(T("Reading the presets of {0}…", enc.Name));
        var presets = await _c.PresetsAsync(enc);
        SetStatus(_c.IdleStatus);
        if (seq != _encoderChangeSeq || panel != _panelSeq) return; // autre encodeur ou autre fichier choisi entre-temps

        var preset = MainController.PreferredPreset(enc, presets);
        Edit(s => s with { Encoder = enc.Name, Preset = preset, Quality = enc.DefaultQuality }, renames: true);
        await ShowPanelAsync();
    }

    void Preset_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (PresetBox.SelectedItem is string p) Edit(s => s with { Preset = p });
    }

    void QSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        var q = (int)QSlider.Value;
        Edit(s => s with { Quality = q });
    }

    void Crop_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        var c = Math.Max(0, CropBox.SelectedIndex);
        Edit(s => s with { CropMode = c });
    }

    void Resolution_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        // 0 = résolution de la source ; « WEBDL-2160p » devient « WEBDL-1080p » dans les noms au format Radarr
        var h = ResolutionBox.SelectedIndex switch { 1 => 1080, 2 => 720, _ => 0 };
        Edit(s => s with { MaxHeight = h }, renames: true);
    }

    void Chapters_Changed(object? sender, RoutedEventArgs e)
    {
        var on = ChaptersChk.IsChecked == true;
        Edit(s => s with { Chapters = on });
    }

    void Extra_Changed(object? sender, TextChangedEventArgs e)
    {
        var x = ExtraBox.Text ?? "";
        // la zone de texte signale ses changements après coup : si elle affiche déjà les arguments de ce fichier, ce n'est pas une saisie
        if (x == _c.PanelSettings.ExtraArgs) return;
        Edit(s => s with { ExtraArgs = x });
    }

    void ApplyToQueue_Click(object? sender, RoutedEventArgs e) => _c.ApplyToQueue();

    // ====================================================================== file d'attente

    void QueueList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var it = Selected;
        ReportList.ItemsSource = it?.Report ?? _noReport;
        ReportTab.Header = it is null ? T("Report") : T("Report: {0}", it.FileName);
        ShowDestination(it);
        ReportScroll.ScrollToHome();
        _ = ShowPanelAsync(); // réglages de ce fichier (met aussi à jour la commande et les pistes)
    }

    void QueueList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        // double-clic sur une ligne (pas sur l'en-tête / la barre de défilement) → choix des pistes
        if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>(includeSelf: true) is not null)
            ChooseTracks_Click(sender, e);
    }

    void QueueList_KeyDown(object? sender, KeyEventArgs e)
    {
        // ⌫ (Back) ou ⌦ (Delete) : retire les fichiers sélectionnés
        if (e.Key is Key.Delete or Key.Back && !_c.Busy) { Remove_Click(sender, e); e.Handled = true; }
    }

    async Task<IStorageFolder?> StartFolderAsync(string? dir)
    {
        try { return Directory.Exists(dir) ? await StorageProvider.TryGetFolderFromPathAsync(dir) : null; }
        catch { return null; }
    }

    async void AddFiles_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Add videos"),
            AllowMultiple = true,
            SuggestedStartLocation = await StartFolderAsync(_c.Settings.SrcDir),
            FileTypeFilter =
            [
                new FilePickerFileType(T("Videos")) { Patterns = QueueScanner.VideoExtensions.Select(x => "*" + x).ToArray() },
                new FilePickerFileType(T("All files")) { Patterns = ["*"] },
            ],
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await _c.AddPathsAsync(paths);
    }

    async void AddFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Series folder (subfolders included) — several folders allowed"),
            AllowMultiple = true,
            SuggestedStartLocation = await StartFolderAsync(_c.Settings.SrcDir),
        });
        var paths = folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await _c.AddPathsAsync(paths);
    }

    void Remove_Click(object? sender, RoutedEventArgs e) => _c.RemoveItems(QueueList.SelectedItems.Cast<QueueItem>());
    void Clear_Click(object? sender, RoutedEventArgs e) => _c.ClearQueue();

    // ====================================================================== options de la file, destination

    void Estimate_Changed(object? sender, RoutedEventArgs e) => MinGainBox.IsEnabled = EstimateChk.IsChecked == true;

    void DstBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_ready && !_settingDst && Selected is { } it) _c.SetDestination(it, DstBox.Text ?? "");
    }

    async void BrowseDst_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } it) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Destination file"),
            SuggestedFileName = Path.GetFileName(it.DestPath),
            SuggestedStartLocation = await StartFolderAsync(Path.GetDirectoryName(it.DestPath)),
            DefaultExtension = "mkv",
            ShowOverwritePrompt = false,
            FileTypeChoices = [new FilePickerFileType("Matroska (*.mkv)") { Patterns = ["*.mkv"] }],
        });
        if (file?.TryGetLocalPath() is { } path) DstBox.Text = path;
    }

    // ====================================================================== pistes

    async void ChooseTracks_Click(object? sender, RoutedEventArgs e)
    {
        if (_c.Busy || _dialogOpen) return;
        if (_c.TracksItem is not { Source: not null } item)
        {
            _c.SetIdle(T("First add a file: its tracks are read during the analysis."));
            return;
        }
        var cur = item.Settings;
        var (others, sameSeries) = _c.TrackTargetsFor(item);
        var dlg = new TrackPickerWindow(item, cur.AllAudio, cur.AllSubs, cur.KeepDefaultSub, others, sameSeries);
        _dialogOpen = true;
        bool ok;
        try { ok = await dlg.ShowDialog<bool>(this); }
        finally { _dialogOpen = false; }
        if (ok) _c.ApplyTrackChoice(item, dlg.AllAudio, dlg.AllSubs, dlg.KeepDefaultSub, dlg.ApplyToAll);
    }

    // ====================================================================== boutons

    async void Analyze_Click(object? sender, RoutedEventArgs e)
    {
        await _c.AnalyzeQueueAsync();
        await AddPendingPathsAsync();
    }

    async void Encode_Click(object? sender, RoutedEventArgs e)
    {
        await _c.StartQueueAsync();
        await AddPendingPathsAsync(); // fichiers ouverts depuis le Finder pendant l'encodage
    }

    async void Cancel_Click(object? sender, RoutedEventArgs e) => await _c.CancelAsync();

    async void CopyCmd_Click(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is null) return;
        await Clipboard.SetTextAsync(CmdBox.Text ?? "");
        SetStatus(T("Command copied to the clipboard."));
    }

    async void CopyReport_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } it || Clipboard is null) return;
        await Clipboard.SetTextAsync(MainController.ReportText(it));
        SetStatus(T("Report copied to the clipboard."));
    }

    async void OpenOut_Click(object? sender, RoutedEventArgs e)
    {
        if (_c.OutputToReveal is { Length: > 0 } dst && !Shell.Reveal(dst))
            await AskAsync(T("The output folder does not exist yet."));
    }

    void OpenLog_Click(object? sender, RoutedEventArgs e) => _c.OpenLog();

    // ====================================================================== glisser-déposer

#pragma warning disable CS0618 // API « Data » d'Avalonia 11.3 : la nouvelle (DataTransfer) n'apporte rien ici
    void Window_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) && !_c.Busy ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void Window_Drop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_c.Busy || e.Data.GetFiles() is not { } items) return;
        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await _c.AddPathsAsync(paths);
    }
#pragma warning restore CS0618

    // ====================================================================== fermeture

    async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_c.Encoding && !_closeConfirmed)
        {
            // la question est asynchrone : on annule cette fermeture, et on referme si l'utilisateur confirme
            e.Cancel = true;
            if (await AskAsync(T("An encode is in progress. Stop it and quit?"), AskButtons.YesNo, AskIcon.Warning) != Answer.Yes)
                return;
            _closeConfirmed = true;
            Close();
            return;
        }
        _c.Shutdown(); // arrête HandBrake / ffmpeg en cours, enregistre les réglages
    }
}

/// <summary>Sons de fin d'encodage (ceux de macOS).</summary>
static class Sounds
{
    public static void Play(string name)
    {
        var file = $"/System/Library/Sounds/{name}.aiff";
        if (!OperatingSystem.IsMacOS() || !File.Exists(file)) return;
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/afplay") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(file);
            Process.Start(psi)?.Dispose();
        }
        catch { }
    }
}
