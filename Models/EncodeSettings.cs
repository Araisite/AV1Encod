using System.Collections.Concurrent;
using AV1Encod.Services;

namespace AV1Encod;

/// <summary>
/// Réglages d'encodage d'un fichier de la file : chaque film garde les siens (encodeur, qualité, résolution, pistes…).
/// Les options de lancement (vérification approfondie, priorité basse, écrasement, estimation) restent communes à la file.
/// </summary>
public sealed record EncodeSettings
{
    public string Encoder { get; init; } = "svt_av1_10bit";
    public string? Preset { get; init; }
    public int Quality { get; init; } = 28;
    /// <summary>0 = aucun (0:0:0:0), 1 = auto, 2 = auto conservateur</summary>
    public int CropMode { get; init; }
    /// <summary>Hauteur maximale de sortie : 0 = résolution de la source, 1080, 720.</summary>
    public int MaxHeight { get; init; }
    public bool AllAudio { get; init; } = true;
    public bool AllSubs { get; init; } = true;
    public bool KeepDefaultSub { get; init; } = true;
    public bool Chapters { get; init; } = true;
    public string ExtraArgs { get; init; } = "";

    /// <summary>Mêmes réglages vidéo que <paramref name="model"/> ; les choix de pistes de ce fichier sont gardés.</summary>
    public EncodeSettings WithVideoOf(EncodeSettings model) => this with
    {
        Encoder = model.Encoder, Preset = model.Preset, Quality = model.Quality, CropMode = model.CropMode,
        MaxHeight = model.MaxHeight, Chapters = model.Chapters, ExtraArgs = model.ExtraArgs,
    };

    static readonly ConcurrentDictionary<string, EncoderInfo> Encoders = new();
    EncoderInfo Info => Encoders.GetOrAdd(Encoder, EncoderInfo.FromName);

    /// <summary>Résumé court pour la colonne « Encodage » de la file : « AV1 10-bit · P6 · CRF 28 · 1080p max ».</summary>
    public string Summary
    {
        get
        {
            var e = Info;
            var parts = new List<string> { e.IsMain ? $"{e.Family} {e.Bits}-bit" : e.Family };
            if (e.IsHardware) parts.Add(e.Impl.Split(' ')[0]);
            if (!string.IsNullOrEmpty(Preset)) parts.Add(Preset.All(char.IsDigit) ? "P" + Preset : Preset);
            parts.Add($"{e.QualityName} {Quality}");
            if (MaxHeight > 0) parts.Add($"{MaxHeight}p max");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Détail (info-bulle) : encodeur complet, recadrage, arguments supplémentaires.</summary>
    public string Details
    {
        get
        {
            var e = Info;
            var lines = new List<string> { $"{e.Title}  [{e.Name}]" };
            if (!string.IsNullOrEmpty(Preset)) lines.Add($"Preset {Preset}   ·   {e.QualityName} {Quality}");
            else lines.Add($"{e.QualityName} {Quality}");
            lines.Add(T("Cropping") + T(": ") + CropMode switch { 1 => "Auto (HandBrake)", 2 => T("Auto conservative"), _ => T("None (0:0:0:0)") });
            lines.Add(T("Resolution") + T(": ") + (MaxHeight > 0 ? $"{MaxHeight}p max" : T("Keep source")));
            if (!Chapters) lines.Add(T("No chapters"));
            if (ExtraArgs.Trim().Length > 0) lines.Add(T("Extra arguments") + T(": ") + ExtraArgs.Trim());
            return string.Join("\n", lines);
        }
    }
}
