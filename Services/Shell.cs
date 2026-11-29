using System.Diagnostics;

namespace AV1Encod.Services;

/// <summary>
/// Ouverture de liens, de dossiers et de fichiers avec l'Explorateur (Windows), le Finder (macOS, commande « open »)
/// ou l'application associée.
/// </summary>
public static class Shell
{
    static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    const string MacOpen = "/usr/bin/open";

    /// <summary>Ouvre une page web. Seuls les liens https sont acceptés (certains viennent de l'API GitHub).</summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        if (OperatingSystem.IsMacOS()) Open(uri.AbsoluteUri);
        else Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public static void OpenFolder(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { }
        if (OperatingSystem.IsMacOS()) Open(dir);
        else Start(new ProcessStartInfo(Explorer, $"\"{dir}\""));
    }

    /// <summary>Montre le fichier dans l'Explorateur / le Finder, ou son dossier s'il n'existe plus.</summary>
    /// <returns>false si ni le fichier ni son dossier n'existent</returns>
    public static bool Reveal(string path)
    {
        var mac = OperatingSystem.IsMacOS();
        if (File.Exists(path))
        {
            if (mac) Open("-R", path);
            else Start(new ProcessStartInfo(Explorer, $"/select,\"{path}\""));
        }
        else if (Path.GetDirectoryName(path) is { } d && Directory.Exists(d))
        {
            if (mac) Open(d);
            else Start(new ProcessStartInfo(Explorer, $"\"{d}\""));
        }
        else return false;
        return true;
    }

    /// <summary>Ouvre un journal d'encodage avec l'éditeur de texte associé (uniquement un .log du dossier des journaux).</summary>
    public static void OpenLog(string path)
    {
        if (!AppSettings.IsLogFile(path)) return;
        // macOS : « open -t » = éditeur de texte par défaut (sinon un .log s'ouvre dans la Console)
        if (OperatingSystem.IsMacOS()) Open("-t", path);
        else Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>« open » de macOS, arguments passés un par un (aucun risque avec les espaces ou guillemets des noms).</summary>
    static void Open(params string[] args)
    {
        var psi = new ProcessStartInfo(MacOpen) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Start(psi);
    }

    static void Start(ProcessStartInfo psi)
    {
        try { Process.Start(psi)?.Dispose(); } catch { }
    }
}
