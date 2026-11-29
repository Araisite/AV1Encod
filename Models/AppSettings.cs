using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AV1Encod;

public sealed class AppSettings
{
    public static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AV1Encod");
    public static readonly string LogDir = Path.Combine(AppDir, "logs");
    static readonly string FilePath = Path.Combine(AppDir, "settings.json");

    public string Encoder { get; set; } = "svt_av1_10bit";
    public string Preset { get; set; } = "6";
    public int Quality { get; set; } = 28;
    public int CropMode { get; set; }
    public bool AllAudio { get; set; } = true;
    public bool AllSubs { get; set; } = true;
    public bool KeepDefaultSub { get; set; } = true;
    public bool Chapters { get; set; } = true;
    public bool DeepCheck { get; set; } = true;
    public bool LowPriority { get; set; } = true;
    public bool Overwrite { get; set; }
    /// <summary>Hauteur maximale de sortie : 0 = résolution de la source, 1080, 720.</summary>
    public int MaxHeight { get; set; }
    /// <summary>Test sur quelques extraits avant d'encoder, pour ne pas encoder un fichier qui ne rapetisserait pas.</summary>
    public bool EstimateGain { get; set; } = true;
    /// <summary>Gain estimé minimum (en %) pour lancer l'encodage.</summary>
    public int MinGainPercent { get; set; } = 15;
    public string ExtraArgs { get; set; } = "";
    public string SrcDir { get; set; } = "";
    /// <summary>« short » = Titre.Année.AV1 ; « template » = formats Radarr / Sonarr ci-dessous.</summary>
    public string NamingMode { get; set; } = "short";
    public string MovieTemplate { get; set; } = Services.OutputNaming.DefaultMovieTemplate;
    public string SeriesTemplate { get; set; } = Services.OutputNaming.DefaultSeriesTemplate;
    public string AnimeTemplate { get; set; } = Services.OutputNaming.DefaultAnimeTemplate;
    /// <summary>Recherche facultative sur TVmaze (titre d'épisode, année, numéro absolu) : désactivée par défaut.</summary>
    public bool OnlineLookup { get; set; }
    /// <summary>null = pas encore demandé : la question est posée au premier lancement (aucun accès réseau sans accord).</summary>
    public bool? CheckUpdatesAtStartup { get; set; }
    /// <summary>Langue de l'interface (fr, en, es) ; null = celle de l'installation, sinon celle de Windows.</summary>
    public string? Language { get; set; }

    // ---- notifications de fin d'encodage (⚙ Paramètres → Notifications), désactivées par défaut

    public bool NotifyDiscord { get; set; }
    public bool NotifyEmail { get; set; }
    /// <summary>Adresse d'envoi (doit appartenir à un domaine ou expéditeur vérifié chez SMTP2GO).</summary>
    public string EmailFrom { get; set; } = "";
    /// <summary>Destinataires, séparés par des virgules.</summary>
    public string EmailTo { get; set; } = "";
    /// <summary>Webhook Discord et clé d'API SMTP2GO, chiffrés pour l'utilisateur Windows (DPAPI) : illisibles ailleurs.</summary>
    public string DiscordWebhookProtected { get; set; } = "";
    public string Smtp2GoApiKeyProtected { get; set; } = "";

    [JsonIgnore]
    public string DiscordWebhook { get => Secret.Unprotect(DiscordWebhookProtected); set => DiscordWebhookProtected = Secret.Protect(value); }
    [JsonIgnore]
    public string Smtp2GoApiKey { get => Secret.Unprotect(Smtp2GoApiKeyProtected); set => Smtp2GoApiKeyProtected = Secret.Protect(value); }

    public static AppSettings Load() => JsonFile.Load<AppSettings>(FilePath) ?? new AppSettings();

    public void Save() => JsonFile.Save(FilePath, this);

    /// <summary>true si <paramref name="path"/> est un journal d'encodage (.log) du dossier des journaux.</summary>
    public static bool IsLogFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            return full.StartsWith(Path.GetFullPath(LogDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                   full.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && File.Exists(full);
        }
        catch { return false; }
    }
}

/// <summary>
/// Secrets des réglages (webhook, clé d'API) chiffrés avec DPAPI pour l'utilisateur Windows courant :
/// une copie de settings.json sur un autre compte ou un autre PC ne les révèle pas.
/// </summary>
public static class Secret
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AV1Encod.settings");

    public static string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try { return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    /// <returns>"" si vide ou indéchiffrable (autre compte, autre PC)</returns>
    public static string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }
}

/// <summary>Fichiers JSON de l'application (réglages, historique) : lecture tolérante, écriture atomique.</summary>
public static class JsonFile
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <returns>null si le fichier n'existe pas ou est illisible</returns>
    public static T? Load<T>(string path) where T : class
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch { }
        return null;
    }

    /// <summary>Écrit dans un fichier temporaire puis le renomme : pas de fichier à moitié écrit si le PC s'éteint.</summary>
    public static void Save<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }
}
