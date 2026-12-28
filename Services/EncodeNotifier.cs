using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AV1Encod.Services;

public enum NotifyKind { Success, Warning, Failure, Info }

/// <summary>Une ligne « nom : valeur » d'une notification (un champ d'embed Discord, une ligne de l'e-mail).</summary>
public sealed record NotifyField(string Name, string Value, bool Inline = true);

public sealed record Notification(string Title, NotifyKind Kind, IReadOnlyList<NotifyField> Fields)
{
    public string PlainText => Title + "\n\n" + string.Join("\n", Fields.Select(f => f.Name + T(": ") + f.Value));
}

/// <summary>
/// Notifications de fin d'encodage, envoyées uniquement aux services configurés par l'utilisateur
/// (⚙ Paramètres → Notifications) : webhook Discord et / ou e-mail via l'API HTTP de SMTP2GO.
/// </summary>
public static class EncodeNotifier
{
    const string Smtp2GoEndpoint = "https://api.smtp2go.com/v3/email/send";
    static readonly string[] DiscordHosts = ["discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com"];
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"AV1Encod/{Updater.CurrentVersion}");
        return c;
    }

    // ------------------------------------------------------------------ configuration

    public static bool DiscordEnabled(AppSettings s) => s.NotifyDiscord && s.DiscordWebhook.Length > 0;
    public static bool EmailEnabled(AppSettings s) =>
        s.NotifyEmail && s.Smtp2GoApiKey.Length > 0 && s.EmailFrom.Trim().Length > 0 && Recipients(s.EmailTo).Count > 0;
    public static bool AnyEnabled(AppSettings s) => DiscordEnabled(s) || EmailEnabled(s);

    /// <summary>null si l'adresse est bien celle d'un webhook Discord, sinon la raison.</summary>
    public static string? CheckWebhook(string url)
    {
        if (url.Trim().Length == 0) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
            !DiscordHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase) || !u.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal))
            return T("not a Discord webhook address (https://discord.com/api/webhooks/…)");
        return null;
    }

    /// <summary>Destinataires séparés par des virgules, points-virgules ou espaces ; les adresses invalides sont ignorées.</summary>
    public static List<string> Recipients(string text) =>
        text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(a => MailAddress.TryCreate(a, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ------------------------------------------------------------------ envoi

    /// <summary>Envoie à chaque service activé ; ne lève jamais d'exception.</summary>
    /// <returns>les erreurs (« Discord : … »), vide si tout est parti</returns>
    public static async Task<IReadOnlyList<string>> SendAsync(AppSettings s, Notification n)
    {
        var errors = new List<string>();
        if (DiscordEnabled(s))
        {
            try { await SendDiscordAsync(s.DiscordWebhook.Trim(), n); }
            catch (Exception ex) { errors.Add("Discord" + T(": ") + Describe(ex)); }
        }
        if (EmailEnabled(s))
        {
            try { await SendEmailAsync(s.Smtp2GoApiKey.Trim(), s.EmailFrom.Trim(), Recipients(s.EmailTo), n); }
            catch (Exception ex) { errors.Add("SMTP2GO" + T(": ") + Describe(ex)); }
        }
        return errors;
    }

    static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => T("no response (timeout)"),
        HttpRequestException { StatusCode: null } h => h.Message,
        _ => ex.Message,
    };

    static async Task SendDiscordAsync(string webhook, Notification n)
    {
        if (CheckWebhook(webhook) is { } bad) throw new InvalidOperationException(bad);
        var embed = new JsonObject
        {
            ["title"] = Cut(n.Title, 256),
            ["color"] = n.Kind switch { NotifyKind.Success => 0x16A34A, NotifyKind.Warning => 0xEA580C, NotifyKind.Failure => 0xDC2626, _ => 0x2563EB },
            ["fields"] = new JsonArray(n.Fields.Take(25).Select(f => (JsonNode)new JsonObject
            {
                ["name"] = Cut(f.Name, 256),
                ["value"] = Cut(f.Value.Length == 0 ? "—" : f.Value, 1024),
                ["inline"] = f.Inline,
            }).ToArray()),
            ["footer"] = new JsonObject { ["text"] = $"AV1 Encod {Updater.CurrentVersion}" },
            ["timestamp"] = DateTimeOffset.Now.ToString("o"),
        };
        var body = new JsonObject
        {
            ["username"] = "AV1 Encod",
            ["embeds"] = new JsonArray(embed),
            // un nom de fichier contenant « @everyone » ne doit notifier personne
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
        };
        using var resp = await Http.PostAsync(webhook, Json(body));
        if (resp.IsSuccessStatusCode) return;
        throw new InvalidOperationException(Status(resp) + ErrorText(await resp.Content.ReadAsStringAsync(), "message"));
    }

    static async Task SendEmailAsync(string apiKey, string from, List<string> to, Notification n)
    {
        var body = new JsonObject
        {
            ["sender"] = from,
            ["to"] = new JsonArray(to.Select(a => (JsonNode)a).ToArray()),
            ["subject"] = n.Title,
            ["text_body"] = n.PlainText,
            ["html_body"] = Html(n),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, Smtp2GoEndpoint) { Content = Json(body) };
        req.Headers.Add("X-Smtp2go-Api-Key", apiKey);
        using var resp = await Http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        var failed = 0;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("failed", out var f) && f.TryGetInt32(out var nf)) failed = nf;
        }
        catch (JsonException) { }
        if (resp.IsSuccessStatusCode && failed == 0) return;
        throw new InvalidOperationException(Status(resp) + ErrorText(text, "error"));
    }

    static StringContent Json(JsonObject o) => new(o.ToJsonString(), Encoding.UTF8, "application/json");

    static string Status(HttpResponseMessage r) => $"HTTP {(int)r.StatusCode} {r.ReasonPhrase}";

    /// <summary>Message d'erreur renvoyé par le service (champ <paramref name="field"/>, à la racine ou dans « data »).</summary>
    static string ErrorText(string json, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;
            if (root.TryGetProperty(field, out var m) && m.ValueKind == JsonValueKind.String) return " — " + Cut(m.GetString()!, 200);
        }
        catch (JsonException) { }
        return "";
    }

    static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    static string Html(Notification n)
    {
        var color = n.Kind switch { NotifyKind.Success => "#16A34A", NotifyKind.Warning => "#EA580C", NotifyKind.Failure => "#DC2626", _ => "#2563EB" };
        var sb = new StringBuilder();
        sb.Append("<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#111827\">");
        sb.Append($"<h2 style=\"margin:0 0 12px;font-size:18px;border-left:4px solid {color};padding-left:10px\">{WebUtility.HtmlEncode(n.Title)}</h2>");
        sb.Append("<table style=\"border-collapse:collapse\">");
        foreach (var f in n.Fields)
            sb.Append("<tr><td style=\"padding:3px 16px 3px 0;color:#6B7280;vertical-align:top;white-space:nowrap\">")
              .Append(WebUtility.HtmlEncode(f.Name))
              .Append("</td><td style=\"padding:3px 0\">")
              .Append(WebUtility.HtmlEncode(f.Value).Replace("\n", "<br>"))
              .Append("</td></tr>");
        sb.Append($"</table><p style=\"margin-top:16px;color:#9CA3AF;font-size:12px\">AV1 Encod {Updater.CurrentVersion}</p></div>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ messages

    /// <summary>Un fichier terminé (réussi, avec avertissements, suspect ou en échec).</summary>
    public static Notification FileFinished(HistoryEntry e, string settings)
    {
        var name = Path.GetFileName(e.SourcePath);
        var (title, kind) = e.Result switch
        {
            "ok" => ("✅ " + T("Encoding finished: {0}", name), NotifyKind.Success),
            "warning" => ("⚠️ " + T("Encoding finished with {0} warning(s): {1}", e.Warnings, name), NotifyKind.Warning),
            "suspect" => ("⚠️ " + T("Suspicious output: {0}", name), NotifyKind.Warning),
            _ => ("❌ " + T("Encoding failed: {0}", name), NotifyKind.Failure),
        };
        var f = new List<NotifyField>();
        if (e.Succeeded || e.Result == "suspect")
        {
            f.Add(new(T("Destination"), e.OutputPath, Inline: false));
            if (e.OutputSize > 0 && e.SourceSize > 0)
            {
                f.Add(new(T("Size"), $"{Fmt.Size(e.SourceSize)} → {Fmt.Size(e.OutputSize)} ({e.OutputSize / (double)e.SourceSize - 1:+0%;-0%})"));
                if (e.Saved > 0) f.Add(new(T("saved"), Fmt.Size(e.Saved)));
            }
        }
        else
        {
            f.Add(new(T("Source file"), e.SourcePath, Inline: false));
            if (!string.IsNullOrEmpty(e.LogPath)) f.Add(new(T("Log"), e.LogPath, Inline: false));
        }
        var time = Fmt.Dur(e.EncodeSeconds);
        if (e.AverageFps > 0) time += $" · {e.AverageFps:N1} fps";
        f.Add(new(T("Time"), time));
        if (e.Duration > 0) f.Add(new(T("Duration"), Fmt.Dur(e.Duration)));
        f.Add(new(T("Settings"), settings));
        if (e.SourceSummary.Length > 0) f.Add(new(T("Source"), e.SourceSummary, Inline: false));
        if (e.Succeeded)
        {
            var output = T("{0} audio · {1} subtitle(s)", e.AudioTracks, e.SubtitleTracks);
            if (e.OutputHdr.Length > 0) output = e.OutputHdr + " · " + output;
            f.Add(new(T("Encoded file"), output, Inline: false));
        }
        return new Notification(title, kind, f);
    }

    /// <summary>Message envoyé par le bouton « Envoyer un test ».</summary>
    public static Notification Test() => new("🧪 " + T("AV1 Encod test notification"), NotifyKind.Info,
    [
        new(T("Destination"), OperatingSystem.IsWindows() ? @"D:\Films\My Movie (2026)\My.Movie.2026.AV1.mkv"
                                                         : "/Volumes/Films/My Movie (2026)/My.Movie.2026.AV1.mkv", Inline: false),
        new(T("Size"), $"{Fmt.Size(42.5 * 1024 * 1024 * 1024)} → {Fmt.Size(9.1 * 1024 * 1024 * 1024)} (-79%)"),
        new(T("Time"), Fmt.Dur(4520) + " · 38.2 fps"),
        new(T("Settings"), "AV1 10-bit · P6 · CRF 28"),
        new(T("Source"), T("If you can read this, notifications work."), Inline: false),
    ]);
}
