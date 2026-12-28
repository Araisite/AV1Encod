using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AV1Encod.Services;

namespace AV1Encod;

public enum AskButtons { Ok, YesNo, YesNoCancel }
public enum Answer { None, Ok, Yes, No, Cancel }
public enum AskIcon { None, Info, Question, Warning, Error }
/// <summary>Progression dans la barre des tâches (Windows) ; ignorée sur Mac, où le titre de la fenêtre l'affiche.</summary>
public enum TaskbarProgress { None, Indeterminate, Normal, Error }

/// <summary>
/// Ce que la fenêtre principale fournit au contrôleur : options communes à la file, sélection, et affichage
/// (les réglages d'encodage, eux, sont propres à chaque fichier : <see cref="QueueItem.Settings"/>).
/// Implémentée par la fenêtre WPF (Windows, MainWindow.xaml.cs) et par la fenêtre Avalonia (macOS, mac/MainWindow.axaml.cs).
/// Toutes les méthodes sont appelées depuis le thread de l'interface.
/// </summary>
public interface IMainView
{
    bool DeepCheck { get; }
    bool LowPriority { get; }
    bool Overwrite { get; }
    bool EstimateGain { get; }
    int MinGainPercent { get; }

    /// <summary>Fichier sélectionné dans la file.</summary>
    QueueItem? Selected { get; }
    /// <summary>Tous les fichiers sélectionnés : un réglage changé s'applique à chacun.</summary>
    IReadOnlyList<QueueItem> SelectedItems { get; }
    /// <summary>Sélectionne un fichier de la file et le fait défiler à l'écran.</summary>
    void Select(QueueItem item);
    void ShowDestination(QueueItem? item);

    void SetStatus(string text);
    /// <summary>Active / désactive les commandes selon <see cref="MainController.Busy"/> et <see cref="MainController.Cancellable"/>.</summary>
    void UpdateBusyState();
    void SetProgress(double percent);
    void SetProgressIndeterminate(bool on);
    void SetTaskbar(TaskbarProgress state, double value = 0);
    void SetTitle(string title);
    void UpdateQueueHeader();
    void UpdatePreview();
    void UpdateTracksSummary();
    void ClearLog();
    void AppendLog(string text);

    /// <summary>Relance la détection des outils et remplit la liste des encodeurs.</summary>
    Task ReloadToolsAsync();
    Task<Answer> AskAsync(string text, AskButtons buttons = AskButtons.Ok, AskIcon icon = AskIcon.None);
    void PlayFinishedSound(bool failed);
}

/// <summary>
/// Déroulé de l'application, commun à Windows et macOS : file d'attente → analyse → estimation → encodage → vérification,
/// noms de sortie, choix des pistes, outils externes, réglages. Les fenêtres n'affichent que l'état.
/// </summary>
public sealed class MainController(IMainView view, AppSettings settings)
{
    public const string AppTitle = "AV1 Encod";
    static readonly Regex ProgressRe = new(
        @"Encoding: task (\d+) of (\d+), ([\d.]+) %(?: \(([\d.]+) fps, avg ([\d.]+) fps, ETA (\d+)h(\d+)m(\d+)s\))?", RegexOptions.Compiled);

    public AppSettings Settings { get; } = settings;
    public ObservableCollection<QueueItem> Queue { get; } = [];

    public HandBrakeInfo? HandBrakeCli { get; private set; }
    public string? Ffprobe { get; private set; }
    public string? Ffmpeg { get; private set; }
    public string IdleStatus { get; private set; } = T("Ready.");
    public ReleaseInfo? AvailableUpdate { get; private set; }

    /// <summary>
    /// Réglages donnés aux fichiers ajoutés ensuite : les derniers choisis (et ceux affichés quand rien n'est sélectionné).
    /// Chaque fichier de la file a ensuite les siens (<see cref="QueueItem.Settings"/>).
    /// </summary>
    public EncodeSettings Defaults { get; private set; } = new()
    {
        Encoder = settings.Encoder, Preset = settings.Preset, Quality = settings.Quality,
        CropMode = Math.Clamp(settings.CropMode, 0, 2), MaxHeight = settings.MaxHeight is 1080 or 720 ? settings.MaxHeight : 0,
        AllAudio = settings.AllAudio, AllSubs = settings.AllSubs, KeepDefaultSub = settings.KeepDefaultSub,
        Chapters = settings.Chapters, ExtraArgs = settings.ExtraArgs,
    };
    /// <summary>Dernière sélection de pistes faite à la main : reprise par les fichiers ajoutés ensuite.</summary>
    List<TrackPick>? _audioTemplate, _subTemplate;

    public bool Busy { get; private set; }
    public bool Cancellable { get; private set; }
    public bool Encoding { get; private set; }
    /// <summary>Fermeture de l'application en cours : plus de question (fichier partiel…).</summary>
    public bool ShuttingDown { get; private set; }
    bool _stopAfterCurrent;
    CancellationTokenSource? _cts;

    // Encodage en cours
    readonly ConcurrentQueue<string> _outQ = new(), _errQ = new();
    readonly Stopwatch _itemWatch = new(), _batchWatch = new();
    StreamWriter? _log;
    public string? LastLogPath { get; private set; }
    QueueItem? _current;
    double _lastAverageFps;
    int _currentIndex, _currentTotal;
    /// <summary>Notifications envoyées l'une après l'autre, dans l'ordre des fichiers.</summary>
    Task _notifyTail = Task.CompletedTask;

    // ====================================================================== état

    void SetBusy(bool busy, bool cancellable = false)
    {
        Busy = busy;
        Cancellable = busy && cancellable;
        view.UpdateBusyState();
    }

    public void SetStatus(string text) => view.SetStatus(text);

    public void SetIdle(string text)
    {
        IdleStatus = text;
        view.SetStatus(text);
    }

    // ====================================================================== outils externes

    /// <param name="ToolsLine">ligne « HandBrake 1.11 · ffprobe ✔ · … » de l'en-tête ; null = inchangée</param>
    /// <param name="Summary">message d'état une fois la détection finie</param>
    public sealed record ToolsDetection(string? ToolsLine, string Summary);

    /// <summary>Cherche HandBrakeCLI, ffprobe et ffmpeg, puis les encodeurs utilisables sur ce poste.</summary>
    public async Task<ToolsDetection> DetectToolsAsync()
    {
        SetBusy(true);
        SetStatus(T("Looking for HandBrakeCLI, ffprobe and ffmpeg…"));
        var (hb, probe, mpeg) = await Task.Run(() =>
            (ToolLocator.Find("HandBrakeCLI"), ToolLocator.Find("ffprobe"), ToolLocator.Find("ffmpeg")));
        Ffprobe = probe;
        Ffmpeg = mpeg;
        if (hb is null)
        {
            HandBrakeCli = null;
            SetBusy(false);
            return new(T("HandBrakeCLI not found   ·   ⚙ Settings to install it"), T("HandBrakeCLI not found: install it from ⚙ Settings → External tools."));
        }

        SetStatus(OperatingSystem.IsWindows() ? T("Detecting the encoders available on this PC…") : T("Detecting the encoders available on this Mac…"));
        try { HandBrakeCli = await HandBrake.DetectAsync(hb); }
        catch (Exception ex)
        {
            SetBusy(false);
            return new(null, T("Cannot query HandBrakeCLI: {0}", ex.Message));
        }

        var hw = HandBrakeCli.Encoders.Where(x => x.IsHardware).Select(x => x.Impl).Distinct().ToList();
        var gpus = await Task.Run(Native.GpuNames);
        var tools = new List<string> { $"HandBrake {HandBrakeCli.Version}", Ffprobe is null ? "ffprobe ✖" : "ffprobe ✔", Ffmpeg is null ? "ffmpeg ✖" : "ffmpeg ✔" };
        if (gpus.Count > 0) tools.Add(T("GPU: {0}", string.Join(", ", gpus)));

        // réglages mémorisés ou des fichiers déjà en file : encodeur absent de ce poste, preset inconnu… → valeurs par défaut
        Defaults = await NormalizeAsync(Defaults);
        foreach (var q in Queue.ToList()) q.Settings = await NormalizeAsync(q.Settings);
        SetBusy(false);
        AssignDestinations();

        var summary = T("{0} encoders detected", HandBrakeCli.Encoders.Count);
        summary += hw.Count > 0 ? T(", including hardware: {0}", string.Join(", ", hw)) : " " + T("(no usable hardware encoder)");
        if (Ffprobe is null) summary += "   ·   ⚠ " + T("ffprobe not found: install FFmpeg from ⚙ Settings");
        return new(string.Join("   ·   ", tools), summary + ".");
    }

    /// <summary>Premier lancement (ou outil supprimé) : propose l'installation automatique (winget / Homebrew).</summary>
    public async Task OfferToolInstallAsync()
    {
        var missing = ToolInstaller.Missing();
        if (missing.Count == 0) return;
        var list = string.Join("\n", missing.Select(p => "•  " + p.Label));
        var win = OperatingSystem.IsWindows();
        if (ToolInstaller.FindPackageManager() is null)
        {
            await view.AskAsync(win
                ? T("Some required tools are missing:\n\n{0}\n\nwinget is not available on this PC: install them manually (links in ⚙ Settings → External tools), then restart AV1 Encod.", list)
                : T("Some required tools are missing:\n\n{0}\n\nHomebrew is not installed on this Mac: install it from brew.sh (or install the tools manually, links in ⚙ Settings → External tools), then restart AV1 Encod.", list),
                AskButtons.Ok, AskIcon.Warning);
            SetIdle(T("Missing tools: install them from ⚙ Settings → External tools."));
            return;
        }
        if (await view.AskAsync(win
                ? T("Welcome! AV1 Encod needs these free tools:\n\n{0}\n\nInstall them automatically now? (winget, no administrator rights, 1 to 3 minutes)", list)
                : T("Welcome! AV1 Encod needs these free tools:\n\n{0}\n\nInstall them automatically now with Homebrew? (no administrator rights, a few minutes)", list),
                AskButtons.YesNo, AskIcon.Question) != Answer.Yes)
        {
            SetIdle(T("Missing tools: install them from ⚙ Settings → External tools."));
            return;
        }
        await InstallMissingToolsAsync(SetStatus);
    }

    /// <summary>Installe les paquets manquants (winget / Homebrew), puis relance la détection.</summary>
    public async Task<bool> InstallMissingToolsAsync(Action<string> report)
    {
        if (Busy) { report(T("Please wait: an analysis or an encode is in progress.")); return false; }
        var missing = ToolInstaller.Missing();
        if (missing.Count == 0) return true;
        SetBusy(true);
        view.SetProgressIndeterminate(true);
        var ok = true;
        var ui = SynchronizationContext.Current;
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
                        // winget / brew affichent des barres de progression : on ne garde que les lignes lisibles
                        var l = line.Trim();
                        if (l.Length > 3 && l.Any(char.IsLetter))
                        {
                            if (ui is null) report(label + T(": ") + l);
                            else ui.Post(_ => report(label + T(": ") + l), null);
                        }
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
            view.SetProgressIndeterminate(false);
            SetBusy(false);
        }
        await view.ReloadToolsAsync();
        if (ok) report(T("Tools installed, everything is ready."));
        return ok;
    }

    public IReadOnlyList<(string Name, string? Path, string Detail)> ToolStatus() =>
    [
        ("HandBrakeCLI", HandBrakeCli?.Path, HandBrakeCli is null ? "" : $"version {HandBrakeCli.Version}   ·   {ShortPath(HandBrakeCli.Path)}"),
        ("ffprobe", Ffprobe, ShortPath(Ffprobe)),
        ("ffmpeg", Ffmpeg, ShortPath(Ffmpeg)),
    ];

    /// <summary>« C:\Users\x\AppData\Local\… » → « %LOCALAPPDATA%\… », « /Users/x/… » → « ~/… » (plus lisible).</summary>
    static string ShortPath(string? path)
    {
        if (path is null) return "";
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return path.StartsWith(local, StringComparison.OrdinalIgnoreCase) ? "%LOCALAPPDATA%" + path[local.Length..] : path;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    // ====================================================================== mises à jour

    /// <returns>la nouvelle version si elle est plus récente, sinon null (ou pas de réseau)</returns>
    public async Task<ReleaseInfo?> CheckForUpdateAsync()
    {
        try
        {
            var r = await Updater.GetLatestAsync();
            if (r is null || !Updater.IsNewer(r)) return null;
            return AvailableUpdate = r;
        }
        catch { return null; } // pas de réseau : on réessaiera au prochain lancement
    }

    /// <summary>
    /// Télécharge et installe la nouvelle version ; la fenêtre ferme ensuite l'application (la nouvelle version se
    /// relance d'elle-même : exe autonome, installateur MSI, ou paquet .app remplacé sur Mac).
    /// </summary>
    public async Task ApplyUpdateAsync(ReleaseInfo r, IProgress<double> progress)
    {
        if (Busy) throw new InvalidOperationException(T("an analysis or an encode is in progress, try again when it is finished."));
        SaveSettings();
        await Updater.DownloadAndInstallAsync(r, progress);
        ShuttingDown = true;
    }

    // ====================================================================== encodeur

    /// <summary>Encodeur détecté sur ce poste portant ce nom, sinon null.</summary>
    public EncoderInfo? FindEncoder(string name) => HandBrakeCli?.Encoders.FirstOrDefault(x => x.Name == name);

    EncoderInfo? DefaultEncoder => FindEncoder("svt_av1_10bit") ?? HandBrakeCli?.Encoders.FirstOrDefault();

    /// <summary>Encodeur des réglages ; sans HandBrake, ses caractéristiques déduites du nom (pour le nommage).</summary>
    EncoderInfo EncoderFor(EncodeSettings s) => FindEncoder(s.Encoder) ?? EncoderInfo.FromName(s.Encoder);

    public async Task<string[]> PresetsAsync(EncoderInfo enc)
    {
        if (HandBrakeCli is null) return [];
        try { return await HandBrake.GetPresetsAsync(HandBrakeCli.Path, enc.Name); }
        catch { return []; }
    }

    /// <summary>Preset proposé pour un encodeur : son préféré, sinon le médian.</summary>
    public static string? PreferredPreset(EncoderInfo enc, string[] presets) =>
        presets.Length == 0 ? null : enc.PreferredPresets.FirstOrDefault(presets.Contains) ?? presets[presets.Length / 2];

    /// <summary>Encodeur présent sur ce poste, preset connu, qualité dans les bornes (sinon les valeurs par défaut de l'encodeur).</summary>
    async Task<EncodeSettings> NormalizeAsync(EncodeSettings s)
    {
        if (HandBrakeCli is null || (FindEncoder(s.Encoder) ?? DefaultEncoder) is not { } enc) return s;
        var presets = await PresetsAsync(enc);
        var same = enc.Name == s.Encoder;
        return s with
        {
            Encoder = enc.Name,
            Preset = same && s.Preset is not null && presets.Contains(s.Preset) ? s.Preset : PreferredPreset(enc, presets),
            Quality = same ? Math.Clamp(s.Quality, 0, enc.MaxQuality) : enc.DefaultQuality,
        };
    }

    public static string QualityLabel(EncoderInfo enc) => enc.HigherQualityIsBetter
        ? T("{0} (0–{1}) — higher = better quality", enc.QualityName, enc.MaxQuality)
        : T("{0} (0–{1}) — lower = better quality", enc.QualityName, enc.MaxQuality);

    /// <summary>« SVT-AV1 (CPU) · presets 10 → -1 … · HDR10, HDR10+ et Dolby Vision conservés »</summary>
    public static string EncoderDescription(EncoderInfo enc, string[] presets)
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
        if (hdr.Length > 0) info += "   ·   " + hdr;
        return info;
    }

    // ====================================================================== section Encodage (réglages par fichier)

    /// <summary>Réglages affichés : ceux du fichier sélectionné, sinon ceux des prochains fichiers ajoutés.</summary>
    public EncodeSettings PanelSettings => view.Selected?.Settings ?? Defaults;

    /// <summary>« · fichier sélectionné uniquement » : à qui s'appliquent les réglages affichés.</summary>
    public string ParamsScope()
    {
        var n = view.SelectedItems.Count;
        return "   ·   " + (n == 0 ? T("settings for the next files added") : n == 1 ? T("selected file only") : T("the {0} selected files", n));
    }

    /// <summary>« Appliquer à toute la file » : utile s'il y a d'autres fichiers que celui affiché.</summary>
    public bool CanApplyToQueue => Queue.Count > (view.SelectedItems.Count == 0 ? 0 : 1);

    /// <summary>
    /// Un réglage a été changé dans la section Encodage : il s'applique aux fichiers sélectionnés (seulement ce réglage,
    /// les autres réglages de chacun ne bougent pas) et aux prochains fichiers ajoutés.
    /// </summary>
    /// <param name="renames">encodeur, résolution : présents dans le nom de sortie</param>
    public void Edit(Func<EncodeSettings, EncodeSettings> change, bool renames = false)
    {
        Defaults = change(Defaults);
        foreach (var q in view.SelectedItems.ToList()) q.Settings = change(q.Settings);
        if (renames) AssignDestinations();
        view.UpdatePreview();
    }

    /// <summary>Copie les réglages vidéo affichés sur toute la file (les pistes restent choisies fichier par fichier).</summary>
    public void ApplyToQueue()
    {
        if (Busy) return;
        var model = PanelSettings;
        var targets = Queue.Where(q => q.Status != QueueStatus.Done).ToList();
        foreach (var q in targets) q.Settings = q.Settings.WithVideoOf(model);
        Defaults = Defaults.WithVideoOf(model);
        AssignDestinations();
        view.UpdatePreview();
        SetIdle(T("Encoding settings applied to {0} file(s)", targets.Count) + ".");
    }

    // ====================================================================== file d'attente

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (Busy) return;
        var list = paths.ToList();
        SetStatus(T("Looking for videos…"));
        var scan = await Task.Run(() => QueueScanner.Expand(list, History.SuccessfulOutputs()));
        var existing = new HashSet<string>(Queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);
        var added = scan.Files.Where(f => !existing.Contains(f)).Select(f => new QueueItem(f) { Settings = Defaults }).ToList();
        foreach (var a in added) Queue.Add(a);
        try
        {
            var first = list.FirstOrDefault();
            if (first is not null)
                Settings.SrcDir = Directory.Exists(first)
                    ? Path.GetDirectoryName(first.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? first
                    : Path.GetDirectoryName(first) ?? Settings.SrcDir;
        }
        catch { }
        AssignDestinations();
        view.UpdateQueueHeader();

        var msg = added.Count == 0 ? T("No new video found") : T("{0} file(s) added", added.Count);
        var already = scan.Files.Count - added.Count;
        if (already > 0) msg += ", " + T("{0} already in the queue", already);
        if (scan.SkippedSamples > 0) msg += ", " + T("{0} sample(s) skipped", scan.SkippedSamples);
        if (scan.SkippedOutputs > 0) msg += ", " + T("{0} already encoded file(s) skipped", scan.SkippedOutputs);
        if (added.Count == 0) { SetIdle(msg + "."); return; }

        view.Select(added[0]);
        await AnalyzeItemsAsync(added, msg);
    }

    public void RemoveItems(IEnumerable<QueueItem> items)
    {
        if (Busy) return;
        foreach (var it in items.ToList()) Queue.Remove(it);
        AssignDestinations();
        view.UpdateQueueHeader();
        view.UpdatePreview();
    }

    public void ClearQueue()
    {
        if (Busy) return;
        Queue.Clear();
        view.UpdateQueueHeader();
        view.UpdatePreview();
        SetIdle(T("Queue cleared."));
    }

    /// <summary>« · 3 fichier(s) · 275,9 Mo · 00:02:00 » à côté du titre de la file ; vide si la file est vide.</summary>
    public string QueueSummary()
    {
        if (Queue.Count == 0) return "";
        var dur = Queue.Sum(q => q.Source?.Duration ?? 0);
        return "   ·   " + T("{0} file(s)", Queue.Count) + $"   ·   {Fmt.Size(Queue.Sum(q => q.Size))}" + (dur > 0 ? $"   ·   {Fmt.Dur(dur)}" : "");
    }

    public string EncodeButtonLabel()
    {
        var todo = Queue.Count(q => q.Status is not (QueueStatus.Done or QueueStatus.Skipped or QueueStatus.Error));
        return todo > 1 ? T("▶  Encode the queue ({0})", todo) : T("▶  Start encoding");
    }

    /// <summary>
    /// Destination par défaut, à côté de la source : nom court (« Titre.Année.AV1 ») ou format Radarr / Sonarr
    /// (⚙ Paramètres). Si deux fichiers de la file tombent sur le même nom, le suivant est numéroté « (2) ».
    /// </summary>
    public void AssignDestinations()
    {
        if (HandBrakeCli is null) return;
        var autos = Queue.Where(q => q.DestAuto && q.Status is not (QueueStatus.Encoding or QueueStatus.Done)).ToList();
        foreach (var a in autos) a.DestPath = DestinationFor(a, a.Source);

        foreach (var g in Queue.GroupBy(q => q.DestPath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var n = 1;
            foreach (var c in g.Where(autos.Contains).Skip(g.Any(q => !autos.Contains(q)) ? 0 : 1))
                c.DestPath = Path.Combine(Path.GetDirectoryName(c.DestPath)!, $"{Path.GetFileNameWithoutExtension(c.DestPath)} ({++n}).mkv");
        }

        if (view.Selected is { DestAuto: true } s) view.ShowDestination(s);
    }

    string DestinationFor(QueueItem q, SourceInfo? info)
    {
        var enc = EncoderFor(q.Settings);
        var dir = Path.GetDirectoryName(q.SourcePath) ?? "";
        var baseName = Path.GetFileNameWithoutExtension(q.SourcePath);
        var name = Settings.NamingMode == "template"
            ? OutputNaming.FromTemplates(Settings.MovieTemplate, Settings.SeriesTemplate, Settings.AnimeTemplate, NamingFor(q, info))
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

    /// <summary>Destination tapée à la main ; champ vidé = retour au nom automatique.</summary>
    public void SetDestination(QueueItem item, string text)
    {
        var t = text.Trim().Trim('"');
        // le champ affiche la destination actuelle : pas une saisie (Avalonia signale ce changement après coup), le nom reste automatique
        if (t == item.DestPath) return;
        if (t.Length == 0)
        {
            item.DestAuto = true;
            AssignDestinations();
        }
        else
        {
            item.DestAuto = false;
            item.DestPath = t;
        }
        view.UpdatePreview();
    }

    /// <summary>
    /// Recherche TVmaze facultative (⚙ Paramètres → Nommage) pour les épisodes : titre de l'épisode, année de la série,
    /// numéro absolu. Ne bloque jamais l'analyse : sans réseau, le nom est construit sans ces infos.
    /// </summary>
    async Task LookupOnlineAsync(QueueItem item, Action<string> status, CancellationToken ct)
    {
        if (!Settings.OnlineLookup || Settings.NamingMode != "template" || item.Online is not null) return;
        var rel = ReleaseName.Parse(Path.GetFileNameWithoutExtension(item.SourcePath), Path.GetFileName(Path.GetDirectoryName(item.SourcePath)));
        if (!rel.IsEpisode) return;
        status(T("looking up “{0}” on TVmaze…", rel.Title));
        try { item.Online = await TvMaze.FindAsync(rel.Title, rel.Year, ct, preferAnime: rel.AnimeStyle); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
    }

    // ---- utilisé par ⚙ Paramètres → Nommage

    public EncoderInfo? CurrentEncoder => HandBrakeCli is null ? null : EncoderFor(PanelSettings);

    /// <summary>Fichier analysé de la file servant d'exemple pour l'aperçu (film, série ou anime).</summary>
    public QueueItem? NamingSample(NamingKind kind) =>
        new[] { view.Selected }.Concat(Queue).FirstOrDefault(q => q?.Source is not null && OutputNaming.KindOf(NamingFor(q, q.Source)) == kind);

    public NamingContext NamingContextFor(QueueItem q) => NamingFor(q, q.Source);

    public void OnNamingChanged()
    {
        AssignDestinations();
        view.UpdatePreview();
    }

    // ====================================================================== commande

    public EncodeOptions BuildOptions(QueueItem item)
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

    /// <summary>Commande HandBrakeCLI du fichier sélectionné (ou une invite si la file est vide).</summary>
    public string CommandPreview() =>
        view.Selected is { } it ? "HandBrakeCLI " + EncodeOptions.Display(BuildOptions(it).BuildArgs())
        : Queue.Count == 0 ? T("(add a movie or a series folder)") : T("(select a file in the queue)");

    // ====================================================================== analyse

    AnalysisRequest BuildRequest(QueueItem item) => new()
    {
        SourcePath = item.SourcePath,
        DestPath = item.DestPath,
        Encoder = FindEncoder(item.Settings.Encoder),
        HandBrake = HandBrakeCli,
        FfprobePath = Ffprobe,
        FfmpegPath = Ffmpeg,
        AllAudio = item.Settings.AllAudio,
        AllSubs = item.Settings.AllSubs,
        KeepDefaultSub = item.Settings.KeepDefaultSub,
        Chapters = item.Settings.Chapters,
        DeepCheck = view.DeepCheck,
        Overwrite = view.Overwrite,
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

    /// <summary>Bouton « Analyser la file » : tous les fichiers pas encore encodés.</summary>
    public async Task AnalyzeQueueAsync()
    {
        var items = Queue.Where(q => q.Status is not (QueueStatus.Done or QueueStatus.Encoding)).ToList();
        if (items.Count == 0) { SetIdle(Queue.Count == 0 ? T("First add a movie or a series folder.") : T("Nothing to analyze.")); return; }
        await AnalyzeItemsAsync(items);
    }

    /// <returns>false si l'analyse a été annulée</returns>
    public async Task<bool> AnalyzeItemsAsync(IList<QueueItem> items, string? prefix = null)
    {
        if (items.Count == 0) return true;
        if (Busy) return false;
        _cts = new CancellationTokenSource();
        SetBusy(true, cancellable: true);
        view.SetProgress(0);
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
                view.SetProgress(100.0 * (i + 1) / items.Count);
                if (cur == view.Selected) { view.UpdatePreview(); view.UpdateTracksSummary(); }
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
            view.SetProgress(0);
            view.UpdateQueueHeader();
            view.UpdatePreview();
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

    public async Task StartQueueAsync()
    {
        if (Busy || HandBrakeCli is null) return;
        var todo = Queue.Where(q => q.Status != QueueStatus.Done).ToList();
        if (todo.Count == 0)
        {
            await view.AskAsync(Queue.Count == 0 ? T("First add a movie, some files or a series folder.") : T("All the files in the queue are already encoded."),
                AskButtons.Ok, AskIcon.Info);
            return;
        }

        // Analyse fraîche avec les réglages actuels (la vérification approfondie est mémorisée)
        if (!await AnalyzeItemsAsync(todo)) return;
        var run = todo.Where(q => q.IsRunnable).ToList();
        int errors = todo.Count(q => q.Status == QueueStatus.Error), skipped = todo.Count(q => q.Status == QueueStatus.Skipped);
        int warned = run.Count(q => q.Status == QueueStatus.Warning);
        if (run.Count == 0)
        {
            await view.AskAsync(T("Nothing to encode: {0} file(s) with errors, {1} already encoded.\nSee the report of each file.", errors, skipped),
                AskButtons.Ok, AskIcon.Info);
            return;
        }
        if (run.Count > 1 || warned > 0 || errors > 0 || skipped > 0)
        {
            var sb = new StringBuilder(T("{0} file(s) to encode ({1}, {2} of video).", run.Count, Fmt.Size(run.Sum(q => q.Size)), Fmt.Dur(run.Sum(q => q.Source?.Duration ?? 0))) + "\n");
            if (warned > 0) sb.Append("\n⚠  " + T("{0} with warning(s): see their report", warned));
            if (errors > 0) sb.Append("\n✖  " + T("{0} with errors: skipped", errors));
            if (skipped > 0) sb.Append("\n•  " + T("{0} already encoded: skipped", skipped));
            foreach (var g in run.GroupBy(q => VolumeOf(q.DestPath), StringComparer.OrdinalIgnoreCase))
            {
                var free = Native.FreeSpace(Path.GetDirectoryName(g.First().DestPath) ?? g.Key);
                var need = g.Sum(q => q.Size) * 0.5;
                if (free >= 0 && free < need) sb.Append("\n⚠  " + T("Maybe not enough space on {0}: {1} free for ~{2} estimated", g.Key, Fmt.Size(free), Fmt.Size(need)));
            }
            sb.Append("\n\n" + T("Start encoding?"));
            if (await view.AskAsync(sb.ToString(), AskButtons.YesNo, warned > 0 ? AskIcon.Warning : AskIcon.Question) != Answer.Yes)
                return;
        }

        SaveSettings();
        _cts = new CancellationTokenSource();
        _stopAfterCurrent = false;
        Encoding = true;
        SetBusy(true, cancellable: true);
        view.ClearLog();
        view.SetProgress(0);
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
                view.Select(item);
                if (view.EstimateGain && !await PassesEstimateAsync(item, interactive: run.Count == 1, _cts.Token))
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
            Native.AllowSleep();
            _batchWatch.Stop();
            _current = null;
            _cts.Dispose();
            _cts = null;
            Encoding = false;
            view.SetTitle(AppTitle);
            SetBusy(false);
            view.UpdateQueueHeader();
        }

        var remaining = run.Count(q => q.IsRunnable || q.Status == QueueStatus.Cancelled);
        var elapsed = Fmt.Dur(_batchWatch.Elapsed.TotalSeconds);
        var msg = (cancelled ? T("Encoding cancelled after {0}", elapsed) : T("Finished in {0}", elapsed)) + T(": ") + T("{0} encoded", done);
        if (failed > 0) msg += ", " + T("{0} failed", failed);
        if (noGain > 0) msg += ", " + T("{0} skipped for lack of gain", noGain);
        if (remaining > 0) msg += ", " + T("{0} not processed", remaining);
        if (saved > 0) msg += "   ·   " + T("{0} saved", Fmt.Size(saved));
        SetIdle(msg + ".");
        view.SetProgress(cancelled ? 0 : 100);
        view.SetTaskbar(failed > 0 ? TaskbarProgress.Error : TaskbarProgress.None);
        if (!cancelled) view.PlayFinishedSound(failed > 0);
    }

    /// <summary>Volume de destination, pour le contrôle d'espace libre : « D:\ » (Windows), « /Volumes/NAS » ou « / » (macOS).</summary>
    static string VolumeOf(string path)
    {
        if (OperatingSystem.IsWindows()) return Path.GetPathRoot(path) ?? "";
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] == "Volumes" ? $"/Volumes/{parts[1]}" : "/";
    }

    /// <summary>
    /// Encode 3 extraits avec les réglages choisis pour prédire la taille finale. Si le gain prévu est sous le seuil,
    /// le fichier est ignoré (file d'attente) ou la question est posée (fichier seul).
    /// </summary>
    /// <returns>true pour encoder, false pour ignorer (ou annulation)</returns>
    async Task<bool> PassesEstimateAsync(QueueItem item, bool interactive, CancellationToken ct)
    {
        if (HandBrakeCli is null || Ffprobe is null || item.Source is not { } src) return true;
        var opts = BuildOptions(item);
        item.SetStatus(QueueStatus.Encoding, T("Estimating…"));
        view.SetTaskbar(TaskbarProgress.Indeterminate);
        GainEstimate? est;
        try
        {
            est = await GainEstimator.EstimateAsync(HandBrakeCli.Path, Ffprobe, opts, src, s => SetStatus($"{ItemPrefix()}{s}"), ct);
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
        var minGain = view.MinGainPercent;
        var text = T("Estimated size: {0} instead of {1} ({2:+0%;-0%})", Fmt.Size(est.PredictedSize), Fmt.Size(src.Size), -est.Gain) + "   ·   " +
                   T("video ×{0:N2} on {1} samples, in {2}", est.VideoRatio, est.Samples, Fmt.Dur(est.Elapsed.TotalSeconds));
        item.Result = $"≈ {-est.Gain:+0%;-0%}";
        if (est.Gain >= minGain / 100.0)
        {
            rep.Ok(text);
            return true;
        }

        var advice = OutputNaming.OutputSize(src.Width, src.Height, 1080).Height < src.Height && item.Settings.MaxHeight == 0
            ? T("try “Resolution: 1080p max” (ideal for old movies in “fake 4K”) or a higher CRF value")
            : T("try a higher CRF value, or keep the source");
        rep.Warn(text + " — " + T("gain below the {0} % minimum", minGain));
        if (interactive)
        {
            var answer = await view.AskAsync(
                item.FileName + "\n\n" +
                T("Estimated size: {0} for a {1} source ({2:+0%;-0%}).\nThat is less than the {3} % minimum gain: the source is probably already highly compressed, or noisy.\n\nTip: {4}.\n\nEncode anyway?",
                  Fmt.Size(est.PredictedSize), Fmt.Size(src.Size), -est.Gain, minGain, advice),
                AskButtons.YesNo, AskIcon.Warning);
            if (answer == Answer.Yes) { rep.Info(T("Encoding started anyway, at your request")); return true; }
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
        item.LogPath = LastLogPath = Path.Combine(AppSettings.LogDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeName}.log");
        _log = new StreamWriter(item.LogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        var cmdLine = $"\"{HandBrakeCli!.Path}\" {EncodeOptions.Display(args)}";
        _log.WriteLine($"# {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _log.WriteLine($"# {cmdLine}");
        var nl = Environment.NewLine;
        view.AppendLog((_currentIndex > 0 ? nl : "") + $"===== [{_currentIndex + 1}/{_currentTotal}] {item.FileName} ====={nl}{cmdLine}{nl}{nl}");

        _outQ.Clear();
        _errQ.Clear();
        item.SetStatus(QueueStatus.Encoding, T("Starting…"));
        _lastAverageFps = 0;
        item.Progress = 0;
        SetStatus(ItemPrefix() + T("starting HandBrake (scanning the source)…"));
        if (_currentIndex == 0) view.SetTaskbar(TaskbarProgress.Indeterminate);
        _itemWatch.Restart();

        // relevé de la sortie de HandBrake 4 fois par seconde, sur le thread de l'interface
        using var pumpCts = new CancellationTokenSource();
        var pump = PumpLoopAsync(pumpCts.Token);
        int exitCode;
        try
        {
            exitCode = await ProcessRunner.RunStreamingAsync(HandBrakeCli.Path, args, _outQ.Enqueue, _errQ.Enqueue, view.LowPriority, ct);
        }
        catch (Exception ex)
        {
            exitCode = -1;
            _errQ.Enqueue(T("Cannot start HandBrakeCLI: {0}", ex.Message));
        }
        finally
        {
            pumpCts.Cancel();
            await pump;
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
            if (File.Exists(dst) && !ShuttingDown &&
                await view.AskAsync(T("Encoding cancelled.\n\nDelete the partial file?\n{0}\n\n(if kept, it will be considered “already encoded”)", dst),
                    AskButtons.YesNo, AskIcon.Question) == Answer.Yes)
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
        entry.OutputHdr = await OutputVerifier.VerifyAsync(expect, Ffprobe, item.LogPath, rep);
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
        if (!EncodeNotifier.AnyEnabled(Settings)) return;
        var n = EncodeNotifier.FileFinished(entry, item.Settings.Summary);
        var previous = _notifyTail;
        _notifyTail = SendAfterAsync();

        async Task SendAfterAsync()
        {
            await previous;
            var errors = await EncodeNotifier.SendAsync(Settings, n);
            foreach (var err in errors) rep.Warn(T("Notification not sent — {0}", err));
        }
    }

    string ItemPrefix() =>
        (_currentTotal > 1 ? T("File {0}/{1}", _currentIndex + 1, _currentTotal) + " · " : "") + (_stopAfterCurrent ? T("(stopping after this file)") + " · " : "");

    async Task PumpLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(250, ct); // reprend sur le thread de l'interface (contexte de synchronisation capturé)
                PumpEncoderOutput();
            }
        }
        catch (OperationCanceledException) { }
    }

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
        if (sb.Length > 0) view.AppendLog(sb.ToString());
        if (last is null || _current is null || ProgressRe.Match(last) is not { Success: true } m) return;

        var pct = Math.Clamp(double.Parse(m.Groups[3].Value, Fmt.Inv), 0, 100);
        var overall = (_currentIndex + pct / 100) / Math.Max(1, _currentTotal);
        _current.Progress = pct;
        _current.SetStatus(QueueStatus.Encoding, T("Encoding {0:N0} %", pct));
        view.SetProgress(overall * 100);
        view.SetTaskbar(TaskbarProgress.Normal, overall);

        var text = $"{ItemPrefix()}{pct:N1} %";
        if (int.Parse(m.Groups[2].Value) > 1) text += " " + T("(pass {0}/{1})", m.Groups[1].Value, m.Groups[2].Value);
        if (m.Groups[5].Success) _lastAverageFps = double.Parse(m.Groups[5].Value, Fmt.Inv);
        if (m.Groups[4].Success)
            text += "   ·   " + T("{0} fps (avg {1})", m.Groups[4].Value, m.Groups[5].Value) + "   ·   " +
                    T("{0} left", $"{m.Groups[6].Value}h{m.Groups[7].Value}m{m.Groups[8].Value}s");
        text += "   ·   " + T("{0} elapsed", Fmt.Dur(_itemWatch.Elapsed.TotalSeconds));
        if (_currentTotal > 1) text += "   ·   " + T("queue: {0:P0}", overall);
        SetStatus(text);
        view.SetTitle(_currentTotal > 1 ? $"[{_currentIndex + 1}/{_currentTotal}] {pct:N0} % — {AppTitle}" : $"{pct:N0} % — {AppTitle}");
    }

    /// <summary>Bouton « Annuler » : analyse arrêtée tout de suite ; encodage arrêté maintenant ou après le fichier en cours.</summary>
    public async Task CancelAsync()
    {
        if (_cts is null) return;
        if (Encoding)
        {
            var remaining = _currentTotal - _currentIndex - 1;
            if (remaining > 0 && !_stopAfterCurrent)
            {
                var r = await view.AskAsync(
                    T("Stop encoding?\n\nYes: stop now (the current file is interrupted)\nNo: finish the current file, then stop ({0} remaining file(s) not encoded)\nCancel: continue", remaining),
                    AskButtons.YesNoCancel, AskIcon.Question);
                if (r == Answer.No) { _stopAfterCurrent = true; SetStatus(ItemPrefix() + T("encoding will stop after this file.")); }
                if (r != Answer.Yes) return;
            }
            else if (await view.AskAsync(T("Stop the current encode?"), AskButtons.YesNo, AskIcon.Question) != Answer.Yes)
                return;
        }
        _cts?.Cancel();
    }

    // ====================================================================== pistes

    /// <summary>Fichier dont on montre / choisit les pistes : la sélection, sinon le 1er fichier analysé.</summary>
    public QueueItem? TracksItem => view.Selected?.Source is not null ? view.Selected : Queue.FirstOrDefault(q => q.Source is not null);

    /// <summary>Résumé des pistes gardées, dans la section Encodage.</summary>
    public (string Audio, string Subtitles) TracksSummary()
    {
        var item = TracksItem;
        var s = item?.Settings ?? Defaults;
        return (Summarize(item?.Source?.AudioTracks, s.AllAudio, true), Summarize(item?.Source?.SubtitleTracks, s.AllSubs, false));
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

    /// <summary>Autres fichiers analysés de la file sur lesquels on peut reporter un choix de pistes.</summary>
    IEnumerable<QueueItem> TrackTargets(QueueItem model) =>
        Queue.Where(q => q != model && q.Source is not null && q.Status is not (QueueStatus.Done or QueueStatus.Encoding));

    /// <summary>
    /// Pour la fenêtre « Pistes » : nombre d'autres fichiers concernés, et report proposé d'office ou non. Épisodes d'une
    /// même série : même organisation des pistes, on le propose ; films différents : chacun garde ses pistes, sauf si
    /// l'utilisateur coche la case.
    /// </summary>
    public (int Others, bool SameSeries) TrackTargetsFor(QueueItem item)
    {
        var others = TrackTargets(item).ToList();
        var series = SeriesKey(item);
        return (others.Count, series is not null && others.All(q => SeriesKey(q) == series));
    }

    /// <summary>Titre de la série pour un épisode, null pour un film.</summary>
    static string? SeriesKey(QueueItem q)
    {
        var rel = ReleaseName.Parse(Path.GetFileNameWithoutExtension(q.SourcePath), Path.GetFileName(Path.GetDirectoryName(q.SourcePath)));
        return rel.IsEpisode ? rel.Title.ToLowerInvariant() : null;
    }

    /// <summary>Résultat de la fenêtre « Pistes » (les pistes cochées sont déjà écrites dans <paramref name="item"/>).</summary>
    public void ApplyTrackChoice(QueueItem item, bool allAudio, bool allSubs, bool keepDefaultSub, bool applyToAll)
    {
        var src = item.Source!;
        EncodeSettings Picked(EncodeSettings s) => s with { AllAudio = allAudio, AllSubs = allSubs, KeepDefaultSub = keepDefaultSub };
        item.Settings = Picked(item.Settings);
        // modèle repris par les fichiers ajoutés ensuite (épisodes suivants)
        Defaults = Picked(Defaults);
        _audioTemplate = TrackSelection.Capture(src.AudioTracks);
        _subTemplate = TrackSelection.Capture(src.SubtitleTracks);

        var msg = T("Tracks updated for {0}", item.FileName);
        if (applyToAll)
        {
            foreach (var q in TrackTargets(item).ToList()) q.Settings = Picked(q.Settings);
            var (applied, byPosition) = ApplyTracksToQueue(item);
            msg = T("Tracks applied to {0} file(s)", applied + 1) +
                  (byPosition > 0 ? " — " + T("{0} by position (tracks differ from the model: check them)", byPosition) : "");
        }
        SetIdle(msg + ".");
        AssignDestinations(); // les langues gardées font partie du nom au format Radarr
        view.UpdatePreview();
        view.UpdateTracksSummary();
        SaveSettings();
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

    // ====================================================================== divers

    /// <summary>Texte du rapport d'un fichier, pour le presse-papiers.</summary>
    public static string ReportText(QueueItem item) =>
        (item.FileName + Environment.NewLine + string.Join(Environment.NewLine, item.Report.Select(r => r.ToString()))).Trim();

    /// <summary>Fichier à montrer pour « Dossier de sortie ».</summary>
    public string? OutputToReveal => view.Selected?.DestPath ?? Queue.FirstOrDefault()?.DestPath;

    /// <summary>Bouton « Journal » : le journal du fichier sélectionné, sinon le dernier, sinon le dossier des journaux.</summary>
    public void OpenLog()
    {
        var log = view.Selected?.LogPath ?? LastLogPath;
        if (AppSettings.IsLogFile(log)) Shell.OpenLog(log!);
        else Shell.OpenFolder(AppSettings.LogDir);
    }

    /// <summary>Fermeture de l'application : arrête HandBrake / ffmpeg en cours, enregistre les réglages.</summary>
    public void Shutdown()
    {
        ShuttingDown = true;
        Native.AllowSleep();
        _cts?.Cancel();
        SaveSettings();
    }

    public void SaveSettings()
    {
        var s = Settings;
        // réglages des prochains fichiers ajoutés (les derniers choisis)
        var d = Defaults;
        s.Encoder = d.Encoder;
        if (d.Preset is not null) s.Preset = d.Preset;
        s.Quality = d.Quality;
        s.CropMode = d.CropMode;
        s.AllAudio = d.AllAudio;
        s.AllSubs = d.AllSubs;
        s.KeepDefaultSub = d.KeepDefaultSub;
        s.Chapters = d.Chapters;
        s.MaxHeight = d.MaxHeight;
        s.ExtraArgs = d.ExtraArgs;
        // options communes à la file
        s.DeepCheck = view.DeepCheck;
        s.LowPriority = view.LowPriority;
        s.Overwrite = view.Overwrite;
        s.EstimateGain = view.EstimateGain;
        s.MinGainPercent = view.MinGainPercent;
        s.Save();
    }
}
