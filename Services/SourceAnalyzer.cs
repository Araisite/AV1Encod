using System.Text.Json;
using System.Text.RegularExpressions;

namespace AV1Encod.Services;

public sealed class SourceInfo
{
    public required string Path { get; init; }
    public long Size { get; init; }
    public double Duration { get; init; }
    public string Transfer { get; init; } = "";
    public bool IsHdr { get; init; }
    public bool HasDolbyVision { get; init; }
    public bool HasHdr10Plus { get; init; }
    public int DvProfile { get; init; }
    /// <summary>
    /// Dolby Vision que l'on peut garder. Pas celui du profil 7 (UHD Blu-ray double couche) : HandBrake abandonne la couche
    /// d'amélioration mais garde ses métadonnées (mapping luma / chroma prévu pour elle) ; appliquées à la seule couche de
    /// base, elles font des taches noires dans les zones lumineuses sur les écrans Dolby Vision. On ne garde alors que le HDR10.
    /// </summary>
    public bool KeepableDolbyVision => HasDolbyVision && DvProfile != 7;
    public double Fps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int AudioCount { get; init; }
    public int SubtitleCount { get; init; }
    public int SupportedSubtitleCount { get; init; }
    public int ChapterCount { get; init; }
    public int DefaultSubIndex { get; init; }
    /// <summary>Résumé court pour la file d'attente : « HEVC · 2160p · DV 8.1 · 2 audio · 3 ST ».</summary>
    public string Summary { get; init; } = "";
    /// <summary>Pistes de la source ; <see cref="TrackInfo.Selected"/> = gardée quand on ne garde pas tout.</summary>
    public IReadOnlyList<TrackInfo> AudioTracks { get; init; } = [];
    public IReadOnlyList<TrackInfo> SubtitleTracks { get; init; } = [];
}

public sealed class AnalysisRequest
{
    public required string SourcePath { get; init; }
    public required string DestPath { get; init; }
    public EncoderInfo? Encoder { get; init; }
    public HandBrakeInfo? HandBrake { get; init; }
    public string? FfprobePath { get; init; }
    public string? FfmpegPath { get; init; }
    public bool AllAudio { get; init; }
    public bool AllSubs { get; init; }
    public bool KeepDefaultSub { get; init; }
    public bool Chapters { get; init; }
    public bool DeepCheck { get; init; }
    /// <summary>false = une destination déjà présente est signalée comme « déjà encodée » (le fichier sera ignoré).</summary>
    public bool Overwrite { get; init; }
    /// <summary>Hauteur maximale de sortie (0 = source) : la réduction prévue est indiquée dans le rapport.</summary>
    public int MaxHeight { get; init; }
    /// <summary>
    /// Appelé une fois la source analysée pour (re)calculer la destination (le nom au format Radarr dépend des pistes, du HDR…).
    /// Sans lui, <see cref="DestPath"/> est utilisé tel quel.
    /// </summary>
    public Func<SourceInfo, string>? ResolveDestination { get; init; }
    /// <summary>Appelé avec les pistes trouvées pour y appliquer la sélection mémorisée (audio, sous-titres).</summary>
    public Action<IReadOnlyList<TrackInfo>, IReadOnlyList<TrackInfo>>? SelectTracks { get; init; }
}

public sealed record AnalysisResult(int Errors, int Warnings, SourceInfo? Source, bool DestinationExists);

public static class SourceAnalyzer
{
    /// <summary>Codecs audio que HandBrake sait copier tels quels (« -E copy »).</summary>
    static readonly string[] CopyableAudio = ["aac", "ac3", "eac3", "truehd", "dts", "mp2", "mp3", "opus", "vorbis", "flac", "alac"];
    static readonly string[] SupportedSubs = ["subrip", "ass", "ssa", "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "mov_text", "text"];
    /// <summary>Messages bénins juste après un seek dans un flux HEVC/H.264 à GOP ouvert, ou propres au muxer null.</summary>
    static readonly Regex BenignDecodeErrors = new(
        // « PPS changed between slices » : même cause, formulée ainsi par FFmpeg 9 (images de tête d'un GOP ouvert juste
        // après le saut, ex. remux Dolby Vision « Custom ») ; n'apparaît qu'au début de chaque extrait, pas en continu
        "Could not find ref with POC|Error constructing the frame RPS|Skipping invalid undecodable NALU|missing picture in access unit|co located POCs unavailable|PPS changed between slices|Last message repeated|non monotonically increasing dts",
        RegexOptions.Compiled);

    /// <summary>Résultats de la vérification approfondie, par fichier (chemin + taille + date).</summary>
    static readonly Dictionary<string, List<(Level, string)>> DeepCache = new();

    public static async Task<AnalysisResult> AnalyzeAsync(AnalysisRequest req, Reporter rep, Action<string> status, CancellationToken ct)
    {
        SourceInfo? info = null;
        var destExists = false;
        AnalysisResult Finish() => new(rep.Errors, rep.Warnings, info, destExists);

        var enc = req.Encoder;
        rep.Head(T("Tools"));
        if (req.HandBrake is { } hb) rep.Ok($"HandBrakeCLI {hb.Version}"); else rep.Error(T("HandBrakeCLI not found"));
        if (req.FfprobePath is not null) rep.Ok(T("ffprobe available")); else rep.Error(OperatingSystem.IsWindows() ? T("ffprobe not found (winget install Gyan.FFmpeg)") : T("ffprobe not found (brew install ffmpeg)"));
        if (enc is not null) rep.Ok(T("Encoder: {0}", $"{enc.Title}  [{enc.Name}]")); else rep.Error(T("No encoder selected"));

        // ------------------------------------------------------------------ fichier
        rep.Head(T("Source file"));
        if (string.IsNullOrWhiteSpace(req.SourcePath)) { rep.Error(T("No source file selected")); return Finish(); }
        if (!File.Exists(req.SourcePath)) { rep.Error(T("File not found: {0}", req.SourcePath)); return Finish(); }
        var fi = new FileInfo(req.SourcePath);
        rep.Info(fi.Name);
        rep.Info(T("Size: {0}   ·   modified on {1:g}", Fmt.Size(fi.Length), fi.LastWriteTime));
        if (fi.Length == 0) { rep.Error(T("Empty file (0 bytes)")); return Finish(); }
        if (!QueueScanner.VideoExtensions.Contains(fi.Extension.ToLowerInvariant())) rep.Warn(T("Unusual extension for a video: {0}", fi.Extension));
        await CheckAccessAsync(fi, rep);
        if (req.FfprobePath is not { } ffprobe) return Finish();

        status(T("Reading metadata (ffprobe)…"));
        var res = await ProcessRunner.RunAsync(ffprobe,
            ["-v", "error", "-show_format", "-show_streams", "-show_chapters", "-of", "json", fi.FullName], TimeSpan.FromMinutes(3), ct);
        if (res.TimedOut) { rep.Error(T("ffprobe is not responding (file inaccessible?)")); return Finish(); }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(res.StdOut); }
        catch
        {
            rep.Error(T("ffprobe cannot read the file (corrupt or unsupported format).") + " " + Fmt.Lines(res.StdErr).FirstOrDefault());
            return Finish();
        }
        using var _ = doc;
        var root = doc.RootElement;
        var streams = root.A("streams").ToList();
        if (res.ExitCode != 0 || streams.Count == 0)
        {
            rep.Error(T("ffprobe finds no readable track.") + " " + Fmt.Lines(res.StdErr).FirstOrDefault());
            return Finish();
        }
        var format = root.P("format") ?? default;
        rep.Ok(T("Readable container: {0}", format.S("format_long_name")));
        var probeErr = Fmt.Lines(res.StdErr);
        if (probeErr.Length > 0) rep.Warn(T("ffprobe reports {0} anomaly(ies): {1}", probeErr.Length, probeErr[0]));

        var vids = streams.Where(s => s.S("codec_type") == "video" && s.Disp("attached_pic") != 1).ToList();
        var auds = streams.Where(s => s.S("codec_type") == "audio").ToList();
        var subs = streams.Where(s => s.S("codec_type") == "subtitle").ToList();
        var dur = format.D("duration");
        if (dur <= 0 && vids.Count > 0) dur = Fmt.Hms(vids[0].Tag("DURATION") ?? vids[0].Tag("DURATION-eng"));
        if (dur > 0) rep.Ok(T("Duration: {0}", Fmt.Dur(dur))); else rep.Warn(T("Unknown duration"));
        if (dur is > 0 and < 300) rep.Warn(T("Very short duration (< 5 min): sample or incomplete file?"));
        // un chapitre qui commence après la fin de la vidéo (fichier découpé) ne sera pas conservé
        var chapters = root.A("chapters").Count(c => dur <= 0 || c.D("start_time") < dur - 1);
        if (Regex.IsMatch(fi.Name, @"(?i)\bsample\b")) rep.Warn(T("The file name contains “sample”"));
        var totalKbps = dur > 0 ? fi.Length * 8 / dur / 1000 : 0;
        if (totalKbps > 0) rep.Info(T("Overall bitrate: {0:N1} Mb/s", totalKbps / 1000));

        // ------------------------------------------------------------------ vidéo
        rep.Head(T("Video"));
        if (vids.Count == 0) { rep.Error(T("No video track")); return Finish(); }
        if (vids.Count > 1) rep.Warn(T("{0} video tracks: only the first one will be encoded", vids.Count));
        var v = vids[0];
        var fps = Fmt.Rate(v.S("avg_frame_rate"));
        if (fps <= 0) fps = Fmt.Rate(v.S("r_frame_rate"));
        var pixFmt = v.S("pix_fmt") ?? "";
        var bits = Regex.IsMatch(pixFmt, "p12(le|be)?$|^p012") ? 12 : Regex.IsMatch(pixFmt, "p10(le|be)?$|^p010") ? 10 : 8;
        if (v.I("bits_per_raw_sample") > 8) bits = v.I("bits_per_raw_sample");
        var codec = (v.S("codec_name") ?? "?").ToUpperInvariant() + (v.S("profile") is { } prof ? $" ({prof})" : "");
        int width = v.I("width"), height = v.I("height");
        rep.Info(T("{0}   ·   {1}×{2}   ·   {3:N3} fps   ·   {4} ({5}-bit)", codec, width, height, fps, pixFmt, bits));
        if (OutputNaming.OutputSize(width, height, req.MaxHeight) is var (ow, oh) && (ow, oh) != (width, height))
            rep.Info(T("Will be scaled down to {0}×{1} (option “Resolution: {2}p max”)", ow, oh, req.MaxHeight));
        if (v.Bitrate() is > 0 and var vbr) rep.Info(T("Video bitrate: {0:N1} Mb/s", vbr / 1e6));
        var rfr = Fmt.Rate(v.S("r_frame_rate"));
        if (fps > 0 && rfr > 0 && Math.Abs(rfr - fps) / fps > 0.01)
            rep.Info(T("Possibly variable frame rate (VFR): HandBrake will keep the source frame rate"));
        if (v.S("field_order") is { } fo && fo is not ("progressive" or "unknown"))
            rep.Warn(T("Interlaced video ({0}): no deinterlacing applied (add --comb-detect --decomb)", fo));
        if (width % 2 != 0 || height % 2 != 0) rep.Warn(T("Odd dimensions ({0}×{1}): HandBrake will adjust them", width, height));
        if (height >= 2000 && totalKbps is > 0 and < 4000) rep.Warn(T("Very low bitrate for 4K: suspicious or already highly compressed file"));
        else if (height is >= 1000 and < 2000 && totalKbps is > 0 and < 1500) rep.Warn(T("Very low bitrate for 1080p: suspicious or already highly compressed file"));

        var srcTag = v.S("codec_name") switch { "av1" => "AV1", "hevc" => "H265", "h264" => "H264", "vp9" => "VP9", _ => "" };
        if (enc is not null)
        {
            if (srcTag.Length > 0 && srcTag == enc.Tag)
                rep.Warn(T("The source is already {0}: re-encoding will lose quality for a probably small gain", enc.Family));
            else rep.Ok($"{codec} → {enc.Family} {enc.Bits}-bit");
        }

        // HDR / Dolby Vision
        var trc = v.S("color_transfer") ?? "";
        var isHdr = trc is "smpte2084" or "arib-std-b67";
        var hdrKind = trc switch { "smpte2084" => "HDR10 (PQ)", "arib-std-b67" => "HLG", _ => "SDR" };
        rep.Info(T("Colors: primaries {0}, transfer {1}, matrix {2} → {3}", v.S("color_primaries"), trc, v.S("color_space"), hdrKind));

        var frameSideData = await FirstFrameSideDataAsync(ffprobe, fi.FullName, ct);
        var mdcv = frameSideData.FirstOrDefault(s => s.Type.Contains("Mastering display"));
        var cll = frameSideData.FirstOrDefault(s => s.Type.Contains("Content light"));
        var hdr10Plus = frameSideData.Any(s => s.Type.Contains("2094-40") || s.Type.Contains("HDR10+"));
        var dovi = v.A("side_data_list").Cast<JsonElement?>()
            .FirstOrDefault(s => s!.Value.S("side_data_type") is { } t && (t.Contains("DOVI") || t.Contains("Dolby Vision")));

        if (isHdr)
        {
            var t = T("HDR: {0}", hdrKind);
            if (mdcv.Type is not null) t += " · " + T("mastering {0:N0} nits", Fmt.Rate(mdcv.Get("max_luminance")));
            if (cll.Type is not null) t += $" · MaxCLL {cll.Get("max_content")} / MaxFALL {cll.Get("max_average")}";
            rep.Ok(t);
        }
        if (hdr10Plus) rep.Ok(T("HDR10+ (SMPTE 2094-40 dynamic metadata) present"));

        var dvProfile = 0;
        var dvCompat = 0;
        if (dovi is { } dv)
        {
            dvProfile = dv.I("dv_profile");
            dvCompat = dv.I("dv_bl_signal_compatibility_id");
            rep.Info(T("Dolby Vision profile {0}.{1} · level {2}", dvProfile, dvCompat, dv.S("dv_level")) +
                     $" · RPU={dv.S("rpu_present_flag")} EL={dv.S("el_present_flag")} BL={dv.S("bl_present_flag")}");
            switch (dvProfile)
            {
                case 5:
                    rep.Warn(T("DV profile 5: no compatible HDR10 layer. Plays correctly only on a Dolby Vision device (green/purple colors otherwise)"));
                    break;
                case 7:
                    rep.Warn(T("DV profile 7 (UHD Blu-ray): Dolby Vision will not be kept, only HDR10. Its metadata is made for the enhancement layer, which HandBrake drops: kept alone, it causes black patches in bright areas on Dolby Vision screens"));
                    break;
                case 8:
                    var compatName = dvCompat switch { 1 => "HDR10", 2 => "SDR", 4 => "HLG", 6 => "HDR10 (BD)", _ => $"id {dvCompat}" };
                    rep.Ok(T("DV profile 8.{0}: base layer compatible with {1}, plays everywhere", dvCompat, compatName));
                    break;
                default:
                    rep.Warn(T("DV profile {0}: support uncertain", dvProfile));
                    break;
            }
        }

        if (enc is not null)
        {
            if (bits > 8 && enc.Bits == 8) rep.Warn(T("{0}-bit source to an 8-bit encoder: risk of banding", bits));
            if (isHdr && enc.Bits == 8) rep.Warn(T("HDR source to an 8-bit encoder: HDR will be degraded, choose a 10-bit encoder"));
            // le Dolby Vision du profil 7 n'est jamais gardé (voir SourceInfo.KeepableDolbyVision)
            var keepDv = dovi is not null && dvProfile != 7;
            if (keepDv || hdr10Plus)
            {
                var what = string.Join(T(" and "), new[] { keepDv ? "Dolby Vision" : null, hdr10Plus ? "HDR10+" : null }.OfType<string>());
                if (enc.KeepsDynamicHdr == true)
                {
                    if (req.HandBrake?.AtLeast(1, 9) == true)
                    {
                        var target = keepDv && enc.Tag == "AV1" ? " " + T("(target DV profile: {0})", $"10.{dvCompat}") : "";
                        rep.Ok(T("{0} will be kept by {1}", what, enc.Name) + target);
                    }
                    else rep.Warn(T("HandBrake {0} < 1.9: {1} will not be kept", req.HandBrake?.Version, what));
                }
                else if (enc.KeepsDynamicHdr is null) rep.Warn(T("Keeping {0} is not guaranteed with {1} (checked after encoding)", what, enc.Name));
                else if (enc.Bits >= 10) rep.Warn(T("{0} will be lost with {1}, only the base HDR10 is kept (choose svt_av1_10bit to keep DV)", what, enc.Name));
                else rep.Warn(T("{0} will be lost (8-bit encoder)", what));
            }
        }

        // ------------------------------------------------------------------ audio
        var audioTracks = auds.Select((s, i) => MakeTrack(s, i + 1, true)).ToList();
        var subTracks = subs.Select((s, i) => MakeTrack(s, i + 1, false)).ToList();
        // Sélection par défaut quand on ne garde pas tout : 1re piste audio, aucun sous-titre.
        // La fenêtre la remplace ensuite par la sélection mémorisée (fichier déjà vu, ou épisode précédent).
        foreach (var t in audioTracks) t.Selected = t.Index == 1;
        req.SelectTracks?.Invoke(audioTracks, subTracks);

        rep.Head(T("Audio ({0} track(s))", auds.Count));
        if (auds.Count == 0) rep.Warn(T("No audio track"));
        foreach (var t in audioTracks)
        {
            var d = $"#{t.Index}  {t.Description}";
            if (!req.AllAudio && !t.Selected) rep.Info(d + "   " + T("(not included)"));
            else if (t.Supported) rep.Ok(d + "   → " + T("copied as is"));
            else rep.Warn(d + "   → " + T("cannot be copied, will be re-encoded (HandBrake fallback codec)"));
        }
        if (!req.AllAudio && auds.Count > 0)
        {
            if (!audioTracks.Any(t => t.Selected)) rep.Warn(T("No audio track selected: the file will have no sound (“Tracks”)"));
            else rep.Info(T("{0} track(s) kept out of {1} (“Tracks” to change)", audioTracks.Count(t => t.Selected), auds.Count));
        }

        // ------------------------------------------------------------------ sous-titres
        rep.Head(T("Subtitles ({0} track(s))", subs.Count));
        var keptSubs = subTracks.Where(t => req.AllSubs || t.Selected).ToList();
        foreach (var t in subTracks)
        {
            var d = $"#{t.Index}  {t.Description}";
            if (!keptSubs.Contains(t)) rep.Info(d + "   " + T("(not included)"));
            else if (t.Supported) rep.Ok(d);
            else rep.Warn(d + "   → " + T("format possibly not supported by HandBrake (track skipped)"));
        }
        if (!req.AllSubs && subs.Count > 0)
            rep.Info(keptSubs.Count == 0 ? T("No subtitles kept (“Tracks” to choose some)")
                                         : T("{0} subtitle(s) kept out of {1} (“Tracks” to change)", keptSubs.Count, subs.Count));
        var supported = keptSubs.Count(t => t.Supported);
        var defSub = TrackSelection.DefaultSubPosition(keptSubs);
        var srcDefault = subTracks.FirstOrDefault(t => t.IsDefault);
        if (req.KeepDefaultSub && keptSubs.Count > 0)
        {
            if (defSub > 0) rep.Ok(T("Track #{0} will remain the default subtitle (--subtitle-default={1})", keptSubs[defSub - 1].Index, defSub));
            else if (srcDefault is not null && keptSubs.Contains(srcDefault))
                rep.Warn(T("A track will be skipped: the “default” flag will not be applied"));
            else if (srcDefault is not null) rep.Info(T("The default subtitle of the source (#{0}) is not kept", srcDefault.Index));
            else rep.Info(T("No subtitle marked “default” in the source"));
        }
        if (!req.KeepDefaultSub) defSub = 0;

        // ------------------------------------------------------------------ chapitres
        rep.Head(T("Chapters"));
        if (chapters > 0) rep.Add(req.Chapters ? Level.Ok : Level.Info,
            req.Chapters ? T("{0} chapter(s), kept", chapters) : T("{0} chapter(s), not kept (option unchecked)", chapters));
        else rep.Info(T("No chapters"));

        info = new SourceInfo
        {
            Path = fi.FullName, Size = fi.Length, Duration = dur, Transfer = trc, IsHdr = isHdr,
            HasDolbyVision = dovi is not null, HasHdr10Plus = hdr10Plus, DvProfile = dvProfile, Fps = fps, Width = width, Height = height,
            AudioCount = auds.Count,
            SubtitleCount = subs.Count, SupportedSubtitleCount = supported, ChapterCount = chapters, DefaultSubIndex = defSub,
            AudioTracks = audioTracks, SubtitleTracks = subTracks,
            Summary = BuildSummary((v.S("codec_name") ?? "?").ToUpperInvariant(), width, height, hdrKind,
                                   dovi is not null ? $"{dvProfile}.{dvCompat}" : null, hdr10Plus, auds.Count, subs.Count),
        };

        // ------------------------------------------------------------------ intégrité
        if (req.DeepCheck)
        {
            rep.Head(T("Integrity (decoding 5 segments spread over the movie)"));
            var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            if (DeepCache.TryGetValue(key, out var cached))
            {
                rep.Info(T("(remembered result of the previous check)"));
                foreach (var (l, t) in cached) rep.Add(l, t);
            }
            else
            {
                rep.Capture = [];
                try
                {
                    await DeepCheckAsync(req.FfmpegPath, fi.FullName, dur, fps, rep, status, ct);
                    DeepCache[key] = rep.Capture;
                }
                finally { rep.Capture = null; }
            }
        }

        destExists = CheckDestination(req.ResolveDestination?.Invoke(info) ?? req.DestPath, fi, req.Overwrite, rep);
        return Finish();
    }

    // ---------------------------------------------------------------------- helpers

    static TrackInfo MakeTrack(JsonElement s, int index, bool audio) => new()
    {
        IsAudio = audio,
        Index = index,
        Codec = s.S("codec_name") ?? "",
        Language = s.Tag("language") ?? "",
        Title = s.Tag("title") ?? "",
        Channels = s.S("channel_layout") ?? s.S("channels") ?? "",
        IsDefault = s.Disp("default") == 1,
        IsForced = s.Disp("forced") == 1,
        Supported = audio ? CopyableAudio.Contains(s.S("codec_name")) : SupportedSubs.Contains(s.S("codec_name")),
        Description = Describe(s),
        Profile = s.S("profile") is { } p && p is not ("unknown" or "LC") ? p : "",
        BitrateKbps = audio ? s.Bitrate() / 1000 : 0,
    };

    static string BuildSummary(string codec, int width, int height, string hdrKind, string? dv, bool hdr10Plus, int audio, int subs)
    {
        var res = width >= 3200 || height >= 2000 ? "2160p" : width >= 1800 || height >= 1000 ? "1080p"
                : width >= 1200 || height >= 700 ? "720p" : $"{height}p";
        var hdr = dv is not null ? $"DV {dv}" : hdr10Plus ? "HDR10+" : hdrKind.Split(' ')[0];
        if (dv is not null && hdr10Plus) hdr += " · HDR10+";
        return $"{codec} · {res} · {hdr} · " + T("{0} audio · {1} subs", audio, subs);
    }

    static string Describe(JsonElement s)
    {
        var parts = new List<string>();
        var c = (s.S("codec_name") ?? "?").ToUpperInvariant();
        if (s.S("profile") is { } p && p is not ("unknown" or "LC")) c += $" ({p})";
        parts.Add(c);
        if (s.S("codec_type") == "audio") parts.Add(s.S("channel_layout") ?? T("{0} channels", s.S("channels")));
        if (s.Tag("language") is { } lang) parts.Add(lang);
        if (s.Tag("title") is { } title) parts.Add(T("“{0}”", title));
        if (s.S("codec_type") != "subtitle" && s.Bitrate() is > 0 and var br) parts.Add($"{br / 1000:N0} kb/s");
        var flags = new List<string>();
        if (s.Disp("default") == 1) flags.Add(T("default"));
        if (s.Disp("forced") == 1) flags.Add(T("forced"));
        var text = string.Join("  ·  ", parts);
        return flags.Count > 0 ? $"{text}   [{string.Join(", ", flags)}]" : text;
    }

    static async Task CheckAccessAsync(FileInfo fi, Reporter rep)
    {
        var (level, msg) = await Task.Run(() =>
        {
            try
            {
                using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                var n = (int)Math.Min(65536, fi.Length);
                var buf = new byte[n];
                fs.Seek(-n, SeekOrigin.End);
                fs.ReadExactly(buf);
                return buf.Any(b => b != 0)
                    ? (Level.Ok, T("File accessible and not locked"))
                    : (Level.Warn, T("The last 64 KB of the file are empty: incomplete download?"));
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                return (Level.Warn, T("File opened for writing by another program (download, seeding or import in progress?)"));
            }
            catch (Exception ex)
            {
                return (Level.Error, T("Cannot read the file: {0}", ex.Message));
            }
        });
        rep.Add(level, msg);
    }

    public readonly record struct SideData(string Type, Dictionary<string, string?> Fields)
    {
        public string? Get(string k) => Fields.GetValueOrDefault(k);
    }

    /// <summary>Métadonnées attachées à la première image (mastering display, MaxCLL, HDR10+).</summary>
    public static async Task<List<SideData>> FirstFrameSideDataAsync(string ffprobe, string file, CancellationToken ct)
    {
        var list = new List<SideData>();
        try
        {
            var r = await ProcessRunner.RunAsync(ffprobe,
                ["-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1", "-show_frames", "-of", "json", file], TimeSpan.FromSeconds(90), ct);
            using var doc = JsonDocument.Parse(r.StdOut);
            var frame = doc.RootElement.A("frames").FirstOrDefault();
            foreach (var sd in frame.A("side_data_list"))
            {
                var fields = sd.EnumerateObject().ToDictionary(p => p.Name, p => sd.S(p.Name));
                list.Add(new SideData(sd.S("side_data_type") ?? "", fields));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return list;
    }

    static async Task DeepCheckAsync(string? ffmpeg, string src, double dur, double fps, Reporter rep, Action<string> status, CancellationToken ct)
    {
        if (ffmpeg is null) { rep.Warn(T("ffmpeg not found: decoding check skipped")); return; }
        if (dur <= 0) { rep.Warn(T("Unknown duration: decoding check skipped")); return; }
        const int seg = 4;
        var points = new[] { 0, 0.25, 0.5, 0.75 }.Select(f => dur * f).Append(Math.Max(0, dur - 8)).ToArray();
        for (var i = 0; i < points.Length; i++)
        {
            var t = points[i];
            status(T("Decoding check: segment {0}/{1} ({2})…", i + 1, points.Length, Fmt.Dur(t)));
            var r = await ProcessRunner.RunAsync(ffmpeg,
                ["-hide_banner", "-nostdin", "-v", "error", "-ss", t.ToString("0.000", Fmt.Inv), "-i", src, "-t", seg.ToString(Fmt.Inv),
                 "-map", "0:v:0", "-map", "0:a?", "-f", "null", "-progress", "pipe:1", "-nostats", "-"],
                TimeSpan.FromMinutes(3), ct);
            var frames = Fmt.Lines(r.StdOut).Select(l => Regex.Match(l, @"^frame=(\d+)")).Where(m => m.Success)
                            .Select(m => int.Parse(m.Groups[1].Value)).LastOrDefault();
            var errs = Fmt.Lines(r.StdErr).Where(l => !BenignDecodeErrors.IsMatch(l)).Select(l => l.Trim()).ToList();
            var label = T("Segment at {0}", Fmt.Dur(t));
            var expected = Math.Max(1, (int)(seg * fps * 0.5));
            if (r.TimedOut) rep.Error(label + T(": ") + T("ffmpeg is not responding"));
            else if (r.ExitCode != 0 || frames == 0)
                rep.Error(label + T(": ") + T("cannot decode ({0} frame(s))", frames) + (errs.Count > 0 ? " — " + errs[0] : ""));
            else if (errs.Count > 0) rep.Warn(label + T(": ") + T("{0} frames, {1} error(s)", frames, errs.Count) + " — " + errs[0]);
            else if (frames < expected) rep.Warn(label + T(": ") + T("only {0} frames decoded", frames));
            else rep.Ok(label + T(": ") + T("{0} frames decoded without errors", frames));
        }
    }

    /// <returns>true si le fichier de destination existe déjà</returns>
    static bool CheckDestination(string dst, FileInfo src, bool overwrite, Reporter rep)
    {
        rep.Head(T("Destination"));
        if (string.IsNullOrWhiteSpace(dst)) { rep.Error(T("No destination file")); return false; }
        if (!Path.IsPathFullyQualified(dst)) { rep.Error(T("The destination path must be absolute")); return false; }
        string full;
        try { full = Path.GetFullPath(dst); }
        catch { rep.Error(T("Invalid destination path: {0}", dst)); return false; }
        if (!Path.GetExtension(full).Equals(".mkv", StringComparison.OrdinalIgnoreCase)) { rep.Error(T("The destination must be an .mkv file (av_mkv format)")); return false; }
        if (string.Equals(full, src.FullName, StringComparison.OrdinalIgnoreCase)) { rep.Error(T("The destination is the same as the source")); return false; }
        var dir = Path.GetDirectoryName(full)!;
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) { rep.Error(T("Drive or share not accessible: {0}", root)); return false; }
        rep.Info(Path.GetFileName(full));
        if (Directory.Exists(dir))
        {
            rep.Ok(T("Folder: {0}", dir));
            try
            {
                var probe = Path.Combine(dir, $".av1encod_{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                rep.Ok(T("Writing to the folder is allowed"));
            }
            catch { rep.Error(T("Cannot write to {0}", dir)); }
        }
        else rep.Info(T("The folder will be created: {0}", dir));
        var exists = File.Exists(full);
        if (exists && !overwrite)
        {
            rep.Info(T("The destination file already exists: file skipped (check “Overwrite already encoded files” to redo it)"));
            return true;
        }
        if (exists) rep.Warn(T("The destination file already exists and will be overwritten"));

        var free = Native.FreeSpace(dir);
        if (free < 0) { rep.Info(T("Free space unknown")); return exists; }
        var t = T("Free space: {0} (source: {1})", Fmt.Size(free), Fmt.Size(src.Length));
        if (free < src.Length * 0.15) rep.Error(t + " — " + T("not enough"));
        else if (free < src.Length * 0.6) rep.Warn(t + " — " + T("may run out of space"));
        else rep.Ok(t);
        return exists;
    }
}
