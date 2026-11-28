using System.ComponentModel;

namespace AV1Encod.Services;

/// <summary>Une piste audio ou de sous-titres de la source, que l'utilisateur peut garder ou non.</summary>
public sealed class TrackInfo : INotifyPropertyChanged
{
    public required bool IsAudio { get; init; }
    /// <summary>Index 1-based parmi les pistes du même type (numérotation de HandBrake -a / -s).</summary>
    public int Index { get; init; }
    public string Codec { get; init; } = "";
    public string Language { get; init; } = "";
    public string Title { get; init; } = "";
    public string Channels { get; init; } = "";
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    /// <summary>Audio : copiable tel quel. Sous-titres : format importable par HandBrake.</summary>
    public bool Supported { get; init; }
    public string Description { get; init; } = "";
    public string Profile { get; init; } = "";
    public double BitrateKbps { get; init; }

    /// <summary>Sert à retrouver « la même piste » dans les autres épisodes.</summary>
    public string Signature => $"{Language}|{Codec}|{Title}|{Channels}|{IsForced}";

    public string Label => $"#{Index}   {Description}" +
        (Supported ? "" : IsAudio ? "   ⚠ " + T("will be re-encoded") : "   ⚠ " + T("unsupported format"));

    bool _selected;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Codes langue ISO 639-2 (mkv) → badge court et nom lisible (dans la langue de l'interface).</summary>
public static class Lang
{
    static readonly Dictionary<string, (string Badge, string Name)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fre"] = ("FR", T("French")), ["fra"] = ("FR", T("French")), ["eng"] = ("EN", T("English")),
        ["spa"] = ("ES", T("Spanish")), ["ger"] = ("DE", T("German")), ["deu"] = ("DE", T("German")),
        ["ita"] = ("IT", T("Italian")), ["por"] = ("PT", T("Portuguese")), ["jpn"] = ("JA", T("Japanese")),
        ["kor"] = ("KO", T("Korean")), ["chi"] = ("ZH", T("Chinese")), ["zho"] = ("ZH", T("Chinese")),
        ["rus"] = ("RU", T("Russian")), ["ara"] = ("AR", T("Arabic")), ["dut"] = ("NL", T("Dutch")),
        ["nld"] = ("NL", T("Dutch")), ["pol"] = ("PL", T("Polish")), ["swe"] = ("SV", T("Swedish")),
        ["nor"] = ("NO", T("Norwegian")), ["dan"] = ("DA", T("Danish")), ["fin"] = ("FI", T("Finnish")),
        ["tur"] = ("TR", T("Turkish")), ["hin"] = ("HI", T("Hindi")), ["heb"] = ("HE", T("Hebrew")),
        ["gre"] = ("EL", T("Greek")), ["ell"] = ("EL", T("Greek")), ["cze"] = ("CS", T("Czech")), ["ces"] = ("CS", T("Czech")),
        ["hun"] = ("HU", T("Hungarian")), ["rum"] = ("RO", T("Romanian")), ["ron"] = ("RO", T("Romanian")),
        ["tha"] = ("TH", T("Thai")), ["vie"] = ("VI", T("Vietnamese")), ["ukr"] = ("UK", T("Ukrainian")),
        ["und"] = ("?", T("Undetermined language")),
    };

    public static string Badge(string code) =>
        string.IsNullOrEmpty(code) ? "?" : Known.TryGetValue(code, out var k) ? k.Badge : code.ToUpperInvariant();

    public static string Name(string code) =>
        string.IsNullOrEmpty(code) ? T("Unknown language") : Known.TryGetValue(code, out var k) ? k.Name : code;
}

/// <summary>Choix d'une piste, réutilisable d'un fichier à l'autre.</summary>
public sealed record TrackPick(string Signature, int Index, bool Selected);

public static class TrackSelection
{
    public static List<TrackPick> Capture(IEnumerable<TrackInfo> tracks) =>
        tracks.Select(t => new TrackPick(t.Signature, t.Index, t.Selected)).ToList();

    /// <summary>
    /// Reporte une sélection : par signature (langue, codec, titre…) si au moins une piste correspond,
    /// sinon par position.
    /// </summary>
    /// <returns>true si la correspondance s'est faite par signature</returns>
    public static bool Apply(IReadOnlyList<TrackInfo> target, IReadOnlyList<TrackPick> picks)
    {
        var bySignature = target.Any(t => picks.Any(p => p.Signature == t.Signature));
        foreach (var t in target)
            t.Selected = bySignature
                ? picks.Any(p => p.Selected && p.Signature == t.Signature)
                : picks.Any(p => p.Selected && p.Index == t.Index);
        return bySignature;
    }

    /// <summary>Position (1-based) dans la liste gardée du sous-titre marqué « par défaut », 0 si aucun ou incertain.</summary>
    public static int DefaultSubPosition(IReadOnlyList<TrackInfo> kept)
    {
        // une piste non prise en charge serait sautée par HandBrake et décalerait l'index
        if (kept.Any(t => !t.Supported)) return 0;
        for (var i = 0; i < kept.Count; i++)
            if (kept[i].IsDefault) return i + 1;
        return 0;
    }
}
