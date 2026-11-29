using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AV1Encod.Services;

/// <summary>
/// Mise à jour sur macOS : l'image disque de la version (AV1Encod-mac-arm64.dmg / -x64.dmg) est téléchargée (taille et
/// SHA-256 vérifiés), montée en lecture seule ; l'appli qu'elle contient est vérifiée (identifiant, signature valide, même
/// équipe Apple que l'appli actuelle si celle-ci est signée Developer ID), copiée à côté de l'appli actuelle, puis un
/// petit script attend la fin d'AV1 Encod, échange les deux paquets et relance la nouvelle version.
/// </summary>
public static partial class Updater
{
    const string BundleId = "io.github.araisite.av1encod";

    /// <summary>
    /// Image disque de ce Mac : Apple Silicon ou Intel. La version Intel lancée sur un Mac Apple Silicon (par Rosetta,
    /// que les futures versions de macOS n'auront plus) se met à jour vers la version Apple Silicon.
    /// </summary>
    static string MacDmgAssetName => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 || RunningUnderRosetta
        ? "AV1Encod-mac-arm64.dmg" : "AV1Encod-mac-x64.dmg";

    /// <summary>true si cette version Intel tourne sur un Mac Apple Silicon (traduction Rosetta).</summary>
    public static bool RunningUnderRosetta { get; } = DetectRosetta();

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    static extern int SysctlByName(string name, out int value, ref nint size, nint newValue, nint newSize);

    static bool DetectRosetta()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return false;
        try
        {
            nint size = sizeof(int);
            return SysctlByName("sysctl.proc_translated", out var translated, ref size, 0, 0) == 0 && translated == 1;
        }
        catch { return false; }
    }

    /// <summary>Paquet « …/AV1 Encod.app » de l'appli en cours ; null hors paquet (développement).</summary>
    public static string? MacBundlePath { get; } = DetectBundle(Environment.ProcessPath);

    internal static string? DetectBundle(string? exe)
    {
        if (!OperatingSystem.IsMacOS() || exe is null) return null;
        var i = exe.IndexOf(".app/Contents/MacOS/", StringComparison.Ordinal);
        return i > 0 ? exe[..(i + 4)] : null;
    }

    /// <summary>
    /// L'appli peut se remplacer elle-même : lancée depuis son paquet, pas depuis une copie temporaire de macOS
    /// (« App Translocation », appli ouverte directement depuis Téléchargements ou l'image disque), et dossier modifiable.
    /// </summary>
    public static bool MacCanSelfUpdate { get; } = MacBundlePath is { } b && CanReplaceBundle(b);

    static bool CanReplaceBundle(string bundle)
    {
        if (bundle.Contains("/AppTranslocation/", StringComparison.Ordinal) || bundle.StartsWith("/Volumes/", StringComparison.Ordinal)) return false;
        return IsWritableDir(Path.GetDirectoryName(bundle)) && IsWritableDir(Path.Combine(bundle, "Contents"));
    }

    static bool IsWritableDir(string? dir)
    {
        if (dir is null) return false;
        try
        {
            var probe = Path.Combine(dir, $".av1encod_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    static async Task InstallMacAsync(ReleaseInfo r, IProgress<double> progress, CancellationToken ct)
    {
        if (r.MacDmg is null) throw new InvalidOperationException(T("This release does not contain a disk image for this Mac."));
        if (MacBundlePath is not { } bundle || !MacCanSelfUpdate)
            throw new InvalidOperationException(T("AV1 Encod cannot replace itself here: move it to the Applications folder, or download the new version from the project page."));
        Directory.CreateDirectory(UpdateDir);
        var dmg = Path.Combine(UpdateDir, $"AV1Encod-{r.Version}-{Guid.NewGuid():N}.dmg");
        await DownloadAsync(r.MacDmg, dmg, progress, ct);
        try
        {
            await InstallMacDmgAsync(dmg, bundle, Environment.ProcessId, r.Version, ct);
        }
        finally
        {
            TryDelete(dmg);
        }
    }

    /// <summary>
    /// Prépare le remplacement de <paramref name="bundle"/> par l'appli de <paramref name="dmg"/> ; l'échange a lieu
    /// quand le processus <paramref name="pid"/> se termine, puis la nouvelle version est lancée.
    /// </summary>
    /// <param name="expected">version attendue dans l'image disque (null = pas de contrôle)</param>
    internal static async Task InstallMacDmgAsync(string dmg, string bundle, int pid, Version? expected, CancellationToken ct = default)
    {
        var mount = Path.Combine(UpdateDir, $"mnt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(mount);
        var staged = StagedPath(bundle);
        try
        {
            var attach = await ProcessRunner.RunAsync("/usr/bin/hdiutil",
                ["attach", dmg, "-nobrowse", "-readonly", "-noautoopen", "-noverify", "-mountpoint", mount], TimeSpan.FromMinutes(3), ct);
            if (attach.ExitCode != 0) throw new InvalidDataException(T("The downloaded disk image cannot be opened.") + " " + attach.StdErr.Trim());
            try
            {
                var app = Directory.EnumerateDirectories(mount, "*.app").FirstOrDefault()
                          ?? throw new InvalidDataException(T("The downloaded disk image does not contain AV1 Encod."));
                await CheckMacAppAsync(app, bundle, expected, ct);

                // copie à côté de l'appli actuelle (même volume : l'échange final n'est qu'un renommage)
                if (Directory.Exists(staged)) Directory.Delete(staged, true);
                var copy = await ProcessRunner.RunAsync("/usr/bin/ditto", [app, staged], TimeSpan.FromMinutes(5), ct);
                if (copy.ExitCode != 0) throw new IOException(T("Cannot copy the new version: {0}", copy.StdErr.Trim()));
            }
            finally
            {
                await ProcessRunner.RunAsync("/usr/bin/hdiutil", ["detach", mount, "-force"], TimeSpan.FromMinutes(1));
            }
        }
        catch
        {
            try { if (Directory.Exists(staged)) Directory.Delete(staged, true); } catch { }
            throw;
        }
        finally
        {
            try { Directory.Delete(mount); } catch { }
        }
        StartSwap(pid, bundle, staged);
    }

    /// <summary>Nouvelle version copiée, en attente de l'échange : « …/.AV1 Encod.app.update ».</summary>
    static string StagedPath(string bundle) =>
        Path.Combine(Path.GetDirectoryName(bundle)!, "." + Path.GetFileName(bundle) + ".update");

    /// <summary>Identifiant, version, signature intacte ; même équipe Apple si l'appli actuelle est signée Developer ID.</summary>
    static async Task CheckMacAppAsync(string app, string currentBundle, Version? expected, CancellationToken ct)
    {
        var plist = Path.Combine(app, "Contents", "Info.plist");
        if (await PlistValueAsync(plist, "CFBundleIdentifier", ct) != BundleId)
            throw new InvalidDataException(T("The downloaded disk image does not contain AV1 Encod."));
        if (expected is not null &&
            (!Version.TryParse(await PlistValueAsync(plist, "CFBundleShortVersionString", ct), out var v) || Normalize(v) != expected))
            throw new InvalidDataException(T("The downloaded file is incomplete or does not match the published one."));

        var verify = await ProcessRunner.RunAsync("/usr/bin/codesign", ["--verify", "--deep", "--strict", app], TimeSpan.FromMinutes(2), ct);
        if (verify.ExitCode != 0) throw SignatureMismatch();
        var team = await TeamIdAsync(currentBundle, ct);
        if (team is not null && await TeamIdAsync(app, ct) != team) throw SignatureMismatch();
    }

    static async Task<string?> PlistValueAsync(string plist, string key, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("/usr/libexec/PlistBuddy", ["-c", $"Print :{key}", plist], TimeSpan.FromSeconds(20), ct);
        return r.ExitCode == 0 ? r.StdOut.Trim() : null;
    }

    /// <summary>Équipe Apple (« TeamIdentifier ») de la signature Developer ID ; null si signature ad hoc ou absente.</summary>
    static async Task<string?> TeamIdAsync(string app, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("/usr/bin/codesign", ["-dv", app], TimeSpan.FromSeconds(30), ct);
        var m = Regex.Match(r.StdErr + r.StdOut, @"TeamIdentifier=(\S+)");
        return m.Success && m.Groups[1].Value != "not" ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// Script détaché : attend la fin d'AV1 Encod, met l'ancienne version de côté, installe la nouvelle (ou remet
    /// l'ancienne en cas d'échec), puis relance l'appli. Les chemins sont passés en arguments, jamais dans le script.
    /// </summary>
    static void StartSwap(int pid, string bundle, string staged)
    {
        const string script = """
            pid="$1"; app="$2"; new="$3"; old="$2.old"
            i=0
            while kill -0 "$pid" 2>/dev/null && [ $i -lt 600 ]; do sleep 0.5; i=$((i+1)); done
            rm -rf "$old"
            if mv "$app" "$old"; then
              if mv "$new" "$app"; then rm -rf "$old"; else mv "$old" "$app"; fi
            fi
            open "$app"
            """;
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-c", script, "av1encod-update", pid.ToString(), bundle, staged }) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    /// <summary>Restes d'une mise à jour interrompue (nouvelle version copiée mais jamais installée).</summary>
    static void CleanupMacUpdate()
    {
        if (MacBundlePath is not { } bundle) return;
        try
        {
            var staged = StagedPath(bundle);
            if (Directory.Exists(staged) && Directory.GetLastWriteTimeUtc(staged) < DateTime.UtcNow.AddMinutes(-10)) Directory.Delete(staged, true);
            if (Directory.Exists(bundle + ".old")) Directory.Delete(bundle + ".old", true);
        }
        catch { }
    }
}
