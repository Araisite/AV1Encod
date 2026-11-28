using System.Diagnostics;

namespace AV1Encod.Services;

/// <summary>Ouverture de liens, de dossiers et de fichiers avec l'Explorateur ou l'application associée.</summary>
public static class Shell
{
    static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>Ouvre une page web. Seuls les liens https sont acceptés (certains viennent de l'API GitHub).</summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public static void OpenFolder(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { }
        Start(new ProcessStartInfo(Explorer, $"\"{dir}\""));
    }

    /// <summary>Montre le fichier dans l'Explorateur, ou son dossier s'il n'existe plus.</summary>
    /// <returns>false si ni le fichier ni son dossier n'existent</returns>
    public static bool Reveal(string path)
    {
        if (File.Exists(path)) Start(new ProcessStartInfo(Explorer, $"/select,\"{path}\""));
        else if (Path.GetDirectoryName(path) is { } d && Directory.Exists(d)) Start(new ProcessStartInfo(Explorer, $"\"{d}\""));
        else return false;
        return true;
    }

    /// <summary>Ouvre un journal d'encodage avec l'éditeur de texte associé (uniquement un .log du dossier des journaux).</summary>
    public static void OpenLog(string path)
    {
        if (!AppSettings.IsLogFile(path)) return;
        Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    static void Start(ProcessStartInfo psi)
    {
        try { Process.Start(psi)?.Dispose(); } catch { }
    }
}
