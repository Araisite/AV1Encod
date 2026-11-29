using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AV1Encod.Services;

namespace AV1Encod;

/// <summary>Historique des encodages, avec statistiques et export CSV (lignes : Models/HistoryRow.cs).</summary>
public partial class HistoryWindow : Window
{
    List<HistoryEntry> _all = History.Load();
    List<HistoryRow> _visible = [];
    readonly bool _ready;

    public HistoryWindow()
    {
        InitializeComponent();
        _ready = true;
        Refresh();
    }

    void Refresh()
    {
        var q = (SearchBox.Text ?? "").Trim();
        var since = PeriodBox.SelectedIndex switch
        {
            1 => DateTime.Now.AddDays(-7),
            2 => DateTime.Now.AddDays(-30),
            3 => new DateTime(DateTime.Now.Year, 1, 1),
            _ => DateTime.MinValue,
        };
        _visible = _all
            .Where(e => e.Date >= since)
            .Where(e => ResultBox.SelectedIndex switch { 1 => e.Succeeded, 2 => !e.Succeeded, _ => true })
            .Where(e => q.Length == 0 || e.OutputPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.SourcePath.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Encoder.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Date)
            .Select(e => new HistoryRow(e))
            .ToList();
        Grid.ItemsSource = _visible;
        EmptyText.IsVisible = _visible.Count == 0;
        EmptyText.Text = _all.Count == 0 ? T("No encodes yet: they will appear here as soon as the first one finishes.")
                                         : T("No encode matches the filters.");
        UpdateStats();
        UpdateButtons();
    }

    void UpdateStats()
    {
        var ok = _visible.Select(r => r.Entry).Where(e => e.Succeeded && e.OutputSize > 0).ToList();
        var failed = _visible.Count(r => !r.Entry.Succeeded);
        StatCount.Text = ok.Count.ToString("N0");
        StatCountLabel.Text = (ok.Count > 1 ? T("successful encodes") : T("successful encode")) + (failed > 0 ? "  ·  " + T("{0} failed / cancelled", failed) : "");

        long src = ok.Sum(e => e.SourceSize), outp = ok.Sum(e => e.OutputSize);
        StatSaved.Text = Fmt.Size(Math.Max(0, src - outp));
        StatSavedLabel.Text = T("saved") + (ok.Count > 0 ? $"  ·  {Fmt.Size(src)} → {Fmt.Size(outp)}" : "");
        StatRatio.Text = src > 0 ? $"{outp / (double)src - 1:+0%;-0%}" : "—";
        StatRatioLabel.Text = T("average size (weighted)") + (ok.Count > 0 ? "  ·  " + T("best {0:+0%;-0%}", ok.Min(e => e.OutputSize / (double)e.SourceSize) - 1) : "");

        var secs = _visible.Sum(r => r.Entry.EncodeSeconds);
        var video = ok.Sum(e => e.Duration);
        StatTime.Text = Fmt.Dur(secs);
        var byEncoder = ok.GroupBy(e => e.Encoder).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ×{g.Count()}").Take(3);
        StatTimeLabel.Text = T("spent encoding") + (secs > 0 && video > 0 ? "  ·  " + T("×{0:N2} real time", video / secs) : "") +
                             (ok.Count > 0 ? "  ·  " + string.Join(", ", byEncoder) : "");
    }

    void UpdateButtons()
    {
        OpenBtn.IsEnabled = Grid.SelectedItem is HistoryRow;
        LogBtn.IsEnabled = Grid.SelectedItem is HistoryRow { Entry.LogPath: { } l } && AppSettings.IsLogFile(l);
        DeleteBtn.IsEnabled = Grid.SelectedItems.Count > 0;
    }

    void Filter_Changed(object? sender, RoutedEventArgs e)
    {
        if (_ready) Refresh();
    }

    void Grid_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateButtons();

    void Grid_DoubleTapped(object? sender, TappedEventArgs e) => Open_Click(sender, e);

    async void Open_Click(object? sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is HistoryRow r && !Shell.Reveal(r.Entry.OutputPath))
            await Dialog.ShowAsync(this, T("This file no longer exists."), Title);
    }

    void Log_Click(object? sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is HistoryRow { Entry.LogPath: { } l }) Shell.OpenLog(l);
    }

    async void Export_Click(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Export history"),
            SuggestedFileName = T("AV1Encod-history-{0:yyyy-MM-dd}.csv", DateTime.Now),
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV (Excel, Numbers)") { Patterns = ["*.csv"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        // séparateur et nombres du pays (« ; » et virgule décimale en français, « , » et point en anglais) : ce qu'attend Excel
        var sep = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(sep, T("Date"), T("Result"), T("Source"), T("Output"), T("Encoder"), "Preset", T("Quality"),
            T("Video duration (s)"), T("Source size (bytes)"), T("Encoded size (bytes)"), T("Gain (%)"), T("Encoding time (s)"),
            T("Frames/s"), "HDR", T("Audio tracks"), T("Subtitles"), T("Warnings")));
        foreach (var r in _visible)
        {
            var x = r.Entry;
            sb.AppendLine(string.Join(sep,
                x.Date.ToString("yyyy-MM-dd HH:mm:ss"), x.Result, Q(x.SourcePath), Q(x.OutputPath), x.Encoder, Q(x.Preset), x.Quality,
                x.Duration.ToString("0"), x.SourceSize, x.OutputSize, x.OutputSize > 0 ? (r.Gain * 100).ToString("0.0") : "",
                x.EncodeSeconds.ToString("0"), x.AverageFps.ToString("0.0"), Q(x.OutputHdr), x.AudioTracks, x.SubtitleTracks, x.Warnings));
        }
        try
        {
            // BOM UTF-8 pour qu'Excel affiche bien les accents
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            await Dialog.ShowAsync(this, T("Cannot export: {0}", ex.Message), Title, AskButtons.Ok, AskIcon.Error);
        }
    }

    async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        var rows = Grid.SelectedItems.Cast<HistoryRow>().ToList();
        if (rows.Count == 0) return;
        if (await Dialog.ShowAsync(this, T("Remove {0} row(s) from the history?\n(the video files are not deleted)", rows.Count), Title,
                AskButtons.YesNo, AskIcon.Question) != Answer.Yes) return;
        var set = rows.Select(r => r.Entry).ToHashSet();
        _all = _all.Where(x => !set.Contains(x)).ToList();
        History.Save(_all);
        Refresh();
    }

    async void Clear_Click(object? sender, RoutedEventArgs e)
    {
        if (_all.Count == 0) return;
        if (await Dialog.ShowAsync(this, T("Clear the whole history ({0} encode(s))?\n(the video files are not deleted)", _all.Count), Title,
                AskButtons.YesNo, AskIcon.Warning) != Answer.Yes) return;
        _all = [];
        History.Save(_all);
        Refresh();
    }

    void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
