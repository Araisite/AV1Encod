using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace AV1Encod.Services;

/// <param name="Sha256">empreinte publiée par GitHub (champ « digest » des fichiers de release), en hexadécimal ; null si absente</param>
public sealed record ReleaseAsset(string Url, long Size, string? Sha256);

/// <param name="MacDmg">image disque macOS pour l'architecture de ce Mac (AV1Encod-mac-arm64.dmg / -x64.dmg)</param>
public sealed record ReleaseInfo(Version Version, string Tag, string Name, string Notes, ReleaseAsset? Exe, ReleaseAsset? Msi, string PageUrl,
    ReleaseAsset? MacDmg = null)
{
    /// <summary>
    /// Fichier à télécharger pour cette installation : le MSI si l'appli a été installée par le MSI, sinon l'exe ;
    /// sur Mac, l'image disque (null si l'appli ne peut pas se remplacer elle-même : la page de la version est ouverte).
    /// </summary>
    public ReleaseAsset? Download =>
        OperatingSystem.IsMacOS() ? (Updater.MacCanSelfUpdate ? MacDmg : null)
        : !OperatingSystem.IsWindows() ? null
        : Updater.UpdatesWithMsi(this) ? Msi : Exe;
}

/// <summary>
/// Mises à jour via les « Releases » GitHub du projet. Exe autonome : on télécharge le nouvel exe et on remplace l'actuel.
/// Installation par le MSI (Program Files) : on télécharge le nouveau MSI et on le lance (il remplace l'ancienne version).
/// macOS : on télécharge l'image disque, on vérifie l'appli qu'elle contient, et on remplace le paquet .app (voir Updater.Mac.cs).
/// </summary>
public static partial class Updater
{
    public const string Repo = "Araisite/AV1Encod";
    public const string RepoUrl = "https://github.com/" + Repo;
    public const string ReleasesUrl = RepoUrl + "/releases";
    const string ExeAssetName = "AV1Encod.exe";
    const string MsiAssetName = "AV1Encod.msi";
    /// <summary>Seuls les fichiers des releases de ce dépôt sont acceptés (GitHub redirige ensuite vers son stockage).</summary>
    const string AllowedDownloadPrefix = ReleasesUrl + "/download/";
    /// <summary>Clé écrite par le MSI (installer\Package.wxs).</summary>
    const string MsiRegistryKey = @"SOFTWARE\Araisite\AV1 Encod";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"AV1Encod/{CurrentVersion}");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static Version CurrentVersion => Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0));

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>true si l'application tourne depuis le dossier où le MSI l'a installée.</summary>
    public static bool InstalledByMsi { get; } = DetectMsiInstall();

    static bool DetectMsiInstall()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MsiRegistryKey);
            return key?.GetValue("InstallFolder") is string dir && Environment.ProcessPath is { } exe &&
                   string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Mise à jour par le MSI : installation par le MSI, ou exe rangé dans un dossier où l'on ne peut pas écrire
    /// (Program Files…), où le remplacement de l'exe échouerait de toute façon.
    /// </summary>
    public static bool UpdatesWithMsi(ReleaseInfo r) => InstalledByMsi || (r.Msi is not null && !AppDirWritable.Value);

    static readonly Lazy<bool> AppDirWritable = new(() =>
    {
        try
        {
            var probe = Path.Combine(AppContext.BaseDirectory, $".av1encod_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    });

    /// <summary>Dernière version publiée, ou null s'il n'y en a pas encore.</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", cts.Token);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        var r = doc.RootElement;
        var tag = r.S("tag_name") ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;

        ReleaseAsset? Asset(string name)
        {
            var a = r.A("assets").Cast<JsonElement?>().FirstOrDefault(x => string.Equals(x!.Value.S("name"), name, StringComparison.OrdinalIgnoreCase));
            if (a is not { } e || e.S("browser_download_url") is not { } url) return null;
            if (!url.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            var digest = e.S("digest");
            var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
            return new ReleaseAsset(url, (long)e.D("size"), sha);
        }

        return new ReleaseInfo(Normalize(version), tag, r.S("name") ?? tag, r.S("body") ?? "",
            Asset(ExeAssetName), Asset(MsiAssetName), r.S("html_url") ?? ReleasesUrl, Asset(MacDmgAssetName));
    }

    public static bool IsNewer(ReleaseInfo r) => r.Version > CurrentVersion;

    /// <summary>
    /// Télécharge et installe la nouvelle version. L'appelant doit ensuite fermer l'application :
    /// l'exe autonome relance lui-même la nouvelle version, l'installateur MSI propose « Lancer AV1 Encod » à la fin.
    /// </summary>
    public static Task DownloadAndInstallAsync(ReleaseInfo r, IProgress<double> progress, CancellationToken ct = default) =>
        OperatingSystem.IsMacOS() ? InstallMacAsync(r, progress, ct) :
        !OperatingSystem.IsWindows() ? throw new PlatformNotSupportedException() :
        UpdatesWithMsi(r) ? InstallMsiAsync(r, progress, ct) : ReplaceExeAsync(r, progress, ct);

    /// <summary>Exe autonome : on échange les fichiers (un exe en cours d'exécution peut être renommé sous Windows) puis on relance.</summary>
    static async Task ReplaceExeAsync(ReleaseInfo r, IProgress<double> progress, CancellationToken ct)
    {
        if (r.Exe is null) throw new InvalidOperationException(T("This release does not contain an AV1Encod.exe file."));
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException(T("Application path not found."));
        var tmp = exe + ".new";
        await DownloadAsync(r.Exe, tmp, progress, ct);

        try
        {
            if (!HasHeader(tmp, "MZ"u8)) throw new InvalidDataException(T("The downloaded file is not a Windows executable."));
            // une version signée doit être remplacée par une version signée du même éditeur et du même produit
            if (Authenticode.TrustedSigner(exe) is { } signer &&
                (Authenticode.TrustedSigner(tmp) != signer || FileVersionInfo.GetVersionInfo(tmp).ProductName != "AV1 Encod"))
                throw SignatureMismatch();
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }

        var old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        File.Move(tmp, exe);
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Installation par le MSI : on lance le nouveau MSI (mise à niveau majeure, qui remplace l'ancienne version).</summary>
    static async Task InstallMsiAsync(ReleaseInfo r, IProgress<double> progress, CancellationToken ct)
    {
        if (r.Msi is null) throw new InvalidOperationException(T("This release does not contain an AV1Encod.msi installer."));
        Directory.CreateDirectory(UpdateDir);
        var msi = Path.Combine(UpdateDir, $"AV1Encod-{r.Version}.msi");
        await DownloadAsync(r.Msi, msi, progress, ct);

        try
        {
            // en-tête des fichiers « Compound File » (format des MSI)
            if (!HasHeader(msi, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
                throw new InvalidDataException(T("The downloaded file is not a Windows installer (MSI)."));
            if (Environment.ProcessPath is { } exe && Authenticode.TrustedSigner(exe) is { } signer && Authenticode.TrustedSigner(msi) != signer)
                throw SignatureMismatch();
        }
        catch
        {
            TryDelete(msi);
            throw;
        }

        // msiexec de System32 (pas celui que le PATH pourrait désigner), avec son interface : Windows demande l'accord
        // administrateur, et la case « Lancer AV1 Encod » relance la nouvelle version à la fin
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
        psi.ArgumentList.Add("/i");
        psi.ArgumentList.Add(msi);
        Process.Start(psi)?.Dispose();
    }

    internal static string UpdateDir => Path.Combine(Path.GetTempPath(), "AV1Encod", "update");

    static Exception SignatureMismatch() => new InvalidDataException(
        T("the new version is not signed by the same publisher: update refused for security reasons. Download it from the project page on GitHub."));

    /// <summary>Télécharge un fichier de release en vérifiant sa taille et, si GitHub la fournit, son empreinte SHA-256.</summary>
    internal static async Task DownloadAsync(ReleaseAsset asset, string path, IProgress<double> progress, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        try
        {
            using var resp = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? asset.Size;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[1 << 16];
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.AppendData(buf, 0, n);
                done += n;
                if (total > 0) progress.Report((double)done / total);
            }
        }
        catch
        {
            TryDelete(path);
            throw;
        }

        var hash = Convert.ToHexString(sha.GetHashAndReset());
        if ((asset.Size > 0 && done != asset.Size) ||
            (asset.Sha256 is not null && !string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase)))
        {
            TryDelete(path);
            throw new InvalidDataException(T("The downloaded file is incomplete or does not match the published one."));
        }
    }

    static bool HasHeader(string path, ReadOnlySpan<byte> magic)
    {
        Span<byte> head = stackalloc byte[magic.Length];
        using var fs = File.OpenRead(path);
        return fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.SequenceEqual(magic);
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Supprime ce qu'a laissé une mise à jour précédente : ancien exe, MSI téléchargés.</summary>
    public static void CleanupPreviousVersion()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && File.Exists(exe + ".old")) File.Delete(exe + ".old");
        }
        catch { } // l'ancien processus n'est peut-être pas encore fermé : ce sera fait au prochain lancement
        try
        {
            // pas un MSI tout juste téléchargé : msiexec est peut-être en train de le lire
            if (Directory.Exists(UpdateDir))
                foreach (var f in Directory.EnumerateFiles(UpdateDir).Where(f => f.EndsWith(".msi") || f.EndsWith(".dmg"))
                             .Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-10)))
                    TryDelete(f);
        }
        catch { }
        if (OperatingSystem.IsMacOS()) CleanupMacUpdate();
    }
}
