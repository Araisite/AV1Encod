using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using AV1Encod.Services;
using Microsoft.Win32;

namespace AV1Encod;

/// <summary>
/// Fenêtre principale (Windows). Le déroulé (file, analyse, encodage…) est dans Core/MainController.cs, commun avec
/// la version macOS : cette classe affiche l'état et transmet les actions.
/// </summary>
public partial class MainWindow : Window, IMainView
{
    const string AppTitle = MainController.AppTitle;

    readonly MainController _c;
    readonly System.Collections.ObjectModel.ObservableCollection<ReportItem> _noReport = [];
    readonly string[] _initialPaths;
    bool _ready, _settingDst, _restoring;
    int _encoderChangeSeq;

    public MainWindow(string[] initialPaths)
    {
        InitializeComponent();
        _c = new MainController(this, AppSettings.Load());
        _initialPaths = initialPaths;
        QueueList.ItemsSource = _c.Queue;
        ReportList.ItemsSource = _noReport;

        var work = SystemParameters.WorkArea;
        Height = Math.Min(Height, work.Height);
        Width = Math.Min(Width, work.Width);

        var s = _c.Settings;
        CropBox.SelectedIndex = Math.Clamp(s.CropMode, 0, 2);
        ChaptersChk.IsChecked = s.Chapters;
        DeepChk.IsChecked = s.DeepCheck;
        LowPrioChk.IsChecked = s.LowPriority;
        OverwriteChk.IsChecked = s.Overwrite;
        ResolutionBox.SelectedIndex = s.MaxHeight switch { 1080 => 1, 720 => 2, _ => 0 };
        EstimateChk.IsChecked = s.EstimateGain;
        MinGainBox.Text = s.MinGainPercent.ToString(Fmt.Inv);
        MinGainBox.IsEnabled = s.EstimateGain;
        ExtraBox.Text = s.ExtraArgs;
        _ready = true;
        UpdateQueueHeader();
        UpdatePreview();
        UpdateTracksSummary();
    }

    // ====================================================================== IMainView : réglages affichés

    public EncoderInfo? Encoder => EncoderBox.SelectedItem as EncoderInfo;
    public string? Preset => PresetBox.SelectedItem as string;
    public int Quality => (int)QSlider.Value;
    public int CropMode => CropBox.SelectedIndex;
    public int OutputMaxHeight => ResolutionBox.SelectedIndex switch { 1 => 1080, 2 => 720, _ => 0 };
    public bool Chapters => ChaptersChk.IsChecked == true;
    public bool DeepCheck => DeepChk.IsChecked == true;
    public bool LowPriority => LowPrioChk.IsChecked == true;
    public bool Overwrite => OverwriteChk.IsChecked == true;
    public bool EstimateGain => EstimateChk.IsChecked == true;
    public int MinGainPercent =>
        int.TryParse(MinGainBox.Text.Trim().TrimEnd('%'), System.Globalization.NumberStyles.Integer, Fmt.Inv, out var v) ? Math.Clamp(v, 0, 95) : 15;
    public string ExtraArgs => ExtraBox.Text;

    public QueueItem? Selected => QueueList.SelectedItem as QueueItem;

    public void Select(QueueItem item)
    {
        QueueList.SelectedItem = item;
        QueueList.ScrollIntoView(item);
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
        Cursor = busy && !_c.Cancellable ? Cursors.AppStarting : null;
        UpdateTracksSummary();
    }

    public void SetProgress(double percent) => Progress.Value = percent;
    public void SetProgressIndeterminate(bool on) => Progress.IsIndeterminate = on;

    public void SetTaskbar(TaskbarProgress state, double value = 0)
    {
        Taskbar.ProgressState = state switch
        {
            TaskbarProgress.Indeterminate => TaskbarItemProgressState.Indeterminate,
            TaskbarProgress.Normal => TaskbarItemProgressState.Normal,
            TaskbarProgress.Error => TaskbarItemProgressState.Error,
            _ => TaskbarItemProgressState.None,
        };
        if (state == TaskbarProgress.Normal) Taskbar.ProgressValue = value;
    }

    public void SetTitle(string title) => Title = title;

    public void UpdateQueueHeader()
    {
        QueueEmptyHint.Visibility = _c.Queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueCountRun.Text = _c.QueueSummary();
        EncodeBtn.Content = _c.EncodeButtonLabel();
    }

    public void UpdatePreview()
    {
        if (_ready) CmdBox.Text = _c.CommandPreview();
    }

    public void UpdateTracksSummary()
    {
        if (!_ready) return;
        var (audio, subs) = _c.TracksSummary();
        AudioSummaryRun.Text = audio;
        SubsSummaryRun.Text = subs;
        ChooseTracksBtn.IsEnabled = !_c.Busy && _c.TracksItem is not null;
    }

    public void ClearLog() => LogBox.Clear();

    public void AppendLog(string text)
    {
        LogBox.AppendText(text);
        LogBox.ScrollToEnd();
    }

    public Task<Answer> AskAsync(string text, AskButtons buttons = AskButtons.Ok, AskIcon icon = AskIcon.None)
    {
        var r = MessageBox.Show(this, text, AppTitle,
            buttons switch { AskButtons.YesNo => MessageBoxButton.YesNo, AskButtons.YesNoCancel => MessageBoxButton.YesNoCancel, _ => MessageBoxButton.OK },
            icon switch
            {
                AskIcon.Info => MessageBoxImage.Information, AskIcon.Question => MessageBoxImage.Question,
                AskIcon.Warning => MessageBoxImage.Warning, AskIcon.Error => MessageBoxImage.Error, _ => MessageBoxImage.None,
            });
        return Task.FromResult(r switch
        {
            MessageBoxResult.Yes => Answer.Yes, MessageBoxResult.No => Answer.No, MessageBoxResult.Cancel => Answer.Cancel,
            MessageBoxResult.OK => Answer.Ok, _ => Answer.None,
        });
    }

    public void PlayFinishedSound(bool failed) => (failed ? System.Media.SystemSounds.Hand : System.Media.SystemSounds.Asterisk).Play();

    // ====================================================================== démarrage

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Updater.CleanupPreviousVersion();
        // juste après une mise à jour, l'ancien processus peut encore tenir l'ancien exe : on réessaie un peu plus tard
        _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ => Updater.CleanupPreviousVersion());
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
        if (_initialPaths.Length > 0) await _c.AddPathsAsync(_initialPaths);
    }

    public async Task ReloadToolsAsync()
    {
        var r = await _c.DetectToolsAsync();
        if (r.ToolsLine is not null) ToolsText.Text = r.ToolsLine;
        if (_c.HandBrakeCli is { } hb)
        {
            _restoring = true;
            EncoderBox.ItemsSource = hb.Encoders;
            EncoderBox.SelectedItem = _c.DefaultEncoder();
            _restoring = false;
        }
        UpdateBusyState();
        _c.SetIdle(r.Summary);
    }

    // ---- utilisé par ⚙ Paramètres

    internal Task<bool> InstallMissingToolsAsync(Action<string> report) => _c.InstallMissingToolsAsync(report);
    internal IReadOnlyList<(string Name, string? Path, string Detail)> ToolStatus() => _c.ToolStatus();
    internal EncoderInfo? CurrentEncoder => _c.CurrentEncoder;
    internal QueueItem? NamingSample(NamingKind kind) => _c.NamingSample(kind);
    internal NamingContext NamingContextFor(QueueItem q) => _c.NamingContextFor(q);
    internal void OnNamingChanged() => _c.OnNamingChanged();

    // ====================================================================== mises à jour

    async Task CheckForUpdateAsync()
    {
        if (await _c.CheckForUpdateAsync() is not { } r) return;
        BannerText.Text = T("A new version of AV1 Encod is available: {0}  (you have {1}).", r.Version, Updater.CurrentVersion);
        BannerUpdateBtn.IsEnabled = r.Download is not null;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Télécharge la nouvelle version, puis ferme l'application : l'exe autonome relance la nouvelle version tout seul,
    /// l'installateur MSI la lance à la fin (case « Lancer AV1 Encod »).
    /// </summary>
    internal async Task ApplyUpdateAsync(ReleaseInfo r, IProgress<double> progress)
    {
        await _c.ApplyUpdateAsync(r, progress);
        Application.Current.Shutdown();
    }

    /// <summary>Relance l'application (changement de langue) ; reporté au prochain démarrage pendant une analyse ou un encodage.</summary>
    internal void Restart()
    {
        if (_c.Busy)
        {
            MessageBox.Show(this, T("The new language will be used at the next start (an analysis or an encode is in progress)."), AppTitle);
            return;
        }
        _c.SaveSettings();
        if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose();
        Application.Current.Shutdown();
    }

    async void BannerUpdate_Click(object sender, RoutedEventArgs e)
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
            BannerUpdateBtn.IsEnabled = true;
        }
    }

    void BannerNotes_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(_c.AvailableUpdate?.PageUrl ?? Updater.ReleasesUrl);
    void BannerLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    void History_Click(object sender, RoutedEventArgs e) => new HistoryWindow { Owner = this }.ShowDialog();

    void Settings_Click(object sender, RoutedEventArgs e) =>
        new SettingsWindow(this, _c.Settings, _c.AvailableUpdate) { Owner = this }.ShowDialog();

    // ====================================================================== encodeur

    async void EncoderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Encoder is not { } enc || _c.HandBrakeCli is not { } hb) return;
        var restore = _restoring && enc.Name == _c.Settings.Encoder;
        var seq = ++_encoderChangeSeq;

        SetStatus(T("Reading the presets of {0}…", enc.Name));
        string[] presets;
        try { presets = await HandBrake.GetPresetsAsync(hb.Path, enc.Name); }
        catch { presets = []; }
        if (seq != _encoderChangeSeq) return; // l'utilisateur a déjà changé d'encodeur

        PresetBox.ItemsSource = presets;
        PresetBox.SelectedItem = _c.ChoosePreset(enc, presets, restore);
        PresetBox.IsEnabled = presets.Length > 0;

        QSlider.Maximum = enc.MaxQuality;
        QSlider.Value = _c.InitialQuality(enc, restore);
        QLabel.Text = MainController.QualityLabel(enc);
        EncInfo.Text = MainController.EncoderDescription(enc, presets);

        _c.OnEncodingOptionsChanged();
        SetStatus(_c.IdleStatus);
    }

    // ====================================================================== file d'attente

    void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var it = Selected;
        ReportList.ItemsSource = it?.Report ?? _noReport;
        ReportTab.Header = "  " + (it is null ? T("Report") : T("Report: {0}", it.FileName)) + "  ";
        ShowDestination(it);
        ReportScroll.ScrollToTop();
        UpdatePreview();
        UpdateTracksSummary();
    }

    void QueueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // double-clic sur une ligne (pas sur l'en-tête / la barre de défilement) → choix des pistes
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(QueueList, d) is ListViewItem)
            ChooseTracks_Click(sender, e);
    }

    void QueueList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !_c.Busy) Remove_Click(sender, e);
    }

    async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = T("Add videos"),
            Multiselect = true,
            Filter = T("Videos") + "|" + string.Join(';', QueueScanner.VideoExtensions.Select(x => "*" + x)) + "|" + T("All files") + "|*.*",
        };
        if (Directory.Exists(_c.Settings.SrcDir)) dlg.InitialDirectory = _c.Settings.SrcDir;
        if (dlg.ShowDialog(this) == true) await _c.AddPathsAsync(dlg.FileNames);
    }

    async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = T("Series folder (subfolders included) — several folders allowed"),
            Multiselect = true,
        };
        if (Directory.Exists(_c.Settings.SrcDir)) dlg.InitialDirectory = _c.Settings.SrcDir;
        if (dlg.ShowDialog(this) == true) await _c.AddPathsAsync(dlg.FolderNames);
    }

    void Remove_Click(object sender, RoutedEventArgs e) => _c.RemoveItems(QueueList.SelectedItems.Cast<QueueItem>());
    void Clear_Click(object sender, RoutedEventArgs e) => _c.ClearQueue();

    // ====================================================================== réglages

    void Option_Changed(object sender, RoutedEventArgs e) => UpdatePreview();

    void Resolution_Changed(object sender, SelectionChangedEventArgs e)
    {
        // « WEBDL-2160p » devient « WEBDL-1080p » dans les noms au format Radarr
        if (_ready) _c.OnEncodingOptionsChanged();
    }

    void Estimate_Changed(object sender, RoutedEventArgs e) => MinGainBox.IsEnabled = EstimateChk.IsChecked == true;
    void QSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdatePreview();

    void DstBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready && !_settingDst && Selected is { } it) _c.SetDestination(it, DstBox.Text);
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

    // ====================================================================== pistes

    void ChooseTracks_Click(object sender, RoutedEventArgs e)
    {
        if (_c.Busy) return;
        if (_c.TracksItem is not { Source: not null } item)
        {
            _c.SetIdle(T("First add a file: its tracks are read during the analysis."));
            return;
        }
        var dlg = new TrackPickerWindow(item, _c.AllAudio, _c.AllSubs, _c.KeepDefaultSub, _c.OtherFilesFor(item)) { Owner = this };
        if (dlg.ShowDialog() == true) _c.ApplyTrackChoice(item, dlg.AllAudio, dlg.AllSubs, dlg.KeepDefaultSub, dlg.ApplyToAll);
    }

    // ====================================================================== boutons

    async void Analyze_Click(object sender, RoutedEventArgs e) => await _c.AnalyzeQueueAsync();
    async void Encode_Click(object sender, RoutedEventArgs e) => await _c.StartQueueAsync();
    async void Cancel_Click(object sender, RoutedEventArgs e) => await _c.CancelAsync();

    void CopyCmd_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(CmdBox.Text);
        SetStatus(T("Command copied to the clipboard."));
    }

    void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } it) return;
        Clipboard.SetText(MainController.ReportText(it));
        SetStatus(T("Report copied to the clipboard."));
    }

    void OpenOut_Click(object sender, RoutedEventArgs e)
    {
        if (_c.OutputToReveal is { Length: > 0 } dst && !Shell.Reveal(dst))
            MessageBox.Show(this, T("The output folder does not exist yet."), AppTitle);
    }

    void OpenLog_Click(object sender, RoutedEventArgs e) => _c.OpenLog();

    // ====================================================================== glisser-déposer

    void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !_c.Busy ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_c.Busy || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        await _c.AddPathsAsync(paths);
    }

    // ====================================================================== fermeture

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_c.Encoding &&
            MessageBox.Show(this, T("An encode is in progress. Stop it and quit?"), AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        _c.Shutdown(); // arrête HandBrake / ffmpeg en cours, enregistre les réglages
    }
}
