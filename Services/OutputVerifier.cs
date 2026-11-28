using System.Text.Json;

namespace AV1Encod.Services;

/// <summary>Ce que l'on s'attend à retrouver dans le fichier encodé.</summary>
public sealed class EncodeExpectation
{
    public required SourceInfo Source { get; init; }
    public required string Destination { get; init; }
    public required EncoderInfo Encoder { get; init; }
    public int Audio { get; init; }
    public int Subtitles { get; init; }
    public int Chapters { get; init; }
    public bool Hdr { get; init; }
    public bool DolbyVision { get; init; }
    public bool Hdr10Plus { get; init; }
}

public static class OutputVerifier
{
    /// <returns>HDR / Dolby Vision trouvés dans le fichier produit : « DV 10.1 · HDR10 », « HDR10 », « SDR »… (vide si illisible)</returns>
    public static async Task<string> VerifyAsync(EncodeExpectation e, string? ffprobe, string? logPath, Reporter rep)
    {
        rep.Head(T("Encoded file check"));
        if (!File.Exists(e.Destination)) { rep.Error(T("The output file does not exist")); return ""; }
        var fo = new FileInfo(e.Destination);
        if (fo.Length == 0) { rep.Error(T("The output file is empty")); return ""; }
        var ratio = fo.Length / (double)e.Source.Size;
        var t = T("Size: {0}  ({1:P0} of the source, {2} saved)", Fmt.Size(fo.Length), ratio, Fmt.Size(Math.Max(0, e.Source.Size - fo.Length)));
        if (ratio >= 1) rep.Warn(t + " — " + T("bigger than the source!")); else rep.Ok(t);
        if (ffprobe is null) return "";

        var res = await ProcessRunner.RunAsync(ffprobe,
            ["-v", "error", "-show_format", "-show_streams", "-show_chapters", "-of", "json", fo.FullName], TimeSpan.FromMinutes(2));
        JsonDocument doc;
        try { doc = JsonDocument.Parse(res.StdOut); }
        catch { rep.Error(T("ffprobe cannot read the output file")); return ""; }
        using var _ = doc;
        var root = doc.RootElement;
        var streams = root.A("streams").ToList();
        var video = streams.Where(s => s.S("codec_type") == "video").Cast<JsonElement?>().FirstOrDefault();
        var nAudio = streams.Count(s => s.S("codec_type") == "audio");
        var nSubs = streams.Count(s => s.S("codec_type") == "subtitle");
        var nChap = root.A("chapters").Count();

        var expCodec = e.Encoder.Tag switch { "AV1" => "av1", "H265" => "hevc", "H264" => "h264", "VP9" => "vp9", "VP8" => "vp8", _ => "" };
        if (video is not { } v) { rep.Error(T("No video track in the output file")); return ""; }
        if (expCodec.Length > 0 && v.S("codec_name") != expCodec) rep.Warn(T("Unexpected video codec: {0}", v.S("codec_name")));
        else rep.Ok(T("Video: {0}", $"{v.S("codec_name")?.ToUpperInvariant()} · {v.S("width")}×{v.S("height")} · {v.S("pix_fmt")}"));

        var d1 = (root.P("format") ?? default).D("duration");
        var d0 = e.Source.Duration;
        if (d0 > 0 && d1 > 0)
        {
            if (Math.Abs(d1 - d0) <= Math.Max(2, d0 * 0.005)) rep.Ok(T("Same duration as the source ({0})", Fmt.Dur(d1)));
            else rep.Error(T("Different duration: {0} instead of {1} (truncated encode?)", Fmt.Dur(d1), Fmt.Dur(d0)));
        }

        var trc = v.S("color_transfer");
        var hdr = trc switch { "smpte2084" => "HDR10", "arib-std-b67" => "HLG", _ => "SDR" };
        // métadonnées Dolby Vision (RPU) de la piste produite
        var dvOut = v.A("side_data_list").Cast<JsonElement?>()
            .FirstOrDefault(s => s!.Value.S("side_data_type") is { } st && (st.Contains("DOVI") || st.Contains("Dolby Vision")));
        if (dvOut is { } dvo) hdr = $"DV {dvo.S("dv_profile")}.{dvo.S("dv_bl_signal_compatibility_id")}" + (hdr == "SDR" ? "" : " · " + hdr);

        if (e.Hdr)
        {
            if (trc == e.Source.Transfer) rep.Ok(T("HDR kept (transfer {0})", trc));
            else rep.Warn(T("HDR not found (transfer: {0})", trc));
        }
        if (e.DolbyVision)
        {
            if (dvOut is { } d) rep.Ok(T("Dolby Vision kept (profile {0})", $"{d.S("dv_profile")}.{d.S("dv_bl_signal_compatibility_id")}"));
            else rep.Warn(T("Dolby Vision missing from the output file"));
        }
        if (e.Hdr10Plus)
        {
            var sd = await SourceAnalyzer.FirstFrameSideDataAsync(ffprobe, fo.FullName, CancellationToken.None);
            if (sd.Any(s => s.Type.Contains("2094-40") || s.Type.Contains("HDR10+"))) { rep.Ok(T("HDR10+ kept")); hdr += " · HDR10+"; }
            else rep.Warn(T("HDR10+ not found in the output file"));
        }

        if (nAudio == e.Audio) rep.Ok(T("{0} audio track(s)", nAudio)); else rep.Warn(T("{0} audio track(s) instead of {1}", nAudio, e.Audio));
        if (nSubs == e.Subtitles) rep.Ok(T("{0} subtitle(s)", nSubs)); else rep.Warn(T("{0} subtitle(s) instead of {1}", nSubs, e.Subtitles));
        if (e.Chapters > 0)
        {
            if (nChap >= e.Chapters) rep.Ok(T("{0} chapter(s)", nChap)); else rep.Warn(T("{0} chapter(s) instead of {1}", nChap, e.Chapters));
        }
        rep.Info(T("File: {0}", fo.FullName));
        if (logPath is not null) rep.Info(T("Log: {0}", logPath));
        return hdr;
    }
}
