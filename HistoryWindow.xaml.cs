using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AV1Encod.Services;
using Microsoft.Win32;

namespace AV1Encod;

/// <summary>Une ligne du tableau d'historique (textes prêts à afficher + valeurs pour le tri).</summary>
public sealed class HistoryRow(HistoryEntry e)
{
    public HistoryEntry Entry { get; } = e;
    public string OutputName => Path.GetFileName(Entry.OutputPath);
    public string DateText => Entry.Date.ToString("g");
    public string EncoderText => Entry.Preset.Length > 0 ? $"{Entry.Encoder} · {Entry.Preset} · q{Entry.Quality}" : $"{Entry.Encoder} · q{Entry.Quality}";
    public string DurationText => Entry.Duration > 0 ? Fmt.Dur(Entry.Duration) : "";
    public string SourceSizeText => Fmt.Size(Entry.SourceSize);
    // pour un fichier ignoré, la taille « encodée » est celle estimée
    public string OutputSizeText => Entry.OutputSize > 0 ? (Entry.Result == "skipped" ? "≈ " : "") + Fmt.Size(Entry.OutputSize) : "";
    public double Gain => Entry.OutputSize > 0 && Entry.SourceSize > 0 ? Entry.OutputSize / (double)Entry.SourceSize - 1 : 0;
    public string GainText => Entry.OutputSize > 0 ? (Entry.Result == "skipped" ? "≈ " : "") + $"{Gain:+0%;-0%}" : "";
    public string TimeText => Entry.EncodeSeconds > 0 ? Fmt.Dur(Entry.EncodeSeconds) : "";
    public string FpsText => Entry.AverageFps > 0 ? $"{Entry.AverageFps:N1}" : "";
    public string Tooltip => T("Source: {0}\nOutput: {1}\n{2} audio track(s) · {3} subtitle(s)", Entry.SourcePath, Entry.OutputPath, Entry.AudioTracks, Entry.SubtitleTracks);

    public string ResultText => Entry.Result switch
    {
        "ok" => "✔ " + T("Succeeded"),
        "warning" => "✔ " + T("Succeeded") + $" (⚠ {Entry.Warnings})",
        "suspect" => "⚠ " + T("Suspicious output"),
        "failed" => "✖ " + T("Failed"),
        "cancelled" => T("Cancelled"),
        "skipped" => T("Skipped (no gain)"),
        _ => Entry.Result,
    };

    public Brush ResultBrush => Entry.Result switch
    {
        "ok" => Palette.Green, "warning" => Palette.Orange, "suspect" or "failed" => Palette.Red, _ => Palette.Gray,
    };
}

public partial class HistoryWindow : Window
{
    List<HistoryEntry> _all = History.Load();
    List<HistoryRow> _visible = [];

    public HistoryWindow()
    {
        InitializeComponent();
        Refresh();
    }

    void Refresh()
    {
        var q = SearchBox.Text.Trim();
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
        EmptyText.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _all.Count == 0 ? T("No encodes yet: they will appear here as soon as the first one finishes.")
                                         : T("No encode matches the filters.");
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        var one = Grid.SelectedItem is HistoryRow;
        OpenBtn.IsEnabled = one;
        LogBtn.IsEnabled = Grid.SelectedItem is HistoryRow { Entry.LogPath: { } l } && AppSettings.IsLogFile(l);
        DeleteBtn.IsEnabled = Grid.SelectedItems.Count > 0;
    }

    void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Refresh();
    }

    void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Open_Click(sender, e);

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is HistoryRow r && !Shell.Reveal(r.Entry.OutputPath))
            MessageBox.Show(this, T("This file no longer exists."), Title);
    }

    void Log_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is HistoryRow { Entry.LogPath: { } l }) Shell.OpenLog(l);
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = T("Export history"),
            Filter = "CSV (Excel)|*.csv",
            FileName = T("AV1Encod-history-{0:yyyy-MM-dd}.csv", DateTime.Now),
        };
        if (dlg.ShowDialog(this) != true) return;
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
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("Cannot export: {0}", ex.Message), Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        var rows = Grid.SelectedItems.Cast<HistoryRow>().ToList();
        if (rows.Count == 0) return;
        if (MessageBox.Show(this, T("Remove {0} row(s) from the history?\n(the video files are not deleted)", rows.Count), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var set = rows.Select(r => r.Entry).ToHashSet();
        _all = _all.Where(x => !set.Contains(x)).ToList();
        History.Save(_all);
        Refresh();
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_all.Count == 0) return;
        if (MessageBox.Show(this, T("Clear the whole history ({0} encode(s))?\n(the video files are not deleted)", _all.Count), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _all = [];
        History.Save(_all);
        Refresh();
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
