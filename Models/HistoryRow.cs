#if AVALONIA
using Brush = Avalonia.Media.IBrush;
#else
using System.Windows.Media;
#endif
using AV1Encod.Services;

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
